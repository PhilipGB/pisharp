using System.Text.Json.Nodes;
using PiSharp.Core.Json;

namespace PiSharp.Core.Config;

public sealed class BuiltinExtensionState
{
    public HashSet<string> Enabled { get; } = new(StringComparer.Ordinal);
    public List<(string Path, string Error)> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
    public bool IsEnabled(string name) => Enabled.Contains(name);
    public BuiltinExtensionState Clone()
    {
        var clone = new BuiltinExtensionState();
        foreach (var n in Enabled) clone.Enabled.Add(n);
        clone.Errors.AddRange(Errors);
        clone.Warnings.AddRange(Warnings);
        return clone;
    }
}

public static class BuiltinExtensions
{
    public static readonly (string Name, bool Replaceable)[] Definitions =
    {
        ("llama.cpp", false),
        ("codemode", true),
        ("tool-search", true),
        ("mcp", true),
    };

    private static bool ApplyPatterns(string builtinPath, JsonObject settings, bool current)
    {
        if (settings["extensions"] is not JsonArray arr) return current;
        var state = current;
        foreach (var node in arr)
        {
            if (node is not JsonValue v || !v.TryGetValue<string>(out var raw)) continue;
            var entry = raw.Trim();
            if (entry.Length == 0) continue;
            if (entry.StartsWith("-", StringComparison.Ordinal) || entry.StartsWith("!", StringComparison.Ordinal))
            {
                if (entry[1..] == builtinPath) state = false;
            }
            else if (entry.StartsWith("+", StringComparison.Ordinal))
            {
                if (entry[1..] == builtinPath) state = true;
            }
            else if (entry == builtinPath)
            {
                state = true;
            }
        }
        return state;
    }

    public static BuiltinExtensionState Resolve(
        SettingsManager settings,
        bool noExtensions,
        bool noMcp,
        IReadOnlyList<string>? explicitExtensions,
        IReadOnlyList<(string Kind, string Name, string Path)> registrations)
    {
        var result = new BuiltinExtensionState();
        var explicitBuiltins = new List<string>();
        foreach (var raw in explicitExtensions ?? Array.Empty<string>())
        {
            if (string.IsNullOrEmpty(raw) || !raw.StartsWith("builtin:", StringComparison.Ordinal)) continue;
            explicitBuiltins.Add(raw);
            var name = raw["builtin:".Length..];
            if (!Definitions.Any(d => d.Name == name))
                result.Errors.Add((raw, $"Unknown built-in extension: {raw}"));
        }
        foreach (var (name, _) in Definitions)
        {
            var path = "builtin:" + name;
            bool enabled;
            if (noExtensions) enabled = false;
            else
            {
                enabled = true;
                enabled = ApplyPatterns(path, settings.Global, enabled);
                enabled = ApplyPatterns(path, settings.Project, enabled);
            }
            if (name == "mcp" && noMcp && !explicitBuiltins.Contains(path)) enabled = false;
            if (explicitBuiltins.Contains(path)) enabled = true;
            if (enabled) result.Enabled.Add(name);
        }
        // Replacement rules: a non-builtin extension registering the same tool/command takes over
        // a replaceable built-in extension.
        foreach (var (kind, name, path) in registrations)
        {
            if (string.IsNullOrEmpty(path) || path.StartsWith("builtin:", StringComparison.Ordinal)) continue;
            foreach (var (builtin, replaceable) in Definitions)
            {
                if (!replaceable || !result.Enabled.Contains(builtin)) continue;
                var matches = kind switch
                {
                    "tool" => builtin switch { "codemode" => name == "codemode", "tool-search" => name == "tool_search", _ => false },
                    "command" => builtin == "mcp" && name == "mcp",
                    "flag" => builtin == "mcp" && name == "mcp",
                    _ => false,
                };
                if (!matches) continue;
                result.Enabled.Remove(builtin);
                var registeredName = kind == "command" ? "/" + name : kind == "flag" ? "--" + name : name;
                result.Warnings.Add(
                    $"Extension package \"builtin:{builtin}\": Extension {path} registers {kind} `{registeredName}`, so built-in extension `{builtin}` was not loaded. " +
                    $"To use `{builtin}`, run `pi config` and make sure it is enabled under Built-in extensions, then disable or remove the existing extension. " +
                    "We recommend only having one or the other loaded at a time.");
            }
        }
        return result;
    }
}
