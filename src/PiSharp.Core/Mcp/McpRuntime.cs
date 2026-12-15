using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Tools;

namespace PiSharp.Core.Mcp;

public sealed class McpConnection
{
    public required McpServerEntry Entry { get; init; }
    public IMcpClient? Client { get; set; }
    public string State { get; set; } = "connecting";
    public string? Error { get; set; }
    public List<McpToolInfo> Tools => Client?.Tools ?? new();
    public bool HasResources => Client?.HasResources == true;
    public int TimeoutMs
    {
        get
        {
            var seconds = PiJson.Double(Entry.Config, "timeout") ?? 60;
            return (int)Math.Max(1, Math.Round(seconds * 1000));
        }
    }
}

public sealed class McpRuntime : IAsyncDisposable
{
    public string AgentDir { get; }
    public string Cwd { get; }
    public LoadedMcpConfig Config { get; }
    public List<McpConnection> Connections { get; } = new();
    private readonly Dictionary<string, string> _toolOwners = new();
    private readonly Dictionary<string, string> _assignedToolNames = new();

    private McpRuntime(string agentDir, string cwd, LoadedMcpConfig config)
    {
        AgentDir = agentDir;
        Cwd = cwd;
        Config = config;
    }

    public static McpRuntime Load(string agentDir, string cwd, bool projectTrusted)
    {
        var config = McpConfig.Load(agentDir, cwd, projectTrusted);
        return new McpRuntime(agentDir, cwd, config);
    }

    public async Task ConnectAllAsync(CancellationToken ct)
    {
        var tasks = new List<Task>();
        foreach (var entry in Config.Servers)
        {
            var conn = new McpConnection { Entry = entry };
            Connections.Add(conn);
            if (entry.Config["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var enabled) && !enabled)
            {
                conn.State = "disabled";
                continue;
            }
            tasks.Add(ConnectOneAsync(conn, ct));
        }
        await Task.WhenAll(tasks);
    }

    private static bool IsTransientMcpError(Exception ex) =>
        ex is HttpRequestException || ex is TaskCanceledException || ex is McpHttpStatusException hs && (hs.Status == 408 || hs.Status == 429 || (hs.Status >= 500 && hs.Status != 501));

    private async Task ConnectOneAsync(McpConnection conn, CancellationToken ct)
    {
        var delays = conn.Entry.Config["url"] is not null ? new[] { 250, 1000 } : Array.Empty<int>();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                conn.Client = conn.Entry.Config["url"] is not null
                    ? await McpHttpClient.ConnectAsync(conn.Entry, Cwd, AgentDir, ct)
                    : await McpStdioClient.ConnectAsync(conn.Entry, Cwd, ct);
                conn.State = "connected";
                conn.Error = null;
                return;
            }
            catch (McpAuthRequiredException)
            {
                conn.State = "needs-auth";
                conn.Error = null;
                return;
            }
            catch (Exception ex)
            {
                if (attempt < delays.Length && IsTransientMcpError(ex) && !ct.IsCancellationRequested)
                {
                    try { await Task.Delay(delays[attempt], ct); } catch { }
                    continue;
                }
                conn.State = "failed";
                conn.Error = ex.Message;
                return;
            }
        }
    }

    public IEnumerable<McpConnection> EnabledConnections =>
        Connections.Where(c => c.State != "disabled");

    public string? AuthProviderOf(McpConnection conn) =>
        conn.Entry.Config["url"] is not null ? PiJson.Str(PiJson.Obj(conn.Entry.Config, "auth"), "provider") : null;

    public string DescribeTransport(McpConnection conn)
    {
        var cfg = conn.Entry.Config;
        if (PiJson.Str(cfg, "url") is { } url) return url;
        var command = PiJson.Str(cfg, "command") ?? "";
        var args = PiJson.Arr(cfg, "args")?.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : "").ToList() ?? new List<string>();
        return string.Join(" ", new[] { command }.Concat(args));
    }

    private bool IsTaken(string candidate, string owner)
    {
        foreach (var (name, existingOwner) in _toolOwners)
            if (name == candidate && existingOwner != owner) return true;
        foreach (var (server, tools) in _serverToolNames)
        {
            if (server == owner) continue;
            if (tools.Contains(candidate)) return true;
        }
        return false;
    }

    private readonly Dictionary<string, List<string>> _serverToolNames = new();
    private static bool IsDeclarableSchema(JsonNode? schema) => McpInputSchema.IsDeclarable(schema);

    public string ResourceToolsExposure
    {
        get
        {
            var exposures = new HashSet<string>();
            foreach (var conn in Connections)
            {
                if (conn.State != "connected" || !conn.HasResources) continue;
                exposures.Add(PiJson.Str(conn.Entry.Config, "exposure") ?? "codemode");
            }
            foreach (var candidate in new[] { "direct", "codemode", "deferred" })
                if (exposures.Contains(candidate)) return candidate;
            return "hidden";
        }
    }

    public List<ITool> CreateTools()
    {
        var tools = CreateAllToolsCore();
        if (ResourceToolsExposure != "hidden")
        {
            tools.Add(new McpResourceTool(this, "list_mcp_resources"));
            tools.Add(new McpResourceTool(this, "list_mcp_resource_templates"));
            tools.Add(new McpResourceTool(this, "read_mcp_resource"));
        }
        return tools;
    }

    private List<ITool> CreateAllToolsCore()
    {
        var tools = new List<ITool>();
        foreach (var conn in Connections)
        {
            if (conn.State != "connected" || conn.Client is null) continue;
            var entry = conn.Entry;
            var server = entry.Name;
            var current = new List<string>();
            var plain = conn.Tools.Select(t => t.Name).Distinct().Select(name => McpNames.ToolName(server, name)).ToList();
            foreach (var tool in conn.Tools)
            {
                var owner = $"{server}\0{tool.Name}";
                var exposure = McpConfig.GetExposure(entry.Config, tool.Name);
                var demoted = exposure == "direct" && !IsDeclarableSchema(tool.InputSchema);
                if (demoted) exposure = "codemode";
                var name = McpNames.ToolName(server, tool.Name, candidate =>
                    IsTaken(candidate, owner) || current.Contains(candidate) ||
                    (plain.Count(p => p == candidate) > 1));
                _toolOwners[name] = owner;
                current.Add(name);
                var description = string.IsNullOrWhiteSpace(tool.Description) ? (tool.Title ?? $"MCP tool {tool.Name} from server {server}") : tool.Description!.Trim();
                var schema = (JsonObject)tool.InputSchema.DeepClone();
                if (PiJson.Str(schema, "type") is null) schema["type"] = "object";
                if (schema["properties"] is null) schema["properties"] = new JsonObject();
                tools.Add(new McpToolAdapter(name, description, schema, server, tool.Name, conn) { Exposure = exposure });
            }
            _serverToolNames[server] = current;
        }
        return tools;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var conn in Connections)
        {
            if (conn.Client is not null) await conn.Client.DisposeAsync();
            conn.Client = null;
        }
    }
}

public sealed class McpToolAdapter : ITool
{
    private readonly string _description;
    private readonly JsonObject _schema;
    private readonly string _server;
    private readonly string _toolName;
    private readonly McpConnection _connection;
    private readonly Dictionary<string, object?> _annotations = new();

    public McpToolAdapter(string name, string description, JsonObject schema, string server, string toolName, McpConnection connection)
    {
        Name = name;
        _description = description;
        _schema = schema;
        _server = server;
        _toolName = toolName;
        _connection = connection;
    }

    public string Name { get; }
    public JsonObject Declaration => new()
    {
        ["name"] = Name,
        ["description"] = _description,
        ["parameters"] = _schema.DeepClone(),
    };
    public string? PromptSnippet => null;
    public IReadOnlyList<string> PromptGuidelines => [];
    public string Exposure { get; init; } = "direct";

    private bool SupportsResourcesRead => _connection.HasResources;

    private static string ContentText(JsonArray content) =>
        string.Join("\n", content.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));

    private static (string Content, bool Truncated, int TotalBytes, int TotalLines) TruncateMiddle(string text, int maxBytes)
    {
        var buf = System.Text.Encoding.UTF8.GetBytes(text);
        if (buf.Length <= maxBytes) return (text, false, buf.Length, 0);
        static bool IsBoundary(byte[] b, int i) => i >= b.Length || (b[i] & 0xc0) != 0x80;
        var headEnd = maxBytes / 2;
        while (headEnd > 0 && !IsBoundary(buf, headEnd)) headEnd--;
        var tailStart = buf.Length - (maxBytes - maxBytes / 2);
        while (tailStart < buf.Length && !IsBoundary(buf, tailStart)) tailStart++;
        var head = System.Text.Encoding.UTF8.GetString(buf, 0, headEnd);
        var tail = System.Text.Encoding.UTF8.GetString(buf, tailStart, buf.Length - tailStart);
        var removed = System.Text.Encoding.UTF8.GetString(buf, headEnd, tailStart - headEnd);
        var removedChars = removed.EnumerateRunes().Count();
        var lines = text.Split('\n').Length - (text.EndsWith('\n') ? 1 : 0);
        return ($"{head}…{removedChars} chars truncated…{tail}", true, buf.Length, lines);
    }

    public async Task<ToolResult> ExecuteAsync(string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct)
    {
        var conn = _connection;
        if (conn.State == "disabled") throw new ToolException($"MCP server \"{_server}\" is disabled.");
        if (conn.Client is null) throw new ToolException($"MCP server \"{_server}\" is still starting.");
        var result = await conn.Client.CallToolAsync(_toolName, args, ct, onUpdate is null ? null : progress =>
        {
            var total = progress.TryGetPropertyValue("total", out var totalNode) && totalNode is not null ? "/" + totalNode.ToJsonString() : "";
            var text = PiJson.Str(progress, "message") ?? $"Progress {progress["progress"]?.ToJsonString() ?? "0"}{total}";
            _ = onUpdate(new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                ["details"] = new JsonObject { ["server"] = _server, ["tool"] = _toolName },
            });
        });
        JsonArray content;
        if (result.Content.Count > 0)
            content = await McpOutput.ConvertContentAsync(_server, result.Content, conn.HasResources);
        else if (result.StructuredContent is not null)
            content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = PiJson.Stringify(result.StructuredContent) });
        else content = new JsonArray();
        if (result.IsError && ContentText(content).Length == 0)
            content.Add(new JsonObject { ["type"] = "text", ["text"] = $"MCP tool {_server}/{_toolName} returned an error" });
        var (limited, fullPath) = McpOutput.LimitContent(content, true);
        var details = new JsonObject { ["server"] = _server, ["tool"] = _toolName };
        if (fullPath is not null) details["fullOutputPath"] = fullPath;
        var structured = (JsonObject)result.Raw.DeepClone();
        structured.Remove("_meta");
        return new ToolResult
        {
            Content = limited,
            Details = details,
            StructuredContent = structured,
            IsError = result.IsError,
        };
    }
}
