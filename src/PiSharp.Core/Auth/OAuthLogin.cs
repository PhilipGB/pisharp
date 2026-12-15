using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;

namespace PiSharp.Core.Auth;

public interface IOAuthLoginPrompt
{
    Task<string> AskAsync(string message, bool secret, CancellationToken ct);
    void Info(string message);
}

public static class OAuthLogin
{
    private const string AnthropicClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
    private const string OpenAiCodexClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
    private const string KimiClientId = "17e5f671-d194-4dfb-9706-5516cb48c098";
    private const string XaiClientId = "b1a00492-073a-47ea-816f-4c329264a828";
    private const string MetaClientId = "1031625952748946";
    private const string GoogleQuotaScope = "https://www.googleapis.com/auth/generative-language.peruserquota";
    private const string GithubCopilotClientId = "Iv1.b507a08c87ecfe98";

    private static string B64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static (string Verifier, string Challenge) Pkce()
    {
        var verifier = B64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = B64Url(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));
        return (verifier, challenge);
    }

    private static async Task<OAuthResponse> SendForm(IOAuthTransport t, string url, IEnumerable<(string, string)> fields, Dictionary<string, string>? headers, CancellationToken ct)
    {
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Accept"] = "application/json", ["Content-Type"] = "application/x-www-form-urlencoded" };
        if (headers is not null) foreach (var kv in headers) h[kv.Key] = kv.Value;
        return await t.SendAsync(new OAuthRequest { Method = "POST", Url = url, Headers = h, Body = string.Join("&", fields.Select(f => $"{Uri.EscapeDataString(f.Item1)}={Uri.EscapeDataString(f.Item2)}")) }, ct);
    }

    private static async Task<OAuthResponse> SendJson(IOAuthTransport t, string url, JsonNode body, Dictionary<string, string>? headers, CancellationToken ct)
    {
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Accept"] = "application/json", ["Content-Type"] = "application/json" };
        if (headers is not null) foreach (var kv in headers) h[kv.Key] = kv.Value;
        return await t.SendAsync(new OAuthRequest { Method = "POST", Url = url, Headers = h, Body = PiJson.Stringify(body) }, ct);
    }

    private static JsonObject ParseJson(OAuthResponse resp) =>
        (resp.Status is >= 200 and < 300 ? PiJson.Parse(resp.Body) as JsonObject : null) ?? new JsonObject();

    private static string Require(JsonObject o, string key) =>
        PiJson.Str(o, key) is { Length: > 0 } v ? v : throw new InvalidOperationException($"OAuth response missing {key}");

    private static string ParseCodeOrUrl(string input, out string? state)
    {
        var value = input.Trim();
        state = null;
        try
        {
            var uri = new Uri(value);
            var q = System.Web.HttpUtility.ParseQueryString(uri.Query);
            state = q["state"];
            return q["code"] ?? throw new InvalidOperationException("Missing authorization code");
        }
        catch (UriFormatException) { }
        if (value.Contains('#'))
        {
            var parts = value.Split('#', 2);
            state = parts[1];
            return parts[0];
        }
        if (value.Contains("code="))
        {
            var q = System.Web.HttpUtility.ParseQueryString(value.TrimStart('?'));
            state = q["state"];
            return q["code"] ?? throw new InvalidOperationException("Missing authorization code");
        }
        return value;
    }

    private static async Task<string> PollDeviceAsync(IOAuthTransport t, string url, Func<int, Task<(bool Done, string? Value, string? Error, int? Interval)>> poll, int intervalSeconds, int expiresSeconds, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(expiresSeconds);
        var interval = Math.Max(1, intervalSeconds);
        var first = true;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!first) await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            first = false;
            var (done, value, error, serverInterval) = await poll(interval);
            if (done) return value!;
            if (error is not null) throw new InvalidOperationException(error);
            if (serverInterval is { } si && si > 0) interval = Math.Max(1, si);
        }
        throw new InvalidOperationException("Device flow timed out");
    }

    public static async Task<JsonObject> LoginAsync(string providerId, IOAuthLoginPrompt prompt, IOAuthTransport transport, Func<string, string?> env, bool noBrowser, CancellationToken ct = default)
    {
        switch (providerId)
        {
            case "anthropic":
            {
                var (verifier, challenge) = Pkce();
                var redirect = "http://localhost:53692/callback";
                var url = "https://claude.ai/oauth/authorize?" + string.Join("&", new Dictionary<string, string>
                {
                    ["code"] = "true", ["client_id"] = AnthropicClientId, ["response_type"] = "code",
                    ["redirect_uri"] = redirect, ["scope"] = "org:create_api_key user:profile user:inference user:sessions:claude_code user:mcp_servers user:file_upload",
                    ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["state"] = verifier,
                }.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
                prompt.Info($"Open this URL in your browser:\n{url}");
                var input = await prompt.AskAsync("Complete login in your browser, or paste the authorization code / redirect URL:", false, ct);
                var code = ParseCodeOrUrl(input, out var state);
                var resp = await SendJson(transport, "https://platform.claude.com/v1/oauth/token", new JsonObject
                {
                    ["grant_type"] = "authorization_code", ["client_id"] = AnthropicClientId, ["code"] = code,
                    ["state"] = state ?? verifier, ["redirect_uri"] = redirect, ["code_verifier"] = verifier,
                }, null, ct);
                if (resp.Status is < 200 or >= 300) throw new InvalidOperationException($"Anthropic token exchange failed. status={resp.Status}; body={resp.Body}");
                var token = ParseJson(resp);
                return new JsonObject
                {
                    ["type"] = "oauth", ["refresh"] = Require(token, "refresh_token"), ["access"] = Require(token, "access_token"),
                    ["expires"] = Now() + (PiJson.Double(token, "expires_in") ?? 0) * 1000 - 5 * 60 * 1000,
                };
            }
            case "openai-codex":
            {
                if (noBrowser)
                {
                    var start = await SendJson(transport, "https://auth.openai.com/api/accounts/deviceauth/usercode", new JsonObject { ["client_id"] = OpenAiCodexClientId }, null, ct);
                    if (start.Status == 404) throw new InvalidOperationException("OpenAI Codex device code login is not enabled for this server. Use browser login or verify the server URL.");
                    var sj = ParseJson(start);
                    var deviceId = Require(sj, "device_auth_id");
                    var userCode = Require(sj, "user_code");
                    var interval = (sj["interval"] is JsonValue iv && iv.TryGetValue<double>(out var id) ? (int)id : 5);
                    prompt.Info($"Open https://auth.openai.com/codex/device and enter code {userCode}");
                    var codeAndVerifier = await PollDeviceAsync(transport, "", async _ =>
                    {
                        var pr = await SendJson(transport, "https://auth.openai.com/api/accounts/deviceauth/token", new JsonObject { ["device_auth_id"] = deviceId, ["user_code"] = userCode }, null, ct);
                        if (pr.Status is >= 200 and < 300)
                        {
                            var pj = ParseJson(pr);
                            return (true, $"{Require(pj, "authorization_code")}|{Require(pj, "code_verifier")}", (string?)null, (int?)null);
                        }
                        if (pr.Status == 403) return (false, null, null, null);
                        return (false, null, $"OpenAI Codex device auth failed ({pr.Status}): {pr.Body}", null);
                    }, interval, 15 * 60, ct);
                    var parts = codeAndVerifier.Split('|', 2);
                    var tr = await SendForm(transport, "https://auth.openai.com/oauth/token", [("grant_type", "authorization_code"), ("client_id", OpenAiCodexClientId), ("code", parts[0]), ("code_verifier", parts[1]), ("redirect_uri", "https://auth.openai.com/deviceauth/callback")], null, ct);
                    var tj = ParseJson(tr);
                    if (tr.Status is < 200 or >= 300) throw new InvalidOperationException($"OpenAI Codex token exchange failed ({tr.Status}): {tr.Body}");
                    return CodexCredential(tj, Require(tj, "access_token"));
                }
                var (verifier, challenge) = Pkce();
                var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                var authUrl = "https://auth.openai.com/oauth/authorize?" + string.Join("&", new Dictionary<string, string>
                {
                    ["response_type"] = "code", ["client_id"] = OpenAiCodexClientId, ["redirect_uri"] = "http://localhost:1455/auth/callback",
                    ["scope"] = "openid profile email offline_access", ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["state"] = state,
                    ["id_token_add_organizations"] = "true", ["codex_cli_simplified_flow"] = "true", ["originator"] = "pi",
                }.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
                prompt.Info($"Open this URL in your browser:\n{authUrl}");
                var input = await prompt.AskAsync("Complete login in your browser, or paste the authorization code / redirect URL:", false, ct);
                var code = ParseCodeOrUrl(input, out var gotState);
                if (gotState is not null && gotState != state) throw new InvalidOperationException("State mismatch");
                var resp = await SendForm(transport, "https://auth.openai.com/oauth/token", [("grant_type", "authorization_code"), ("client_id", OpenAiCodexClientId), ("code", code), ("code_verifier", verifier), ("redirect_uri", "http://localhost:1455/auth/callback")], null, ct);
                var json = ParseJson(resp);
                if (resp.Status is < 200 or >= 300) throw new InvalidOperationException($"OpenAI Codex token exchange failed ({resp.Status}): {resp.Body}");
                var access = Require(json, "access_token");
                return CodexCredential(json, access);
            }
            case "openai":
            {
                var state = B64Url(RandomNumberGenerator.GetBytes(32));
                var nonce = B64Url(RandomNumberGenerator.GetBytes(32));
                var (verifier, challenge) = Pkce();
                var redirect = "http://127.0.0.1:1455/auth/callback";
                var url = "https://auth.openai.com/api/accounts/authorize?" + string.Join("&", new Dictionary<string, string>
                {
                    ["client_id"] = "dynamic_agent_client", ["agent_name_hint"] = "Pi", ["ext_agent_host_id"] = "urn:uuid:" + Guid.NewGuid().ToString().ToLowerInvariant(),
                    ["response_type"] = "code", ["redirect_uri"] = redirect, ["resource"] = "https://api.openai.com/v1",
                    ["scope"] = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct", ["state"] = state,
                    ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["nonce"] = nonce,
                }.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
                prompt.Info($"Open this URL in your browser:\n{url}");
                var input = await prompt.AskAsync("Complete login in your browser, or paste the final redirect URL here:", false, ct);
                Uri cb;
                try { cb = new Uri(input.Trim()); } catch { throw new InvalidOperationException("Paste the full callback URL from the browser"); }
                var q = System.Web.HttpUtility.ParseQueryString(cb.Query);
                if (cb.GetLeftPart(UriPartial.Authority) + cb.AbsolutePath != redirect) throw new InvalidOperationException($"The pasted callback URL must start with {redirect}");
                if (q["error"] is { } err) throw new InvalidOperationException($"ChatGPT authorization failed: {err}");
                var code = q["code"] ?? throw new InvalidOperationException("Missing authorization code");
                if (q["state"] is not { } st) throw new InvalidOperationException("Missing OAuth state");
                if (st != state) throw new InvalidOperationException("OAuth state mismatch");
                var clientId = (q["client_id"] ?? "").Trim();
                if (clientId.Length == 0) throw new InvalidOperationException("OpenAI OAuth registration callback did not contain an issued client ID");
                var resp = await SendForm(transport, "https://auth.openai.com/api/accounts/oauth/token", [("grant_type", "authorization_code"), ("client_id", clientId), ("code", code), ("code_verifier", verifier), ("redirect_uri", redirect), ("resource", "https://api.openai.com/v1")], null, ct);
                if (resp.Status is < 200 or >= 300) throw new InvalidOperationException($"OpenAI OAuth token request failed ({resp.Status}): {(string.IsNullOrEmpty(resp.Body) ? resp.StatusText : resp.Body)}");
                var token = PiJson.Parse(resp.Body) as JsonObject ?? throw new InvalidOperationException("OpenAI OAuth token response must be an object");
                if (token["id_token"] is not JsonValue idv || !idv.TryGetValue<string>(out var idToken) || string.IsNullOrWhiteSpace(idToken))
                    throw new InvalidOperationException("OpenAI OAuth token response did not contain an ID token");
                var access = Require(token, "access_token");
                var refresh = Require(token, "refresh_token");
                var scope = Require(token, "scope");
                var expIn = PiJson.Double(token, "expires_in") ?? 0;
                if (expIn <= 0) throw new InvalidOperationException("OpenAI OAuth token response has invalid expires_in");
                var scopes = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (!scopes.Contains("chatgpt.tokens.use.direct")) throw new InvalidOperationException("OpenAI OAuth grant did not include chatgpt.tokens.use.direct");
                return new JsonObject
                {
                    ["type"] = "oauth", ["access"] = access, ["refresh"] = refresh,
                    ["expires"] = Now() + expIn * 1000 - 3 * 60 * 1000, ["clientId"] = clientId,
                    ["scopes"] = new JsonArray(scopes.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
                };
            }
            case "github-copilot":
            {
                var inputDomain = await prompt.AskAsync("GitHub Enterprise URL/domain (blank for github.com):", false, ct);
                var domain = inputDomain.Trim();
                if (domain.Length == 0) domain = "github.com";
                else if (!Uri.TryCreate(domain.Contains("://") ? domain : "https://" + domain, UriKind.Absolute, out var du)) throw new InvalidOperationException("Invalid GitHub Enterprise URL/domain");
                else domain = du.Host;
                var headers = new Dictionary<string, string> { ["User-Agent"] = "GitHubCopilotChat/0.35.0" };
                var dr = await SendForm(transport, $"https://{domain}/login/device/code", [("client_id", GithubCopilotClientId), ("scope", "read:user")], headers, ct);
                if (dr.Status is < 200 or >= 300) throw new InvalidOperationException($"{(int)dr.Status} {dr.StatusText}: {dr.Body}");
                var dj = ParseJson(dr);
                var deviceCode = Require(dj, "device_code"); var userCode = Require(dj, "user_code"); var verification = Require(dj, "verification_uri");
                var interval = (int)(PiJson.Double(dj, "interval") ?? 5); var expiresIn = (int)(PiJson.Double(dj, "expires_in") ?? 900);
                prompt.Info($"Open {verification} and enter code {userCode}");
                var accessToken = await PollDeviceAsync(transport, "", async _ =>
                {
                    var pr = await SendForm(transport, $"https://{domain}/login/oauth/access_token", [("client_id", GithubCopilotClientId), ("device_code", deviceCode), ("grant_type", "urn:ietf:params:oauth:grant-type:device_code")], headers, ct);
                    if (pr.Status is < 200 or >= 300) return (false, null, $"{(int)pr.Status} {pr.StatusText}: {pr.Body}", null);
                    var pj = ParseJson(pr);
                    if (PiJson.Str(pj, "access_token") is { Length: > 0 } at) return (true, at, null, null);
                    var err = PiJson.Str(pj, "error");
                    if (err == "authorization_pending") return (false, null, null, null);
                    if (err == "slow_down") return (false, null, null, (int?)(PiJson.Double(pj, "interval") ?? (interval + 5)));
                    return (false, null, $"Device flow failed: {err}: {PiJson.Str(pj, "error_description")}", null);
                }, interval, expiresIn, ct);
                var initial = new JsonObject { ["type"] = "oauth", ["refresh"] = accessToken, ["access"] = "", ["expires"] = 0 };
                if (domain != "github.com") initial["enterpriseUrl"] = domain;
                return await OAuthRuntime.RefreshAsync("github-copilot", initial, new OAuthOverrides { Transport = transport }, ct);
            }
            case "kimi-coding":
            {
                var host = (env("KIMI_CODE_OAUTH_HOST") ?? env("KIMI_OAUTH_HOST") ?? "https://auth.kimi.com").TrimEnd('/');
                var dr = await SendForm(transport, $"{host}/api/oauth/device_authorization", [("client_id", KimiClientId)], null, ct);
                var dj = ParseJson(dr);
                if (dr.Status is < 200 or >= 300) throw new InvalidOperationException($"Kimi Code device authorization failed with status {(int)dr.Status}: {dr.Body}");
                var deviceCode = Require(dj, "device_code"); var userCode = Require(dj, "user_code"); var verification = Require(dj, "verification_uri");
                var interval = (int)(PiJson.Double(dj, "interval") ?? 5); var expiresIn = (int)(PiJson.Double(dj, "expires_in") ?? 900);
                prompt.Info($"Open {verification} and enter code {userCode}");
                var raw = await PollDeviceAsync(transport, "", async _ =>
                {
                    var pr = await SendForm(transport, $"{host}/api/oauth/token", [("client_id", KimiClientId), ("device_code", deviceCode), ("grant_type", "urn:ietf:params:oauth:grant-type:device_code")], null, ct);
                    var pj = ParseJson(pr);
                    if (pr.Status is >= 200 and < 300 && PiJson.Str(pj, "access_token") is { Length: > 0 })
                        return (true, pr.Body, null, null);
                    var err = PiJson.Str(pj, "error");
                    if (err == "authorization_pending") return (false, null, null, null);
                    if (err == "slow_down") return (false, null, null, (int?)(PiJson.Double(pj, "interval") ?? 5));
                    if (err == "access_denied") return (false, null, "Kimi Code login was denied.", null);
                    return (false, null, $"Kimi Code device token request failed (status {(int)pr.Status}): {err}", null);
                }, interval, expiresIn, ct);
                return await PolledCredential(transport, providerId, raw, ct);
            }
            case "meta":
            {
                var dr = await SendForm(transport, "https://auth.meta.com/oidc/device/authorization/", [("client_id", MetaClientId)], null, ct);
                var dj = ParseJson(dr);
                if (dr.Status is < 200 or >= 300) throw new InvalidOperationException($"Meta device authorization failed with status {(int)dr.Status}");
                var deviceCode = Require(dj, "device_code"); var userCode = Require(dj, "user_code");
                var verification = PiJson.Str(dj, "verification_uri_complete") ?? Require(dj, "verification_uri");
                var interval = (int)(PiJson.Double(dj, "interval") ?? 5); var expiresIn = (int)(PiJson.Double(dj, "expires_in") ?? 900);
                prompt.Info($"Open {verification} and enter code {userCode}");
                var identity = await PollDeviceAsync(transport, "", async _ =>
                {
                    var pr = await SendForm(transport, "https://auth.meta.com/oidc/device/token/", [("grant_type", "urn:ietf:params:oauth:grant-type:device_code"), ("device_code", deviceCode), ("client_id", MetaClientId)], null, ct);
                    var pj = ParseJson(pr);
                    if (pr.Status is >= 200 and < 300 && PiJson.Str(pj, "access_token") is { Length: > 0 } at) return (true, at, null, null);
                    var err = PiJson.Str(pj, "error");
                    if (err == "authorization_pending") return (false, null, null, null);
                    if (err == "slow_down") return (false, null, null, (int?)(PiJson.Double(pj, "interval") ?? 5));
                    if (err == "access_denied") return (false, null, "Meta login was denied.", null);
                    if (err == "expired_token") return (false, null, "Meta device authorization expired. Please restart login.", null);
                    return (false, null, $"Meta device token request failed with status {(int)pr.Status}: {err}", null);
                }, interval, expiresIn, ct);
                return await OAuthRuntime.RefreshAsync("meta", new JsonObject { ["type"] = "oauth", ["refresh"] = identity, ["access"] = identity, ["expires"] = 0 }, new OAuthOverrides { Transport = transport }, ct);
            }
            case "xai":
            {
                var dr = await SendForm(transport, "https://auth.x.ai/oauth2/device/code", [("client_id", XaiClientId), ("scope", "openid profile email offline_access grok-cli:access api:access"), ("referrer", "pi")], null, ct);
                if (dr.Status is < 200 or >= 300) throw new InvalidOperationException($"xAI OAuth device authorization failed (HTTP {(int)dr.Status})");
                var dj = ParseJson(dr);
                var deviceCode = Require(dj, "device_code"); var userCode = Require(dj, "user_code");
                var verification = PiJson.Str(dj, "verification_uri_complete") ?? Require(dj, "verification_uri");
                var interval = (int)(PiJson.Double(dj, "interval") ?? 5); var expiresIn = (int)(PiJson.Double(dj, "expires_in") ?? 900);
                prompt.Info($"Open {verification} and enter code {userCode}");
                var raw = await PollDeviceAsync(transport, "", async _ =>
                {
                    var pr = await SendForm(transport, "https://auth.x.ai/oauth2/token", [("grant_type", "urn:ietf:params:oauth:grant-type:device_code"), ("client_id", XaiClientId), ("device_code", deviceCode)], null, ct);
                    var pj = ParseJson(pr);
                    if (pr.Status is >= 200 and < 300 && PiJson.Str(pj, "access_token") is { Length: > 0 }) return (true, pr.Body, null, null);
                    var err = PiJson.Str(pj, "error");
                    if (err == "authorization_pending") return (false, null, null, null);
                    if (err == "slow_down") return (false, null, null, (int?)(PiJson.Double(pj, "interval") ?? 5));
                    if (err == "access_denied" || err == "authorization_denied") return (false, null, "xAI device authorization was denied", null);
                    if (err == "expired_token") return (false, null, "xAI device code expired", null);
                    return (false, null, $"xAI OAuth device token polling failed (HTTP {(int)pr.Status})", null);
                }, interval, expiresIn, ct);
                var token = PiJson.Parse(raw) as JsonObject ?? new JsonObject();
                return new JsonObject
                {
                    ["type"] = "oauth", ["access"] = Require(token, "access_token"),
                    ["refresh"] = PiJson.Str(token, "refresh_token") ?? "", ["expires"] = Now() + (PiJson.Double(token, "expires_in") ?? 3600) * 1000 - 300000,
                };
            }
            case "openrouter":
            {
                var (verifier, challenge) = Pkce();
                var url = "https://openrouter.ai/auth?callback_url=" + Uri.EscapeDataString("http://127.0.0.1:3000/oauth/callback") + $"&code_challenge={challenge}&code_challenge_method=S256";
                prompt.Info($"Open this URL in your browser:\n{url}");
                var input = await prompt.AskAsync("Paste the authorization code or redirect URL:", false, ct);
                var code = ParseCodeOrUrl(input, out _);
                var resp = await SendJson(transport, "https://openrouter.ai/api/v1/auth/keys", new JsonObject { ["code"] = code, ["code_verifier"] = verifier, ["code_challenge_method"] = "S256" }, null, ct);
                var json = ParseJson(resp);
                if (resp.Status is < 200 or >= 300) throw new InvalidOperationException($"OpenRouter OAuth key exchange failed (HTTP {(int)resp.Status})");
                return new JsonObject { ["type"] = "oauth", ["access"] = Require(json, "key"), ["refresh"] = "", ["expires"] = 9007199254740991 };
            }
            case "google-ai-ultra":
            {
                var googleClientId = env("PISHARP_GOOGLE_AI_ULTRA_CLIENT_ID");
                var googleClientSecret = env("PISHARP_GOOGLE_AI_ULTRA_CLIENT_SECRET");
                if (string.IsNullOrWhiteSpace(googleClientId) || string.IsNullOrWhiteSpace(googleClientSecret))
                    throw new InvalidOperationException("Google AI Ultra sign-in is disabled: PiSharp does not bundle upstream Pi OAuth client credentials. Register a Google Desktop OAuth client for PiSharp and set PISHARP_GOOGLE_AI_ULTRA_CLIENT_ID and PISHARP_GOOGLE_AI_ULTRA_CLIENT_SECRET.");
                using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var p = ecdsa.ExportParameters(true);
                string B64(byte[] b) => B64Url(b);
                var dpopKey = new JsonObject
                {
                    ["kty"] = "EC", ["crv"] = "P-256", ["x"] = B64(p.Q.X!), ["y"] = B64(p.Q.Y!), ["d"] = B64(p.D!),
                };
                var (verifier, challenge) = Pkce();
                var state = B64Url(RandomNumberGenerator.GetBytes(32));
                var nonce = B64Url(RandomNumberGenerator.GetBytes(32));
                var redirect = "http://127.0.0.1:0/oauth2callback";
                var url = "https://accounts.google.com/o/oauth2/v2/auth?" + string.Join("&", new Dictionary<string, string>
                {
                    ["client_id"] = googleClientId!, ["redirect_uri"] = redirect, ["response_type"] = "code",
                    ["scope"] = $"openid email profile {GoogleQuotaScope}", ["code_challenge"] = challenge,
                    ["code_challenge_method"] = "S256", ["state"] = state, ["nonce"] = nonce,
                }.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
                prompt.Info($"Open this URL in your browser:\n{url}");
                var input = await prompt.AskAsync("Continue with Google in your browser, then paste the final URL from its address bar here:", false, ct);
                Uri cb;
                try { cb = new Uri(input.Trim()); } catch { throw new InvalidOperationException("Invalid redirect URL"); }
                var q = System.Web.HttpUtility.ParseQueryString(cb.Query);
                if (q["state"] != state) throw new InvalidOperationException("Sign-in state mismatch");
                if (q["error"] == "access_denied") throw new InvalidOperationException("Sign-in was canceled");
                if (q["error"] is { } gerr) throw new InvalidOperationException($"Google sign-in failed: {gerr}");
                var code = q["code"] ?? throw new InvalidOperationException("Missing authorization code");
                // DPoP proof for token exchange
                var jti = B64Url(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
                var header = new JsonObject { ["typ"] = "dpop+jwt", ["alg"] = "ES256", ["jwk"] = new JsonObject { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = B64(p.Q.X!), ["y"] = B64(p.Q.Y!) } };
                var payload = new JsonObject { ["jti"] = jti, ["htm"] = "POST", ["htu"] = "https://oauth2.googleapis.com/token", ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
                var signingInput = $"{B64Url(Encoding.UTF8.GetBytes(PiJson.Stringify(header)))}.{B64Url(Encoding.UTF8.GetBytes(PiJson.Stringify(payload)))}";
                var sig = ecdsa.SignData(Encoding.UTF8.GetBytes(signingInput), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
                var proof = $"{signingInput}.{B64Url(sig)}";
                var resp = await SendForm(transport, "https://oauth2.googleapis.com/token", [
                    ("grant_type", "authorization_code"), ("code", code), ("code_verifier", verifier), ("redirect_uri", redirect),
                    ("client_id", googleClientId!), ("client_secret", googleClientSecret!)], new Dictionary<string, string> { ["DPoP"] = proof }, ct);
                var tj = ParseJson(resp);
                if (resp.Status != 200 || PiJson.Str(tj, "access_token") is not { Length: > 0 } gat || PiJson.Str(tj, "refresh_token") is not { Length: > 0 } grt)
                    throw new InvalidOperationException($"Google sign-in failed: {(int)resp.Status}");
                return new JsonObject
                {
                    ["type"] = "oauth", ["access"] = gat, ["refresh"] = grt,
                    ["expires"] = Now() + (PiJson.Double(tj, "expires_in") ?? 3599) * 1000, ["dpopKey"] = dpopKey,
                };
            }
            case "radius":
            {
                var gateway = "https://radius.pi.dev";
                var dr = await SendForm(transport, $"{gateway}/v1/oauth/device", [("client_id", "pi-gateway"), ("scope", "gateway offline_access")], null, ct);
                var dj = ParseJson(dr);
                if (dr.Status is < 200 or >= 300) throw new InvalidOperationException($"Radius OAuth device authorization failed: {(int)dr.Status}");
                var deviceCode = Require(dj, "device_code"); var userCode = Require(dj, "user_code"); var verification = Require(dj, "verification_uri");
                var interval = (int)(PiJson.Double(dj, "interval") ?? 5); var expiresIn = (int)(PiJson.Double(dj, "expires_in") ?? 900);
                prompt.Info($"Open {verification} and enter code {userCode}");
                var raw = await PollDeviceAsync(transport, "", async _ =>
                {
                    var pr = await SendForm(transport, $"{gateway}/v1/oauth/token", [("grant_type", "urn:ietf:params:oauth:grant-type:device_code"), ("client_id", "pi-gateway"), ("device_code", deviceCode)], null, ct);
                    var pj = ParseJson(pr);
                    if (pr.Status is >= 200 and < 300 && PiJson.Str(pj, "access_token") is { Length: > 0 }) return (true, pr.Body, null, null);
                    var err = PiJson.Str(pj, "error");
                    if (err == "authorization_pending") return (false, null, null, null);
                    if (err == "slow_down") return (false, null, null, 5);
                    if (err == "expired_token") return (false, null, "Device authorization expired.", null);
                    if (err == "access_denied") return (false, null, "Device authorization was denied.", null);
                    return (false, null, $"Radius OAuth token request failed: {err}", null);
                }, interval, expiresIn, ct);
                return await PolledCredential(transport, providerId, raw, ct);
            }
            default:
                throw new InvalidOperationException($"Provider {providerId} has no OAuth login flow");
        }
    }

    private static JsonObject CodexCredential(JsonObject token, string access)
    {
        try
        {
            var parts = access.Split('.');
            if (parts.Length != 3) throw new Exception();
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var obj = PiJson.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload))) as JsonObject;
            var accountId = PiJson.Str(PiJson.Obj(obj, "https://api.openai.com/auth"), "chatgpt_account_id");
            if (string.IsNullOrEmpty(accountId)) throw new Exception();
            return new JsonObject
            {
                ["type"] = "oauth", ["access"] = access, ["refresh"] = Require(token, "refresh_token"),
                ["expires"] = Now() + (PiJson.Double(token, "expires_in") ?? 0) * 1000, ["accountId"] = accountId,
            };
        }
        catch { throw new InvalidOperationException("Failed to extract accountId from token"); }
    }

    private static Task<JsonObject> PolledCredential(IOAuthTransport transport, string providerId, string raw, CancellationToken ct)
    {
        JsonObject token;
        try { token = PiJson.Parse(raw) as JsonObject ?? new JsonObject(); } catch { token = new JsonObject(); }
        var cred = new JsonObject
        {
            ["type"] = "oauth", ["refresh"] = Require(token, "refresh_token"), ["access"] = Require(token, "access_token"),
            ["expires"] = Now() + (PiJson.Double(token, "expires_in") ?? 0) * 1000 - (providerId == "radius" ? 60000 : 0),
        };
        if (payloadHasScope(token, out var scope)) cred["scope"] = scope;
        if (providerId == "radius") cred["gateway"] = "https://radius.pi.dev";
        return Task.FromResult(cred);
    }
    private static bool payloadHasScope(JsonObject token, out string? scope)
    {
        scope = token["scope"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return scope is not null;
    }
}
