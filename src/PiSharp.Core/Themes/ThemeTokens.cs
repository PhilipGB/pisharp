using System.Text.Json.Nodes;

namespace PiSharp.Core.Themes;

public sealed record ThemeTokenDescriptor(string Name, string Slot, string Description, string? Fallback);

public static class ThemeTokens
{
    public static readonly ThemeTokenDescriptor[] All =
    [
        new("accent", "foreground", "Primary accent color (logo, selected items, cursor)", null),
        new("border", "foreground", "Normal borders", null),
        new("borderAccent", "foreground", "Highlighted borders", null),
        new("borderMuted", "foreground", "Subtle borders", null),
        new("success", "foreground", "Success states", null),
        new("error", "foreground", "Error states", null),
        new("warning", "foreground", "Warning states", null),
        new("muted", "foreground", "Secondary/dimmed text", null),
        new("dim", "foreground", "Very dimmed text (more subtle than muted)", null),
        new("text", "foreground", "Default text color (usually empty string)", null),
        new("thinkingText", "foreground", "Thinking block text color", null),
        new("scrollbarTrack", "foreground", "Fullscreen scrollbar track foreground (falls back to muted when omitted)", "muted"),
        new("scrollbarThumb", "foreground", "Fullscreen scrollbar thumb foreground (falls back to text when omitted)", "text"),
        new("selectedBg", "background", "Selected item background", null),
        new("searchMatchBg", "background", "Transcript search match background and current-match text (falls back to selectedBg when omitted)", "selectedBg"),
        new("searchMatchText", "foreground", "Transcript search match text and current-match background (falls back to text when omitted)", "text"),
        new("userMessageBg", "background", "User message background", null),
        new("userMessageText", "foreground", "User message text color", null),
        new("customMessageBg", "background", "Custom message background (hook-injected messages)", null),
        new("customMessageText", "foreground", "Custom message text color", null),
        new("customMessageLabel", "foreground", "Custom message type label color", null),
        new("toolPendingBg", "background", "Tool execution box (pending state)", null),
        new("toolSuccessBg", "background", "Tool execution box (success state)", null),
        new("toolErrorBg", "background", "Tool execution box (error state)", null),
        new("toolTitle", "foreground", "Tool execution box title color", null),
        new("toolOutput", "foreground", "Tool execution box output text color", null),
        new("mdHeading", "foreground", "Markdown heading text", null),
        new("mdLink", "foreground", "Markdown link text", null),
        new("mdLinkUrl", "foreground", "Markdown link URL", null),
        new("mdCode", "foreground", "Markdown inline code", null),
        new("mdCodeBlock", "foreground", "Markdown code block content", null),
        new("mdCodeBlockBorder", "foreground", "Markdown code block fences", null),
        new("mdQuote", "foreground", "Markdown blockquote text", null),
        new("mdQuoteBorder", "foreground", "Markdown blockquote border", null),
        new("mdHr", "foreground", "Markdown horizontal rule", null),
        new("mdListBullet", "foreground", "Markdown list bullets/numbers", null),
        new("toolDiffAdded", "foreground", "Added lines in tool diffs", null),
        new("toolDiffRemoved", "foreground", "Removed lines in tool diffs", null),
        new("toolDiffContext", "foreground", "Context lines in tool diffs", null),
        new("syntaxComment", "foreground", "Syntax highlighting: comments", null),
        new("syntaxKeyword", "foreground", "Syntax highlighting: keywords", null),
        new("syntaxFunction", "foreground", "Syntax highlighting: function names", null),
        new("syntaxVariable", "foreground", "Syntax highlighting: variable names", null),
        new("syntaxString", "foreground", "Syntax highlighting: string literals", null),
        new("syntaxNumber", "foreground", "Syntax highlighting: number literals", null),
        new("syntaxType", "foreground", "Syntax highlighting: type names", null),
        new("syntaxOperator", "foreground", "Syntax highlighting: operators", null),
        new("syntaxPunctuation", "foreground", "Syntax highlighting: punctuation", null),
        new("thinkingOff", "foreground", "Thinking level border: off", null),
        new("thinkingMinimal", "foreground", "Thinking level border: minimal", null),
        new("thinkingLow", "foreground", "Thinking level border: low", null),
        new("thinkingMedium", "foreground", "Thinking level border: medium", null),
        new("thinkingHigh", "foreground", "Thinking level border: high", null),
        new("thinkingXhigh", "foreground", "Thinking level border: xhigh", null),
        new("thinkingMax", "foreground", "Thinking level border: max (falls back to thinkingXhigh when omitted)", "thinkingXhigh"),
        new("bashMode", "foreground", "Editor border color in bash mode", null),
    ];

    public static readonly IReadOnlyDictionary<string, ThemeTokenDescriptor> ByName =
        All.ToDictionary(t => t.Name, StringComparer.Ordinal);

    public static readonly string[] Names = All.Select(t => t.Name).ToArray();
    public static readonly string[] RequiredNames = All.Where(t => t.Fallback is null).Select(t => t.Name).ToArray();
    public static readonly string[] BackgroundNames = All.Where(t => t.Slot == "background").Select(t => t.Name).ToArray();
    public static readonly string[] ForegroundNames = All.Where(t => t.Slot == "foreground").Select(t => t.Name).ToArray();

    public static string? Fallback(string name) => ByName.TryGetValue(name, out var d) ? d.Fallback : null;
    public static string SlotOf(string name) => ByName[name].Slot;
}
