using System.Globalization;
using System.Text;

namespace PiSharp.Tui;

public sealed record AnsiCodeInfo(string Code, int Length);

public static class AnsiWidth
{
    public const string CursorMarker = "\x1b_pi:c\x07";
    public const string FakeCursorStart = "\x1b_pi:fc\x07";
    public const string FakeCursorEnd = "\x1b_pi:/fc\x07";
    public const string SegmentReset = "\x1b[0m\x1b]8;;\x07";

    public static string RenderFakeCursor(string text) => FakeCursorStart + text + FakeCursorEnd;

    public static bool IsPrintableAscii(string s)
    {
        foreach (var c in s) if (c < 0x20 || c > 0x7e) return false;
        return true;
    }

    public static AnsiCodeInfo? ExtractAnsiCode(string str, int pos)
    {
        var len = AnsiCodeLength(str, pos);
        return len > 0 ? new AnsiCodeInfo(str.Substring(pos, len), len) : null;
    }

    public static int AnsiCodeLength(string str, int pos)
    {
        if (pos >= str.Length || str[pos] != '\x1b') return 0;
        if (pos + 1 >= str.Length) return 0;
        var next = str[pos + 1];
        if (next == '[')
        {
            for (var j = pos + 2; j < str.Length; j++)
            {
                var c = str[j];
                if (c == 'm' || c == 'G' || c == 'K' || c == 'H' || c == 'J') return j + 1 - pos;
            }
            return 0;
        }
        if (next == ']' || next == '_')
        {
            for (var j = pos + 2; j < str.Length; j++)
            {
                var c = str[j];
                if (c == '\x07') return j + 1 - pos;
                if (c == '\x1b' && j + 1 < str.Length && str[j + 1] == '\\') return j + 2 - pos;
            }
            return 0;
        }
        return 0;
    }

    public static string StripTerminalSequences(string str)
    {
        if (!str.Contains('\x1b')) return str;
        var sb = new StringBuilder();
        var i = 0;
        while (i < str.Length)
        {
            var ansi = ExtractAnsiCode(str, i);
            if (ansi is not null) { i += ansi.Length; continue; }
            sb.Append(str[i]);
            i++;
        }
        return sb.ToString();
    }

    public static string StripAnsi(string text) => StripTerminalSequences(text ?? "");

    public static string ReplaceControlCharacters(string str)
    {
        var sb = new StringBuilder(str.Length);
        var inRun = false;
        foreach (var c in str)
        {
            var isCtrl = c <= 0x1f || (c >= 0x7f && c <= 0x9f);
            if (isCtrl) { if (!inRun) { sb.Append(' '); inRun = true; } }
            else { sb.Append(c); inRun = false; }
        }
        return sb.ToString();
    }

    public static string NormalizeTerminalOutput(string str)
    {
        var normalized = str;
        if (str.IndexOfAny(new[] { '\u0e33', '\u0eb3' }) >= 0)
        {
            var t = new StringBuilder();
            foreach (var ch in str)
            {
                if (ch == '\u0e33') t.Append("\u0e4d\u0e32");
                else if (ch == '\u0eb3') t.Append("\u0ecd\u0eb2");
                else t.Append(ch);
            }
            normalized = t.ToString();
        }
        else normalized = str;
        if (!normalized.Contains('\t')) return normalized;
        var result = new StringBuilder();
        var i = 0;
        while (i < normalized.Length)
        {
            var ansi = ExtractAnsiCode(normalized, i);
            if (ansi is not null) { result.Append(ansi.Code); i += ansi.Length; continue; }
            result.Append(normalized[i] == '\t' ? "   " : normalized[i].ToString());
            i++;
        }
        return result.ToString();
    }

    public static IEnumerable<string> Graphemes(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            var start = i;
            var rune = Rune.GetRuneAt(text, i);
            i += rune.Utf16SequenceLength;
            // regional indicator pair
            if (rune.Value >= 0x1f1e6 && rune.Value <= 0x1f1ff && i < text.Length)
            {
                var next = Rune.GetRuneAt(text, i);
                if (next.Value >= 0x1f1e6 && next.Value <= 0x1f1ff) i += next.Utf16SequenceLength;
            }
            while (i < text.Length)
            {
                var next = Rune.GetRuneAt(text, i);
                var v = next.Value;
                var isExtend = IsExtend(v);
                if (isExtend)
                {
                    i += next.Utf16SequenceLength;
                    if (v == 0x200d && i < text.Length)
                    {
                        var after = Rune.GetRuneAt(text, i);
                        i += after.Utf16SequenceLength;
                    }
                    continue;
                }
                break;
            }
            yield return text.Substring(start, i - start);
        }
    }

    private static bool IsExtend(int v)
    {
        if (v == 0x200d || (v >= 0xfe00 && v <= 0xfe0f) || (v >= 0x1f3fb && v <= 0x1f3ff)) return true;
        if (v == 0x20e3) return true;
        var r = new Rune(v);
        var cat = Rune.GetUnicodeCategory(r);
        return cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.SpacingCombiningMark;
    }

    private static bool IsZeroWidth(int v, Rune r)
    {
        if (v == 0) return true;
        if (v < 0x20 || (v >= 0x7f && v < 0xa0)) return true;
        if (v == 0x200b || v == 0x200c || v == 0x200d || v == 0xfeff) return true;
        if (v >= 0xfe00 && v <= 0xfe0f) return true;
        var cat = Rune.GetUnicodeCategory(r);
        return cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format;
    }

    private static bool IsEmojiRune(int v) =>
        (v >= 0x1f000 && v <= 0x1fbff) || (v >= 0x2300 && v <= 0x23ff) || (v >= 0x2600 && v <= 0x27bf) ||
        (v >= 0x2b50 && v <= 0x2b55) || (v >= 0x1f1e6 && v <= 0x1f1ff);

    private static int EastAsianWidth(int v)
    {
        if (v < 0x20) return 0;
        if (v < 0x7f) return 1;
        if (v == 0x09) return 3;
        if (v < 0xa0) return 0;
        if (v < 0x1100) return 1;
        if (v == 0x2329 || v == 0x232a) return 2;
        if ((v >= 0x1100 && v <= 0x115f) || (v >= 0x2e80 && v <= 0x303e) || (v >= 0x3041 && v <= 0x33ff) ||
            (v >= 0x3400 && v <= 0x4dbf) || (v >= 0x4e00 && v <= 0x9fff) || (v >= 0xa000 && v <= 0xa4cf) ||
            (v >= 0xa960 && v <= 0xa97f) || (v >= 0xac00 && v <= 0xd7a3) || (v >= 0xf900 && v <= 0xfaff) ||
            (v >= 0xfe10 && v <= 0xfe19) || (v >= 0xfe30 && v <= 0xfe6f) || (v >= 0xff00 && v <= 0xff60) ||
            (v >= 0xffe0 && v <= 0xffe6) || (v >= 0x1b000 && v <= 0x1b001) || (v >= 0x1f200 && v <= 0x1f251) ||
            (v >= 0x20000 && v <= 0x3fffd)) return 2;
        var cat = Rune.GetUnicodeCategory(new Rune(v));
        if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark) return 0;
        return 1;
    }

    public static int GraphemeWidth(string segment)
    {
        if (segment.Length == 0) return 0;
        if (segment.Length == 1 && segment[0] >= 0x20 && segment[0] <= 0x7e) return 1;
        if (segment == "\t") return 3;
        var first = Rune.GetRuneAt(segment, 0);
        if (segment == "\r" || segment == "\n") return 0;
        var runeCount = segment.EnumerateRunes().Count();
        if (runeCount > 1)
        {
            if (segment.Contains("\ufe0f")) return 2;
            if ((segment.Contains('\u200d') || runeCount > 1) && IsEmojiRune(first.Value)) return 2;
            // combining sequence: width of base + terminal spacing marks if any
            var baseRune = first;
            if (IsZeroWidth(first.Value, first)) return 0;
            var width = EastAsianWidth(first.Value);
            var followsMark = false;
            var idx = first.Utf16SequenceLength;
            while (idx < segment.Length)
            {
                var r = Rune.GetRuneAt(segment, idx);
                var cat = Rune.GetUnicodeCategory(r);
                if (cat == UnicodeCategory.NonSpacingMark) { followsMark = true; }
                else if (cat == UnicodeCategory.SpacingCombiningMark) { width += 1; followsMark = false; }
                else if (!IsZeroWidth(r.Value, r))
                {
                    if (followsMark || (r.Value >= 0xff00 && r.Value <= 0xffef)) width += EastAsianWidth(r.Value);
                    followsMark = false;
                }
                idx += r.Utf16SequenceLength;
            }
            return width;
        }
        var v = first.Value;
        if (IsZeroWidth(v, first)) return 0;
        if (IsEmojiRune(v)) return 2;
        if (v >= 0x1f1e6 && v <= 0x1f1ff) return 2;
        return EastAsianWidth(v);
    }

    public static int VisibleWidth(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var clean = text;
        if (clean.Contains('\t')) clean = clean.Replace("\t", "   ");
        if (clean.Contains('\x1b'))
        {
            var stripped = new StringBuilder();
            var i = 0;
            while (i < clean.Length)
            {
                var idx = clean.IndexOf('\x1b', i);
                if (idx < 0) { stripped.Append(clean, i, clean.Length - i); break; }
                stripped.Append(clean, i, idx - i);
                var ansi = ExtractAnsiCode(clean, idx);
                if (ansi is not null) i = idx + ansi.Length;
                else { stripped.Append('\x1b'); i = idx + 1; }
            }
            clean = stripped.ToString();
        }
        var width = 0;
        foreach (var seg in Graphemes(clean)) width += GraphemeWidth(seg);
        return width;
    }

    public static string SliceByColumn(string line, int startCol, int length, bool strict = false)
        => SliceWithWidth(line, startCol, length, strict).Text;

    public static (string Text, int Width) SliceWithWidth(string line, int startCol, int length, bool strict = false)
    {
        if (length <= 0) return ("", 0);
        var endCol = startCol + length;
        var result = new StringBuilder();
        var resultWidth = 0;
        var currentCol = 0;
        var i = 0;
        var pendingAnsi = new StringBuilder();
        line ??= "";
        while (i < line.Length)
        {
            var ansi = ExtractAnsiCode(line, i);
            if (ansi is not null)
            {
                if (currentCol >= startCol && currentCol < endCol)
                {
                    result.Append(pendingAnsi).Append(ansi.Code);
                    pendingAnsi.Clear();
                }
                else if (currentCol < startCol && !ansi.Code.StartsWith("\x1b_", StringComparison.Ordinal))
                {
                    pendingAnsi.Append(ansi.Code);
                }
                i += ansi.Length;
                continue;
            }
            var textEnd = i;
            while (textEnd < line.Length && ExtractAnsiCode(line, textEnd) is null) textEnd++;
            var text = line.Substring(i, textEnd - i);
            if (IsPrintableAscii(text))
            {
                var from = Math.Max(0, startCol - currentCol);
                var to = Math.Min(text.Length, endCol - currentCol);
                if (to > from)
                {
                    result.Append(pendingAnsi).Append(text.AsSpan(from, to - from));
                    pendingAnsi.Clear();
                    resultWidth += to - from;
                }
                currentCol += text.Length;
                i = textEnd;
                if (currentCol >= endCol) break;
                continue;
            }
            foreach (var seg in Graphemes(text))
            {
                var w = GraphemeWidth(seg);
                var inRange = currentCol >= startCol && currentCol < endCol;
                var fits = !strict || currentCol + w <= endCol;
                if (inRange && fits)
                {
                    if (pendingAnsi.Length > 0) { result.Append(pendingAnsi); pendingAnsi.Clear(); }
                    result.Append(seg);
                    resultWidth += w;
                }
                currentCol += w;
                if (currentCol >= endCol) break;
            }
            i = textEnd;
            if (currentCol >= endCol) break;
        }
        return (result.ToString(), resultWidth);
    }

    public static string TruncateToWidth(string text, int maxWidth, string ellipsis = "...", bool pad = false)
    {
        if (maxWidth <= 0) return "";
        text ??= "";
        if (text.Length == 0) return pad ? new string(' ', maxWidth) : "";
        var ellipsisWidth = VisibleWidth(ellipsis);
        if (ellipsisWidth >= maxWidth)
        {
            var textWidth = VisibleWidth(text);
            if (textWidth <= maxWidth) return pad ? text + new string(' ', maxWidth - textWidth) : text;
            var (clippedEl, clippedElWidth) = TruncateFragmentToWidth(ellipsis, maxWidth);
            if (clippedElWidth == 0) return pad ? new string(' ', maxWidth) : "";
            return FinalizeTruncatedResult("", 0, clippedEl, clippedElWidth, maxWidth, pad);
        }
        if (IsPrintableAscii(text))
        {
            if (text.Length <= maxWidth) return pad ? text + new string(' ', maxWidth - text.Length) : text;
            var tw = maxWidth - ellipsisWidth;
            return FinalizeTruncatedResult(text[..tw], tw, ellipsis, ellipsisWidth, maxWidth, pad);
        }
        var targetWidth = maxWidth - ellipsisWidth;
        var result = new StringBuilder();
        var pendingAnsi = new StringBuilder();
        var visibleSoFar = 0;
        var keptWidth = 0;
        var keepContiguousPrefix = true;
        var overflowed = false;
        var hasAnsi = text.Contains('\x1b');
        var hasTabs = text.Contains('\t');
        int i;
        if (!hasAnsi && !hasTabs)
        {
            foreach (var seg in Graphemes(text))
            {
                var w = GraphemeWidth(seg);
                if (keepContiguousPrefix && keptWidth + w <= targetWidth) { result.Append(seg); keptWidth += w; }
                else keepContiguousPrefix = false;
                visibleSoFar += w;
                if (visibleSoFar > maxWidth) { overflowed = true; break; }
            }
            if (!overflowed) return pad ? text + new string(' ', Math.Max(0, maxWidth - visibleSoFar)) : text;
        }
        else
        {
            i = 0;
            while (i < text.Length)
            {
                var ansi = ExtractAnsiCode(text, i);
                if (ansi is not null) { pendingAnsi.Append(ansi.Code); i += ansi.Length; continue; }
                if (text[i] == '\t')
                {
                    if (keepContiguousPrefix && keptWidth + 3 <= targetWidth)
                    {
                        if (pendingAnsi.Length > 0) { result.Append(pendingAnsi); pendingAnsi.Clear(); }
                        result.Append('\t');
                        keptWidth += 3;
                    }
                    else { keepContiguousPrefix = false; pendingAnsi.Clear(); }
                    visibleSoFar += 3;
                    if (visibleSoFar > maxWidth) { overflowed = true; break; }
                    i++;
                    continue;
                }
                var end = i;
                while (end < text.Length && text[end] != '\t' && ExtractAnsiCode(text, end) is null) end++;
                foreach (var seg in Graphemes(text.Substring(i, end - i)))
                {
                    var w = GraphemeWidth(seg);
                    if (keepContiguousPrefix && keptWidth + w <= targetWidth)
                    {
                        if (pendingAnsi.Length > 0) { result.Append(pendingAnsi); pendingAnsi.Clear(); }
                        result.Append(seg);
                        keptWidth += w;
                    }
                    else { keepContiguousPrefix = false; pendingAnsi.Clear(); }
                    visibleSoFar += w;
                    if (visibleSoFar > maxWidth) { overflowed = true; break; }
                }
                if (overflowed) break;
                i = end;
            }
            if (!overflowed && i >= text.Length)
                return pad ? text + new string(' ', Math.Max(0, maxWidth - visibleSoFar)) : text;
        }
        return FinalizeTruncatedResult(result.ToString(), keptWidth, ellipsis, ellipsisWidth, maxWidth, pad);
    }

    private static (string Text, int Width) TruncateFragmentToWidth(string text, int maxWidth)
    {
        if (maxWidth <= 0 || text.Length == 0) return ("", 0);
        if (IsPrintableAscii(text))
        {
            var clipped = text[..Math.Min(text.Length, maxWidth)];
            return (clipped, clipped.Length);
        }
        var result = new StringBuilder();
        var width = 0;
        var i = 0;
        var pendingAnsi = new StringBuilder();
        while (i < text.Length)
        {
            var ansi = ExtractAnsiCode(text, i);
            if (ansi is not null) { pendingAnsi.Append(ansi.Code); i += ansi.Length; continue; }
            if (text[i] == '\t')
            {
                if (width + 3 > maxWidth) break;
                if (pendingAnsi.Length > 0) { result.Append(pendingAnsi); pendingAnsi.Clear(); }
                result.Append('\t'); width += 3; i++; continue;
            }
            var end = i;
            while (end < text.Length && text[end] != '\t' && ExtractAnsiCode(text, end) is null) end++;
            foreach (var seg in Graphemes(text.Substring(i, end - i)))
            {
                var w = GraphemeWidth(seg);
                if (width + w > maxWidth) return (result.ToString(), width);
                if (pendingAnsi.Length > 0) { result.Append(pendingAnsi); pendingAnsi.Clear(); }
                result.Append(seg); width += w;
            }
            i = end;
        }
        return (result.ToString(), width);
    }

    private static string GetActiveOsc8Close(string prefix)
    {
        if (!prefix.Contains("\x1b]8;")) return "";
        string? active = null;
        var i = 0;
        while (i < prefix.Length)
        {
            var ansi = ExtractAnsiCode(prefix, i);
            if (ansi is not null)
            {
                var h = ParseOsc8Hyperlink(ansi.Code);
                if (h is not null) active = h.Value.Terminator;
                i += ansi.Length;
            }
            else i++;
        }
        return active is not null ? $"\x1b]8;;{active}" : "";
    }

    private static (string Params, string Url, string Terminator)? ParseOsc8Hyperlink(string ansiCode)
    {
        if (!ansiCode.StartsWith("\x1b]8;", StringComparison.Ordinal)) return null;
        var terminator = ansiCode.EndsWith("\x07", StringComparison.Ordinal) ? "\x07" : "\x1b\\";
        var body = ansiCode[4..^terminator.Length];
        var sep = body.IndexOf(';');
        if (sep < 0) return null;
        var url = body[(sep + 1)..];
        if (url.Length == 0) return ("", "", terminator);
        return (body[..sep], url, terminator);
    }

    private static string FinalizeTruncatedResult(string prefix, int prefixWidth, string ellipsis, int ellipsisWidth, int maxWidth, bool pad)
    {
        const string reset = "\x1b[0m";
        var hyperlinkClose = GetActiveOsc8Close(prefix);
        var visible = prefixWidth + ellipsisWidth;
        var result = ellipsis.Length > 0
            ? $"{prefix}{hyperlinkClose}{reset}{ellipsis}{reset}"
            : $"{prefix}{hyperlinkClose}{reset}";
        return pad ? result + new string(' ', Math.Max(0, maxWidth - visible)) : result;
    }

    private sealed class Hyperlink
    {
        public string Params = "";
        public string Url = "";
        public string Terminator = "\x07";
    }

    private sealed class AnsiCodeTracker
    {
        private bool _bold, _dim, _italic, _underline, _blink, _inverse, _hidden, _strikethrough;
        private string? _fg, _bg;
        private Hyperlink? _hyperlink;

        public void Process(string code)
        {
            var h = ParseOsc8Hyperlink(code);
            if (h is not null)
            {
                if (h.Value.Url.Length == 0) _hyperlink = null;
                else _hyperlink = new Hyperlink { Params = h.Value.Params, Url = h.Value.Url, Terminator = h.Value.Terminator };
                return;
            }
            if (!code.EndsWith("m", StringComparison.Ordinal)) return;
            if (!code.StartsWith("\x1b[", StringComparison.Ordinal)) return;
            var body = code[2..^1];
            if (body.Length == 0 || body == "0") { Reset(); return; }
            var parts = body.Split(';');
            var i = 0;
            while (i < parts.Length)
            {
                if (!int.TryParse(parts[i], out var c)) { i++; continue; }
                if (c == 38 || c == 48)
                {
                    if (i + 2 < parts.Length && parts[i + 1] == "5") { SetColor(c, $"{parts[i]};{parts[i + 1]};{parts[i + 2]}"); i += 3; continue; }
                    if (i + 4 < parts.Length && parts[i + 1] == "2") { SetColor(c, $"{parts[i]};{parts[i + 1]};{parts[i + 2]};{parts[i + 3]};{parts[i + 4]}"); i += 5; continue; }
                }
                switch (c)
                {
                    case 0: Reset(); break;
                    case 1: _bold = true; break;
                    case 2: _dim = true; break;
                    case 3: _italic = true; break;
                    case 4: _underline = true; break;
                    case 5: _blink = true; break;
                    case 7: _inverse = true; break;
                    case 8: _hidden = true; break;
                    case 9: _strikethrough = true; break;
                    case 21: _bold = false; break;
                    case 22: _bold = false; _dim = false; break;
                    case 23: _italic = false; break;
                    case 24: _underline = false; break;
                    case 25: _blink = false; break;
                    case 27: _inverse = false; break;
                    case 28: _hidden = false; break;
                    case 29: _strikethrough = false; break;
                    case 39: _fg = null; break;
                    case 49: _bg = null; break;
                    default:
                        if ((c >= 30 && c <= 37) || (c >= 90 && c <= 97)) _fg = c.ToString(CultureInfo.InvariantCulture);
                        else if ((c >= 40 && c <= 47) || (c >= 100 && c <= 107)) _bg = c.ToString(CultureInfo.InvariantCulture);
                        break;
                }
                i++;
            }
        }

        private void SetColor(int code, string color)
        {
            if (code == 38) _fg = color; else _bg = color;
        }

        public void Reset()
        {
            _bold = _dim = _italic = _underline = _blink = _inverse = _hidden = _strikethrough = false;
            _fg = _bg = null;
        }

        public void Clear() { Reset(); _hyperlink = null; }

        public string GetActiveCodes()
        {
            var codes = new List<string>();
            if (_bold) codes.Add("1");
            if (_dim) codes.Add("2");
            if (_italic) codes.Add("3");
            if (_underline) codes.Add("4");
            if (_blink) codes.Add("5");
            if (_inverse) codes.Add("7");
            if (_hidden) codes.Add("8");
            if (_strikethrough) codes.Add("9");
            if (_fg is not null) codes.Add(_fg);
            if (_bg is not null) codes.Add(_bg);
            var result = codes.Count > 0 ? $"\x1b[{string.Join(';', codes)}m" : "";
            if (_hyperlink is not null) result += $"\x1b]8;{_hyperlink.Params};{_hyperlink.Url}{_hyperlink.Terminator}";
            return result;
        }

        public string GetActiveBackgroundCode() => _bg is not null ? $"\x1b[{_bg}m" : "";

        public string GetLineEndReset()
        {
            var result = "";
            if (_underline) result += "\x1b[24m";
            if (_strikethrough) result += "\x1b[29m";
            if (_hyperlink is not null) result += $"\x1b]8;;{_hyperlink.Terminator}";
            return result;
        }
    }

    private static void UpdateTrackerFromText(string text, AnsiCodeTracker tracker)
    {
        var i = text.IndexOf('\x1b');
        while (i != -1)
        {
            var len = AnsiCodeLength(text, i);
            if (len > 0) { tracker.Process(text.Substring(i, len)); i += len; }
            else i++;
            i = text.IndexOf('\x1b', i);
        }
    }

    public static string GetActiveBackgroundAnsi(string text)
    {
        var tracker = new AnsiCodeTracker();
        UpdateTrackerFromText(text, tracker);
        return tracker.GetActiveBackgroundCode();
    }

    private static bool IsWhitespaceToken(string token)
    {
        var i = 0;
        var ascii = IsPrintableAscii(token);
        while (i < token.Length)
        {
            var c = token[i];
            if (c == '\x1b')
            {
                var ansi = ExtractAnsiCode(token, i);
                if (ansi is null) return false;
                i += ansi.Length;
            }
            else if (c == ' ' || (c >= '\t' && c <= '\r')) i++;
            else if (char.IsWhiteSpace(c)) i++;
            else return false;
        }
        return true;
    }

    private static List<string> SplitIntoTokensWithAnsi(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var pendingAnsi = new StringBuilder();
        string? currentKind = null;
        var i = 0;
        void FlushCurrent()
        {
            if (current.Length == 0) return;
            tokens.Add(current.ToString());
            current.Clear();
            currentKind = null;
        }
        while (i < text.Length)
        {
            var ansi = ExtractAnsiCode(text, i);
            if (ansi is not null) { pendingAnsi.Append(ansi.Code); i += ansi.Length; continue; }
            var end = text.IndexOf('\x1b', i + 1);
            while (end != -1 && AnsiCodeLength(text, end) == 0) end = text.IndexOf('\x1b', end + 1);
            if (end == -1) end = text.Length;
            var chunk = text.Substring(i, end - i);
            var ascii = IsPrintableAscii(chunk);
            foreach (var seg in Graphemes(chunk))
            {
                var isSpace = seg == " ";
                if (!ascii && !isSpace && IsCjkBreak(seg))
                {
                    FlushCurrent();
                    tokens.Add(pendingAnsi + seg);
                    pendingAnsi.Clear();
                    continue;
                }
                var kind = isSpace ? "space" : "word";
                if (current.Length > 0 && currentKind != kind) FlushCurrent();
                if (pendingAnsi.Length > 0) { current.Append(pendingAnsi); pendingAnsi.Clear(); }
                currentKind = kind;
                current.Append(seg);
            }
            i = end;
        }
        if (pendingAnsi.Length > 0)
        {
            if (current.Length > 0) current.Append(pendingAnsi);
            else if (tokens.Count > 0) tokens[^1] += pendingAnsi.ToString();
            else current.Append(pendingAnsi);
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }

    private static bool IsCjkBreak(string seg)
    {
        if (seg.Length == 0) return false;
        var r = Rune.GetRuneAt(seg, 0);
        var v = r.Value;
        return (v >= 0x4e00 && v <= 0x9fff) || (v >= 0x3400 && v <= 0x4dbf) || (v >= 0x3040 && v <= 0x30ff) ||
               (v >= 0xac00 && v <= 0xd7af) || (v >= 0x3100 && v <= 0x312f);
    }

    private static string ExtractAnsiCodes(string str)
    {
        var sb = new StringBuilder();
        var i = str.IndexOf('\x1b');
        while (i != -1)
        {
            var len = AnsiCodeLength(str, i);
            if (len > 0) { sb.Append(str, i, len); i += len; }
            else i++;
            i = str.IndexOf('\x1b', i);
        }
        return sb.ToString();
    }

    public static List<string> WrapTextWithAnsi(string text, int width)
    {
        if (string.IsNullOrEmpty(text)) return new List<string> { "" };
        var inputLines = System.Text.RegularExpressions.Regex.Split(text, "\r\n|\r|\n");
        var result = new List<string>();
        var tracker = new AnsiCodeTracker();
        foreach (var inputLine in inputLines)
        {
            var prefix = result.Count > 0 ? tracker.GetActiveCodes() : "";
            result.AddRange(WrapSingleLine(prefix + inputLine, width, tracker));
            UpdateTrackerFromText(inputLine, tracker);
        }
        return result.Count > 0 ? result : new List<string> { "" };
    }

    private static List<string> WrapSingleLine(string line, int width, AnsiCodeTracker outerTracker)
    {
        if (string.IsNullOrEmpty(line)) return new List<string> { "" };
        if (VisibleWidth(line) <= width) return new List<string> { line };
        var wrapped = new List<string>();
        var tracker = new AnsiCodeTracker();
        var tokens = SplitIntoTokensWithAnsi(line);
        var currentLine = new StringBuilder();
        var currentVisibleLength = 0;
        foreach (var token in tokens)
        {
            var tokenVisibleLength = VisibleWidth(token);
            var isWhitespace = IsWhitespaceToken(token);
            if (tokenVisibleLength > width && !isWhitespace)
            {
                if (currentLine.Length > 0)
                {
                    var trimmed = currentLine.ToString().TrimEnd();
                    var reset = tracker.GetLineEndReset();
                    if (reset.Length > 0) trimmed += reset;
                    wrapped.Add(trimmed);
                    currentLine.Clear();
                    currentVisibleLength = 0;
                }
                var broken = BreakLongWord(token, width, tracker);
                for (var i = 0; i < broken.Count - 1; i++) wrapped.Add(broken[i]);
                currentLine.Clear();
                currentLine.Append(broken[^1]);
                currentVisibleLength = VisibleWidth(currentLine.ToString());
                continue;
            }
            var totalNeeded = currentVisibleLength + tokenVisibleLength;
            if (totalNeeded > width && currentVisibleLength > 0)
            {
                var lineToWrap = currentLine.ToString().TrimEnd();
                if (isWhitespace)
                {
                    lineToWrap += ExtractAnsiCodes(token);
                    UpdateTrackerFromText(token, tracker);
                }
                var lineEndReset = tracker.GetLineEndReset();
                if (lineEndReset.Length > 0) lineToWrap += lineEndReset;
                wrapped.Add(lineToWrap);
                if (isWhitespace)
                {
                    currentLine.Clear();
                    currentLine.Append(tracker.GetActiveCodes());
                    currentVisibleLength = 0;
                    continue;
                }
                currentLine.Clear();
                currentLine.Append(tracker.GetActiveCodes()).Append(token);
                currentVisibleLength = tokenVisibleLength;
            }
            else if (isWhitespace && totalNeeded > width && token.Contains('\x1b'))
            {
                currentLine.Append(ExtractAnsiCodes(token));
            }
            else
            {
                currentLine.Append(token);
                currentVisibleLength += tokenVisibleLength;
            }
            UpdateTrackerFromText(token, tracker);
        }
        if (currentLine.Length > 0) wrapped.Add(currentLine.ToString());
        return wrapped.Count > 0 ? wrapped.Select(l => l.TrimEnd()).ToList() : new List<string> { "" };
    }

    private static List<string> BreakLongWord(string word, int width, AnsiCodeTracker tracker)
    {
        var lines = new List<string>();
        var currentLine = new StringBuilder(tracker.GetActiveCodes());
        var currentWidth = 0;
        var segments = new List<(bool IsAnsi, string Value)>();
        var i = 0;
        while (i < word.Length)
        {
            var ansi = ExtractAnsiCode(word, i);
            if (ansi is not null) { segments.Add((true, ansi.Code)); i += ansi.Length; }
            else
            {
                var end = i;
                while (end < word.Length && ExtractAnsiCode(word, end) is null) end++;
                foreach (var seg in Graphemes(word.Substring(i, end - i))) segments.Add((false, seg));
                i = end;
            }
        }
        foreach (var (isAnsi, value) in segments)
        {
            if (isAnsi)
            {
                currentLine.Append(value);
                tracker.Process(value);
                continue;
            }
            if (value.Length == 0) continue;
            var gw = VisibleWidth(value);
            if (currentWidth + gw > width)
            {
                var lineEndReset = tracker.GetLineEndReset();
                if (lineEndReset.Length > 0) currentLine.Append(lineEndReset);
                lines.Add(currentLine.ToString());
                currentLine.Clear();
                currentLine.Append(tracker.GetActiveCodes());
                currentWidth = 0;
            }
            currentLine.Append(value);
            currentWidth += gw;
        }
        if (currentLine.Length > 0) lines.Add(currentLine.ToString());
        return lines.Count > 0 ? lines : new List<string> { "" };
    }

    public static string CompositeTuiLine(string baseLine, string overlayLine, int startCol, int overlayWidth, int totalWidth)
    {
        if (IsImageLine(baseLine)) return baseLine;
        var afterStart = startCol + overlayWidth;
        var baseSeg = ExtractSegments(baseLine, startCol, afterStart, Math.Max(0, totalWidth - afterStart), true);
        var overlay = SliceWithWidth(overlayLine, 0, overlayWidth, true);
        var beforePad = Math.Max(0, startCol - baseSeg.BeforeWidth);
        var overlayPad = Math.Max(0, overlayWidth - overlay.Width);
        var actualBeforeWidth = Math.Max(startCol, baseSeg.BeforeWidth);
        var actualOverlayWidth = Math.Max(overlayWidth, overlay.Width);
        var afterTarget = Math.Max(0, totalWidth - actualBeforeWidth - actualOverlayWidth);
        var afterPad = Math.Max(0, afterTarget - baseSeg.AfterWidth);
        var result = baseSeg.Before + new string(' ', beforePad) + SegmentReset + overlay.Text + new string(' ', overlayPad) + SegmentReset + baseSeg.After + new string(' ', afterPad);
        return VisibleWidth(result) <= totalWidth ? result : SliceByColumn(result, 0, totalWidth, true);
    }

    public static (string Before, int BeforeWidth, string After, int AfterWidth) ExtractSegments(string line, int beforeEnd, int afterStart, int afterLen, bool strictAfter = false)
    {
        var before = new StringBuilder();
        var after = new StringBuilder();
        var beforeWidth = 0;
        var afterWidth = 0;
        var currentCol = 0;
        var i = 0;
        var pendingAnsiBefore = new StringBuilder();
        var afterStarted = false;
        var afterEnd = afterStart + afterLen;
        var tracker = new AnsiCodeTracker();
        line ??= "";
        while (i < line.Length)
        {
            var ansi = ExtractAnsiCode(line, i);
            if (ansi is not null)
            {
                tracker.Process(ansi.Code);
                if (currentCol < beforeEnd)
                {
                    pendingAnsiBefore.Append(ansi.Code);
                }
                else if (currentCol >= afterStart && currentCol < afterEnd && (afterStarted || ansi.Code.StartsWith("\x1b_", StringComparison.Ordinal)))
                {
                    after.Append(ansi.Code);
                }
                i += ansi.Length;
                continue;
            }
            var textEnd = i;
            while (textEnd < line.Length && ExtractAnsiCode(line, textEnd) is null) textEnd++;
            foreach (var segment in Graphemes(line.Substring(i, textEnd - i)))
            {
                var w = GraphemeWidth(segment);
                if (currentCol < beforeEnd && currentCol + w <= beforeEnd)
                {
                    if (pendingAnsiBefore.Length > 0) { before.Append(pendingAnsiBefore); pendingAnsiBefore.Clear(); }
                    before.Append(segment);
                    beforeWidth += w;
                }
                else if (currentCol >= afterStart && currentCol < afterEnd)
                {
                    var fits = !strictAfter || currentCol + w <= afterEnd;
                    if (fits)
                    {
                        if (!afterStarted) { after.Append(tracker.GetActiveCodes()); afterStarted = true; }
                        after.Append(segment);
                        afterWidth += w;
                    }
                }
                currentCol += w;
                if (afterLen <= 0 ? currentCol >= beforeEnd : currentCol >= afterEnd) break;
            }
            i = textEnd;
            if (afterLen <= 0 ? currentCol >= beforeEnd : currentCol >= afterEnd) break;
        }
        return (before.ToString(), beforeWidth, after.ToString(), afterWidth);
    }

    public static bool IsImageLine(string line) =>
        line.Contains("\x1b_G", StringComparison.Ordinal) || line.Contains("\x1b]1337;File=", StringComparison.Ordinal);
}
