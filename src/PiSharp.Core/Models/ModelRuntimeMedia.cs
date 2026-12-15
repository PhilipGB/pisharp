using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Providers;

namespace PiSharp.Core.Models;

public sealed partial class ModelRuntime
{
    private static readonly Dictionary<string, HashSet<string>> ImageApisByProvider = new(StringComparer.Ordinal)
    {
        ["openrouter"] = ["openrouter-chat-images", "openrouter-images"],
        ["radius"] = ["pi-image"],
    };

    private static readonly Dictionary<string, HashSet<string>> ClassifierApisByProvider = new(StringComparer.Ordinal)
    {
        ["baseten"] = ["typesafe-system-one"],
        ["cloudflare-workers-ai"] = ["cloudflare-workers-ai-system-one"],
        ["github-copilot"] = ["openai-decisions", "typesafe-system-one"],
        ["openai"] = ["openai-decisions"],
        ["opencode"] = ["typesafe-system-one"],
        ["opencode-go"] = ["typesafe-system-one"],
        ["openrouter"] = ["typesafe-system-one"],
        ["radius"] = ["pi-decision"],
        ["typesafe"] = ["typesafe-system-one"],
        ["vercel-ai-gateway"] = ["typesafe-system-one"],
    };

    private static ModelInfo WithBaseUrl(ModelInfo model, string? baseUrl)
    {
        if (baseUrl is null || baseUrl == model.BaseUrl) return model;
        return new ModelInfo
        {
            Id = model.Id, Name = model.Name, Api = model.Api, Provider = model.Provider, BaseUrl = baseUrl,
            Type = model.Type, Output = model.Output, Reasoning = model.Reasoning,
            ThinkingLevelMap = model.ThinkingLevelMap, Input = model.Input, InputLimits = model.InputLimits,
            Cost = model.Cost, PromptCache = model.PromptCache, ContextWindow = model.ContextWindow,
            MaxTokens = model.MaxTokens, SamplingParams = model.SamplingParams,
            SamplingParamsByThinkingLevel = model.SamplingParamsByThinkingLevel, Headers = model.Headers,
            Compat = model.Compat, Rank = model.Rank, Label = model.Label, Extra = model.Extra, RawJson = model.RawJson,
        };
    }

    private static string ResolveCloudflareBaseUrl(string baseUrl, IReadOnlyDictionary<string, string>? env)
    {
        if (env is null) return baseUrl;
        var resolved = baseUrl;
        if (env.TryGetValue("CLOUDFLARE_ACCOUNT_ID", out var accountId))
            resolved = resolved.Replace("{CLOUDFLARE_ACCOUNT_ID}", accountId, StringComparison.Ordinal);
        if (env.TryGetValue("CLOUDFLARE_GATEWAY_ID", out var gatewayId))
            resolved = resolved.Replace("{CLOUDFLARE_GATEWAY_ID}", gatewayId, StringComparison.Ordinal);
        return resolved;
    }

    private AuthResult? ResolveAuthForMedia(ModelInfo model, ProviderJsonOptions? options)
    {
        var provider = model.Provider;
        var envOverrides = options?.Env;
        string? GetEnv(string name)
        {
            if (envOverrides is not null && envOverrides.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value))
                return value;
            var ambient = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrEmpty(ambient) ? null : ambient;
        }
        string? ResolveConfigValue(string value)
        {
            var combined = new Dictionary<string, string>();
            if (envOverrides is not null)
                foreach (var (k, v) in envOverrides) combined[k] = v;
            return ConfigValue.Resolve(value, combined);
        }

        AuthResult? baseAuth = null;
        if (options?.ApiKey is not null)
        {
            var key = options.ApiKey;
            if (provider == "cloudflare-workers-ai")
            {
                var account = GetEnv("CLOUDFLARE_ACCOUNT_ID");
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(account)) return null;
                baseAuth = new AuthResult
                {
                    ApiKey = key,
                    Env = new Dictionary<string, string> { ["CLOUDFLARE_ACCOUNT_ID"] = account },
                    Source = "API key",
                    Type = "api_key",
                };
            }
            else
            {
                if (string.IsNullOrEmpty(key)) return null;
                baseAuth = new AuthResult { ApiKey = key, Source = "API key", Type = "api_key" };
            }
        }
        else if (_runtimeKeys.TryGetValue(provider, out var runtimeKey))
        {
            baseAuth = runtimeKey;
        }
        else if (_configured.TryGetValue(provider, out var stored))
        {
            var resolvedKey = stored.ApiKey;
            if (resolvedKey is not null && resolvedKey.StartsWith('!')) resolvedKey = ResolveConfigValue(resolvedKey);
            if (!string.IsNullOrEmpty(resolvedKey) || (stored.Headers?.Count ?? 0) > 0)
            {
                baseAuth = new AuthResult
                {
                    ApiKey = resolvedKey, Headers = stored.Headers, Env = stored.Env, Source = "stored",
                    Type = stored.Type ?? "api_key", AvailableModelIds = stored.AvailableModelIds,
                    AvailableClassifierModelIds = stored.AvailableClassifierModelIds, EnterpriseUrl = stored.EnterpriseUrl,
                };
            }
            else return null;
        }
        else if (Config.Providers.TryGetValue(provider, out var pc) && !string.IsNullOrEmpty(pc.ApiKey))
        {
            var resolved = ResolveConfigValue(pc.ApiKey);
            if (!string.IsNullOrEmpty(resolved))
                baseAuth = new AuthResult
                {
                    ApiKey = resolved,
                    Source = pc.ApiKey.StartsWith('!') ? "models_json_command" : "models_json_key",
                    Type = "api_key",
                };
            else return null;
        }
        if (baseAuth is null && _providerEnvVars.TryGetValue(provider, out var envVar))
        {
            var envValue = GetEnv(envVar);
            if (!string.IsNullOrEmpty(envValue))
                baseAuth = new AuthResult { ApiKey = envValue, Source = "environment", Type = "api_key" };
            else if (provider == "anthropic")
            {
                foreach (var alt in new[] { "ANTHROPIC_OAUTH_TOKEN", "ANTHROPIC_AUTH_TOKEN" })
                {
                    var v = GetEnv(alt);
                    if (!string.IsNullOrEmpty(v))
                    {
                        baseAuth = new AuthResult { ApiKey = v, Source = "environment", Type = "api_key" };
                        break;
                    }
                }
            }
        }
        if (baseAuth is null)
        {
            if (provider == "amazon-bedrock" && (GetEnv("AWS_BEARER_TOKEN_BEDROCK") is not null ||
                GetEnv("AWS_ACCESS_KEY_ID") is not null || GetEnv("AWS_PROFILE") is not null))
                baseAuth = new AuthResult { ApiKey = "ambient", Source = "environment", Type = "api_key" };
            else if (provider == "google-vertex" && GetEnv("GOOGLE_APPLICATION_CREDENTIALS") is not null)
                baseAuth = new AuthResult { ApiKey = "ambient", Source = "environment", Type = "api_key" };
        }
        if (baseAuth is null) return null;
        string? baseUrl = baseAuth.BaseUrl;
        var envOut = baseAuth.Env;
        if (provider == "github-copilot" && baseAuth.Type == "oauth" && !string.IsNullOrEmpty(baseAuth.ApiKey))
            baseUrl = GitHubCopilotBaseUrl(baseAuth.ApiKey, baseAuth.EnterpriseUrl);
        if (provider == "cloudflare-workers-ai")
        {
            var account = baseAuth.Env is not null && baseAuth.Env.TryGetValue("CLOUDFLARE_ACCOUNT_ID", out var storedAccount) &&
                          !string.IsNullOrEmpty(storedAccount)
                ? storedAccount
                : GetEnv("CLOUDFLARE_ACCOUNT_ID");
            if (string.IsNullOrEmpty(baseAuth.ApiKey) || string.IsNullOrEmpty(account)) return null;
            envOut = new Dictionary<string, string> { ["CLOUDFLARE_ACCOUNT_ID"] = account };
        }
        var headers = new Dictionary<string, string>();
        if (baseAuth.Headers is not null)
            foreach (var (key, value) in baseAuth.Headers) headers[key] = value;
        var authHeader = false;
        if (Config.Providers.TryGetValue(provider, out var providerConfig))
        {
            authHeader = providerConfig.AuthHeader;
            var configEnv = new Dictionary<string, string>();
            if (baseAuth.Env is not null)
                foreach (var (k, v) in baseAuth.Env) configEnv[k] = v;
            if (envOverrides is not null)
                foreach (var (k, v) in envOverrides) configEnv[k] = v;
            var resolvedHeaders = ConfigValueBridge.ResolveHeaders(providerConfig.Headers, configEnv);
            if (resolvedHeaders is not null)
                foreach (var (key, value) in resolvedHeaders) headers[key] = value;
        }
        if (authHeader)
        {
            if (string.IsNullOrEmpty(baseAuth.ApiKey)) return null;
            headers["Authorization"] = $"Bearer {baseAuth.ApiKey}";
        }
        return new AuthResult
        {
            ApiKey = baseAuth.ApiKey,
            Headers = headers.Count > 0 ? headers : null,
            BaseUrl = baseUrl,
            Env = envOut,
            Source = baseAuth.Source,
            Type = baseAuth.Type,
            AvailableModelIds = baseAuth.AvailableModelIds,
            AvailableClassifierModelIds = baseAuth.AvailableClassifierModelIds,
            EnterpriseUrl = baseAuth.EnterpriseUrl,
        };
    }

    private static Dictionary<string, string?> MergeMediaHeaders(
        ModelInfo model, AuthResult auth, string? sessionId, Dictionary<string, string?>? requestHeaders,
        Func<Dictionary<string, string?>, Dictionary<string, string?>>? transformHeaders)
    {
        var entries = new List<(string Name, string? Value)>();
        void Merge(IEnumerable<(string Name, string? Value)> source)
        {
            foreach (var (name, value) in source)
            {
                var lower = name.ToLowerInvariant();
                entries.RemoveAll(entry => entry.Name.ToLowerInvariant() == lower);
                entries.Add((name, value));
            }
        }
        var isOpenCode = model.Provider is "opencode" or "opencode-go" ||
                         Uri.TryCreate(model.BaseUrl, UriKind.Absolute, out var uri) && uri.Host == "opencode.ai";
        if (!string.IsNullOrEmpty(sessionId) && isOpenCode)
            Merge([("x-opencode-session", sessionId)]);
        if (auth.Headers is not null)
            Merge(auth.Headers.Select(kv => (kv.Key, (string?)kv.Value)));
        if (model.Headers is not null)
            Merge(model.Headers.Select(kv => (kv.Key, (string?)kv.Value)));
        if (requestHeaders is not null)
            Merge(requestHeaders.Select(kv => (kv.Key, kv.Value)));
        var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in entries) headers[name] = value;
        if (transformHeaders is not null)
            headers = transformHeaders(headers) ?? headers;
        return headers;
    }

    private static IReadOnlyDictionary<string, string>? MergeMediaEnv(AuthResult auth, IReadOnlyDictionary<string, string>? requestEnv)
    {
        if (auth.Env is null && requestEnv is null) return null;
        var env = new Dictionary<string, string>();
        if (auth.Env is not null) foreach (var (k, v) in auth.Env) env[k] = v;
        if (requestEnv is not null) foreach (var (k, v) in requestEnv) env[k] = v;
        return env;
    }

    private ImageRequestOptions BuildImageRequestOptions(
        ModelInfo model, AuthResult auth, ImageRequestOptions? options, out ModelInfo requestModel)
    {
        requestModel = WithBaseUrl(model, auth.BaseUrl);
        var sessionId = options?.SessionId;
        var headers = MergeMediaHeaders(model, auth, sessionId, options?.Headers, options?.TransformHeaders);
        return new ImageRequestOptions
        {
            ApiKey = options?.ApiKey ?? auth.ApiKey,
            Headers = headers,
            Env = MergeMediaEnv(auth, options?.Env),
            Signal = options?.Signal ?? default,
            Fetch = options?.Fetch,
            OnPayload = options?.OnPayload,
            OnResponse = options?.OnResponse,
            TimeoutMs = options?.TimeoutMs,
            MaxRetries = options?.MaxRetries,
            MaxRetryDelayMs = options?.MaxRetryDelayMs,
            AspectRatio = options?.AspectRatio,
            Size = options?.Size,
            SessionId = options?.SessionId,
            Metadata = options?.Metadata,
        };
    }

    private ClassifierRequestOptions BuildClassifierRequestOptions(
        ModelInfo model, AuthResult auth, ClassifierRequestOptions? options, out ModelInfo requestModel)
    {
        requestModel = WithBaseUrl(model, auth.BaseUrl);
        var sessionId = options?.SessionId;
        var headers = MergeMediaHeaders(model, auth, sessionId, options?.Headers, options?.TransformHeaders);
        return new ClassifierRequestOptions
        {
            ApiKey = options?.ApiKey ?? auth.ApiKey,
            Headers = headers,
            Env = MergeMediaEnv(auth, options?.Env),
            Signal = options?.Signal ?? default,
            Fetch = options?.Fetch,
            OnPayload = options?.OnPayload,
            OnResponse = options?.OnResponse,
            TimeoutMs = options?.TimeoutMs,
            MaxRetries = options?.MaxRetries,
            MaxRetryDelayMs = options?.MaxRetryDelayMs,
            Temperature = options?.Temperature,
            SessionId = options?.SessionId,
        };
    }

    private static JsonObject MediaImageErrorResult(ModelInfo model, Exception error, bool aborted)
    {
        var result = ImageApiHelpers.CreateResult(model);
        result["stopReason"] = aborted ? "aborted" : "error";
        result["errorMessage"] = error.Message;
        return result;
    }

    private static JsonObject MediaClassifierErrorResult(ModelInfo model, Exception error, bool aborted)
    {
        var result = ClassifierApiHelpers.CreateResult(model);
        result["stopReason"] = aborted ? "aborted" : "error";
        result["errorMessage"] = error.Message;
        return result;
    }

    public async Task<JsonObject> GenerateImagesAsync(ModelInfo model, JsonObject context, ImageRequestOptions? options = null)
    {
        try
        {
            if (!model.IsImage)
                throw new InvalidOperationException($"Model {model.Provider}/{model.Id} is not an image model");
            if (!HasProvider(model.Provider))
                throw new InvalidOperationException($"Unknown provider: {model.Provider}");
            if (!ImageApisByProvider.TryGetValue(model.Provider, out var supportedApis))
                throw new InvalidOperationException($"Provider {model.Provider} does not support image generation");
            if (!supportedApis.Contains(model.Api))
            {
                var missing = ImageApiHelpers.CreateResult(model);
                return ImageApiHelpers.Fail(missing,
                    $"Provider {model.Provider} has no image generation implementation for \"{model.Api}\"");
            }
            var auth = ResolveAuthForMedia(model, options);
            if (auth is null)
                throw new InvalidOperationException($"Provider is not configured: {model.Provider}");
            var requestOptions = BuildImageRequestOptions(model, auth, options, out var requestModel);
            return model.Api switch
            {
                "openrouter-chat-images" => await OpenRouterChatImagesApi.GenerateAsync(requestModel, context, requestOptions),
                "openrouter-images" => await OpenRouterImagesApi.GenerateAsync(requestModel, context, requestOptions),
                "pi-image" => await PiImageApi.GenerateAsync(requestModel, context, requestOptions),
                _ => ImageApiHelpers.Fail(ImageApiHelpers.CreateResult(model),
                    $"Provider {model.Provider} has no image generation implementation for \"{model.Api}\""),
            };
        }
        catch (Exception error)
        {
            return MediaImageErrorResult(model, error, options?.Signal.IsCancellationRequested == true);
        }
    }

    public async Task<JsonObject> ClassifyAsync(ModelInfo model, JsonObject context, ClassifierRequestOptions? options = null)
    {
        try
        {
            if (!model.IsClassifier)
                throw new InvalidOperationException($"Model {model.Provider}/{model.Id} is not a classifier model");
            if (context["images"] is JsonArray { Count: > 0 } && !model.Input.Contains("image"))
                throw new InvalidOperationException($"Model {model.Provider}/{model.Id} does not accept image input");
            if (!HasProvider(model.Provider))
                throw new InvalidOperationException($"Unknown provider: {model.Provider}");
            if (!ClassifierApisByProvider.TryGetValue(model.Provider, out var supportedApis))
                throw new InvalidOperationException($"Provider {model.Provider} does not support classification");
            if (!supportedApis.Contains(model.Api))
            {
                var missing = ClassifierApiHelpers.CreateResult(model);
                missing["stopReason"] = "error";
                missing["errorMessage"] =
                    $"Provider {model.Provider} has no classifier implementation for \"{model.Api}\"";
                return missing;
            }
            var auth = ResolveAuthForMedia(model, options);
            if (auth is null)
                throw new InvalidOperationException($"Provider is not configured: {model.Provider}");
            var requestOptions = BuildClassifierRequestOptions(model, auth, options, out var requestModel);
            if (model.Provider == "cloudflare-workers-ai")
                requestModel = WithBaseUrl(requestModel,
                    ResolveCloudflareBaseUrl(requestModel.BaseUrl, requestOptions.Env));
            if (model.Provider == "github-copilot")
                requestModel = WithBaseUrl(requestModel, requestModel.BaseUrl.TrimEnd('/') + "/v1");
            return model.Api switch
            {
                "typesafe-system-one" => await SystemOneClassifier.ClassifyTypesafeAsync(requestModel, context, requestOptions),
                "cloudflare-workers-ai-system-one" => await SystemOneClassifier.ClassifyCloudflareAsync(requestModel, context, requestOptions),
                "openai-decisions" => await OpenAiDecisionsClassifier.ClassifyAsync(requestModel, context, requestOptions),
                "pi-decision" => await PiDecisionClassifier.ClassifyAsync(requestModel, context, requestOptions),
                "llama-cpp-classify" => await LlamaCppClassifier.ClassifyAsync(requestModel, context, requestOptions),
                _ => MissingClassifierResult(model),
            };
        }
        catch (Exception error)
        {
            return MediaClassifierErrorResult(model, error, options?.Signal.IsCancellationRequested == true);
        }
    }

    private static JsonObject MissingClassifierResult(ModelInfo model)
    {
        var result = ClassifierApiHelpers.CreateResult(model);
        result["stopReason"] = "error";
        result["errorMessage"] = $"Provider {model.Provider} has no classifier implementation for \"{model.Api}\"";
        return result;
    }
}
