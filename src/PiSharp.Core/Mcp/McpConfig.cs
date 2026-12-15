using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;

namespace PiSharp.Core.Mcp;

public sealed class McpServerEntry
{
    public required string Name { get; init; }
    public required JsonObject Config { get; init; }
    public required string Source { get; init; }
    public string? Scope { get; init; }
    public string? Override { get; init; }
}

public sealed class LoadedMcpConfig
{
    public List<McpServerEntry> Servers { get; } = new();
    public bool? AutoEnableCodemode { get; set; }
    public List<string> Errors { get; } = new();
    public string? ProjectConfig { get; init; }
}

public static class McpNames
{
    private const int MaxToolNameLength = 64;

    public static string Namespace(string server) => "mcp__" + server.Replace('-', '_');

    public static string ToolName(string server, string tool, Func<string, bool>? isTaken = null)
    {
        var name = Regex.Replace($"mcp__{server}__{tool}", "[^A-Za-z0-9_]", "_");
        if (name.Length <= MaxToolNameLength && (isTaken is null || !isTaken(name))) return name;
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{server}\0{tool}"));
        var hash = Convert.ToHexString(hashBytes).ToLowerInvariant()[..8];
        return $"{name[..(MaxToolNameLength - hash.Length - 1)]}_{hash}";
    }
}

public static class McpConfig
{
    private static readonly Regex ServerNameRe = new("^[A-Za-z0-9_-]+$", RegexOptions.Compiled);
    private static readonly Regex IndentRe = new(@"^([ \t]+)\S", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly string[] OverrideKeys = ["enabled", "exposure", "toolExposure"];

    public static bool IsOverride(JsonObject entry) =>
        !entry.ContainsKey("command") && !entry.ContainsKey("url") && !entry.ContainsKey("type");

    public static string GetExposure(JsonObject config, string toolName)
    {
        if (PiJson.Obj(config, "toolExposure") is { } te)
        {
            if (PiJson.Str(te, toolName) is { } exact) return exact;
            foreach (var (pattern, node) in te)
            {
                if (!pattern.Contains('*') || node is not JsonValue v || !v.TryGetValue<string>(out var exp)) continue;
                var regex = "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$";
                if (Regex.IsMatch(toolName, regex)) return exp;
            }
        }
        return PiJson.Str(config, "exposure") ?? "codemode";
    }

    public static JsonObject? ValidateServerConfig(string name, JsonNode? raw, out string error)
    {
        error = "";
        if (!ServerNameRe.IsMatch(name))
        {
            error = $"invalid server name \"{name}\" (use letters, digits, \"_\" and \"-\")";
            return null;
        }
        if (raw is not JsonObject obj)
        {
            error = $"server \"{name}\" must be an object";
            return null;
        }
        var config = (JsonObject)obj.DeepClone();
        if (config["exposure"] is JsonValue ev && ev.TryGetValue<string>(out var exposure) && exposure == "codemode-deferred")
            config["exposure"] = "codemode";
        if (config["toolExposure"] is JsonObject teNode)
        {
            foreach (var (k, v) in teNode.ToList())
                if (v is JsonValue tv && tv.TryGetValue<string>(out var texp) && texp == "codemode-deferred")
                    teNode[k] = "codemode";
        }
        string? err = ValidateBaseFields(config);
        if (err is not null) { error = $"server \"{name}\": {err}"; return null; }
        var type = PiJson.Str(config, "type");
        var url = PiJson.Str(config, "url");
        var command = PiJson.Str(config, "command");
        if (type == "sse")
        {
            error = $"server \"{name}\": legacy SSE transport is not supported; use the streamable HTTP URL";
            return null;
        }
        if (url is not null && (type is null or "http" or "streamable-http"))
        {
            var e = ValidateHttpFields(config, url);
            if (e is not null) { error = $"server \"{name}\": {e}"; return null; }
            var expErr = ValidateExposures(config, name);
            if (expErr is not null) { error = $"server \"{name}\": {expErr}"; return null; }
            var authErr = ValidateAuth(config);
            if (authErr is not null) { error = $"server \"{name}\": {authErr}"; return null; }
            return config;
        }
        if (command is not null && (type is null or "stdio"))
        {
            var e = ValidateStdioFields(config);
            if (e is not null) { error = $"server \"{name}\": {e}"; return null; }
            var expErr = ValidateExposures(config, name);
            if (expErr is not null) { error = $"server \"{name}\": {expErr}"; return null; }
            return config;
        }
        error = $"server \"{name}\" needs either \"command\" (stdio) or \"url\" (streamable HTTP)";
        return null;
    }

    private static string? ValidateBaseFields(JsonObject e)
    {
        if (e.ContainsKey("enabled") && e["enabled"] is not null && PiJson.Bool(e, "enabled") is null) return "enabled must be a boolean";
        if (e["protocol"] is JsonValue pv && pv.TryGetValue<string>(out var proto) && proto is not ("auto" or "2026-07-28"))
            return "protocol must be \"auto\" or \"2026-07-28\"";
        if (e["protocol"] is not null && e["protocol"] is not JsonValue) return "protocol must be \"auto\" or \"2026-07-28\"";
        if (e.ContainsKey("description") && e["description"] is not null && e["description"] is not JsonValue dv) return "description must be a string";
        if (e.ContainsKey("description") && e["description"] is JsonValue dv2 && !dv2.TryGetValue<string>(out _)) return "description must be a string";
        if (e["timeout"] is { } tn)
        {
            var d = PiJson.ToDouble(tn);
            if (d is null || !(d > 0)) return "timeout must be a positive number of seconds";
        }
        return null;
    }

    private static bool IsStringMap(JsonNode? node) =>
        node is JsonObject o && o.All(kv => kv.Value is JsonValue v && v.TryGetValue<string>(out _));

    private static string? ValidateHttpFields(JsonObject entry, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            return "url must be an http or https URL";
        if (entry.ContainsKey("headers") && entry["headers"] is not null && !IsStringMap(entry["headers"])) return "headers must map names to strings";
        return ValidateOAuth(entry["oauth"]);
    }

    private static string? ValidateStdioFields(JsonObject entry)
    {
        if (entry.ContainsKey("args") && entry["args"] is not null)
        {
            if (entry["args"] is not JsonArray arr || arr.Any(a => a is not JsonValue v || !v.TryGetValue<string>(out _)))
                return "args must be an array of strings";
        }
        if (entry.ContainsKey("env") && entry["env"] is not null && !IsStringMap(entry["env"])) return "env must map names to strings";
        if (entry.ContainsKey("cwd") && entry["cwd"] is not null && (entry["cwd"] is not JsonValue cv || !cv.TryGetValue<string>(out _)))
            return "cwd must be a string";
        return null;
    }

    private static readonly HashSet<string> LoopbackHosts = ["localhost", "127.0.0.1", "[::1]"];

    private static bool IsLoopbackRedirect(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != "http") return false;
        var host = uri.Host;
        if (uri.HostNameType == UriHostNameType.IPv6) host = $"[{host}]";
        return LoopbackHosts.Contains(host) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);
    }

    private static string? ValidateOAuth(JsonNode? node)
    {
        if (node is null) return null;
        if (node is not JsonObject o) return "oauth must be an object";
        if (o["clientId"] is JsonValue cid && !cid.TryGetValue<string>(out _)) return "oauth.clientId must be a string";
        if (o["clientSecret"] is JsonValue cs && !cs.TryGetValue<string>(out _)) return "oauth.clientSecret must be a string";
        if (o["callbackPort"] is { } portNode)
        {
            var port = PiJson.Long(o, "callbackPort");
            if (port is null || port < 1 || port > 65535) return "oauth.callbackPort must be a port number";
        }
        if (o["callbackUrl"] is { } cbNode)
        {
            var cb = PiJson.Str(o, "callbackUrl");
            if (cb is null || !IsLoopbackRedirect(cb))
                return "oauth.callbackUrl must be an http URI on localhost, 127.0.0.1, or [::1] without query or fragment";
            if (Uri.TryCreate(cb, UriKind.Absolute, out var cbUri) && !cbUri.IsDefaultPort && o["callbackPort"] is { } pn)
            {
                var port = PiJson.Long(o, "callbackPort");
                if (port is not null && cbUri.Port != port) return "oauth.callbackUrl and oauth.callbackPort name different ports";
            }
        }
        if (o["scope"] is JsonValue sc && !sc.TryGetValue<string>(out _)) return "oauth.scope must be a string";
        if (o["clientName"] is { } cn)
        {
            var name = PiJson.Str(o, "clientName");
            if (name is null || string.IsNullOrWhiteSpace(name)) return "oauth.clientName must be a non-empty string";
        }
        var registration = PiJson.Str(o, "clientRegistration");
        if (o["clientRegistration"] is not null && registration is not ("auto" or "dcr" or "cimd"))
            return "oauth.clientRegistration must be \"auto\", \"dcr\", or \"cimd\"";
        if (registration == "cimd")
        {
            if (o["clientId"] is not null || o["clientName"] is not null)
                return "oauth.clientRegistration \"cimd\" cannot be combined with oauth.clientId or oauth.clientName";
            var cb = PiJson.Str(o, "callbackUrl");
            if (cb is not null)
            {
                var uri = new Uri(cb);
                var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.Host}]" : uri.Host;
                if (host == "[::1]" || uri.AbsolutePath != "/callback")
                    return "oauth.clientRegistration \"cimd\" requires oauth.callbackUrl on localhost or 127.0.0.1 with path /callback";
            }
        }
        if (o["authServerMetadataUrl"] is { } metaNode)
        {
            var meta = PiJson.Str(o, "authServerMetadataUrl");
            if (meta is null || !Uri.TryCreate(meta, UriKind.Absolute, out var mu) ||
                !(mu.Scheme == "https" || (mu.Scheme == "http" && LoopbackHosts.Contains(mu.HostNameType == UriHostNameType.IPv6 ? $"[{mu.Host}]" : mu.Host))))
                return "oauth.authServerMetadataUrl must be an https URL, or http on localhost, 127.0.0.1, or [::1]";
        }
        return null;
    }

    private static string? ValidateExposures(JsonObject config, string name)
    {
        string[] exposures = ["codemode", "deferred", "direct", "hidden"];
        var ex = PiJson.Str(config, "exposure");
        if (config["exposure"] is not null && (ex is null || !exposures.Contains(ex)))
            return "exposure must be one of \"codemode\", \"deferred\", \"direct\", \"hidden\"";
        if (config["toolExposure"] is { } teNode)
        {
            if (teNode is not JsonObject te) return "toolExposure must map tool names to exposures";
            foreach (var (tool, value) in te)
            {
                var exp = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                if (exp is null || !exposures.Contains(exp))
                    return $"toolExposure \"{tool}\" must be one of \"codemode\", \"deferred\", \"direct\", \"hidden\"";
            }
        }
        return null;
    }

    private static string? ValidateAuth(JsonObject config)
    {
        if (config["auth"] is not { } authNode) return null;
        if (authNode is not JsonObject auth || PiJson.Str(auth, "provider") is not { Length: > 0 })
            return "auth.provider must be a provider name";
        var url = PiJson.Str(config, "url")!;
        var uri = new Uri(url);
        var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.Host}]" : uri.Host;
        if (uri.Scheme != "https" && !LoopbackHosts.Contains(host))
            return "auth requires an https URL, or http on localhost, 127.0.0.1, or [::1]";
        return null;
    }

    public static LoadedMcpConfig Load(string agentDir, string cwd, bool projectTrusted)
    {
        var projectPath = projectTrusted ? Path.Combine(PiPaths.ResolvePath(cwd), ".pi", "mcp.json") : null;
        var loaded = new LoadedMcpConfig { ProjectConfig = projectPath };
        var byName = new Dictionary<string, McpServerEntry>();
        var order = new List<string>();
        void ReadFile(string path, string scope)
        {
            if (!File.Exists(path)) return;
            JsonObject parsed;
            try
            {
                var text = ModelConfig.StripBom(File.ReadAllText(path));
                var node = PiJson.Parse(text);
                if (node is not JsonObject o)
                {
                    loaded.Errors.Add($"{path}: expected an object with an \"mcpServers\" object");
                    return;
                }
                if (o.ContainsKey("mcpServers") && o["mcpServers"] is not null && o["mcpServers"] is not JsonObject)
                {
                    loaded.Errors.Add($"{path}: expected an object with an \"mcpServers\" object");
                    return;
                }
                if (o.ContainsKey("autoEnableCodemode"))
                {
                    if (o["autoEnableCodemode"] is JsonValue av && av.TryGetValue<bool>(out var ab)) loaded.AutoEnableCodemode = ab;
                    else loaded.Errors.Add($"{path}: autoEnableCodemode must be a boolean");
                }
                parsed = o;
            }
            catch (Exception ex)
            {
                loaded.Errors.Add($"{path}: {PiJson.DescribeJsonParseError(ModelConfig.StripBom(File.ReadAllText(path)), ex)}");
                return;
            }
            if (parsed["mcpServers"] is not JsonObject servers) return;
            foreach (var (name, value) in servers)
            {
                if (scope == "project" && value is JsonObject ov && IsOverride(ov))
                {
                    if (!byName.TryGetValue(name, out var baseEntry))
                    {
                        loaded.Errors.Add($"{path}: server \"{name}\" needs \"command\" or \"url\", or a global server to override");
                        continue;
                    }
                    var extra = ov.Select(kv => kv.Key).Where(k => !OverrideKeys.Contains(k)).ToList();
                    if (extra.Count > 0)
                    {
                        loaded.Errors.Add($"{path}: server \"{name}\": an override can only set enabled, exposure, toolExposure");
                        continue;
                    }
                    var merged = (JsonObject)baseEntry.Config.DeepClone();
                    foreach (var (k, v) in ov) merged[k] = v?.DeepClone();
                    var valid = ValidateServerConfig(name, merged, out var err);
                    if (valid is null) { loaded.Errors.Add($"{path}: {err}"); continue; }
                    byName[name] = new McpServerEntry { Name = name, Config = valid, Source = baseEntry.Source, Scope = baseEntry.Scope, Override = path };
                    continue;
                }
                var config = ValidateServerConfig(name, value, out var error);
                if (config is null) { loaded.Errors.Add($"{path}: {error}"); continue; }
                var clash = byName.Keys.FirstOrDefault(other => other != name && McpNames.Namespace(other) == McpNames.Namespace(name));
                if (clash is not null) { loaded.Errors.Add($"{path}: server \"{name}\" conflicts with \"{clash}\""); continue; }
                if (scope == "project" && config["url"] is not null && config["auth"] is not null)
                {
                    loaded.Errors.Add($"{path}: server \"{name}\": auth is only allowed in the global mcp.json");
                    continue;
                }
                if (!byName.ContainsKey(name)) order.Add(name);
                byName[name] = new McpServerEntry { Name = name, Config = config, Source = path, Scope = scope };
            }
        }
        ReadFile(Path.Combine(PiPaths.ResolvePath(agentDir), "mcp.json"), "global");
        if (projectPath is not null) ReadFile(projectPath, "project");
        foreach (var name in order)
            if (byName.TryGetValue(name, out var entry)) loaded.Servers.Add(entry);
        return loaded;
    }

    private static string SerializeConfig(JsonObject parsed, string indent)
    {
        var pretty = PiJson.Stringify(parsed, indented: true);
        if (indent == "  ") return pretty + "\n";
        var lines = pretty.Split('\n');
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            var spaces = line.TakeWhile(c => c == ' ').Count();
            var levels = spaces / 2;
            sb.Append(string.Concat(Enumerable.Repeat(indent, levels))).Append(line[spaces..]);
            if (line != lines[^1]) sb.Append('\n');
        }
        return sb + "\n";
    }

    private static void EditServers(string path, Func<JsonObject?, JsonObject, bool> edit)
    {
        string? text = File.Exists(path) ? ModelConfig.StripBom(File.ReadAllText(path)) : null;
        JsonObject parsed;
        JsonObject? servers = null;
        if (text is not null)
        {
            var node = PiJson.Parse(text);
            if (node is not JsonObject o || (o.ContainsKey("mcpServers") && o["mcpServers"] is not null && o["mcpServers"] is not JsonObject))
                throw new InvalidOperationException($"{path}: expected an object with an \"mcpServers\" object");
            parsed = o;
            servers = o["mcpServers"] as JsonObject;
        }
        else parsed = new JsonObject();
        if (!edit(servers, parsed)) return;
        var indentMatch = text is null ? null : IndentRe.Match(text);
        var indent = indentMatch is { Success: true } ? indentMatch.Groups[1].Value : "  ";
        Directory.CreateDirectory(Path.GetDirectoryName(PiPaths.ResolvePath(path))!);
        File.WriteAllText(path, SerializeConfig(parsed, indent), new UTF8Encoding(false));
    }

    public static bool AddServerConfig(string path, string name, JsonObject config)
    {
        var replaced = false;
        EditServers(path, (servers, parsed) =>
        {
            var target = servers as JsonObject ?? new JsonObject();
            replaced = target[name] is not null;
            target[name] = config.DeepClone();
            parsed["mcpServers"] = target;
            return true;
        });
        return replaced;
    }

    public static bool RemoveServerConfig(string path, string name)
    {
        if (!File.Exists(path)) return false;
        var removed = false;
        EditServers(path, (servers, parsed) =>
        {
            if (servers is null || servers[name] is null) return false;
            servers.Remove(name);
            removed = true;
            return true;
        });
        return removed;
    }
}
