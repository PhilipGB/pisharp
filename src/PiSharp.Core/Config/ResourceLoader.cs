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
        var ordered = new List<SkillInfo>();
        var byName = new Dictionary<string, SkillInfo>();
        var real = new HashSet<string>();
        void Add(List<SkillInfo> skills)
        {
            foreach (var skill in skills)
            {
                var key = PiPaths.ComparisonKey(skill.FilePath);
                if (!real.Add(key)) continue;
                if (byName.ContainsKey(skill.Name))
                {
                    Diagnostics.Add($"warning: name \"{skill.Name}\" collision at {skill.FilePath}");
                    continue;
                }
                byName[skill.Name] = skill;
                ordered.Add(skill);
            }
        }
        foreach (var package in PackageResourceDiscovery.Discover(Cwd, AgentDir, ProjectTrusted))
        {
            foreach (var file in package.SkillFiles)
            {
                var loaded = LoadSkillFile(file, "package", Diagnostics);
                if (loaded is not null) Add([loaded]);
            }
        }
        if (ProjectTrusted)
        {
            Add(LoadSkillsFromDirInternal(Path.Combine(Cwd, ".pi", "skills"), "project", true, null, null, Diagnostics));
            var gitRoot = FindGitRepoRoot(Cwd);
            var current = Cwd;
            while (true)
            {
                Add(LoadSkillsFromDirInternal(Path.Combine(current, ".agents", "skills"), "project", false, null, null, Diagnostics));
                if (gitRoot is not null && PiPaths.PathsEqual(current, gitRoot)) break;
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || parent == current) break;
                current = parent;
            }
        }
        Add(LoadSkillsFromDirInternal(Path.Combine(AgentDir, "skills"), "user", true, null, null, Diagnostics));
        var home = Environment.GetEnvironmentVariable("HOME") ?? PiPaths.HomeDirectory;
        if (!string.IsNullOrEmpty(home)) Add(LoadSkillsFromDirInternal(Path.Combine(home, ".agents", "skills"), "user", false, null, null, Diagnostics));
        foreach (var raw in additionalPaths)
        {
            var path = PiPaths.ResolvePath(raw, Cwd);
            if (File.Exists(path))
            {
                if (path.EndsWith(".md", StringComparison.Ordinal))
                {
                    var loaded = LoadSkillFile(path, "path", Diagnostics);
                    if (loaded is not null) Add([loaded]);
                }
                else Diagnostics.Add($"warning: skill path is not a markdown file at {path}");
            }
            else if (Directory.Exists(path)) Add(LoadSkillsFromDirInternal(path, "path", true, null, null, Diagnostics));
            else Diagnostics.Add($"warning: skill path does not exist at {path}");
        }
        Skills.AddRange(ordered);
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

    public static List<SkillInfo> LoadSkillsFromDir(string dir, string source) => LoadSkillsFromDirInternal(dir, source, true, null, null, new List<string>());

    private static List<SkillInfo> LoadSkillsFromDirInternal(string dir, string source, bool includeRootFiles, List<IgnoreRule>? inheritedRules, string? rootDir, List<string> diagnostics)
    {
        var skills = new List<SkillInfo>();
        if (!Directory.Exists(dir)) return skills;
        rootDir ??= dir;
        var rules = inheritedRules is null ? new List<IgnoreRule>() : new List<IgnoreRule>(inheritedRules);
        LoadIgnoreRules(dir, rootDir, rules);
        try
        {
            var entries = Directory.GetFileSystemEntries(dir).Select(p => (Full: p, Name: Path.GetFileName(p)!)).OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
            var skillMd = entries.FirstOrDefault(e => e.Name == "SKILL.md");
            if (skillMd.Full is not null && File.Exists(skillMd.Full))
            {
                var rel = RelPosix(rootDir, skillMd.Full);
                if (!IsIgnored(rel, false, rules))
                {
                    var skill = LoadSkillFile(skillMd.Full, source, diagnostics);
                    if (skill is not null) skills.Add(skill);
                    return skills;
                }
            }
            foreach (var entry in entries)
            {
                if (entry.Name.StartsWith('.')) continue;
                if (entry.Name == "node_modules") continue;
                var isDir = Directory.Exists(entry.Full);
                var rel = RelPosix(rootDir, entry.Full);
                if (IsIgnored(rel, isDir, rules)) continue;
                if (isDir)
                {
                    skills.AddRange(LoadSkillsFromDirInternal(entry.Full, source, false, rules, rootDir, diagnostics));
                }
                else if (includeRootFiles && entry.Name.EndsWith(".md", StringComparison.Ordinal) && !string.Equals(entry.Name, "SKILL.md", StringComparison.Ordinal))
                {
                    var skill = LoadSkillFile(entry.Full, source, diagnostics);
                    if (skill is not null) skills.Add(skill);
                }
            }
        }
        catch { }
        return skills;
    }

    private static string RelPosix(string root, string full)
    {
        var rel = Path.GetRelativePath(root, full);
        return rel.Replace('\\', '/');
    }

    private sealed record IgnoreRule(string Pattern, bool Negated, bool DirOnly);

    private static void LoadIgnoreRules(string dir, string rootDir, List<IgnoreRule> rules)
    {
        var relativeDir = Path.GetRelativePath(rootDir, dir);
        var prefix = relativeDir == "." || relativeDir.Length == 0 ? "" : relativeDir.Replace('\\', '/') + "/";
        foreach (var filename in new[] { ".gitignore", ".ignore", ".fdignore" })
        {
            var ignorePath = Path.Combine(dir, filename);
            if (!File.Exists(ignorePath)) continue;
            try
            {
                foreach (var rawLine in File.ReadAllLines(ignorePath))
                {
                    var line = rawLine;
                    var trimmed = line.Trim();
                    if (trimmed.Length == 0) continue;
                    if (trimmed.StartsWith('#') && !trimmed.StartsWith("\\#")) continue;
                    var negated = false;
                    if (line.StartsWith('!')) { negated = true; line = line[1..]; }
                    else if (line.StartsWith("\\!")) line = line[1..];
                    if (line.StartsWith('/')) line = line[1..];
                    var dirOnly = line.EndsWith('/');
                    if (dirOnly) line = line[..^1];
                    if (line.Length == 0) continue;
                    rules.Add(new IgnoreRule(prefix + line, negated, dirOnly));
                }
            }
            catch { }
        }
    }

    private static bool IsIgnored(string relPath, bool isDir, List<IgnoreRule> rules)
    {
        if (rules.Count == 0) return false;
        var ignored = false;
        foreach (var rule in rules)
        {
            if (rule.DirOnly && !isDir && !PatternMatchesDirectory(relPath, rule.Pattern)) continue;
            if (WildcardMatch(relPath, rule.Pattern, ignoreCase: false) ||
                (!rule.Pattern.Contains('/') && WildcardMatch(Path.GetFileName(relPath), rule.Pattern, false)))
                ignored = !rule.Negated;
        }
        return ignored;
    }

    private static bool PatternMatchesDirectory(string relPath, string pattern)
    {
        var parts = relPath.Split('/');
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var prefix = string.Join("/", parts.Take(i + 1));
            if (WildcardMatch(prefix, pattern, false)) return true;
        }
        return false;
    }

    private static bool WildcardMatch(string text, string pattern, bool ignoreCase)
    {
        var regex = "^" + Regex.Escape(pattern)
            .Replace("\\*\\*", ".*")
            .Replace("\\*", "[^/]*")
            .Replace("\\?", "[^/]") + "$";
        if (pattern.StartsWith("**/", StringComparison.Ordinal))
            regex = "^" + Regex.Escape(pattern[3..]).Replace("\\*\\*", ".*").Replace("\\*", "[^/]*").Replace("\\?", "[^/]");
        return Regex.IsMatch(text, regex, ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
    }

    private static SkillInfo? LoadSkillFile(string filePath, string source, List<string> diagnostics)
    {
        try
        {
            var raw = File.ReadAllText(filePath);
            var (frontmatter, body) = ParseFrontmatter(raw);
            var isDeclared = Path.GetFileName(filePath) == "SKILL.md";
            var description = frontmatter.TryGetValue("description", out var d) && d is string ds ? ds : null;
            var hasDescription = !string.IsNullOrWhiteSpace(description);
            if (!isDeclared && !hasDescription) return null;
            if (isDeclared && !hasDescription)
                diagnostics.Add($"warning: description is required at {filePath}");
            if (hasDescription && description!.Length > 1024)
                diagnostics.Add($"warning: description exceeds 1024 characters ({description.Length}) at {filePath}");
            var dir = Path.GetDirectoryName(filePath) ?? "";
            var name = frontmatter.TryGetValue("name", out var n) && n is string ns && !string.IsNullOrEmpty(ns) ? ns : Path.GetFileName(dir);
            ValidateSkillName(name, filePath, diagnostics);
            if (!hasDescription) return null;
            var disable = frontmatter.TryGetValue("disable-model-invocation", out var dis) && dis is bool b && b;
            return new SkillInfo(name, description!, filePath, dir, disable);
        }
        catch
        {
            if (Path.GetFileName(filePath) == "SKILL.md") diagnostics.Add($"warning: failed to parse skill file at {filePath}");
            return null;
        }
    }

    private static void ValidateSkillName(string name, string filePath, List<string> diagnostics)
    {
        if (name.Length > 64) diagnostics.Add($"warning: name exceeds 64 characters ({name.Length}) at {filePath}");
        if (!Regex.IsMatch(name, "^[a-z0-9-]+$")) diagnostics.Add($"warning: name contains invalid characters (must be lowercase a-z, 0-9, hyphens only) at {filePath}");
        if (name.StartsWith('-') || name.EndsWith('-')) diagnostics.Add($"warning: name must not start or end with a hyphen at {filePath}");
        if (name.Contains("--")) diagnostics.Add($"warning: name must not contain consecutive hyphens at {filePath}");
    }

    private void LoadPromptTemplates(List<string> additionalPaths)
    {
        var ordered = new List<PromptTemplateInfo>();
        var byName = new Dictionary<string, PromptTemplateInfo>();
        void Add(PromptTemplateInfo tpl)
        {
            if (byName.ContainsKey(tpl.Name)) return;
            byName[tpl.Name] = tpl;
            ordered.Add(tpl);
        }
        void AddFile(string file)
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
                Add(new PromptTemplateInfo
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
        void AddFromDir(string dir)
        {
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.EnumerateFiles(dir, "*.md").OrderBy(f => f, StringComparer.Ordinal))
                AddFile(file);
        }
        foreach (var package in PackageResourceDiscovery.Discover(Cwd, AgentDir, ProjectTrusted))
        {
            foreach (var file in package.PromptFiles) AddFile(file);
        }
        AddFromDir(Path.Combine(AgentDir, "prompts"));
        if (ProjectTrusted) AddFromDir(Path.Combine(Cwd, ".pi", "prompts"));
        foreach (var raw in additionalPaths)
        {
            var path = PiPaths.ResolvePath(raw, Cwd);
            if (File.Exists(path))
            {
                if (path.EndsWith(".md", StringComparison.Ordinal)) AddFile(path);
            }
            else if (Directory.Exists(path)) AddFromDir(path);
        }
        PromptTemplates.AddRange(ordered);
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
