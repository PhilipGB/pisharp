using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Config;

public sealed class SettingsManager
{
    public JsonObject Global { get; }
    public JsonObject Project { get; }
    public JsonObject Settings { get; }
    public List<string> Diagnostics { get; } = new();

    private SettingsManager(JsonObject global, JsonObject project)
    {
        Global = global;
        Project = project;
        Settings = DeepMerge(global, project);
    }

    public static SettingsManager Create(string cwd, string agentDir, bool projectTrusted = true)
    {
        var global = ReadSettings(Path.Combine(agentDir, "settings.json"));
        var project = projectTrusted ? ReadSettings(Path.Combine(cwd, ".pi", "settings.json")) : new JsonObject();
        return new SettingsManager(global, project);
    }

    public static JsonObject ReadSettings(string path)
    {
        if (!File.Exists(path)) return new JsonObject();
        try
        {
            var stripped = ModelConfig.StripJsonComments(ModelConfig.StripBom(File.ReadAllText(path)));
            return PiJson.Parse(stripped) as JsonObject ?? new JsonObject();
        }
        catch { return new JsonObject(); }
    }

    public static JsonObject DeepMerge(JsonObject baseObj, JsonObject overrides)
    {
        var result = (JsonObject)baseObj.DeepClone();
        foreach (var (key, value) in overrides)
        {
            if (value is null) continue;
            if (key == "defaultTools")
            {
                result[key] = MergeDefaultTools(result["defaultTools"] as JsonArray, value as JsonArray);
                continue;
            }
            if (result[key] is JsonObject bo && value is JsonObject ov)
            {
                result[key] = DeepMerge(bo, ov);
            }
            else result[key] = value.DeepClone();
        }
        return result;
    }

    private static JsonArray MergeDefaultTools(JsonArray? baseArr, JsonArray? overrides)
    {
        static bool IsMod(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && (s.StartsWith('+') || s.StartsWith('-'));
        if (baseArr is null || overrides is null || !overrides.All(IsMod)) return overrides is null ? new JsonArray() : (JsonArray)overrides.DeepClone();
        var result = (JsonArray)baseArr.DeepClone();
        foreach (var n in overrides) result.Add(n?.DeepClone());
        return result;
    }

    public string? GetDefaultProvider() => PiJson.Str(Settings, "defaultProvider");
    public string? GetDefaultModel() => PiJson.Str(Settings, "defaultModel");
    public string GetDefaultThinkingLevel() => PiJson.Str(Settings, "defaultThinkingLevel") ?? "medium";
    public string? GetSessionDir()
    {
        var dir = PiJson.Str(Settings, "sessionDir");
        return string.IsNullOrEmpty(dir) ? null : PiPaths.ResolvePath(dir);
    }

    public List<string> GetDefaultTools()
    {
        static bool IsMod(string e) => e.StartsWith('+') || e.StartsWith('-');
        var arr = PiJson.Arr(Settings, "defaultTools");
        if (arr is null)
            return ["read", "bash", "edit", "write"];
        var entries = arr.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>().ToList();
        var plain = entries.Where(e => !IsMod(e)).ToList();
        var result = plain.Count > 0 || entries.Count == 0 ? new List<string>(plain) : new List<string> { "read", "bash", "edit", "write" };
        return ApplyToolModifiers(result, entries);
    }

    public static List<string> ApplyToolModifiers(IEnumerable<string> baseTools, IEnumerable<string> entries)
    {
        var tools = baseTools.ToList();
        foreach (var entry in entries)
        {
            if (entry.Length < 2 || (entry[0] != '+' && entry[0] != '-')) continue;
            var name = entry[1..];
            if (entry[0] == '+')
            {
                if (!tools.Contains(name)) tools.Add(name);
            }
            else
            {
                tools.Remove(name);
            }
        }
        return tools;
    }

    public string GetTransport() => PiJson.Str(Settings, "transport") ?? "auto";
    public int GetRetryMaxRetries() => (int)(PiJson.Long(PiJson.Obj(Settings, "retry"), "maxRetries") ?? 3);
    public int GetRetryBaseDelayMs() => (int)(PiJson.Long(PiJson.Obj(Settings, "retry"), "baseDelayMs") ?? 2000);
    public bool GetRetryEnabled() => PiJson.Bool(PiJson.Obj(Settings, "retry"), "enabled") ?? true;
    public bool GetCompactionEnabled() => PiJson.Bool(PiJson.Obj(Settings, "compaction"), "enabled") ?? true;
    public int GetCompactionReserveTokens() => (int)(PiJson.Long(PiJson.Obj(Settings, "compaction"), "reserveTokens") ?? 16384);
    public int GetCompactionKeepRecentTokens() => (int)(PiJson.Long(PiJson.Obj(Settings, "compaction"), "keepRecentTokens") ?? 20000);
    public string GetSteeringMode() => PiJson.Str(Settings, "steeringMode") ?? "one-at-a-time";
    public string GetFollowUpMode() => PiJson.Str(Settings, "followUpMode") ?? "one-at-a-time";
    public string? GetShellPath() => PiJson.Str(Settings, "shellPath");
    public string? GetShellCommandPrefix() => PiJson.Str(Settings, "shellCommandPrefix");
}
