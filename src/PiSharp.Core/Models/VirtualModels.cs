using System.Text.Json.Nodes;
using PiSharp.Core.Json;

namespace PiSharp.Core.Models;

public static class VirtualModelConstants
{
    public const string Api = "pi-virtual";
    public const string StateEntry = "pi.virtual-model-state";
}

public sealed class ModelRouteRequest
{
    public required ModelInfo Model { get; init; }
    public required string ThinkingLevel { get; init; }
    public required string Reason { get; init; }
    public ModelInfo? PreviousModel { get; init; }
    public string? PreviousThinkingLevel { get; init; }
    public ModelInfo? FailedModel { get; init; }
    public string? FailedThinkingLevel { get; init; }
    public JsonObject? FailedMessage { get; init; }
    public JsonNode? State { get; init; }
    public required List<JsonObject> Messages { get; init; }
    public CancellationToken Signal { get; init; }
}

public sealed class ModelRoute
{
    public required ModelInfo Model { get; init; }
    public required string ThinkingLevel { get; init; }
    public JsonNode? State { get; init; }
}

public delegate Task<ModelRoute> VirtualModelRoute(ModelRouteRequest request);

public sealed class VirtualModelDefinition
{
    public required string Provider { get; init; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public List<string>? ThinkingLevels { get; init; }
    public int? ContextWindow { get; init; }
    public int? MaxTokens { get; init; }
    public List<string>? Input { get; init; }
    public required VirtualModelRoute Route { get; init; }
}

public static class VirtualModels
{
    public static bool IsVirtualModel(ModelInfo model) => model.Api == VirtualModelConstants.Api;

    public static JsonObject? FindLatestResponse(IEnumerable<JsonObject> messages)
    {
        JsonObject? latest = null;
        foreach (var message in messages)
        {
            if (PiJson.Str(message, "role") != "assistant") continue;
            var stop = PiJson.Str(message, "stopReason");
            if (stop is "error" or "aborted") continue;
            latest = message;
        }
        return latest;
    }

    public static (string Provider, string ModelId)? GetBranchSelection(
        IReadOnlyList<JsonObject> branch, Func<string, string, ModelInfo?> getModel)
    {
        for (var i = branch.Count - 1; i >= 0; i--)
        {
            var entry = branch[i];
            var type = PiJson.Str(entry, "type");
            if (type == "model_change")
                return (PiJson.Str(entry, "provider") ?? "", PiJson.Str(entry, "modelId") ?? "");
            if (type == "message" && PiJson.Obj(entry, "message") is { } message &&
                PiJson.Str(message, "role") == "assistant" && !VirtualModels.IsVirtualModelMessage(message))
            {
                var response = (PiJson.Str(message, "provider") ?? "", PiJson.Str(message, "model") ?? "");
                var change = FindLastModelChange(branch, i);
                if (change is { } ch)
                {
                    var model = getModel(ch.Provider, ch.ModelId);
                    if (model is not null && IsVirtualModel(model)) return ch;
                }
                return response;
            }
        }
        return null;
    }

    private static bool IsVirtualModelMessage(JsonObject message) => PiJson.Str(message, "api") == VirtualModelConstants.Api;

    private static (string Provider, string ModelId)? FindLastModelChange(IReadOnlyList<JsonObject> branch, int before)
    {
        for (var i = before - 1; i >= 0; i--)
        {
            var entry = branch[i];
            if (PiJson.Str(entry, "type") == "model_change")
                return (PiJson.Str(entry, "provider") ?? "", PiJson.Str(entry, "modelId") ?? "");
        }
        return null;
    }

    public static JsonNode? GetVirtualModelState(IReadOnlyList<JsonObject> branch, string provider, string modelId)
    {
        for (var i = branch.Count - 1; i >= 0; i--)
        {
            var entry = branch[i];
            if (PiJson.Str(entry, "type") != "custom" || PiJson.Str(entry, "customType") != VirtualModelConstants.StateEntry) continue;
            if (PiJson.Obj(entry, "data") is { } data &&
                PiJson.Str(data, "provider") == provider && PiJson.Str(data, "modelId") == modelId)
                return data["state"]?.DeepClone();
        }
        return null;
    }

    public static ModelInfo CreateVirtualModel(VirtualModelDefinition definition)
    {
        var levels = definition.ThinkingLevels ?? ["off"];
        var map = new JsonObject();
        foreach (var level in ThinkingLevels.All)
            map[level] = levels.Contains(level) ? level : null;
        return new ModelInfo
        {
            Id = definition.Id,
            Name = definition.Name,
            Api = VirtualModelConstants.Api,
            Provider = definition.Provider,
            BaseUrl = "",
            Reasoning = levels.Any(l => l != "off"),
            ThinkingLevelMap = map,
            Input = definition.Input ?? ["text", "image"],
            Cost = new ModelCost { Input = 0, Output = 0, CacheRead = 0, CacheWrite = 0 },
            ContextWindow = definition.ContextWindow ?? 0,
            MaxTokens = definition.MaxTokens ?? 0,
        };
    }
}
