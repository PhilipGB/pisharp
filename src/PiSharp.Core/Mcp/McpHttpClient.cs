using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Providers;

namespace PiSharp.Core.Mcp;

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

    public string? ProtocolVersion { get; private set; }
    public JsonObject? ServerInfo { get; private set; }
    public JsonObject? Capabilities { get; private set; }
    public string? Instructions { get; private set; }
    public List<McpToolInfo> Tools { get; } = new();
    public bool HasResources { get; private set; }

    private McpHttpClient(string name, string url, Dictionary<string, string> headers, int timeoutMs)
    {
        _name = name;
        _url = url;
        _baseHeaders = headers;
        _timeoutMs = timeoutMs;
    }

    public static async Task<IMcpClient> ConnectAsync(McpServerEntry entry, string cwd, CancellationToken ct)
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
        var client = new McpHttpClient(entry.Name, PiJson.Str(config, "url")!, headers, timeoutMs);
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

    private Dictionary<string, string> BuildHeaders(Dictionary<string, string>? extra = null)
    {
        var h = new Dictionary<string, string>(_baseHeaders, StringComparer.OrdinalIgnoreCase);
        if (extra is not null) foreach (var (k, v) in extra) h[k] = v;
        h["accept"] = "application/json, text/event-stream";
        h["content-type"] = "application/json";
        if (_sessionId is not null) h["Mcp-Session-Id"] = _sessionId;
        if (ProtocolVersion is not null) h["MCP-Protocol-Version"] = ProtocolVersion;
        return h;
    }

    private static string DescribeHttpFailure(int status, string body)
    {
        var text = body.Trim();
        var snippet = text.Length > 500 ? text[..497] + "..." : text;
        return $"MCP HTTP request failed with status {status}{(snippet.Length > 0 ? $": {snippet}" : "")}";
    }

    private async Task<JsonNode?> SendAsync(string method, JsonObject? parameters, bool isNotification, CancellationToken ct)
    {
        if (_closed) throw new InvalidOperationException("MCP connection closed");
        var id = isNotification ? (long?)null : Interlocked.Increment(ref _nextId);
        var message = new JsonObject { ["jsonrpc"] = "2.0" };
        if (id is not null) message["id"] = id.Value;
        message["method"] = method;
        if (parameters is not null) message["params"] = parameters.DeepClone();
        using var request = new HttpRequestMessage(HttpMethod.Post, _url);
        foreach (var (k, v) in BuildHeaders())
        {
            if (k.Equals("content-type", StringComparison.OrdinalIgnoreCase)) continue;
            request.Headers.TryAddWithoutValidation(k, v);
        }
        var body = PiJson.Stringify(message);
        request.Content = new StringContent(body, new UTF8Encoding(false), "application/json");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeoutMs);
        HttpResponseMessage response;
        try { response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"MCP request timed out after {_timeoutMs}ms");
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
                var text = await response.Content.ReadAsStringAsync(timeoutCts.Token);
                if (status == 401) throw new McpAuthRequiredException($"MCP server \"{_name}\" requires sign-in.");
                if (status == 404 && _sessionId is not null) throw new InvalidOperationException("MCP session expired");
                throw new InvalidOperationException(DescribeHttpFailure(status, text));
            }
            if (isNotification)
            {
                return null;
            }
            if ((int)response.StatusCode is 202 or 204)
                throw new InvalidOperationException($"MCP server accepted request {method} without a response");
            var contentType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            if (contentType == "application/json")
            {
                var text = await response.Content.ReadAsStringAsync(timeoutCts.Token);
                var parsed = PiJson.Parse(text);
                var nodes = parsed is JsonArray arr ? arr.ToList() : new List<JsonNode?> { parsed };
                foreach (var node in nodes.OfType<JsonObject>())
                {
                    var response2 = ExtractResponse(node, id!.Value, out var error, out var code);
                    if (error is not null) throw new McpRpcException(code, error);
                    if (response2 is not null) return response2;
                }
                throw new InvalidOperationException("MCP JSON response did not contain the request response");
            }
            if (contentType == "text/event-stream")
            {
                await foreach (var data in SseReader.ReadAsync(response.Content, timeoutCts.Token))
                {
                    if (string.IsNullOrWhiteSpace(data)) continue;
                    if (PiJson.Parse(data) is not JsonObject ev) continue;
                    var result = ExtractResponse(ev, id!.Value, out var error, out var code);
                    if (error is not null) throw new McpRpcException(code, error);
                    if (result is not null) return result;
                }
                throw new InvalidOperationException($"MCP response stream failed: stream ended without a response");
            }
            throw new InvalidOperationException($"Unsupported MCP response content type: {contentType ?? "missing"}");
        }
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
        if (Capabilities["tools"] is not null) Tools.AddRange(await ListToolsAsync(ct));
        HasResources = Capabilities["resources"] is not null;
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

    public async Task<McpCallToolResult> CallToolAsync(string name, JsonObject args, CancellationToken ct)
    {
        var result = await SendAsync("tools/call", new JsonObject { ["name"] = name, ["arguments"] = args.DeepClone() }, false, ct) as JsonObject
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
        var result = await SendAsync("resources/templates/list", cursor is null ? null : new JsonObject { ["cursor"] = cursor }, false, ct) as JsonObject
            ?? throw new InvalidOperationException("Invalid MCP resources/templates/list result");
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
