using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Models;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Config;

public sealed record PromptModel(string Id, string Name, string Provider);

public sealed class SystemPromptOptions
{
    public string? CustomPrompt { get; set; }
    public string? ForceSystemPrompt { get; set; }
    public List<string> SelectedTools { get; set; } = ["read", "bash", "edit", "write"];
    public HashSet<string> HiddenTools { get; set; } = new();
    public Dictionary<string, string> ToolSnippets { get; set; } = new();
    public Dictionary<string, List<string>> ToolGuidelines { get; set; } = new();
    public List<string> PromptGuidelines { get; set; } = new();
    public string AppendSystemPrompt { get; set; } = "";
    public Dictionary<string, string> Sections { get; set; } = new();
    public PromptModel? Model { get; set; }
    public required string Cwd { get; set; }
    public List<(string Path, string Content)> ContextFiles { get; set; } = new();
    public List<SkillInfo> Skills { get; set; } = new();
}

public sealed record SkillInfo(string Name, string Description, string FilePath, string BaseDir, bool DisableModelInvocation)
{
    public JsonObject? SourceInfo { get; init; }
}

public sealed record SystemPromptState(string Content, JsonObject? Sections);

public static class SystemPromptBuilder
{
    private static readonly Regex SectionNameRe = new(@"^[a-z][a-z0-9_-]*$", RegexOptions.Compiled);

    public static SystemPromptState BuildState(SystemPromptOptions input)
    {
        if (input.ForceSystemPrompt is not null) return new SystemPromptState(input.ForceSystemPrompt, null);
        return new SystemPromptState("", BuildSections(input));
    }

    public static JsonObject BuildSections(SystemPromptOptions input)
    {
        foreach (var name in input.Sections.Keys)
        {
            if (!SectionNameRe.IsMatch(name) || name == "preamble")
                throw new InvalidOperationException($"Invalid system prompt section name: {name}");
        }
        var declaredTools = input.SelectedTools.Where(t => !input.HiddenTools.Contains(t)).ToList();
        var promptSections = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(input.CustomPrompt))
        {
            promptSections["preamble"] = input.CustomPrompt;
        }
        else
        {
            promptSections["preamble"] = "You are a coding assistant running inside pi, a coding agent harness. Help users inspect files, run commands, and modify code.";
            var visibleTools = declaredTools.Where(t => input.ToolSnippets.ContainsKey(t)).ToList();
            var tools = visibleTools.Count > 0
                ? string.Join("\n", visibleTools.Select(name => $"- {name}: {input.ToolSnippets[name]}"))
                : "(none)";
            promptSections["tools"] = $"{tools}\n\nAdditional tools may be available.";
            promptSections["rules"] = BuildRules(declaredTools, input.ToolGuidelines, input.PromptGuidelines);
            promptSections["docs"] = BuildDocsSection();
        }

        if (!string.IsNullOrEmpty(input.AppendSystemPrompt)) promptSections["addendum"] = input.AppendSystemPrompt;
        if (input.ContextFiles.Count > 0)
            promptSections["project_context"] = "Project-specific instructions and guidelines:\n\n" +
                string.Join("\n\n", input.ContextFiles.Select(f => $"<project_instructions path=\"{f.Path}\">\n{f.Content}\n</project_instructions>"));
        var readTool = declaredTools.Contains("read") ? "read" : declaredTools.Contains("bash") ? "bash"
            : input.SelectedTools.Contains("read") || input.SelectedTools.Contains("bash") ? "indirect" : null;
        if (readTool is not null && input.Skills.Count > 0)
        {
            var skillsPrompt = FormatSkillsForPrompt(input.Skills, readTool).Trim();
            if (skillsPrompt.Length > 0) promptSections["skills"] = skillsPrompt;
        }
        if (input.Model is not null) promptSections["model"] = RenderModel(input.Model);
        promptSections["cwd"] = input.Cwd.Replace('\\', '/');
        foreach (var (name, content) in input.Sections)
            if (!string.IsNullOrEmpty(content)) promptSections[name] = content;

        var sections = new JsonObject();
        sections["preamble"] = promptSections["preamble"];
        foreach (var (name, content) in promptSections)
        {
            if (name == "preamble") continue;
            sections[name] = $"<{name}>\n{content}\n</{name}>";
        }
        return sections;
    }

    private static string BuildDocsSection()
    {
        var packageDir = PiPaths.GetPackageDir();
        var readme = Path.GetFullPath(Path.Combine(packageDir, "README.md"));
        var docs = Path.GetFullPath(Path.Combine(packageDir, "docs"));
        var examples = Path.GetFullPath(Path.Combine(packageDir, "examples"));
        return "Pi documentation (read only when the user asks about the harness itself, its SDK, extensions, themes, skills, or TUI):\n" +
            $"- Main documentation: {readme}\n" +
            $"- Additional docs: {docs}\n" +
            $"- Examples: {examples} (extensions, custom tools, SDK)\n" +
            "- When reading pi docs or examples, resolve docs/... under Additional docs and examples/... under Examples, not the current working directory\n" +
            "- When asked about: extensions (docs/extensions.md, examples/extensions/), themes (docs/themes.md), skills (docs/skills.md), prompt templates (docs/prompt-templates.md), TUI components (docs/tui.md), keybindings (docs/keybindings.md), SDK integrations (docs/sdk.md), custom providers (docs/custom-provider.md), adding models (docs/models.md), packages (docs/packages.md), environment variables (docs/environment-variables.md), MCP servers (docs/mcp.md), codemode scripts and non-LLM models such as classifiers and image models (docs/codemode.md)\n" +
            "- Before implementing harness changes, read the relevant docs and examples in full, following related cross-references.";
    }

    private static string BuildRules(List<string> selectedTools, Dictionary<string, List<string>> toolGuidelines, List<string> promptGuidelines)
    {
        var rules = new List<string>();
        var seen = new HashSet<string>();
        void Add(string rule)
        {
            var n = rule.Trim();
            if (n.Length == 0 || !seen.Add(n)) return;
            rules.Add(n);
        }
        var hasBash = selectedTools.Contains("bash");
        var hasPowerShell = selectedTools.Contains("powershell");
        var hasGrep = selectedTools.Contains("grep");
        var hasFind = selectedTools.Contains("find");
        var hasLs = selectedTools.Contains("ls");
        if ((hasBash || hasPowerShell) && !hasGrep && !hasFind && !hasLs)
        {
            if (hasBash && hasPowerShell) Add("Use bash or PowerShell for file operations like listing, searching, and finding files");
            else if (hasPowerShell) Add("Use PowerShell for file operations like listing, searching, and finding files");
            else Add("Use bash for file operations like ls, rg, find");
        }
        foreach (var name in selectedTools)
            if (toolGuidelines.TryGetValue(name, out var list))
                foreach (var rule in list) Add(rule);
        foreach (var rule in promptGuidelines) Add(rule);
        Add("Be concise in your responses");
        Add("Show file paths clearly when working with files");
        return string.Join("\n", rules.Select(r => $"- {r}"));
    }

    private static string RenderModel(PromptModel m)
    {
        var details = m.Name == m.Id ? $"provider: {m.Provider}" : $"id: {m.Id}, provider: {m.Provider}";
        return $"You are powered by the model {m.Name} ({details}).";
    }

    public static string Render(SystemPromptState state)
    {
        if (state.Sections is null) return state.Content;
        return GetSystemMessageText(new JsonObject
        {
            ["role"] = "system",
            ["content"] = state.Content,
            ["sections"] = state.Sections.DeepClone(),
        });
    }

    public static string GetSystemMessageText(JsonObject message)
    {
        var parts = new List<string>();
        if (message.TryGetPropertyValue("content", out var contentNode))
        {
            var text = ContentText(contentNode);
            if (text.Length > 0) parts.Add(text);
        }
        if (message["sections"] is JsonObject sections)
        {
            foreach (var (_, value) in sections)
            {
                if (value is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0) parts.Add(s);
            }
        }
        return string.Join("\n\n", parts);
    }

    public static string ContentText(JsonNode? content)
    {
        if (content is null) return "";
        if (content is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        if (content is JsonArray arr)
            return string.Join("\n", arr.OfType<JsonObject>().Where(b => b["type"]?.GetValue<string>() == "text").Select(b => b["text"]?.GetValue<string>() ?? ""));
        return "";
    }

    public static string RenderSystemMessageUpdate(JsonObject message)
    {
        var parts = new List<string>();
        if (message.TryGetPropertyValue("content", out var contentNode))
        {
            var text = ContentText(contentNode);
            if (text.Length > 0) parts.Add(text);
        }
        if (message["sections"] is JsonObject sections)
        {
            foreach (var (name, value) in sections)
            {
                if (value is null) parts.Add($"Removed system prompt section \"{name}\".");
                else if (value is JsonValue v && v.TryGetValue<string>(out var s))
                    parts.Add($"Updated system prompt section \"{name}\":\n\n{s}");
            }
        }
        return string.Join("\n\n", parts);
    }

    public static JsonObject? DiffSections(JsonObject? previous, JsonObject current)
    {
        var patch = new JsonObject();
        foreach (var (name, text) in current)
        {
            var prev = previous?[name];
            if (prev is null || prev.ToJsonString() != text?.ToJsonString()) patch[name] = text?.DeepClone();
        }
        if (previous is not null)
            foreach (var (name, _) in previous)
                if (!current.ContainsKey(name)) patch[name] = null;
        return patch.Count > 0 ? patch : null;
    }

    public static string FormatSkillsForPrompt(List<SkillInfo> skills, string fileReadTool)
    {
        var visible = skills.Where(s => !s.DisableModelInvocation).ToList();
        if (visible.Count == 0) return "";
        var lines = new List<string>
        {
            "",
            "",
            "The following skills provide specialized instructions for specific tasks.",
            fileReadTool == "read" ? "Use the read tool to load a skill's file when the task matches its description."
                : fileReadTool == "bash" ? "Use bash to load a skill's file when the task matches its description."
                : "Load a skill's file when the task matches its description.",
            "Resolve relative paths against the skill's directory (parent of SKILL.md). Use absolute paths in tool calls.",
            "",
            "<available_skills>",
        };
        foreach (var skill in visible)
        {
            lines.Add("  <skill>");
            lines.Add($"    <name>{EscapeXml(skill.Name)}</name>");
            lines.Add($"    <description>{EscapeXml(skill.Description)}</description>");
            lines.Add($"    <location>{EscapeXml(skill.FilePath)}</location>");
            lines.Add("  </skill>");
        }
        lines.Add("</available_skills>");
        return string.Join("\n", lines);
    }

    private static string EscapeXml(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
}
