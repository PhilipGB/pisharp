using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Session;

/// <summary>Session HTML export matching Pi's built-in export template and default system theme.</summary>
public static class SessionExportHtml
{
    // Default "system" theme resolved with no terminal colors: ANSI palette indices 0-15 with
    // guessed dark foreground #e5e5e7/background #000000, dim tokens mixed 40% toward background,
    // and derived export backgrounds from userMessageBg (#000000). Token order matches Pi's
    // resolved Theme.colors iteration order for this tier.
    private static readonly string[] ThemeVarLines =
    [
        "--accent: #800080;",
        "--borderAccent: #800080;",
        "--customMessageLabel: #800080;",
        "--mdCode: #800080;",
        "--mdListBullet: #800080;",
        "--syntaxType: #800080;",
        "--border: #000080;",
        "--mdLink: #000080;",
        "--syntaxKeyword: #000080;",
        "--syntaxVariable: #008080;",
        "--success: #008000;",
        "--mdCodeBlock: #008000;",
        "--toolDiffAdded: #008000;",
        "--bashMode: #008000;",
        "--syntaxNumber: #800080;",
        "--error: #800000;",
        "--toolDiffRemoved: #800000;",
        "--warning: #808000;",
        "--mdHeading: #808000;",
        "--syntaxFunction: #808000;",
        "--syntaxString: #008000;",
        "--thinkingMinimal: #000080;",
        "--thinkingLow: #000080;",
        "--thinkingMedium: #008080;",
        "--thinkingHigh: #800080;",
        "--thinkingXhigh: #ff00ff;",
        "--thinkingMax: #800000;",
        "--text: #e5e5e7;",
        "--userMessageText: #e5e5e7;",
        "--customMessageText: #727273;",
        "--toolTitle: #e5e5e7;",
        "--syntaxOperator: #727273;",
        "--syntaxPunctuation: #727273;",
        "--muted: #727273;",
        "--dim: #727273;",
        "--thinkingText: #727273;",
        "--toolOutput: #727273;",
        "--mdLinkUrl: #727273;",
        "--mdQuote: #727273;",
        "--mdQuoteBorder: #727273;",
        "--mdHr: #727273;",
        "--mdCodeBlockBorder: #727273;",
        "--toolDiffContext: #727273;",
        "--syntaxComment: #727273;",
        "--scrollbarTrack: #727273;",
        "--scrollbarThumb: #727273;",
        "--searchMatchText: #727273;",
        "--borderMuted: #727273;",
        "--thinkingOff: #727273;",
        "--selectedBg: #000000;",
        "--searchMatchBg: #000000;",
        "--userMessageBg: #000000;",
        "--customMessageBg: #000000;",
        "--toolPendingBg: #000000;",
        "--toolSuccessBg: #000000;",
        "--toolErrorBg: #000000;",
        "--exportPageBg: rgb(0, 0, 0);",
        "--exportCardBg: rgb(0, 0, 0);",
        "--exportInfoBg: rgb(20, 15, 0);",
    ];

    private static string LoadResource(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("PiSharp.Core.Resources.ExportHtml." + name)
            ?? throw new InvalidOperationException($"Missing export resource: {name}");
        using var reader = new StreamReader(stream, new UTF8Encoding(false));
        return reader.ReadToEnd();
    }

    public static string GenerateJson(SessionManager sessionManager, string? systemPrompt = null, JsonNode? tools = null)
    {
        var sessionData = new JsonObject();
        sessionData["header"] = sessionManager.Header.DeepClone();
        sessionData["entries"] = new JsonArray(sessionManager.Entries.Select(e => (JsonNode?)e.DeepClone()).ToArray());
        sessionData["leafId"] = sessionManager.LeafId;
        if (systemPrompt is not null) sessionData["systemPrompt"] = systemPrompt;
        if (tools is not null) sessionData["tools"] = tools.DeepClone();
        return PiJson.Stringify(sessionData);
    }

    public static string GenerateHtml(SessionManager sessionManager, string? systemPrompt = null, JsonNode? tools = null)
    {
        var template = LoadResource("template.html");
        var templateCss = LoadResource("template.css");
        var templateJs = LoadResource("template.js");
        var markedJs = LoadResource("vendor.marked.min.js");
        var markedCjkFriendlyJs = LoadResource("vendor.marked-cjk-friendly.min.js");
        var hljsJs = LoadResource("vendor.highlight.min.js");

        var themeVars = string.Join("\n      ", ThemeVarLines);
        const string bodyBg = "rgb(0, 0, 0)";
        const string containerBg = "rgb(0, 0, 0)";
        const string infoBg = "rgb(20, 15, 0)";
        var css = templateCss
            .Replace("{{THEME_VARS}}", themeVars)
            .Replace("{{BODY_BG}}", bodyBg)
            .Replace("{{CONTAINER_BG}}", containerBg)
            .Replace("{{INFO_BG}}", infoBg);

        var sessionDataBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(GenerateJson(sessionManager, systemPrompt, tools)));
        return template
            .Replace("{{CSS}}", css)
            .Replace("{{JS}}", templateJs)
            .Replace("{{SESSION_DATA}}", sessionDataBase64)
            .Replace("{{MARKED_JS}}", markedJs)
            .Replace("{{MARKED_CJK_FRIENDLY_JS}}", markedCjkFriendlyJs)
            .Replace("{{HIGHLIGHT_JS}}", hljsJs);
    }

    public static string ExportFromFile(string inputPath, string? outputPath = null, string? cwd = null)
    {
        var resolvedInput = PiPaths.ResolvePath(inputPath, cwd);
        if (!File.Exists(resolvedInput)) throw new InvalidOperationException($"File not found: {resolvedInput}");
        var sm = SessionManager.Open(resolvedInput);
        var html = GenerateHtml(sm);
        string target;
        if (!string.IsNullOrEmpty(outputPath)) target = PiPaths.NormalizePath(outputPath);
        else
        {
            var baseName = Path.GetFileName(resolvedInput);
            if (baseName.EndsWith(".jsonl", StringComparison.Ordinal)) baseName = baseName[..^6];
            target = $"pi-session-{baseName}.html";
        }
        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(PiPaths.ResolvePath(dir, cwd));
        File.WriteAllText(target, html, new UTF8Encoding(false));
        return target;
    }

    public static string ExportSessionToHtml(SessionManager sessionManager, string? outputPath = null, string? systemPrompt = null, JsonNode? tools = null, string? cwd = null)
    {
        if (sessionManager.SessionFile is null) throw new InvalidOperationException("Cannot export in-memory session to HTML");
        if (!File.Exists(sessionManager.SessionFile)) throw new InvalidOperationException("Nothing to export yet - start a conversation first");
        var html = GenerateHtml(sessionManager, systemPrompt, tools);
        string target;
        if (!string.IsNullOrEmpty(outputPath)) target = PiPaths.NormalizePath(outputPath);
        else
        {
            var baseName = Path.GetFileName(sessionManager.SessionFile);
            if (baseName.EndsWith(".jsonl", StringComparison.Ordinal)) baseName = baseName[..^6];
            target = $"pi-session-{baseName}.html";
        }
        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(PiPaths.ResolvePath(dir, cwd));
        File.WriteAllText(target, html, new UTF8Encoding(false));
        return target;
    }
}
