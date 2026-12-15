using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Cli.Cli;
using PiSharp.Core;
using PiSharp.Core.Config;
using PiSharp.Core.Extensions;
using PiSharp.Core.Json;
using PiSharp.Core.Mcp;
using PiSharp.Core.Models;
using PiSharp.Core.Paths;
using PiSharp.Core.Providers;
using PiSharp.Core.Session;
using PiSharp.Core.Tools;
using PiSharp.Core.Themes;

namespace PiSharp.Cli;

public static class Program
{
    public static async Task<int> Main(string[] rawArgs)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.InputEncoding = new UTF8Encoding(false);
        Environment.SetEnvironmentVariable("AI_AGENT", "pi");
        Environment.SetEnvironmentVariable("PI_CODING_AGENT", "true");

        try
        {
            return await RunAsync(rawArgs);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] rawArgs)
    {
        ThemeLibrary.SetThemeJsonValidator((label, json) => ThemeSchema.Validate(label, json));
        var (args, agentDirArg, agentDirError) = ArgsParser.ApplyAgentDirArg(rawArgs);
        if (agentDirError is not null)
        {
            Console.Error.WriteLine($"Error: {agentDirError}");
            return 1;
        }
        if (agentDirArg is not null)
            Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", PiPaths.ResolvePath(PiPaths.NormalizePath(agentDirArg)));

        var offline = args.Contains("--offline") || IsTruthy(Environment.GetEnvironmentVariable("PI_OFFLINE"));
        if (offline)
        {
            Environment.SetEnvironmentVariable("PI_OFFLINE", "1");
            Environment.SetEnvironmentVariable("PI_SKIP_VERSION_CHECK", "1");
        }

        if (args.Length > 0 && args[0] == "auth")
            return await AuthMode.RunAsync(args);
        var packageExit = await PackageMode.HandleAsync(args);
        if (packageExit is not null) return packageExit.Value;
        if (args.Length > 0 && args[0] == "mcp")
            return await McpMode.RunAsync(args.Skip(1).ToArray(), Environment.CurrentDirectory, PiPaths.GetAgentDir());

        var parsed = ArgsParser.Parse(args);
        foreach (var (type, message) in parsed.Diagnostics)
            Console.Error.WriteLine($"{(type == "error" ? "Error" : "Warning")}: {message}");
        if (parsed.Diagnostics.Any(d => d.Type == "error")) return 1;

        string cwd;
        try
        {
            cwd = Directory.GetCurrentDirectory();
        }
        catch (DirectoryNotFoundException)
        {
            Console.Error.WriteLine("Error: The current working directory no longer exists. Change to an existing directory and try again.");
            return 1;
        }
        var agentDir = PiPaths.GetAgentDir();

        if (parsed.Version)
        {
            Console.Out.WriteLine(VersionInfo.PiVersion);
            return 0;
        }

        if (parsed.Export is not null)
        {
            try
            {
                var outputPath = parsed.Messages.Count > 0 ? parsed.Messages[0] : null;
                var exported = SessionExportHtml.ExportFromFile(parsed.Export, outputPath, cwd);
                Console.Out.WriteLine($"Exported to: {exported}");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                return 1;
            }
        }

        var isRpc = parsed.Mode == "rpc";
        var isJson = parsed.Mode == "json";
        var stdinTty = !Console.IsInputRedirected;
        var stdoutTty = !Console.IsOutputRedirected;
        var appMode = isRpc ? "rpc" : isJson ? "json" : (parsed.Print || !stdinTty || !stdoutTty) ? "print" : "interactive";
        if (isRpc && parsed.FileArgs.Count > 0)
        {
            Console.Error.WriteLine("Error: @file arguments are not supported in RPC mode");
            return 1;
        }
        if (parsed.Fork is not null)
        {
            var conflicts = new List<string>();
            if (parsed.Session is not null) conflicts.Add("--session");
            if (parsed.Continue) conflicts.Add("--continue");
            if (parsed.Resume) conflicts.Add("--resume");
            if (parsed.NoSession) conflicts.Add("--no-session");
            if (conflicts.Count > 0)
            {
                Console.Error.WriteLine($"Error: --fork cannot be combined with {string.Join(", ", conflicts)}");
                return 1;
            }
        }
        if (parsed.SessionId is not null)
        {
            var conflicts = new List<string>();
            if (parsed.Session is not null) conflicts.Add("--session");
            if (parsed.Continue) conflicts.Add("--continue");
            if (parsed.Resume) conflicts.Add("--resume");
            if (conflicts.Count > 0)
            {
                Console.Error.WriteLine($"Error: --session-id cannot be combined with {string.Join(", ", conflicts)}");
                return 1;
            }
            try { SessionManager.AssertValidSessionId(parsed.SessionId); }
            catch (Exception ex) { Console.Error.WriteLine($"Error: {ex.Message}"); return 1; }
        }

        Migrations.Run(cwd, agentDir, appMode == "interactive" ? Console.Out.WriteLine : Console.Error.WriteLine);
        var bootstrapSettings = SettingsManager.Create(cwd, agentDir, projectTrusted: false);
        var defaultTrust = PiJson.Str(bootstrapSettings.Global, "defaultProjectTrust") is "always" or "never"
            ? PiJson.Str(bootstrapSettings.Global, "defaultProjectTrust")
            : "ask";
        bool projectTrusted;
        try
        {
            projectTrusted = ProjectTrust.Resolve(cwd, agentDir, parsed.ProjectTrustOverride, defaultTrust, Console.IsInputRedirected == false && Console.IsOutputRedirected == false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
        var settingsManager = SettingsManager.Create(cwd, agentDir, projectTrusted);
        var settingsWarnings = settingsManager.Diagnostics;
        var sessionDir = parsed.SessionDir is not null ? PiPaths.NormalizePath(parsed.SessionDir)
            : Environment.GetEnvironmentVariable("PI_CODING_AGENT_SESSION_DIR") is { Length: > 0 } envSd ? PiPaths.NormalizePath(envSd)
            : settingsManager.GetSessionDir();

        SessionManager sessionManager;
        try
        {
            sessionManager = await CreateSessionManagerAsync(parsed, cwd, sessionDir);
        }
        catch (Exception ex)
        {
            var message = ex.Message;
            if (message.StartsWith("No session found matching", StringComparison.Ordinal) ||
                message.StartsWith("Session already exists with id", StringComparison.Ordinal))
                Console.Error.WriteLine(message);
            else
                Console.Error.WriteLine($"Error: {message}");
            return 1;
        }
        var missingCwdIssue = SessionCwd.GetMissingSessionCwdIssue(sessionManager, cwd);
        if (missingCwdIssue is not null)
        {
            Console.Error.WriteLine(new MissingSessionCwdError(missingCwdIssue).Message);
            return 1;
        }
        if (parsed.Name is not null)
        {
            var name = parsed.Name.Trim();
            if (name.Length == 0)
            {
                Console.Error.WriteLine("Error: --name requires a non-empty value");
                return 1;
            }
            sessionManager.AppendSessionInfo(name);
        }
        var sessionCwd = sessionManager.Cwd;

        if (parsed.Help)
        {
            var helpExtensionRunner = new ExtensionRunner();
            await helpExtensionRunner.LoadAsync(new ExtensionLoadOptions
            {
                Cwd = sessionCwd,
                AgentDir = agentDir,
                ProjectTrusted = projectTrusted,
                Mode = appMode,
                NoExtensions = parsed.NoExtensions,
                ExplicitExtensions = parsed.Extensions,
                FlagValues = parsed.UnknownFlags,
                CancellationToken = CancellationToken.None,
            });
            var helpFlags = helpExtensionRunner.Flags.Select(flag =>
                ("  --" + flag.Name + (flag.Type == "string" ? " <value>" : "")).PadRight(30) +
                (flag.Description ?? $"Registered by {flag.ExtensionPath}")).ToArray();
            Console.Out.WriteLine(ArgsParser.HelpText(helpFlags));
            if (helpExtensionRunner.IsLoaded) await helpExtensionRunner.DisposeAsync();
            return 0;
        }

        // Model runtime & selection
        var modelRuntime = ModelRuntime.Create(agentDir);
        var startupDiagnostics = new List<(string Type, string Message)>();
        if (modelRuntime.ModelsError is not null) startupDiagnostics.Add(("error", modelRuntime.ModelsError));
        foreach (var warning in settingsWarnings) startupDiagnostics.Add(("warning", warning));
        if (parsed.Provider is not null && parsed.Model is null)
            startupDiagnostics.Add(("error", $"--provider requires --model (for example: --provider {parsed.Provider} --model <pattern>)"));
        ModelInfo? selectedModel = null;
        string? cliThinkingFromModel = null;
        if (parsed.Model is not null)
        {
            var resolved = ModelResolver.ResolveCliModel(modelRuntime, parsed.Provider, parsed.Model, parsed.Thinking, parsed.ApiKey is not null);
            if (resolved.Warning is not null) startupDiagnostics.Add(("warning", resolved.Warning));
            if (resolved.Error is not null) startupDiagnostics.Add(("error", resolved.Error));
            selectedModel = resolved.Model;
            if (parsed.Thinking is null && resolved.ThinkingLevel is not null) cliThinkingFromModel = resolved.ThinkingLevel;
        }
        if (parsed.Models is { Count: > 0 })
        {
            var (scoped, scopeDiags) = ModelResolver.ResolveModelScope(parsed.Models, modelRuntime.GetAvailable());
            foreach (var d in scopeDiags) startupDiagnostics.Add(("warning", d));
            if (selectedModel is null && sessionManager.BuildSessionContext().Messages.Count == 0 && scoped.Count > 0)
            {
                var savedProvider = settingsManager.GetDefaultProvider();
                var savedModelId = settingsManager.GetDefaultModel();
                var saved = scoped.FirstOrDefault(s => s.Model.Provider == savedProvider && s.Model.Id == savedModelId);
                selectedModel = saved?.Model ?? scoped[0].Model;
                if (parsed.Thinking is null) cliThinkingFromModel = saved?.ThinkingLevel ?? scoped[0].ThinkingLevel;
            }
        }
        if (selectedModel is null)
        {
            var ctxSelection = VirtualModels.GetBranchSelection(sessionManager.GetBranch(), (provider, id) => modelRuntime.GetModel(provider, id));
            if (ctxSelection is { } cm) selectedModel = modelRuntime.GetModel(cm.Provider, cm.ModelId);
            if (selectedModel is null)
            {
                var sp = settingsManager.GetDefaultProvider();
                var sm = settingsManager.GetDefaultModel();
                if (sp is not null && sm is not null) selectedModel = modelRuntime.GetModel(sp, sm);
            }
            if (selectedModel is null)
            {
                var available = modelRuntime.GetAvailable();
                if (available.Count > 0) selectedModel = available[0];
            }
        }
        if (parsed.ApiKey is not null)
        {
            if (selectedModel is null)
                startupDiagnostics.Add(("error", "--api-key requires a model to be specified via --model, --provider/--model, or --models"));
            else
                modelRuntime.SetRuntimeApiKey(selectedModel.Provider, parsed.ApiKey);
        }

        if (parsed.ListModels is not null)
        {
            WriteDiagnostics(startupDiagnostics);
            if (startupDiagnostics.Any(d => d.Type == "error")) return 1;
            ListModels(modelRuntime, parsed.ListModels as string);
            return 0;
        }

        // Resources
        var resolvedSkills = ResolveCliPaths(sessionCwd, parsed.Skills);
        var resolvedPrompts = ResolveCliPaths(sessionCwd, parsed.PromptTemplates);
        var resourceLoader = new ResourceLoader(new ResourceLoaderOptions
        {
            Cwd = sessionCwd,
            AgentDir = agentDir,
            NoContextFiles = parsed.NoContextFiles,
            NoSkills = parsed.NoSkills,
            NoPromptTemplates = parsed.NoPromptTemplates,
            ProjectTrusted = projectTrusted,
            SystemPrompt = parsed.SystemPrompt,
            AppendSystemPrompt = parsed.AppendSystemPrompt,
            AdditionalSkillPaths = resolvedSkills,
            AdditionalPromptPaths = resolvedPrompts,
            AdditionalThemePaths = ResolveCliPaths(cwd, parsed.Themes),
            NoThemes = parsed.NoThemes,
            SettingsManager = settingsManager,
        });
        var extensionRunner = new ExtensionRunner();
        var hasExtensions = await extensionRunner.LoadAsync(new ExtensionLoadOptions
        {
            Cwd = sessionCwd,
            AgentDir = agentDir,
            ProjectTrusted = projectTrusted,
            Mode = appMode,
            NoExtensions = parsed.NoExtensions,
            ExplicitExtensions = parsed.Extensions,
            FlagValues = parsed.UnknownFlags,
            CancellationToken = CancellationToken.None,
        });
        foreach (var error in extensionRunner.Errors)
            startupDiagnostics.Add(("error", $"Failed to load extension \"{error.Path}\": {error.Error}"));
        foreach (var (type, message) in extensionRunner.FlagDiagnostics)
            startupDiagnostics.Add((type, message));
        var builtinRegistrations = new List<(string Kind, string Name, string Path)>();
        foreach (var t in extensionRunner.Tools) builtinRegistrations.Add(("tool", t.Name, t.ExtensionPath));
        foreach (var cm in extensionRunner.Commands) builtinRegistrations.Add(("command", cm.Name, cm.ExtensionPath));
        foreach (var fl in extensionRunner.Flags) builtinRegistrations.Add(("flag", fl.Name, fl.ExtensionPath));
        var builtins = BuiltinExtensions.Resolve(settingsManager, parsed.NoExtensions, parsed.NoMcp, parsed.Extensions, builtinRegistrations);
        foreach (var (path, error) in builtins.Errors)
            startupDiagnostics.Add(("error", $"Failed to load extension \"{path}\": {error}"));
        foreach (var warning in builtins.Warnings)
            startupDiagnostics.Add(("warning", warning));

        // Tools selection
        var toolNames = SelectToolNames(parsed, settingsManager);
        var usesDefaultTools = !parsed.NoTools && (parsed.Tools is null || parsed.Tools.All(t => t.StartsWith('+') || t.StartsWith('-')));
        if (usesDefaultTools)
        {
            var systemMessages = sessionManager.GetBranchEntries()
                .Where(e => PiJson.Str(e, "type") == "message" && PiJson.Obj(e, "message") is { } m && PiJson.Str(m, "role") == "system")
                .Select(e => (JsonObject)PiJson.Obj(e, "message")!)
                .ToList();
            if (systemMessages.Count > 0)
            {
                var modifiers = parsed.Tools?.Where(t => t.StartsWith('+') || t.StartsWith('-')).ToList() ?? new List<string>();
                var recorded = PiSharp.Core.Messages.Transcript.GetCurrentTools(systemMessages).Select(t => PiJson.Str(t, "name") ?? "").Where(n => n.Length > 0).ToList();
                var restored = SettingsManager.ApplyToolModifiers(recorded, modifiers);
                var builtin = new List<string> { "read", "bash", "edit", "write", "grep", "find", "ls" };
                if (OperatingSystem.IsWindows()) builtin.Add("powershell");
                if (parsed.ExcludeTools is { Count: > 0 } excludes)
                    restored = restored.Where(name => !excludes.Any(p => GlobMatch(name, p))).ToList();
                toolNames = restored.Where(builtin.Contains).Distinct().ToList();
            }
        }
        var allBuiltinToolNames = new List<string> { "read", "bash", "edit", "write", "grep", "find", "ls" };
        if (OperatingSystem.IsWindows()) allBuiltinToolNames.Add("powershell");
        if (builtins.IsEnabled("codemode")) allBuiltinToolNames.Add("codemode");
        if (builtins.IsEnabled("tool-search")) allBuiltinToolNames.Add("tool_search");
        var tools = BuildTools(allBuiltinToolNames, builtins.IsEnabled("codemode"));
        var extensionTools = extensionRunner.CreateTools().ToList();
        var extensionActiveToolNames = new List<string>();
        if (!parsed.NoTools && extensionTools.Count > 0)
        {
            var allowlist = parsed.Tools is { Count: > 0 } && !parsed.Tools.All(t => t.StartsWith('+') || t.StartsWith('-'))
                ? parsed.Tools : null;
            if (allowlist is not null)
            {
                foreach (var tool in extensionTools)
                    if (tool.Exposure != "hidden" && allowlist.Any(pattern => GlobMatch(tool.Name, pattern)))
                        extensionActiveToolNames.Add(tool.Name);
            }
            else
            {
                foreach (var tool in extensionTools)
                    if (tool.Exposure is "direct" or "model-only" && tool.DefaultActive)
                        extensionActiveToolNames.Add(tool.Name);
                if (parsed.Tools is { Count: > 0 } modifiers)
                    extensionActiveToolNames = SettingsManager.ApplyToolModifiers(extensionActiveToolNames, modifiers)
                        .Where(n => extensionTools.Any(t => t.Name == n && t.Exposure != "hidden")).ToList();
            }
            if (parsed.ExcludeTools is { Count: > 0 } extExcludes)
                extensionActiveToolNames = extensionActiveToolNames.Where(n => !extExcludes.Any(p => GlobMatch(n, p))).ToList();
            extensionActiveToolNames = extensionActiveToolNames.Distinct().ToList();
        }
        tools.AddRange(extensionTools);
        var enableMcp = !parsed.NoMcp && !parsed.NoExtensions && builtins.IsEnabled("mcp");
        await using var mcpRuntime = McpRuntime.Load(agentDir, sessionCwd, enableMcp && projectTrusted);
        if (!parsed.NoMcp && extensionRunner.McpServers.Count > 0)
        {
            foreach (var server in extensionRunner.McpServers)
            {
                var sname = PiJson.Str(server, "name");
                var sconfig = PiJson.Obj(server, "config");
                if (string.IsNullOrEmpty(sname) || sconfig is null) continue;
                var valid = McpConfig.ValidateServerConfig(sname, sconfig, out _);
                if (valid is null) continue;
                mcpRuntime.Config.Servers.RemoveAll(e => e.Name == sname);
                mcpRuntime.Config.Servers.Add(new McpServerEntry { Name = sname, Config = valid, Source = "extension", Scope = "extension" });
            }
        }
        var activeMcpToolNames = new List<string>();
        if (enableMcp)
        {
            var connectTask = mcpRuntime.ConnectAllAsync(CancellationToken.None);
            await Task.WhenAny(connectTask, Task.Delay(10000));
            var mcpTools = mcpRuntime.CreateTools();
            if (parsed.ExcludeTools is { Count: > 0 } mcpExcludes)
                mcpTools = mcpTools.Where(t => !mcpExcludes.Any(p => GlobMatch(t.Name, p))).ToList();
            if (parsed.Tools is { Count: > 0 } allowlist && !parsed.NoTools)
            {
                var allModifiers = allowlist.All(t => t.StartsWith('+') || t.StartsWith('-'));
                var filtersMcp = allowlist.Count == 0 || allowlist.Any(t => t.StartsWith("mcp__", StringComparison.Ordinal));
                if (!allModifiers && filtersMcp)
                    mcpTools = mcpTools.Where(t => allowlist.Any(p => GlobMatch(t.Name, p))).ToList();
            }
            tools.AddRange(mcpTools);
            activeMcpToolNames.AddRange(mcpTools.Where(t => t.Exposure == "direct").Select(t => t.Name));
        }

        var thinking = parsed.Thinking ?? cliThinkingFromModel ?? settingsManager.GetDefaultThinkingLevel();
        if (selectedModel is not null) thinking = ThinkingLevels.Clamp(selectedModel, thinking);

        WriteDiagnostics(startupDiagnostics);
        if (startupDiagnostics.Any(d => d.Type == "error"))
        {
            if (startupDiagnostics.Any(d => d.Message.Contains("Failed to load extension", StringComparison.Ordinal)))
                Console.Error.WriteLine("Hint: Start without extensions using \"pi -ne\".");
            if (hasExtensions) await extensionRunner.DisposeAsync();
            return 1;
        }
        if (selectedModel is null && appMode != "interactive")
        {
            Console.Error.WriteLine(AuthGuidance.FormatNoModelsAvailableMessage());
            return 1;
        }

        var session = new AgentSession(new AgentSessionOptions
        {
            Cwd = sessionCwd,
            AgentDir = agentDir,
            ModelRuntime = modelRuntime,
            SessionManager = sessionManager,
            ResourceLoader = resourceLoader,
            Model = selectedModel,
            ThinkingLevel = thinking,
            Tools = tools,
            Settings = settingsManager.Settings,
            AutoCompactionEnabled = settingsManager.GetCompactionEnabled(),
            AutoRetryEnabled = settingsManager.GetRetryEnabled(),
            RetryMaxRetries = settingsManager.GetRetryMaxRetries(),
            RetryBaseDelayMs = settingsManager.GetRetryBaseDelayMs(),
            SteeringMode = settingsManager.GetSteeringMode(),
            FollowUpMode = settingsManager.GetFollowUpMode(),
            CacheWarmingMode = settingsManager.GetCacheWarmingMode(),
            Transport = settingsManager.GetTransport(),
            HttpIdleTimeoutMs = settingsManager.GetHttpIdleTimeoutMs(),
            ProviderRetryTimeoutMs = settingsManager.GetProviderRetryTimeoutMs(),
            ProviderRetryMaxRetries = settingsManager.GetProviderRetryMaxRetries(),
            ProviderRetryMaxRetryDelayMs = settingsManager.GetProviderRetryMaxRetryDelayMs(),
        });

        session.Extensions = extensionRunner;
        session.InitializeActiveToolNames(toolNames.Concat(extensionActiveToolNames).Concat(activeMcpToolNames).Distinct().ToList());

        // stdin and initial message
        string? stdinContent = null;
        if (appMode != "rpc")
        {
            if (!Console.IsInputRedirected) stdinContent = null;
            else
            {
                var data = await Console.In.ReadToEndAsync();
                stdinContent = data.Trim().Length > 0 ? data.Trim() : null;
            }
            if (stdinContent is not null && appMode == "interactive") appMode = "print";
        }
        string? fileText = null;
        List<JsonObject>? initialImages = null;
        if (parsed.FileArgs.Count > 0)
        {
            var processed = await ProcessFileArgumentsAsync(parsed.FileArgs, sessionCwd);
            if (processed.Error is not null)
            {
                Console.Error.WriteLine($"Error: {processed.Error}");
                return processed.ExitCode;
            }
            fileText = processed.Text;
            if (processed.Images.Count > 0) initialImages = processed.Images;
        }
        var parts = new List<string>();
        if (stdinContent is not null) parts.Add(stdinContent);
        if (!string.IsNullOrEmpty(fileText)) parts.Add(fileText);
        var remainingMessages = new List<string>(parsed.Messages);
        if (remainingMessages.Count > 0)
        {
            parts.Add(remainingMessages[0]);
            remainingMessages.RemoveAt(0);
        }
        var initialMessage = parts.Count > 0 ? string.Concat(parts) : null;
        if (stdinContent is not null && appMode == "print" && initialMessage is null && remainingMessages.Count == 0)
            initialMessage = stdinContent;

        if (appMode == "rpc")
        {
            var rpcExit = await RpcMode.RunAsync(session, parsed, agentDir, cwd, extensionRunner);
            if (hasExtensions)
            {
                try { await extensionRunner.EmitEventAsync(new JsonObject { ["type"] = "session_shutdown", ["reason"] = "quit" }); } catch { }
                await extensionRunner.DisposeAsync();
            }
            return rpcExit;
        }
        if (appMode == "interactive")
        {
            extensionRunner.AttachSession(session, new HeadlessExtensionUiContext(), "tui", false);
            extensionRunner.WireSessionHooks();
            await extensionRunner.EmitSessionStartAsync("startup");
            var interactiveExit = await InteractiveMode.RunAsync(session, parsed, resourceLoader, settingsManager, initialMessage, remainingMessages);
            if (hasExtensions)
            {
                try { await extensionRunner.EmitEventAsync(new JsonObject { ["type"] = "session_shutdown", ["reason"] = "quit" }); } catch { }
                await extensionRunner.DisposeAsync();
            }
            return interactiveExit;
        }
        extensionRunner.AttachSession(session, new HeadlessExtensionUiContext(), appMode == "json" ? "json" : "print", false);
        extensionRunner.WireSessionHooks();
        try
        {
            return await RunPrintModeAsync(session, appMode == "json", initialMessage, initialImages, remainingMessages);
        }
        finally
        {
            if (hasExtensions)
            {
                try { await extensionRunner.EmitEventAsync(new JsonObject { ["type"] = "session_shutdown", ["reason"] = "quit" }); } catch { }
                await extensionRunner.DisposeAsync();
            }
        }
    }

    private static bool IsTruthy(string? value) =>
        !string.IsNullOrEmpty(value) && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("yes", StringComparison.OrdinalIgnoreCase));

    private static void WriteDiagnostics(List<(string Type, string Message)> diagnostics)
    {
        foreach (var (type, message) in diagnostics)
            Console.Error.WriteLine($"{(type == "error" ? "Error" : "Warning")}: {message}");
    }

    private static async Task<SessionManager> CreateSessionManagerAsync(ParsedArgs parsed, string cwd, string? sessionDir)
    {
        if (parsed.NoSession || parsed.Help || parsed.ListModels is not null)
            return SessionManager.InMemory(cwd, parsed.SessionId);
        if (parsed.Fork is not null)
        {
            if (parsed.SessionId is not null && SessionManager.FindById(cwd, parsed.SessionId, sessionDir) is not null)
                throw new InvalidOperationException($"Session already exists with id '{parsed.SessionId}'");
            var path = await ResolveSessionPathAsync(parsed.Fork, cwd, sessionDir);
            if (path is null) throw new InvalidOperationException($"No session found matching '{parsed.Fork}'");
            return SessionManager.ForkFrom(path.Value.Path, cwd, sessionDir, parsed.SessionId);
        }
        if (parsed.Session is not null)
        {
            var resolved = await ResolveSessionPathAsync(parsed.Session, cwd, sessionDir);
            if (resolved is null) throw new InvalidOperationException($"No session found matching '{parsed.Session}'");
            if (resolved.Value.Global && !Console.IsInputRedirected)
            {
                Console.WriteLine($"Session found in different project: {resolved.Value.Cwd}");
                Console.Write("Fork this session into current directory? [y/N] ");
                var answer = Console.ReadLine();
                if (answer is not null && (answer.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) || answer.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase)))
                    return SessionManager.ForkFrom(resolved.Value.Path, cwd, sessionDir);
                Console.WriteLine("Aborted.");
                Environment.Exit(0);
            }
            if (resolved.Value.Global) throw new InvalidOperationException($"Session found in different project: {resolved.Value.Cwd}");
            return SessionManager.Open(resolved.Value.Path, sessionDir);
        }
        if (parsed.Continue)
            return SessionManager.ContinueRecent(cwd, sessionDir);
        if (parsed.SessionId is not null)
        {
            var existing = SessionManager.FindById(cwd, parsed.SessionId, sessionDir);
            if (existing is not null) return SessionManager.Open(existing, sessionDir);
            Console.Error.WriteLine($"Warning: No project session found with id '{parsed.SessionId}'; creating a new session with that id.");
        }
        return SessionManager.Create(cwd, sessionDir, parsed.SessionId);
    }

    private static async Task<(string Path, string Cwd, bool Global)?> ResolveSessionPathAsync(string arg, string cwd, string? sessionDir)
    {
        if (arg.Contains('/') || arg.Contains('\\') || arg.EndsWith(".jsonl", StringComparison.Ordinal))
            return (PiPaths.ResolvePath(arg, cwd), cwd, false);
        var exact = SessionManager.FindById(cwd, arg, sessionDir);
        if (exact is not null) return (exact, cwd, false);
        var locals = SessionManager.List(cwd, sessionDir);
        var localMatch = locals.FirstOrDefault(s => s.Id.StartsWith(arg, StringComparison.Ordinal));
        if (localMatch is not null) return (localMatch.Path, cwd, false);
        var all = SessionManager.ListAll(sessionDir);
        var global = all.FirstOrDefault(s => s.Id == arg) ?? all.FirstOrDefault(s => s.Id.StartsWith(arg, StringComparison.Ordinal));
        if (global is not null) return (global.Path, global.Cwd, true);
        return null;
    }

    private static List<string> ResolveCliPaths(string cwd, List<string>? paths) =>
        paths is null ? new() : paths.Select(p => PiPaths.IsLocalPath(p) ? PiPaths.ResolvePath(p, cwd) : p).ToList();

    private static List<string> SelectToolNames(ParsedArgs parsed, SettingsManager settings)
    {
        var builtin = new List<string> { "read", "bash", "edit", "write", "grep", "find", "ls" };
        if (OperatingSystem.IsWindows()) builtin.Add("powershell");
        List<string> names;
        if (parsed.NoTools) names = new();
        else if (parsed.NoBuiltinTools) names = settings.GetDefaultTools().Where(t => !builtin.Contains(t)).ToList();
        else names = settings.GetDefaultTools();
        if (parsed.Tools is { Count: > 0 } cliTools)
        {
            var allModifiers = cliTools.All(t => t.StartsWith('+') || t.StartsWith('-'));
            if (allModifiers)
            {
                names = SettingsManager.ApplyToolModifiers(names, cliTools);
            }
            else
            {
                var allKnown = builtin.ToList();
                var selected = new List<string>();
                foreach (var pattern in cliTools)
                {
                    if (allKnown.Contains(pattern))
                    {
                        if (!selected.Contains(pattern)) selected.Add(pattern);
                    }
                    else if (pattern.Contains('*') || pattern.Contains('?'))
                    {
                        foreach (var name in allKnown.Where(name => GlobMatch(name, pattern)))
                            if (!selected.Contains(name)) selected.Add(name);
                    }
                }
                names = selected;
            }
        }
        if (parsed.ExcludeTools is { Count: > 0 } excludes)
            names = names.Where(name => !excludes.Any(p => GlobMatch(name, p))).ToList();
        return names.Distinct().ToList();
    }

    private static List<ITool> BuildTools(List<string> names, bool allowCodemode = true)
    {
        var map = new Dictionary<string, Func<ITool>>(StringComparer.Ordinal)
        {
            ["codemode"] = () => new PiSharp.Core.Codemode.CodemodeTool(),
            ["tool_search"] = () => new ToolSearchTool(null),
            ["read"] = () => new ReadTool(),
            ["bash"] = () => new BashTool(),
            ["edit"] = () => new EditTool(),
            ["write"] = () => new WriteTool(),
            ["grep"] = () => new GrepTool(),
            ["find"] = () => new FindTool(),
            ["ls"] = () => new LsTool(),
        };
        if (OperatingSystem.IsWindows()) map["powershell"] = () => new PowerShellTool();
        return names.Where(n => map.ContainsKey(n) && (n != "codemode" || allowCodemode)).Select(n => map[n]()).ToList();
    }

    private static bool GlobMatch(string text, string pattern)
    {
        var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(text, regex);
    }

    private static void ListModels(ModelRuntime runtime, string? search)
    {
        var models = runtime.GetAvailable().ToList();
        if (models.Count == 0)
        {
            Console.Out.WriteLine(AuthGuidance.FormatNoModelsAvailableMessage());
            return;
        }
        if (!string.IsNullOrEmpty(search))
        {
            var q = search.ToLowerInvariant();
            models = models.Where(m => (m.Provider + " " + m.Id + " " + m.Name).ToLowerInvariant().Contains(q)).ToList();
            if (models.Count == 0)
            {
                Console.Out.WriteLine($"No models matching \"{search}\"");
                return;
            }
        }
        models = models.OrderBy(m => m.Provider, StringComparer.Ordinal).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();
        static string FormatTokens(int count)
        {
            if (count >= 1_000_000) { var m = count / 1_000_000.0; return m % 1 == 0 ? $"{m:0}M" : $"{m:0.0}M"; }
            if (count >= 1_000) { var k = count / 1_000.0; return k % 1 == 0 ? $"{k:0}K" : $"{k:0.0}K"; }
            return count.ToString();
        }
        var rows = models.Select(m => new
        {
            Provider = m.Provider,
            Model = m.Id,
            Context = FormatTokens(m.ContextWindow),
            MaxOut = FormatTokens(m.MaxTokens),
            Thinking = m.Reasoning ? "yes" : "no",
            Images = m.Input.Contains("image") ? "yes" : "no",
        }).ToList();
        var headers = new { Provider = "provider", Model = "model", Context = "context", MaxOut = "max-out", Thinking = "thinking", Images = "images" };
        var wProvider = Math.Max(headers.Provider.Length, rows.Max(r => r.Provider.Length));
        var wModel = Math.Max(headers.Model.Length, rows.Max(r => r.Model.Length));
        var wContext = Math.Max(headers.Context.Length, rows.Max(r => r.Context.Length));
        var wMaxOut = Math.Max(headers.MaxOut.Length, rows.Max(r => r.MaxOut.Length));
        var wThinking = Math.Max(headers.Thinking.Length, rows.Max(r => r.Thinking.Length));
        var wImages = Math.Max(headers.Images.Length, rows.Max(r => r.Images.Length));
        Console.Out.WriteLine($"{headers.Provider.PadRight(wProvider)}  {headers.Model.PadRight(wModel)}  {headers.Context.PadRight(wContext)}  {headers.MaxOut.PadRight(wMaxOut)}  {headers.Thinking.PadRight(wThinking)}  {headers.Images.PadRight(wImages)}");
        foreach (var r in rows)
            Console.Out.WriteLine($"{r.Provider.PadRight(wProvider)}  {r.Model.PadRight(wModel)}  {r.Context.PadRight(wContext)}  {r.MaxOut.PadRight(wMaxOut)}  {r.Thinking.PadRight(wThinking)}  {r.Images.PadRight(wImages)}");
    }

    private static async Task<(string Text, List<JsonObject> Images, string? Error, int ExitCode)> ProcessFileArgumentsAsync(List<string> fileArgs, string cwd)
    {
        var text = new StringBuilder();
        var images = new List<JsonObject>();
        foreach (var arg in fileArgs)
        {
            var candidates = PathCandidatesForCli.ReadCandidates(arg, cwd);
            var abs = candidates.FirstOrDefault(c => File.Exists(c)) ?? candidates[0];
            if (!File.Exists(abs))
                return ("", images, $"File not found: {abs}", 1);
            if (new FileInfo(abs).Length == 0) continue;
            var mime = DetectImageMime(abs);
            if (mime is not null)
            {
                var bytes = await File.ReadAllBytesAsync(abs);
                images.Add(new JsonObject { ["type"] = "image", ["mimeType"] = mime, ["data"] = Convert.ToBase64String(bytes) });
                text.Append($"<file name=\"{abs}\"></file>\n");
            }
            else
            {
                try
                {
                    var content = ModelConfig.StripBom(await File.ReadAllTextAsync(abs));
                    text.Append($"<file name=\"{abs}\">\n{content}\n</file>\n");
                }
                catch (Exception ex)
                {
                    return ("", images, $"Could not read file {abs}: {ex.Message}", 1);
                }
            }
        }
        return (text.ToString(), images, null, 0);
    }

    private static string? DetectImageMime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => null,
    };

    private static async Task<int> RunPrintModeAsync(AgentSession session, bool jsonMode, string? initialMessage, List<JsonObject>? initialImages, List<string> messages)
    {
        var writeLock = new object();
        void WriteLineRaw(string line)
        {
            lock (writeLock)
            {
                Console.Out.Write(line);
                Console.Out.Write('\n');
                Console.Out.Flush();
            }
        }
        Action<JsonObject>? listener = null;
        if (jsonMode)
        {
            var header = session.SessionManager.Header;
            WriteLineRaw(PiJson.Stringify(header));
            listener = ev => WriteLineRaw(PiJson.Stringify(JsonEvent.ToJson(ev)));
            session.Subscribe(listener);
        }
        var exitCode = 0;
        try
        {
            if (session.Extensions?.IsLoaded == true)
                await session.Extensions.EmitSessionStartAsync("startup");
            if (initialMessage is not null)
                await session.PromptAsync(initialMessage, initialImages);
            foreach (var message in messages)
                await session.PromptAsync(message);
            if (!jsonMode)
            {
                var last = session.LastAssistantMessage;
                if (last is not null)
                {
                    var stop = PiJson.Str(last, "stopReason");
                    if (stop is "error" or "aborted")
                    {
                        Console.Error.WriteLine(PiJson.Str(last, "errorMessage") ?? $"Request {stop}");
                        exitCode = 1;
                    }
                    else
                    {
                        if (last["content"] is JsonArray content)
                            foreach (var block in content.OfType<JsonObject>())
                                if (PiJson.Str(block, "type") == "text")
                                    WriteLineRaw(PiJson.Str(block, "text") ?? "");
                        if (stop == "length")
                        {
                            Console.Error.WriteLine("Response was truncated: the model reached its output token limit.");
                            exitCode = 1;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            exitCode = 1;
        }
        finally
        {
            if (listener is not null) { /* subscription cleaned with session disposal */ }
        }
        return exitCode;
    }
}

/// <summary>CLI-side path candidate resolution mirroring core readCandidates.</summary>
public static class PathCandidatesForCli
{
    public static List<string> ReadCandidates(string filePath, string cwd)
    {
        var results = new List<string>();
        var seen = new HashSet<string>();
        var spaces = new System.Text.RegularExpressions.Regex(@"[\u00A0\u2000-\u200A\u202F\u205F\u3000]");
        var variants = new List<string>();
        void AddVariants(string p)
        {
            var decomposed = p.Normalize(NormalizationForm.FormD);
            variants.Add(p);
            variants.Add(System.Text.RegularExpressions.Regex.Replace(p, @" (AM|PM)\.", "\u202F$1.", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
            variants.Add(decomposed);
            variants.Add(p.Replace('\'', '\u2019'));
            variants.Add(decomposed.Replace('\'', '\u2019'));
        }
        AddVariants(filePath);
        AddVariants(spaces.Replace(filePath, " "));
        foreach (var v in variants)
        {
            var abs = PiPaths.ResolvePath(v, cwd);
            if (seen.Add(abs)) results.Add(abs);
        }
        return results;
    }
}
