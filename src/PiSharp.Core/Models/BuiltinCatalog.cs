using System.Reflection;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;

namespace PiSharp.Core.Models;

public sealed class BuiltinProviderInfo
{
    public required string Id { get; init; }
    public string? Name { get; init; }
    public string? BaseUrl { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    public required List<ModelInfo> Models { get; init; }
}

/// <summary>The generated built-in model catalog embedded from the pinned Pi reference.</summary>
public static class BuiltinCatalog
{
    private static readonly Lazy<IReadOnlyList<BuiltinProviderInfo>> ProvidersLazy = new(Load);

    public static IReadOnlyList<BuiltinProviderInfo> Providers => ProvidersLazy.Value;

    private static IReadOnlyList<BuiltinProviderInfo> Load()
    {
        var result = new List<BuiltinProviderInfo>();
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("PiSharp.Core.Resources.models.json");
        if (stream is null) return result;
        using var reader = new StreamReader(stream);
        var node = PiJson.Parse(reader.ReadToEnd());
        if (node is not JsonObject root || root["providers"] is not JsonObject providers) return result;
        foreach (var (providerId, pnode) in providers)
        {
            if (pnode is not JsonObject po) continue;
            var baseUrl = PiJson.Str(po, "baseUrl");
            var headers = new Dictionary<string, string>();
            if (PiJson.Obj(po, "headers") is { } h)
                foreach (var kv in h)
                    if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s)) headers[kv.Key] = s;
            var models = new List<ModelInfo>();
            if (PiJson.Arr(po, "models") is { } marr)
            {
                foreach (var m in marr)
                {
                    if (m is not JsonObject mo) continue;
                    JsonObject? headerObject = null;
                    if (headers.Count > 0)
                    {
                        headerObject = new JsonObject();
                        foreach (var (key, value) in headers) headerObject[key] = value;
                    }
                    models.Add(ModelInfo.FromProviderModelJson(providerId, mo, baseUrl, null, null,
                        headerObject, preserveRaw: true));
                }
            }
            result.Add(new BuiltinProviderInfo
            {
                Id = providerId,
                Name = PiJson.Str(po, "name"),
                BaseUrl = baseUrl,
                Headers = headers.Count > 0 ? headers : null,
                Models = models,
            });
        }
        return result;
    }

    public static IReadOnlyList<string> GetBuiltinProviders() => Providers.Select(p => p.Id).ToList();

    public static ModelInfo? GetBuiltinModel(string provider, string modelId) =>
        GetBuiltinModels(provider).FirstOrDefault(m => m.Id == modelId);

    public static ModelInfo? GetBuiltinImageModel(string provider, string modelId) =>
        GetBuiltinImageModels(provider).FirstOrDefault(m => m.Id == modelId);

    public static ModelInfo? GetBuiltinClassifierModel(string provider, string modelId) =>
        GetBuiltinClassifierModels(provider).FirstOrDefault(m => m.Id == modelId);

    public static List<ModelInfo> GetBuiltinModels(string provider) =>
        Providers.FirstOrDefault(p => p.Id == provider)?.Models.Where(m => m.IsChat).ToList() ?? [];

    public static List<ModelInfo> GetBuiltinImageModels(string provider) =>
        Providers.FirstOrDefault(p => p.Id == provider)?.Models.Where(m => m.IsImage).ToList() ?? [];

    public static List<ModelInfo> GetBuiltinClassifierModels(string provider) =>
        Providers.FirstOrDefault(p => p.Id == provider)?.Models.Where(m => m.IsClassifier).ToList() ?? [];

    public static List<string> GetImageProviders() =>
        Providers.Where(p => p.Models.Any(m => m.IsImage)).Select(p => p.Id).ToList();

    public static ModelInfo? GetImageModel(string provider, string modelId) => GetBuiltinImageModel(provider, modelId);

    public static List<ModelInfo> GetImageModels(string provider) => GetBuiltinImageModels(provider);

    public static List<ModelInfo> GetAllBuiltinModels(string provider)
    {
        var p = Providers.FirstOrDefault(entry => entry.Id == provider);
        if (p is null) return [];
        return [
            .. p.Models.Where(m => m.IsChat),
            .. p.Models.Where(m => m.IsImage),
            .. p.Models.Where(m => m.IsClassifier),
        ];
    }
}
