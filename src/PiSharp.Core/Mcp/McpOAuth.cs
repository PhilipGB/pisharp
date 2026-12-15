using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Mcp;

public sealed class McpOAuthSettings
{
    public string? ClientId { get; init; }
    public string? ClientSecret { get; init; }
    public long? CallbackPort { get; init; }
    public string? CallbackUrl { get; init; }
    public string? Scope { get; init; }
    public string? ClientName { get; init; }
    public string? ClientRegistration { get; init; }
    public string? AuthServerMetadataUrl { get; init; }
}

public sealed class McpOAuthStore
{
    public string AgentDir { get; }
    public string ServerName { get; }
    public string ServerUrl { get; }
    public string Key { get; }
    public string LegacyKey { get; }

    public McpOAuthStore(string agentDir, string name, string serverUrl)
    {
        AgentDir = PiPaths.ResolvePath(agentDir);
        ServerName = name;
        ServerUrl = NormalizeUrl(serverUrl);
        Key = $"{McpNames.Namespace(name)}|{ServerUrl}";
        LegacyKey = ServerUrl;
    }

    public static string NormalizeUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) return uri.ToString();
        return url;
    }

    private string FilePath => Path.Combine(AgentDir, "mcp-auth.json");

    public static JsonObject ParseStates(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return new JsonObject();
        try
        {
            return PiJson.Parse(content) as JsonObject ?? new JsonObject();
        }
        catch { return new JsonObject(); }
    }

    public static string SerializeStates(JsonObject states) => PiJson.Stringify(states, indented: true) + "\n";

    public JsonObject? Load()
    {
        if (!File.Exists(FilePath)) return null;
        var states = ParseStates(File.ReadAllText(FilePath));
        if (states[Key] is JsonObject existing) return (JsonObject)existing.DeepClone();
        if (states[LegacyKey] is JsonObject legacy)
        {
            states[Key] = legacy.DeepClone();
            states.Remove(LegacyKey);
            WriteFile(states);
            return (JsonObject)legacy.DeepClone();
        }
        return null;
    }

    public void Save(JsonObject state)
    {
        var states = File.Exists(FilePath) ? ParseStates(File.ReadAllText(FilePath)) : new JsonObject();
        states[Key] = state.DeepClone();
        WriteFile(states);
    }

    public bool Remove()
    {
        if (!File.Exists(FilePath)) return false;
        var states = ParseStates(File.ReadAllText(FilePath));
        string? stored = states.ContainsKey(Key) ? Key : states.ContainsKey(LegacyKey) ? LegacyKey : null;
        if (stored is null) return false;
        states.Remove(stored);
        WriteFile(states);
        return true;
    }

    private void WriteFile(JsonObject states)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, SerializeStates(states), new UTF8Encoding(false));
    }

    public static bool RemoveCredential(string agentDir, string name, string url)
    {
        var path = Path.Combine(PiPaths.ResolvePath(agentDir), "mcp-auth.json");
        if (!File.Exists(path)) return false;
        try
        {
            var root = PiJson.Parse(File.ReadAllText(path)) as JsonObject;
            if (root is null) return false;
            var legacy = new Uri(url).ToString();
            var key = $"{McpNames.Namespace(name)}|{legacy}";
            var stored = root.ContainsKey(key) ? key : root.ContainsKey(legacy) ? legacy : null;
            if (stored is null) return false;
            root.Remove(stored);
            File.WriteAllText(path, PiJson.Stringify(root, indented: true) + "\n", new UTF8Encoding(false));
            return true;
        }
        catch { return false; }
    }
}

public sealed class McpOAuthException : Exception
{
    public string? Code { get; }
    public McpOAuthException(string message, string? code = null) : base(message) { Code = code; }
}

public sealed class McpOAuthChallenge
{
    public string? ResourceMetadataUrl { get; init; }
    public string? Scope { get; init; }
    public string? Error { get; init; }
    public string? ErrorDescription { get; init; }
}

public static class McpOAuthFlow
{
    private const string LatestProtocolVersion = "2025-11-25";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static McpOAuthChallenge ParseWwwAuthenticate(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return new McpOAuthChallenge();
        var trimmed = header.TrimStart();
        var scheme = trimmed.Split(new[] { ' ', '\t' }, 2)[0].ToLowerInvariant();
        if (scheme is not ("bearer" or "dpop")) return new McpOAuthChallenge();
        string? Field(string name)
        {
            var m = System.Text.RegularExpressions.Regex.Match(header!, $@"(?:^|[,\s]){System.Text.RegularExpressions.Regex.Escape(name)}=(?:""([^""]*)""|([^\s,]+))", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            var val = m.Groups[1].Success && m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : (m.Groups[2].Success ? m.Groups[2].Value : null);
            return string.IsNullOrEmpty(val) ? null : val;
        }
        var resourceMetadata = Field("resource_metadata");
        if (resourceMetadata is not null && !Uri.TryCreate(resourceMetadata, UriKind.Absolute, out _))
            resourceMetadata = null;
        return new McpOAuthChallenge
        {
            ResourceMetadataUrl = resourceMetadata,
            Scope = Field("scope"),
            Error = Field("error"),
            ErrorDescription = Field("error_description"),
        };
    }

    private static void AddFetchHeaders(HttpRequestMessage req, IEnumerable<(string Key, string Value)> headers)
    {
        foreach (var (key, value) in headers)
        {
            if (key.Equals("content-type", StringComparison.OrdinalIgnoreCase) || key.Equals("content-length", StringComparison.OrdinalIgnoreCase)) continue;
            req.Headers.TryAddWithoutValidation(key, value);
        }
    }

    private static async Task<(int Status, string Text, JsonNode? Json)> GetJsonAsync(string url, CancellationToken ct, string? authServerHeader = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddFetchHeaders(req, prevHeaders: null, ("Accept", "application/json"), ("MCP-Protocol-Version", LatestProtocolVersion), ("user-agent", "undici"));
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        JsonNode? parsed = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try { parsed = PiJson.Parse(text); } catch { }
        }
        return ((int)resp.StatusCode, text, parsed);
    }

    private static void AddFetchHeaders(HttpRequestMessage req, object? prevHeaders, params (string Key, string Value)[] headers)
    {
        foreach (var (key, value) in headers)
        {
            if (key.Equals("content-type", StringComparison.OrdinalIgnoreCase)) continue;
            req.Headers.TryAddWithoutValidation(key, value);
        }
    }

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https");

    private static string RequiredString(JsonNode? node, string name)
    {
        if (node is not JsonValue v || !v.TryGetValue<string>(out var s) || s.Length == 0)
            throw new McpOAuthException($"Invalid {name}");
        return s;
    }

    private static string? OptionalString(JsonNode? node, string name)
    {
        if (node is null) return null;
        if (node is JsonValue v && v.TryGetValue<string>(out var s))
        {
            if (string.IsNullOrEmpty(s)) return null;
            return s;
        }
        throw new McpOAuthException($"Invalid {name}");
    }

    private static JsonArray? OptionalStringArray(JsonNode? node, string name)
    {
        if (node is null) return null;
        if (node is not JsonArray arr) throw new McpOAuthException($"Invalid {name}");
        foreach (var item in arr)
            if (item is not JsonValue v || !v.TryGetValue<string>(out _)) throw new McpOAuthException($"Invalid {name}");
        return (JsonArray)arr.DeepClone();
    }

    private static JsonObject ParseProtectedResourceMetadata(JsonNode? value)
    {
        if (value is not JsonObject input) throw new McpOAuthException("Invalid OAuth protected resource metadata");
        var result = (JsonObject)input.DeepClone();
        var resource = RequiredString(input["resource"], "OAuth protected resource metadata resource");
        if (!IsHttpUrl(resource)) throw new McpOAuthException("Invalid OAuth protected resource metadata resource");
        result["resource"] = resource;
        if (input.ContainsKey("authorization_servers"))
        {
            var servers = OptionalStringArray(input["authorization_servers"], "authorization_servers");
            if (servers is null) result.Remove("authorization_servers");
            else
            {
                foreach (var s in servers)
                    if (!IsHttpUrl(s!.GetValue<string>())) throw new McpOAuthException("Invalid authorization server URL");
                result["authorization_servers"] = servers;
            }
        }
        if (input.ContainsKey("scopes_supported"))
        {
            var scopes = OptionalStringArray(input["scopes_supported"], "scopes_supported");
            if (scopes is null) result.Remove("scopes_supported");
            else result["scopes_supported"] = scopes;
        }
        return result;
    }

    private static JsonObject ParseAuthorizationServerMetadata(JsonNode? value)
    {
        if (value is not JsonObject input) throw new McpOAuthException("Invalid authorization server metadata");
        var result = (JsonObject)input.DeepClone();
        var issuer = RequiredString(input["issuer"], "authorization server issuer");
        if (!IsHttpUrl(issuer)) throw new McpOAuthException("Invalid authorization server issuer");
        var authEndpoint = RequiredString(input["authorization_endpoint"], "authorization endpoint");
        if (!IsHttpUrl(authEndpoint)) throw new McpOAuthException("Invalid authorization endpoint");
        var tokenEndpoint = RequiredString(input["token_endpoint"], "token endpoint");
        if (!IsHttpUrl(tokenEndpoint)) throw new McpOAuthException("Invalid token endpoint");
        var responseTypes = OptionalStringArray(input["response_types_supported"], "response_types_supported") ?? throw new McpOAuthException("Invalid response_types_supported");
        result["issuer"] = issuer;
        result["authorization_endpoint"] = authEndpoint;
        result["token_endpoint"] = tokenEndpoint;
        foreach (var key in new[] { "registration_endpoint", "scopes_supported", "grant_types_supported", "token_endpoint_auth_methods_supported", "code_challenge_methods_supported", "client_id_metadata_document_supported", "authorization_response_iss_parameter_supported" })
        {
            if (!input.ContainsKey(key)) continue;
            if (key == "registration_endpoint")
            {
                var val = OptionalString(input[key], "registration endpoint");
                if (val is null || !IsHttpUrl(val)) { if (val is null) result.Remove(key); else throw new McpOAuthException("Invalid registration endpoint"); }
                else result[key] = val;
            }
            else if (key.EndsWith("_supported", StringComparison.Ordinal) && key != "client_id_metadata_document_supported" && key != "authorization_response_iss_parameter_supported")
            {
                var arr = OptionalStringArray(input[key], key);
                if (arr is null) result.Remove(key); else result[key] = arr;
            }
            else if (key is "client_id_metadata_document_supported" or "authorization_response_iss_parameter_supported")
            {
                if (input[key] is JsonValue bv && bv.TryGetValue<bool>(out var b)) result[key] = b;
                else result.Remove(key);
            }
        }
        result["response_types_supported"] = responseTypes;
        return result;
    }

    private static string TrimSlash(string s) => s.EndsWith('/') ? s[..^1] : s;

    private static async Task<JsonObject?> DiscoverAuthorizationServerMetadataAsync(string authServerUrl, bool skipIssuer, CancellationToken ct)
    {
        var issuer = new Uri(authServerUrl);
        var path = issuer.AbsolutePath.TrimEnd('/');
        var origin = issuer.GetLeftPart(UriPartial.Authority);
        var urls = new List<string>
        {
            $"{origin}/.well-known/oauth-authorization-server{(path.Length > 0 ? path : "")}",
            $"{origin}/.well-known/openid-configuration{(path.Length > 0 ? path : "")}",
        };
        if (path.Length > 0) urls.Add($"{origin}{path}/.well-known/openid-configuration");
        foreach (var url in urls)
        {
            var (status, _, json) = await GetJsonAsync(url, ct);
            if (status < 200 || status >= 300)
            {
                if ((status >= 400 && status < 500) || status == 502) continue;
                throw new McpOAuthException($"HTTP {status} loading authorization server metadata from {url}");
            }
            var metadata = ParseAuthorizationServerMetadata(json);
            if (!skipIssuer && TrimSlash(metadata["issuer"]!.GetValue<string>()) != TrimSlash(authServerUrl))
                throw new McpOAuthException($"OAuth issuer mismatch: expected {authServerUrl}, got {metadata["issuer"]}");
            return metadata;
        }
        return null;
    }

    public static async Task<bool> RefreshStoredTokensAsync(McpOAuthStore store, string serverUrl, McpOAuthSettings settings, McpOAuthChallenge? challenge, CancellationToken ct = default)
    {
        var state = store.Load();
        if (state is null) return false;
        var tokens = PiJson.Obj(state, "tokens");
        var refreshToken = PiJson.Str(tokens, "refresh_token");
        if (string.IsNullOrEmpty(refreshToken)) return false;
        JsonObject clientInfo;
        if (!string.IsNullOrEmpty(settings.ClientId))
        {
            clientInfo = new JsonObject { ["client_id"] = settings.ClientId };
            if (!string.IsNullOrEmpty(settings.ClientSecret)) clientInfo["client_secret"] = settings.ClientSecret;
        }
        else if (PiJson.Obj(state, "clientInformation") is { } storedClient)
        {
            clientInfo = (JsonObject)storedClient.DeepClone();
        }
        else return false;

        var normalizedServer = McpOAuthStore.NormalizeUrl(serverUrl);
        var serverUri = new Uri(normalizedServer);
        var origin = serverUri.GetLeftPart(UriPartial.Authority);

        JsonObject? resourceMetadataObj = null;
        try
        {
            string protectedUrl = challenge?.ResourceMetadataUrl ?? $"{origin}/.well-known/oauth-protected-resource{serverUri.AbsolutePath.TrimEnd('/')}";
            if (!IsHttpUrl(protectedUrl)) throw new McpOAuthException("Invalid OAuth protected resource metadata URL");
            var (status, _, json) = await GetJsonAsync(protectedUrl, ct);
            if (challenge?.ResourceMetadataUrl is null && serverUri.AbsolutePath != "/" && ((status >= 400 && status < 500) || status == 502))
            {
                (status, _, json) = await GetJsonAsync($"{origin}/.well-known/oauth-protected-resource", ct);
            }
            if (status < 200 || status >= 300)
                throw new McpOAuthException($"HTTP {status} loading OAuth protected resource metadata");
            resourceMetadataObj = ParseProtectedResourceMetadata(json);
        }
        catch (McpOAuthException)
        {
            resourceMetadataObj = null;
        }
        catch (HttpRequestException) { throw; }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new McpOAuthException("OAuth request timed out"); }

        string authServerUrl;
        if (resourceMetadataObj?["authorization_servers"] is JsonArray authServers && authServers.Count > 0 && authServers[0] is JsonValue av && av.TryGetValue<string>(out var firstAuth))
            authServerUrl = firstAuth;
        else
            authServerUrl = origin + "/";

        JsonObject? metadata;
        if (!string.IsNullOrEmpty(settings.AuthServerMetadataUrl))
        {
            var (status, _, json) = await GetJsonAsync(settings.AuthServerMetadataUrl!, ct);
            if (status < 200 || status >= 300)
                throw new McpOAuthException($"HTTP {status} loading authorization server metadata from {settings.AuthServerMetadataUrl}");
            metadata = ParseAuthorizationServerMetadata(json);
        }
        else
        {
            metadata = await DiscoverAuthorizationServerMetadataAsync(authServerUrl, false, ct);
            // Persist discovery state before token exchange (mirrors reference runFlow ordering).
            var discovery = new JsonObject { ["authorizationServerUrl"] = authServerUrl };
            if (metadata is not null) discovery["authorizationServerMetadata"] = metadata.DeepClone();
            if (resourceMetadataObj is not null) discovery["resourceMetadata"] = resourceMetadataObj.DeepClone();
            if (challenge?.ResourceMetadataUrl is not null) discovery["resourceMetadataUrl"] = challenge.ResourceMetadataUrl;
            state["discovery"] = discovery;
            store.Save(state);
        }

        string? resource = null;
        if (resourceMetadataObj is not null)
        {
            var configured = resourceMetadataObj["resource"]!.GetValue<string>();
            var reqUri = new Uri(serverUri.GetLeftPart(UriPartial.Path));
            var confUri = new Uri(configured);
            if (reqUri.GetLeftPart(UriPartial.Authority) != confUri.GetLeftPart(UriPartial.Authority))
                throw new McpOAuthException($"Protected resource {configured} does not match MCP server {normalizedServer}");
            var requestedPath = serverUri.AbsolutePath.EndsWith('/') ? serverUri.AbsolutePath : serverUri.AbsolutePath + "/";
            var configuredPath = confUri.AbsolutePath.EndsWith('/') ? confUri.AbsolutePath : confUri.AbsolutePath + "/";
            if (!requestedPath.StartsWith(configuredPath, StringComparison.Ordinal))
                throw new McpOAuthException($"Protected resource {configured} does not match MCP server {normalizedServer}");
            resource = configured;
        }

        var tokenEndpoint = metadata is not null ? PiJson.Str(metadata, "token_endpoint")! : new Uri(new Uri(authServerUrl), "/token").ToString();
        if (!IsHttpUrl(tokenEndpoint)) throw new McpOAuthException($"Insecure OAuth token endpoint {tokenEndpoint}");

        var supported = (metadata?["token_endpoint_auth_methods_supported"] as JsonArray)?.OfType<JsonValue>().Select(v => v.GetValue<string>()).ToArray() ?? Array.Empty<string>();
        var hinted = PiJson.Str(clientInfo, "token_endpoint_auth_method");
        string method;
        if (hinted is "client_secret_basic" or "client_secret_post" or "none" && (supported.Length == 0 || supported.Contains(hinted))) method = hinted;
        else if (supported.Length == 0) method = clientInfo["client_secret"] is not null ? "client_secret_basic" : "none";
        else if (clientInfo["client_secret"] is not null && supported.Contains("client_secret_basic")) method = "client_secret_basic";
        else if (clientInfo["client_secret"] is not null && supported.Contains("client_secret_post")) method = "client_secret_post";
        else if (supported.Contains("none")) method = "none";
        else method = clientInfo["client_secret"] is not null ? "client_secret_post" : "none";

        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "refresh_token"),
            new("refresh_token", refreshToken),
        };
        if (resource is not null) form.Add(new("resource", resource));
        string? basicAuth = null;
        var clientId = PiJson.Str(clientInfo, "client_id") ?? "";
        var clientSecret = PiJson.Str(clientInfo, "client_secret");
        if (method == "client_secret_basic")
        {
            if (clientSecret is null) throw new McpOAuthException("client_secret_basic requires a client secret");
            basicAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
        }
        else
        {
            form.Add(new("client_id", clientId));
            if (method == "client_secret_post" && clientSecret is not null) form.Add(new("client_secret", clientSecret));
        }
        var bodyText = string.Join("&", form.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        using var req = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        req.Headers.TryAddWithoutValidation("user-agent", "undici");
        if (basicAuth is not null) req.Headers.TryAddWithoutValidation("Authorization", basicAuth);
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(bodyText));
        content.Headers.TryAddWithoutValidation("Content-Type", "application/x-www-form-urlencoded");
        req.Content = content;
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        var respText = await resp.Content.ReadAsStringAsync(ct);
        JsonNode? parsedResp = null;
        try { parsedResp = PiJson.Parse(respText); } catch { }
        if (parsedResp is JsonObject obj && PiJson.Str(obj, "error") is { } errorCode)
            throw new McpOAuthException(PiJson.Str(obj, "error_description") ?? errorCode, errorCode);
        if ((int)resp.StatusCode < 200 || (int)resp.StatusCode >= 300)
            throw new McpOAuthException($"HTTP {(int)resp.StatusCode}: {respText}", "server_error");
        if (parsedResp is not JsonObject tokenObj) throw new McpOAuthException("Invalid OAuth token response");
        var newTokens = new JsonObject
        {
            ["refresh_token"] = refreshToken,
        };
        var accessToken = RequiredString(tokenObj["access_token"], "access_token");
        var tokenType = RequiredString(tokenObj["token_type"], "token_type");
        newTokens["access_token"] = accessToken;
        newTokens["token_type"] = tokenType;
        double? expiresIn = null;
        if (tokenObj["expires_in"] is not null && tokenObj["expires_in"] is not JsonValue ev0 || (tokenObj["expires_in"] is JsonValue ev && ev.TryGetValue<string>(out var es) && es.Length == 0))
        {
            throw new McpOAuthException("Invalid expires_in");
        }
        if (tokenObj["expires_in"] is JsonValue expVal)
        {
            if (expVal.TryGetValue<double>(out var ed)) expiresIn = ed;
            else if (expVal.TryGetValue<long>(out var el)) expiresIn = el;
            else if (expVal.TryGetValue<string>(out var estr) && double.TryParse(estr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ed2)) expiresIn = ed2;
            else throw new McpOAuthException("Invalid expires_in");
            if (expiresIn is null || double.IsNaN(expiresIn.Value) || double.IsInfinity(expiresIn.Value)) throw new McpOAuthException("Invalid expires_in");
            newTokens["expires_in"] = tokenObj["expires_in"]!.DeepClone();
        }
        var scope = OptionalString(tokenObj["scope"], "scope");
        if (scope is not null) newTokens["scope"] = scope;
        var returnedRefresh = OptionalString(tokenObj["refresh_token"], "refresh_token");
        if (returnedRefresh is not null) newTokens["refresh_token"] = returnedRefresh;
        var idToken = OptionalString(tokenObj["id_token"], "id_token");
        if (idToken is not null) newTokens["id_token"] = idToken;
        if (!newTokens.ContainsKey("scope") && PiJson.Str(tokens, "scope") is { } existingScope)
            newTokens["scope"] = existingScope;

        state["tokens"] = newTokens;
        if (expiresIn is not null)
            state["tokensExpireAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (long)(expiresIn.Value * 1000);
        else
            state.Remove("tokensExpireAt");
        store.Save(state);
        return true;
    }
}
