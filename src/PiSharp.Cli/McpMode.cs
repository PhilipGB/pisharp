using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Mcp;
using PiSharp.Core.Paths;

namespace PiSharp.Cli;

public static class McpMode
{
    private const string HelpHint = "Use \"pi mcp --help\" for usage.";
    private const string HelpText = """
Usage:
  pi mcp add <server> [options] -- <command> [args...]
  pi mcp add <server> [options] --url <url>
  pi mcp remove <server> [-l]
  pi mcp list [--json]
  pi mcp login <server> [-l] [--timeout <seconds>]
  pi mcp logout <server> [-l]

Configure and check MCP servers and sign in to OAuth servers without starting a session.
Reads ~/.pi/agent/mcp.json and, in trusted projects, .pi/mcp.json.

Commands:
  add <server>            Add or replace a server in mcp.json
  remove <server>         Remove a server from mcp.json
  list                    Show state, tools, and errors (exits 1 on failure)
  login <server>          Sign in through the browser
  logout <server>         Delete the stored OAuth credentials

Options for add, remove, login, and logout:
  -l, --local             Use .pi/mcp.json in the current project instead of the global file

Options for add:
  --url <url>             Streamable HTTP server URL (instead of a command)
  --env <KEY=VALUE>       Environment variable for a stdio server (repeatable)
  --cwd <dir>             Working directory for a stdio server
  --header <KEY=VALUE>    HTTP header (repeatable)
  --bearer-token-env-var <NAME>
                          Send "Authorization: Bearer ${NAME}"
  --oauth-client-id <id>  Pre-registered OAuth client id
  --oauth-client-secret <secret>
                          OAuth client secret (may be ${NAME} or !command)
  --oauth-callback-port <port>
                          Fixed OAuth callback port
  --oauth-client-name <name>
                          Client name sent when registering with the OAuth server
  --oauth-client-registration <mode>
                          auto (default), cimd, or dcr
  --exposure <mode>       codemode (default), deferred, direct, or hidden
  --description <text>    What the server offers, shown in the system prompt

Other options:
  --json                  Print the list as JSON
  --timeout <seconds>     Time limit for the whole sign-in (default: 300)
""";

    private sealed class ParsedOptions
    {
        public List<string> Positional { get; } = new();
        public Dictionary<string, object> Values { get; } = new();
        public Dictionary<string, List<string>> Lists { get; } = new();
    }

    private static ParsedOptions? ParseOptions(string[] args, Dictionary<string, string> known, Action<string> error, int maxPositionals = int.MaxValue)
    {
        var result = new ParsedOptions();
        for (var index = 0; index < args.Length; index++)
        {
            var typed = args[index];
            var arg = typed == "-l" ? "--local" : typed;
            if (arg == "--" || result.Positional.Count >= maxPositionals)
            {
                foreach (var rest in args.Skip(arg == "--" ? index + 1 : index)) result.Positional.Add(rest);
                break;
            }
            if (!arg.StartsWith("--"))
            {
                result.Positional.Add(arg);
                continue;
            }
            var name = arg[2..];
            if (!known.TryGetValue(name, out var kind))
            {
                error($"Unknown option {typed}.\n{HelpHint}");
                return null;
            }
            if (kind == "flag")
            {
                result.Values[name] = true;
                continue;
            }
            var value = ++index < args.Length ? args[index] : null;
            if (value is null)
            {
                error($"{arg} needs a value.");
                return null;
            }
            if (kind == "list")
            {
                if (!result.Lists.TryGetValue(name, out var list)) result.Lists[name] = list = new List<string>();
                list.Add(value);
            }
            else result.Values[name] = value;
        }
        return result;
    }

    private static string? Value(ParsedOptions p, string name) =>
        p.Values.TryGetValue(name, out var v) && v is string s ? s : null;

    private static bool Has(ParsedOptions p, string name) => p.Values.ContainsKey(name) || p.Lists.ContainsKey(name);

    private static Dictionary<string, string>? ParsePairs(string option, List<string>? pairs, Action<string> error)
    {
        if (pairs is null) return new Dictionary<string, string>();
        var record = new Dictionary<string, string>();
        foreach (var pair in pairs)
        {
            var sep = pair.IndexOf('=');
            if (sep <= 0)
            {
                error($"--{option} expects KEY=VALUE, got \"{pair}\".");
                return null;
            }
            record[pair[..sep]] = pair[(sep + 1)..];
        }
        return record;
    }

    private static int EditDistance(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            previous = current;
        }
        return previous[b.Length];
    }

    private static string ErrorMessage(Exception ex) => ex.Message;

    public static async Task<int> RunAsync(string[] args, string cwd, string agentDir)
    {
        void Log(string line) => Console.Out.WriteLine(line);
        void Error(string line) => Console.Error.WriteLine(line);
        if (args.Length == 0 || args[0] is "help" || args.Contains("--help") || args.Contains("-h"))
        {
            Log(HelpText);
            return 0;
        }
        var command = args[0];
        var rest = args.Skip(1).ToArray();
        var projectConfig = Path.Combine(PiPaths.ResolvePath(cwd), ".pi", "mcp.json");
        if (command is "add" or "remove")
            return command == "add" ? Add(rest, projectConfig, cwd, agentDir, Log, Error) : Remove(rest, projectConfig, cwd, agentDir, Log, Error);
        var projectTrusted = new ProjectTrustStore(agentDir).Get(cwd) == true;
        var loaded = McpConfig.Load(agentDir, cwd, projectTrusted);
        var untrustedNote = !projectTrusted && File.Exists(projectConfig)
            ? $"{projectConfig} is ignored because the project is not trusted. Start pi in the project to trust it."
            : null;
        switch (command)
        {
            case "list":
            {
                var parsed = ParseOptions(rest, new() { ["json"] = "flag" }, Error);
                if (parsed is null) return 1;
                if (parsed.Positional.Count > 0)
                {
                    Error($"Usage: pi mcp list [--json]\n{HelpHint}");
                    return 1;
                }
                return await ListAsync(loaded, untrustedNote, parsed.Values.ContainsKey("json"), cwd, agentDir, Log);
            }
            case "login":
            case "logout":
            {
                var known = command == "login"
                    ? new Dictionary<string, string> { ["local"] = "flag", ["timeout"] = "value" }
                    : new Dictionary<string, string> { ["local"] = "flag" };
                var parsed = ParseOptions(rest, known, Error);
                if (parsed is null) return 1;
                var name = parsed.Positional.FirstOrDefault();
                if (name is null || parsed.Positional.Count > 1)
                {
                    Error($"Usage: pi mcp {command} <server> [-l]\n{HelpHint}");
                    return 1;
                }
                var entry = loaded.Servers.FirstOrDefault(s => s.Name == name);
                if (entry is null)
                {
                    var names = loaded.Servers.Select(s => s.Name).ToList();
                    var suggestion = names.FirstOrDefault(c => EditDistance(c, name) <= 2);
                    Error($"No MCP server named \"{name}\"." +
                        (suggestion is not null ? $" Did you mean \"{suggestion}\"?" : "") +
                        (untrustedNote is not null ? $" {untrustedNote}" : "") +
                        $" Configured: {(names.Count > 0 ? string.Join(", ", names) : "none")}.");
                    return 1;
                }
                if (parsed.Values.ContainsKey("local") && entry.Scope != "project")
                {
                    Error($"MCP server \"{name}\" is defined in {entry.Source}, not in the project; omit --local.");
                    return 1;
                }
                var authProvider = entry.Config["url"] is not null ? PiJson.Str(PiJson.Obj(entry.Config, "auth"), "provider") : null;
                if (authProvider is not null)
                {
                    Error($"MCP server \"{name}\" uses the credentials of provider \"{authProvider}\". Run \"pi auth {command} {authProvider}\".");
                    return 1;
                }
                var usesOAuth = entry.Config["url"] is not null && entry.Config["auth"] is null &&
                    !(PiJson.Obj(entry.Config, "headers")?.Any(kv => kv.Key.Equals("authorization", StringComparison.OrdinalIgnoreCase)) ?? false);
                if (!usesOAuth)
                {
                    Error($"MCP server \"{name}\" does not use OAuth. Only HTTP servers without an Authorization header do.");
                    return 1;
                }
                if (command == "logout")
                {
                    var removed = RemoveMcpCredential(agentDir, name, PiJson.Str(entry.Config, "url")!);
                    Log(removed ? $"Signed out of MCP server \"{name}\"." : $"No stored credentials for MCP server \"{name}\".");
                    return 0;
                }
                double timeoutSeconds = 300;
                if (parsed.Values.TryGetValue("timeout", out var tv) &&
                    (!double.TryParse(tv as string, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out timeoutSeconds) || !double.IsFinite(timeoutSeconds) || timeoutSeconds <= 0))
                {
                    Error("--timeout must be a positive number of seconds.");
                    return 1;
                }
                return await LoginAsync(entry, loaded, cwd, agentDir, timeoutSeconds, Log, Error);
            }
            default:
                Error($"Unknown mcp command \"{command}\".\n{HelpHint}");
                return 1;
        }
    }

    private static bool RemoveMcpCredential(string agentDir, string name, string url)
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
            File.WriteAllText(path, PiJson.Stringify(root, indented: true) + "\n", new System.Text.UTF8Encoding(false));
            return true;
        }
        catch { return false; }
    }

    private static McpOAuthSettings OAuthSettingsFor(McpServerEntry entry)
    {
        var oauth = PiJson.Obj(entry.Config, "oauth");
        return new McpOAuthSettings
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

    private static McpRuntime RuntimeForEntry(McpServerEntry entry, string agentDir, string cwd)
    {
        var rt = McpRuntime.Load(agentDir, cwd, false);
        rt.Config.Servers.Clear();
        rt.Config.Servers.Add(entry);
        return rt;
    }

    private static async Task<int> LoginAsync(McpServerEntry entry, LoadedMcpConfig loaded, string cwd, string agentDir, double timeoutSeconds, Action<string> log, Action<string> error)
    {
        var name = entry.Name;
        var url = PiJson.Str(entry.Config, "url")!;
        await using (var runtime = RuntimeForEntry(entry, agentDir, cwd))
        {
            await runtime.ConnectAllAsync(CancellationToken.None);
            var conn = runtime.Connections.FirstOrDefault();
            if (conn is { State: "connected" })
            {
                log($"Already signed in to MCP server \"{name}\" ({conn.Tools.Count} tools).");
                return 0;
            }
            if (conn is not { State: "needs-auth" })
            {
                error($"MCP server \"{name}\" failed to connect: {conn?.Error ?? "unknown error"}");
                return 1;
            }
        }
        var timeoutMs = (int)Math.Min(int.MaxValue, Math.Max(1, Math.Round(timeoutSeconds * 1000)));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
        var store = new McpOAuthStore(agentDir, name, url);
        var settings = OAuthSettingsFor(entry);
        bool authorized;
        try
        {
            authorized = await McpOAuthFlow.RefreshStoredTokensAsync(store, url, settings, null, cts.Token);
        }
        catch (OperationCanceledException)
        {
            error($"Sign-in to MCP server \"{name}\" was cancelled or not completed within {Math.Round(timeoutMs / 1000.0)} seconds.");
            return 1;
        }
        catch (Exception ex)
        {
            error($"Sign-in to MCP server \"{name}\" failed: {ex.Message}");
            return 1;
        }
        if (!authorized)
        {
            error($"Sign-in to MCP server \"{name}\" failed: OAuth sign-in is not available in this build");
            return 1;
        }
        await using (var runtime = RuntimeForEntry(entry, agentDir, cwd))
        {
            await runtime.ConnectAllAsync(CancellationToken.None);
            var conn = runtime.Connections.FirstOrDefault();
            if (conn is { State: "connected" })
            {
                log($"Signed in to MCP server \"{name}\" ({conn.Tools.Count} tools).");
                return 0;
            }
            error($"Signed in, but {conn?.Error ?? "MCP server failed to connect"}");
            return 1;
        }
    }

    private static int Add(string[] args, string projectConfig, string cwd, string agentDir, Action<string> log, Action<string> error)
    {
        var usage = $"Usage: pi mcp add <server> [options] (--url <url> | -- <command> [args...])\n{HelpHint}";
        var known = new Dictionary<string, string>
        {
            ["local"] = "flag", ["url"] = "value", ["env"] = "list", ["cwd"] = "value", ["header"] = "list",
            ["bearer-token-env-var"] = "value", ["oauth-client-id"] = "value", ["oauth-client-secret"] = "value",
            ["oauth-callback-port"] = "value", ["oauth-client-name"] = "value", ["oauth-client-registration"] = "value",
            ["exposure"] = "value", ["description"] = "value",
        };
        var parsed = ParseOptions(args, known, error, 2);
        if (parsed is null) return 1;
        var name = parsed.Positional.FirstOrDefault();
        var command = parsed.Positional.Skip(1).ToList();
        var url = Value(parsed, "url");
        if (name is null || (url is null) == (command.Count == 0))
        {
            error(usage);
            return 1;
        }
        var exposure = Value(parsed, "exposure");
        var httpOnly = new[] { "header", "bearer-token-env-var", "oauth-client-id", "oauth-client-secret", "oauth-callback-port", "oauth-client-name", "oauth-client-registration" };
        var stdioOnly = new[] { "env", "cwd" };
        var misplaced = (url is null ? httpOnly : stdioOnly).FirstOrDefault(opt => Has(parsed, opt));
        if (misplaced is not null)
        {
            error($"--{misplaced} only applies to {(url is null ? "HTTP servers (--url)" : "stdio servers")}.");
            return 1;
        }
        JsonObject config;
        if (url is not null)
        {
            parsed.Lists.TryGetValue("header", out var headerList);
            var headers = ParsePairs("header", headerList, error);
            if (headers is null) return 1;
            var bearer = Value(parsed, "bearer-token-env-var");
            if (bearer is not null) headers["Authorization"] = $"Bearer ${{{bearer}}}";
            var oauth = new JsonObject();
            if (Value(parsed, "oauth-client-id") is { } cid) oauth["clientId"] = cid;
            if (Value(parsed, "oauth-client-secret") is { } cs) oauth["clientSecret"] = cs;
            if (Value(parsed, "oauth-callback-port") is { } port)
            {
                if (!double.TryParse(port, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pnum)) oauth["callbackPort"] = null;
                else oauth["callbackPort"] = pnum;
            }
            if (Value(parsed, "oauth-client-name") is { } cn) oauth["clientName"] = cn;
            if (Value(parsed, "oauth-client-registration") is { } cr) oauth["clientRegistration"] = cr;
            config = new JsonObject { ["url"] = url };
            if (headers.Count > 0)
            {
                var ho = new JsonObject();
                foreach (var (k, v) in headers) ho[k] = v;
                config["headers"] = ho;
            }
            if (oauth.Count > 0) config["oauth"] = oauth;
        }
        else
        {
            parsed.Lists.TryGetValue("env", out var envList);
            var env = ParsePairs("env", envList, error);
            if (env is null) return 1;
            config = new JsonObject { ["command"] = command[0] };
            if (command.Count > 1) config["args"] = new JsonArray(command.Skip(1).Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
            if (env.Count > 0)
            {
                var eo = new JsonObject();
                foreach (var (k, v) in env) eo[k] = v;
                config["env"] = eo;
            }
            if (Value(parsed, "cwd") is { } wd) config["cwd"] = wd;
        }
        if (exposure is not null) config["exposure"] = exposure;
        if (Value(parsed, "description") is { } description) config["description"] = description;
        var validated = McpConfig.ValidateServerConfig(name, config, out var validationError);
        if (validated is null)
        {
            error(validationError);
            return 1;
        }
        var project = parsed.Values.ContainsKey("local");
        var path = project ? projectConfig : Path.Combine(PiPaths.ResolvePath(agentDir), "mcp.json");
        var scope = project ? "project" : "global";
        bool replaced;
        try { replaced = McpConfig.AddServerConfig(path, name, validated); }
        catch (Exception ex)
        {
            error($"Could not update {path}: {ErrorMessage(ex)}");
            return 1;
        }
        log($"{(replaced ? "Replaced" : "Added")} {scope} MCP server \"{name}\" in {path}.");
        if (project && new ProjectTrustStore(agentDir).Get(cwd) != true)
            log($"The project is not trusted, so {path} is ignored until you start pi in the project and trust it.");
        var mayNeedSignIn = validated["url"] is not null &&
            !(PiJson.Obj(validated, "headers")?.Any(kv => kv.Key.Equals("authorization", StringComparison.OrdinalIgnoreCase)) ?? false);
        log($"Check it with: pi mcp list{(mayNeedSignIn ? $". If it requires sign-in: pi mcp login {name}" : "")}");
        return 0;
    }

    private static int Remove(string[] args, string projectConfig, string cwd, string agentDir, Action<string> log, Action<string> error)
    {
        var parsed = ParseOptions(args, new() { ["local"] = "flag" }, error);
        if (parsed is null) return 1;
        var name = parsed.Positional.FirstOrDefault();
        if (name is null || parsed.Positional.Count > 1)
        {
            error($"Usage: pi mcp remove <server> [-l]\n{HelpHint}");
            return 1;
        }
        var project = parsed.Values.ContainsKey("local");
        var path = project ? projectConfig : Path.Combine(PiPaths.ResolvePath(agentDir), "mcp.json");
        var scope = project ? "project" : "global";
        bool removed;
        try { removed = McpConfig.RemoveServerConfig(path, name); }
        catch (Exception ex)
        {
            error($"Could not update {path}: {ErrorMessage(ex)}");
            return 1;
        }
        if (removed)
        {
            log($"Removed {scope} MCP server \"{name}\" from {path}.");
            return 0;
        }
        var other = McpConfig.Load(agentDir, cwd, true).Servers.FirstOrDefault(s => s.Name == name && s.Scope != scope);
        error($"No {scope} MCP server named \"{name}\" in {path}." +
            (other is not null ? $" It is defined in {other.Source}{(other.Scope == "project" ? "; use --local" : "; omit --local")}." : ""));
        return 1;
    }

    private static async Task<int> ListAsync(LoadedMcpConfig loaded, string? untrustedNote, bool json, string cwd, string agentDir, Action<string> log)
    {
        await using var runtime = McpRuntimeForLoaded(loaded, agentDir, cwd);
        await runtime.ConnectAllAsync(CancellationToken.None);
        var reports = new JsonArray();
        var failed = loaded.Errors.Count > 0;
        var textLines = new List<string>();
        foreach (var conn in runtime.Connections)
        {
            var entry = conn.Entry;
            var enabled = !(entry.Config["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var eb) && !eb);
            var exposure = PiJson.Str(entry.Config, "exposure") ?? "codemode";
            var authProvider = runtime.AuthProviderOf(conn);
            var state = !enabled ? "disabled" : conn.State == "connecting" ? "failed" : conn.State;
            var tools = enabled && conn.State == "connected" ? conn.Tools.Select(t => t.Name).ToList() : new List<string>();
            var toolExposure = new JsonObject();
            if (enabled && conn.State == "connected")
            {
                foreach (var tool in conn.Tools)
                {
                    var exp = McpConfig.GetExposure(entry.Config, tool.Name);
                    if (exp != exposure) toolExposure[tool.Name] = exp;
                }
            }
            if (enabled && state != "connected") failed = true;
            var report = new JsonObject
            {
                ["name"] = entry.Name,
                ["scope"] = entry.Scope ?? "global",
                ["source"] = entry.Source,
            };
            if (entry.Override is not null) report["override"] = entry.Override;
            report["enabled"] = enabled;
            report["exposure"] = exposure;
            report["transport"] = runtime.DescribeTransport(conn);
            if (authProvider is not null) report["authProvider"] = authProvider;
            report["state"] = state;
            report["tools"] = new JsonArray(tools.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray());
            if (toolExposure.Count > 0) report["toolExposure"] = toolExposure;
            if (enabled && conn.HasResources) report["resources"] = true;
            if (enabled && state != "connected" && conn.Error is not null) report["error"] = conn.Error;
            reports.Add(report);

            var stateText = state == "connected" ? $"connected, {tools.Count} tool{(tools.Count == 1 ? "" : "s")}"
                : state == "needs-auth" ? "needs sign-in" : state;
            textLines.Add($"{entry.Name}: {stateText} ({exposure}, {entry.Scope ?? "global"})");
            textLines.Add($"  {runtime.DescribeTransport(conn)}");
            if (entry.Override is not null) textLines.Add($"  project override: {entry.Override}");
            if (state == "needs-auth")
                textLines.Add(authProvider is not null ? $"  sign in with: /login {authProvider} in pi" : $"  sign in with: pi mcp login {entry.Name}");
            if (tools.Count > 0)
            {
                var toolText = tools.Select(t => toolExposure[t] is JsonValue expv && expv.TryGetValue<string>(out var exps) ? $"{t} [{exps}]" : t);
                textLines.Add($"  tools: {string.Join(", ", toolText)}");
            }
            if (enabled && conn.HasResources) textLines.Add("  offers resources");
            if (enabled && state != "connected" && conn.Error is not null)
                foreach (var line in conn.Error.Split('\n')) textLines.Add($"  {line}");
        }
        if (json)
        {
            var output = new JsonObject
            {
                ["servers"] = reports,
                ["errors"] = new JsonArray(loaded.Errors.Select(e => (JsonNode?)JsonValue.Create(e)).ToArray()),
            };
            if (untrustedNote is not null) output["note"] = untrustedNote;
            log(PiJson.Stringify(output, indented: true));
            return failed ? 1 : 0;
        }
        if (reports.Count == 0 && loaded.Errors.Count == 0)
            log($"No MCP servers configured. Add them to {Path.Combine(PiPaths.ResolvePath(agentDir), "mcp.json")} or .pi/mcp.json.");
        foreach (var line in textLines) log(line);
        foreach (var configError in loaded.Errors) log($"config error: {configError}");
        if (untrustedNote is not null) log(untrustedNote);
        return failed ? 1 : 0;
    }

    private static McpRuntime McpRuntimeForLoaded(LoadedMcpConfig loaded, string agentDir, string cwd)
    {
        // Build a runtime around an already-loaded config (avoids reading it twice).
        var rt = McpRuntime.Load(agentDir, cwd, false);
        rt.Config.Servers.Clear();
        rt.Config.Servers.AddRange(loaded.Servers);
        rt.Config.Errors.AddRange(loaded.Errors);
        rt.Config.AutoEnableCodemode = loaded.AutoEnableCodemode;
        return rt;
    }
}
