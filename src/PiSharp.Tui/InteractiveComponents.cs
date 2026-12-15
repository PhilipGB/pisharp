using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;
using PiSharp.Core.Themes;

namespace PiSharp.Tui;

public static class InteractiveTheme
{
    public static Theme T => ThemeLibrary.GlobalTheme ?? throw new InvalidOperationException("Theme not initialized");
    public static MarkdownTheme GetMarkdownTheme() => new()
    {
        Heading = text => T.Fg("mdHeading", text),
        Link = text => T.Fg("mdLink", text),
        LinkUrl = text => T.Fg("mdLinkUrl", text),
        Code = text => T.Fg("mdCode", text),
        CodeBlock = text => T.Fg("mdCodeBlock", text),
        CodeBlockBorder = text => T.Fg("mdCodeBlockBorder", text),
        Quote = text => T.Fg("mdQuote", text),
        QuoteBorder = text => T.Fg("mdQuoteBorder", text),
        Hr = text => T.Fg("mdHr", text),
        ListBullet = text => T.Fg("mdListBullet", text),
        Bold = text => T.Bold(text),
        Italic = text => T.Italic(text),
        Underline = text => T.Underline(text),
        Strikethrough = text => T.Strikethrough(text),
    };
    public static SelectListTheme GetSelectListTheme() => new()
    {
        SelectedPrefix = text => T.Fg("accent", text),
        SelectedText = text => T.Fg("accent", text),
        Description = text => T.Fg("muted", text),
        ScrollInfo = text => T.Fg("muted", text),
        NoMatch = text => T.Fg("muted", text),
    };
    public static SettingsListTheme GetSettingsListTheme() => new()
    {
        Label = (text, selected) => selected ? T.Fg("accent", text) : text,
        Value = (text, selected) => selected ? T.Fg("accent", text) : T.Fg("muted", text),
        Description = text => T.Fg("dim", text),
        Cursor = T.Fg("accent", "→ "),
        Hint = text => T.Fg("dim", text),
    };
    public static string KeyText(string keybinding) => ToolRenderers.KeyText(keybinding);
    public static string KeyHint(string keybinding, string description) =>
        T.Fg("dim", KeyText(keybinding)) + T.Fg("muted", $" {description}");
    public static string KeyDisplayText(string keybinding) => string.Join("/", TuiKeybindings.GetKeys(keybinding).Select(k =>
        string.Join("+", k.Split('+').Select(p => p.Length > 0 ? char.ToUpperInvariant(p[0]) + p[1..] : p))));
}

public static class InteractiveText
{
    public static string SanitizeStatusText(string text) =>
        Regex.Replace(text.Replace("\r", " ").Replace("\n", " ").Replace("\t", " "), " +", " ").Trim();

    public static string FormatTokens(double count)
    {
        if (count < 1000) return ((long)count).ToString(CultureInfo.InvariantCulture);
        if (count < 10000) return (count / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "k";
        if (count < 1000000) return Math.Round(count / 1000.0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "k";
        if (count < 10000000) return (count / 1000000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M";
        return Math.Round(count / 1000000.0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "M";
    }

    public static string FormatCwdForFooter(string cwd, string? home)
    {
        if (string.IsNullOrEmpty(home)) return cwd;
        var resolvedCwd = Path.GetFullPath(cwd);
        var resolvedHome = Path.GetFullPath(home);
        var rel = Path.GetRelativePath(resolvedHome, resolvedCwd);
        var inside = rel == "." || (!rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && rel != ".." && !Path.IsPathRooted(rel));
        if (!inside) return cwd;
        return rel == "." ? "~" : "~" + Path.DirectorySeparatorChar + rel;
    }
}

public sealed class DynamicBorder : ComponentBase
{
    private readonly Func<string, string> _color;
    public DynamicBorder(Func<string, string>? color = null) { _color = color ?? (s => InteractiveTheme.T.Fg("border", s)); }
    public override IReadOnlyList<string> Render(int width) => new[] { _color(new string('─', Math.Max(1, width))) };
}

public sealed class UserMessageComponent : Container
{
    private readonly string _text;
    private readonly MarkdownTheme _markdownTheme;
    private readonly int _outputPad;
    public UserMessageComponent(string text, MarkdownTheme? markdownTheme = null, int outputPad = 1)
    {
        _text = text; _markdownTheme = markdownTheme ?? InteractiveTheme.GetMarkdownTheme(); _outputPad = outputPad;
        Rebuild();
    }
    public void SetOutputPad(int pad) { }
    private void Rebuild()
    {
        Clear();
        var theme = InteractiveTheme.T;
        AddChild(new Markdown(_text, _outputPad, 1, _markdownTheme, s => theme.Fg("userMessageText", s), s => theme.Bg("userMessageBg", s)));
    }
    public override IReadOnlyList<string> Render(int width)
    {
        var lines = base.Render(width).ToList();
        if (lines.Count == 0) return lines;
        lines[0] = "\x1b]133;A\x07" + lines[0];
        lines[^1] = "\x1b]133;B\x07\x1b]133;C\x07" + lines[^1];
        return lines;
    }
}

public sealed class AssistantMessageComponent : Container
{
    private readonly Container _contentContainer = new();
    private bool _hideThinkingBlock;
    private readonly MarkdownTheme _markdownTheme;
    private readonly string _hiddenThinkingLabel;
    private readonly int _outputPad;
    private JsonObject? _lastMessage;
    private bool _hasToolCalls;
    private bool _isStreaming;
    private readonly Dictionary<int, bool> _thinkingOverrides = new();
    public AssistantMessageComponent(JsonObject? message = null, bool hideThinkingBlock = false, MarkdownTheme? markdownTheme = null, string hiddenThinkingLabel = "Thinking...", int outputPad = 1)
    {
        _hideThinkingBlock = hideThinkingBlock; _markdownTheme = markdownTheme ?? InteractiveTheme.GetMarkdownTheme();
        _hiddenThinkingLabel = hiddenThinkingLabel; _outputPad = outputPad; AddChild(_contentContainer);
        if (message is not null) UpdateContent(message, _isStreaming);
    }
    public void SetHideThinkingBlock(bool hide) { _hideThinkingBlock = hide; _thinkingOverrides.Clear(); if (_lastMessage is not null) UpdateContent(_lastMessage, _isStreaming); }
    public void SetHiddenThinkingLabel(string label) { }
    public void SetOutputPad(int pad) { if (_lastMessage is not null) UpdateContent(_lastMessage, _isStreaming); }
    public override IReadOnlyList<string> Render(int width)
    {
        var lines = base.Render(width).ToList();
        if (_hasToolCalls || lines.Count == 0) return lines;
        lines[0] = "\x1b]133;A\x07" + lines[0];
        lines[^1] = "\x1b]133;B\x07\x1b]133;C\x07" + lines[^1];
        return lines;
    }
    public void UpdateContent(JsonObject message, bool isStreaming = false)
    {
        _lastMessage = message; _isStreaming = isStreaming;
        _contentContainer.Clear();
        var theme = InteractiveTheme.T;
        var needsSpacer = true;
        void AddVisible(IComponent child)
        {
            if (needsSpacer) { _contentContainer.AddChild(new Spacer(1)); needsSpacer = false; }
            _contentContainer.AddChild(child);
        }
        var content = message["content"] as JsonArray ?? new JsonArray();
        var thinkingRunIndex = 0;
        for (var i = 0; i < content.Count; i++)
        {
            if (content[i] is not JsonObject block) continue;
            var type = PiJson.Str(block, "type");
            if (type == "text")
            {
                var text = (PiJson.Str(block, "text") ?? "").Trim();
                if (text.Length == 0) continue;
                AddVisible(new Markdown(text, _outputPad, 0, _markdownTheme, null, null));
            }
            else if (type == "thinking")
            {
                var thinkingBlocks = new List<string>();
                for (; i < content.Count; i++)
                {
                    if (content[i] is not JsonObject tc || PiJson.Str(tc, "type") != "thinking") break;
                    var thinking = (PiJson.Str(tc, "thinking") ?? "").Trim();
                    if (thinking.Length > 0) thinkingBlocks.Add(thinking);
                }
                i--;
                if (thinkingBlocks.Count == 0) continue;
                var runIndex = thinkingRunIndex++;
                var hidden = _thinkingOverrides.TryGetValue(runIndex, out var ov) ? ov : _hideThinkingBlock;
                if (hidden && string.IsNullOrWhiteSpace(_hiddenThinkingLabel)) continue;
                var thinkingText = string.Join("\n\n", thinkingBlocks);
                IComponent thinkingComponent = hidden
                    ? new Text(theme.Italic(theme.Fg("thinkingText", _hiddenThinkingLabel)), _outputPad, 0)
                    : new Markdown(thinkingText, _outputPad, 0, _markdownTheme, s => theme.Fg("thinkingText", s), null, italic: true);
                var ri = runIndex; var hd = hidden;
                AddVisible(new MouseRegion(thinkingComponent, ev =>
                {
                    if (ev.Type == "click" && ev.Button == "left" && _lastMessage is not null)
                    {
                        var list = _lastMessage["content"] as JsonArray;
                        UpdateContent(_lastMessage, _isStreaming);
                    }
                }));
                needsSpacer = true;
            }
        }
        var hasToolCalls = content.OfType<JsonObject>().Any(c => PiJson.Str(c, "type") == "toolCall");
        _hasToolCalls = hasToolCalls;
        var stopReason = PiJson.Str(message, "stopReason");
        if (stopReason == "length")
        {
            _contentContainer.AddChild(new Spacer(1));
            _contentContainer.AddChild(new Text(theme.Fg("error", "Response was truncated before completion."), _outputPad, 0));
        }
        else if (!hasToolCalls)
        {
            if (stopReason == "aborted")
            {
                var err = PiJson.Str(message, "errorMessage");
                var abortMessage = !string.IsNullOrEmpty(err) && err != "Request was aborted" ? err : "Operation aborted";
                _contentContainer.AddChild(new Spacer(1));
                _contentContainer.AddChild(new Text(theme.Fg("error", abortMessage), _outputPad, 0));
            }
            else if (stopReason == "error")
            {
                var errorMsg = PiJson.Str(message, "errorMessage");
                if (string.IsNullOrEmpty(errorMsg)) errorMsg = "Unknown error";
                _contentContainer.AddChild(new Spacer(1));
                _contentContainer.AddChild(new Text(theme.Fg("error", $"Error: {errorMsg}"), _outputPad, 0));
            }
        }
    }
}

public sealed class BranchSummaryMessageComponent : Box
{
    private bool _expanded;
    private readonly string _summary;
    private readonly MarkdownTheme _markdownTheme;
    private readonly int _outputPad;
    public BranchSummaryMessageComponent(string summary, MarkdownTheme? markdownTheme = null, int outputPad = 1)
        : base(outputPad, 1, t => InteractiveTheme.T.Bg("customMessageBg", t))
    {
        _summary = summary; _markdownTheme = markdownTheme ?? InteractiveTheme.GetMarkdownTheme(); _outputPad = outputPad; UpdateDisplay();
    }
    public void SetExpanded(bool expanded) { _expanded = expanded; UpdateDisplay(); }
    public void SetOutputPad(int pad) { }
    private void UpdateDisplay()
    {
        Clear();
        var theme = InteractiveTheme.T;
        var content = new Container();
        content.AddChild(new Text(theme.Fg("customMessageLabel", "\x1b[1m[branch]\x1b[22m"), 0, 0));
        content.AddChild(new Spacer(1));
        if (_expanded)
            content.AddChild(new Markdown("**Branch Summary**\n\n" + _summary, 0, 0, _markdownTheme, s => theme.Fg("customMessageText", s)));
        else
            content.AddChild(new Text(theme.Fg("customMessageText", "Branch summary (") + theme.Fg("dim", InteractiveTheme.KeyText("app.tools.expand")) + theme.Fg("customMessageText", " to expand)"), 0, 0));
        AddChild(content);
    }
}

public sealed class CompactionSummaryMessageComponent : Box
{
    private bool _expanded;
    private readonly string _summary;
    private readonly int _tokensBefore;
    private readonly MarkdownTheme _markdownTheme;
    public CompactionSummaryMessageComponent(string summary, int tokensBefore, MarkdownTheme? markdownTheme = null, int outputPad = 1)
        : base(outputPad, 1, t => InteractiveTheme.T.Bg("customMessageBg", t))
    {
        _summary = summary; _tokensBefore = tokensBefore; _markdownTheme = markdownTheme ?? InteractiveTheme.GetMarkdownTheme(); UpdateDisplay();
    }
    public void SetExpanded(bool expanded) { _expanded = expanded; UpdateDisplay(); }
    public void SetOutputPad(int pad) { }
    private void UpdateDisplay()
    {
        Clear();
        var theme = InteractiveTheme.T;
        var content = new Container();
        var tokenStr = _tokensBefore.ToString("#,0", CultureInfo.InvariantCulture);
        content.AddChild(new Text(theme.Fg("customMessageLabel", "\x1b[1m[compaction]\x1b[22m"), 0, 0));
        content.AddChild(new Spacer(1));
        if (_expanded)
            content.AddChild(new Markdown($"**Compacted from {tokenStr} tokens**\n\n" + _summary, 0, 0, _markdownTheme, s => theme.Fg("customMessageText", s)));
        else
            content.AddChild(new Text(theme.Fg("customMessageText", $"Compacted from {tokenStr} tokens (") + theme.Fg("dim", InteractiveTheme.KeyText("app.tools.expand")) + theme.Fg("customMessageText", " to expand)"), 0, 0));
        AddChild(content);
    }
}

public sealed class CustomMessageComponent : Container
{
    private readonly string _customType;
    private readonly string _text;
    private readonly Box _box;
    private readonly MarkdownTheme _markdownTheme;
    private bool _expanded;
    private readonly int _outputPad;
    public CustomMessageComponent(string customType, string text, MarkdownTheme? markdownTheme = null, int outputPad = 1)
    {
        _customType = customType; _text = text; _markdownTheme = markdownTheme ?? InteractiveTheme.GetMarkdownTheme(); _outputPad = outputPad;
        AddChild(new Spacer(1));
        _box = new Box(1, 1, t => InteractiveTheme.T.Bg("customMessageBg", t));
        Rebuild();
    }
    public void SetExpanded(bool expanded) { if (_expanded == expanded) return; _expanded = expanded; Rebuild(); }
    public void SetOutputPad(int pad) { }
    private void Rebuild()
    {
        var theme = InteractiveTheme.T;
        RemoveChild(_box);
        AddChild(_box);
        _box.Clear(); _box.SetPaddingX(_outputPad);
        var label = theme.Fg("customMessageLabel", $"\x1b[1m[{_customType}]\x1b[22m");
        _box.AddChild(new Text(label, 0, 0));
        _box.AddChild(new Spacer(1));
        _box.AddChild(new Markdown(_text, 0, 0, _markdownTheme, s => theme.Fg("customMessageText", s)));
    }
}

public sealed class BashExecutionComponent : Container
{
    private readonly string _command;
    private readonly List<string> _outputLines = new();
    private string _status = "running";
    private int? _exitCode;
    private readonly Container _contentContainer = new();
    private bool _expanded;
    private readonly string _colorKey;
    private readonly int _outputPad;
    private string? _fullOutputPath;
    private string? _fullOutputError;
    private bool _truncated;
    public BashExecutionComponent(string command, ITui? ui, bool excludeFromContext = false, int outputPad = 1)
    {
        _command = command; _colorKey = excludeFromContext ? "dim" : "bashMode"; _outputPad = outputPad;
        var borderColor = (string s) => InteractiveTheme.T.Fg(_colorKey, s);
        AddChild(new Spacer(1));
        AddChild(new DynamicBorder(borderColor));
        AddChild(_contentContainer);
        AddChild(new DynamicBorder(borderColor));
        UpdateDisplay();
    }
    public void SetExpanded(bool expanded) { _expanded = expanded; UpdateDisplay(); }
    public void SetOutputPad(int pad) { }
    public void AppendOutput(string chunk)
    {
        var clean = ToolRenderers.StripAnsi(chunk).Replace("\r\n", "\n").Replace('\r', '\n');
        var newLines = clean.Split('\n').ToList();
        if (_outputLines.Count > 0 && newLines.Count > 0)
        {
            _outputLines[^1] += newLines[0];
            _outputLines.AddRange(newLines.Skip(1));
        }
        else _outputLines.AddRange(newLines);
        UpdateDisplay();
    }
    public void SetComplete(int? exitCode, bool cancelled, string? fullOutputPath = null, string? fullOutputError = null, bool truncated = false)
    {
        _exitCode = exitCode; _status = cancelled ? "cancelled" : exitCode != 0 && exitCode is not null ? "error" : "complete";
        _fullOutputPath = fullOutputPath; _fullOutputError = fullOutputError; _truncated = truncated;
        UpdateDisplay();
    }
    public string GetOutput() => string.Join("\n", _outputLines);
    public string GetCommand() => _command;
    private void UpdateDisplay()
    {
        var theme = InteractiveTheme.T;
        _contentContainer.Clear();
        _contentContainer.AddChild(new Text(theme.Fg(_colorKey, theme.Bold($"$ {_command}")), _outputPad, 0));
        var availableLines = _outputLines.ToList();
        var preview = availableLines.Count > 20 ? availableLines.Skip(availableLines.Count - 20).ToList() : availableLines;
        var hiddenLineCount = availableLines.Count - preview.Count;
        if (availableLines.Count > 0)
        {
            if (_expanded)
            {
                var displayText = string.Join("\n", availableLines.Select(l => theme.Fg("muted", l)));
                _contentContainer.AddChild(new Text("\n" + displayText, _outputPad, 0));
            }
            else
            {
                var styledOutput = string.Join("\n", preview.Select(l => theme.Fg("muted", l)));
                var styledInput = "\n" + styledOutput;
                var pad = _outputPad;
                _contentContainer.AddChild(new ClippedPreview(styledInput, 20, pad));
            }
        }
        if (_status == "running")
        {
            var msg = $"Running... ({InteractiveTheme.KeyText("app.interrupt")} to cancel)";
            _contentContainer.AddChild(new Loader(null, s => theme.Fg(_colorKey, s), t => theme.Fg("muted", t), msg));
        }
        else
        {
            var statusParts = new List<string>();
            if (hiddenLineCount > 0)
            {
                if (_expanded) statusParts.Add(theme.Fg("muted", "(") + InteractiveTheme.KeyHint("app.tools.expand", "to collapse") + theme.Fg("muted", ")"));
                else statusParts.Add(theme.Fg("muted", $"... {hiddenLineCount} more lines (") + InteractiveTheme.KeyHint("app.tools.expand", "to expand") + theme.Fg("muted", ")"));
            }
            if (_status == "cancelled") statusParts.Add(theme.Fg("warning", "(cancelled)"));
            else if (_status == "error") statusParts.Add(theme.Fg("error", $"(exit {_exitCode})"));
            if (_truncated || !string.IsNullOrEmpty(_fullOutputPath) || !string.IsNullOrEmpty(_fullOutputError))
            {
                var note = !string.IsNullOrEmpty(_fullOutputPath) ? $"Full output: {_fullOutputPath}" : !string.IsNullOrEmpty(_fullOutputError) ? $"Could not save full output: {_fullOutputError}" : "Output truncated";
                statusParts.Add(theme.Fg("warning", $"[{note}]"));
            }
            if (statusParts.Count > 0)
                _contentContainer.AddChild(new Text("\n" + string.Join("\n", statusParts), _outputPad, 0));
        }
    }
}


sealed class ClippedPreview : ComponentBase
{
    private readonly string _text;
    private readonly int _maxLines;
    private readonly int _paddingX;
    public ClippedPreview(string text, int maxLines, int paddingX) { _text = text; _maxLines = maxLines; _paddingX = paddingX; }
    public override IReadOnlyList<string> Render(int width)
    {
        var lines = new Text(_text, _paddingX, 0).Render(width).ToList();
        return lines.Count <= _maxLines ? lines : lines.Skip(lines.Count - _maxLines).ToList();
    }
}

public sealed class FooterStats
{
    public required string ModelId { get; init; }
    public bool ModelReasoning { get; init; }
    public string ThinkingLevel { get; init; } = "off";
    public required string Cwd { get; init; }
    public string? Home { get; init; }
    public string? Branch { get; init; }
    public string? SessionName { get; init; }
    public double Input { get; init; }
    public double Output { get; init; }
    public double CacheRead { get; init; }
    public double CacheWrite { get; init; }
    public double Cost { get; init; }
    public double? LatestCacheHitRate { get; init; }
    public double ContextWindow { get; init; }
    public double? ContextPercent { get; init; }
    public double ContextPercentValue { get; init; }
    public bool AutoCompactEnabled { get; init; } = true;
    public int AvailableProviderCount { get; init; }
    public string? Provider { get; init; }
    public IReadOnlyDictionary<string, string>? ExtensionStatuses { get; init; }
}

public static class InteractiveFooter
{
    public static List<string> Render(int width, FooterStats data)
    {
        var theme = InteractiveTheme.T;
        var statsParts = new List<string>();
        if (data.Input != 0) statsParts.Add($"↑{InteractiveText.FormatTokens(data.Input)}");
        if (data.Output != 0) statsParts.Add($"↓{InteractiveText.FormatTokens(data.Output)}");
        if (data.CacheRead != 0) statsParts.Add($"R{InteractiveText.FormatTokens(data.CacheRead)}");
        if (data.CacheWrite != 0) statsParts.Add($"W{InteractiveText.FormatTokens(data.CacheWrite)}");
        if ((data.CacheRead > 0 || data.CacheWrite > 0) && data.LatestCacheHitRate is double chr) statsParts.Add($"CH{chr.ToString("0.0", CultureInfo.InvariantCulture)}%");
        if (data.Cost != 0) statsParts.Add($"${data.Cost.ToString("0.000", CultureInfo.InvariantCulture)}");
        var autoIndicator = data.AutoCompactEnabled ? " (auto)" : "";
        var contextPercentStr = data.ContextPercent is double cp
            ? $"{cp.ToString("0.0", CultureInfo.InvariantCulture)}%/{InteractiveText.FormatTokens(data.ContextWindow)}{autoIndicator}"
            : $"?/{InteractiveText.FormatTokens(data.ContextWindow)}{autoIndicator}";
        if (data.ContextPercentValue > 90) contextPercentStr = theme.Fg("error", contextPercentStr);
        else if (data.ContextPercentValue > 70) contextPercentStr = theme.Fg("warning", contextPercentStr);
        statsParts.Add(contextPercentStr);
        var statsLeft = string.Join(" ", statsParts);
        var statsLeftWidth = AnsiWidth.VisibleWidth(statsLeft);
        if (statsLeftWidth > width) { statsLeft = AnsiWidth.TruncateToWidth(statsLeft, width, "..."); statsLeftWidth = AnsiWidth.VisibleWidth(statsLeft); }
        var modelName = string.IsNullOrEmpty(data.ModelId) ? "no-model" : data.ModelId;
        var rightSideWithoutProvider = modelName;
        if (data.ModelReasoning)
        {
            var level = string.IsNullOrEmpty(data.ThinkingLevel) ? "off" : data.ThinkingLevel;
            rightSideWithoutProvider = level == "off" ? $"{modelName} • thinking off" : $"{modelName} • {level}";
        }
        var rightSide = rightSideWithoutProvider;
        if (data.AvailableProviderCount > 1 && !string.IsNullOrEmpty(data.Provider))
        {
            rightSide = $"({data.Provider}) {rightSideWithoutProvider}";
            if (statsLeftWidth + 2 + AnsiWidth.VisibleWidth(rightSide) > width) rightSide = rightSideWithoutProvider;
        }
        var rightSideWidth = AnsiWidth.VisibleWidth(rightSide);
        var totalNeeded = statsLeftWidth + 2 + rightSideWidth;
        string statsLine;
        if (totalNeeded <= width)
        {
            statsLine = statsLeft + new string(' ', width - statsLeftWidth - rightSideWidth) + rightSide;
        }
        else
        {
            var availableForRight = width - statsLeftWidth - 2;
            if (availableForRight > 0)
            {
                var truncatedRight = AnsiWidth.TruncateToWidth(rightSide, availableForRight, "");
                var trw = AnsiWidth.VisibleWidth(truncatedRight);
                statsLine = statsLeft + new string(' ', Math.Max(0, width - statsLeftWidth - trw)) + truncatedRight;
            }
            else statsLine = statsLeft;
        }
        var dimStatsLeft = theme.Fg("dim", statsLeft);
        var remainder = statsLine.Length >= statsLeft.Length ? statsLine[statsLeft.Length..] : "";
        var dimRemainder = theme.Fg("dim", remainder);
        var pwd = InteractiveText.FormatCwdForFooter(data.Cwd, data.Home);
        if (!string.IsNullOrEmpty(data.Branch)) pwd += $" ({data.Branch})";
        if (!string.IsNullOrEmpty(data.SessionName)) pwd += $" • {data.SessionName}";
        var pwdLine = AnsiWidth.TruncateToWidth(theme.Fg("dim", pwd), width, theme.Fg("dim", "..."));
        var lines = new List<string> { pwdLine, dimStatsLeft + dimRemainder };
        if (data.ExtensionStatuses is { Count: > 0 })
        {
            var sorted = data.ExtensionStatuses.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => InteractiveText.SanitizeStatusText(kv.Value));
            lines.Add(AnsiWidth.TruncateToWidth(string.Join(" ", sorted), width, theme.Fg("dim", "...")));
        }
        return lines;
    }
}
