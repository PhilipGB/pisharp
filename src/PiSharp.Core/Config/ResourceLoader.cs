using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Config;

public sealed class PromptTemplateInfo
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public string? ArgumentHint { get; init; }
    public required string Content { get; init; }
    public required string FilePath { get; init; }
    public required string BaseDir { get; init; }
}

public sealed class ResourceLoaderOptions
{
    public required string Cwd { get; init; }
    public required string AgentDir { get; init; }
    public bool NoContextFiles { get; init; }
    public bool NoSkills { get; init; }
    public bool NoPromptTemplates { get; init; }
    public bool ProjectTrusted { get; init; }
    public string? SystemPrompt { get; init; }
    public List<string>? AppendSystemPrompt { get; init; }
    public List<string> AdditionalSkillPaths { get; init; } = new();
    public List<string> AdditionalPromptPaths { get; init; } = new();
}

public sealed class ResourceLoader
{
    public string Cwd { get; }
    public string AgentDir { get; }
    public List<SkillInfo> Skills { get; } = new();
    public List<PromptTemplateInfo> PromptTemplates { get; } = new();
    public List<(string Path, string Text)> ContextFiles { get; } = new();
    public string? SystemPrompt { get; private set; }
    public List<string> AppendSystemPrompt { get; } = new();
    public List<string> Diagnostics { get; } = new();
    public bool ProjectTrusted { get; }

    public ResourceLoader(ResourceLoaderOptions options)
    {
        Cwd = PiPaths.ResolvePath(options.Cwd);
        AgentDir = PiPaths.ResolvePath(options.AgentDir);
        ProjectTrusted = options.ProjectTrusted;
        if (!options.NoContextFiles) LoadContextFiles();
        LoadSystemPromptFiles(options);
        if (!options.NoSkills) LoadSkills(options.AdditionalSkillPaths);
        if (!options.NoPromptTemplates) LoadPromptTemplates(options.AdditionalPromptPaths);
    }

    private static readonly string[] ContextNames = ["AGENTS.override.md", "AGENTS.md", "AGENTS.MD", "CLAUDE.md", "CLAUDE.MD"];

    private static (string Path, string Content)? LoadContextFileFromDir(string dir)
    {
        foreach (var name in ContextNames)
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path))
            {
                try { return (path, ModelConfig.StripBom(File.ReadAllText(path))); }
                catch { }
            }
        }
        return null;
    }

    private void LoadContextFiles()
    {
        var seen = new HashSet<string>();
        var global = LoadContextFileFromDir(AgentDir);
        if (global is not null)
        {
            ContextFiles.Add(global.Value);
            seen.Add(PiPaths.ComparisonKey(global.Value.Path));
        }
        var ancestors = new List<(string, string)>();
        var current = Cwd;
        while (true)
        {
            var f = LoadContextFileFromDir(current);
            if (f is not null && seen.Add(PiPaths.ComparisonKey(f.Value.Path))) ancestors.Insert(0, f.Value);
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current) break;
            current = parent;
        }
        ContextFiles.AddRange(ancestors);
    }

    private static string? ResolvePromptInput(string? input)
    {
        if (string.IsNullOrEmpty(input)) return null;
        if (File.Exists(input))
        {
            try { return ModelConfig.StripBom(File.ReadAllText(input)); }
            catch { return input; }
        }
        return input;
    }

    private string? DiscoverSystemPromptFile()
    {
        var project = Path.Combine(Cwd, ".pi", "SYSTEM.md");
        if (ProjectTrusted && File.Exists(project)) return project;
        var global = Path.Combine(AgentDir, "SYSTEM.md");
        if (File.Exists(global)) return global;
        return null;
    }

    private string? DiscoverAppendSystemPromptFile()
    {
        var project = Path.Combine(Cwd, ".pi", "APPEND_SYSTEM.md");
        if (ProjectTrusted && File.Exists(project)) return project;
        var global = Path.Combine(AgentDir, "APPEND_SYSTEM.md");
        if (File.Exists(global)) return global;
        return null;
    }

    private void LoadSystemPromptFiles(ResourceLoaderOptions options)
    {
        var source = options.SystemPrompt ?? DiscoverSystemPromptFile();
        SystemPrompt = ResolvePromptInput(source);
        var appendSources = options.AppendSystemPrompt ?? (DiscoverAppendSystemPromptFile() is { } f ? [f] : []);
        foreach (var s in appendSources)
        {
            var resolved = ResolvePromptInput(s);
            if (resolved is not null) AppendSystemPrompt.Add(resolved);
        }
    }

    private void LoadSkills(List<string> additionalPaths)
    {
        var byName = new Dictionary<string, SkillInfo>();
        var real = new HashSet<string>();
        void Add(List<SkillInfo> skills)
        {
            foreach (var skill in skills)
            {
                var key = Path.GetFullPath(skill.FilePath);
                if (!real.Add(key)) continue;
                byName.TryAdd(skill.Name, skill);
            }
        }
        Add(LoadSkillsFromDir(Path.Combine(AgentDir, "skills"), "user"));
        var home = Environment.GetEnvironmentVariable("HOME") ?? PiPaths.HomeDirectory;
        if (!string.IsNullOrEmpty(home)) Add(LoadSkillsFromDir(Path.Combine(home, ".agents", "skills"), "user"));
        if (ProjectTrusted)
        {
            Add(LoadSkillsFromDir(Path.Combine(Cwd, ".pi", "skills"), "project"));
            var gitRoot = FindGitRepoRoot(Cwd);
            var current = Cwd;
            while (true)
            {
                Add(LoadSkillsFromDir(Path.Combine(current, ".agents", "skills"), "project"));
                if (gitRoot is not null && PiPaths.PathsEqual(current, gitRoot)) break;
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || parent == current) break;
                current = parent;
            }
        }
        foreach (var raw in additionalPaths)
        {
            var path = PiPaths.ResolvePath(raw, Cwd);
            if (File.Exists(path)) { if (LoadSkillFile(path) is { } sk) Add([sk]); }
            else if (Directory.Exists(path)) Add(LoadSkillsFromDir(path, "path"));
            else Diagnostics.Add($"skill path does not exist: {path}");
        }
        Skills.AddRange(byName.Values.OrderBy(s => s.Name));
    }

    private static string? FindGitRepoRoot(string startDir)
    {
        var dir = PiPaths.ResolvePath(startDir);
        while (true)
        {
            if (Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git"))) return dir;
            var parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) || parent == dir) return null;
            dir = parent;
        }
    }

    public static List<SkillInfo> LoadSkillsFromDir(string dir, string source) => LoadSkillsFromDirInternal(dir, source, true);

    private static List<SkillInfo> LoadSkillsFromDirInternal(string dir, string source, bool includeRootFiles)
    {
        var skills = new List<SkillInfo>();
        if (!Directory.Exists(dir)) return skills;
        try
        {
            var entries = Directory.GetFileSystemEntries(dir).Select(p => (Full: p, Name: Path.GetFileName(p)!)).ToList();
            var skillMd = entries.FirstOrDefault(e => e.Name == "SKILL.md");
            if (skillMd.Full is not null && File.Exists(skillMd.Full))
            {
                var skill = LoadSkillFile(skillMd.Full);
                if (skill is not null) skills.Add(skill);
                return skills;
            }
            foreach (var entry in entries.OrderBy(e => e.Name))
            {
                if (entry.Name.StartsWith('.')) continue;
                if (entry.Name == "node_modules") continue;
                if (Directory.Exists(entry.Full))
                {
                    skills.AddRange(LoadSkillsFromDirInternal(entry.Full, source, false));
                }
                else if (includeRootFiles && entry.Name.EndsWith(".md", StringComparison.Ordinal))
                {
                    var skill = LoadSkillFile(entry.Full);
                    if (skill is not null) skills.Add(skill);
                }
            }
        }
        catch { }
        return skills;
    }

    private static SkillInfo? LoadSkillFile(string filePath)
    {
        try
        {
            var raw = File.ReadAllText(filePath);
            var (frontmatter, body) = ParseFrontmatter(raw);
            var isDeclared = Path.GetFileName(filePath) == "SKILL.md";
            var description = frontmatter.TryGetValue("description", out var d) && d is string ds ? ds : "";
            if (string.IsNullOrWhiteSpace(description)) return null;
            var dir = Path.GetDirectoryName(filePath) ?? "";
            var name = frontmatter.TryGetValue("name", out var n) && n is string ns && !string.IsNullOrEmpty(ns) ? ns : Path.GetFileName(dir);
            var disable = frontmatter.TryGetValue("disable-model-invocation", out var dis) && dis is bool b && b;
            return new SkillInfo(name, description, filePath, dir, disable);
        }
        catch { return null; }
    }

    private void LoadPromptTemplates(List<string> additionalPaths)
    {
        var byName = new Dictionary<string, PromptTemplateInfo>();
        void AddFromDir(string dir)
        {
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.EnumerateFiles(dir, "*.md"))
            {
                try
                {
                    var raw = ModelConfig.StripBom(File.ReadAllText(file));
                    var (fm, body) = ParseFrontmatter(raw);
                    var name = Path.GetFileName(file)[..^3];
                    var desc = fm.TryGetValue("description", out var d) && d is string ds ? ds : "";
                    if (string.IsNullOrEmpty(desc))
                    {
                        var first = body.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "";
                        desc = first.Length > 60 ? first[..60] + "..." : first;
                    }
                    var hint = fm.TryGetValue("argument-hint", out var h) && h is string hs ? hs : null;
                    byName.TryAdd(name, new PromptTemplateInfo
                    {
                        Name = name,
                        Description = desc,
                        ArgumentHint = hint,
                        Content = body,
                        FilePath = file,
                        BaseDir = Path.GetDirectoryName(file) ?? "",
                    });
                }
                catch { }
            }
        }
        AddFromDir(Path.Combine(AgentDir, "prompts"));
        if (ProjectTrusted) AddFromDir(Path.Combine(Cwd, ".pi", "prompts"));
        foreach (var raw in additionalPaths)
        {
            var path = PiPaths.ResolvePath(raw, Cwd);
            if (File.Exists(path))
            {
                var name = Path.GetFileName(path);
                if (name.EndsWith(".md", StringComparison.Ordinal))
                {
                    try
                    {
                        var (fm, body) = ParseFrontmatter(ModelConfig.StripBom(File.ReadAllText(path)));
                        var pname = name[..^3];
                        var desc = fm.TryGetValue("description", out var d) && d is string ds ? ds
                            : (body.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "");
                        byName.TryAdd(pname, new PromptTemplateInfo { Name = pname, Description = desc, Content = body, FilePath = path, BaseDir = Path.GetDirectoryName(path) ?? "" });
                    }
                    catch { }
                }
            }
            else if (Directory.Exists(path)) AddFromDir(path);
        }
        PromptTemplates.AddRange(byName.Values.OrderBy(p => p.Name));
    }

    public static (Dictionary<string, object?> Frontmatter, string Body) ParseFrontmatter(string content)
    {
        var normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');
        normalized = ModelConfig.StripBom(normalized);
        var fm = new Dictionary<string, object?>();
        if (!normalized.StartsWith("---", StringComparison.Ordinal)) return (fm, normalized);
        var end = normalized.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end == -1) return (fm, normalized);
        var yaml = normalized[4..end];
        var body = normalized[(end + 4)..].Trim();
        foreach (var line in yaml.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var colon = trimmed.IndexOf(':');
            if (colon <= 0) continue;
            var key = trimmed[..colon].Trim();
            var raw = trimmed[(colon + 1)..].Trim();
            object? value = raw;
            if (raw.Length >= 2 && ((raw.StartsWith('"') && raw.EndsWith('"')) || (raw.StartsWith('\'') && raw.EndsWith('\''))))
                value = raw[1..^1];
            else if (raw is "true" or "false") value = raw == "true";
            else if (raw.Equals("null", StringComparison.OrdinalIgnoreCase) || raw.Length == 0) value = null;
            fm[key] = value;
        }
        return (fm, body);
    }

    public static string StripFrontmatter(string content) => ParseFrontmatter(content).Body;

    public static string ExpandPromptTemplate(string text, List<PromptTemplateInfo> templates)
    {
        if (!text.StartsWith('/')) return text;
        var space = text.IndexOf(' ');
        var name = space == -1 ? text[1..] : text[1..space];
        var argsString = space == -1 ? "" : text[(space + 1)..];
        var template = templates.FirstOrDefault(t => t.Name == name);
        if (template is null) return text;
        var args = ParseCommandArgs(argsString);
        return SubstituteArgs(template.Content, args);
    }

    public static List<string> ParseCommandArgs(string argsString)
    {
        var args = new List<string>();
        var current = new System.Text.StringBuilder();
        var hasToken = false;
        char? inQuote = null;
        var quoteStart = 0;
        for (var i = 0; i < argsString.Length; i++)
        {
            var c = argsString[i];
            if (inQuote is not null)
            {
                if (c == '\\' && i + 1 < argsString.Length && argsString[i + 1] == inQuote)
                {
                    current.Append(inQuote);
                    i++;
                }
                else if (c == inQuote) inQuote = null;
                else current.Append(c);
            }
            else if ((c == '"' || c == '\'') && !hasToken)
            {
                inQuote = c;
                quoteStart = i;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (hasToken)
                {
                    args.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                current.Append(c);
                hasToken = true;
            }
            if (inQuote is not null && i == argsString.Length - 1)
            {
                inQuote = null;
                current.Clear();
                current.Append(argsString[quoteStart]);
                i = quoteStart;
            }
        }
        if (hasToken) args.Add(current.ToString());
        return args;
    }

    public static string SubstituteArgs(string content, List<string> args)
    {
        var allArgs = string.Join(" ", args);
        return Regex.Replace(content, @"\$\{(\d+|ARGUMENTS|@):-([^}]*)\}|\$\{@:(\d+)(?::(\d+))?\}|\$(ARGUMENTS|@|\d+)", m =>
        {
            if (m.Groups[1].Success)
            {
                var target = m.Groups[1].Value;
                var defaultValue = m.Groups[2].Value;
                var value = target is "@" or "ARGUMENTS" ? allArgs : (int.TryParse(target, out var n) && n >= 1 && n <= args.Count ? args[n - 1] : null);
                return !string.IsNullOrEmpty(value) ? value : defaultValue;
            }
            if (m.Groups[3].Success)
            {
                var start = Math.Max(0, int.Parse(m.Groups[3].Value) - 1);
                if (m.Groups[4].Success)
                {
                    var length = int.Parse(m.Groups[4].Value);
                    return string.Join(" ", args.Skip(start).Take(length));
                }
                return string.Join(" ", args.Skip(start));
            }
            var simple = m.Groups[5].Value;
            if (simple is "ARGUMENTS" or "@") return allArgs;
            var idx = int.Parse(simple) - 1;
            return idx >= 0 && idx < args.Count ? args[idx] : "";
        });
    }
}
