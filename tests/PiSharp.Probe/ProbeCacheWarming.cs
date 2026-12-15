using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Models;
using PiSharp.Core.Providers;
using PiSharp.Core.Session;

static class ProbeCacheWarming
{
    private static ModelInfo ParseModel(JsonObject? o)
    {
        o ??= new JsonObject();
        var cost = PiJson.Obj(o, "cost") ?? new JsonObject();
        var compat = PiJson.Obj(o, "compat");
        return new ModelInfo
        {
            Id = "test-model", Name = "Test Model",
            Api = PiJson.Str(o, "api") ?? "openai-completions",
            Provider = "stub", BaseUrl = "http://localhost",
            PromptCache = PiJson.Obj(o, "promptCache")?.DeepClone() as JsonObject,
            Compat = compat?.DeepClone() as JsonObject,
            Cost = new ModelCost
            {
                Input = PiJson.Double(cost, "input") ?? 0,
                Output = PiJson.Double(cost, "output") ?? 0,
                CacheRead = PiJson.Double(cost, "cacheRead") ?? 0,
                CacheWrite = PiJson.Double(cost, "cacheWrite") ?? 0,
                Tiers = cost["tiers"]?.DeepClone() as JsonArray,
            },
        };
    }

    private static LlmRequestOptions? ParseOptions(JsonObject? o)
    {
        if (o is null) return null;
        Dictionary<string, string>? env = null;
        if (PiJson.Obj(o, "env") is { } eo)
        {
            env = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in eo)
                if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s)) env[kv.Key] = s;
        }
        return new LlmRequestOptions
        {
            Reasoning = PiJson.Str(o, "reasoning"),
            CacheRetention = PiJson.Str(o, "cacheRetention"),
            Env = env,
        };
    }

    public static JsonNode Run(JsonObject input)
    {
        var cases = new JsonArray();
        foreach (var c in (input["cases"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var name = PiJson.Str(c, "name") ?? "";
            var kind = PiJson.Str(c, "kind");
            JsonObject result = new();
            if (kind == "constants")
            {
                result = new JsonObject
                {
                    ["maxAgeMs"] = CacheWarmingPolicy.MaxAgeMs,
                    ["maxIdleAgeMs"] = CacheWarmingPolicy.MaxIdleAgeMs,
                    ["minimumExpectedSavings"] = CacheWarmingPolicy.MinimumExpectedSavings,
                    ["idleContinuationProbability"] = CacheWarmingPolicy.IdleContinuationProbability,
                };
            }
            else if (kind == "delay")
            {
                var delay = CacheWarmingPolicy.GetDelayMs(PiJson.Double(c, "ttlMs") ?? 0);
                result = new JsonObject { ["delayMs"] = delay is null ? null : JsonValue.Create(delay.Value) };
            }
            else if (kind == "ttl")
            {
                var ttl = CacheWarmingPolicy.GetPromptCacheTtlMs(ParseModel(c["model"] as JsonObject), ParseOptions(c["options"] as JsonObject));
                result = new JsonObject { ["ttlMs"] = ttl is null ? null : JsonValue.Create(ttl.Value) };
            }
            else if (kind == "replayable")
            {
                result = new JsonObject { ["replayable"] = CacheWarmingPolicy.IsReplayable(ParseModel(c["model"] as JsonObject), ParseOptions(c["options"] as JsonObject)) };
            }
            else if (kind == "evaluate")
            {
                result = CacheWarmingPolicy.Evaluate(ParseModel(c["model"] as JsonObject), PiJson.Long(c, "promptTokens") ?? 0, PiJson.Str(c, "phase") ?? "streaming").ToJson();
            }
            else
            {
                result = new JsonObject { ["error"] = "unknown kind" };
            }
            result["name"] = name;
            cases.Add(result);
        }
        return new JsonObject { ["cases"] = cases };
    }
}
