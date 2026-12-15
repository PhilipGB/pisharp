using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Config;

public sealed class ProjectTrustStore
{
    private readonly string _trustPath;

    public ProjectTrustStore(string agentDir)
    {
        _trustPath = Path.Combine(PiPaths.ResolvePath(agentDir), "trust.json");
    }

    public bool? Get(string cwd)
    {
        var data = ReadTrustFile();
        var current = PiPaths.CanonicalizePath(PiPaths.ResolvePath(cwd));
        while (true)
        {
            foreach (var (key, value) in data)
            {
                if (PiPaths.PathsEqual(key, current))
                {
                    if (value is bool decision) return decision;
                }
            }
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current) return null;
            current = parent;
        }
    }

    public void Set(string cwd, bool? decision)
    {
        var data = ReadTrustFileRaw();
        var normalized = PiPaths.CanonicalizePath(PiPaths.ResolvePath(cwd));
        var toRemove = data.Keys.Where(k => PiPaths.PathsEqual(k, normalized)).ToList();
        foreach (var k in toRemove) data.Remove(k);
        if (decision is not null) data[normalized] = decision.Value;
        WriteTrustFile(data);
    }

    private Dictionary<string, object?> ReadTrustFileRaw()
    {
        if (!File.Exists(_trustPath)) return new Dictionary<string, object?>();
        try
        {
            var node = PiJson.Parse(ModelConfig.StripBom(File.ReadAllText(_trustPath)));
            if (node is not JsonObject obj) throw new InvalidOperationException($"Invalid trust store {_trustPath}: expected an object");
            var data = new Dictionary<string, object?>();
            foreach (var (key, value) in obj)
            {
                if (value is null) data[key] = null;
                else if (value is JsonValue bv && bv.TryGetValue<bool>(out var b)) data[key] = b;
                else throw new InvalidOperationException($"Invalid trust store {_trustPath}: value for \"{key}\" must be true, false, or null");
            }
            return data;
        }
        catch (InvalidOperationException) { throw; }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to read trust store {_trustPath}: {ex.Message}");
        }
    }

    private Dictionary<string, bool?> ReadTrustFile()
    {
        var raw = ReadTrustFileRaw();
        var data = new Dictionary<string, bool?>();
        foreach (var (key, value) in raw) data[key] = value as bool?;
        return data;
    }

    private void WriteTrustFile(Dictionary<string, object?> data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_trustPath)!);
        var sorted = new JsonObject();
        foreach (var key in data.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var value = data[key];
            if (value is bool b) sorted[key] = b;
            else if (value is null) sorted[key] = null;
        }
        File.WriteAllText(_trustPath, PiJson.Stringify(sorted, indented: true) + "\n", new System.Text.UTF8Encoding(false));
    }
}

public static class ProjectTrust
{
    private static readonly string[] TrustRequiringConfigResources =
    [
        "settings.json", "mcp.json", "extensions", "skills", "prompts", "themes", "SYSTEM.md", "APPEND_SYSTEM.md",
    ];

    public static bool HasTrustRequiringProjectResources(string cwd, string? agentDir = null)
    {
        var home = PiPaths.CanonicalizePath(PiPaths.ResolvePath(Environment.GetEnvironmentVariable("HOME") ?? PiPaths.HomeDirectory));
        var userAgentsSkillsDir = Path.Combine(home, ".agents", "skills");
        var current = PiPaths.CanonicalizePath(PiPaths.ResolvePath(cwd));
        var configDir = Path.Combine(current, ".pi");
        if (TrustRequiringConfigResources.Any(entry => File.Exists(Path.Combine(configDir, entry)) || Directory.Exists(Path.Combine(configDir, entry))))
            return true;
        while (true)
        {
            var agentsSkillsDir = Path.Combine(current, ".agents", "skills");
            if (!PiPaths.PathsEqual(agentsSkillsDir, userAgentsSkillsDir) && Directory.Exists(agentsSkillsDir))
                return true;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current) return false;
            current = parent;
        }
    }

    public static bool Resolve(string cwd, string agentDir, bool? overrideTrust, string? defaultProjectTrust, bool hasUI = false)
    {
        if (overrideTrust is not null) return overrideTrust.Value;
        var store = new ProjectTrustStore(agentDir);
        if (!HasTrustRequiringProjectResources(cwd, agentDir))
            return store.Get(cwd) ?? true;
        var stored = store.Get(cwd);
        if (stored is not null) return stored.Value;
        return defaultProjectTrust switch
        {
            "always" => true,
            "never" => false,
            _ => false,
        };
    }
}
