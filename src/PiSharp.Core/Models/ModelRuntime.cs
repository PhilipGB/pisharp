using System.Reflection;
using System.Text.Json.Nodes;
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
}

/// <summary>Provider/model catalog with models.json overlays and credential resolution.</summary>
public sealed class ModelRuntime
{
    private readonly List<ModelInfo> _models = new();
    private readonly Dictionary<string, AuthResult?> _runtimeKeys = new();
    private readonly Dictionary<string, AuthResult> _configured = new(StringComparer.OrdinalIgnoreCase);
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
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("PiSharp.Core.Resources.models.json");
        if (stream is null) return;
        using var reader = new StreamReader(stream);
        var node = PiJson.Parse(reader.ReadToEnd());
        if (node is not JsonObject root || root["providers"] is not JsonObject providers) return;
        foreach (var (providerId, pnode) in providers)
        {
            if (pnode is not JsonObject po) continue;
            if (PiJson.Str(po, "name") is { Length: > 0 } pname) _providerNames[providerId] = pname;
            var baseUrl = PiJson.Str(po, "baseUrl");
            var headers = new Dictionary<string, string>();
            if (PiJson.Obj(po, "headers") is { } h)
                foreach (var kv in h)
                    if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s)) headers[kv.Key] = s;
            if (PiJson.Arr(po, "models") is not { } marr) continue;
            foreach (var m in marr)
            {
                if (m is not JsonObject mo) continue;
                var modelType = PiJson.Str(mo, "type");
                if (modelType is not null && modelType != "chat") continue;
                var model = ModelInfo.FromProviderModelJson(providerId, mo, baseUrl, null, null, null);
                if (headers.Count > 0 && model.Headers is null)
                {
                    var copy = model.ToJson();
                    var hobj = new JsonObject();
                    foreach (var kv in headers) hobj[kv.Key] = kv.Value;
                    copy["headers"] = hobj;
                }
                _models.Add(model);
            }
        }
    }

    private void ApplyModelsConfig(ModelConfig config)
    {
        foreach (var (providerId, provider) in config.Providers)
        {
            // Built-in provider baseUrl override applies to its models.
            if (!string.IsNullOrEmpty(provider.BaseUrl))
            {
                for (var i = 0; i < _models.Count; i++)
                {
                    if (_models[i].Provider != providerId) continue;
                    var m = _models[i];
                    _models[i] = new ModelInfo
                    {
                        Id = m.Id, Name = m.Name, Api = m.Api, Provider = m.Provider, BaseUrl = provider.BaseUrl!,
                        Reasoning = m.Reasoning, ThinkingLevelMap = m.ThinkingLevelMap, Input = m.Input, InputLimits = m.InputLimits,
                        Cost = m.Cost, PromptCache = m.PromptCache, ContextWindow = m.ContextWindow, MaxTokens = m.MaxTokens,
                        SamplingParams = m.SamplingParams, SamplingParamsByThinkingLevel = m.SamplingParamsByThinkingLevel,
                        Headers = m.Headers, Compat = m.Compat, Rank = m.Rank, Label = m.Label,
                    };
                }
            }
            foreach (var modelJson in provider.Models)
            {
                var existingIndex = _models.FindIndex(x => x.Provider == providerId && x.Id == PiJson.Str(modelJson, "id"));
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
                    if (_models[i].Provider != providerId || _models[i].Id != modelId) continue;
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
        };
    }

    private static JsonObject Merge(JsonObject overrides, JsonObject? baseObj)
    {
        var result = baseObj is null ? new JsonObject() : (JsonObject)baseObj.DeepClone();
        foreach (var kv in overrides) result[kv.Key] = kv.Value?.DeepClone();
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
                            _configured[providerId] = new AuthResult { ApiKey = resolved, Env = env, Source = "stored", Type = "api_key" };
                    }
                    else if (!string.IsNullOrEmpty(keyRaw))
                    {
                        _configured[providerId] = new AuthResult { ApiKey = keyRaw, Env = env, Source = "stored", Type = "api_key" };
                    }
                }
                else if (type == "oauth" && PiJson.Str(cred, "access") is { Length: > 0 } access)
                {
                    _configured[providerId] = new AuthResult { ApiKey = access, Env = env, Source = "stored", Type = "oauth" };
                }
            }
        }
        catch (Exception ex)
        {
            AuthJsonError = $"Failed to read auth.json: {ex.Message}";
            // Invalid auth.json surfaces later through explicit auth commands; lookup treats it as absent.
        }
    }

    public void SetRuntimeApiKey(string provider, string apiKey) =>
        _runtimeKeys[provider] = new AuthResult { ApiKey = apiKey, Source = "runtime", Type = "api_key" };

    public void RemoveRuntimeApiKey(string provider) => _runtimeKeys.Remove(provider);

    public IReadOnlyList<ModelInfo> GetModels() => _models;

    public IReadOnlyList<ModelInfo> GetAllModels() => _models;

    public ModelInfo? GetModel(string provider, string id) =>
        _models.FirstOrDefault(m => m.Provider == provider && m.Id == id);

    public IReadOnlyList<ModelInfo> GetModels(string provider) => _models.Where(m => m.Provider == provider).ToList();

    public IReadOnlyList<string> GetProviders() => _models.Select(m => m.Provider).Distinct().ToList();

    public bool HasConfiguredAuth(string provider) => GetAuthForProvider(provider) is not null;

    public IReadOnlyList<ModelInfo> GetAvailable()
    {
        var available = _models.Where(m => HasConfiguredAuth(m.Provider)).ToList();
        return available.Count > 0 ? available : [];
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
                baseAuth = new AuthResult { ApiKey = resolvedKey, Headers = stored.Headers, Env = stored.Env, Source = "stored", Type = stored.Type ?? "api_key" };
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
            BaseUrl = baseAuth.BaseUrl,
            Env = baseAuth.Env,
            Source = baseAuth.Source,
            Type = baseAuth.Type,
        };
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
        };
    }

    public bool IsUsingOAuth(string provider) => GetAuthForProvider(provider)?.Type == "oauth";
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
