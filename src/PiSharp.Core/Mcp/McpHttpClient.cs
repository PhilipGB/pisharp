using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Providers;

namespace PiSharp.Core.Mcp;

public sealed class McpHttpStatusException : Exception
{
    public int Status { get; }
    public McpHttpStatusException(int status, string message) : base(message) { Status = status; }
}

public sealed class McpAuthRequiredException : Exception
{
    public McpAuthRequiredException(string message) : base(message) { }
}

public sealed class McpHttpClient : IMcpClient
{
    private const string LatestProtocolVersion = "2025-11-25";
    private static readonly string[] SupportedProtocolVersions = [LatestProtocolVersion, "2025-06-18", "2025-03-26", "2024-11-05"];
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Dictionary<string, string> _baseHeaders;
    private readonly string _url;
    private readonly string _name;
    private readonly int _timeoutMs;
    private string? _sessionId;
    private long _nextId;
    private bool _closed;
    private readonly Dictionary<long, Action<JsonObject>> _progressCallbacks = new();
    private readonly SemaphoreSlim _authLock = new(1, 1);
    private readonly string _agentDir;
    private readonly string? _providerName;
    private readonly McpOAuthStore? _oauthStore;
    private readonly McpOAuthSettings? _oauthSettings;
    private string? _lastToken;

    public string? ProtocolVersion { get; private set; }
    public JsonObject? ServerInfo { get; private set; }
    public JsonObject? Capabilities { get; private set; }
    public string? Instructions { get; private set; }
    public List<McpToolInfo> Tools { get; } = new();
    public bool HasResources { get; private set; }

    private McpHttpClient(string name, string url, Dictionary<string, string> headers, int timeoutMs, string agentDir, string? providerName, McpOAuthStore? oauthStore, McpOAuthSettings? oauthSettings)
    {
        _name = name;
        _url = url;
        _baseHeaders = headers;
        _timeoutMs = timeoutMs;
        _agentDir = agentDir;
        _providerName = providerName;
        _oauthStore = oauthStore;
        _oauthSettings = oauthSettings;
    }

    private static string? ReadProviderToken(string agentDir, string provider)
    {
        try
        {
            var path = Path.Combine(PiSharp.Core.Paths.PiPaths.ResolvePath(agentDir), "auth.json");
            if (!File.Exists(path)) return null;
            if (PiJson.Parse(File.ReadAllText(path)) is not JsonObject root) return null;
            if (root[provider] is not JsonObject cred) return null;
            if (PiJson.Str(cred, "apiKey") is { Length: > 0 } apiKey) return apiKey.StartsWith('!') ? ConfigValue.Resolve(apiKey) : apiKey;
            if (PiJson.Str(cred, "access") is { Length: > 0 } access) return access;
            if (PiJson.Str(cred, "accessToken") is { Length: > 0 } accessToken) return accessToken;
            return null;
        }
        catch { return null; }
    }

    public static async Task<IMcpClient> ConnectAsync(McpServerEntry entry, string cwd, string agentDir, CancellationToken ct)
    {
        var config = entry.Config;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (PiJson.Obj(config, "headers") is { } headerObj)
        {
            foreach (var (key, _) in headerObj)
            {
                var raw = PiJson.Str(headerObj, key) ?? "";
                headers[key] = ConfigValue.ResolveOrThrow(raw, $"MCP server \"{entry.Name}\" header \"{key}\"");
            }
        }
        var timeoutSeconds = PiJson.Double(config, "timeout") ?? 60;
        var timeoutMs = (int)Math.Max(1, Math.Round(timeoutSeconds * 1000));
        var url = PiJson.Str(config, "url")!;
        var hasAuthHeader = headers.Keys.Any(k => k.Equals("authorization", StringComparison.OrdinalIgnoreCase));
        var providerName = PiJson.Obj(config, "auth") is { } authObj ? PiJson.Str(authObj, "provider") : null;
        McpOAuthStore? oauthStore = null;
        McpOAuthSettings? oauthSettings = null;
        if (!hasAuthHeader && providerName is null)
        {
            oauthStore = new McpOAuthStore(agentDir, entry.Name, url);
            var oauth = PiJson.Obj(config, "oauth");
            oauthSettings = new McpOAuthSettings
            {
                ClientId = PiJson.Str(oauth, "clientId"),
                ClientSecret = PiJson.Str(oauth, "clientSecret") is { } cs ? ConfigValue.ResolveOrThrow(cs, $"MCP server \"{entry.Name}\" oauth.clientSecret") : null,
                CallbackPort = PiJson.Long(oauth, "callbackPort"),
                CallbackUrl = PiJson.Str(oauth, "callbackUrl"),
                Scope = PiJson.Str(oauth, "scope"),
                ClientName = PiJson.Str(oauth, "clientName"),
                ClientRegistration = PiJson.Str(oauth, "clientRegistration"),
                AuthServerMetadataUrl = PiJson.Str(oauth, "authServerMetadataUrl"),
            };
        }
        var client = new McpHttpClient(entry.Name, url, headers, timeoutMs, agentDir, providerName, oauthStore, oauthSettings);
        try
        {
            await client.ConnectProtocolAsync(ct);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    private Dictionary<string, string> BuildHeaders(Dictionary<string, string>? extra = null, string? token = null)
    {
        var h = new Dictionary<string, string>(_baseHeaders, StringComparer.OrdinalIgnoreCase);
        if (extra is not null) foreach (var (k, v) in extra) h[k] = v;
        h["accept"] = "application/json, text/event-stream";
        h["user-agent"] = "undici";
        h["content-type"] = "application/json";
        if (_sessionId is not null) h["Mcp-Session-Id"] = _sessionId;
        if (ProtocolVersion is not null) h["MCP-Protocol-Version"] = ProtocolVersion;
        if (!string.IsNullOrEmpty(token)) h["Authorization"] = $"Bearer {token}";
        return h;
    }

    private async Task<string?> CurrentTokenAsync()
    {
        if (_oauthStore is not null)
        {
            var state = _oauthStore.Load();
            var tokens = state is null ? null : PiJson.Obj(state, "tokens");
            var token = PiJson.Str(tokens, "access_token");
            var expiresAt = state is null ? null : PiJson.Double(state, "tokensExpireAt");
            if (expiresAt is not null && expiresAt.Value - 30000 <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() && PiJson.Str(tokens, "refresh_token") is not null)
            {
                try { await RefreshTokensAsync(null, token, CancellationToken.None); } catch { }
                state = _oauthStore.Load();
                tokens = state is null ? null : PiJson.Obj(state, "tokens");
                token = PiJson.Str(tokens, "access_token");
            }
            _lastToken = token;
            return token;
        }
        if (_providerName is not null)
        {
            var token = ReadProviderToken(_agentDir, _providerName);
            _lastToken = token;
            return token;
        }
        return null;
    }

    private async Task<bool> RefreshTokensAsync(McpOAuthChallenge? challenge, string? staleToken, CancellationToken ct)
    {
        if (_oauthStore is null || _oauthSettings is null) return false;
        await _authLock.WaitAsync(ct);
        try
        {
            var state = _oauthStore.Load();
            var current = PiJson.Str(state is null ? null : PiJson.Obj(state, "tokens"), "access_token");
            if (staleToken is not null && current != staleToken) return true;
            return await McpOAuthFlow.RefreshStoredTokensAsync(_oauthStore, _url, _oauthSettings, challenge, ct);
        }
        finally { _authLock.Release(); }
    }

    private static string DescribeHttpFailure(int status, string body)
    {
        var text = body.Trim();
        var snippet = text.Length > 500 ? text[..497] + "..." : text;
        return $"MCP HTTP request failed with status {status}{(snippet.Length > 0 ? $": {snippet}" : "")}";
    }

    private async Task<JsonNode?> SendAsync(string method, JsonObject? parameters, bool isNotification, CancellationToken ct, Action<JsonObject>? onProgress = null)
    {
        if (_closed) throw new InvalidOperationException("MCP connection closed");
        var id = isNotification ? (long?)null : Interlocked.Increment(ref _nextId);
        var effectiveParams = parameters;
        if (onProgress is not null && id is not null)
        {
            effectiveParams = parameters is null ? new JsonObject() : (JsonObject)parameters.DeepClone();
            var meta = PiJson.Obj(effectiveParams, "_meta") is { } existingMeta ? (JsonObject)existingMeta.DeepClone() : new JsonObject();
            meta["progressToken"] = id.Value;
            effectiveParams["_meta"] = meta;
            lock (_progressCallbacks) _progressCallbacks[id.Value] = onProgress;
        }
        try
        {
            var message = new JsonObject { ["jsonrpc"] = "2.0" };
            if (id is not null) message["id"] = id.Value;
            message["method"] = method;
            if (effectiveParams is not null) message["params"] = effectiveParams.DeepClone();
            var body = PiJson.Stringify(message);
            HttpResponseMessage? response = null;
            CancellationTokenSource? timeoutCts = null;
            try
            {
                for (var attempt = 0; ; attempt++)
                {
                    var token = await CurrentTokenAsync();
                    using var request = new HttpRequestMessage(HttpMethod.Post, _url);
                    foreach (var (k, v) in BuildHeaders(token: token))
                    {
                        if (k.Equals("content-type", StringComparison.OrdinalIgnoreCase)) continue;
                        request.Headers.TryAddWithoutValidation(k, v);
                    }
                    var content = new ByteArrayContent(new UTF8Encoding(false).GetBytes(body));
                    content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
                    request.Content = content;
                    timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(_timeoutMs);
                    try { response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        timeoutCts.Dispose();
                        throw new TimeoutException($"MCP request timed out after {_timeoutMs}ms");
                    }
                    if (attempt == 0 && _oauthStore is not null)
                    {
                        var statusCode = (int)response.StatusCode;
                        var wwwAuth = response.Headers.TryGetValues("www-authenticate", out var wa) ? wa.FirstOrDefault() : null;
                        var needsAuth = statusCode == 401 || (statusCode == 403 && System.Text.RegularExpressions.Regex.IsMatch(wwwAuth ?? "", "(?:^|[\\s,])error=\"?insufficient_scope\"?", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
                        if (needsAuth)
                        {
                            var challenge = McpOAuthFlow.ParseWwwAuthenticate(wwwAuth);
                            response.Dispose();
                            timeoutCts.Dispose();
                            response = null;
                            if (statusCode == 403 || challenge.Error == "insufficient_scope")
                                throw new McpAuthRequiredException($"MCP server \"{_name}\" requires sign-in.");
                            bool refreshed;
                            try { refreshed = await RefreshTokensAsync(challenge, token, ct); }
                            catch (McpOAuthException ex) when (ex.Code == "invalid_grant")
                            {
                                throw new McpAuthRequiredException($"MCP server \"{_name}\" requires sign-in.");
                            }
                            if (!refreshed) throw new McpAuthRequiredException($"MCP server \"{_name}\" requires sign-in.");
                            continue;
                        }
                    }
                    break;
                }
                using (response)
                {
                    if (response.Headers.TryGetValues("mcp-session-id", out var sidValues))
                    {
                        var sid = sidValues.FirstOrDefault();
                        if (!string.IsNullOrEmpty(sid)) _sessionId = sid;
                    }
                    if (!response.IsSuccessStatusCode)
                    {
                        var status = (int)response.StatusCode;
                        var text = await response.Content.ReadAsStringAsync(timeoutCts!.Token);
                        if (status == 401) throw new McpAuthRequiredException($"MCP server \"{_name}\" requires sign-in.");
                        if (status == 404 && _sessionId is not null) throw new InvalidOperationException("MCP session expired");
                        throw new McpHttpStatusException(status, DescribeHttpFailure(status, text));
                    }
                    if (isNotification) return null;
                    if ((int)response.StatusCode is 202 or 204)
                        throw new InvalidOperationException($"MCP server accepted request {method} without a response");
                    var contentType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                    if (contentType == "application/json")
                    {
                        var text = await response.Content.ReadAsStringAsync(timeoutCts!.Token);
                        var parsed = PiJson.Parse(text);
                        var nodes = parsed is JsonArray arr ? arr.ToList() : new List<JsonNode?> { parsed };
                        foreach (var node in nodes.OfType<JsonObject>())
                        {
                            if (PiJson.Str(node, "method") is not null) { HandleProgressMessage(node); continue; }
                            var response2 = ExtractResponse(node, id!.Value, out var error, out var code);
                            if (error is not null) throw new McpRpcException(code, error);
                            if (response2 is not null) return response2;
                        }
                        throw new InvalidOperationException("MCP JSON response did not contain the request response");
                    }
                    if (contentType == "text/event-stream")
                    {
                        await foreach (var data in SseReader.ReadAsync(response.Content, timeoutCts!.Token))
                        {
                            if (string.IsNullOrWhiteSpace(data)) continue;
                            if (PiJson.Parse(data) is not JsonObject ev) continue;
                            if (PiJson.Str(ev, "method") is not null) { HandleProgressMessage(ev); continue; }
                            var result = ExtractResponse(ev, id!.Value, out var error, out var code);
                            if (error is not null) throw new McpRpcException(code, error);
                            if (result is not null) return result;
                        }
                        throw new InvalidOperationException($"MCP response stream failed: stream ended without a response");
                    }
                    throw new InvalidOperationException($"Unsupported MCP response content type: {contentType ?? "missing"}");
                }
            }
            finally
            {
                timeoutCts?.Dispose();
                response?.Dispose();
            }
        }
        finally
        {
            if (id is not null) { lock (_progressCallbacks) _progressCallbacks.Remove(id.Value); }
        }
    }

    private void HandleProgressMessage(JsonObject message)
    {
        if (PiJson.Str(message, "method") != "notifications/progress") return;
        if (message["params"] is not JsonObject p || p["progressToken"] is not { } tokenNode) return;
        long token;
        if (tokenNode is JsonValue tv && tv.TryGetValue<long>(out var tl)) token = tl;
        else if (!long.TryParse(tokenNode.ToJsonString().Trim('"'), out token)) return;
        Action<JsonObject>? cb;
        lock (_progressCallbacks) _progressCallbacks.TryGetValue(token, out cb);
        try { cb?.Invoke((JsonObject)p.DeepClone()); } catch { }
    }

    private static JsonNode? ExtractResponse(JsonObject message, long id, out string? error, out int code)
    {
        error = null;
        code = -32603;
        if (message["id"] is null) return null;
        var idText = message["id"]!.ToJsonString();
        if (!long.TryParse(idText, out var rid) || rid != id) return null;
        if (message["error"] is JsonObject err)
        {
            code = (int)(PiJson.Long(err, "code") ?? -32603);
            error = PiJson.Str(err, "message") ?? PiJson.Stringify(err);
            return null;
        }
        return message["result"]?.DeepClone();
    }

    private async Task ConnectProtocolAsync(CancellationToken ct)
    {
        var result = await SendAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = LatestProtocolVersion,
            ["capabilities"] = new JsonObject { ["roots"] = new JsonObject() },
            ["clientInfo"] = new JsonObject { ["name"] = "pi", ["version"] = VersionInfo.PiVersion },
        }, false, ct) as JsonObject ?? throw new InvalidOperationException("Invalid MCP initialize result");
        var proto = PiJson.Str(result, "protocolVersion");
        var caps = PiJson.Obj(result, "capabilities");
        var info = PiJson.Obj(result, "serverInfo");
        if (proto is null || caps is null || info is null || PiJson.Str(info, "name") is null || PiJson.Str(info, "version") is null)
            throw new InvalidOperationException("Invalid MCP initialize result");
        if (proto == "2026-07-28" || !SupportedProtocolVersions.Contains(proto))
            throw new InvalidOperationException($"MCP server selected unsupported protocol version {proto}");
        ProtocolVersion = proto;
        Capabilities = (JsonObject)caps.DeepClone();
        ServerInfo = (JsonObject)info.DeepClone();
        Instructions = PiJson.Str(result, "instructions");
        await SendAsync("notifications/initialized", null, true, ct);
        await StartGetStreamAsync();
        if (Capabilities["tools"] is not null) Tools.AddRange(await ListToolsAsync(ct));
        HasResources = Capabilities["resources"] is not null;
    }

    private async Task StartGetStreamAsync()
    {
        if (_closed) return;
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Get, _url);
            var token = _lastToken ?? await CurrentTokenAsync();
            var headers = BuildHeaders(token: token);
            headers["accept"] = "text/event-stream";
            headers.Remove("content-type");
            foreach (var (k, v) in headers)
            {
                if (k.Equals("content-type", StringComparison.OrdinalIgnoreCase)) continue;
                request.Headers.TryAddWithoutValidation(k, v);
            }
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                request.Dispose();
                return;
            }
            var contentType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            if (contentType != "text/event-stream")
            {
                response.Dispose();
                request.Dispose();
                return;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await foreach (var data in SseReader.ReadAsync(response.Content, CancellationToken.None))
                    {
                        if (_closed) break;
                        if (string.IsNullOrWhiteSpace(data)) continue;
                        JsonObject? msg;
                        try { msg = PiJson.Parse(data) as JsonObject; } catch { continue; }
                        if (msg is null) continue;
                        await HandleServerMessageAsync(msg);
                    }
                }
                catch { }
                finally
                {
                    response.Dispose();
                    request.Dispose();
                }
            });
        }
        catch { }
    }

    private async Task HandleServerMessageAsync(JsonObject message)
    {
        var method = PiJson.Str(message, "method");
        if (method is null) return;
        if (method == "notifications/progress") { HandleProgressMessage(message); return; }
        if (message["id"] is null) return;
        JsonNode? result = method switch
        {
            "ping" => new JsonObject(),
            "roots/list" => new JsonObject
            {
                ["roots"] = new JsonArray(new JsonObject
                {
                    ["uri"] = new Uri(Path.GetFullPath(Environment.CurrentDirectory) + (OperatingSystem.IsWindows() ? "\\" : "/")).AbsoluteUri,
                    ["name"] = new DirectoryInfo(Environment.CurrentDirectory).Name,
                }),
            },
            _ => null,
        };
        if (result is null) return;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _url);
            var headers = BuildHeaders();
            foreach (var (k, v) in headers)
            {
                if (k.Equals("content-type", StringComparison.OrdinalIgnoreCase)) continue;
                request.Headers.TryAddWithoutValidation(k, v);
            }
            var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone(), ["result"] = result };
            var replyContent = new ByteArrayContent(new UTF8Encoding(false).GetBytes(PiJson.Stringify(reply)));
            replyContent.Headers.TryAddWithoutValidation("Content-Type", "application/json");
            request.Content = replyContent;
            using var resp = await _http.SendAsync(request);
        }
        catch { }
    }

    public async Task<List<McpToolInfo>> ListToolsAsync(CancellationToken ct)
    {
        var tools = new List<McpToolInfo>();
        string? cursor = null;
        var seen = new HashSet<string>();
        for (var page = 0; page < 1000; page++)
        {
            var result = await SendAsync("tools/list", cursor is null ? null : new JsonObject { ["cursor"] = cursor }, false, ct) as JsonObject;
            if (result?["tools"] is not JsonArray arr) throw new InvalidOperationException("Invalid MCP tools/list result");
            foreach (var item in arr.OfType<JsonObject>())
            {
                var name = PiJson.Str(item, "name");
                if (name is null || item["inputSchema"] is not JsonObject schema) throw new InvalidOperationException("Invalid entry in MCP tools/list result");
                tools.Add(new McpToolInfo
                {
                    Name = name,
                    Title = PiJson.Str(item, "title"),
                    Description = PiJson.Str(item, "description"),
                    InputSchema = (JsonObject)schema.DeepClone(),
                    Annotations = PiJson.Obj(item, "annotations")?.DeepClone() as JsonObject,
                });
            }
            var next = PiJson.Str(result, "nextCursor");
            if (string.IsNullOrEmpty(next)) break;
            if (!seen.Add(next)) throw new InvalidOperationException($"MCP tools/list returned duplicate cursor: {next}");
            cursor = next;
        }
        return tools;
    }

    public async Task<McpCallToolResult> CallToolAsync(string name, JsonObject args, CancellationToken ct, Action<JsonObject>? onProgress = null)
    {
        var result = await SendAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = args.DeepClone() }, false, ct, onProgress) as JsonObject
            ?? throw new InvalidOperationException("Invalid MCP tools/call result");
        var content = result["content"] as JsonArray;
        if (content is null && result.ContainsKey("content") && result["content"] is not null)
            throw new InvalidOperationException("Invalid MCP tools/call result");
        return new McpCallToolResult
        {
            Content = content is null ? new JsonArray() : (JsonArray)content.DeepClone(),
            StructuredContent = result["structuredContent"]?.DeepClone(),
            IsError = PiJson.Bool(result, "isError") == true,
            Raw = (JsonObject)result.DeepClone(),
        };
    }

    public async Task<JsonObject> ReadResourceAsync(string uri, CancellationToken ct)
    {
        var result = await SendAsync("resources/read", new JsonObject { ["uri"] = uri }, false, ct) as JsonObject
            ?? throw new InvalidOperationException("Invalid MCP resources/read result");
        if (result["contents"] is not JsonArray) throw new InvalidOperationException("Invalid MCP resources/read result");
        return result;
    }

    public async Task<(List<JsonObject> Items, string? NextCursor)> ListResourcesAsync(string? cursor, CancellationToken ct)
    {
        var result = await SendAsync("resources/list", cursor is null ? null : new JsonObject { ["cursor"] = cursor }, false, ct) as JsonObject
            ?? throw new InvalidOperationException("Invalid MCP resources/list result");
        if (result["resources"] is not JsonArray arr) throw new InvalidOperationException("Invalid MCP resources/list result");
        return (arr.OfType<JsonObject>().Select(o => (JsonObject)o.DeepClone()).ToList(), PiJson.Str(result, "nextCursor") is { Length: > 0 } next ? next : null);
    }

    public async Task<(List<JsonObject> Items, string? NextCursor)> ListResourceTemplatesAsync(string? cursor, CancellationToken ct)
    {
        JsonObject? result;
        try
        {
            result = await SendAsync("resources/templates/list", cursor is null ? null : new JsonObject { ["cursor"] = cursor }, false, ct) as JsonObject
                ?? throw new InvalidOperationException("Invalid MCP resources/templates/list result");
        }
        catch (McpRpcException ex) when (ex.Code == -32601)
        {
            return (new List<JsonObject>(), null);
        }
        if (result["resourceTemplates"] is not JsonArray arr) throw new InvalidOperationException("Invalid MCP resources/templates/list result");
        return (arr.OfType<JsonObject>().Select(o => (JsonObject)o.DeepClone()).ToList(), PiJson.Str(result, "nextCursor") is { Length: > 0 } next ? next : null);
    }

    public async ValueTask DisposeAsync()
    {
        if (_closed) return;
        _closed = true;
        _http.Dispose();
        await Task.CompletedTask;
    }
}
