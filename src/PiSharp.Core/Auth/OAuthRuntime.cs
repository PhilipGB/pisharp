using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;

namespace PiSharp.Core.Auth;

public sealed class ModelsError : Exception
{
    public string Code { get; }
    public ModelsError(string code, string message, Exception? cause = null)
        : base(cause is null ? message : $"{message}: {cause.Message}", cause) { Code = code; }
}

public sealed class OAuthRequest
{
    public required string Method { get; init; }
    public required string Url { get; init; }
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Body { get; init; }
}

public sealed class OAuthResponse
{
    public int Status { get; init; }
    public string StatusText { get; init; } = "";
    public string Body { get; init; } = "";
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public interface IOAuthTransport
{
    Task<OAuthResponse> SendAsync(OAuthRequest request, CancellationToken ct);
}

public sealed class HttpOAuthTransport : IOAuthTransport
{
    private readonly HttpClient _client = new() { Timeout = Timeout.InfiniteTimeSpan };
    public async Task<OAuthResponse> SendAsync(OAuthRequest request, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(new HttpMethod(request.Method), request.Url);
        var hasUserAgent = request.Headers.Keys.Any(k => k.Equals("user-agent", StringComparison.OrdinalIgnoreCase));
        if (!hasUserAgent) req.Headers.TryAddWithoutValidation("user-agent", "undici");
        foreach (var (k, v) in request.Headers)
        {
            if (k.Equals("content-type", StringComparison.OrdinalIgnoreCase)) continue;
            req.Headers.TryAddWithoutValidation(k, v);
        }
        if (request.Body is not null)
        {
            var content = new StringContent(request.Body, new UTF8Encoding(false));
            if (request.Headers.TryGetValue("content-type", out var ctype))
                content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(ctype);
            req.Content = content;
        }
        using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in resp.Headers) headers[k] = string.Join(", ", v);
        foreach (var (k, v) in resp.Content.Headers) headers[k] = string.Join(", ", v);
        return new OAuthResponse { Status = (int)resp.StatusCode, StatusText = resp.ReasonPhrase ?? "", Body = body, Headers = headers };
    }
}

public sealed class OAuthResolvedAuth
{
    public string? ApiKey { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    public string? BaseUrl { get; init; }
}

public sealed class OAuthAuthDefinition
{
    public required string ProviderId { get; init; }
    public required string Name { get; init; }
    public bool IsSubscription { get; init; }
    public string? LoginLabel { get; init; }
    public string? SignedInLabel { get; init; }
    public string Gateway { get; init; } = "https://radius.pi.dev";
}

public sealed class OAuthOverrides
{
    public long? MinOAuthValidityMs { get; init; }
    public Func<long> NowMs { get; init; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public Func<string, string?> Env { get; init; } = Environment.GetEnvironmentVariable;
    public IOAuthTransport Transport { get; init; } = new HttpOAuthTransport();
    public Func<string>? RandomToken { get; init; }
}

public sealed class OAuthCredentialStore
{
    private static readonly Dictionary<string, SemaphoreSlim> SharedLocks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _credentials = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly Func<string, JsonObject?>? _read;
    private readonly Action<string, JsonObject?>? _write;
    private readonly string? _lockKey;

    public OAuthCredentialStore(Func<string, JsonObject?>? read = null, Action<string, JsonObject?>? write = null, string? lockKey = null)
    {
        _read = read; _write = write; _lockKey = lockKey;
    }

    private SemaphoreSlim LockFor(string id)
    {
        if (_lockKey is not null)
        {
            lock (SharedLocks)
            {
                var key = _lockKey + "\0" + id;
                if (!SharedLocks.TryGetValue(key, out var shared)) { shared = new SemaphoreSlim(1, 1); SharedLocks[key] = shared; }
                return shared;
            }
        }
        lock (_locks)
        {
            if (!_locks.TryGetValue(id, out var sem)) { sem = new SemaphoreSlim(1, 1); _locks[id] = sem; }
            return sem;
        }
    }

    public async Task<JsonObject?> ReadAsync(string providerId, CancellationToken ct = default)
    {
        if (_read is not null)
        {
            var persisted = _read(providerId);
            return persisted is null ? null : (JsonObject)persisted.DeepClone();
        }
        await Task.CompletedTask;
        return _credentials.TryGetValue(providerId, out var c) ? (JsonObject)c.DeepClone() : null;
    }

    public async Task<JsonObject?> ModifyAsync(string providerId, Func<JsonObject?, Task<JsonObject?>> fn, CancellationToken ct = default)
    {
        var sem = LockFor(providerId);
        await sem.WaitAsync(ct);
        try
        {
            var current = _read is not null
                ? _read(providerId)?.DeepClone() as JsonObject
                : (_credentials.TryGetValue(providerId, out var c) ? (JsonObject)c.DeepClone() : null);
            var next = await fn(current is null ? null : (JsonObject)current.DeepClone());
            var result = next ?? current;
            if (next is not null)
            {
                if (_write is not null) _write(providerId, (JsonObject)next.DeepClone());
                else _credentials[providerId] = (JsonObject)next.DeepClone();
            }
            return result is null ? null : (JsonObject)result.DeepClone();
        }
        finally { sem.Release(); }
    }

    public async Task DeleteAsync(string providerId, CancellationToken ct = default)
    {
        var sem = LockFor(providerId);
        await sem.WaitAsync(ct);
        try
        {
            if (_write is not null) _write(providerId, null);
            else _credentials.Remove(providerId);
        }
        finally { sem.Release(); }
    }
}

public static class OAuthRuntime
{
    private const string AnthropicClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
    private const string OpenAiCodexClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
    private const string KimiClientId = "17e5f671-d194-4dfb-9706-5516cb48c098";
    private const string XaiClientId = "b1a00492-073a-47ea-816f-4c329264a828";
    private const string GoogleUltraSignInAgain = "Your Google AI Ultra plan sign-in is no longer valid. Run /login to sign in again.";
    private const string GoogleUltraDisabledMessage = "Google AI Ultra sign-in is disabled: PiSharp does not bundle upstream Pi OAuth client credentials. Register a Google Desktop OAuth client for PiSharp and set PISHARP_GOOGLE_AI_ULTRA_CLIENT_ID and PISHARP_GOOGLE_AI_ULTRA_CLIENT_SECRET.";
    private const string MetaClientId = "1031625952748946";
    private const string RadiusClientId = "pi-gateway";
    private const string RadiusScope = "gateway offline_access";
    private const string OpenAiDirectScope = "chatgpt.tokens.use.direct";

    private static readonly Dictionary<string, OAuthAuthDefinition> Definitions = new(StringComparer.Ordinal)
    {
        ["anthropic"] = new() { ProviderId = "anthropic", Name = "Anthropic (Claude Pro/Max)", IsSubscription = true },
        ["openai-codex"] = new() { ProviderId = "openai-codex", Name = "OpenAI (ChatGPT Plus/Pro)", IsSubscription = true },
        ["openai"] = new() { ProviderId = "openai", Name = "OpenAI (ChatGPT subscription)", IsSubscription = true, LoginLabel = "Sign in with ChatGPT" },
        ["github-copilot"] = new() { ProviderId = "github-copilot", Name = "GitHub Copilot", IsSubscription = true },
        ["google-ai-ultra"] = new() { ProviderId = "google-ai-ultra", Name = "Google AI Ultra plan", IsSubscription = true, LoginLabel = "Sign in with Google (AI Ultra)", SignedInLabel = "Google AI Ultra plan connected" },
        ["kimi-coding"] = new() { ProviderId = "kimi-coding", Name = "Kimi Code (subscription)", IsSubscription = true, LoginLabel = "Sign in with Kimi Code" },
        ["meta"] = new() { ProviderId = "meta", Name = "Meta (Muse subscription)", IsSubscription = true, LoginLabel = "Sign in with Meta" },
        ["openrouter"] = new() { ProviderId = "openrouter", Name = "OpenRouter OAuth", LoginLabel = "Sign in with OpenRouter" },
        ["xai"] = new() { ProviderId = "xai", Name = "xAI (Grok/X subscription)", IsSubscription = true, LoginLabel = "Sign in with SuperGrok or X Premium" },
        ["radius"] = new() { ProviderId = "radius", Name = "Radius", Gateway = "https://radius.pi.dev" },
    };

    public static IReadOnlyDictionary<string, OAuthAuthDefinition> AllDefinitions => Definitions;
    public static OAuthAuthDefinition? GetDefinition(string providerId) => Definitions.TryGetValue(providerId, out var d) ? d : null;
    public static bool IsOAuthProvider(string providerId) => Definitions.ContainsKey(providerId);

    private static string RequiredString(JsonObject? o, string key) =>
        PiJson.Str(o, key) ?? throw new InvalidOperationException($"Property \"{key}\" is required");

    private static string JsonResponseText(OAuthResponse resp) => PiJson.Stringify(JsonValue.Create(resp.Body)!).Trim('"') is var _ ? resp.Body : resp.Body;

    private static JsonObject? ParseJsonObject(string body)
    {
        try { return PiJson.Parse(body) as JsonObject; } catch { return null; }
    }

    private static string DescribeTokenError(string prefix, int status, JsonObject body)
    {
        var error = PiJson.Str(body, "error") ?? "";
        var desc = PiJson.Str(body, "error_description") ?? "";
        return $"{prefix}: {status} {error} {desc}".Trim();
    }

    private static string GitHubCopilotBaseUrl(string? token, string? enterpriseDomain)
    {
        if (!string.IsNullOrEmpty(token))
        {
            var m = Regex.Match(token, @"proxy-ep=([^;]+)");
            if (m.Success)
            {
                var proxyHost = m.Groups[1].Value;
                var apiHost = proxyHost.StartsWith("proxy.", StringComparison.Ordinal) ? "api." + proxyHost[6..] : proxyHost;
                return $"https://{apiHost}";
            }
        }
        if (!string.IsNullOrEmpty(enterpriseDomain)) return $"https://copilot-api.{enterpriseDomain}";
        return "https://api.individual.githubcopilot.com";
    }

    private static string? NormalizeDomain(string? input)
    {
        var trimmed = (input ?? "").Trim();
        if (trimmed.Length == 0) return null;
        try
        {
            var uri = new Uri(trimmed.Contains("://") ? trimmed : $"https://{trimmed}");
            return uri.Host;
        }
        catch { return null; }
    }

    public static OAuthResolvedAuth ToAuth(string providerId, JsonObject credential)
    {
        switch (providerId)
        {
            case "kimi-coding":
            case "google-ai-ultra":
                return new OAuthResolvedAuth
                {
                    Headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {RequiredString(credential, "access")}" },
                };
            case "github-copilot":
            {
                var enterpriseDomain = NormalizeDomain(PiJson.Str(credential, "enterpriseUrl"));
                return new OAuthResolvedAuth
                {
                    ApiKey = RequiredString(credential, "access"),
                    BaseUrl = GitHubCopilotBaseUrl(PiJson.Str(credential, "access"), enterpriseDomain),
                };
            }
            case "radius":
            {
                var definition = GetDefinition("radius")!;
                AssertRadiusGateway(credential, definition.Gateway);
                return new OAuthResolvedAuth { ApiKey = RequiredString(credential, "access") };
            }
            default:
                return new OAuthResolvedAuth { ApiKey = RequiredString(credential, "access") };
        }
    }

    private static void AssertRadiusGateway(JsonObject credential, string gateway)
    {
        var issuer = PiJson.Str(credential, "gateway");
        var origin = new Uri(gateway).GetLeftPart(UriPartial.Authority);
        if (issuer is not null && issuer != origin)
            throw new InvalidOperationException($"This Radius sign-in is from {issuer}, not {origin}. Sign in to Radius again.");
    }

    private static string FormEncode(IEnumerable<(string Key, string Value)> fields) =>
        string.Join("&", fields.Select(f => $"{Uri.EscapeDataString(f.Key)}={Uri.EscapeDataString(f.Value)}"));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static async Task<JsonObject> RefreshAsync(string providerId, JsonObject credential, OAuthOverrides overrides, CancellationToken ct = default)
    {
        var transport = overrides.Transport;
        var env = overrides.Env;
        var now = overrides.NowMs();
        var refresh = PiJson.Str(credential, "refresh") ?? "";
        switch (providerId)
        {
            case "anthropic":
            {
                OAuthResponse resp;
                try
                {
                    resp = await transport.SendAsync(new OAuthRequest
                    {
                        Method = "POST",
                        Url = "https://platform.claude.com/v1/oauth/token",
                        Headers = { ["Content-Type"] = "application/json", ["Accept"] = "application/json" },
                        Body = PiJson.Stringify(new JsonObject
                        {
                            ["grant_type"] = "refresh_token",
                            ["client_id"] = AnthropicClientId,
                            ["refresh_token"] = refresh,
                        }),
                    }, ct);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"Anthropic token refresh request failed. url=https://platform.claude.com/v1/oauth/token; details=Error: {ex.Message}");
                }
                if (resp.Status < 200 || resp.Status >= 300)
                    throw new InvalidOperationException($"Anthropic token refresh request failed. url=https://platform.claude.com/v1/oauth/token; details=Error: HTTP request failed. status={resp.Status}; url=https://platform.claude.com/v1/oauth/token; body={resp.Body}");
                JsonObject? data;
                try { data = PiJson.Parse(resp.Body) as JsonObject; }
                catch
                {
                    throw new InvalidOperationException($"Anthropic token refresh returned invalid JSON. url=https://platform.claude.com/v1/oauth/token; body={resp.Body}; details=SyntaxError: invalid JSON");
                }
                if (data is null) throw new InvalidOperationException($"Anthropic token refresh returned invalid JSON. url=https://platform.claude.com/v1/oauth/token; body={resp.Body}; details=SyntaxError: invalid JSON");
                return new JsonObject
                {
                    ["type"] = "oauth",
                    ["refresh"] = PiJson.Str(data, "refresh_token"),
                    ["access"] = PiJson.Str(data, "access_token"),
                    ["expires"] = now + (PiJson.Double(data, "expires_in") ?? 0) * 1000 - 5 * 60 * 1000,
                };
            }
            case "openai-codex":
            {
                OAuthResponse resp;
                try
                {
                    resp = await transport.SendAsync(new OAuthRequest
                    {
                        Method = "POST",
                        Url = "https://auth.openai.com/oauth/token",
                        Headers = { ["Content-Type"] = "application/x-www-form-urlencoded" },
                        Body = FormEncode([("grant_type", "refresh_token"), ("refresh_token", refresh), ("client_id", OpenAiCodexClientId)]),
                    }, ct);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"OpenAI Codex token refresh error: {ex.Message}");
                }
                if (resp.Status < 200 || resp.Status >= 300)
                {
                    var text = string.IsNullOrEmpty(resp.Body) ? resp.StatusText : resp.Body;
                    throw new InvalidOperationException($"OpenAI Codex token refresh failed ({resp.Status}): {text}");
                }
                JsonObject? json;
                try { json = PiJson.Parse(resp.Body) as JsonObject; } catch { json = null; }
                if (json is null || string.IsNullOrEmpty(PiJson.Str(json, "access_token")) || string.IsNullOrEmpty(PiJson.Str(json, "refresh_token")) || PiJson.Double(json, "expires_in") is null)
                {
                    var serialized = json is null ? resp.Body : PiJson.Stringify(json);
                    throw new InvalidOperationException($"OpenAI Codex token refresh response missing fields: {serialized}");
                }
                var access = PiJson.Str(json, "access_token")!;
                var accountId = ExtractJwtAccountId(access);
                if (string.IsNullOrEmpty(accountId)) throw new InvalidOperationException("Failed to extract accountId from token");
                return new JsonObject
                {
                    ["type"] = "oauth",
                    ["access"] = access,
                    ["refresh"] = PiJson.Str(json, "refresh_token"),
                    ["expires"] = now + PiJson.Double(json, "expires_in")!.Value * 1000,
                    ["accountId"] = accountId,
                };
            }
            case "openai":
            {
                var clientId = PiJson.Str(credential, "clientId");
                if (string.IsNullOrWhiteSpace(clientId))
                    throw new InvalidOperationException("Stored OpenAI OAuth credential does not contain an issued client ID; reconnect ChatGPT");
                var resp = await transport.SendAsync(new OAuthRequest
                {
                    Method = "POST",
                    Url = "https://auth.openai.com/api/accounts/oauth/token",
                    Headers = { ["accept"] = "application/json", ["content-type"] = "application/x-www-form-urlencoded" },
                    Body = FormEncode([("grant_type", "refresh_token"), ("client_id", clientId!), ("refresh_token", refresh), ("resource", "https://api.openai.com/v1")]),
                }, ct);
                if (resp.Status < 200 || resp.Status >= 300)
                {
                    var body = string.IsNullOrEmpty(resp.Body) ? resp.StatusText : resp.Body;
                    throw new InvalidOperationException($"OpenAI OAuth token request failed ({resp.Status}): {body}");
                }
                JsonNode? parsed;
                try { parsed = PiJson.Parse(resp.Body); } catch { throw new InvalidOperationException("OpenAI OAuth token response must be an object"); }
                if (parsed is not JsonObject token) throw new InvalidOperationException("OpenAI OAuth token response must be an object");
                string RequireString(string field)
                {
                    var val = PiJson.Str(token, field);
                    if (string.IsNullOrWhiteSpace(val)) throw new InvalidOperationException($"OpenAI OAuth token response has invalid {field}");
                    return val!;
                }
                var access = RequireString("access_token");
                var newRefresh = RequireString("refresh_token");
                var scope = RequireString("scope");
                var expiresIn = PiJson.Double(token, "expires_in");
                if (expiresIn is null || !double.IsFinite(expiresIn.Value) || expiresIn <= 0)
                    throw new InvalidOperationException("OpenAI OAuth token response has invalid expires_in");
                var scopes = scope.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
                if (!scopes.Contains(OpenAiDirectScope))
                    throw new InvalidOperationException($"OpenAI OAuth grant did not include {OpenAiDirectScope}");
                return new JsonObject
                {
                    ["type"] = "oauth",
                    ["access"] = access,
                    ["refresh"] = newRefresh,
                    ["expires"] = now + expiresIn.Value * 1000 - 3 * 60 * 1000,
                    ["clientId"] = clientId,
                    ["scopes"] = new JsonArray(scopes.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
                };
            }
            case "github-copilot":
            {
                var enterpriseDomain = NormalizeDomain(PiJson.Str(credential, "enterpriseUrl"));
                var domain = enterpriseDomain ?? "github.com";
                var copilotHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["User-Agent"] = "GitHubCopilotChat/0.35.0",
                    ["Editor-Version"] = "vscode/1.107.0",
                    ["Editor-Plugin-Version"] = "copilot-chat/0.35.0",
                    ["Copilot-Integration-Id"] = "vscode-chat",
                };
                var tokenHeaders = new Dictionary<string, string>(copilotHeaders, StringComparer.OrdinalIgnoreCase)
                {
                    ["Accept"] = "application/json",
                    ["Authorization"] = $"Bearer {refresh}",
                };
                async Task<JsonNode?> FetchJsonAsync(string url, Dictionary<string, string> headers, string method = "GET")
                {
                    var resp = await transport.SendAsync(new OAuthRequest { Method = method, Url = url, Headers = headers }, ct);
                    if (resp.Status < 200 || resp.Status >= 300)
                        throw new InvalidOperationException($"{resp.Status} {resp.StatusText}: {resp.Body}");
                    try { return PiJson.Parse(resp.Body); }
                    catch { throw new InvalidOperationException("Unexpected token in JSON"); }
                }
                var raw = await FetchJsonAsync($"https://api.{domain}/copilot_internal/v2/token", tokenHeaders);
                if (raw is not JsonObject rawObj) throw new InvalidOperationException("Invalid Copilot token response");
                var token = PiJson.Str(rawObj, "token");
                var expiresAt = PiJson.Double(rawObj, "expires_at");
                if (string.IsNullOrEmpty(token) || expiresAt is null) throw new InvalidOperationException("Invalid Copilot token response fields");
                var expires = expiresAt.Value * 1000 - 5 * 60 * 1000;
                var baseUrl = GitHubCopilotBaseUrl(token, enterpriseDomain);
                var modelsHeaders = new Dictionary<string, string>(copilotHeaders, StringComparer.OrdinalIgnoreCase)
                {
                    ["Accept"] = "application/json",
                    ["Authorization"] = $"Bearer {token}",
                    ["X-GitHub-Api-Version"] = "2026-06-01",
                };
                var modelsRaw = await FetchJsonAsync($"{baseUrl}/models", modelsHeaders);
                if (modelsRaw is not JsonObject modelsObj || modelsObj["data"] is not JsonArray data) throw new InvalidOperationException("Invalid Copilot models response");
                var allowPolicyFallback = baseUrl == "https://api.individual.githubcopilot.com";
                var accountModels = new List<JsonObject>();
                foreach (var itemNode in data)
                {
                    if (itemNode is not JsonObject item) continue;
                    var id = PiJson.Str(item, "id");
                    if (string.IsNullOrEmpty(id)) continue;
                    var caps = PiJson.Obj(item, "capabilities");
                    var supports = PiJson.Obj(caps, "supports");
                    if (supports is not null && PiJson.Bool(supports, "tool_calls") == false) continue;
                    accountModels.Add(item);
                }
                var classifierModelIds = accountModels.Where(m => PiJson.Str(PiJson.Obj(m, "capabilities"), "type") == "decisions" && PiJson.Str(PiJson.Obj(m, "policy"), "state") != "disabled").Select(m => PiJson.Str(m, "id")!).ToList();
                var pickerModelIds = accountModels.Where(m => PiJson.Bool(m, "model_picker_enabled") == true && PiJson.Str(PiJson.Obj(m, "policy"), "state") != "disabled").Select(m => PiJson.Str(m, "id")!).ToList();
                var usePolicyFallback = allowPolicyFallback && pickerModelIds.Count == 0;
                var availableModelIds = pickerModelIds.Count > 0 || !usePolicyFallback
                    ? pickerModelIds
                    : accountModels.Where(m => PiJson.Str(PiJson.Obj(m, "policy"), "state") == "enabled").Select(m => PiJson.Str(m, "id")!).ToList();
                var result = new JsonObject
                {
                    ["type"] = "oauth",
                    ["refresh"] = refresh,
                    ["access"] = token,
                    ["expires"] = expires,
                };
                if (enterpriseDomain is not null) result["enterpriseUrl"] = enterpriseDomain;
                result["availableModelIds"] = new JsonArray(availableModelIds.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
                result["availableClassifierModelIds"] = new JsonArray(classifierModelIds.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
                return result;
            }
            case "google-ai-ultra":
                return await RefreshGoogleAiUltraAsync(credential, overrides, ct);
            case "kimi-coding":
            {
                var oauthHost = (env("KIMI_CODE_OAUTH_HOST") ?? env("KIMI_OAUTH_HOST") ?? "https://auth.kimi.com").TrimEnd('/');
                Exception? lastError = null;
                for (var attempt = 0; attempt <= 3; attempt++)
                {
                    if (attempt > 0) await Task.Delay(1000 * (1 << (attempt - 1)), ct);
                    OAuthResponse resp;
                    try
                    {
                        resp = await transport.SendAsync(new OAuthRequest
                        {
                            Method = "POST",
                            Url = $"{oauthHost}/api/oauth/token",
                            Headers = { ["Content-Type"] = "application/x-www-form-urlencoded", ["Accept"] = "application/json" },
                            Body = FormEncode([("client_id", KimiClientId), ("grant_type", "refresh_token"), ("refresh_token", refresh)]),
                        }, ct);
                    }
                    catch (Exception ex)
                    {
                        lastError = new InvalidOperationException(ex.Message);
                        continue;
                    }
                    JsonObject? json = ParseJsonObject(resp.Body);
                    if (resp.Status >= 200 && resp.Status < 300)
                    {
                        var access = PiJson.Str(json, "access_token");
                        var newRefresh = PiJson.Str(json, "refresh_token");
                        var expiresIn = PiJson.Double(json, "expires_in");
                        if (string.IsNullOrEmpty(access) || string.IsNullOrEmpty(newRefresh) || expiresIn is null || !double.IsFinite(expiresIn.Value) || expiresIn <= 0)
                        {
                            var serialized = json is null ? "null" : PiJson.Stringify(json);
                            throw new InvalidOperationException($"Kimi Code token refresh response missing fields: {serialized}");
                        }
                        return new JsonObject
                        {
                            ["type"] = "oauth",
                            ["access"] = access,
                            ["refresh"] = newRefresh,
                            ["expires"] = now + expiresIn.Value * 1000,
                        };
                    }
                    var errText = PiJson.Str(json, "error");
                    if (resp.Status is 401 or 403 || errText == "invalid_grant")
                    {
                        var desc = PiJson.Str(json, "error_description");
                        var description = desc is not null ? $": {desc}" : "";
                        throw new InvalidOperationException($"Kimi Code token refresh unauthorized (status {resp.Status}){description}");
                    }
                    if ((resp.Status == 429 || resp.Status >= 500) && attempt < 3)
                    {
                        lastError = new InvalidOperationException($"Kimi Code token refresh failed with status {resp.Status}");
                        continue;
                    }
                    var text = json is null ? "null" : PiJson.Stringify(json);
                    throw new InvalidOperationException($"Kimi Code token refresh failed with status {resp.Status}{(text.Length > 0 ? $": {text}" : "")}");
                }
                throw lastError ?? new InvalidOperationException("Kimi Code token refresh failed");
            }
            case "meta":
            {
                var resp = await transport.SendAsync(new OAuthRequest
                {
                    Method = "POST",
                    Url = "https://api.meta.ai/muse-code/key",
                    Headers =
                    {
                        ["Accept"] = "application/json",
                        ["Authorization"] = $"Bearer {refresh}",
                        ["Content-Type"] = "application/json",
                        ["x-api-version"] = "1.0.0",
                    },
                    Body = "{}",
                }, ct);
                JsonObject? json = ParseJsonObject(resp.Body);
                string ErrorDetail(JsonObject? j)
                {
                    foreach (var key in new[] { "error_description", "detail", "message", "error" })
                    {
                        var val = PiJson.Str(j, key);
                        if (!string.IsNullOrWhiteSpace(val)) return $": {val!.Trim()}";
                    }
                    return "";
                }
                if (resp.Status is 401 or 403)
                    throw new InvalidOperationException($"Meta session expired (status {resp.Status}). Run `/login meta` to sign in again.{ErrorDetail(json)}");
                if (resp.Status < 200 || resp.Status >= 300)
                    throw new InvalidOperationException($"Meta API key mint failed with status {resp.Status}{ErrorDetail(json)}");
                var apiKey = PiJson.Str(json, "api_key");
                if (string.IsNullOrEmpty(apiKey))
                {
                    var actionUrl = TrustedHttpUrl(PiJson.Str(json, "action_url"));
                    throw new InvalidOperationException($"Meta did not issue an API key.{(actionUrl is not null ? $" Complete setup at {actionUrl}" : "")}");
                }
                return new JsonObject
                {
                    ["type"] = "oauth",
                    ["refresh"] = refresh,
                    ["access"] = apiKey,
                    ["expires"] = now + 24 * 60 * 60 * 1000,
                };
            }
            case "openrouter":
                return (JsonObject)credential.DeepClone();
            case "radius":
            {
                var definition = GetDefinition("radius")!;
                AssertRadiusGateway(credential, definition.Gateway);
                var origin = new Uri(definition.Gateway).GetLeftPart(UriPartial.Authority);
                var resp = await transport.SendAsync(new OAuthRequest
                {
                    Method = "POST",
                    Url = $"{origin}/v1/oauth/token",
                    Headers = { ["accept"] = "application/json", ["content-type"] = "application/x-www-form-urlencoded" },
                    Body = FormEncode([("grant_type", "refresh_token"), ("client_id", RadiusClientId), ("refresh_token", refresh)]),
                }, ct);
                if (resp.Status < 200 || resp.Status >= 300)
                {
                    string? oauthError = null, description = null;
                    if (!string.IsNullOrEmpty(resp.Body))
                    {
                        var parsed = ParseJsonObject(resp.Body);
                        if (parsed is not null)
                        {
                            oauthError = PiJson.Str(parsed, "error");
                            description = PiJson.Str(parsed, "error_description");
                        }
                        else description = resp.Body;
                    }
                    var detail = oauthError is not null ? (description is not null ? $"{oauthError}: {description}" : oauthError) : (description ?? resp.Status.ToString());
                    throw new InvalidOperationException($"Radius OAuth token request failed: {detail}");
                }
                JsonObject? data;
                try { data = PiJson.Parse(resp.Body) as JsonObject; } catch { data = null; }
                var result = new JsonObject
                {
                    ["type"] = "oauth",
                    ["access"] = PiJson.Str(data, "access_token"),
                    ["refresh"] = PiJson.Str(data, "refresh_token"),
                    ["expires"] = now + (PiJson.Double(data, "expires_in") ?? 0) * 1000 - 60_000,
                };
                if (data is not null && data.TryGetPropertyValue("scope", out var scopeNode)) result["scope"] = scopeNode?.DeepClone();
                result["gateway"] = origin;
                return result;
            }
            case "xai":
            {
                var resp = await transport.SendAsync(new OAuthRequest
                {
                    Method = "POST",
                    Url = "https://auth.x.ai/oauth2/token",
                    Headers = { ["Accept"] = "application/json", ["Content-Type"] = "application/x-www-form-urlencoded" },
                    Body = FormEncode([("grant_type", "refresh_token"), ("client_id", XaiClientId), ("refresh_token", refresh)]),
                }, ct);
                JsonObject? body;
                try { body = PiJson.Parse(resp.Body) as JsonObject; } catch { throw new InvalidOperationException($"xAI OAuth returned invalid JSON (HTTP {resp.Status})"); }
                if (body is null) throw new InvalidOperationException($"xAI OAuth returned invalid JSON (HTTP {resp.Status})");
                if (resp.Status < 200 || resp.Status >= 300)
                {
                    var err = PiJson.Str(body, "error");
                    var desc = PiJson.Str(body, "error_description");
                    var detail = string.Join(": ", new[] { err, desc }.Where(s => !string.IsNullOrEmpty(s)));
                    throw new InvalidOperationException($"xAI OAuth token refresh failed (HTTP {resp.Status}){(detail.Length > 0 ? $": {detail}" : "")}");
                }
                string RequiredField(string field)
                {
                    var val = PiJson.Str(body, field);
                    if (string.IsNullOrEmpty(val)) throw new InvalidOperationException($"Invalid xAI OAuth response field: {field}");
                    return val!;
                }
                var access = RequiredField("access_token");
                var newRefresh = !body.ContainsKey("refresh_token") ? refresh : RequiredField("refresh_token");
                double expiresInSeconds;
                if (!body.ContainsKey("expires_in")) expiresInSeconds = 3600;
                else
                {
                    var val = PiJson.Double(body, "expires_in");
                    if (val is null || !double.IsFinite(val.Value) || val <= 0) throw new InvalidOperationException("Invalid xAI OAuth response field: expires_in");
                    expiresInSeconds = val.Value;
                }
                return new JsonObject
                {
                    ["type"] = "oauth",
                    ["access"] = access,
                    ["refresh"] = newRefresh,
                    ["expires"] = now + expiresInSeconds * 1000 - 5 * 60 * 1000,
                };
            }
            default:
                throw new InvalidOperationException($"Provider {providerId} has no OAuth handler");
        }
    }

    private static string? TrustedHttpUrl(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https")) return null;
        return uri.AbsoluteUri;
    }

    private static string? ExtractJwtAccountId(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3) return null;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
            var obj = PiJson.Parse(json) as JsonObject;
            var auth = PiJson.Obj(obj, "https://api.openai.com/auth");
            return PiJson.Str(auth, "chatgpt_account_id");
        }
        catch { return null; }
    }

    private static (string ClientId, string ClientSecret) GoogleUltraClient(Func<string, string?> env)
    {
        var clientId = env("PISHARP_GOOGLE_AI_ULTRA_CLIENT_ID");
        var clientSecret = env("PISHARP_GOOGLE_AI_ULTRA_CLIENT_SECRET");
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            throw new InvalidOperationException(GoogleUltraDisabledMessage);
        return (clientId!, clientSecret!);
    }

    private static async Task<JsonObject> RefreshGoogleAiUltraAsync(JsonObject credential, OAuthOverrides overrides, CancellationToken ct)
    {
        var now = overrides.NowMs();
        var transport = overrides.Transport;
        var key = PiJson.Obj(credential, "dpopKey");
        foreach (var field in new[] { "kty", "crv", "x", "y", "d" })
            if (PiJson.Str(key, field) is null) throw new InvalidOperationException(GoogleUltraSignInAgain);
        var googleClient = GoogleUltraClient(overrides.Env);
        var refreshToken = PiJson.Str(credential, "refresh") ?? "";
        string? nonce = PiJson.Str(credential, "dpopNonce");
        long? iat = null;
        string MakeProof()
        {
            var header = new JsonObject
            {
                ["typ"] = "dpop+jwt",
                ["alg"] = "ES256",
                ["jwk"] = new JsonObject
                {
                    ["kty"] = PiJson.Str(key, "kty"),
                    ["crv"] = PiJson.Str(key, "crv"),
                    ["x"] = PiJson.Str(key, "x"),
                    ["y"] = PiJson.Str(key, "y"),
                },
            };
            var random = overrides.RandomToken is not null
                ? Encoding.UTF8.GetBytes(overrides.RandomToken())
                : RandomNumberGenerator.GetBytes(18);
            var payload = new JsonObject
            {
                ["jti"] = Base64Url(random),
                ["htm"] = "POST",
                ["htu"] = "https://oauth2.googleapis.com/token",
                ["iat"] = iat ?? now / 1000,
            };
            if (nonce is not null) payload["nonce"] = nonce;
            var input = $"{Base64Url(Encoding.UTF8.GetBytes(PiJson.Stringify(header)))}.{Base64Url(Encoding.UTF8.GetBytes(PiJson.Stringify(payload)))}";
            using var ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = Base64UrlDecode(PiJson.Str(key, "d")!),
                Q = new ECPoint
                {
                    X = Base64UrlDecode(PiJson.Str(key, "x")!),
                    Y = Base64UrlDecode(PiJson.Str(key, "y")!),
                },
            });
            var signature = ecdsa.SignData(Encoding.UTF8.GetBytes(input), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return $"{input}.{Base64Url(signature)}";
        }
        async Task<(OAuthResponse Resp, JsonObject Body, string? Nonce, long? ServerTime)> PostAsync()
        {
            var proof = MakeProof();
            var resp = await transport.SendAsync(new OAuthRequest
            {
                Method = "POST",
                Url = "https://oauth2.googleapis.com/token",
                Headers = { ["Content-Type"] = "application/x-www-form-urlencoded", ["Accept"] = "application/json", ["DPoP"] = proof },
                Body = FormEncode([("grant_type", "refresh_token"), ("refresh_token", refreshToken), ("client_id", googleClient.ClientId), ("client_secret", googleClient.ClientSecret)]),
            }, ct);
            var body = ParseJsonObject(resp.Body) ?? new JsonObject { ["error"] = $"HTTP {resp.Status}", ["error_description"] = resp.Body };
            var newNonce = resp.Headers.TryGetValue("dpop-nonce", out var n) ? n : null;
            long? serverTime = null;
            if (resp.Headers.TryGetValue("date", out var dateHeader) && DateTimeOffset.TryParse(dateHeader, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                serverTime = dt.ToUnixTimeSeconds();
            return (resp, body, newNonce, serverTime);
        }
        var result = await PostAsync();
        for (var retry = 0; retry < 2; retry++)
        {
            var err = PiJson.Str(result.Body, "error");
            if (err == "use_dpop_nonce" && result.Nonce is not null && nonce != result.Nonce) nonce = result.Nonce;
            else if (err == "invalid_dpop_proof" && iat is null && result.ServerTime is not null) iat = result.ServerTime;
            else break;
            result = await PostAsync();
        }
        if (result.Resp.Status != 200 || string.IsNullOrEmpty(PiJson.Str(result.Body, "access_token")))
        {
            var err = PiJson.Str(result.Body, "error");
            if (err is "invalid_grant" or "unauthorized_client") throw new InvalidOperationException(GoogleUltraSignInAgain);
            throw new InvalidOperationException(DescribeTokenError("Google token refresh failed", result.Resp.Status, result.Body));
        }
        var outObj = (JsonObject)credential.DeepClone();
        outObj["access"] = PiJson.Str(result.Body, "access_token");
        outObj["expires"] = now + (PiJson.Double(result.Body, "expires_in") ?? 3599) * 1000;
        var dpopNonce = result.Nonce ?? nonce;
        if (!string.IsNullOrEmpty(dpopNonce)) outObj["dpopNonce"] = dpopNonce;
        return outObj;
    }

    private static byte[] Base64UrlDecode(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        return Convert.FromBase64String(s);
    }

    private static bool IsOAuthCredential(JsonObject c) => PiJson.Str(c, "type") == "oauth";
    private static double ExpiresOf(JsonObject? c) => PiJson.Double(c, "expires") ?? 0;

    /// <summary>Resolve provider auth including OAuth refresh-on-expiry and double-checked locking, matching Models.getAuth().</summary>
    public static async Task<OAuthResolvedAuth?> ResolveAsync(
        OAuthCredentialStore store,
        string providerId,
        OAuthOverrides overrides,
        CancellationToken ct = default)
    {
        if (!Definitions.ContainsKey(providerId)) return null;
        JsonObject? stored;
        try { stored = await store.ReadAsync(providerId, ct); }
        catch (Exception ex) { throw new ModelsError("auth", $"Credential store read failed for {providerId}", ex); }
        if (stored is null) return null;
        if (!IsOAuthCredential(stored)) return null;
        var minValidity = Math.Max(5 * 60 * 1000L, overrides.MinOAuthValidityMs ?? 0);
        bool ExpiresSoon(JsonObject c) => (double)overrides.NowMs() + minValidity >= ExpiresOf(c);
        var credential = (JsonObject)stored.DeepClone();
        if (ExpiresSoon(credential))
        {
            JsonObject? post;
            try
            {
                post = await store.ModifyAsync(providerId, async current =>
                {
                    if (current is null || !IsOAuthCredential(current)) return null;
                    if (!ExpiresSoon(current)) return null;
                    try
                    {
                        return await RefreshAsync(providerId, current, overrides, ct);
                    }
                    catch (Exception ex)
                    {
                        throw new ModelsError("oauth", $"OAuth refresh failed for {providerId}", ex);
                    }
                }, ct);
            }
            catch (ModelsError) { throw; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                throw new ModelsError("auth", $"Credential store modify failed for {providerId}", ex);
            }
            if (post is null || !IsOAuthCredential(post)) return null;
            credential = post;
            if (overrides.MinOAuthValidityMs is not null && ExpiresSoon(credential))
                throw new ModelsError("oauth", $"OAuth refresh returned a token that expires too soon for {providerId}");
        }
        try
        {
            return ToAuth(providerId, credential);
        }
        catch (Exception ex)
        {
            throw new ModelsError("oauth", $"OAuth auth derivation failed for {providerId}", ex);
        }
    }
}
