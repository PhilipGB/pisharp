using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Config;

public sealed class PackageSource
{
    public required string Raw { get; init; }
    public required string Type { get; init; }
    public string? Path { get; init; }
    public string? NpmSpec { get; init; }
    public string? NpmName { get; init; }
    public string? GitRepo { get; init; }
    public string? GitRef { get; init; }

    public static bool IsLocalPath(string source)
    {
        if (source == "." || source == "..") return true;
        if (source.StartsWith("./") || source.StartsWith("../") || source.StartsWith("/") || source.StartsWith("~/")) return true;
        if (OperatingSystem.IsWindows() && (source.StartsWith(".\\") || source.StartsWith("..\\") || source.StartsWith("~\\") || Regex.IsMatch(source, @"^[A-Za-z]:[\\/]"))) return true;
        return false;
    }

    public static PackageSource Parse(string source)
    {
        if (source.StartsWith("npm:", StringComparison.Ordinal))
        {
            var spec = source[4..].Trim();
            var name = spec;
            if (!spec.StartsWith('@'))
            {
                var at = spec.IndexOf('@');
                if (at > 0) name = spec[..at];
            }
            else
            {
                var slash = spec.IndexOf('/');
                var at = slash > 0 ? spec.IndexOf('@', slash) : -1;
                if (at > 0) name = spec[..at];
            }
            return new PackageSource { Raw = source, Type = "npm", NpmSpec = spec, NpmName = name };
        }
        if (IsLocalPath(source))
            return new PackageSource { Raw = source, Type = "local", Path = source };
        var git = ParseGitUrl(source);
        if (git is not null) return git;
        return new PackageSource { Raw = source, Type = "local", Path = source };
    }

    private static PackageSource? ParseGitUrl(string source)
    {
        string? repo = null;
        string? gitRef = null;
        if (source.StartsWith("git:", StringComparison.Ordinal))
        {
            var rest = source[4..];
            var at = rest.LastIndexOf('@');
            if (at > 0 && !rest[..at].EndsWith("git@", StringComparison.Ordinal)) { gitRef = rest[(at + 1)..]; rest = rest[..at]; }
            repo = "https://" + rest;
        }
        else if (source.StartsWith("https://", StringComparison.Ordinal) || source.StartsWith("http://", StringComparison.Ordinal) || source.StartsWith("ssh://", StringComparison.Ordinal))
        {
            repo = source;
            var at = source.LastIndexOf('@');
            var schemeEnd = source.IndexOf("://", StringComparison.Ordinal) + 3;
            if (at > schemeEnd && !source[..at].Contains('/')) { gitRef = source[(at + 1)..]; repo = source[..at]; }
        }
        else if (Regex.IsMatch(source, @"^git@[A-Za-z0-9.-]+:"))
        {
            repo = source;
        }
        if (repo is null) return null;
        if (!repo.EndsWith(".git", StringComparison.Ordinal) && !source.StartsWith("git:", StringComparison.Ordinal) &&
            !source.StartsWith("ssh://", StringComparison.Ordinal) && !Regex.IsMatch(source, @"^git@") && !Regex.IsMatch(repo, @"^https?://(github|gitlab|bitbucket)\.com/"))
            return null;
        return new PackageSource { Raw = source, Type = "git", GitRepo = repo, GitRef = gitRef };
    }

    public string Identity(Func<string, string> resolveLocal)
    {
        if (Type == "local") return "local:" + PiPaths.ComparisonKey(resolveLocal(Path ?? ""));
        if (Type == "npm") return "npm:" + (NpmName ?? NpmSpec ?? Raw);
        if (Type == "git") return "git:" + (GitRepo ?? Raw);
        return Raw;
    }
}

public sealed class PackageEntry
{
    public required string Source { get; init; }
    public required string Scope { get; init; }
    public required PackageSource Parsed { get; init; }
    public JsonObject? Filter { get; init; }
    public string? BaseDir { get; init; }

    public string ResolvePath()
    {
        var raw = Parsed.Path ?? "";
        if (raw == "~") return PiPaths.HomeDirectory;
        if (raw.StartsWith("~/")) raw = Path.Combine(PiPaths.HomeDirectory, raw[2..]);
        else if (OperatingSystem.IsWindows() && raw.StartsWith("~\\")) raw = Path.Combine(PiPaths.HomeDirectory, raw[2..]);
        return PiPaths.ResolvePath(raw, BaseDir ?? PiPaths.GetAgentDir());
    }
}

public static class PackageSettings
{
    public static string SettingsPath(string cwd, string agentDir, bool local) =>
        local ? Path.Combine(PiPaths.ResolvePath(cwd), ".pi", "settings.json") : Path.Combine(PiPaths.ResolvePath(agentDir), "settings.json");

    public static JsonObject ReadRaw(string path)
    {
        if (!File.Exists(path)) return new JsonObject();
        var text = ModelConfig.StripBom(File.ReadAllText(path));
        var node = PiJson.Parse(ModelConfig.StripJsonComments(text));
        if (node is not JsonObject obj) throw new InvalidOperationException($"{path}: expected a JSON object");
        return obj;
    }

    public static void WriteRaw(string path, JsonObject settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PiPaths.ResolvePath(path))!);
        File.WriteAllText(path, PiJson.Stringify(settings, indented: true), new UTF8Encoding(false));
    }

    public static string NormalizePackageSourceForSettings(string source, string baseDir, string cwd)
    {
        var parsed = PackageSource.Parse(source);
        if (parsed.Type != "local") return source;
        var raw = parsed.Path ?? "";
        if (raw == "~") raw = PiPaths.HomeDirectory;
        else if (raw.StartsWith("~/")) raw = Path.Combine(PiPaths.HomeDirectory, raw[2..]);
        var resolved = PiPaths.ResolvePath(raw, cwd);
        var rel = Path.GetRelativePath(PiPaths.ResolvePath(baseDir), resolved);
        return rel.Length == 0 ? "." : rel;
    }

    public static bool AddSource(string cwd, string agentDir, string source, bool local)
    {
        var path = SettingsPath(cwd, agentDir, local);
        var baseDir = local ? Path.Combine(PiPaths.ResolvePath(cwd), ".pi") : PiPaths.ResolvePath(agentDir);
        var root = ReadRaw(path);
        var packages = root["packages"] as JsonArray ?? new JsonArray();
        var normalized = NormalizePackageSourceForSettings(source, baseDir, cwd);
        var input = PackageSource.Parse(source);
        var inputId = input.Identity(p => ResolveFromBase(p, cwd));
        static string ResolveFromBase(string p, string b)
        {
            if (p == "~") return PiPaths.HomeDirectory;
            if (p.StartsWith("~/")) p = Path.Combine(PiPaths.HomeDirectory, p[2..]);
            return PiPaths.ResolvePath(p, b);
        }
        for (var i = 0; i < packages.Count; i++)
        {
            var existing = packages[i];
            var existingSource = existing is JsonValue ev && ev.TryGetValue<string>(out var es) ? es : PiJson.Str(existing as JsonObject, "source");
            if (existingSource is null) continue;
            var ep = PackageSource.Parse(existingSource);
            var existingId = ep.Identity(p => ResolveFromBase(p, baseDir));
            if (existingId != inputId) continue;
            if (existingSource == normalized) return false;
            if (existing is JsonObject eo) eo["source"] = normalized;
            else packages[i] = normalized;
            root["packages"] = packages;
            WriteRaw(path, root);
            return true;
        }
        packages.Add(normalized);
        root["packages"] = packages;
        WriteRaw(path, root);
        return true;
    }

    public static bool RemoveSource(string cwd, string agentDir, string source, bool local)
    {
        var path = SettingsPath(cwd, agentDir, local);
        if (!File.Exists(path)) return false;
        var baseDir = local ? Path.Combine(PiPaths.ResolvePath(cwd), ".pi") : PiPaths.ResolvePath(agentDir);
        var root = ReadRaw(path);
        if (root["packages"] is not JsonArray packages) return false;
        static string ResolveFromBase(string p, string b)
        {
            if (p == "~") return PiPaths.HomeDirectory;
            if (p.StartsWith("~/")) p = Path.Combine(PiPaths.HomeDirectory, p[2..]);
            return PiPaths.ResolvePath(p, b);
        }
        var input = PackageSource.Parse(source);
        var baseForInput = input.Type == "local" ? (local ? PiPaths.ResolvePath(cwd) : PiPaths.ResolvePath(cwd)) : baseDir;
        var inputId = input.Identity(p => ResolveFromBase(p, baseForInput));
        var next = new JsonArray();
        var removed = false;
        foreach (var existing in packages)
        {
            var existingSource = existing is JsonValue ev && ev.TryGetValue<string>(out var es) ? es : PiJson.Str(existing as JsonObject, "source");
            if (existingSource is not null)
            {
                var ep = PackageSource.Parse(existingSource);
                if (ep.Identity(p => ResolveFromBase(p, baseDir)) == inputId) { removed = true; continue; }
            }
            next.Add(existing?.DeepClone());
        }
        if (!removed) return false;
        root["packages"] = next;
        WriteRaw(path, root);
        return true;
    }

    public static List<PackageEntry> ReadEntries(string cwd, string agentDir, bool projectTrusted)
    {
        var rawEntries = new List<(JsonNode? Node, string Scope, string BaseDir)>();
        var projectBase = Path.Combine(PiPaths.ResolvePath(cwd), ".pi");
        var userBase = PiPaths.ResolvePath(agentDir);
        if (projectTrusted)
        {
            var project = SettingsManager.ReadSettings(Path.Combine(projectBase, "settings.json"));
            if (project["packages"] is JsonArray parr)
                foreach (var p in parr) rawEntries.Add((p?.DeepClone(), "project", projectBase));
        }
        var global = SettingsManager.ReadSettings(Path.Combine(userBase, "settings.json"));
        if (global["packages"] is JsonArray garr)
            foreach (var p in garr) rawEntries.Add((p?.DeepClone(), "user", userBase));

        var result = new List<PackageEntry>();
        var userByFilterId = new Dictionary<string, PackageEntry>();
        // Project entries are processed first so project scope wins collisions.
        foreach (var (node, scope, baseDir) in rawEntries)
        {
            var source = node is JsonValue v && v.TryGetValue<string>(out var s) ? s : PiJson.Str(node as JsonObject, "source");
            if (string.IsNullOrEmpty(source)) continue;
            var filter = node as JsonObject;
            var parsed = PackageSource.Parse(source!);
            if (parsed.Type == "local" && parsed.Path is { } p)
            {
                if (p == "~") p = PiPaths.HomeDirectory;
                else if (p.StartsWith("~/")) p = Path.Combine(PiPaths.HomeDirectory, p[2..]);
                parsed = new PackageSource { Raw = parsed.Raw, Type = "local", Path = PiPaths.ResolvePath(p, baseDir) };
            }
            var entry = new PackageEntry { Source = source!, Scope = scope, Parsed = parsed, Filter = filter is null ? null : (JsonObject)filter.DeepClone(), BaseDir = baseDir };
            if (scope == "project" && filter is not null && PiJson.Bool(filter, "autoload") == false)
            {
                var id = entry.Parsed.Type == "local" ? "local:" + PiPaths.ComparisonKey(entry.Parsed.Path ?? "") : entry.Parsed.Identity(_ => "");
                if (userByFilterId.TryGetValue(id, out var userEntry))
                {
                    result.Remove(entry);
                    result.Insert(0, new PackageEntry { Source = userEntry.Source, Scope = "project", Parsed = userEntry.Parsed, Filter = entry.Filter, BaseDir = userEntry.BaseDir });
                    continue;
                }
            }
            if (entry.Parsed.Type == "local")
            {
                // A project entry replaces a user entry with the same resolved path.
                var pathKey = PiPaths.ComparisonKey(entry.Parsed.Path ?? "");
                result.RemoveAll(e => e.Parsed.Type == "local" && PiPaths.ComparisonKey(e.Parsed.Path ?? "") == pathKey);
            }
            else if (entry.Parsed.Type == "npm")
            {
                var name = entry.Parsed.NpmName;
                result.RemoveAll(e => e.Parsed.Type == "npm" && e.Parsed.NpmName == name);
            }
            result.Add(entry);
            if (scope == "user")
            {
                var id = entry.Parsed.Type == "local" ? "local:" + PiPaths.ComparisonKey(entry.Parsed.Path ?? "") : entry.Parsed.Identity(_ => "");
                userByFilterId[id] = entry;
            }
        }
        return result;
    }
}

public sealed class LocalPackageResources
{
    public required string Root { get; init; }
    public List<string> SkillFiles { get; } = new();
    public List<string> SkillDirs { get; } = new();
    public List<string> PromptFiles { get; } = new();
    public List<string> PromptDirs { get; } = new();
    public List<string> ExtensionFiles { get; } = new();
    public List<string> ThemeFiles { get; } = new();
}

public static class PackageResourceDiscovery
{
    private static readonly string[] ResourceTypes = ["extensions", "skills", "prompts", "themes"];

    public static bool IsOverridePattern(string pattern) => pattern.StartsWith('!') || pattern.StartsWith('+') || pattern.StartsWith('-');

    public static List<LocalPackageResources> Discover(string cwd, string agentDir, bool projectTrusted)
    {
        var results = new List<LocalPackageResources>();
        foreach (var entry in PackageSettings.ReadEntries(cwd, agentDir, projectTrusted))
        {
            if (entry.Parsed.Type != "local") continue;
            var root = entry.Parsed.Path ?? "";
            if (File.Exists(root))
            {
                var res = new LocalPackageResources { Root = Path.GetDirectoryName(root) ?? root };
                res.ExtensionFiles.Add(root);
                results.Add(res);
                continue;
            }
            if (!Directory.Exists(root)) continue;
            var collected = Collect(root, entry.Filter);
            if (collected is not null) results.Add(collected);
        }
        return results;
    }

    private static bool HasAnyResourceField(JsonObject manifest) =>
        ResourceTypes.Any(t => manifest.ContainsKey(t) && manifest[t] is not null);

    private static JsonObject? ReadManifest(string root)
    {
        var path = Path.Combine(root, "package.json");
        if (!File.Exists(path)) return null;
        try
        {
            var node = PiJson.Parse(ModelConfig.StripBom(File.ReadAllText(path)));
            if (node is not JsonObject obj) return null;
            return obj["pi"] as JsonObject;
        }
        catch { return null; }
    }

    private static List<string> CollectFiles(string root, string resourceType, JsonObject? manifest)
    {
        var list = new List<string>();
        var manifestFields = manifest is not null && HasAnyResourceField(manifest);
        if (manifestFields)
        {
            if (manifest![resourceType] is not JsonArray entries) return list;
            var rawEntries = entries.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>().ToList();
            var sourceEntries = rawEntries.Where(e => !IsOverridePattern(e)).ToList();
            var patterns = rawEntries.Where(IsOverridePattern).ToList();
            var candidates = new List<string>();
            foreach (var entry in sourceEntries)
            {
                if (entry.Contains('*') || entry.Contains('?'))
                {
                    var regex = GlobRegex(entry);
                    foreach (var file in EnumerateAll(root).OrderBy(f => f, StringComparer.Ordinal))
                    {
                        var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                        if (rel.Split('/').Any(part => part is "node_modules" or ".git")) continue;
                        if (regex.IsMatch(rel)) candidates.Add(file);
                    }
                }
                else
                {
                    var full = Path.GetFullPath(Path.Combine(root, entry));
                    if (Directory.Exists(full))
                    {
                        if (resourceType == "skills")
                        {
                            foreach (var d in Directory.EnumerateDirectories(full).OrderBy(d => d, StringComparer.Ordinal))
                            {
                                var skill = Path.Combine(d, "SKILL.md");
                                if (File.Exists(skill)) candidates.Add(skill);
                            }
                            var rootSkill = Path.Combine(full, "SKILL.md");
                            if (File.Exists(rootSkill)) candidates.Add(rootSkill);
                        }
                        else
                            candidates.AddRange(EnumerateAll(full));
                    }
                    else if (File.Exists(full)) candidates.Add(full);
                }
            }
            foreach (var candidate in candidates.Distinct())
            {
                var rel = Path.GetRelativePath(root, candidate).Replace('\\', '/');
                if (IsEnabledByPatterns(rel, patterns, root)) list.Add(candidate);
            }
            return list;
        }
        var conventional = Path.Combine(root, resourceType);
        if (!Directory.Exists(conventional)) return list;
        if (resourceType == "skills")
        {
            foreach (var dir in Directory.EnumerateDirectories(conventional).OrderBy(d => d, StringComparer.Ordinal))
            {
                var skill = Path.Combine(dir, "SKILL.md");
                if (File.Exists(skill)) list.Add(skill);
            }
            return list;
        }
        return EnumerateAll(conventional).OrderBy(f => f, StringComparer.Ordinal).ToList();
    }

    private static IEnumerable<string> EnumerateAll(string dir)
    {
        if (!Directory.Exists(dir)) yield break;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) yield return f;
    }

    private static Regex GlobRegex(string pattern)
    {
        while (pattern.StartsWith("./", StringComparison.Ordinal)) pattern = pattern[2..];
        var regex = "^" + Regex.Escape(pattern.Replace('\\', '/'))
            .Replace("\\*\\*", ".*")
            .Replace("\\*", "[^/]*")
            .Replace("\\?", "[^/]") + "$";
        return new Regex(regex);
    }

    public static bool IsEnabledByPatterns(string relPath, List<string> patterns, string root)
    {
        if (patterns.Count == 0) return true;
        var enabled = true;
        foreach (var pattern in patterns)
        {
            if (pattern.StartsWith('!') || pattern.StartsWith('-'))
            {
                var pat = pattern[1..];
                if (WildcardMatch(relPath, pat)) enabled = false;
            }
            else if (pattern.StartsWith('+'))
            {
                var pat = pattern[1..];
                if (WildcardMatch(relPath, pat)) enabled = true;
            }
            else
            {
                if (WildcardMatch(relPath, pattern)) enabled = true;
            }
        }
        return enabled;
    }

    public static bool WildcardMatch(string text, string pattern)
    {
        if (pattern.Contains('*') || pattern.Contains('?')) return GlobRegex(pattern).IsMatch(text);
        return text == pattern;
    }

    private static LocalPackageResources? Collect(string root, JsonObject? filter)
    {
        var manifest = ReadManifest(root);
        var res = new LocalPackageResources { Root = root };
        foreach (var type in new[] { "extensions", "skills", "prompts", "themes" })
        {
            List<string> files;
            if (filter is not null && filter.ContainsKey(type) && filter[type] is JsonArray filterArr)
            {
                var all = CollectFiles(root, type, manifest);
                var patterns = filterArr.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>().ToList();
                if (patterns.Count == 0) files = new();
                else
                {
                    files = new();
                    foreach (var f in all)
                    {
                        var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                        if (IsFilterEnabled(rel, patterns)) files.Add(f);
                    }
                }
            }
            else files = CollectFiles(root, type, manifest);
            if (type == "skills")
            {
                foreach (var f in files)
                {
                    if (Path.GetFileName(f) == "SKILL.md") res.SkillFiles.Add(f);
                }
            }
            else if (type == "prompts")
            {
                foreach (var f in files)
                    if (f.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) res.PromptFiles.Add(f);
            }
            else if (type == "themes")
            {
                foreach (var f in files)
                    if (f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) res.ThemeFiles.Add(f);
            }
            else
            {
                foreach (var f in files)
                    if (Regex.IsMatch(Path.GetFileName(f), @"\.(ts|js|mjs|cjs|tsx|jsx)$")) res.ExtensionFiles.Add(f);
            }
        }
        return res;
    }

    private static bool IsFilterEnabled(string relPath, List<string> patterns)
    {
        var enabled = false;
        foreach (var p in patterns)
        {
            if (p.StartsWith('!') || p.StartsWith('-'))
            {
                if (WildcardMatch(relPath, p[1..])) enabled = false;
            }
            else if (p.StartsWith('+'))
            {
                if (relPath == p[1..]) enabled = true;
            }
            else if (WildcardMatch(relPath, p)) enabled = true;
        }
        return enabled;
    }
}
