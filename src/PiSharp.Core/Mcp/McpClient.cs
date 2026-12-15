using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Mcp;

public sealed class McpToolInfo
{
    public required string Name { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public required JsonObject InputSchema { get; init; }
    public JsonObject? Annotations { get; init; }
}

public sealed class McpCallToolResult
{
    public required JsonArray Content { get; init; }
    public JsonNode? StructuredContent { get; init; }
    public bool IsError { get; init; }
    public JsonObject Raw { get; init; } = new();
}

public sealed class McpRpcException : Exception
{
    public int Code { get; }
    public McpRpcException(int code, string message) : base(message) { Code = code; }
}

public interface IMcpClient : IAsyncDisposable
{
    string? ProtocolVersion { get; }
    JsonObject? ServerInfo { get; }
    JsonObject? Capabilities { get; }
    string? Instructions { get; }
    List<McpToolInfo> Tools { get; }
    bool HasResources { get; }
    Task<List<McpToolInfo>> ListToolsAsync(CancellationToken ct);
    Task<McpCallToolResult> CallToolAsync(string name, JsonObject args, CancellationToken ct, Action<JsonObject>? onProgress = null);
    Task<JsonObject> ReadResourceAsync(string uri, CancellationToken ct);
    Task<(List<JsonObject> Items, string? NextCursor)> ListResourcesAsync(string? cursor, CancellationToken ct);
    Task<(List<JsonObject> Items, string? NextCursor)> ListResourceTemplatesAsync(string? cursor, CancellationToken ct);
}

public sealed class McpStdioClient : IMcpClient
{
    private const int DefaultTimeoutSeconds = 60;
    private const string LatestProtocolVersion = "2025-11-25";
    private static readonly string[] SupportedProtocolVersions = [LatestProtocolVersion, "2025-06-18", "2025-03-26", "2024-11-05"];

    private readonly Process _process;
    private readonly StreamWriter _stdin;
    private readonly string _cwd;
    private readonly int _timeoutMs;
    private readonly object _writeLock = new();
    private readonly Dictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly Dictionary<long, Action<JsonObject>> _progressCallbacks = new();
    private readonly Queue<(JsonNode Id, JsonObject Result)> _queuedServerResponses = new();
    private bool _serverResponseFlushScheduled;
    private readonly StringBuilder _stderr = new();
    private long _nextId;
    private Task? _readTask;
    private Task? _stderrTask;
    private bool _closed;
    private readonly string _name;

    public string? ProtocolVersion { get; private set; }
    public JsonObject? ServerInfo { get; private set; }
    public JsonObject? Capabilities { get; private set; }
    public string? Instructions { get; private set; }
    public List<McpToolInfo> Tools { get; } = new();
    public bool HasResources { get; private set; }
    public string StderrText { get { lock (_stderr) return _stderr.ToString(); } }

    private McpStdioClient(Process process, string name, string cwd, int timeoutMs)
    {
        _process = process;
        _name = name;
        _cwd = cwd;
        _timeoutMs = timeoutMs;
        _stdin = process.StandardInput;
        _stdin.AutoFlush = true;
    }

    public static string ExpandHome(string value)
    {
        if (value == "~") return PiPaths.HomeDirectory;
        if (value.StartsWith("~/", StringComparison.Ordinal) || (OperatingSystem.IsWindows() && value.StartsWith("~\\", StringComparison.Ordinal)))
            return Path.Combine(PiPaths.HomeDirectory, value[2..]);
        return value;
    }

    private static string PathToFileUri(string path)
    {
        var full = PiPaths.ResolvePath(path);
        return new Uri(full, UriKind.Absolute).AbsoluteUri;
    }

    public static async Task<McpStdioClient> ConnectAsync(McpServerEntry entry, string cwd, CancellationToken ct)
    {
        var config = entry.Config;
        if (config["url"] is not null)
            throw new InvalidOperationException($"MCP server \"{entry.Name}\" uses Streamable HTTP; HTTP transport is not available in this build");
        var command = ConfigValue.ResolveOrThrow(PiJson.Str(config, "command") ?? "", $"MCP server \"{entry.Name}\" command");
        var args = PiJson.Arr(config, "args")?.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : "").ToList() ?? new List<string>();
        var env = new Dictionary<string, string>();
        if (PiJson.Obj(config, "env") is { } envObj)
            foreach (var (key, value) in envObj)
                env[key] = ConfigValue.ResolveOrThrow(PiJson.Str(envObj, key) ?? "", $"MCP server \"{entry.Name}\" env \"{key}\"");
        var timeoutSeconds = PiJson.Double(config, "timeout") ?? DefaultTimeoutSeconds;
        var timeoutMs = (int)Math.Max(1, Math.Round(timeoutSeconds * 1000));
        var psi = new ProcessStartInfo
        {
            FileName = ExpandHome(command),
            WorkingDirectory = PiPaths.ResolvePath(ExpandHome(PiJson.Str(config, "cwd") ?? "."), cwd),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in args) psi.ArgumentList.Add(ExpandHome(arg));
        foreach (var (k, v) in env) psi.Environment[k] = v;
        var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) throw new InvalidOperationException($"spawn {psi.FileName} failed");
        }
        catch (Exception ex)
        {
            process.Dispose();
            var nativeError = ex.GetType().GetProperty("NativeErrorCode")?.GetValue(ex) as int?;
            if (nativeError is 2 or 3)
                throw new InvalidOperationException($"spawn {psi.FileName} ENOENT");
            throw new InvalidOperationException($"spawn {psi.FileName} {ex.Message}");
        }
        var client = new McpStdioClient(process, entry.Name, cwd, timeoutMs);
        client._stderrTask = Task.Run(async () =>
        {
            try
            {
                var buf = new char[1024];
                while (true)
                {
                    var n = await process.StandardError.ReadAsync(buf, 0, buf.Length);
                    if (n <= 0) break;
                    lock (client._stderr)
                    {
                        client._stderr.Append(buf, 0, n);
                        if (client._stderr.Length > 4000) client._stderr.Remove(0, client._stderr.Length - 4000);
                    }
                }
            }
            catch { }
        });
        client._readTask = Task.Run(() => client.ReadLoopAsync());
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

    private async Task ConnectProtocolAsync(CancellationToken ct)
    {
        var initParams = new JsonObject
        {
            ["protocolVersion"] = LatestProtocolVersion,
            ["capabilities"] = new JsonObject { ["roots"] = new JsonObject() },
            ["clientInfo"] = new JsonObject { ["name"] = "pi", ["version"] = VersionInfo.PiVersion },
        };
        var result = await RequestAsync("initialize", initParams, _timeoutMs, ct) as JsonObject
            ?? throw new InvalidOperationException("Invalid MCP initialize result");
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
        await NotifyAsync("notifications/initialized", null, ct);
        if (Capabilities["tools"] is not null)
        {
            Tools.AddRange(await ListToolsAsync(ct));
        }
        HasResources = Capabilities["resources"] is not null;
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var line = await _process.StandardOutput.ReadLineAsync();
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonObject? message;
                try { message = PiJson.Parse(line) as JsonObject; } catch { continue; }
                if (message is null) continue;
                await HandleMessageAsync(message);
            }
        }
        catch { }
        FailPending("MCP connection closed");
    }

    private void FailPending(string reason)
    {
        List<TaskCompletionSource<JsonNode?>> pending;
        lock (_pending)
        {
            if (_closed) return;
            _closed = true;
            pending = _pending.Values.ToList();
            _pending.Clear();
        }
        foreach (var tcs in pending) tcs.TrySetException(new InvalidOperationException(reason));
    }

    private async Task HandleMessageAsync(JsonObject message)
    {
        var method = PiJson.Str(message, "method");
        var idNode = message["id"];
        if (method is not null)
        {
            if (idNode is null)
            {
                if (method == "notifications/progress" && message["params"] is JsonObject progressParams && progressParams["progressToken"] is { } tokenNode)
                {
                    long token;
                    if (tokenNode is JsonValue tv && tv.TryGetValue<long>(out var tlong)) token = tlong;
                    else if (!long.TryParse(tokenNode.ToJsonString().Trim('"'), out token)) return;
                    Action<JsonObject>? cb;
                    lock (_progressCallbacks) _progressCallbacks.TryGetValue(token, out cb);
                    try { cb?.Invoke((JsonObject)progressParams.DeepClone()); } catch { }
                }
                return;
            }
            var idClone = idNode.DeepClone();
            JsonObject? response = null;
            try
            {
                response = method switch
                {
                    "ping" => new JsonObject(),
                    "roots/list" => new JsonObject
                    {
                        ["roots"] = new JsonArray(new JsonObject
                        {
                            ["uri"] = PathToFileUri(_cwd),
                            ["name"] = Path.GetFileName(_cwd.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                        }),
                    },
                    _ => null,
                };
            }
            catch { response = null; }
            if (response is null)
            {
                await WriteAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = idClone,
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" },
                });
            }
            else
            {
                lock (_queuedServerResponses)
                {
                    _queuedServerResponses.Enqueue((idClone, response));
                    if (!_serverResponseFlushScheduled)
                    {
                        _serverResponseFlushScheduled = true;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await Task.Delay(2);
                                while (true)
                                {
                                    (JsonNode Id, JsonObject Result) item;
                                    lock (_queuedServerResponses)
                                    {
                                        if (_queuedServerResponses.Count == 0) { _serverResponseFlushScheduled = false; break; }
                                        item = _queuedServerResponses.Dequeue();
                                    }
                                    try { await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = item.Id, ["result"] = item.Result }); } catch { }
                                }
                            }
                            catch
                            {
                                lock (_queuedServerResponses) _serverResponseFlushScheduled = false;
                            }
                        });
                    }
                }
            }
            return;
        }
        if (idNode is null) return;
        long id;
        if (!long.TryParse(idNode.ToJsonString(), out id))
        {
            if (idNode is JsonValue iv && iv.TryGetValue<string>(out var sid) && long.TryParse(sid, out id)) { }
            else return;
        }
        TaskCompletionSource<JsonNode?>? tcs = null;
        lock (_pending)
        {
            if (_pending.TryGetValue(id, out var found)) { tcs = found; _pending.Remove(id); }
        }
        if (tcs is null) return;
        if (message["error"] is JsonObject err)
        {
            var code = PiJson.Long(err, "code") ?? -32603;
            tcs.TrySetException(new McpRpcException((int)code, PiJson.Str(err, "message") ?? PiJson.Stringify(err)));
            return;
        }
        tcs.TrySetResult(message["result"]?.DeepClone());
    }

    private async Task WriteAsync(JsonObject message)
    {
        var line = PiJson.Stringify(message);
        try
        {
            lock (_writeLock) _stdin.Write(line + "\n");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"MCP connection closed: {ex.Message}");
        }
        await Task.CompletedTask;
    }

    private async Task NotifyAsync(string method, JsonObject? parameters, CancellationToken ct)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters is not null) message["params"] = parameters;
        await WriteAsync(message);
    }

    private async Task<JsonNode?> RequestAsync(string method, JsonObject? parameters, int timeoutMs, CancellationToken ct, Action<JsonObject>? onProgress = null)
    {
        if (_closed) throw new InvalidOperationException("MCP connection closed");
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending) _pending[id] = tcs;
        var effectiveParams = parameters;
        if (onProgress is not null)
        {
            effectiveParams = parameters is null ? new JsonObject() : (JsonObject)parameters.DeepClone();
            var meta = PiJson.Obj(effectiveParams, "_meta") is { } existingMeta ? (JsonObject)existingMeta.DeepClone() : new JsonObject();
            meta["progressToken"] = id;
            effectiveParams["_meta"] = meta;
            lock (_progressCallbacks) _progressCallbacks[id] = onProgress;
        }
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (effectiveParams is not null) message["params"] = effectiveParams.DeepClone();
        try { await WriteAsync(message); }
        catch { lock (_pending) _pending.Remove(id); lock (_progressCallbacks) _progressCallbacks.Remove(id); throw; }
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        try
        {
            return await tcs.Task.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            lock (_pending) _pending.Remove(id);
            if (ct.IsCancellationRequested) throw new OperationCanceledException("MCP request aborted", ct);
            throw new TimeoutException($"MCP request timed out after {timeoutMs}ms");
        }
        finally
        {
            lock (_progressCallbacks) _progressCallbacks.Remove(id);
        }
    }

    public async Task<List<McpToolInfo>> ListToolsAsync(CancellationToken ct)
    {
        var tools = new List<McpToolInfo>();
        string? cursor = null;
        var seen = new HashSet<string>();
        for (var page = 0; page < 1000; page++)
        {
            var result = await RequestAsync("tools/list", cursor is null ? null : new JsonObject { ["cursor"] = cursor }, _timeoutMs, ct) as JsonObject;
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
        var parameters = new JsonObject { ["name"] = name, ["arguments"] = args.DeepClone() };
        var result = await RequestAsync("tools/call", parameters, _timeoutMs, ct, onProgress) as JsonObject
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
        var result = await RequestAsync("resources/read", new JsonObject { ["uri"] = uri }, _timeoutMs, ct) as JsonObject
            ?? throw new InvalidOperationException("Invalid MCP resources/read result");
        if (result["contents"] is not JsonArray) throw new InvalidOperationException("Invalid MCP resources/read result");
        return result;
    }

    public async Task<(List<JsonObject> Items, string? NextCursor)> ListResourcesAsync(string? cursor, CancellationToken ct)
    {
        var result = await RequestAsync("resources/list", cursor is null ? null : new JsonObject { ["cursor"] = cursor }, _timeoutMs, ct) as JsonObject
            ?? throw new InvalidOperationException("Invalid MCP resources/list result");
        if (result["resources"] is not JsonArray arr) throw new InvalidOperationException("Invalid MCP resources/list result");
        return (arr.OfType<JsonObject>().Select(o => (JsonObject)o.DeepClone()).ToList(), PiJson.Str(result, "nextCursor") is { Length: > 0 } next ? next : null);
    }

    public async Task<(List<JsonObject> Items, string? NextCursor)> ListResourceTemplatesAsync(string? cursor, CancellationToken ct)
    {
        JsonObject? result;
        try
        {
            result = await RequestAsync("resources/templates/list", cursor is null ? null : new JsonObject { ["cursor"] = cursor }, _timeoutMs, ct) as JsonObject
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
        if (_closed)
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
            _process.Dispose();
            return;
        }
        FailPending("MCP connection closed");
        try { _stdin.Close(); } catch { }
        try
        {
            using var cts = new CancellationTokenSource();
            await _process.WaitForExitAsync(cts.Token).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
            try { await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(2000)); } catch { }
        }
        _process.Dispose();
    }
}
