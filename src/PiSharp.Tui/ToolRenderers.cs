using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;
using PiSharp.Core.Themes;
using PiSharp.Core.Terminal;

namespace PiSharp.Tui;

public sealed class ToolRenderResultOptions
{
    public bool Expanded { get; init; }
    public bool IsPartial { get; init; }
}

public sealed class ToolRenderContext
{
    public JsonNode? Args { get; set; }
    public string ToolCallId { get; init; } = "tool";
    public Action Invalidate { get; init; } = () => { };
    public IComponent? LastComponent { get; set; }
    public Dictionary<string, object?> State { get; init; } = new();
    public string Cwd { get; init; } = "";
    public bool ExecutionStarted { get; init; }
    public bool ArgsComplete { get; init; }
    public bool IsPartial { get; set; }
    public bool Expanded { get; set; }
    public bool ShowImages { get; init; }
    public bool IsError { get; set; }
    public double? DurationMs { get; set; }
    public int OutputPad { get; init; }
}

public interface IToolRenderer
{
    IComponent RenderCall(JsonNode? args, Theme theme, ToolRenderContext context);
    IComponent RenderResult(JsonNode? result, ToolRenderResultOptions options, Theme theme, ToolRenderContext context);
}

public sealed class GenericToolRenderer : IToolRenderer
{
    public IComponent RenderCall(JsonNode? args, Theme theme, ToolRenderContext context)
    {
        var text = context.LastComponent as Text ?? new Text("", 0, 0);
        text.SetText(ToolRenderers.FormatToolCallWithArgs(context.ToolCallId, args, theme, context.Expanded));
        return text;
    }
    public IComponent RenderResult(JsonNode? result, ToolRenderResultOptions options, Theme theme, ToolRenderContext context)
    {
        var text = context.LastComponent as Text ?? new Text("", 0, 0);
        var output = ToolRenderers.GetTextOutput(result, context.ShowImages);
        text.SetText(output);
        return text;
    }
}

public static class ToolRenderers
{
    public const int DefaultMaxLines = 2000;
    public const int DefaultMaxBytes = 50 * 1024;

    public static IToolRenderer? Get(string name) => name switch
    {
        "read" => new ReadRenderer(),
        "bash" => new ShellRenderer("$"),
        "powershell" => new ShellRenderer("PS>"),
        "edit" => new EditRenderer(),
        "write" => new WriteRenderer(),
        "grep" => new GrepRenderer(),
        "find" => new FindRenderer(),
        "ls" => new LsRenderer(),
        _ => null,
    };

    public static string Str(JsonNode? args, string name)
    {
        if (args is not JsonObject o || !o.TryGetPropertyValue(name, out var node)) return "";
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return "";
    }
    public static bool HasString(JsonNode? args, string name, out string value)
    {
        value = "";
        if (args is not JsonObject o || !o.TryGetPropertyValue(name, out var node)) return false;
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) { value = s; return true; }
        return false;
    }
    private static int? GetInt(JsonNode? args, string name)
    {
        if (args is not JsonObject o || !o.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (int)d;
        }
        return null;
    }
    public static string ReplaceTabs(string s) => s.Replace("\t", "   ");
    public static string NormalizeDisplayText(string s) => s.Replace("\r", "");
    public static string StripAnsi(string s) => Regex.Replace(s ?? "", @"\x1b(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07\x1b]*(?:\x07|\x1b\\)|_[^\x1b]*\x1b\\)", "");
    public static string SanitizeBinaryOutput(string s) => Regex.Replace(s ?? "", @"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]", "");
    public static string ShortenHomePath(string path)
    {
        var home = PiPaths.HomeDirectory;
        if (string.IsNullOrEmpty(home) || !Path.IsPathRooted(path) || !PiPaths.IsPathWithin(home, path)) return path;
        var rel = Path.GetRelativePath(home, path);
        return rel == "." ? "~" : "~" + Path.DirectorySeparatorChar + rel;
    }
    public static int? JIntX(JsonObject? o, string key)
    {
        if (o is null || o[key] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (int)d;
        return null;
    }
    public static string FormatSize(int bytes) =>
        bytes < 1024 ? $"{bytes}B" :
        bytes < 1024 * 1024 ? $"{(bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)}KB" :
        $"{(bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture)}MB";

    public static string FormatReadLineRange(JsonNode? offsetNode, JsonNode? limitNode)
    {
        var offset = ParseNum(offsetNode); var limit = ParseNum(limitNode);
        if (offsetNode is null && limitNode is null) return "";
        if (offsetNode is not null && offset is null) return "";
        var start = offset ?? 1;
        if (limitNode is null) return $":{start}";
        if (limit is null) return "";
        var end = start + limit - 1;
        return $":{start}{(end != 0 ? $"-{end}" : "")}";
    }
    private static double? ParseNum(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return double.IsFinite(d) ? d : null;
            if (v.TryGetValue<string>(out var s) && s.Trim() != "" && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return double.IsFinite(parsed) ? parsed : null;
        }
        return null;
    }

    public static string GetTextOutput(JsonNode? result, bool showImages)
    {
        if (result is not JsonObject o || o["content"] is not JsonArray content) return "";
        var textBlocks = content.OfType<JsonObject>().Where(c => PiJson.Str(c, "type") == "text").ToList();
        var imageBlocks = content.OfType<JsonObject>().Where(c => PiJson.Str(c, "type") == "image").ToList();
        var output = string.Join("\n", textBlocks.Select(c => SanitizeBinaryOutput(StripAnsi(PiJson.Str(c, "text") ?? "")).Replace("\r", "")));
        var caps = TerminalImage.GetCapabilities();
        if (imageBlocks.Count > 0 && (string.IsNullOrEmpty(caps.Images) || !showImages))
        {
            var indicators = imageBlocks.Select(img =>
            {
                var mime = PiJson.Str(img, "mimeType") ?? "image/unknown";
                var data = PiJson.Str(img, "data");
                var dims = !string.IsNullOrEmpty(data) ? TerminalImage.GetImageDimensions(data!, mime) : null;
                return TerminalImage.ImageFallback(mime, dims);
            });
            var ind = string.Join("\n", indicators);
            output = output.Length > 0 ? output + "\n" + ind : ind;
        }
        return output;
    }

    public static string FormatToolCallWithArgs(string title, JsonNode? args, Theme theme, bool expanded)
    {
        var header = theme.Fg("toolTitle", theme.Bold(title));
        if (args is null) return header;
        var entries = new List<(string Key, JsonNode? Value)>();
        if (args is JsonObject o) foreach (var kv in o) entries.Add((kv.Key, kv.Value));
        else entries.Add(("args", args));
        if (entries.Count == 0) return header;
        if (expanded)
        {
            var lines = entries.Select(e =>
            {
                var text = e.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : (e.Value?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) ?? "null");
                text = ReplaceTabs(text).Replace("\r", "").Replace("\n", "\n    ");
                return $"  {e.Key}: {text}";
            });
            return header + "\n" + theme.Fg("muted", string.Join("\n", lines));
        }
        var pairs = string.Join(" ", entries.Select(e => $"{e.Key}={e.Value?.ToJsonString() ?? "null"}"));
        var preview = pairs.Length > 100 ? pairs[..97] + "..." : pairs;
        return header + " " + theme.Fg("muted", preview);
    }

    public static string FormatToolDuration(double ms)
    {
        var seconds = ms / 1000.0;
        if (seconds < 60) return seconds.ToString("0.0", CultureInfo.InvariantCulture) + "s";
        var total = (int)Math.Floor(seconds);
        var minutes = total / 60; var rem = total % 60;
        if (minutes < 60) return $"{minutes}m {rem}s";
        return $"{minutes / 60}h {minutes % 60}m {rem}s";
    }

    public static string InvalidArgText(Theme theme) => theme.Fg("error", "[invalid arg]");

    public static string KeyText(string keybinding)
    {
        var keys = TuiKeybindings.GetKeys(keybinding);
        if (keys.Length == 0) return "";
        return FormatKeyText(string.Join("/", keys));
    }
    public static string FormatKeyText(string key) => string.Join("/", key.Split('/').Select(k => string.Join("+", k.Split('+').Select(p => p))));
    public static string KeyHint(string keybinding, string description) =>
        ThemeLibrary.GlobalTheme!.Fg("dim", KeyText(keybinding)) + ThemeLibrary.GlobalTheme.Fg("muted", $" {description}");

    public static string RenderToolPath(string? rawPath, Theme theme, string cwd, string? emptyFallback = null)
    {
        if (rawPath is null) return InvalidArgText(theme);
        var value = rawPath.Length == 0 ? emptyFallback : rawPath;
        if (string.IsNullOrEmpty(value)) return theme.Fg("toolOutput", "...");
        var styled = theme.Fg("accent", ShortenHomePath(value!));
        if (TerminalImage.GetCapabilities().Hyperlinks != true) return styled;
        var absolute = Path.GetFullPath(Path.IsPathRooted(value!) ? value! : Path.Combine(cwd, value!));
        return TerminalImage.Hyperlink(styled, new Uri(absolute).AbsoluteUri);
    }

    public static string RenderDiff(string diffText)
    {
        var theme = ThemeLibrary.GlobalTheme!;
        var lines = diffText.Split('\n');
        var result = new List<string>();
        var i = 0;
        (string Prefix, string LineNum, string Content)? Parse(string line)
        {
            var m = Regex.Match(line, @"^([+\-\s])(\s*\d*)\s(.*)$");
            if (!m.Success) return null;
            return (m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value);
        }
        while (i < lines.Length)
        {
            var parsed = Parse(lines[i]);
            if (parsed is null) { result.Add(theme.Fg("toolDiffContext", lines[i])); i++; continue; }
            if (parsed.Value.Prefix == "-")
            {
                var removed = new List<(string LineNum, string Content)>();
                while (i < lines.Length) { var p = Parse(lines[i]); if (p is null || p.Value.Prefix != "-") break; removed.Add((p.Value.LineNum, p.Value.Content)); i++; }
                var added = new List<(string LineNum, string Content)>();
                while (i < lines.Length) { var p = Parse(lines[i]); if (p is null || p.Value.Prefix != "+") break; added.Add((p.Value.LineNum, p.Value.Content)); i++; }
                if (removed.Count == 1 && added.Count == 1)
                {
                    var (rl, al) = RenderIntraLineDiff(ReplaceTabs(removed[0].Content), ReplaceTabs(added[0].Content));
                    result.Add(theme.Fg("toolDiffRemoved", $"-{removed[0].LineNum} {rl}"));
                    result.Add(theme.Fg("toolDiffAdded", $"+{added[0].LineNum} {al}"));
                }
                else
                {
                    foreach (var r in removed) result.Add(theme.Fg("toolDiffRemoved", $"-{r.LineNum} {ReplaceTabs(r.Content)}"));
                    foreach (var a in added) result.Add(theme.Fg("toolDiffAdded", $"+{a.LineNum} {ReplaceTabs(a.Content)}"));
                }
            }
            else if (parsed.Value.Prefix == "+") { result.Add(theme.Fg("toolDiffAdded", $"+{parsed.Value.LineNum} {ReplaceTabs(parsed.Value.Content)}")); i++; }
            else { result.Add(theme.Fg("toolDiffContext", $" {parsed.Value.LineNum} {ReplaceTabs(parsed.Value.Content)}")); i++; }
        }
        return string.Join("\n", result);
    }

    private static (string RemovedLine, string AddedLine) RenderIntraLineDiff(string oldContent, string newContent)
    {
        var theme = ThemeLibrary.GlobalTheme!;
        var indent = 0;
        while (indent < oldContent.Length && indent < newContent.Length && oldContent[indent] == newContent[indent] && char.IsWhiteSpace(oldContent[indent])) indent++;
        var commonIndent = oldContent[..indent];
        var a = TokenizeWords(oldContent[indent..]);
        var b = TokenizeWords(newContent[indent..]);
        var lcs = LcsTable(a, b);
        var removed = new StringBuilder(commonIndent);
        var added = new StringBuilder(commonIndent);
        var firstRemoved = true; var firstAdded = true;
        var ai = 0; var bi = 0;
        while (ai < a.Count || bi < b.Count)
        {
            if (ai < a.Count && bi < b.Count && a[ai] == b[bi])
            {
                removed.Append(a[ai]); added.Append(b[bi]); ai++; bi++;
            }
            else if (ai < a.Count && (bi >= b.Count || lcs[ai + 1, bi] >= lcs[ai, bi + 1]))
            {
                var value = a[ai++];
                if (firstRemoved)
                {
                    var m = Regex.Match(value, @"^(\s*)");
                    var ws = m.Groups[1].Value;
                    removed.Append(ws);
                    value = value[ws.Length..];
                    firstRemoved = false;
                }
                if (value.Length > 0) removed.Append(theme.Inverse(value));
            }
            else
            {
                var value = b[bi++];
                if (firstAdded)
                {
                    var m = Regex.Match(value, @"^(\s*)");
                    var ws = m.Groups[1].Value;
                    added.Append(ws);
                    value = value[ws.Length..];
                    firstAdded = false;
                }
                if (value.Length > 0) added.Append(theme.Inverse(value));
            }
        }
        return (removed.ToString(), added.ToString());
    }

    private static List<string> TokenizeWords(string text) =>
        Regex.Matches(text, @"\s+|[^\s]+").Select(m => m.Value).ToList();

    private static int[,] LcsTable(List<string> a, List<string> b)
    {
        var n = a.Count; var m = b.Count;
        var t = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                t[i, j] = a[i] == b[j] ? t[i + 1, j + 1] + 1 : Math.Max(t[i + 1, j], t[i, j + 1]);
        return t;
    }

    public static string PrependSpacerLines(Container container) => "";
}

public sealed class VisualLinePreview : ComponentBase
{
    private readonly string _text;
    private readonly int _maxVisualLines;
    private readonly string _keep;
    private readonly Func<int, string> _formatHint;
    public VisualLinePreview(string text, int maxVisualLines, string keep, Func<int, string> formatHint)
    { _text = text; _maxVisualLines = maxVisualLines; _keep = keep; _formatHint = formatHint; }
    public override IReadOnlyList<string> Render(int width)
    {
        if (string.IsNullOrEmpty(_text)) return Array.Empty<string>();
        var tempText = new Text(_text, 0, 0);
        var all = tempText.Render(width).ToList();
        if (all.Count <= _maxVisualLines) return all;
        var truncated = _keep == "start" ? all.Take(_maxVisualLines).ToList() : all.Skip(all.Count - _maxVisualLines).ToList();
        var skipped = all.Count - _maxVisualLines;
        var hint = AnsiWidth.TruncateToWidth(_formatHint(skipped), width, "...");
        if (_keep == "start") truncated.Add(hint); else truncated.Insert(0, hint);
        return truncated;
    }
}

sealed class ReadRenderer : IToolRenderer
{
    private static string RawPath(JsonNode? args) => ToolRenderers.HasString(args, "file_path", out var fp) ? fp : ToolRenderers.Str(args, "path");

    private static string FormatCall(JsonNode? args, Theme theme, string cwd)
    {
        var path = RawPath(args);
        var pathDisplay = ToolRenderers.RenderToolPath(path == "" && !ToolRenderers.HasString(args, "path", out _) && !ToolRenderers.HasString(args, "file_path", out _) ? "" : path, theme, cwd);
        var range = ToolRenderers.FormatReadLineRange(GetProp(args, "offset"), GetProp(args, "limit"));
        var rangeStyled = range.Length > 0 ? theme.Fg("warning", range) : "";
        return $"{theme.Fg("toolTitle", theme.Bold("read"))} {pathDisplay}{rangeStyled}";
    }
    private static JsonNode? GetProp(JsonNode? obj, string key) => obj is JsonObject o && o.TryGetPropertyValue(key, out var n) ? n : null;

    public IComponent RenderCall(JsonNode? args, Theme theme, ToolRenderContext context)
    {
        var text = context.LastComponent as Text ?? new Text("", 0, 0);
        text.SetText(FormatCall(args, theme, context.Cwd));
        return text;
    }

    public IComponent RenderResult(JsonNode? result, ToolRenderResultOptions options, Theme theme, ToolRenderContext context)
    {
        var text = context.LastComponent as Text ?? new Text("", 0, 0);
        var details = result is JsonObject ro ? ro["details"] as JsonObject : null;
        var unsupported = details is not null ? PiJson.Str(details, "imageUnsupportedByModel") : null;
        var imageWarning = unsupported is not null ? $"\n{theme.Fg("warning", $"[{unsupported} does not support images; it saw a placeholder instead]")}" : "";
        if (!options.Expanded && !context.IsError) { text.SetText(imageWarning); return text; }
        var output = ToolRenderers.GetTextOutput(result, context.ShowImages);
        var lines = output.Split('\n').ToList();
        while (lines.Count > 0 && lines[^1] == "") lines.RemoveAt(lines.Count - 1);
        var maxLines = options.Expanded ? lines.Count : 10;
        var displayLines = lines.Take(maxLines).ToList();
        var remaining = lines.Count - maxLines;
        var sb = new StringBuilder();
        sb.Append('\n');
        sb.Append(string.Join("\n", displayLines.Select(l => theme.Fg("toolOutput", ToolRenderers.ReplaceTabs(l)))));
        if (remaining > 0) sb.Append($"{theme.Fg("muted", $"\n... ({remaining} more lines,")} {ToolRenderers.KeyHint("app.tools.expand", "to expand")}{theme.Fg("muted", ")")}");
        if (details?["truncation"] is JsonObject trunc && trunc["truncated"]?.GetValue<bool>() == true)
        {
            if (trunc["firstLineExceedsLimit"]?.GetValue<bool>() == true)
                sb.Append($"\n{theme.Fg("warning", $"[First line exceeds {ToolRenderers.FormatSize(ToolRenderers.JIntX(trunc, "maxBytes") ?? ToolRenderers.DefaultMaxBytes)} limit]")}");
            else if (PiJson.Str(trunc, "truncatedBy") == "lines")
                sb.Append($"\n{theme.Fg("warning", $"[Truncated: showing {ToolRenderers.JIntX(trunc, "outputLines")} of {ToolRenderers.JIntX(trunc, "totalLines")} lines ({ToolRenderers.JIntX(trunc, "maxLines") ?? ToolRenderers.DefaultMaxLines} line limit)]")}");
            else
                sb.Append($"\n{theme.Fg("warning", $"[Truncated: {ToolRenderers.JIntX(trunc, "outputLines")} lines shown ({ToolRenderers.FormatSize(ToolRenderers.JIntX(trunc, "maxBytes") ?? ToolRenderers.DefaultMaxBytes)} limit)]")}");
        }
        sb.Append(imageWarning);
        text.SetText(sb.ToString());
        return text;
    }
}

sealed class ShellRenderer : IToolRenderer
{
    private readonly string _prompt;
    public ShellRenderer(string prompt) { _prompt = prompt; }
    private string FormatCall(JsonNode? args, Theme theme)
    {
        var hasCommand = ToolRenderers.HasString(args, "command", out var command);
        var timeout = args is JsonObject o && o["timeout"] is JsonValue tv && tv.TryGetValue<double>(out var td) ? td : (double?)null;
        var timeoutSuffix = timeout is not null && timeout.Value != 0 ? theme.Fg("muted", $" (timeout {timeout.Value.ToString("0.##", CultureInfo.InvariantCulture)}s)") : "";
        string commandDisplay;
        if (!hasCommand && args is JsonObject ao && ao.TryGetPropertyValue("command", out var cn) && cn is not null && cn is not JsonValue) commandDisplay = ToolRenderers.InvalidArgText(theme);
        else if (string.IsNullOrEmpty(command)) commandDisplay = theme.Fg("toolOutput", "...");
        else commandDisplay = command;
        return theme.Fg("toolTitle", theme.Bold($"{_prompt} {commandDisplay}")) + timeoutSuffix;
    }
    public IComponent RenderCall(JsonNode? args, Theme theme, ToolRenderContext context)
    {
        var text = context.LastComponent as Text ?? new Text("", 0, 0);
        text.SetText(FormatCall(args, theme));
        return text;
    }
    public IComponent RenderResult(JsonNode? result, ToolRenderResultOptions options, Theme theme, ToolRenderContext context)
    {
        var component = context.LastComponent as Container ?? new Container();
        component.Clear();
        var output = ToolRenderers.GetTextOutput(result, context.ShowImages).Trim();
        var ro = result as JsonObject;
        var details = ro?["details"] as JsonObject;
        var truncation = details?["truncation"] as JsonObject;
        var fullOutputPath = details is not null ? PiJson.Str(details, "fullOutputPath") : null;
        var fullOutputError = details is not null ? PiJson.Str(details, "fullOutputError") : null;
        var footerMarker = fullOutputPath ?? fullOutputError;
        if (!options.IsPartial && truncation?["truncated"]?.GetValue<bool>() == true && !string.IsNullOrEmpty(footerMarker) && output.EndsWith("]", StringComparison.Ordinal))
        {
            var footerStart = output.LastIndexOf("\n\n[", StringComparison.Ordinal);
            if (footerStart != -1 && output[footerStart..].Contains(footerMarker!, StringComparison.Ordinal)) output = output[..footerStart].TrimEnd();
        }
        if (!string.IsNullOrEmpty(output))
        {
            var styled = string.Join("\n", output.Split('\n').Select(l => theme.Fg("toolOutput", l)));
            if (options.Expanded) component.AddChild(new Text("\n" + styled, 0, 0));
            else
            {
                component.AddChild(new Spacer(1));
                component.AddChild(new VisualLinePreview(styled, 5, "end", hidden => theme.Fg("muted", $"... ({hidden} earlier lines,") + $" {ToolRenderers.KeyHint("app.tools.expand", "to expand")}{theme.Fg("muted", ")")}"));
            }
        }
        if (truncation?["truncated"]?.GetValue<bool>() == true || !string.IsNullOrEmpty(fullOutputPath) || !string.IsNullOrEmpty(fullOutputError))
        {
            var warnings = new List<string>();
            if (!string.IsNullOrEmpty(fullOutputPath)) warnings.Add($"Full output: {fullOutputPath}");
            else if (!string.IsNullOrEmpty(fullOutputError)) warnings.Add($"Could not save the full output: {fullOutputError}");
            if (truncation?["truncated"]?.GetValue<bool>() == true)
            {
                if (PiJson.Str(truncation, "truncatedBy") == "lines") warnings.Add($"Truncated: showing {ToolRenderers.JIntX(truncation, "outputLines")} of {ToolRenderers.JIntX(truncation, "totalLines")} lines");
                else warnings.Add($"Truncated: {ToolRenderers.JIntX(truncation, "outputLines")} lines shown ({ToolRenderers.FormatSize(ToolRenderers.JIntX(truncation, "maxBytes") ?? ToolRenderers.DefaultMaxBytes)} limit)");
            }
            component.AddChild(new Text($"\n{theme.Fg("warning", $"[{string.Join(". ", warnings)}]")}", 0, 0));
        }
        if (!options.IsPartial && !context.IsError && context.DurationMs is double dur)
            component.AddChild(new Text($"\n{theme.Fg("muted", $"Took {ToolRenderers.FormatToolDuration(dur)}")}", 0, 0));
        return component;
    }
}

sealed class EditRenderer : IToolRenderer
{
    private sealed class EditCallComponent : Box
    {
        public string? PreviewDiff { get; set; }
        public string? PreviewError { get; set; }
        public bool HasPreview => PreviewDiff is not null || PreviewError is not null;
        public string? PreviewArgsKey { get; set; }
        public bool SettledError { get; set; }
        public EditCallComponent() : base(1, 1, s => s) { }
    }
    private static string RawPath(JsonNode? args) => ToolRenderers.HasString(args, "path", out var p) ? p : ToolRenderers.Str(args, "file_path");
    private static string FormatCall(JsonNode? args, Theme theme, string cwd)
    {
        var path = RawPath(args);
        var pathDisplay = ToolRenderers.RenderToolPath(ToolRenderers.HasString(args, "path", out _) || ToolRenderers.HasString(args, "file_path", out _) ? path : "", theme, cwd);
        return $"{theme.Fg("toolTitle", theme.Bold("edit"))} {pathDisplay}";
    }
    private static EditCallComponent GetCallComponent(ToolRenderContext context)
    {
        if (context.LastComponent is EditCallComponent c) { context.State["callComponent"] = c; return c; }
        if (context.State.TryGetValue("callComponent", out var existing) && existing is EditCallComponent ec) return ec;
        var created = new EditCallComponent();
        context.State["callComponent"] = created;
        return created;
    }
    private static EditCallComponent Build(EditCallComponent component, JsonNode? args, Theme theme, string cwd, int outputPad)
    {
        component.SetBgFn(s => component.HasPreview ? (component.PreviewError is not null ? theme.Bg("toolErrorBg", s) : theme.Bg("toolSuccessBg", s)) : (component.SettledError ? theme.Bg("toolErrorBg", s) : theme.Bg("toolPendingBg", s)));
        component.SetPaddingX(outputPad);
        component.Clear();
        component.AddChild(new Text(FormatCall(args, theme, cwd), 0, 0));
        if (component.HasPreview)
        {
            var body = component.PreviewError is not null ? theme.Fg("error", component.PreviewError) : ToolRenderers.RenderDiff(component.PreviewDiff!);
            component.AddChild(new Spacer(1));
            component.AddChild(new Text(body, 0, 0));
        }
        return component;
    }
    public IComponent RenderCall(JsonNode? args, Theme theme, ToolRenderContext context)
    {
        var component = GetCallComponent(context);
        component.PreviewArgsKey ??= args?.ToJsonString();
        return Build(component, args, theme, context.Cwd, context.OutputPad);
    }
    public IComponent RenderResult(JsonNode? result, ToolRenderResultOptions options, Theme theme, ToolRenderContext context)
    {
        EditCallComponent? call = context.State.TryGetValue("callComponent", out var cc) && cc is EditCallComponent c0 ? c0 : null;
        var ro = result as JsonObject;
        var details = ro?["details"] as JsonObject;
        var resultDiff = context.IsError ? null : details is not null ? PiJson.Str(details, "diff") : null;
        if (call is not null)
        {
            var changed = false;
            if (!string.IsNullOrEmpty(resultDiff)) { if (call.PreviewDiff != resultDiff) { call.PreviewDiff = resultDiff; call.PreviewError = null; changed = true; } }
            if (call.SettledError != context.IsError) { call.SettledError = context.IsError; changed = true; }
            if (changed) Build(call, context.Args, theme, context.Cwd, context.OutputPad);
        }
        string? output = null;
        if (context.IsError)
        {
            var errorText = ro?["content"] is JsonArray arr ? string.Join("\n", arr.OfType<JsonObject>().Where(x => PiJson.Str(x, "type") == "text").Select(x => PiJson.Str(x, "text") ?? "")) : "";
            if (!string.IsNullOrEmpty(errorText) && errorText != call?.PreviewError) output = theme.Fg("error", errorText);
        }
        else if (!string.IsNullOrEmpty(resultDiff) && resultDiff != call?.PreviewDiff) output = ToolRenderers.RenderDiff(resultDiff!);
        var container = context.LastComponent as Container ?? new Container();
        container.Clear();
        if (output is not null)
        {
            container.AddChild(new Spacer(1));
            container.AddChild(new Text(output, context.OutputPad, 0));
        }
        return container;
    }
}

sealed class WriteRenderer : IToolRenderer
{
    private static string FormatCall(JsonNode? args, ToolRenderResultOptions options, Theme theme, string cwd)
    {
        var rawPath = ToolRenderers.HasString(args, "file_path", out var fp) ? fp : ToolRenderers.Str(args, "path");
        var hasContent = ToolRenderers.HasString(args, "content", out var fileContent);
        var hasPath = ToolRenderers.HasString(args, "path", out _) || ToolRenderers.HasString(args, "file_path", out _);
        var pathDisplay = ToolRenderers.RenderToolPath(hasPath ? rawPath : "", theme, cwd);
        var text = $"{theme.Fg("toolTitle", theme.Bold("write"))} {pathDisplay}";
        if (!hasContent && args is JsonObject ao && ao.TryGetPropertyValue("content", out var cn) && cn is not null && cn is not JsonValue)
            text += $"\n\n{theme.Fg("error", "[invalid content arg - expected string]")}";
        else if (!string.IsNullOrEmpty(fileContent))
        {
            var renderedLines = ToolRenderers.NormalizeDisplayText(fileContent).Split('\n');
            var lines = renderedLines.ToList();
            while (lines.Count > 0 && lines[^1] == "") lines.RemoveAt(lines.Count - 1);
            var total = lines.Count;
            var maxLines = options.Expanded ? lines.Count : 10;
            var display = lines.Take(maxLines).ToList();
            var remaining = lines.Count - maxLines;
            text += $"\n\n{string.Join("\n", display.Select(l => theme.Fg("toolOutput", ToolRenderers.ReplaceTabs(l))))}";
            if (remaining > 0) text += $"{theme.Fg("muted", $"\n... ({remaining} more lines, {total} total,")} {ToolRenderers.KeyHint("app.tools.expand", "to expand")}{theme.Fg("muted", ")")}";
        }
        return text;
    }
    public IComponent RenderCall(JsonNode? args, Theme theme, ToolRenderContext context)
    {
        var text = context.LastComponent as Text ?? new Text("", 0, 0);
        text.SetText(FormatCall(args, new ToolRenderResultOptions { Expanded = context.Expanded, IsPartial = context.IsPartial }, theme, context.Cwd));
        return text;
    }
    public IComponent RenderResult(JsonNode? result, ToolRenderResultOptions options, Theme theme, ToolRenderContext context)
    {
        var ro = result as JsonObject;
        var isError = context.IsError || ro?["isError"]?.GetValue<bool>() == true;
        string? output = null;
        if (isError)
        {
            var textOut = ro?["content"] is JsonArray arr ? string.Join("\n", arr.OfType<JsonObject>().Where(x => PiJson.Str(x, "type") == "text").Select(x => PiJson.Str(x, "text") ?? "")) : "";
            if (!string.IsNullOrEmpty(textOut)) output = $"\n{theme.Fg("error", textOut)}";
        }
        if (output is null)
        {
            var container = context.LastComponent as Container ?? new Container();
            container.Clear();
            return container;
        }
        var text = context.LastComponent as Text ?? new Text("", 0, 0);
        text.SetText(output);
        return text;
    }
}

abstract class TextListRendererBase : IToolRenderer
{
    protected abstract string FormatCall(JsonNode? args, Theme theme, string cwd);
    protected abstract string FormatResultText(JsonNode? result, ToolRenderResultOptions options, Theme theme, bool showImages, out string? warning);
    public IComponent RenderCall(JsonNode? args, Theme theme, ToolRenderContext context)
    {
        var text = context.LastComponent as Text ?? new Text("", 0, 0);
        text.SetText(FormatCall(args, theme, context.Cwd));
        return text;
    }
    public IComponent RenderResult(JsonNode? result, ToolRenderResultOptions options, Theme theme, ToolRenderContext context)
    {
        var text = context.LastComponent as Text ?? new Text("", 0, 0);
        var body = FormatResultText(result, options, theme, context.ShowImages, out var warning);
        text.SetText(body + warning);
        return text;
    }
    protected static string RenderOutput(string output, int maxLines, Theme theme)
    {
        if (string.IsNullOrEmpty(output)) return "";
        var lines = output.Split('\n');
        var max = maxLines;
        var display = lines.Take(max).ToList();
        var remaining = lines.Length - max;
        var text = $"\n{string.Join("\n", display.Select(l => theme.Fg("toolOutput", l)))}";
        if (remaining > 0) text += $"{theme.Fg("muted", $"\n... ({remaining} more lines,")} {ToolRenderers.KeyHint("app.tools.expand", "to expand")}{theme.Fg("muted", ")")}";
        return text;
    }
}

sealed class GrepRenderer : TextListRendererBase
{
    protected override string FormatCall(JsonNode? args, Theme theme, string cwd)
    {
        var hasPattern = ToolRenderers.HasString(args, "pattern", out var pattern);
        var hasPath = ToolRenderers.HasString(args, "path", out var rawPath);
        var path = hasPath ? ToolRenderers.ShortenHomePath(rawPath.Length == 0 ? "." : rawPath) : null;
        var glob = ToolRenderers.HasString(args, "glob", out var g) ? g : null;
        var limit = args is JsonObject o && o["limit"] is JsonValue lv && lv.TryGetValue<double>(out var ld) ? ld : (double?)null;
        var invalid = ToolRenderers.InvalidArgText(theme);
        var text = theme.Fg("toolTitle", theme.Bold("grep")) + " " + (!hasPattern ? invalid : theme.Fg("accent", $"/{(string.IsNullOrEmpty(pattern) ? "" : pattern)}/")) + theme.Fg("toolOutput", $" in {(path is null ? invalid : path)}");
        if (!string.IsNullOrEmpty(glob)) text += theme.Fg("toolOutput", $" ({glob})");
        if (limit is not null) text += theme.Fg("toolOutput", $" limit {limit.Value.ToString("0.##", CultureInfo.InvariantCulture)}");
        return text;
    }
    protected override string FormatResultText(JsonNode? result, ToolRenderResultOptions options, Theme theme, bool showImages, out string? warning)
    {
        var output = ToolRenderers.GetTextOutput(result, showImages).Trim();
        var text = RenderOutput(output, options.Expanded ? int.MaxValue : 15, theme);
        warning = null;
        var details = (result as JsonObject)?["details"] as JsonObject;
        var matchLimit = details is not null && details["matchLimitReached"] is JsonValue m ? m.ToJsonString() : null;
        var trunc = details?["truncation"] as JsonObject;
        var linesTruncated = details?["linesTruncated"]?.GetValue<bool>() == true;
        if (matchLimit is not null || trunc?["truncated"]?.GetValue<bool>() == true || linesTruncated)
        {
            var warnings = new List<string>();
            if (matchLimit is not null) warnings.Add($"{matchLimit} matches limit");
            if (trunc?["truncated"]?.GetValue<bool>() == true) warnings.Add($"{ToolRenderers.FormatSize(ToolRenderers.JIntX(trunc, "maxBytes") ?? ToolRenderers.DefaultMaxBytes)} limit");
            if (linesTruncated) warnings.Add("some lines truncated");
            warning = $"\n{theme.Fg("warning", $"[Truncated: {string.Join(", ", warnings)}]")}";
        }
        return text;
    }
}

sealed class FindRenderer : TextListRendererBase
{
    protected override string FormatCall(JsonNode? args, Theme theme, string cwd)
    {
        var hasPattern = ToolRenderers.HasString(args, "pattern", out var pattern);
        var hasPath = ToolRenderers.HasString(args, "path", out var rawPath);
        var path = hasPath ? ToolRenderers.ShortenHomePath(rawPath.Length == 0 ? "." : rawPath) : null;
        var limit = args is JsonObject o && o["limit"] is JsonValue lv && lv.TryGetValue<double>(out var ld) ? ld : (double?)null;
        var invalid = ToolRenderers.InvalidArgText(theme);
        var text = theme.Fg("toolTitle", theme.Bold("find")) + " " + (!hasPattern ? invalid : theme.Fg("accent", string.IsNullOrEmpty(pattern) ? "" : pattern)) + theme.Fg("toolOutput", $" in {(path is null ? invalid : path)}");
        if (limit is not null) text += theme.Fg("toolOutput", $" (limit {limit.Value.ToString("0.##", CultureInfo.InvariantCulture)})");
        return text;
    }
    protected override string FormatResultText(JsonNode? result, ToolRenderResultOptions options, Theme theme, bool showImages, out string? warning)
    {
        var output = ToolRenderers.GetTextOutput(result, showImages).Trim();
        var text = RenderOutput(output, options.Expanded ? int.MaxValue : 20, theme);
        warning = null;
        var details = (result as JsonObject)?["details"] as JsonObject;
        var resultLimit = details is not null && details["resultLimitReached"] is JsonValue v ? v.ToJsonString() : null;
        var trunc = details?["truncation"] as JsonObject;
        if (resultLimit is not null || trunc?["truncated"]?.GetValue<bool>() == true)
        {
            var warnings = new List<string>();
            if (resultLimit is not null) warnings.Add($"{resultLimit} results limit");
            if (trunc?["truncated"]?.GetValue<bool>() == true) warnings.Add($"{ToolRenderers.FormatSize(ToolRenderers.JIntX(trunc, "maxBytes") ?? ToolRenderers.DefaultMaxBytes)} limit");
            warning = $"\n{theme.Fg("warning", $"[Truncated: {string.Join(", ", warnings)}]")}";
        }
        return text;
    }
}

sealed class LsRenderer : TextListRendererBase
{
    protected override string FormatCall(JsonNode? args, Theme theme, string cwd)
    {
        var hasPath = ToolRenderers.HasString(args, "path", out var rawPath);
        var pathDisplay = ToolRenderers.RenderToolPath(hasPath ? rawPath : "", theme, cwd, ".");
        var limit = args is JsonObject o && o["limit"] is JsonValue lv && lv.TryGetValue<double>(out var ld) ? ld : (double?)null;
        var text = $"{theme.Fg("toolTitle", theme.Bold("ls"))} {pathDisplay}";
        if (limit is not null) text += theme.Fg("toolOutput", $" (limit {limit.Value.ToString("0.##", CultureInfo.InvariantCulture)})");
        return text;
    }
    protected override string FormatResultText(JsonNode? result, ToolRenderResultOptions options, Theme theme, bool showImages, out string? warning)
    {
        var output = ToolRenderers.GetTextOutput(result, showImages).Trim();
        var text = RenderOutput(output, options.Expanded ? int.MaxValue : 20, theme);
        warning = null;
        var details = (result as JsonObject)?["details"] as JsonObject;
        var entryLimit = details is not null && details["entryLimitReached"] is JsonValue v ? v.ToJsonString() : null;
        var trunc = details?["truncation"] as JsonObject;
        if (entryLimit is not null || trunc?["truncated"]?.GetValue<bool>() == true)
        {
            var warnings = new List<string>();
            if (entryLimit is not null) warnings.Add($"{entryLimit} entries limit");
            if (trunc?["truncated"]?.GetValue<bool>() == true) warnings.Add($"{ToolRenderers.FormatSize(ToolRenderers.JIntX(trunc, "maxBytes") ?? ToolRenderers.DefaultMaxBytes)} limit");
            warning = $"\n{theme.Fg("warning", $"[Truncated: {string.Join(", ", warnings)}]")}";
        }
        return text;
    }
}
