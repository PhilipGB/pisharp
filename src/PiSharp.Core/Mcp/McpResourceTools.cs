using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;
using PiSharp.Core.Tools;

namespace PiSharp.Core.Mcp;

public static class McpOutput
{
    public static string TempDir()
    {
        var dir = Environment.GetEnvironmentVariable("TMPDIR");
        if (string.IsNullOrEmpty(dir)) dir = Path.GetTempPath();
        return dir.Length > 1 ? dir.TrimEnd(Path.DirectorySeparatorChar) : dir;
    }

    public static string WriteTempFile(string prefix, string extension, byte[] data)
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var path = Path.Combine(dir, $"{prefix}-{Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant()}{extension}");
            try
            {
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(data, 0, data.Length);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                return path;
            }
            catch (IOException) when (File.Exists(path) && attempt < 99) { }
        }
        throw new IOException("could not create output file");
    }

    public static string WriteTempFile(string prefix, string extension, string data) =>
        WriteTempFile(prefix, extension, Encoding.UTF8.GetBytes(data));

    public static (string Content, bool Truncated, int TotalBytes, int TotalLines) TruncateMiddle(string text, int maxBytes)
    {
        var buf = Encoding.UTF8.GetBytes(text);
        if (buf.Length <= maxBytes) return (text, false, buf.Length, 0);
        static bool IsBoundary(byte[] b, int i) => i >= b.Length || (b[i] & 0xc0) != 0x80;
        var headEnd = maxBytes / 2;
        while (headEnd > 0 && !IsBoundary(buf, headEnd)) headEnd--;
        var tailStart = buf.Length - (maxBytes - maxBytes / 2);
        while (tailStart < buf.Length && !IsBoundary(buf, tailStart)) tailStart++;
        var head = Encoding.UTF8.GetString(buf, 0, headEnd);
        var tail = Encoding.UTF8.GetString(buf, tailStart, buf.Length - tailStart);
        var removed = Encoding.UTF8.GetString(buf, headEnd, tailStart - headEnd);
        var removedChars = removed.EnumerateRunes().Count();
        var lines = text.Split('\n').Length - (text.EndsWith('\n') ? 1 : 0);
        return ($"{head}…{removedChars} chars truncated…{tail}", true, buf.Length, lines);
    }

    public static (JsonArray Content, string? FullOutputPath) LimitContent(JsonArray content, bool saveOutput)
    {
        var combined = string.Join("\n", content.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));
        var (limited, truncated, totalBytes, totalLines) = TruncateMiddle(combined, 20 * 1024);
        if (!truncated) return (content, null);
        string? fullOutputPath = null;
        var where = "";
        if (saveOutput)
        {
            try
            {
                fullOutputPath = WriteTempFile("pi-mcp", ".txt", combined);
                where = $"\n\n[Full output: {fullOutputPath} (read it with offset/limit)]";
            }
            catch (Exception ex)
            {
                where = $"\n\n[Could not save the full output: {ex.Message}]";
            }
        }
        var tokens = (int)Math.Ceiling(totalBytes / 4.0);
        var text = $"Warning: truncated output (original token count: {tokens})\nTotal output lines: {totalLines}\n\n{limited}{where}";
        var next = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        foreach (var img in content.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "image"))
            next.Add(img.DeepClone());
        return (next, fullOutputPath);
    }

    public static string FormatSize(long bytes) =>
        bytes < 1024 ? $"{bytes}B" : bytes < 1024L * 1024 ? $"{bytes / 1024.0:0.0}KB" : $"{bytes / (1024.0 * 1024.0):0.0}MB";

    public static bool IsTextMimeType(string? mimeType)
    {
        if (string.IsNullOrEmpty(mimeType)) return false;
        var type = mimeType.Split(';', 2)[0].Trim().ToLowerInvariant();
        return type.StartsWith("text/", StringComparison.Ordinal) || type == "application/json" || type.EndsWith("+json", StringComparison.Ordinal) || type.EndsWith("+xml", StringComparison.Ordinal);
    }

    public static string ExtensionOf(string uri)
    {
        string path = uri;
        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) path = parsed.AbsolutePath;
        var m = Regex.Match(path, @"\.[A-Za-z0-9]{1,8}$");
        return m.Success ? m.Value : ".bin";
    }

    public static async Task<JsonArray> ConvertContentAsync(string server, JsonArray blocks, bool readableResources)
    {
        var result = new JsonArray();
        foreach (var block in blocks.OfType<JsonObject>())
        {
            var type = PiJson.Str(block, "type");
            if (type == "text")
                result.Add(new JsonObject { ["type"] = "text", ["text"] = PiJson.Str(block, "text") ?? "" });
            else if (type == "image")
                result.Add(new JsonObject { ["type"] = "image", ["data"] = PiJson.Str(block, "data") ?? "", ["mimeType"] = PiJson.Str(block, "mimeType") ?? "" });
            else if (type == "audio")
                result.Add(new JsonObject { ["type"] = "text", ["text"] = $"[audio {PiJson.Str(block, "mimeType") ?? ""} omitted]" });
            else if (type == "resource_link")
            {
                var mime = PiJson.Str(block, "mimeType");
                var size = PiJson.Long(block, "size");
                var details = new List<string>();
                if (!string.IsNullOrEmpty(mime)) details.Add(mime);
                if (size is not null) details.Add(FormatSize(size.Value));
                var read = readableResources ? $". Read it with read_mcp_resource (server \"{server}\")" : "";
                var description = PiJson.Str(block, "description") is { } d ? $": {d}" : "";
                var detailText = details.Count > 0 ? $" ({string.Join(", ", details)})" : "";
                result.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"[Resource {PiJson.Str(block, "uri")} \"{PiJson.Str(block, "title") ?? PiJson.Str(block, "name")}\"{detailText}{description}{read}]",
                });
            }
            else if (type == "resource" && PiJson.Obj(block, "resource") is { } res)
            {
                var uri = PiJson.Str(res, "uri") ?? "";
                var mimeType = PiJson.Str(res, "mimeType");
                if (PiJson.Str(res, "text") is { } rtext)
                    result.Add(new JsonObject { ["type"] = "text", ["text"] = rtext });
                else if (PiJson.Str(res, "blob") is { } blob)
                {
                    var data = Convert.FromBase64String(blob);
                    if ((mimeType ?? "").StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                        result.Add(new JsonObject { ["type"] = "image", ["data"] = blob, ["mimeType"] = mimeType });
                    else if (IsTextMimeType(mimeType))
                        result.Add(new JsonObject { ["type"] = "text", ["text"] = Encoding.UTF8.GetString(data) });
                    else
                    {
                        var kind = $"{mimeType ?? "unknown type"}, {FormatSize(data.Length)}";
                        try
                        {
                            var path = WriteTempFile("pi-mcp", ExtensionOf(uri), data);
                            result.Add(new JsonObject { ["type"] = "text", ["text"] = $"[Binary resource {uri} ({kind}) saved to {path}]" });
                        }
                        catch (Exception ex)
                        {
                            result.Add(new JsonObject { ["type"] = "text", ["text"] = $"[Binary resource {uri} ({kind}) could not be saved: {ex.Message}]" });
                        }
                    }
                }
                else result.Add(new JsonObject { ["type"] = "text", ["text"] = "" });
            }
            else if (PiJson.Obj(block, "structuredContent") is { } sc)
                result.Add(new JsonObject { ["type"] = "text", ["text"] = PiJson.Stringify(sc) });
            else
                result.Add(new JsonObject { ["type"] = "text", ["text"] = $"[unsupported MCP content {type}]" });
        }
        await Task.CompletedTask;
        return result;
    }
}

public sealed class McpResourceTool : ITool
{
    private static readonly Regex AppMimeRe = new(@";\s*profile\s*=\s*""?mcp-app""?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private readonly McpRuntime _runtime;
    private readonly string _kind;
    private readonly JsonObject _declaration;

    public McpResourceTool(McpRuntime runtime, string kind)
    {
        _runtime = runtime;
        _kind = kind;
        Name = kind;
        _declaration = BuildDeclaration(kind);
    }

    public string Name { get; }
    public JsonObject Declaration => (JsonObject)_declaration.DeepClone();
    public string? PromptSnippet => null;
    public IReadOnlyList<string> PromptGuidelines => [];
    public string Exposure => _runtime.ResourceToolsExposure;

    private static JsonObject StringProp(string description) => new() { ["type"] = "string", ["description"] = description };
    private static readonly JsonObject ServerFilter = StringProp("MCP server name. Omit to list every server with resources.");
    private static readonly JsonObject CursorProp = StringProp("Opaque cursor from a previous call with the same server; omit for the first page.");

    private static JsonObject BuildDeclaration(string kind)
    {
        JsonObject parameters;
        string description;
        if (kind == "list_mcp_resources")
        {
            description = "Lists resources provided by MCP servers. Resources allow servers to share data that provides context to language models, such as files, database schemas, or application-specific information. Prefer resources over web search when possible.";
            parameters = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["server"] = ServerFilter.DeepClone(), ["cursor"] = CursorProp.DeepClone() },
                ["additionalProperties"] = false,
            };
        }
        else if (kind == "list_mcp_resource_templates")
        {
            description = "Lists resource templates provided by MCP servers. Parameterized resource templates allow servers to share data that takes parameters and provides context to language models, such as files, database schemas, or application-specific information. Prefer resource templates over web search when possible.";
            parameters = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["server"] = ServerFilter.DeepClone(), ["cursor"] = CursorProp.DeepClone() },
                ["additionalProperties"] = false,
            };
        }
        else
        {
            description = "Read a specific resource from an MCP server given the server name and resource URI.";
            parameters = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["server"] = StringProp("MCP server name exactly as configured. Must match the 'server' field returned by list_mcp_resources."),
                    ["uri"] = StringProp("Resource URI to read. Must be one of the URIs returned by list_mcp_resources."),
                },
                ["required"] = new JsonArray("server", "uri"),
                ["additionalProperties"] = false,
            };
        }
        return new JsonObject { ["name"] = kind, ["description"] = description, ["parameters"] = parameters };
    }

    private static string? StringArgument(JsonObject args, string key, out string? error)
    {
        error = null;
        if (!args.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is not JsonValue v || !v.TryGetValue<string>(out var s))
        {
            error = $"{key} must be a string";
            return null;
        }
        s = s.Trim();
        return s.Length == 0 ? null : s;
    }

    private static List<McpConnection> GetResourceServers(McpRuntime runtime) =>
        runtime.Connections.Where(c => c.State == "connected" && c.HasResources && c.Client is not null).ToList();

    private IEnumerable<McpConnection> ResourceServers => GetResourceServers(_runtime);

    private McpConnection FindServer(string name)
    {
        var servers = ResourceServers.ToList();
        var server = servers.FirstOrDefault(s => s.Entry.Name == name);
        if (server is not null) return server;
        var available = string.Join(", ", servers.Select(s => s.Entry.Name));
        throw new ToolException($"MCP server \"{name}\" has no resources{(available.Length > 0 ? $". Servers with resources: {available}" : "")}");
    }

    private static bool IsMcpApp(JsonObject item)
    {
        var uri = PiJson.Str(item, "uri") ?? PiJson.Str(item, "uriTemplate") ?? "";
        return uri.StartsWith("ui://", StringComparison.Ordinal) || AppMimeRe.IsMatch(PiJson.Str(item, "mimeType") ?? "");
    }

    private static JsonObject Listed(string server, JsonObject item)
    {
        var result = (JsonObject)item.DeepClone();
        result.Remove("_meta");
        result.Remove("icons");
        var o = new JsonObject { ["server"] = server };
        foreach (var (k, v) in result) o[k] = v?.DeepClone();
        return o;
    }

    private static async Task<JsonObject> ListAsync(McpRuntime runtime, JsonObject args, bool templates, CancellationToken ct)
    {
        var serverName = StringArgument(args, "server", out var e1);
        if (e1 is not null) throw new ToolException(e1);
        var cursor = StringArgument(args, "cursor", out var e2);
        if (e2 is not null) throw new ToolException(e2);
        var key = templates ? "resourceTemplates" : "resources";
        async Task<(List<JsonObject> Items, string? Next)> Page(McpConnection server, string? cur) =>
            templates
                ? await server.Client!.ListResourceTemplatesAsync(cur, ct)
                : await server.Client!.ListResourcesAsync(cur, ct);
        var allServers = GetResourceServers(runtime);
        if (serverName is not null)
        {
            var server = allServers.FirstOrDefault(s => s.Entry.Name == serverName);
            if (server is null)
            {
                var available = string.Join(", ", allServers.Select(s => s.Entry.Name));
                throw new ToolException($"MCP server \"{serverName}\" has no resources{(available.Length > 0 ? $". Servers with resources: {available}" : "")}");
            }
            (List<JsonObject> Items, string? Next) page;
            try { page = await Page(server, cursor); }
            catch (McpRpcException ex) when (templates && ex.Code == -32601) { page = (new(), null); }
            var arr = new JsonArray(page.Items.Where(i => !IsMcpApp(i)).Select(i => (JsonNode?)Listed(server.Entry.Name, i)).ToArray());
            var result = new JsonObject { ["server"] = server.Entry.Name, [key] = arr };
            if (page.Next is not null) result["nextCursor"] = page.Next;
            return result;
        }
        if (cursor is not null) throw new ToolException("cursor can only be used when a server is specified");
        var servers = allServers.OrderBy(s => s.Entry.Name, StringComparer.Ordinal).ToList();
        var items = new JsonArray();
        var errors = new JsonArray();
        foreach (var server in servers)
        {
            try
            {
                List<JsonObject> all = new();
                string? next = null;
                var seen = new HashSet<string>();
                for (var p = 0; p < 1000; p++)
                {
                    (List<JsonObject> Items, string? Next) page;
                    try { page = await Page(server, next); }
                    catch (McpRpcException ex) when (templates && ex.Code == -32601) { break; }
                    all.AddRange(page.Items);
                    if (page.Next is null) break;
                    if (!seen.Add(page.Next)) throw new InvalidOperationException($"MCP resources/list returned duplicate cursor: {page.Next}");
                    next = page.Next;
                }
                foreach (var item in all.Where(i => !IsMcpApp(i)))
                    items.Add(Listed(server.Entry.Name, item));
            }
            catch (Exception ex)
            {
                errors.Add(new JsonObject { ["server"] = server.Entry.Name, ["error"] = ex.Message });
            }
        }
        var output = new JsonObject { [key] = items };
        if (errors.Count > 0) output["errors"] = errors;
        return output;
    }

    public async Task<ToolResult> ExecuteAsync(string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct)
    {
        if (_kind is "list_mcp_resources" or "list_mcp_resource_templates")
        {
            var templates = _kind == "list_mcp_resource_templates";
            var payload = await ListAsync(_runtime, args, templates, ct);
            var serverArg = StringArgument(args, "server", out _) ?? "";
            return await JsonResultAsync(_kind, serverArg, payload);
        }
        var serverName = StringArgument(args, "server", out var err1);
        if (err1 is not null) throw new ToolException(err1);
        var uri = StringArgument(args, "uri", out var err2);
        if (err2 is not null) throw new ToolException(err2);
        if (serverName is null) throw new ToolException("server must be provided");
        if (uri is null) throw new ToolException("uri must be provided");
        var server = FindServer(serverName);
        var raw = await server.Client!.ReadResourceAsync(uri, ct);
        var contents = raw["contents"] as JsonArray ?? new JsonArray();
        var blocks = new JsonArray();
        foreach (var item in contents.OfType<JsonObject>())
        {
            if (contents.Count > 1) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = $"{PiJson.Str(item, "uri")}:" });
            blocks.Add(new JsonObject { ["type"] = "resource", ["resource"] = item.DeepClone() });
        }
        var converted = await McpOutput.ConvertContentAsync(server.Entry.Name, blocks, false);
        if (converted.Count == 0) converted.Add(new JsonObject { ["type"] = "text", ["text"] = $"Resource {uri} is empty." });
        var (content, fullPath) = McpOutput.LimitContent(converted, true);
        var cleanContents = new JsonArray();
        foreach (var item in contents.OfType<JsonObject>())
        {
            var clone = (JsonObject)item.DeepClone();
            clone.Remove("_meta");
            cleanContents.Add(clone);
        }
        var details = new JsonObject { ["server"] = server.Entry.Name, ["tool"] = _kind };
        if (fullPath is not null) details["fullOutputPath"] = fullPath;
        return new ToolResult
        {
            Content = content,
            Details = details,
            StructuredContent = new JsonObject { ["server"] = server.Entry.Name, ["uri"] = uri, ["contents"] = cleanContents },
        };
    }

    private static async Task<ToolResult> JsonResultAsync(string tool, string server, JsonObject payload)
    {
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = PiJson.Stringify(payload) });
        var (limited, fullPath) = McpOutput.LimitContent(content, true);
        var details = new JsonObject { ["server"] = server, ["tool"] = tool };
        if (fullPath is not null) details["fullOutputPath"] = fullPath;
        await Task.CompletedTask;
        return new ToolResult { Content = limited, Details = details, StructuredContent = (JsonObject)payload.DeepClone() };
    }
}
