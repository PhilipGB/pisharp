using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Models;

namespace PiSharp.Core.Config;

public sealed class ProviderConfig
{
    public required string Id { get; init; }
    public string? Name { get; init; }
    public string? BaseUrl { get; init; }
    public string? ApiKey { get; init; }
    public string? Api { get; init; }
    public string? OAuth { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    public JsonObject? Compat { get; init; }
    public bool AuthHeader { get; init; }
    public List<JsonObject> Models { get; init; } = [];
    public Dictionary<string, JsonObject> ModelOverrides { get; init; } = new();
}

/// <summary>Immutable credential-blind snapshot of models.json.</summary>
public sealed class ModelConfig
{
    private readonly Dictionary<string, ProviderConfig> _providers;
    public string? Error { get; }

    private ModelConfig(Dictionary<string, ProviderConfig> providers, string? error = null)
    {
        _providers = providers;
        Error = error;
    }

    public IReadOnlyDictionary<string, ProviderConfig> Providers => _providers;

    public static ModelConfig Empty() => new(new Dictionary<string, ProviderConfig>());

    public static ModelConfig Load(string? path)
    {
        if (string.IsNullOrEmpty(path)) return Empty();
        var normalized = Paths.PiPaths.NormalizePath(path);
        if (!File.Exists(normalized)) return Empty();
        string content;
        try { content = File.ReadAllText(normalized); }
        catch (Exception e) { return new ModelConfig(new Dictionary<string, ProviderConfig>(), $"Failed to load models.json: {e.Message}\n\nFile: {normalized}"); }
        content = StripBom(content);
        try
        {
            var node = PiJson.Parse(StripJsonComments(content));
            if (node is not JsonObject root || root["providers"] is not JsonObject providers)
                return new ModelConfig(new Dictionary<string, ProviderConfig>(), $"Invalid models.json schema:\n  - providers: expected object\n\nFile: {normalized}");
            var result = new Dictionary<string, ProviderConfig>();
            foreach (var (providerId, pnode) in providers)
            {
                if (pnode is not JsonObject po)
                {
                    return new ModelConfig(new Dictionary<string, ProviderConfig>(), $"Invalid models.json schema:\n  - providers.{providerId}: expected object\n\nFile: {normalized}");
                }
                var headers = new Dictionary<string, string>();
                if (PiJson.Obj(po, "headers") is { } h)
                    foreach (var kv in h)
                        if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s)) headers[kv.Key] = s;
                var models = new List<JsonObject>();
                if (PiJson.Arr(po, "models") is { } marr)
                    foreach (var m in marr)
                        if (m is JsonObject mo)
                            if (string.IsNullOrEmpty(PiJson.Str(mo, "id")))
                                return new ModelConfig(new Dictionary<string, ProviderConfig>(), $"Invalid models.json schema:\n  - providers.{providerId}.models: id is required\n\nFile: {normalized}");
                            else models.Add(mo);
                var overrides = new Dictionary<string, JsonObject>();
                if (PiJson.Obj(po, "modelOverrides") is { } ov)
                    foreach (var kv in ov)
                        if (kv.Value is JsonObject ovo) overrides[kv.Key] = ovo;
                result[providerId] = new ProviderConfig
                {
                    Id = providerId,
                    Name = PiJson.Str(po, "name"),
                    BaseUrl = PiJson.Str(po, "baseUrl"),
                    ApiKey = PiJson.Str(po, "apiKey"),
                    Api = PiJson.Str(po, "api"),
                    OAuth = PiJson.Str(po, "oauth"),
                    Headers = headers.Count > 0 ? headers : null,
                    Compat = PiJson.Obj(po, "compat")?.DeepClone() as JsonObject,
                    AuthHeader = PiJson.Bool(po, "authHeader") ?? false,
                    Models = models,
                    ModelOverrides = overrides,
                };
            }
            return new ModelConfig(result);
        }
        catch (Exception e)
        {
            return new ModelConfig(new Dictionary<string, ProviderConfig>(), $"Failed to parse models.json: {e.Message}\n\nFile: {normalized}");
        }
    }

    public static string StripBom(string text) => text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;

    public static string StripJsonComments(string input)
    {
        var sb = new System.Text.StringBuilder(input.Length);
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (c == '"')
            {
                sb.Append(c);
                i++;
                while (i < input.Length)
                {
                    sb.Append(input[i]);
                    if (input[i] == '\\' && i + 1 < input.Length)
                    {
                        i++;
                        sb.Append(input[i]);
                    }
                    else if (input[i] == '"') break;
                    i++;
                }
            }
            else if (c == '/' && i + 1 < input.Length && input[i + 1] == '/')
            {
                i += 2;
                while (i < input.Length && input[i] != '\n') i++;
                if (i < input.Length) sb.Append('\n');
            }
            else if (c == '/' && i + 1 < input.Length && input[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < input.Length && !(input[i] == '*' && input[i + 1] == '/')) i++;
                i++;
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }
}
