using System.Text.Json.Nodes;
using PiSharp.Cli.Cli;
using PiSharp.Core.Auth;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Models;
using PiSharp.Core.Paths;

namespace PiSharp.Cli;

public static class AuthMode
{
    private const string HelpText = """
Usage:
  pi auth login <provider> [--api-key] [--no-browser]
  pi auth logout <provider>
  pi auth print-api-key [--provider <provider>] [--model <model>]
  pi auth print-bearer-token [--provider <provider>] [--model <model>] [--min-expiry <duration>]
  pi auth check [--provider <provider>] [--model <model>] [--json] [--credentials] [--no-refresh]

Log in to and out of model providers, print their credentials for external clients, or check that they are ready.
Credentials are stored in ~/.pi/agent/auth.json.

Commands:
  login <provider>        Sign in with an account in the browser, or save an API key, then exit
  logout <provider>       Remove the stored credentials; environment variables and models.json stay
  print-api-key           Print the resolved API key
  print-bearer-token      Print a resolved OAuth bearer token (refreshes if expired)
  check                   Print ready, not_ready, or invalid; exit with 0, 1, or 2

Options for print-api-key, print-bearer-token, and check (at least one is required):
  --provider <provider>   Resolve credentials for a provider
  --model <model>         Resolve credentials from a model

Options for login:
  --api-key               Save an API key instead of signing in with an account
  --no-browser            Do not open a browser; use another sign-in method, e.g. device code

Other options:
  --min-expiry <duration> Minimum remaining token lifetime for print-bearer-token, e.g. 30m or 1h
  --json                  Print the check result as JSON
  --credentials           Emit the credential from check, or include it in JSON output
  --no-refresh            Do not refresh expired OAuth credentials during check
""";

    private sealed class AuthCommandError(string message) : Exception(message);

    private sealed class ParsedAuthCommand
    {
        public required string Kind { get; init; }
        public required List<string> Args { get; init; }
        public bool Json { get; init; }
        public bool Credentials { get; init; }
        public bool NoRefresh { get; init; }
        public long? MinExpiryMs { get; init; }
    }

    public static Task<int> RunAsync(string[] args) => RunAsyncCore(args);

    private static string CommandName(string kind) => kind switch
    {
        "check" => "auth check",
        "api_key" => "auth print-api-key",
        _ => "auth print-bearer-token",
    };

    private static string CommandUsage(string kind) => kind switch
    {
        "check" => "pi auth check --provider <provider> [--json] [--credentials] [--no-refresh]",
        "api_key" => "pi auth print-api-key --provider <provider> [--model <model>]",
        _ => "pi auth print-bearer-token --provider <provider> [--model <model>] [--min-expiry <duration>]",
    };

    private static bool IsAuthHelp(string[] args) =>
        args.Length == 1 || args[1] == "help" || args.Contains("--help") || args.Contains("-h");

    private static ParsedAuthCommand ParseCommand(string[] args)
    {
        var kind = args.Length > 1 && args[1] == "check" ? "check"
            : args.Length > 1 && args[1] == "print-api-key" ? "api_key"
            : args.Length > 1 && args[1] == "print-bearer-token" ? "bearer_token"
            : throw new AuthCommandError($"Unknown auth command \"{(args.Length > 1 ? args[1] : "")}\". Use \"pi auth login\", \"pi auth logout\", \"pi auth print-api-key\", \"pi auth print-bearer-token\", or \"pi auth check\".");
        var commandArgs = new List<string>();
        var json = false;
        var credentials = false;
        var noRefresh = false;
        long? minExpiryMs = null;
        for (var i = 2; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--min-expiry")
            {
                if (kind != "bearer_token") throw new AuthCommandError("--min-expiry is only supported by print-bearer-token");
                var value = ++i < args.Length ? args[i] : null;
                var m = System.Text.RegularExpressions.Regex.Match(value ?? "", @"^(\d+)(ms|s|m|h)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!m.Success) throw new AuthCommandError("--min-expiry must use a duration such as 30m or 1h");
                var amount = long.Parse(m.Groups[1].Value);
                var unit = m.Groups[2].Value.ToLowerInvariant();
                minExpiryMs = amount * (unit == "ms" ? 1 : unit == "s" ? 1000 : unit == "m" ? 60000 : 3600000);
                continue;
            }
            if (arg is "--json" or "--credentials" or "--no-refresh")
            {
                if (kind != "check") throw new AuthCommandError($"{arg} is only supported by auth check");
                if (arg == "--json") json = true;
                else if (arg == "--credentials") credentials = true;
                else noRefresh = true;
                continue;
            }
            commandArgs.Add(arg);
        }
        return new ParsedAuthCommand { Kind = kind, Args = commandArgs, Json = json, Credentials = credentials, NoRefresh = noRefresh, MinExpiryMs = minExpiryMs };
    }

    private static (string? Provider, string? Model) ValidateAuthArgs(ParsedArgs args, string kind)
    {
        var provider = args.Provider?.Trim();
        if (string.IsNullOrEmpty(provider)) provider = null;
        var model = args.Model?.Trim();
        if (string.IsNullOrEmpty(model)) model = null;
        if (args.UnknownFlags.Count > 0)
            throw new AuthCommandError($"Unknown option --{args.UnknownFlags.Keys.First()} for \"{CommandName(kind)}\".");
        if (args.ApiKey is not null || args.Messages.Count > 0 || args.FileArgs.Count > 0)
            throw new AuthCommandError("Auth commands only accept --provider and --model");
        if (kind == "check")
        {
            if (provider is null && model is null)
                throw new AuthCommandError("Auth checks require --provider <provider> or --model <model>");
            return (provider, model);
        }
        if (provider is null && model is null)
            throw new AuthCommandError("Credential printing requires --provider <provider> or --model <model>");
        return (provider, model);
    }

    private static (string Id, string Name)? FindProvider(ModelRuntime runtime, string providerRef)
    {
        var normalized = providerRef.Trim().ToLowerInvariant();
        if (normalized.Length == 0) return null;
        foreach (var (id, name) in runtime.ProviderInfos())
            if (id.ToLowerInvariant() == normalized || name.ToLowerInvariant() == normalized)
                return (id, name);
        return null;
    }

    private static string? GetAuthCredential(AuthResult? auth)
    {
        if (!string.IsNullOrEmpty(auth?.ApiKey)) return auth.ApiKey;
        if (auth?.Headers is { } headers)
        {
            foreach (var (name, value) in headers)
                if (name.Equals("authorization", StringComparison.OrdinalIgnoreCase))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(value, @"^Bearer\s+(.+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (m.Success) return m.Groups[1].Value;
                }
        }
        return null;
    }

    private static JsonObject BuildCheckResult(string status, string provider, string? reason = null, string? authType = null, string? credentials = null)
    {
        var o = new JsonObject { ["status"] = status, ["provider"] = provider };
        if (reason is not null) o["reason"] = reason;
        if (authType is not null) o["authType"] = authType;
        if (credentials is not null) o["credentials"] = credentials;
        return o;
    }

    private static async Task<int> RunAsyncCore(string[] args)
    {
        if (IsAuthHelp(args))
        {
            Console.Out.Write(HelpText + "\n");
            return 0;
        }
        if (args.Length > 1 && args[1] == "login")
            return await RunLogin(args.Skip(2).Where(a => a != "--offline").ToArray()).ConfigureAwait(false);
        if (args.Length > 1 && args[1] == "logout")
            return RunLogout(args.Skip(2).Where(a => a != "--offline").ToArray());

        ParsedAuthCommand command;
        try { command = ParseCommand(args); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
        var parsed = ArgsParser.Parse(command.Args.ToArray());
        if (parsed.UnknownFlags.Count > 0)
        {
            var option = parsed.UnknownFlags.Keys.First();
            Console.Error.WriteLine($"Unknown option --{option} for \"{CommandName(command.Kind)}\".");
            Console.Error.WriteLine($"Use \"pi --help\" or \"{CommandUsage(command.Kind)}\".");
            return 1;
        }
        var agentDir = PiPaths.GetAgentDir();
        var runtime = ModelRuntime.Create(agentDir);
        try
        {
            if (parsed.Diagnostics.Count > 0)
                throw new AuthCommandError(string.Join("\n", parsed.Diagnostics.Select(d => d.Message)));
            if (command.Kind != "check")
            {
                var printCredential = await ResolveCredentialForPrintAsync(parsed, runtime, command.Kind, command.MinExpiryMs);
                Console.Out.Write(printCredential + "\n");
                return 0;
            }
            var requested = ValidateAuthArgs(parsed, command.Kind);
            string providerId;
            if (requested.Model is not null)
            {
                var resolved = ModelResolver.ResolveCliModel(runtime, requested.Provider, requested.Model, null, false);
                if (resolved.Error is not null || resolved.Model is null)
                    throw new AuthCommandError(resolved.Error ?? $"Unable to resolve model \"{requested.Model}\"");
                providerId = resolved.Model.Provider;
            }
            else providerId = requested.Provider!;
            var match = FindProvider(runtime, providerId);
            if (match is null)
            {
                var notFound = BuildCheckResult("not_ready", providerId, "provider_not_found");
                return EmitCheck(notFound, command.Json, null);
            }
            if (runtime.ModelsError is not null || runtime.AuthJsonError is not null)
            {
                var invalid = BuildCheckResult("invalid", match.Value.Id, "invalid_state");
                return EmitCheck(invalid, command.Json, null);
            }
            var storedCredential = runtime.GetStoredCredential(match.Value.Id);
            var storedType = storedCredential is null ? null : PiJson.Str(storedCredential, "type");
            // checkAuth: stored OAuth credentials always count as configured without refreshing; other auth
            // resolves through the normal credential chain.
            if (storedType != "oauth" && runtime.GetAuthForProvider(match.Value.Id) is null)
            {
                var notReady = BuildCheckResult("not_ready", match.Value.Id, "credentials_not_configured");
                return EmitCheck(notReady, command.Json, null);
            }
            var authType = storedType ?? runtime.GetAuthForProvider(match.Value.Id)?.Type ?? "api_key";
            AuthResult? resolvedAuth = runtime.GetAuthForProvider(match.Value.Id);
            if (!command.NoRefresh && storedType == "oauth")
            {
                AuthResult? refreshed;
                try { refreshed = await runtime.GetAuthForProviderAsync(match.Value.Id); }
                catch
                {
                    var invalid = BuildCheckResult("invalid", match.Value.Id, "invalid_state");
                    return EmitCheck(invalid, command.Json, null);
                }
                if (refreshed is null)
                {
                    var notReady = BuildCheckResult("not_ready", match.Value.Id, "credentials_not_configured");
                    return EmitCheck(notReady, command.Json, null);
                }
                resolvedAuth = refreshed;
            }
            var ready = BuildCheckResult("ready", match.Value.Id, null, authType);
            string? credential = null;
            if (command.Credentials)
            {
                if (command.NoRefresh && storedType == "oauth" && storedCredential is not null)
                    credential = PiJson.Str(storedCredential, "access");
                else
                    credential = GetAuthCredential(resolvedAuth);
                if (credential is null)
                {
                    var notReady = BuildCheckResult("not_ready", match.Value.Id, "credential_not_available");
                    return EmitCheck(notReady, command.Json, null);
                }
            }
            return EmitCheck(ready, command.Json, credential);
        }
        catch (AuthCommandError ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return command.Kind == "check" ? 2 : 1;
        }
        catch (Exception)
        {
            if (command.Kind == "check")
            {
                var requested = parsed.Provider ?? parsed.Model ?? "";
                var invalid = BuildCheckResult("invalid", requested, "invalid_state");
                return EmitCheck(invalid, command.Json, null);
            }
            Console.Error.WriteLine("Error: Failed to resolve credential");
            return 1;
        }
    }

    private static int EmitCheck(JsonObject result, bool json, string? credential)
    {
        var status = PiJson.Str(result, "status") ?? "";
        if (json)
        {
            if (credential is not null) result["credentials"] = credential;
            Console.Out.Write(PiJson.Stringify(result) + "\n");
        }
        else
        {
            Console.Out.Write((credential ?? status) + "\n");
        }
        return status == "ready" ? 0 : status == "not_ready" ? 1 : 2;
    }

    private static async Task<string> ResolveCredentialForPrintAsync(ParsedArgs parsed, ModelRuntime runtime, string kind, long? minExpiryMs)
    {
        var (cliProvider, cliModel) = ValidateAuthArgs(parsed, kind);
        var credentialTypes = runtime.ListCredentials().ToDictionary(x => x.ProviderId, x => x.Type, StringComparer.Ordinal);
        var providers = new List<(string Id, ModelInfo? Model)>();
        if (cliProvider is not null)
        {
            var match = FindProvider(runtime, cliProvider);
            if (match is null)
                throw new AuthCommandError($"Unknown provider \"{cliProvider}\". Use --list-models to see available providers.");
            if (cliModel is not null)
            {
                var resolved = ModelResolver.ResolveCliModel(runtime, match.Value.Id, cliModel, null, false);
                if (resolved.Error is not null || resolved.Model is null)
                    throw new AuthCommandError(resolved.Error ?? "Unable to resolve the requested provider/model");
                providers.Add((match.Value.Id, resolved.Model));
            }
            else providers.Add((match.Value.Id, null));
        }
        else
        {
            foreach (var (id, _) in runtime.ProviderInfos())
            {
                if (!credentialTypes.ContainsKey(id) && !runtime.HasConfiguredAuth(id)) continue;
                var resolved = ModelResolver.ResolveCliModel(runtime, id, cliModel!, null, false);
                if (resolved.Model is not null) providers.Add((id, resolved.Model));
            }
            if (providers.Count == 0)
                throw new AuthCommandError($"Model \"{cliModel}\" not found. Use --list-models to see available models.");
        }
        var credentials = new List<(string ProviderId, string Value)>();
        foreach (var provider in providers)
        {
            credentialTypes.TryGetValue(provider.Id, out var type);
            if (kind == "api_key" && type == "oauth") continue;
            if (kind == "bearer_token" && type != "oauth") continue;
            var auth = kind == "bearer_token"
                ? await runtime.GetAuthForProviderAsync(provider.Id, minExpiryMs ?? 30 * 60_000L)
                : runtime.GetAuthForProvider(provider.Id);
            var value = GetAuthCredential(auth);
            if (!string.IsNullOrEmpty(value)) credentials.Add((provider.Id, value));
        }
        if (credentials.Count == 1) return credentials[0].Value;
        if (credentials.Count == 0)
        {
            var providerId = providers.Count > 0 ? providers[0].Id : null;
            credentialTypes.TryGetValue(providerId ?? "", out var type);
            if (cliProvider is not null && kind == "api_key" && type == "oauth")
                throw new AuthCommandError($"Provider \"{providerId}\" is configured with OAuth, not an API key");
            if (cliProvider is not null && kind == "bearer_token" && type != "oauth")
                throw new AuthCommandError($"Provider \"{providerId}\" is not configured with an OAuth bearer token");
            throw new AuthCommandError($"No usable {(kind == "api_key" ? "API key" : "OAuth bearer token")} is configured");
        }
        throw new AuthCommandError($"Multiple configured providers matched ({string.Join(", ", credentials.Select(c => c.ProviderId))}). Specify --provider.");
    }

    private static string AuthPath() => Path.Combine(PiPaths.GetAgentDir(), "auth.json");

    private static JsonObject ReadAuthJson()
    {
        var path = AuthPath();
        if (!File.Exists(path)) return new JsonObject();
        JsonNode? node;
        try { node = PiJson.Parse(ModelConfig.StripBom(File.ReadAllText(path))); }
        catch (Exception ex) { throw new InvalidOperationException($"Failed to read auth.json: {ex.Message}"); }
        if (node is not JsonObject obj) throw new InvalidOperationException("Invalid auth.json: expected an object");
        foreach (var (providerId, value) in obj)
        {
            if (value is not JsonObject cred) throw new InvalidOperationException($"Invalid auth.json credential for provider \"{providerId}\"");
            var type = PiJson.Str(cred, "type");
            if (type == "api_key") continue;
            if (type == "oauth" && PiJson.Str(cred, "access") is not null && PiJson.Str(cred, "refresh") is not null && PiJson.Double(cred, "expires") is not null) continue;
            throw new InvalidOperationException($"Invalid auth.json credential for provider \"{providerId}\"");
        }
        return obj;
    }

    private static void WriteAuthJson(JsonObject data)
    {
        var path = AuthPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = data.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json, new System.Text.UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
    }

    private static string StripControl(string value) => new(value.Where(c => !char.IsControl(c)).ToArray());

    private static int RunLogout(string[] args)
    {
        if (args.Length != 1 || args[0].StartsWith('-'))
        {
            Console.Error.WriteLine("Usage: pi auth logout <provider>");
            return 1;
        }
        var providerRef = args[0];
        var agentDir = PiPaths.GetAgentDir();
        var runtime = ModelRuntime.Create(agentDir);
        JsonObject stored;
        try { stored = ReadAuthJson(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not read stored credentials: {ex.Message}");
            return 1;
        }
        var match = FindProvider(runtime, providerRef);
        var credentialKey = stored.FirstOrDefault(kv => kv.Key == (match?.Id ?? providerRef)).Key;
        if (match is null && credentialKey is null)
        {
            Console.Error.WriteLine($"Unknown provider \"{StripControl(providerRef)}\".");
            var storedIds = stored.Select(kv => kv.Key).OrderBy(x => x, StringComparer.Ordinal).ToList();
            Console.Error.WriteLine($"Stored credentials: {(storedIds.Count > 0 ? string.Join(", ", storedIds) : "none")}");
            return 1;
        }
        var providerName = match?.Name ?? providerRef;
        if (credentialKey is null)
        {
            Console.Out.WriteLine($"No stored credentials for {providerName}. Environment variables and models.json config are unchanged.");
            return 0;
        }
        var cred = PiJson.Obj(stored, credentialKey);
        var credType = PiJson.Str(cred, "type");
        stored.Remove(credentialKey);
        try { WriteAuthJson(stored); }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Logout failed: {ex.Message}");
            return 1;
        }
        Console.Out.WriteLine(credType == "oauth"
            ? $"Logged out of {providerName}."
            : $"Removed stored API key for {providerName}. Environment variables and models.json config are unchanged.");
        return 0;
    }

    private static async Task<int> RunLogin(string[] args)
    {
        const string usage = "Usage: pi auth login <provider> [--api-key] [--no-browser]";
        var providerRef = "";
        var apiKey = false;
        var browser = true;
        foreach (var arg in args)
        {
            if (arg == "--api-key") apiKey = true;
            else if (arg == "--no-browser") browser = false;
            else if (arg.StartsWith('-') || providerRef.Length > 0)
            {
                Console.Error.WriteLine(usage);
                return 1;
            }
            else providerRef = arg;
        }
        if (providerRef.Length == 0)
        {
            Console.Error.WriteLine(usage);
            return 1;
        }
        if (apiKey && !browser)
        {
            Console.Error.WriteLine("--no-browser only applies to account sign-in; omit it with --api-key.");
            return 1;
        }
        var runtime = ModelRuntime.Create(PiPaths.GetAgentDir());
        var provider = FindProvider(runtime, providerRef);
        if (provider is null)
        {
            Console.Error.WriteLine($"Unknown provider \"{StripControl(providerRef)}\".");
            var providers = runtime.ProviderInfos().Select(p => p.Id).OrderBy(x => x, StringComparer.Ordinal).ToList();
            Console.Error.WriteLine($"Providers: {string.Join(", ", providers)}");
            return 1;
        }
        var interactive = !Console.IsInputRedirected && !Console.IsOutputRedirected;
        if (!interactive)
        {
            Console.Error.WriteLine($"\"pi auth login <provider> [--api-key] [--no-browser]\" requires an interactive terminal");
            return 1;
        }
        if (apiKey)
        {
            Console.Error.Write("Enter API key: ");
            var key = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(key))
            {
                Console.Error.WriteLine("Login cancelled.");
                return 1;
            }
            var stored = ReadAuthJson();
            stored[provider.Value.Id] = new JsonObject { ["type"] = "api_key", ["key"] = key };
            WriteAuthJson(stored);
            Console.Out.WriteLine($"Saved API key for {provider.Value.Name}. Credentials saved to {AuthPath()}");
            return 0;
        }
        if (!OAuthRuntime.IsOAuthProvider(provider.Value.Id))
        {
            Console.Error.WriteLine($"{provider.Value.Name} is configured outside pi (ambient credentials).");
            return 1;
        }
        try
        {
            var credential = await LoginOAuthAsync(provider.Value.Id, browser).ConfigureAwait(false);
            var storedAuth = ReadAuthJson();
            storedAuth[provider.Value.Id] = credential;
            WriteAuthJson(storedAuth);
            var def = OAuthRuntime.GetDefinition(provider.Value.Id);
            var label = def?.SignedInLabel ?? $"Logged in to {provider.Value.Name}";
            Console.Out.WriteLine($"{label}. Credentials saved to {AuthPath()}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to log in to {provider.Value.Name}: {ex.Message}");
            return 1;
        }
    }

    private sealed class ConsoleLoginPrompt : IOAuthLoginPrompt
    {
        public Task<string> AskAsync(string message, bool secret, CancellationToken ct)
        {
            Console.Error.Write(message + " ");
            Console.Error.Flush();
            var line = Console.ReadLine();
            if (line is null) throw new InvalidOperationException("Login cancelled");
            return Task.FromResult(line);
        }
        public void Info(string message) => Console.Out.WriteLine(message);
    }

    private static Task<JsonObject> LoginOAuthAsync(string providerId, bool browser)
    {
        return OAuthLogin.LoginAsync(providerId, new ConsoleLoginPrompt(), new HttpOAuthTransport(), Environment.GetEnvironmentVariable, !browser);
    }
}
