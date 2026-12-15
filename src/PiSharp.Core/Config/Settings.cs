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
        var diagnostics = new List<string>();
        var global = ReadSettings(Path.Combine(agentDir, "settings.json"), diagnostics);
        var project = projectTrusted ? ReadSettings(Path.Combine(PiPaths.ResolvePath(cwd), ".pi", "settings.json"), diagnostics) : new JsonObject();
        var manager = new SettingsManager(global, project);
        manager.Diagnostics.AddRange(diagnostics);
        return manager;
    }

    public static JsonObject ReadSettings(string path, List<string>? diagnostics = null)
    {
        if (!File.Exists(path)) return new JsonObject();
        try
        {
            var raw = File.ReadAllText(path);
            var stripped = ModelConfig.StripJsonComments(ModelConfig.StripBom(raw));
            var parsed = PiJson.Parse(stripped) as JsonObject ?? new JsonObject();
            return MigrateSettings((JsonObject)parsed.DeepClone());
        }
        catch (Exception ex)
        {
            var msg = PiJson.DescribeJsonParseError(ModelConfig.StripBom(File.ReadAllText(path)), ex);
            diagnostics?.Add($"Invalid settings file {PiPaths.ResolvePath(path)}: {msg}");
            return new JsonObject();
        }
    }

    public static JsonObject MigrateSettings(JsonObject settings)
    {
        if (settings.TryGetPropertyValue("queueMode", out var qm) && !settings.ContainsKey("steeringMode") && qm is not null)
        {
            settings["steeringMode"] = qm.DeepClone();
            settings.Remove("queueMode");
        }
        if (!settings.ContainsKey("transport") && PiJson.Bool(settings, "websockets") is { } ws)
        {
            settings["transport"] = ws ? "websocket" : "sse";
            settings.Remove("websockets");
        }
        if (PiJson.Bool(settings, "showCacheMissNotices") is { } shown)
        {
            var existingNotices = settings["notices"] as JsonObject;
            var notices = new JsonObject
            {
                ["cacheMisses"] = shown,
                ["cacheWarming"] = shown,
                ["compactionCosts"] = shown,
                ["reasoningDrops"] = shown,
            };
            if (existingNotices is not null)
                foreach (var (k, v) in existingNotices) notices[k] = v?.DeepClone();
            settings["notices"] = notices;
            settings.Remove("showCacheMissNotices");
        }
        if (settings["skills"] is JsonObject skillsObj && settings["skills"] is not JsonArray)
        {
            if (skillsObj.ContainsKey("enableSkillCommands") && !settings.ContainsKey("enableSkillCommands"))
                settings["enableSkillCommands"] = skillsObj["enableSkillCommands"]?.DeepClone();
            if (skillsObj["customDirectories"] is JsonArray dirs && dirs.Count > 0)
                settings["skills"] = dirs.DeepClone();
            else settings.Remove("skills");
        }
        if (settings["retry"] is JsonObject retry && PiJson.Double(retry, "maxDelayMs") is { } maxDelay)
        {
            var provider = retry["provider"] as JsonObject;
            if (provider is null) { provider = new JsonObject(); retry["provider"] = provider; }
            if (!provider.ContainsKey("maxRetryDelayMs") || provider["maxRetryDelayMs"] is null)
                provider["maxRetryDelayMs"] = maxDelay;
            retry.Remove("maxDelayMs");
        }
        return settings;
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
    public int GetBranchSummaryReserveTokens() => (int)(PiJson.Long(PiJson.Obj(Settings, "branchSummary"), "reserveTokens") ?? 16384);
    public bool GetBranchSummarySkipPrompt() => PiJson.Bool(PiJson.Obj(Settings, "branchSummary"), "skipPrompt") ?? false;
    public string GetSteeringMode() => PiJson.Str(Settings, "steeringMode") ?? "one-at-a-time";
    public string GetFollowUpMode() => PiJson.Str(Settings, "followUpMode") ?? "one-at-a-time";
    public int GetHttpIdleTimeoutMs()
    {
        var node = Settings["httpIdleTimeoutMs"];
        if (node is null) return 300_000;
        if (node is JsonValue v && v.TryGetValue<string>(out var str))
        {
            var trimmed = str.Trim();
            if (trimmed.Equals("disabled", StringComparison.OrdinalIgnoreCase)) return 0;
            if (trimmed.Length == 0) return 300_000;
            if (double.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var num) && double.IsFinite(num) && num >= 0)
                return (int)Math.Floor(num);
            throw new InvalidOperationException($"Invalid httpIdleTimeoutMs setting: {str}");
        }
        if (node is JsonValue nv && nv.TryGetValue<double>(out var d) && double.IsFinite(d) && d >= 0) return (int)Math.Floor(d);
        throw new InvalidOperationException($"Invalid httpIdleTimeoutMs setting: {PiJson.Stringify(node)}");
    }

    public int? GetProviderRetryTimeoutMs() => PiJson.Double(PiJson.Obj(Settings, "retry") is { } r ? PiJson.Obj(r, "provider") : null, "timeoutMs") is { } t ? (int)t : null;
    public int? GetProviderRetryMaxRetries() => PiJson.Long(PiJson.Obj(Settings, "retry") is { } r ? PiJson.Obj(r, "provider") : null, "maxRetries") is { } n ? (int)n : null;
    public int GetProviderRetryMaxRetryDelayMs() => PiJson.Double(PiJson.Obj(Settings, "retry") is { } r ? PiJson.Obj(r, "provider") : null, "maxRetryDelayMs") is { } d ? (int)d : 60_000;
    public string GetCacheWarmingMode()
    {
        var mode = PiJson.Str(Global, "cacheWarming");
        return mode is "off" or "streaming" or "idle" ? mode : "idle";
    }
    public string? GetShellPath() => PiJson.Str(Settings, "shellPath");
    public string? GetShellCommandPrefix() => PiJson.Str(Settings, "shellCommandPrefix");

    public string? GetThemeSetting() => PiJson.Str(Settings, "theme");
    public string? GetTheme()
    {
        var theme = GetThemeSetting();
        return theme is not null && theme.Contains('/') ? null : theme;
    }

    public List<string> GetThemePaths()
    {
        return (PiJson.Arr(Settings, "themes") ?? new JsonArray())
            .OfType<JsonValue>()
            .Select(v => v.TryGetValue<string>(out var s) ? s : null)
            .Where(s => s is not null)
            .Cast<string>()
            .ToList();
    }

    public PiSharp.Core.Terminal.CapabilityOverrides GetTerminalCapabilityOverrides()
    {
        var overrides = new PiSharp.Core.Terminal.CapabilityOverrides();
        if (Settings["terminal"] is not JsonObject terminal) return overrides;
        if (terminal["images"] is JsonValue iv)
        {
            if (iv.TryGetValue<string>(out var images) && images is "kitty" or "iterm2")
            {
                overrides.ImagesSet = true;
                overrides.Images = images;
            }
            else if (iv.TryGetValue<bool>(out var imageBool) && !imageBool)
            {
                overrides.ImagesSet = true;
                overrides.Images = null;
            }
        }
        var trueColor = PiJson.Bool(terminal, "trueColor");
        if (trueColor is not null) overrides.TrueColor = trueColor;
        var hyperlinks = PiJson.Bool(terminal, "hyperlinks");
        if (hyperlinks is not null)
        {
            overrides.HyperlinksSet = true;
            overrides.Hyperlinks = hyperlinks;
        }
        return overrides;
    }
}
