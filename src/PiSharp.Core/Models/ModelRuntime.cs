using System.Reflection;
using System.Text.Json.Nodes;
using PiSharp.Core.Auth;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Models;

public sealed class AuthResult
{
    public string? ApiKey { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    public string? BaseUrl { get; init; }
    public IReadOnlyDictionary<string, string>? Env { get; init; }
    public string? Source { get; init; }
    public string? Type { get; init; }
    public IReadOnlySet<string>? AvailableModelIds { get; init; }
    public IReadOnlySet<string>? AvailableClassifierModelIds { get; init; }
    public string? EnterpriseUrl { get; init; }
}

internal sealed class StoredCredentialMeta
{
    public required string Type { get; init; }
    public IReadOnlySet<string>? AvailableModelIds { get; init; }
    public IReadOnlySet<string>? AvailableClassifierModelIds { get; init; }
}

/// <summary>Provider/model catalog with models.json overlays and credential resolution.</summary>
public sealed partial class ModelRuntime
{
    private readonly List<ModelInfo> _models = new();
    private readonly Dictionary<string, List<RegisteredVirtualModel>> _virtualModels = new();

    private sealed class RegisteredVirtualModel
    {
        public required ModelInfo Model { get; init; }
        public required VirtualModelRoute Route { get; init; }
    }
    private readonly Dictionary<string, AuthResult?> _runtimeKeys = new();
    private readonly Dictionary<string, AuthResult> _configured = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StoredCredentialMeta> _storedCredentials = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _providerEnvVars = new()
    {
        ["anthropic"] = "ANTHROPIC_API_KEY",
        ["openai"] = "OPENAI_API_KEY",
        ["azure"] = "AZURE_OPENAI_API_KEY",
        ["google"] = "GEMINI_API_KEY",
        ["google-vertex"] = "GOOGLE_CLOUD_API_KEY",
        ["deepseek"] = "DEEPSEEK_API_KEY",
        ["nvidia"] = "NVIDIA_API_KEY",
        ["openrouter"] = "OPENROUTER_API_KEY",
        ["vercel-ai-gateway"] = "AI_GATEWAY_API_KEY",
        ["xai"] = "XAI_API_KEY",
        ["groq"] = "GROQ_API_KEY",
        ["cerebras"] = "CEREBRAS_API_KEY",
        ["mistral"] = "MISTRAL_API_KEY",
        ["fireworks"] = "FIREWORKS_API_KEY",
        ["together"] = "TOGETHER_API_KEY",
        ["baseten"] = "BASETEN_API_KEY",
        ["huggingface"] = "HF_TOKEN",
        ["minimax"] = "MINIMAX_API_KEY",
        ["minimax-cn"] = "MINIMAX_CN_API_KEY",
        ["moonshotai"] = "MOONSHOT_API_KEY",
        ["moonshotai-cn"] = "MOONSHOT_API_KEY",
        ["opencode"] = "OPENCODE_API_KEY",
        ["opencode-go"] = "OPENCODE_API_KEY",
        ["kimi-coding"] = "KIMI_API_KEY",
        ["meta"] = "META_API_KEY",
        ["radius"] = "RADIUS_API_KEY",
        ["ant-ling"] = "ANT_LING_API_KEY",
        ["zai"] = "ZAI_API_KEY",
        ["zai-coding-cn"] = "ZAI_CODING_CN_API_KEY",
        ["github-copilot"] = "COPILOT_GITHUB_TOKEN",
        ["cloudflare-workers-ai"] = "CLOUDFLARE_API_KEY",
        ["cloudflare-ai-gateway"] = "CLOUDFLARE_API_KEY",
        ["qwen-token-plan"] = "QWEN_TOKEN_PLAN_TEAM_API_KEY",
        ["qwen-token-plan-cn"] = "QWEN_TOKEN_PLAN_TEAM_CN_API_KEY",
        ["qwen-token-plan-individual"] = "QWEN_TOKEN_PLAN_INDIVIDUAL_API_KEY",
        ["qwen-token-plan-individual-cn"] = "QWEN_TOKEN_PLAN_INDIVIDUAL_CN_API_KEY",
        ["xiaomi"] = "XIAOMI_API_KEY",
        ["xiaomi-token-plan-cn"] = "XIAOMI_TOKEN_PLAN_CN_API_KEY",
        ["xiaomi-token-plan-ams"] = "XIAOMI_TOKEN_PLAN_AMS_API_KEY",
        ["xiaomi-token-plan-sgp"] = "XIAOMI_TOKEN_PLAN_SGP_API_KEY",
    };

    public ModelConfig Config { get; }
    public string AgentDir { get; }
    public string? ModelsError => Config.Error;

    private readonly Dictionary<string, string> _providerNames = new(StringComparer.OrdinalIgnoreCase);
    public string? AuthJsonError { get; private set; }

    private ModelRuntime(string agentDir, ModelConfig config)
    {
        AgentDir = agentDir;
        Config = config;
        LoadBuiltinCatalog();
        if (config.Error is null) ApplyModelsConfig(config);
    }

    public string? GetProviderName(string provider) =>
        _providerNames.TryGetValue(provider, out var name) ? name : Config.Providers.TryGetValue(provider, out var pc) && !string.IsNullOrEmpty(pc.Name) ? pc.Name : provider;

    public bool HasProvider(string provider) => _models.Any(m => m.Provider == provider) || Config.Providers.ContainsKey(provider);

    public IReadOnlyList<(string Id, string Name)> ProviderInfos()
    {
        var ids = _models.Select(m => m.Provider).Concat(Config.Providers.Keys).Distinct().OrderBy(x => x, StringComparer.Ordinal);
        return ids.Select(id => (id, GetProviderName(id) ?? id)).ToList();
    }

    public IReadOnlyList<(string ProviderId, string Type)> ListCredentials() => _configured
        .Select(kv => (kv.Key, kv.Value.Type ?? "api_key"))
        .ToList();

    public static ModelRuntime Create(string agentDir, string? modelsPath = null, string? authPath = null)
    {
        var path = modelsPath ?? Path.Combine(agentDir, "models.json");
        var config = ModelConfig.Load(path);
        var runtime = new ModelRuntime(agentDir, config);
        runtime.LoadAuthJson(authPath ?? Path.Combine(agentDir, "auth.json"));
        return runtime;
    }

    private void LoadBuiltinCatalog()
    {
        foreach (var provider in BuiltinCatalog.Providers)
        {
            if (!string.IsNullOrEmpty(provider.Name)) _providerNames[provider.Id] = provider.Name!;
            foreach (var model in provider.Models)
            {
                var copy = model;
                if (provider.Headers is not null && copy.Headers is null)
                {
                    var headers = new Dictionary<string, string>(provider.Headers);
                    copy = CloneModelWithHeaders(copy, headers);
                }
                _models.Add(copy);
            }
        }
    }

    private static ModelInfo CloneModelWithHeaders(ModelInfo m, Dictionary<string, string> headers)
    {
        var raw = m.RawJson is null ? null : (JsonObject)m.RawJson.DeepClone();
        if (raw is not null)
        {
            var h = new JsonObject();
            foreach (var kv in headers) h[kv.Key] = kv.Value;
            raw["headers"] = h;
        }
        return new ModelInfo
        {
            Id = m.Id, Name = m.Name, Api = m.Api, Provider = m.Provider, BaseUrl = m.BaseUrl,
            Type = m.Type, Output = m.Output, Reasoning = m.Reasoning, ThinkingLevelMap = m.ThinkingLevelMap,
            Input = m.Input, InputLimits = m.InputLimits, Cost = m.Cost, PromptCache = m.PromptCache,
            ContextWindow = m.ContextWindow, MaxTokens = m.MaxTokens, SamplingParams = m.SamplingParams,
            SamplingParamsByThinkingLevel = m.SamplingParamsByThinkingLevel, Headers = headers, Compat = m.Compat,
            Rank = m.Rank, Label = m.Label, Extra = m.Extra, RawJson = raw,
        };
    }

    private void ApplyModelsConfig(ModelConfig config)
    {
        foreach (var (providerId, provider) in config.Providers)
        {
            // The provider baseUrl override applies to every model type. Provider compat is merged for
            // chat and classifier models (image models carry no compat).
            for (var i = 0; i < _models.Count; i++)
            {
                if (_models[i].Provider != providerId) continue;
                var m = _models[i];
                if (string.IsNullOrEmpty(provider.BaseUrl) && provider.Compat is null) continue;
                var newBaseUrl = !string.IsNullOrEmpty(provider.BaseUrl) ? provider.BaseUrl! : m.BaseUrl;
                JsonObject? newCompat = m.Compat;
                if (provider.Compat is not null && !m.IsImage)
                {
                    newCompat = m.Compat is null ? new JsonObject() : (JsonObject)m.Compat.DeepClone();
                    foreach (var kv in provider.Compat) newCompat[kv.Key] = kv.Value?.DeepClone();
                }
                JsonObject? raw = m.RawJson is null ? null : (JsonObject)m.RawJson.DeepClone();
                if (raw is not null)
                {
                    raw["baseUrl"] = newBaseUrl;
                    if (newCompat is not null && !m.IsImage) raw["compat"] = newCompat.DeepClone();
                }
                _models[i] = new ModelInfo
                {
                    Id = m.Id, Name = m.Name, Api = m.Api, Provider = m.Provider, BaseUrl = newBaseUrl,
                    Type = m.Type, Output = m.Output,
                    Reasoning = m.Reasoning, ThinkingLevelMap = m.ThinkingLevelMap, Input = m.Input, InputLimits = m.InputLimits,
                    Cost = m.Cost, PromptCache = m.PromptCache, ContextWindow = m.ContextWindow, MaxTokens = m.MaxTokens,
                    SamplingParams = m.SamplingParams, SamplingParamsByThinkingLevel = m.SamplingParamsByThinkingLevel,
                    Headers = m.Headers, Compat = newCompat, Rank = m.Rank, Label = m.Label, Extra = m.Extra, RawJson = raw,
                };
            }
            foreach (var modelJson in provider.Models)
            {
                var modelId = PiJson.Str(modelJson, "id");
                var existingIndex = _models.FindIndex(x => x.Provider == providerId && x.IsChat && x.Id == modelId);
                ModelInfo model;
                try
                {
                    model = ModelInfo.FromProviderModelJson(providerId, modelJson, provider.BaseUrl, provider.Api, provider.Compat, ConvertHeaders(provider.Headers));
                }
                catch
                {
                    continue;
                }
                if (string.IsNullOrEmpty(model.Api) || string.IsNullOrEmpty(model.BaseUrl)) continue;
                if (existingIndex >= 0) _models[existingIndex] = model;
                else _models.Add(model);
            }
            foreach (var (modelId, overrideJson) in provider.ModelOverrides)
            {
                for (var i = 0; i < _models.Count; i++)
                {
                    if (_models[i].Provider != providerId || !_models[i].IsChat || _models[i].Id != modelId) continue;
                    _models[i] = ApplyOverride(_models[i], overrideJson);
                }
            }
        }
    }

    private static JsonObject? ConvertHeaders(Dictionary<string, string>? headers)
    {
        if (headers is null || headers.Count == 0) return null;
        var o = new JsonObject();
        foreach (var kv in headers) o[kv.Key] = kv.Value;
        return o;
    }

    private static ModelInfo ApplyOverride(ModelInfo m, JsonObject o)
    {
        var cost = new ModelCost
        {
            Input = PiJson.Double(PiJson.Obj(o, "cost"), "input") ?? m.Cost.Input,
            Output = PiJson.Double(PiJson.Obj(o, "cost"), "output") ?? m.Cost.Output,
            CacheRead = PiJson.Double(PiJson.Obj(o, "cost"), "cacheRead") ?? m.Cost.CacheRead,
            CacheWrite = PiJson.Double(PiJson.Obj(o, "cost"), "cacheWrite") ?? m.Cost.CacheWrite,
            ImageOutput = PiJson.Double(PiJson.Obj(o, "cost"), "imageOutput") ?? m.Cost.ImageOutput,
            Tiers = PiJson.Arr(PiJson.Obj(o, "cost"), "tiers")?.DeepClone() as JsonArray ?? m.Cost.Tiers,
        };
        JsonObject? compat = m.Compat is null ? null : (JsonObject)m.Compat.DeepClone();
        if (PiJson.Obj(o, "compat") is { } oc)
        {
            compat ??= new JsonObject();
            foreach (var kv in oc) compat[kv.Key] = kv.Value?.DeepClone();
        }
        return new ModelInfo
        {
            Id = m.Id,
            Name = PiJson.Str(o, "name") ?? m.Name,
            Api = m.Api,
            Provider = m.Provider,
            BaseUrl = m.BaseUrl,
            Type = m.Type,
            Output = m.Output,
            Reasoning = PiJson.Bool(o, "reasoning") ?? m.Reasoning,
            ThinkingLevelMap = PiJson.Obj(o, "thinkingLevelMap")?.DeepClone() as JsonObject ?? m.ThinkingLevelMap,
            Input = PiJson.Arr(o, "input")?.Select(x => x?.GetValue<string>() ?? "text").ToList() ?? m.Input,
            InputLimits = PiJson.Obj(o, "inputLimits")?.DeepClone() as JsonObject ?? m.InputLimits,
            Cost = cost,
            PromptCache = PiJson.Obj(o, "promptCache")?.DeepClone() as JsonObject ?? m.PromptCache,
            ContextWindow = (int)(PiJson.Long(o, "contextWindow") ?? m.ContextWindow),
            MaxTokens = (int)(PiJson.Long(o, "maxTokens") ?? m.MaxTokens),
            SamplingParams = PiJson.Obj(o, "samplingParams") is { } sp ? Merge(sp, m.SamplingParams) : m.SamplingParams,
            SamplingParamsByThinkingLevel = PiJson.Obj(o, "samplingParamsByThinkingLevel")?.DeepClone() as JsonObject ?? m.SamplingParamsByThinkingLevel,
            Headers = m.Headers,
            Compat = compat,
            Rank = m.Rank,
            Label = m.Label,
            Extra = m.Extra,
            RawJson = m.RawJson is null ? null : (JsonObject)m.RawJson.DeepClone(),
        };
    }

    private static JsonObject Merge(JsonObject overrides, JsonObject? baseObj)
    {
        var result = baseObj is null ? new JsonObject() : (JsonObject)baseObj.DeepClone();
        foreach (var kv in overrides) result[kv.Key] = kv.Value?.DeepClone();
        return result;
    }

    private static HashSet<string>? ReadStringSet(JsonObject cred, string name)
    {
        if (cred[name] is not JsonArray arr) return null;
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in arr)
        {
            if (item is not JsonValue v || !v.TryGetValue<string>(out var s)) return null;
            result.Add(s);
        }
        return result;
    }

    private void LoadAuthJson() => LoadAuthJson(Path.Combine(AgentDir, "auth.json"));

    private void LoadAuthJson(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var root = PiJson.Parse(ModelConfig.StripBom(File.ReadAllText(path))) as JsonObject;
            if (root is null) return;
            foreach (var (providerId, cnode) in root)
            {
                if (cnode is not JsonObject cred) continue;
                var type = PiJson.Str(cred, "type");
                var env = new Dictionary<string, string>();
                if (PiJson.Obj(cred, "env") is { } eo)
                    foreach (var kv in eo)
                        if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s)) env[kv.Key] = s;
                if (type == "api_key")
                {
                    var keyRaw = PiJson.Str(cred, "key");
                    if (!string.IsNullOrEmpty(keyRaw) && keyRaw.StartsWith('!'))
                    {
                        var resolved = ConfigValue.Resolve(keyRaw);
                        if (!string.IsNullOrEmpty(resolved))
                        {
                            _configured[providerId] = new AuthResult { ApiKey = resolved, Env = env, Source = "stored", Type = "api_key" };
                            _storedCredentials[providerId] = new StoredCredentialMeta { Type = "api_key" };
                        }
                    }
                    else if (!string.IsNullOrEmpty(keyRaw))
                    {
                        _configured[providerId] = new AuthResult { ApiKey = keyRaw, Env = env, Source = "stored", Type = "api_key" };
                        _storedCredentials[providerId] = new StoredCredentialMeta { Type = "api_key" };
                    }
                }
                else if (type == "oauth" && PiJson.Str(cred, "access") is { Length: > 0 } access)
                {
                    var availableModelIds = ReadStringSet(cred, "availableModelIds");
                    var availableClassifierModelIds = ReadStringSet(cred, "availableClassifierModelIds");
                    var enterpriseUrl = PiJson.Str(cred, "enterpriseUrl");
                    _configured[providerId] = new AuthResult
                    {
                        ApiKey = access, Env = env, Source = "stored", Type = "oauth",
                        AvailableModelIds = availableModelIds, AvailableClassifierModelIds = availableClassifierModelIds,
                        EnterpriseUrl = enterpriseUrl,
                    };
                    _storedCredentials[providerId] = new StoredCredentialMeta
                    {
                        Type = "oauth", AvailableModelIds = availableModelIds,
                        AvailableClassifierModelIds = availableClassifierModelIds,
                    };
                }
            }
        }
        catch (Exception ex)
        {
            AuthJsonError = $"Failed to read auth.json: {ex.Message}";
            // Invalid auth.json surfaces later through explicit auth commands; lookup treats it as absent.
        }
    }

    public void SetRuntimeApiKey(string provider, string apiKey)
    {
        _runtimeKeys[provider] = new AuthResult { ApiKey = apiKey, Source = "runtime", Type = "api_key" };
        _storedCredentials[provider] = new StoredCredentialMeta { Type = "api_key" };
    }

    public void RemoveRuntimeApiKey(string provider) => _runtimeKeys.Remove(provider);

    public void RegisterVirtualModel(VirtualModelDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.Provider) || string.IsNullOrWhiteSpace(definition.Id))
            throw new InvalidOperationException("Virtual model provider and id must not be empty.");
        var physical = _models.FirstOrDefault(m => m.Provider == definition.Provider && m.Id == definition.Id);
        if (physical is not null && !VirtualModels.IsVirtualModel(physical))
            throw new InvalidOperationException($"Virtual model {definition.Provider}/{definition.Id} conflicts with a physical model.");
        if (!_virtualModels.TryGetValue(definition.Provider, out var list))
        {
            list = new List<RegisteredVirtualModel>();
            _virtualModels[definition.Provider] = list;
        }
        var model = VirtualModels.CreateVirtualModel(definition);
        var replacement = new RegisteredVirtualModel { Model = model, Route = definition.Route };
        var index = list.FindIndex(r => r.Model.Id == definition.Id);
        if (index >= 0) list[index] = replacement; else list.Add(replacement);
    }

    public void UnregisterVirtualModel(string provider, string id)
    {
        if (!_virtualModels.TryGetValue(provider, out var list)) return;
        list.RemoveAll(r => r.Model.Id == id);
        if (list.Count == 0) _virtualModels.Remove(provider);
    }

    private IReadOnlyList<ModelInfo> VirtualModelsFor(string provider) =>
        _virtualModels.TryGetValue(provider, out var list) ? list.Select(r => r.Model).ToList() : [];

    private bool IsVirtualId(string provider, string id) =>
        _virtualModels.TryGetValue(provider, out var list) && list.Any(r => r.Model.Id == id);

    private List<string> PhysicalProviderOrder()
    {
        var result = new List<string>();
        var seen = new HashSet<string>();
        foreach (var model in _models)
            if (seen.Add(model.Provider)) result.Add(model.Provider);
        return result;
    }

    private IEnumerable<ModelInfo> AllModelsInOrder()
    {
        foreach (var provider in PhysicalProviderOrder())
        {
            foreach (var m in _models)
                if (m.Provider == provider && !IsVirtualId(provider, m.Id))
                    yield return m;
            foreach (var vm in VirtualModelsFor(provider)) yield return vm;
        }
        foreach (var provider in _virtualModels.Keys)
        {
            if (PhysicalProviderOrder().Contains(provider)) continue;
            foreach (var vm in VirtualModelsFor(provider)) yield return vm;
        }
    }

    public IReadOnlyList<ModelInfo> GetModels()
    {
        var result = new List<ModelInfo>();
        foreach (var provider in PhysicalProviderOrder())
        {
            result.AddRange(_models.Where(m => m.Provider == provider && m.IsChat && !IsVirtualId(provider, m.Id)));
            result.AddRange(VirtualModelsFor(provider).Where(m => m.IsChat));
        }
        foreach (var provider in _virtualModels.Keys)
        {
            if (PhysicalProviderOrder().Contains(provider)) continue;
            result.AddRange(VirtualModelsFor(provider).Where(m => m.IsChat));
        }
        return result;
    }

    public IReadOnlyList<ModelInfo> GetAllModels() => AllModelsInOrder().ToList();

    public IReadOnlyList<ModelInfo> GetAllModels(string provider)
    {
        var result = new List<ModelInfo>();
        result.AddRange(_models.Where(m => m.Provider == provider && !IsVirtualId(provider, m.Id)));
        result.AddRange(VirtualModelsFor(provider));
        return result;
    }

    public ModelInfo? GetModel(string provider, string id)
    {
        if (_virtualModels.TryGetValue(provider, out var list))
        {
            var virtualModel = list.FirstOrDefault(r => r.Model.Id == id)?.Model;
            if (virtualModel is not null) return virtualModel;
        }
        return _models.FirstOrDefault(m => m.Provider == provider && m.IsChat && m.Id == id && !VirtualModels.IsVirtualModel(m));
    }

    public ModelInfo? GetPhysicalModel(string provider, string id)
    {
        if (IsVirtualId(provider, id)) return null;
        return _models.FirstOrDefault(m => m.Provider == provider && m.IsChat && m.Id == id && !VirtualModels.IsVirtualModel(m));
    }

    public IReadOnlyList<ModelInfo> GetModels(string provider)
    {
        var result = _models.Where(m => m.Provider == provider && m.IsChat && !IsVirtualId(provider, m.Id)).ToList();
        result.AddRange(VirtualModelsFor(provider).Where(m => m.IsChat));
        return result;
    }

    public IReadOnlyList<ModelInfo> GetModelsOfType(string type, string? provider = null)
    {
        IEnumerable<ModelInfo> source = provider is null ? AllModelsInOrder() : GetAllModels(provider);
        return source.Where(m => m.Type == type).ToList();
    }

    public ModelInfo? GetModelOfType(string type, string provider, string id) =>
        GetModelsOfType(type, provider).FirstOrDefault(m => m.Id == id);

    public IReadOnlyList<string> GetProviders()
    {
        var ids = PhysicalProviderOrder();
        foreach (var provider in _virtualModels.Keys)
            if (!ids.Contains(provider)) ids.Add(provider);
        return ids;
    }

    private bool IsVirtualOnlyProvider(string provider) =>
        _virtualModels.ContainsKey(provider) && !_models.Any(m => m.Provider == provider);

    public bool HasConfiguredAuth(string provider) =>
        IsVirtualOnlyProvider(provider) || GetAuthForProvider(provider) is not null;

    private IEnumerable<ModelInfo> FilterAvailableModels(string provider, IEnumerable<ModelInfo> models)
    {
        _storedCredentials.TryGetValue(provider, out var credential);
        if (provider == "openai" && credential?.Type == "oauth")
            return models.Where(m => !m.IsClassifier);
        if (provider == "github-copilot" && credential?.Type == "oauth")
        {
            return models.Where(m =>
            {
                var available = m.IsClassifier ? credential.AvailableClassifierModelIds : credential.AvailableModelIds;
                return available is null || available.Contains(m.Id);
            });
        }
        return models;
    }

    public IReadOnlyList<ModelInfo> GetAllAvailable(string? providerId = null)
    {
        var providers = providerId is null ? GetProviders() : [providerId];
        var result = new List<ModelInfo>();
        foreach (var provider in providers)
        {
            if (!HasConfiguredAuth(provider)) continue;
            result.AddRange(FilterAvailableModels(provider, GetAllModels(provider)));
        }
        return result;
    }

    public IReadOnlyList<ModelInfo> GetAvailable()
    {
        var available = GetAllAvailable().Where(m => m.IsChat).ToList();
        return available.Count > 0 ? available : [];
    }

    public IReadOnlyList<ModelInfo> GetAvailableOfType(string type, string? providerId = null) =>
        GetAllAvailable(providerId).Where(m => m.Type == type).ToList();

    public async Task<ModelRoute> ResolveModelAsync(
        ModelInfo model,
        List<JsonObject> messages,
        string reason,
        string thinkingLevel,
        JsonObject? failedMessage = null,
        JsonNode? state = null,
        CancellationToken signal = default)
    {
        var name = $"Virtual model {model.Provider}/{model.Id}";
        RegisteredVirtualModel? registered = null;
        if (_virtualModels.TryGetValue(model.Provider, out var list))
            registered = list.FirstOrDefault(r => r.Model.Id == model.Id);
        if (registered is null) throw new InvalidOperationException($"{name} is not registered.");
        var latest = VirtualModels.FindLatestResponse(messages);
        ModelInfo? previousModel = null;
        if (latest is not null)
            previousModel = GetPhysicalModel(PiJson.Str(latest, "provider") ?? "", PiJson.Str(latest, "model") ?? "");
        ModelInfo? failedModel = null;
        if (failedMessage is not null)
            failedModel = GetPhysicalModel(PiJson.Str(failedMessage, "provider") ?? "", PiJson.Str(failedMessage, "model") ?? "");
        var request = new ModelRouteRequest
        {
            Model = model,
            ThinkingLevel = thinkingLevel,
            Reason = reason,
            PreviousModel = previousModel,
            PreviousThinkingLevel = previousModel is not null ? PiJson.Str(latest, "thinkingLevel") : null,
            FailedModel = failedModel,
            FailedThinkingLevel = failedModel is not null ? PiJson.Str(failedMessage, "thinkingLevel") : null,
            FailedMessage = failedModel is not null ? failedMessage : null,
            State = state?.DeepClone(),
            Messages = messages,
            Signal = signal,
        };
        var route = await registered.Route(request);
        var target = GetPhysicalModel(route.Model.Provider, route.Model.Id);
        var routed = $"{name} routed to {route.Model.Provider}/{route.Model.Id}";
        if (target is null) throw new InvalidOperationException($"{routed}, which is not a physical model.");
        if (GetAuthForProvider(target.Provider) is null) throw new InvalidOperationException($"{routed}, which has no credentials.");
        return new ModelRoute
        {
            Model = target,
            ThinkingLevel = ThinkingLevels.Clamp(target, route.ThinkingLevel),
            State = route.State?.DeepClone(),
        };
    }

    public AuthResult? GetAuthForProvider(string provider)
    {
        AuthResult? baseAuth = null;
        if (_runtimeKeys.TryGetValue(provider, out var runtimeKey)) baseAuth = runtimeKey;
        else if (_configured.TryGetValue(provider, out var stored))
        {
            // A stored credential owns the provider: never fall through to env/models after a stored entry.
            var resolvedKey = stored.ApiKey;
            if (resolvedKey is not null && resolvedKey.StartsWith('!')) resolvedKey = ConfigValue.Resolve(resolvedKey);
            if (!string.IsNullOrEmpty(resolvedKey) || (stored.Headers?.Count ?? 0) > 0)
                baseAuth = new AuthResult
                {
                    ApiKey = resolvedKey, Headers = stored.Headers, Env = stored.Env, Source = "stored",
                    Type = stored.Type ?? "api_key", AvailableModelIds = stored.AvailableModelIds,
                    AvailableClassifierModelIds = stored.AvailableClassifierModelIds, EnterpriseUrl = stored.EnterpriseUrl,
                };
            else return null;
        }
        else if (Config.Providers.TryGetValue(provider, out var pc) && !string.IsNullOrEmpty(pc.ApiKey))
        {
            var isCommand = pc.ApiKey.StartsWith('!');
            var resolved = ConfigValue.Resolve(pc.ApiKey);
            if (!string.IsNullOrEmpty(resolved))
                baseAuth = new AuthResult { ApiKey = resolved, Source = isCommand ? "models_json_command" : "models_json_key", Type = "api_key" };
            else return null;
        }
        if (baseAuth is null)
        {
            if (_providerEnvVars.TryGetValue(provider, out var envVar))
            {
                var env = Environment.GetEnvironmentVariable(envVar);
                if (!string.IsNullOrEmpty(env)) baseAuth = new AuthResult { ApiKey = env, Source = "environment", Type = "api_key" };
                else if (provider == "anthropic")
                {
                    foreach (var alt in new[] { "ANTHROPIC_OAUTH_TOKEN", "ANTHROPIC_AUTH_TOKEN" })
                    {
                        var v = Environment.GetEnvironmentVariable(alt);
                        if (!string.IsNullOrEmpty(v)) { baseAuth = new AuthResult { ApiKey = v, Source = "environment", Type = "api_key" }; break; }
                    }
                }
            }
        }
        if (baseAuth is null)
        {
            if (provider == "amazon-bedrock" && (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWS_BEARER_TOKEN_BEDROCK")) ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID")) ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWS_PROFILE"))))
                baseAuth = new AuthResult { ApiKey = "ambient", Source = "environment", Type = "api_key" };
            else if (provider == "google-vertex" && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS")))
                baseAuth = new AuthResult { ApiKey = "ambient", Source = "environment", Type = "api_key" };
        }
        if (baseAuth is null) return null;
        string? baseUrl = baseAuth.BaseUrl;
        IReadOnlyDictionary<string, string>? envOut = baseAuth.Env;
        if (provider == "github-copilot" && baseAuth.Type == "oauth" && !string.IsNullOrEmpty(baseAuth.ApiKey))
            baseUrl = GitHubCopilotBaseUrl(baseAuth.ApiKey, baseAuth.EnterpriseUrl);
        if (provider == "cloudflare-workers-ai")
        {
            var accountId = baseAuth.Env is not null && baseAuth.Env.TryGetValue("CLOUDFLARE_ACCOUNT_ID", out var storedAccount)
                ? storedAccount : Environment.GetEnvironmentVariable("CLOUDFLARE_ACCOUNT_ID");
            if (string.IsNullOrEmpty(baseAuth.ApiKey) || string.IsNullOrEmpty(accountId)) return null;
            envOut = new Dictionary<string, string> { ["CLOUDFLARE_ACCOUNT_ID"] = accountId };
        }
        // Apply configured provider headers and authHeader compatibility behavior.
        var headers = new Dictionary<string, string>();
        if (baseAuth.Headers is not null) foreach (var kv in baseAuth.Headers) headers[kv.Key] = kv.Value;
        bool authHeader = false;
        if (Config.Providers.TryGetValue(provider, out var providerConfig))
        {
            authHeader = providerConfig.AuthHeader;
            var resolvedHeaders = ConfigValueBridge.ResolveHeaders(providerConfig.Headers, baseAuth.Env);
            if (resolvedHeaders is not null) foreach (var kv in resolvedHeaders) headers[kv.Key] = kv.Value;
        }
        if (authHeader)
        {
            if (string.IsNullOrEmpty(baseAuth.ApiKey)) return null;
            headers["Authorization"] = $"Bearer {baseAuth.ApiKey}";
        }
        if (headers.Count == 0) headers = null;
        return new AuthResult
        {
            ApiKey = baseAuth.ApiKey,
            Headers = headers,
            BaseUrl = baseUrl,
            Env = envOut,
            Source = baseAuth.Source,
            Type = baseAuth.Type,
            AvailableModelIds = baseAuth.AvailableModelIds,
            AvailableClassifierModelIds = baseAuth.AvailableClassifierModelIds,
            EnterpriseUrl = baseAuth.EnterpriseUrl,
        };
    }

    internal static string GitHubCopilotBaseUrl(string token, string? enterpriseUrl)
    {
        var match = System.Text.RegularExpressions.Regex.Match(token, @"proxy-ep=([^;]+)");
        if (match.Success)
        {
            var proxyHost = match.Groups[1].Value;
            var apiHost = proxyHost.StartsWith("proxy.", StringComparison.Ordinal)
                ? "api." + proxyHost["proxy.".Length..] : proxyHost;
            return $"https://{apiHost}";
        }
        if (!string.IsNullOrEmpty(enterpriseUrl))
        {
            var trimmed = enterpriseUrl.Trim();
            string? domain = null;
            try
            {
                var uri = new Uri(trimmed.Contains("://") ? trimmed : $"https://{trimmed}");
                domain = uri.Host;
            }
            catch { domain = null; }
            if (!string.IsNullOrEmpty(domain)) return $"https://copilot-api.{domain}";
        }
        return "https://api.individual.githubcopilot.com";
    }

    public AuthResult? GetAuth(ModelInfo model)
    {
        var result = GetAuthForProvider(model.Provider);
        if (result is null || model.Headers is null || model.Headers.Count == 0) return result;
        var headers = result.Headers is null ? new Dictionary<string, string>() : new Dictionary<string, string>(result.Headers);
        foreach (var kv in model.Headers) headers[kv.Key] = kv.Value;
        return new AuthResult
        {
            ApiKey = result.ApiKey,
            Headers = headers,
            BaseUrl = result.BaseUrl,
            Env = result.Env,
            Source = result.Source,
            Type = result.Type,
            AvailableModelIds = result.AvailableModelIds,
            AvailableClassifierModelIds = result.AvailableClassifierModelIds,
            EnterpriseUrl = result.EnterpriseUrl,
        };
    }

    public bool IsUsingOAuth(string provider) => GetAuthForProvider(provider)?.Type == "oauth";

    private static JsonObject ReadAuthFileRoot(string path)
    {
        if (!File.Exists(path)) return new JsonObject();
        JsonNode? node;
        try { node = PiJson.Parse(ModelConfig.StripBom(File.ReadAllText(path))); }
        catch (Exception ex) { throw new InvalidOperationException($"Failed to read auth.json: {ex.Message}", ex); }
        if (node is not JsonObject root) throw new InvalidOperationException("Invalid auth.json: expected an object");
        foreach (var (providerId, value) in root)
        {
            if (value is not JsonObject cred) throw new InvalidOperationException($"Invalid auth.json credential for provider \"{providerId}\"");
            var type = PiJson.Str(cred, "type");
            if (type == "api_key") continue;
            if (type == "oauth" && PiJson.Str(cred, "access") is not null && PiJson.Str(cred, "refresh") is not null && PiJson.Double(cred, "expires") is not null) continue;
            throw new InvalidOperationException($"Invalid auth.json credential for provider \"{providerId}\"");
        }
        return root;
    }

    private static void WriteAuthFileRoot(string path, JsonObject root)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json, new System.Text.UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
    }

    private OAuthCredentialStore CreateFileCredentialStore(string providerId)
    {
        var authPath = Path.Combine(AgentDir, "auth.json");
        return new OAuthCredentialStore(
            read: id =>
            {
                var root = ReadAuthFileRoot(authPath);
                return root[id] is JsonObject o ? (JsonObject)o.DeepClone() : null;
            },
            write: (id, cred) =>
            {
                var root = ReadAuthFileRoot(authPath);
                if (cred is null) root.Remove(id);
                else root[id] = cred.DeepClone();
                WriteAuthFileRoot(authPath, root);
            },
            lockKey: authPathKey(authPath));
    }

    private static string authPathKey(string path) => Path.GetFullPath(path);

    private void UpdateConfiguredFromOAuth(string providerId, JsonObject credential, OAuthResolvedAuth resolved)
    {
        var availableModelIds = ReadStringSet(credential, "availableModelIds");
        var availableClassifierModelIds = ReadStringSet(credential, "availableClassifierModelIds");
        var enterpriseUrl = PiJson.Str(credential, "enterpriseUrl");
        _configured[providerId] = new AuthResult
        {
            ApiKey = resolved.ApiKey,
            Headers = resolved.Headers,
            BaseUrl = resolved.BaseUrl,
            Source = "OAuth",
            Type = "oauth",
            AvailableModelIds = availableModelIds,
            AvailableClassifierModelIds = availableClassifierModelIds,
            EnterpriseUrl = enterpriseUrl,
        };
        _storedCredentials[providerId] = new StoredCredentialMeta
        {
            Type = "oauth", AvailableModelIds = availableModelIds,
            AvailableClassifierModelIds = availableClassifierModelIds,
        };
    }

    /// <summary>Resolve auth including OAuth refresh-on-expiry, matching pi-ai Models.getAuth().</summary>
    public async Task<AuthResult?> GetAuthAsync(ModelInfo model, long? minValidityMs = null, IOAuthTransport? transport = null, CancellationToken ct = default)
    {
        var result = await GetAuthForProviderAsync(model.Provider, minValidityMs, transport, ct);
        if (result is null || model.Headers is null || model.Headers.Count == 0) return result;
        var headers = result.Headers is null ? new Dictionary<string, string>() : new Dictionary<string, string>(result.Headers);
        foreach (var kv in model.Headers) headers[kv.Key] = kv.Value;
        return new AuthResult
        {
            ApiKey = result.ApiKey, Headers = headers, BaseUrl = result.BaseUrl, Env = result.Env,
            Source = result.Source, Type = result.Type,
            AvailableModelIds = result.AvailableModelIds, AvailableClassifierModelIds = result.AvailableClassifierModelIds,
            EnterpriseUrl = result.EnterpriseUrl,
        };
    }

    public async Task<AuthResult?> GetAuthForProviderAsync(string provider, long? minValidityMs = null, IOAuthTransport? transport = null, CancellationToken ct = default)
    {
        if (_runtimeKeys.TryGetValue(provider, out var runtimeKey)) return runtimeKey;
        if (!_configured.TryGetValue(provider, out var storedMeta) || storedMeta.Type != "oauth")
            return GetAuthForProvider(provider);
        // Read the current stored credential from disk (or use in-memory). A logged-out provider returns
        // undefined and must not fall through to environment/config keys.
        string authPath = Path.Combine(AgentDir, "auth.json");
        JsonObject? storedRaw;
        try { storedRaw = File.Exists(authPath) ? ReadAuthFileRoot(authPath)[provider] as JsonObject : null; }
        catch { storedRaw = null; }
        if (storedRaw is null) return null;
        if (!PiSharp.Core.Auth.OAuthRuntime.IsOAuthProvider(provider)) return GetAuthForProvider(provider);
        var store = CreateFileCredentialStore(provider);
        var overrides = new PiSharp.Core.Auth.OAuthOverrides
        {
            MinOAuthValidityMs = minValidityMs,
            Transport = transport ?? new PiSharp.Core.Auth.HttpOAuthTransport(),
        };
        var resolved = await PiSharp.Core.Auth.OAuthRuntime.ResolveAsync(store, provider, overrides, ct);
        if (resolved is null)
        {
            _configured.Remove(provider);
            _storedCredentials.Remove(provider);
            return null;
        }
        // Re-read after refresh to update metadata (e.g. availableModelIds).
        JsonObject updated;
        try { updated = (File.Exists(authPath) ? ReadAuthFileRoot(authPath)[provider] as JsonObject : null) ?? storedRaw; }
        catch { updated = storedRaw; }
        UpdateConfiguredFromOAuth(provider, updated, resolved);
        return new AuthResult
        {
            ApiKey = resolved.ApiKey,
            Headers = resolved.Headers,
            BaseUrl = resolved.BaseUrl,
            Source = "OAuth",
            Type = "oauth",
            AvailableModelIds = ReadStringSet(updated, "availableModelIds"),
            AvailableClassifierModelIds = ReadStringSet(updated, "availableClassifierModelIds"),
            EnterpriseUrl = PiJson.Str(updated, "enterpriseUrl"),
        };
    }

    public JsonObject? GetStoredCredential(string provider)
    {
        var authPath = Path.Combine(AgentDir, "auth.json");
        try { return File.Exists(authPath) ? ReadAuthFileRoot(authPath)[provider] as JsonObject : null; }
        catch { return null; }
    }
}

public static partial class ConfigValueBridge
{
    public static Dictionary<string, string>? ResolveHeaders(Dictionary<string, string>? headers, IReadOnlyDictionary<string, string>? env = null)
    {
        if (headers is null) return null;
        var result = new Dictionary<string, string>();
        foreach (var (key, value) in headers)
        {
            var resolved = ConfigValue.Resolve(value, env);
            if (!string.IsNullOrEmpty(resolved)) result[key] = resolved;
        }
        return result.Count > 0 ? result : null;
    }
}
