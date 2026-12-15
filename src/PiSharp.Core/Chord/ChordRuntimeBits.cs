using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;

namespace PiSharp.Core.Chord;

public sealed record ChordOutputLimits(int MaxBytes, int MaxLines, string Retain);
public sealed record ChordBoundedOutput(string Text, int DroppedBytes, int DroppedLines);
public sealed record ChordOutputSlice(string Text, int Bytes, int DroppedBytes, int DroppedLines);
public sealed record ChordOutputSkip(int Bytes, int Newlines, bool EndsWithNewline);

public static class ChordOutput
{
    private static readonly Regex InvalidOutput = new(@"[\x00-\x08\x0b-\x1f\ufff9-\ufffb]", RegexOptions.Compiled);
    private static readonly Regex EscapeSequence = new(@"\x1b[\]PX^_][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b\[[\x30-\x3f]*[\x20-\x2f]*[\x40-\x7e]|\x1b[\x20-\x2f]*[\x30-\x7e]", RegexOptions.Compiled);
    private const byte Newline = 0x0a;

    public static string SanitizeOutput(string text) => InvalidOutput.Replace(EscapeSequence.Replace(text, ""), "");

    public static int Utf8ByteLength(string content)
    {
        var bytes = 0;
        for (var i = 0; i < content.Length; i++)
        {
            var code = content[i];
            if (code <= 0x7f) bytes += 1;
            else if (code <= 0x7ff) bytes += 2;
            else if (code >= 0xd800 && code <= 0xdbff && i + 1 < content.Length && content[i + 1] >= 0xdc00 && content[i + 1] <= 0xdfff)
            {
                bytes += 4; i++;
            }
            else bytes += 3;
        }
        return bytes;
    }

    public static int CharacterEnd(byte[] bytes, int index)
    {
        var end = index;
        while (end > 0 && ((end < bytes.Length ? bytes[end] : (byte)0) & 0xc0) == 0x80) end--;
        return end;
    }

    private static int CharacterStart(byte[] bytes, int index)
    {
        var start = index;
        while (start < bytes.Length && (bytes[start] & 0xc0) == 0x80) start++;
        return start;
    }

    private static int LineCount(byte[] bytes)
    {
        if (bytes.Length == 0) return 0;
        var newlines = 0;
        for (var i = 0; i < bytes.Length; i++) if (bytes[i] == Newline) newlines++;
        return newlines + (bytes[^1] == Newline ? 0 : 1);
    }

    private static int IndexOf(byte[] bytes, byte value, int start = 0)
    {
        for (var i = Math.Max(0, start); i < bytes.Length; i++) if (bytes[i] == value) return i;
        return -1;
    }

    private static int LastIndexOf(byte[] bytes, byte value, int start)
    {
        if (start < 0) return -1;
        if (start >= bytes.Length) start = bytes.Length - 1;
        for (var i = start; i >= 0; i--) if (bytes[i] == value) return i;
        return -1;
    }

    public static ChordOutputSlice BoundOutput(string text, ChordOutputLimits limits)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        int from, to;
        if (limits.Retain == "head")
        {
            if (limits.MaxLines == 0 || limits.MaxBytes == 0) { from = 0; to = 0; }
            else
            {
                var end = bytes.Length;
                var lines = 0;
                for (var idx = IndexOf(bytes, Newline); idx != -1; idx = IndexOf(bytes, Newline, idx + 1))
                {
                    if (++lines == limits.MaxLines) { end = idx + 1; break; }
                }
                if (end > limits.MaxBytes)
                {
                    var nl = LastIndexOf(bytes, Newline, limits.MaxBytes - 1);
                    end = nl == -1 ? CharacterEnd(bytes, limits.MaxBytes) : nl + 1;
                }
                from = 0; to = end;
            }
        }
        else
        {
            if (limits.MaxLines == 0 || limits.MaxBytes == 0) { from = bytes.Length; to = bytes.Length; }
            else
            {
                var last = bytes.Length > 0 && bytes[^1] == Newline ? bytes.Length - 2 : bytes.Length - 1;
                var start = 0;
                var lines = 1;
                for (var idx = last < 0 ? -1 : LastIndexOf(bytes, Newline, last); idx != -1;)
                {
                    if (lines == limits.MaxLines) { start = idx + 1; break; }
                    lines++;
                    idx = idx == 0 ? -1 : LastIndexOf(bytes, Newline, idx - 1);
                }
                if (bytes.Length - start > limits.MaxBytes)
                {
                    var fromByte = bytes.Length - limits.MaxBytes;
                    var nl = IndexOf(bytes, Newline, fromByte - 1);
                    start = nl != -1 && nl + 1 < bytes.Length ? nl + 1 : CharacterStart(bytes, fromByte);
                }
                from = start; to = bytes.Length;
            }
        }
        var kept = bytes[from..to];
        var keptText = kept.Length == bytes.Length ? text : Encoding.UTF8.GetString(kept);
        return new ChordOutputSlice(keptText, kept.Length, bytes.Length - kept.Length, LineCount(bytes) - LineCount(kept));
    }
}

public sealed class ChordOutputBuffer
{
    private sealed class Chunk { public required string Text; public required int Bytes; public required int Newlines; }
    private readonly ChordOutputLimits _limits;
    private readonly List<Chunk> _chunks = new();
    private Decoder _decoder;
    private bool _started;
    private int _storedBytes;
    private int _storedNewlines;
    private bool _full;
    private int _totalBytes;
    private int _totalNewlines;
    private bool _endsWithNewline = true;

    public int StoredBytes => _storedBytes;

    public ChordOutputBuffer(ChordOutputLimits limits)
    {
        _limits = limits;
        _decoder = new UTF8Encoding(false, false).GetDecoder();
    }

    private static int CountNewlines(string text) => text.Count(c => c == '\n');

    private string FlushDecoder()
    {
        var buf = new char[8];
        var count = _decoder.GetChars(ReadOnlySpan<byte>.Empty, buf, true);
        _decoder = new UTF8Encoding(false, false).GetDecoder();
        return new string(buf, 0, count);
    }

    public bool Push(string chunk, ChordOutputSkip? skipped = null)
    {
        var pending = skipped is not null ? FlushDecoder() : "";
        var text = chunk;
        var first = !_started && pending.Length == 0 && skipped is null;
        if (pending.Length > 0 || text.Length > 0 || skipped is not null) _started = true;
        if (first && text.StartsWith('\ufeff')) text = text[1..];
        if (skipped is null) return Accept(pending + text);
        if (_limits.Retain != "tail") throw new InvalidOperationException("Skipped output requires tail retention");
        Accept(pending);
        Skip(skipped);
        Accept(text);
        return true;
    }

    public bool Push(byte[] chunk, ChordOutputSkip? skipped = null)
    {
        var pending = skipped is not null ? FlushDecoder() : "";
        var buf = new char[Encoding.UTF8.GetMaxCharCount(chunk.Length)];
        var count = _decoder.GetChars(chunk, buf, false);
        var text = new string(buf, 0, count);
        var first = !_started && pending.Length == 0 && skipped is null;
        if (pending.Length > 0 || text.Length > 0 || skipped is not null) _started = true;
        if (first && text.StartsWith('\ufeff')) text = text[1..];
        if (skipped is null) return Accept(pending + text);
        if (_limits.Retain != "tail") throw new InvalidOperationException("Skipped output requires tail retention");
        Accept(pending);
        Skip(skipped);
        Accept(text);
        return true;
    }

    public void End()
    {
        Accept(FlushDecoder());
    }

    private void Skip(ChordOutputSkip skipped)
    {
        if (skipped.Bytes == 0) return;
        _totalBytes += skipped.Bytes;
        _totalNewlines += skipped.Newlines;
        _endsWithNewline = skipped.EndsWithNewline;
        _chunks.Clear(); _storedBytes = 0; _storedNewlines = 0;
    }

    private bool Accept(string text)
    {
        if (text.Length == 0) return false;
        var bytes = ChordOutput.Utf8ByteLength(text);
        var newlines = CountNewlines(text);
        _totalBytes += bytes;
        _totalNewlines += newlines;
        _endsWithNewline = text.EndsWith('\n');
        if (_full) return true;
        _chunks.Add(new Chunk { Text = text, Bytes = bytes, Newlines = newlines });
        _storedBytes += bytes;
        _storedNewlines += newlines;
        if (_limits.Retain == "head")
        {
            _full = _storedBytes > _limits.MaxBytes || _storedNewlines >= _limits.MaxLines;
            return true;
        }
        while (_chunks.Count > 1)
        {
            var first = _chunks[0];
            var bytesAfter = _storedBytes - first.Bytes;
            var newlinesAfter = _storedNewlines - first.Newlines;
            if (bytesAfter <= _limits.MaxBytes + 1 && newlinesAfter <= _limits.MaxLines + 1) break;
            _chunks.RemoveAt(0);
            _storedBytes = bytesAfter;
            _storedNewlines = newlinesAfter;
        }
        return true;
    }

    private static int Lines(int newlines, bool terminated) => newlines + (terminated ? 0 : 1);

    private static string TailMargin(string text, ChordOutputLimits limits)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var byteStart = bytes.Length > limits.MaxBytes ? ChordOutput.CharacterEnd(bytes, bytes.Length - limits.MaxBytes - 1) : 0;
        var lineStart = 0;
        var newlines = 0;
        var idx = LastIndexOfByte(bytes, 0x0a, bytes.Length - 1);
        while (idx != -1)
        {
            if (++newlines > limits.MaxLines) { lineStart = idx; break; }
            if (idx == 0) break;
            idx = LastIndexOfByte(bytes, 0x0a, idx - 1);
        }
        var start = Math.Max(byteStart, lineStart);
        return start == 0 ? text : Encoding.UTF8.GetString(bytes[start..]);
    }

    private static int LastIndexOfByte(byte[] bytes, byte value, int start)
    {
        if (start < 0) return -1;
        if (start >= bytes.Length) start = bytes.Length - 1;
        for (var i = start; i >= 0; i--) if (bytes[i] == value) return i;
        return -1;
    }

    public ChordBoundedOutput Snapshot()
    {
        var stored = _chunks.Count == 1 ? _chunks[0].Text : string.Concat(_chunks.Select(c => c.Text));
        var kept = ChordOutput.BoundOutput(stored, _limits);
        var storedLines = Lines(_storedNewlines, stored.Length == 0 || stored.EndsWith('\n'));
        var keptLines = storedLines - kept.DroppedLines;
        if (_limits.Retain == "tail" || _chunks.Count > 1)
        {
            var text = _limits.Retain == "tail" ? TailMargin(stored, _limits) : stored;
            var bytes = _limits.Retain == "tail" ? ChordOutput.Utf8ByteLength(text) : _storedBytes;
            _chunks.Clear();
            if (text.Length > 0) _chunks.Add(new Chunk { Text = text, Bytes = bytes, Newlines = CountNewlines(text) });
            _storedBytes = bytes;
            _storedNewlines = _chunks.Count > 0 ? _chunks[0].Newlines : 0;
        }
        return new ChordBoundedOutput(ChordOutput.SanitizeOutput(kept.Text), _totalBytes - kept.Bytes, Lines(_totalNewlines, _endsWithNewline) - keptLines);
    }
}

public sealed class ChordContextKey
{
    public string? Description { get; }
    public object Token { get; } = new();
    public ChordContextKey(string? description) { Description = description; }
}

public class ChordContext
{
    public virtual ChordContext? Parent { get; init; }
    public virtual ChordContextKey? Key { get; init; }
    public virtual object? ValueObject { get; init; }
    public virtual string BaseName { get; init; } = "";
    public CancellationTokenSource? CancelSource { get; init; }
    public bool HasAbortSignal { get; init; }
    public virtual CancellationToken AbortSignal => CancelSource?.Token ?? (HasAbortSignal ? CancellationToken.None : CancellationToken.None);
    public bool AbortSignalDefined { get; init; }
    public virtual object? Value(ChordContextKey key)
    {
        if (Key is not null && ReferenceEquals(Key.Token, key.Token)) return ValueObject;
        return Parent?.Value(key);
    }
    public bool IsAborted => AbortSignalDefined && AbortSignal.IsCancellationRequested;
    public override string ToString()
    {
        if (Key is not null) return $"{Parent}.WithValue({Key.Description ?? "anonymous"})";
        return BaseName;
    }
}

public static class ChordContexts
{
    public static readonly ChordContext Background = new() { BaseName = "[Context BACKGROUND_CONTEXT]" };
    public static readonly ChordContext Todo = new() { BaseName = "[Context TODO_CONTEXT]" };
    public static ChordContextKey CreateContextKey(string description) => new(description);
    public static ChordContext WithContextValue(ChordContextKey key, object? value, ChordContext parent) =>
        new() { Parent = parent, Key = key, ValueObject = value };
    public static ChordContext WithoutAbortSignal(ChordContext context) =>
        new() { Parent = context, Key = new ChordContextKey("chord.abortSignal"), ValueObject = null, AbortSignalDefined = false };
    public static (ChordContext Context, Action<object?> Cancel) WithCancel(ChordContext context)
    {
        var cts = new CancellationTokenSource();
        var ctx = new ChordContext { Parent = context, Key = new ChordContextKey("chord.abortSignal"), ValueObject = cts.Token, CancelSource = cts, AbortSignalDefined = true };
        return (ctx, reason => cts.Cancel());
    }
}

public static class ChordSurfaces
{
    private static readonly string[] BaseRoles = ["accent", "bg", "fg", "muted", "error", "warning", "success"];

    public static JsonObject FallbackTheme(string mode) => mode == "dark"
        ? new JsonObject
        {
            ["id"] = "chord.dark", ["name"] = "Dark", ["mode"] = "dark",
            ["colors"] = new JsonObject { ["accent"] = "#4c9aff", ["bg"] = "#16181d", ["fg"] = "#e6e6e6", ["muted"] = "#8a8f98", ["error"] = "#ff6b6b", ["warning"] = "#f0b429", ["success"] = "#3ecf8e" },
        }
        : new JsonObject
        {
            ["id"] = "chord.light", ["name"] = "Light", ["mode"] = "light",
            ["colors"] = new JsonObject { ["accent"] = "#0b62d6", ["bg"] = "#ffffff", ["fg"] = "#1c1e21", ["muted"] = "#6b7280", ["error"] = "#c62828", ["warning"] = "#b26a00", ["success"] = "#1b7f4b" },
        };

    public static string? CanonicalLocale(string? locale)
    {
        if (string.IsNullOrEmpty(locale)) return null;
        // BCP 47 basic canonicalization (Intl.getCanonicalLocales subset).
        if (!Regex.IsMatch(locale, @"^[A-Za-z]{2,8}(?:-[A-Za-z0-9]{1,8})*$")) return null;
        var parts = locale.Split('-');
        var result = new List<string> { parts[0].ToLowerInvariant() };
        var i = 1;
        if (i < parts.Length && Regex.IsMatch(parts[i], @"^[A-Za-z]{4}$"))
        {
            result.Add(char.ToUpperInvariant(parts[i][0]) + parts[i][1..].ToLowerInvariant()); i++;
        }
        if (i < parts.Length && Regex.IsMatch(parts[i], @"^(?:[A-Za-z]{2}|\d{3})$"))
        {
            result.Add(parts[i].ToUpperInvariant()); i++;
        }
        for (; i < parts.Length; i++)
        {
            var part = parts[i];
            if (Regex.IsMatch(part, @"^[A-Za-z0-9]{5,8}$") || Regex.IsMatch(part, @"^\d[A-Za-z0-9]{3}$")) result.Add(part.ToLowerInvariant());
            else if (part.Length == 1) result.Add(part.ToUpperInvariant());
            else if (part.Length == 4 && Regex.IsMatch(part, @"^[A-Za-z0-9]{4}$")) result.Add(char.ToUpperInvariant(part[0]) + part[1..].ToLowerInvariant());
            else result.Add(part.ToLowerInvariant());
        }
        return string.Join("-", result);
    }

    private static string[] ChainOf(string locale)
    {
        var parts = locale.Split('-');
        return Enumerable.Range(0, parts.Length).Select(i => string.Join("-", parts.Take(parts.Length - i))).ToArray();
    }

    private static string BaseLanguage(string locale) => locale.Split('-')[0];

    public static string? MatchLocale(IEnumerable<string> preferred, IEnumerable<string> offeredList)
    {
        var offered = offeredList.ToList();
        foreach (var wanted in preferred)
        {
            var locale = CanonicalLocale(wanted);
            if (locale is null) continue;
            var exact = ChainOf(locale).FirstOrDefault(offered.Contains);
            if (exact is not null) return exact;
            var language = BaseLanguage(locale);
            var related = offered.FirstOrDefault(each => BaseLanguage(each) == language);
            if (related is not null) return related;
        }
        return null;
    }

    public static string ResolveLocale(string? pick, IEnumerable<string> preferred, IEnumerable<string> offeredList)
    {
        var offered = offeredList.ToList();
        return MatchLocale(pick is null ? Array.Empty<string>() : new[] { pick }, offered)
            ?? MatchLocale(preferred, offered)
            ?? (offered.Contains("en") ? "en" : offered.FirstOrDefault() ?? "en");
    }

    private static readonly HashSet<string> RtlScripts = new(StringComparer.Ordinal) { "Adlm", "Arab", "Hebr", "Mand", "Nkoo", "Rohg", "Samr", "Syrc", "Thaa", "Yezi" };
    private static readonly Dictionary<string, string> LikelyScript = new(StringComparer.Ordinal)
    {
        ["ar"] = "Arab", ["fa"] = "Arab", ["ur"] = "Arab", ["ps"] = "Arab", ["sd"] = "Arab", ["ug"] = "Arab",
        ["he"] = "Hebr", ["iw"] = "Hebr", ["yi"] = "Hebr", ["dv"] = "Thaa", ["syr"] = "Syrc", ["nqo"] = "Nkoo",
        ["zh"] = "Hans", ["zh-tw"] = "Hant", ["zh-hant"] = "Hant", ["ja"] = "Jpan", ["ko"] = "Kore", ["ru"] = "Cyrl",
    };

    public static string DirectionOf(string locale)
    {
        var parts = locale.Split('-');
        string? script = null;
        for (var i = 1; i < parts.Length; i++) if (Regex.IsMatch(parts[i], @"^[A-Za-z]{4}$")) { script = char.ToUpperInvariant(parts[i][0]) + parts[i][1..].ToLowerInvariant(); break; }
        if (script is null)
        {
            if (LikelyScript.TryGetValue(locale.ToLowerInvariant(), out var explicitScript)) script = explicitScript;
            else if (LikelyScript.TryGetValue(parts[0].ToLowerInvariant(), out var langScript)) script = langScript;
        }
        return script is not null && RtlScripts.Contains(script) ? "rtl" : "ltr";
    }

    public static string FormatNumber(double value, string? locale = null)
    {
        var culture = locale is null ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(locale);
        var nfi = (NumberFormatInfo)culture.NumberFormat.Clone();
        bool negative = value < 0 || (value == 0 && double.IsNegative(value));
        var abs = Math.Abs(value);
        if (double.IsNaN(abs) || double.IsInfinity(abs)) return abs.ToString(culture);
        var rounded = Math.Round(abs, 3, MidpointRounding.AwayFromZero);
        var inv = CultureInfo.InvariantCulture;
        var integerPart = Math.Floor(rounded);
        var frac = rounded - integerPart;
        var intText = integerPart.ToString("0", inv);
        var grouped = new StringBuilder();
        for (var i = 0; i < intText.Length; i++)
        {
            if (i > 0 && (intText.Length - i) % 3 == 0) grouped.Append(nfi.NumberGroupSeparator);
            grouped.Append(intText[i]);
        }
        var fracRaw = frac == 0 ? "" : frac.ToString("0.###", inv);
        var fracText = fracRaw.StartsWith("0.", StringComparison.Ordinal) ? fracRaw[2..] : "";
        return (negative ? nfi.NegativeSign : "") + grouped + (fracText.Length > 0 ? nfi.NumberDecimalSeparator + fracText : "");
    }

    public static string FormatTime(string input, string? locale = null)
    {
        DateTimeOffset dt;
        if (long.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)) dt = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        else if (DateTimeOffset.TryParse(input, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) dt = parsed;
        else dt = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var culture = locale is null ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(locale);
        var local = dt.ToLocalTime();
        var pattern = culture.DateTimeFormat.ShortTimePattern;
        if (locale is not null && culture.Name.StartsWith("en", StringComparison.Ordinal)) pattern = "h:mm tt";
        if (locale is not null && culture.Name.StartsWith("de", StringComparison.Ordinal)) pattern = "HH:mm";
        var result = local.ToString(pattern, culture);
        if (result.Contains('\u202f')) result = result.Replace('\u202f', ' ');
        return result;
    }

    public static JsonObject ActiveTheme(JsonArray themes, JsonObject pick, string mode)
    {
        var wanted = PiJson.Str(pick, mode);
        var ofMode = themes.OfType<JsonObject>().Where(t => PiJson.Str(t, "mode") == mode).ToList();
        return ofMode.FirstOrDefault(t => PiJson.Str(t, "id") == wanted) ?? ofMode.FirstOrDefault() ?? FallbackTheme(mode);
    }

    public static JsonObject ThemeVariables(JsonObject theme)
    {
        var variables = new JsonObject();
        if (PiJson.Obj(theme, "colors") is { } colors)
            foreach (var (role, color) in colors) variables["--" + role] = color?.DeepClone();
        if (PiJson.Obj(theme, "web") is { } web)
            foreach (var (name, value) in web) variables["--" + name] = value?.DeepClone();
        return variables;
    }

    private static readonly int[] Cube = [0, 95, 135, 175, 215, 255];

    private static int Nearest256(int[] rgb)
    {
        int Level(int value)
        {
            var best = 0;
            for (var i = 1; i < Cube.Length; i++)
                if (Math.Abs(Cube[i] - value) < Math.Abs(Cube[best] - value)) best = i;
            return best;
        }
        var r = Level(rgb[0]); var g = Level(rgb[1]); var b = Level(rgb[2]);
        int[] cube = [Cube[r], Cube[g], Cube[b]];
        double average = (rgb[0] + rgb[1] + rgb[2]) / 3.0;
        var grey = (int)Math.Max(0, Math.Min(23, Math.Round((average - 8) / 10.0, MidpointRounding.AwayFromZero)));
        var greyValue = 8 + grey * 10;
        int Distance(int x, int y, int z) => (x - rgb[0]) * (x - rgb[0]) + (y - rgb[1]) * (y - rgb[1]) + (z - rgb[2]) * (z - rgb[2]);
        var greyDistance = Distance(greyValue, greyValue, greyValue);
        var cubeDistance = Distance(cube[0], cube[1], cube[2]);
        return greyDistance < cubeDistance ? 232 + grey : 16 + 36 * r + 6 * g + b;
    }

    public static string TerminalColor(JsonObject theme, string role, string depth, string layer)
    {
        var mode = PiJson.Str(theme, "mode") ?? "dark";
        var fallbackColors = PiJson.Obj(FallbackTheme(mode), "colors");
        var color = PiJson.Str(PiJson.Obj(theme, "tui"), role) ?? PiJson.Str(PiJson.Obj(theme, "colors"), role) ?? PiJson.Str(fallbackColors, role);
        var baseCode = layer == "fg" ? "38" : "48";
        if (color is not null && Regex.IsMatch(color, @"^\d{1,3}$") && int.Parse(color, CultureInfo.InvariantCulture) < 256)
            return $"{baseCode};5;{color}";
        int[]? rgb = null;
        if (color is not null)
        {
            var m = Regex.Match(color, @"^#([0-9a-fA-F]{2})([0-9a-fA-F]{2})([0-9a-fA-F]{2})$");
            if (m.Success) rgb = [Convert.ToInt32(m.Groups[1].Value, 16), Convert.ToInt32(m.Groups[2].Value, 16), Convert.ToInt32(m.Groups[3].Value, 16)];
        }
        if (rgb is null) return layer == "fg" ? "39" : "49";
        if (depth == "truecolor") return $"{baseCode};2;{rgb[0]};{rgb[1]};{rgb[2]}";
        return $"{baseCode};5;{Nearest256(rgb)}";
    }
}
