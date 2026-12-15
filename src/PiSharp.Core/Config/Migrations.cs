using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Config;

public sealed class MigrationResult
{
    public List<string> MigratedAuthProviders { get; } = new();
    public List<string> DeprecationWarnings { get; } = new();
}

public static class Migrations
{
    public static void Run(string cwd, string agentDir, Action<string>? log = null)
    {
        MigrateAuthToAuthJson(agentDir);
        MigrateSessionsFromAgentRoot(agentDir);
        MigrateToolsToBin(agentDir, log);
        MigrateKeybindingsConfigFile(agentDir);
        MigrateExtensionSystem(cwd, agentDir, log);
    }

    public static List<string> MigrateAuthToAuthJson(string agentDir)
    {
        var authPath = Path.Combine(agentDir, "auth.json");
        if (File.Exists(authPath)) return new List<string>();
        var oauthPath = Path.Combine(agentDir, "oauth.json");
        var settingsPath = Path.Combine(agentDir, "settings.json");
        var migrated = new JsonObject();
        var providers = new List<string>();
        if (File.Exists(oauthPath))
        {
            try
            {
                var node = PiJson.Parse(ModelConfig.StripBom(File.ReadAllText(oauthPath)));
                if (node is JsonObject oauth)
                {
                    foreach (var (provider, cred) in oauth)
                    {
                        var entry = new JsonObject { ["type"] = "oauth" };
                        if (cred is JsonObject co) foreach (var (k, v) in co) entry[k] = v?.DeepClone();
                        migrated[provider] = entry;
                        providers.Add(provider);
                    }
                }
                File.Move(oauthPath, oauthPath + ".migrated");
            }
            catch { }
        }
        if (File.Exists(settingsPath))
        {
            try
            {
                var node = PiJson.Parse(ModelConfig.StripBom(File.ReadAllText(settingsPath)));
                if (node is JsonObject settings && settings["apiKeys"] is JsonObject apiKeys)
                {
                    foreach (var (provider, keyNode) in apiKeys)
                    {
                        if (!migrated.ContainsKey(provider) && keyNode is JsonValue kv && kv.TryGetValue<string>(out var key))
                        {
                            migrated[provider] = new JsonObject { ["type"] = "api_key", ["key"] = key };
                            providers.Add(provider);
                        }
                    }
                    settings.Remove("apiKeys");
                    File.WriteAllText(settingsPath, PiJson.Stringify(settings, indented: true), new UTF8Encoding(false));
                }
            }
            catch { }
        }
        if (migrated.Count > 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(authPath)!);
            File.WriteAllText(authPath, PiJson.Stringify(migrated, indented: true), new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(authPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        return providers;
    }

    public static void MigrateSessionsFromAgentRoot(string agentDir)
    {
        if (!Directory.Exists(agentDir)) return;
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(agentDir, "*.jsonl").OrderBy(f => f, StringComparer.Ordinal).ToList();
        }
        catch { return; }
        foreach (var file in files)
        {
            try
            {
                var content = File.ReadAllText(file);
                var firstLine = content.Split('\n')[0];
                if (string.IsNullOrWhiteSpace(firstLine)) continue;
                var header = PiJson.Parse(firstLine) as JsonObject;
                if (header is null || PiJson.Str(header, "type") != "session" || PiJson.Str(header, "cwd") is not { Length: > 0 } cwd)
                    continue;
                var correctDir = PiPaths.GetDefaultSessionDir(cwd, agentDir);
                Directory.CreateDirectory(correctDir);
                var newPath = Path.Combine(correctDir, Path.GetFileName(file));
                if (File.Exists(newPath)) continue;
                File.Move(file, newPath);
            }
            catch { }
        }
    }

    public static bool MigrateCommandsToPrompts(string baseDir, string label, Action<string>? log)
    {
        var commandsDir = Path.Combine(baseDir, "commands");
        var promptsDir = Path.Combine(baseDir, "prompts");
        if ((Directory.Exists(commandsDir) || File.Exists(commandsDir)) && !(Directory.Exists(promptsDir) || File.Exists(promptsDir)))
        {
            try
            {
                if (Directory.Exists(commandsDir)) Directory.Move(commandsDir, promptsDir);
                else File.Move(commandsDir, promptsDir, true);
                log?.Invoke($"Migrated {label} commands/ → prompts/");
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke($"Warning: Could not migrate {label} commands/ to prompts/: {ex.Message}");
            }
        }
        return false;
    }

    public static void MigrateKeybindingsConfigFile(string agentDir)
    {
        var configPath = Path.Combine(agentDir, "keybindings.json");
        if (!File.Exists(configPath)) return;
        try
        {
            var node = PiJson.Parse(ModelConfig.StripBom(File.ReadAllText(configPath)));
            if (node is not JsonObject obj) return;
            var (config, migrated) = Keybindings.MigrateConfig(obj);
            if (!migrated) return;
            File.WriteAllText(configPath, PiJson.Stringify(Keybindings.ConfigToJson(config), indented: true) + "\n", new UTF8Encoding(false));
        }
        catch { }
    }

    public static void MigrateToolsToBin(string agentDir, Action<string>? log)
    {
        var toolsDir = Path.Combine(agentDir, "tools");
        var binDir = Path.Combine(agentDir, "bin");
        if (!Directory.Exists(toolsDir)) return;
        var movedAny = false;
        foreach (var bin in new[] { "fd", "rg", "fd.exe", "rg.exe" })
        {
            var oldPath = Path.Combine(toolsDir, bin);
            var newPath = Path.Combine(binDir, bin);
            if (!File.Exists(oldPath)) continue;
            Directory.CreateDirectory(binDir);
            if (!File.Exists(newPath))
            {
                try { File.Move(oldPath, newPath); movedAny = true; } catch { }
            }
            else
            {
                try { File.Delete(oldPath); } catch { }
            }
        }
        if (movedAny) log?.Invoke("Migrated managed binaries tools/ → bin/");
    }

    public static List<string> CheckDeprecatedExtensionDirs(string baseDir, string label)
    {
        var warnings = new List<string>();
        if (Directory.Exists(Path.Combine(baseDir, "hooks")))
            warnings.Add($"{label} hooks/ directory found. Hooks have been renamed to extensions.");
        var toolsDir = Path.Combine(baseDir, "tools");
        if (Directory.Exists(toolsDir))
        {
            try
            {
                var custom = Directory.EnumerateFileSystemEntries(toolsDir).Select(Path.GetFileName).Where(name =>
                {
                    if (name is null) return false;
                    var lower = name.ToLowerInvariant();
                    return lower is not ("fd" or "rg" or "fd.exe" or "rg.exe") && !name.StartsWith('.');
                }).ToList();
                if (custom.Count > 0)
                    warnings.Add($"{label} tools/ directory contains custom tools. Custom tools have been merged into extensions.");
            }
            catch { }
        }
        return warnings;
    }

    public static void MigrateExtensionSystem(string cwd, string agentDir, Action<string>? log)
    {
        MigrateCommandsToPrompts(agentDir, "Global", log);
        MigrateCommandsToPrompts(Path.Combine(PiPaths.ResolvePath(cwd), ".pi"), "Project", log);
    }
}
