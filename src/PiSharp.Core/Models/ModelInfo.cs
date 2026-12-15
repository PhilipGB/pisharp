using System.Text.Json.Nodes;
using PiSharp.Core.Json;

namespace PiSharp.Core.Models;

public sealed class ModelCost
{
    public double Input { get; set; }
    public double Output { get; set; }
    public double CacheRead { get; set; }
    public double CacheWrite { get; set; }
    public double? ImageOutput { get; set; }
    public JsonArray? Tiers { get; set; }

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["input"] = Input,
            ["output"] = Output,
            ["cacheRead"] = CacheRead,
            ["cacheWrite"] = CacheWrite,
        };
        if (ImageOutput is not null) o["imageOutput"] = ImageOutput.Value;
        if (Tiers is not null) o["tiers"] = Tiers.DeepClone();
        return o;
    }
}

public sealed class ModelInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Api { get; init; }
    public required string Provider { get; init; }
    public required string BaseUrl { get; init; }
    public string Type { get; init; } = "chat";
    public List<string> Output { get; init; } = [];
    public bool Reasoning { get; init; }
    public JsonObject? ThinkingLevelMap { get; init; }
    public List<string> Input { get; init; } = ["text"];
    public JsonObject? InputLimits { get; init; }
    public ModelCost Cost { get; init; } = new();
    public JsonObject? PromptCache { get; init; }
    public int ContextWindow { get; init; } = 128000;
    public int MaxTokens { get; init; } = 16384;
    public JsonObject? SamplingParams { get; init; }
    public JsonObject? SamplingParamsByThinkingLevel { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    public JsonObject? Compat { get; init; }
    public int? Rank { get; init; }
    public string? Label { get; init; }
    public JsonObject? Extra { get; init; }
    /// <summary>Original catalog entry JSON when this model was loaded from generated model data.</summary>
    public JsonObject? RawJson { get; init; }

    public bool IsChat => Type == "chat";
    public bool IsImage => Type == "image";
    public bool IsClassifier => Type == "classifier";

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["id"] = Id,
            ["name"] = Name,
            ["api"] = Api,
            ["provider"] = Provider,
            ["baseUrl"] = BaseUrl,
            ["reasoning"] = Reasoning,
            ["input"] = new JsonArray(Input.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
            ["cost"] = Cost.ToJson(),
            ["contextWindow"] = ContextWindow,
            ["maxTokens"] = MaxTokens,
        };
        if (ThinkingLevelMap is not null) o["thinkingLevelMap"] = ThinkingLevelMap.DeepClone();
        if (InputLimits is not null) o["inputLimits"] = InputLimits.DeepClone();
        if (PromptCache is not null) o["promptCache"] = PromptCache.DeepClone();
        if (SamplingParams is not null) o["samplingParams"] = SamplingParams.DeepClone();
        if (SamplingParamsByThinkingLevel is not null) o["samplingParamsByThinkingLevel"] = SamplingParamsByThinkingLevel.DeepClone();
        if (Headers is not null)
        {
            var h = new JsonObject();
            foreach (var kv in Headers) h[kv.Key] = kv.Value;
            o["headers"] = h;
        }
        if (Compat is not null) o["compat"] = Compat.DeepClone();
        return o;
    }

    /// <summary>Reference-shaped model object used by catalog probes and typed APIs.</summary>
    public JsonObject ToCatalogJson()
    {
        if (RawJson is not null)
        {
            var raw = (JsonObject)RawJson.DeepClone();
            raw["id"] = Id;
            raw["name"] = Name;
            raw["api"] = Api;
            raw["provider"] = Provider;
            raw["baseUrl"] = BaseUrl;
            if (IsImage)
            {
                raw["type"] = "image";
                raw["output"] = new JsonArray(Output.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            }
            else if (IsClassifier)
            {
                raw["type"] = "classifier";
                raw["contextWindow"] = ContextWindow;
            }
            else if (raw.ContainsKey("type")) raw["type"] = "chat";
            return raw;
        }
        var o = new JsonObject();
        if (!IsChat) o["type"] = Type;
        o["id"] = Id;
        o["name"] = Name;
        o["api"] = Api;
        o["provider"] = Provider;
        o["baseUrl"] = BaseUrl;
        if (Reasoning || IsChat) o["reasoning"] = Reasoning;
        o["input"] = new JsonArray(Input.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        if (IsImage) o["output"] = new JsonArray(Output.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        o["cost"] = Cost.ToJson();
        o["contextWindow"] = ContextWindow;
        if (IsChat) o["maxTokens"] = MaxTokens;
        if (ThinkingLevelMap is not null) o["thinkingLevelMap"] = ThinkingLevelMap.DeepClone();
        if (InputLimits is not null) o["inputLimits"] = InputLimits.DeepClone();
        if (PromptCache is not null) o["promptCache"] = PromptCache.DeepClone();
        if (SamplingParams is not null) o["samplingParams"] = SamplingParams.DeepClone();
        if (SamplingParamsByThinkingLevel is not null) o["samplingParamsByThinkingLevel"] = SamplingParamsByThinkingLevel.DeepClone();
        if (Headers is not null)
        {
            var h = new JsonObject();
            foreach (var kv in Headers) h[kv.Key] = kv.Value;
            o["headers"] = h;
        }
        if (Compat is not null) o["compat"] = Compat.DeepClone();
        if (Rank is not null) o["rank"] = Rank.Value;
        if (Label is not null) o["label"] = Label;
        return o;
    }

    public static ModelInfo FromProviderModelJson(string providerId, JsonObject m, string? providerBaseUrl, string? providerApi, JsonObject? providerCompat, JsonObject? providerHeaders, bool preserveRaw = false)
    {
        var api = PiJson.Str(m, "api") ?? providerApi ?? "";
        var baseUrl = PiJson.Str(m, "baseUrl") ?? providerBaseUrl ?? "";
        var input = PiJson.Arr(m, "input")?.Select(x => x?.GetValue<string>() ?? "text").Where(x => x is "text" or "image").ToList() ?? ["text"];
        var costObj = PiJson.Obj(m, "cost");
        var cost = new ModelCost();
        if (costObj is not null)
        {
            cost.Input = PiJson.Double(costObj, "input") ?? 0;
            cost.Output = PiJson.Double(costObj, "output") ?? 0;
            cost.CacheRead = PiJson.Double(costObj, "cacheRead") ?? 0;
            cost.CacheWrite = PiJson.Double(costObj, "cacheWrite") ?? 0;
            cost.ImageOutput = PiJson.Double(costObj, "imageOutput");
            cost.Tiers = PiJson.Arr(costObj, "tiers")?.DeepClone() as JsonArray;
        }
        var headers = new Dictionary<string, string>();
        if (providerHeaders is not null)
            foreach (var kv in providerHeaders)
                if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s)) headers[kv.Key] = s;
        if (PiJson.Obj(m, "headers") is { } mh)
            foreach (var kv in mh)
                if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s)) headers[kv.Key] = s;

        JsonObject? compat = null;
        if (providerCompat is not null) compat = PiJson.CloneObject(providerCompat);
        if (PiJson.Obj(m, "compat") is { } mc)
        {
            compat ??= new JsonObject();
            foreach (var kv in mc) compat[kv.Key] = kv.Value?.DeepClone();
        }

        var type = PiJson.Str(m, "type") ?? "chat";
        if (type is not ("chat" or "image" or "classifier")) type = "chat";
        var output = PiJson.Arr(m, "output")?.Select(x => x?.GetValue<string>() ?? "").Where(x => x is "text" or "image").ToList()
            ?? (type == "image" ? ["image"] : []);
        JsonObject? raw = null;
        if (preserveRaw) raw = (JsonObject)m.DeepClone();

        return new ModelInfo
        {
            Id = PiJson.Str(m, "id") ?? "",
            Name = PiJson.Str(m, "name") ?? PiJson.Str(m, "id") ?? "",
            Api = api,
            Provider = providerId,
            BaseUrl = baseUrl,
            Type = type,
            Output = output,
            Reasoning = PiJson.Bool(m, "reasoning") ?? false,
            ThinkingLevelMap = PiJson.Obj(m, "thinkingLevelMap")?.DeepClone() as JsonObject,
            Input = input,
            InputLimits = PiJson.Obj(m, "inputLimits")?.DeepClone() as JsonObject,
            Cost = cost,
            PromptCache = PiJson.Obj(m, "promptCache")?.DeepClone() as JsonObject,
            ContextWindow = (int)(PiJson.Long(m, "contextWindow") ?? 128000),
            MaxTokens = (int)(PiJson.Long(m, "maxTokens") ?? 16384),
            SamplingParams = PiJson.Obj(m, "samplingParams")?.DeepClone() as JsonObject,
            SamplingParamsByThinkingLevel = PiJson.Obj(m, "samplingParamsByThinkingLevel")?.DeepClone() as JsonObject,
            Headers = headers.Count > 0 ? headers : null,
            Compat = compat,
            Rank = PiJson.Long(m, "rank") is { } rank ? (int)rank : null,
            Label = PiJson.Str(m, "label"),
            RawJson = raw,
        };
    }
}

public static class ThinkingLevels
{
    public static readonly string[] All = ["off", "minimal", "low", "medium", "high", "xhigh", "max"];

    public static bool IsValid(string level) => All.Contains(level);

    public static string Clamp(ModelInfo model, string level)
    {
        var available = Available(model);
        if (available.Contains(level)) return level;
        var requestedIndex = Array.IndexOf(All, level);
        if (requestedIndex == -1) return available.Count > 0 ? available[0] : "off";
        for (var i = requestedIndex; i < All.Length; i++)
            if (available.Contains(All[i])) return All[i];
        for (var i = requestedIndex - 1; i >= 0; i--)
            if (available.Contains(All[i])) return All[i];
        return available.Count > 0 ? available[0] : "off";
    }

    public static List<string> Available(ModelInfo model)
    {
        if (!model.Reasoning) return ["off"];
        var levels = new List<string>();
        foreach (var level in All)
        {
            if (level is "xhigh" or "max")
            {
                if (model.ThinkingLevelMap?[level] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s))
                    levels.Add(level);
                continue;
            }
            if (model.ThinkingLevelMap is not null)
            {
                if (model.ThinkingLevelMap.TryGetPropertyValue(level, out var node) && node is null) continue;
            }
            levels.Add(level);
        }
        if (levels.Count == 0) levels.Add("off");
        return levels;
    }
}
