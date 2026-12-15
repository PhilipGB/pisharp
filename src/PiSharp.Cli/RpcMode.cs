using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Cli.Cli;
using PiSharp.Core.Config;
using PiSharp.Core.Extensions;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;
using PiSharp.Core.Paths;
using PiSharp.Core.Providers;
using PiSharp.Core.Session;
using PiSharp.Core.Tools;

namespace PiSharp.Cli;

public sealed class RpcRuntime
{
    public required AgentSession Session { get; set; }
    public required ParsedArgs Args { get; init; }
    public required string AgentDir { get; init; }
    public required string Cwd { get; init; }
    public required SettingsManager Settings { get; init; }
    public required ResourceLoader ResourceLoader { get; set; }
    public required ModelRuntime ModelRuntime { get; init; }
    public required List<ITool> Tools { get; init; }
    public ExtensionRunner? Extensions { get; init; }
}

public static class RpcMode
{
    public static async Task<int> RunAsync(AgentSession session, ParsedArgs args, string agentDir, string cwd, ExtensionRunner? extensions = null)
    {
        var runtime = BuildRuntime(session, args, agentDir, cwd, extensions);
        var rpc = new RpcServer(runtime);
        return await rpc.RunAsync();
    }

    private static RpcRuntime BuildRuntime(AgentSession session, ParsedArgs args, string agentDir, string cwd, ExtensionRunner? extensions)
    {
        var settings = session.ResourceLoader.SettingsManager;
        return new RpcRuntime
        {
            Session = session,
            Args = args,
            AgentDir = agentDir,
            Cwd = session.Cwd,
            Settings = settings,
            ResourceLoader = session.ResourceLoader,
            ModelRuntime = session.ModelRuntime,
            Tools = session.Tools,
            Extensions = extensions,
        };
    }
}

public sealed class RpcServer
{
    private readonly RpcRuntime _runtime;
    private readonly object _writeLock = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly List<Task> _tasks = new();
    private AgentSession _session;
    private Action? _unsubscribe;
    private int _activeCommands;
    private readonly RpcExtensionUiContext _extensionUi;

    public IExtensionUiContext ExtensionUi => _extensionUi;

    public RpcServer(RpcRuntime runtime)
    {
        _runtime = runtime;
        _session = runtime.Session;
        _extensionUi = new RpcExtensionUiContext(WriteRecord);
        if (_runtime.Extensions is not null)
        {
            _runtime.Extensions.AttachSession(_session, _extensionUi, "rpc", true);
            _runtime.Extensions.SetErrorHandler(err => WriteRecord(new JsonObject
            {
                ["type"] = "extension_error",
                ["extensionPath"] = err.ExtensionPath,
                ["event"] = err.Event,
                ["error"] = err.Error,
            }));
            _runtime.Extensions.ShutdownRequested = () => { _shutdownRequested = true; CheckShutdown(); };
            _runtime.Extensions.NewSessionHandler = ExtensionNewSessionAsync;
            _runtime.Extensions.ForkHandler = ExtensionForkAsync;
            _runtime.Extensions.SwitchSessionHandler = ExtensionSwitchSessionAsync;
            _runtime.Extensions.NavigateTreeHandler = ExtensionNavigateTreeAsync;
            _runtime.Extensions.WireSessionHooks();
        }
        Subscribe();
    }

    private async Task BindExtensionsAsync()
    {
        if (_runtime.Extensions is null || !_runtime.Extensions.IsLoaded) return;
        await _runtime.Extensions.EmitSessionStartAsync("startup");
    }

    private void Subscribe()
    {
        _unsubscribe?.Invoke();
        _unsubscribe = _session.Subscribe(ev =>
        {
            WriteRecord(JsonEvent.ToJson(ev));
            if (PiJson.Str(ev, "type") == "agent_settled") CheckShutdown();
        });
    }

    private AgentSession CreateSessionRuntime(SessionManager manager)
    {
        var old = _session;
        var session = new AgentSession(new AgentSessionOptions
        {
            Cwd = manager.Cwd,
            AgentDir = old.AgentDir,
            ModelRuntime = old.ModelRuntime,
            SessionManager = manager,
            ResourceLoader = old.ResourceLoader,
            Model = old.Model,
            ThinkingLevel = old.ThinkingLevel,
            Tools = old.Tools,
            Settings = old.Settings,
            AutoCompactionEnabled = old.AutoCompactionEnabled,
            AutoRetryEnabled = old.AutoRetryEnabled,
            RetryMaxRetries = old.RetryMaxRetries,
            RetryBaseDelayMs = old.RetryBaseDelayMs,
            SteeringMode = old.SteeringMode,
            FollowUpMode = old.FollowUpMode,
            CacheWarmingMode = old.CacheWarmingMode,
            HttpIdleTimeoutMs = old.HttpIdleTimeoutMs,
            ProviderRetryTimeoutMs = old.ProviderRetryTimeoutMs,
            ProviderRetryMaxRetries = old.ProviderRetryMaxRetries,
            ProviderRetryMaxRetryDelayMs = old.ProviderRetryMaxRetryDelayMs,
        });
        session.Extensions = old.Extensions;
        session.InitializeActiveToolNames(old.GetActiveToolNames());
        return session;
    }

    private void ReplaceSession(AgentSession session)
    {
        _session = session;
        _runtime.Session = session;
        Subscribe();
    }

    private async Task<AgentSession> ReplaceSessionWithExtensionsAsync(SessionManager manager, string reason, string? previousSessionFile, string? targetSessionFile, Func<AgentSession>? factory = null)
    {
        var newSession = factory is not null ? factory() : CreateSessionRuntime(manager);
        if (_runtime.Extensions is { Host: not null } extensions)
        {
            await extensions.RebindSessionAsync(newSession, reason, previousSessionFile, targetSessionFile, () =>
            {
                _session = newSession;
                _runtime.Session = newSession;
                Subscribe();
            });
        }
        else
        {
            ReplaceSession(newSession);
        }
        return newSession;
    }

    private async Task<JsonNode?> ExtensionNewSessionAsync(JsonObject args)
    {
        var before = _runtime.Extensions is null || !_runtime.Extensions.IsLoaded
            ? null
            : await _runtime.Extensions.EmitEventAsync(new JsonObject { ["type"] = "session_before_switch", ["reason"] = "new" }) as JsonObject;
        if (PiJson.Bool(before, "cancel") == true) return new JsonObject { ["cancelled"] = true };
        if (_session.IsStreaming) await _session.AbortAsync();
        var previousFile = _session.SessionManager.SessionFile;
        var oldManager = _session.SessionManager;
        var manager = oldManager.IsPersisted
            ? SessionManager.Create(oldManager.Cwd, oldManager.SessionDir, null, PiJson.Str(args, "parentSession"))
            : SessionManager.InMemory(oldManager.Cwd);
        await ReplaceSessionWithExtensionsAsync(manager, "new", previousFile, manager.SessionFile);
        return new JsonObject
        {
            ["cancelled"] = false,
            ["invalidateOld"] = true,
            ["context"] = _runtime.Extensions?.BuildContextSnapshot() ?? new JsonObject(),
        };
    }

    private async Task<JsonNode?> ExtensionForkAsync(JsonObject args)
    {
        var entryId = PiJson.Str(args, "entryId") ?? "";
        var position = PiJson.Str(args, "position") ?? "before";
        var before = _runtime.Extensions is null || !_runtime.Extensions.IsLoaded
            ? null
            : await _runtime.Extensions.EmitEventAsync(new JsonObject
            {
                ["type"] = "session_before_fork",
                ["entryId"] = entryId,
                ["position"] = position,
            }) as JsonObject;
        if (PiJson.Bool(before, "cancel") == true) return new JsonObject { ["cancelled"] = true };
        if (_session.IsStreaming) await _session.AbortAsync();
        var oldManager = _session.SessionManager;
        var selectedEntry = oldManager.GetEntry(entryId) ?? throw new InvalidOperationException("Invalid entry ID for forking");
        string? targetLeafId;
        if (position == "at") targetLeafId = PiJson.Str(selectedEntry, "id");
        else
        {
            if (PiJson.Str(selectedEntry, "type") != "message" || PiJson.Str(PiJson.Obj(selectedEntry, "message"), "role") != "user")
                throw new InvalidOperationException("Invalid entry ID for forking");
            targetLeafId = PiJson.Str(selectedEntry, "parentId");
        }
        var previousFile = oldManager.SessionFile;
        SessionManager manager;
        if (oldManager.IsPersisted)
        {
            var currentFile = oldManager.SessionFile ?? throw new InvalidOperationException("Persisted session is missing a session file");
            if (targetLeafId is null)
            {
                manager = SessionManager.Create(oldManager.Cwd, oldManager.SessionDir, null, currentFile);
            }
            else
            {
                if (!File.Exists(currentFile)) throw new InvalidOperationException("This session has not been saved yet. Send a message before cloning or forking it.");
                manager = SessionManager.Open(currentFile, oldManager.SessionDir, oldManager.Cwd);
                var forkedPath = manager.CreateBranchedSession(targetLeafId);
                if (forkedPath is null) throw new InvalidOperationException("Failed to create forked session");
            }
        }
        else
        {
            if (targetLeafId is null) oldManager.ResetForFork(previousFile);
            else oldManager.ResetToBranched(targetLeafId);
            manager = oldManager;
        }
        await ReplaceSessionWithExtensionsAsync(manager, "fork", previousFile, manager.SessionFile, () => CreateSessionRuntime(manager));
        return new JsonObject
        {
            ["cancelled"] = false,
            ["invalidateOld"] = true,
            ["context"] = _runtime.Extensions?.BuildContextSnapshot() ?? new JsonObject(),
        };
    }

    private async Task<JsonNode?> ExtensionSwitchSessionAsync(JsonObject args)
    {
        var sessionPath = PiJson.Str(args, "sessionPath") ?? "";
        var resolvedPath = PiPaths.ResolvePath(sessionPath, _session.Cwd);
        var before = _runtime.Extensions is null || !_runtime.Extensions.IsLoaded
            ? null
            : await _runtime.Extensions.EmitEventAsync(new JsonObject
            {
                ["type"] = "session_before_switch",
                ["reason"] = "resume",
                ["targetSessionFile"] = resolvedPath,
            }) as JsonObject;
        if (PiJson.Bool(before, "cancel") == true) return new JsonObject { ["cancelled"] = true };
        if (_session.IsStreaming) await _session.AbortAsync();
        if (!File.Exists(resolvedPath)) throw new InvalidOperationException($"Session file not found: {resolvedPath}");
        var oldManager = _session.SessionManager;
        var manager = SessionManager.Open(resolvedPath, oldManager.SessionDir);
        if (!Directory.Exists(manager.Cwd)) throw new InvalidOperationException($"Session working directory does not exist: {manager.Cwd}");
        var previousFile = oldManager.SessionFile;
        await ReplaceSessionWithExtensionsAsync(manager, "resume", previousFile, manager.SessionFile);
        return new JsonObject
        {
            ["cancelled"] = false,
            ["invalidateOld"] = true,
            ["context"] = _runtime.Extensions?.BuildContextSnapshot() ?? new JsonObject(),
        };
    }

    private async Task<JsonNode?> ExtensionNavigateTreeAsync(JsonObject args)
    {
        var targetId = PiJson.Str(args, "targetId") ?? "";
        var result = await _session.NavigateTreeAsync(
            targetId,
            PiJson.Bool(args, "summarize") ?? false,
            PiJson.Str(args, "customInstructions"),
            PiJson.Bool(args, "replaceInstructions") ?? false,
            PiJson.Str(args, "label"));
        return new JsonObject { ["cancelled"] = result.Cancelled };
    }

    private void WriteRecord(JsonObject record)
    {
        var line = PiJson.Stringify(record) + "\n";
        lock (_writeLock)
        {
            Console.Out.Write(line);
            Console.Out.Flush();
        }
    }

    private static JsonObject Success(JsonObject command, string commandName, JsonObject? data = null)
    {
        var o = new JsonObject();
        if (command.TryGetPropertyValue("id", out var id) && id is not null) o["id"] = id.DeepClone();
        o["type"] = "response";
        o["command"] = commandName;
        o["success"] = true;
        if (data is not null) o["data"] = data;
        return o;
    }

    private static JsonObject Error(JsonObject command, string commandName, string message)
    {
        var o = new JsonObject();
        if (command.TryGetPropertyValue("id", out var id) && id is not null) o["id"] = id.DeepClone();
        o["type"] = "response";
        o["command"] = commandName;
        o["success"] = false;
        o["error"] = message;
        return o;
    }

    private bool _shuttingDown;
    private bool _shutdownRequested;
    private bool _inputReady;
    private readonly TaskCompletionSource<int> _shutdownCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void CheckShutdown()
    {
        if (_shuttingDown || !_shutdownRequested || !_inputReady) return;
        if (_activeCommands > 0 || _session.IsStreaming) return;
        _ = ShutdownAsync(0);
    }

    private Task ShutdownAsync(int exitCode)
    {
        if (_shuttingDown) return Task.CompletedTask;
        _shuttingDown = true;
        _shutdownCts.Cancel();
        Environment.ExitCode = exitCode;
        _shutdownCompletion.TrySetResult(exitCode);
        return Task.CompletedTask;
    }

    public async Task<int> RunAsync()
    {
        await BindExtensionsAsync();
        var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var buffer = new StringBuilder();
        var charBuf = new char[8192];
        var pendingTasks = new List<Task>();
        void Launch(string line)
        {
            var t = HandleLineAsync(line);
            lock (pendingTasks) pendingTasks.Add(t);
        }
        _inputReady = true;
        CheckShutdown();
        while (!_shuttingDown)
        {
            int n;
            try { n = await reader.ReadAsync(charBuf.AsMemory(), _shutdownCts.Token); }
            catch (OperationCanceledException) { break; }
            catch { break; }
            if (_shuttingDown) break;
            if (n == 0)
            {
                if (buffer.Length > 0)
                {
                    var line = buffer.ToString();
                    if (line.EndsWith('\r')) line = line[..^1];
                    Launch(line);
                }
                break;
            }
            var text = new string(charBuf, 0, n);
            var pos = 0;
            while (true)
            {
                var nl = text.IndexOf('\n', pos);
                if (nl == -1)
                {
                    buffer.Append(text, pos, text.Length - pos);
                    break;
                }
                buffer.Append(text, pos, nl - pos);
                var line = buffer.ToString();
                buffer.Clear();
                if (line.EndsWith('\r')) line = line[..^1];
                Launch(line);
                pos = nl + 1;
            }
        }
        // EOF: wait for launched command handlers and active prompt/run tasks to finish before exit.
        while (true)
        {
            Task[] arr;
            lock (pendingTasks) arr = pendingTasks.Where(t => !t.IsCompleted).ToArray();
            if (arr.Length == 0) break;
            try { await Task.WhenAll(arr); } catch { }
        }
        while (_session.IsStreaming || _activeCommands > 0) await Task.Delay(10);
        _unsubscribe?.Invoke();
        _unsubscribe = null;
        return _shutdownCompletion.Task.IsCompleted ? await _shutdownCompletion.Task : 0;
    }

    private async Task HandleLineAsync(string line)
    {
        JsonObject? command;
        try
        {
            command = PiJson.Parse(line) as JsonObject ?? throw new InvalidOperationException("Command must be a JSON object");
        }
        catch (Exception ex)
        {
            var msg = PiJson.DescribeJsonParseError(line, ex);
            WriteRecord(Error(new JsonObject(), "parse", $"Failed to parse command: {msg}"));
            return;
        }
        var type = PiJson.Str(command, "type") ?? "";
        if (type == "extension_ui_response")
        {
            _extensionUi.HandleResponse(command);
            return;
        }
        _activeCommands++;
        try
        {
            if (type == "prompt")
            {
                // Respond as soon as preflight succeeds; run continues asynchronously.
                var id = command["id"]?.DeepClone();
                var message = PiJson.Str(command, "message") ?? "";
                var images = (PiJson.Arr(command, "images") ?? new JsonArray()).OfType<JsonObject>().Select(x => (JsonObject)x.DeepClone()).ToList();
                var behavior = PiJson.Str(command, "streamingBehavior");
                var responseSent = false;
                var task = _session.PromptAsync(message, images.Count > 0 ? images : null, true, disposition =>
                {
                    responseSent = true;
                    WriteRecord(Success(command, "prompt", new JsonObject { ["disposition"] = disposition }));
                }, behavior);
                _ = task.ContinueWith(t =>
                {
                    if (t.IsFaulted && !responseSent)
                        WriteRecord(Error(command, "prompt", t.Exception?.GetBaseException().Message ?? "Failed"));
                    _activeCommands--;
                    CheckShutdown();
                }, TaskScheduler.Default);
                return;
            }
            if (type == "abort_retry")
            {
                await _session.AbortRetryAsync(() => WriteRecord(Success(command, "abort_retry")));
                return;
            }
            var response = await HandleCommandAsync(command, type);
            if (response is not null) WriteRecord(response);
        }
        catch (Exception ex)
        {
            WriteRecord(Error(command, type, ex.Message));
        }
        finally
        {
            if (type != "prompt") _activeCommands--;
            CheckShutdown();
        }
    }

    private async Task<JsonObject?> HandleCommandAsync(JsonObject command, string type)
    {
        switch (type)
        {
            case "steer":
            {
                var imgs = (PiJson.Arr(command, "images") ?? new JsonArray()).OfType<JsonObject>().Select(x => (JsonObject)x.DeepClone()).ToList();
                var disposition = await _session.SteerAsync(PiJson.Str(command, "message") ?? "", imgs.Count > 0 ? imgs : null);
                return Success(command, "steer", new JsonObject { ["disposition"] = disposition });
            }
            case "follow_up":
            {
                var imgs = (PiJson.Arr(command, "images") ?? new JsonArray()).OfType<JsonObject>().Select(x => (JsonObject)x.DeepClone()).ToList();
                var disposition = await _session.FollowUpAsync(PiJson.Str(command, "message") ?? "", imgs.Count > 0 ? imgs : null);
                return Success(command, "follow_up", new JsonObject { ["disposition"] = disposition });
            }
            case "abort":
                await _session.AbortAsync();
                return Success(command, "abort");
            case "clear_queue":
            {
                var (steering, followUp) = _session.ClearQueue();
                return Success(command, "clear_queue", new JsonObject
                {
                    ["steering"] = new JsonArray(steering.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
                    ["followUp"] = new JsonArray(followUp.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
                });
            }
            case "new_session":
            {
                if (_session.IsStreaming) await _session.AbortAsync();
                var parentSession = PiJson.Str(command, "parentSession");
                var oldManager = _session.SessionManager;
                var previousFile = oldManager.SessionFile;
                var manager = oldManager.IsPersisted
                    ? SessionManager.Create(oldManager.Cwd, oldManager.SessionDir, null, parentSession)
                    : SessionManager.InMemory(oldManager.Cwd);
                if (!oldManager.IsPersisted && parentSession is not null)
                {
                    // In-memory sessions retain no header parent unless persisted.
                }
                await ReplaceSessionWithExtensionsAsync(manager, "new", previousFile, manager.SessionFile);
                return Success(command, "new_session", new JsonObject { ["cancelled"] = false });
            }
            case "get_state":
            {
                var o = new JsonObject
                {
                    ["thinkingLevel"] = _session.ThinkingLevel,
                    ["isStreaming"] = _session.IsStreaming,
                    ["isCompacting"] = _session.IsCompacting,
                    ["steeringMode"] = _session.SteeringMode,
                    ["followUpMode"] = _session.FollowUpMode,
                    ["sessionFile"] = _session.SessionManager.SessionFile,
                    ["sessionId"] = _session.SessionManager.SessionId,
                    ["autoCompactionEnabled"] = _session.AutoCompactionEnabled,
                    ["messageCount"] = _session.Messages.Count,
                    ["pendingMessageCount"] = _session.PendingMessageCount,
                };
                if (_session.Model is not null) o["model"] = _session.Model.ToJson();
                if (_session.SessionManager.SessionFile is null) o.Remove("sessionFile");
                if (_session.SessionName is not null) o["sessionName"] = _session.SessionName;
                return Success(command, "get_state", o);
            }
            case "set_model":
            {
                var provider = PiJson.Str(command, "provider") ?? "";
                var modelId = PiJson.Str(command, "modelId") ?? "";
                var model = _runtime.ModelRuntime.GetAvailable().FirstOrDefault(m => m.Provider == provider && m.Id == modelId);
                if (model is null) return Error(command, "set_model", $"Model not found: {provider}/{modelId}");
                _session.SetModel(model);
                return Success(command, "set_model", model.ToJson());
            }
            case "cycle_model":
            {
                var result = _session.CycleModel();
                if (result is null) return Success(command, "cycle_model", null);
                return Success(command, "cycle_model", new JsonObject
                {
                    ["model"] = result.Value.Model.ToJson(),
                    ["thinkingLevel"] = result.Value.ThinkingLevel,
                    ["isScoped"] = result.Value.IsScoped,
                });
            }
            case "get_available_models":
            {
                var models = _runtime.ModelRuntime.GetAvailable();
                var arr = new JsonArray();
                foreach (var m in models) arr.Add(m.ToJson());
                return Success(command, "get_available_models", new JsonObject { ["models"] = arr });
            }
            case "set_thinking_level":
                _session.SetThinkingLevel(PiJson.Str(command, "level") ?? "off");
                return Success(command, "set_thinking_level");
            case "cycle_thinking_level":
            {
                var level = _session.CycleThinkingLevel();
                return level is null ? Success(command, "cycle_thinking_level", null) : Success(command, "cycle_thinking_level", new JsonObject { ["level"] = level });
            }
            case "get_available_thinking_levels":
            {
                var levels = _session.GetAvailableThinkingLevels();
                return Success(command, "get_available_thinking_levels", new JsonObject { ["levels"] = new JsonArray(levels.Select(l => (JsonNode?)JsonValue.Create(l)).ToArray()) });
            }
            case "set_steering_mode":
                _session.SteeringMode = PiJson.Str(command, "mode") ?? "one-at-a-time";
                return Success(command, "set_steering_mode");
            case "set_follow_up_mode":
                _session.FollowUpMode = PiJson.Str(command, "mode") ?? "one-at-a-time";
                return Success(command, "set_follow_up_mode");
            case "set_auto_compaction":
                _session.AutoCompactionEnabled = PiJson.Bool(command, "enabled") ?? true;
                return Success(command, "set_auto_compaction");
            case "set_auto_retry":
                _session.AutoRetryEnabled = PiJson.Bool(command, "enabled") ?? true;
                return Success(command, "set_auto_retry");
            case "abort_bash":
                _session.AbortBash();
                return Success(command, "abort_bash");
            case "get_session_stats":
                return Success(command, "get_session_stats", _session.GetSessionStats());
            case "get_entries":
            {
                var entries = _session.SessionManager.Entries.ToList();
                if (command.TryGetPropertyValue("since", out var sinceNode) && sinceNode is not null)
                {
                    var since = PiJson.Str(command, "since") ?? "";
                    var idx = entries.FindIndex(e => PiJson.Str(e, "id") == since);
                    if (idx == -1) return Error(command, "get_entries", $"Entry not found: {since}");
                    entries = entries.Skip(idx + 1).ToList();
                }
                return Success(command, "get_entries", new JsonObject
                {
                    ["entries"] = new JsonArray(entries.Select(e => (JsonNode?)e.DeepClone()).ToArray()),
                    ["leafId"] = _session.SessionManager.LeafId,
                });
            }
            case "get_tree":
            {
                var tree = _session.SessionManager.GetTree();
                return Success(command, "get_tree", new JsonObject
                {
                    ["tree"] = new JsonArray(tree.Select(e => (JsonNode?)e.DeepClone()).ToArray()),
                    ["leafId"] = _session.SessionManager.LeafId,
                });
            }
            case "get_last_assistant_text":
                return Success(command, "get_last_assistant_text", new JsonObject { ["text"] = _session.GetLastAssistantTextFromBranch() });
            case "set_session_name":
            {
                var name = (PiJson.Str(command, "name") ?? "").Trim();
                if (name.Length == 0) return Error(command, "set_session_name", "Session name cannot be empty");
                _session.SetSessionName(name);
                return Success(command, "set_session_name");
            }
            case "get_messages":
            {
                var arr = new JsonArray(_session.Messages.Select(m => (JsonNode?)m.DeepClone()).ToArray());
                return Success(command, "get_messages", new JsonObject { ["messages"] = arr });
            }
            case "get_fork_messages":
            {
                var msgs = _session.GetUserMessagesForForking();
                return Success(command, "get_fork_messages", new JsonObject { ["messages"] = new JsonArray(msgs.Select(m => (JsonNode?)m.DeepClone()).ToArray()) });
            }
            case "get_commands":
            {
                var commands = new JsonArray();
                if (_runtime.Extensions is not null)
                {
                    foreach (var ec in _runtime.Extensions.Commands)
                    {
                        var eo = new JsonObject
                        {
                            ["name"] = ec.Name,
                            ["source"] = "extension",
                            ["sourceInfo"] = _runtime.Extensions.SourceInfoFor(ec.ExtensionPath),
                        };
                        if (ec.Description is not null) eo["description"] = ec.Description;
                        commands.Add(eo);
                    }
                }
                if (!_runtime.Args.NoExtensions)
                {
                    var regs = new List<(string Kind, string Name, string Path)>();
                    if (_runtime.Extensions is not null)
                    {
                        foreach (var t in _runtime.Extensions.Tools) regs.Add(("tool", t.Name, t.ExtensionPath));
                        foreach (var cm in _runtime.Extensions.Commands) regs.Add(("command", cm.Name, cm.ExtensionPath));
                        foreach (var fl in _runtime.Extensions.Flags) regs.Add(("flag", fl.Name, fl.ExtensionPath));
                    }
                    var builtins = BuiltinExtensions.Resolve(_runtime.Settings, _runtime.Args.NoExtensions, _runtime.Args.NoMcp, _runtime.Args.Extensions, regs);
                    if (builtins.IsEnabled("llama.cpp"))
                        commands.Add(new JsonObject
                        {
                            ["name"] = "llama",
                            ["description"] = "Manage llama.cpp router models",
                            ["source"] = "extension",
                            ["sourceInfo"] = new JsonObject
                            {
                                ["path"] = "builtin:llama.cpp", ["source"] = "builtin", ["scope"] = "temporary", ["origin"] = "top-level",
                            },
                        });
                    if (builtins.IsEnabled("mcp"))
                        commands.Add(new JsonObject
                        {
                            ["name"] = "mcp",
                            ["description"] = "Manage MCP servers: sign in, reconnect, enable or disable, and change exposure",
                            ["source"] = "extension",
                            ["sourceInfo"] = new JsonObject
                            {
                                ["path"] = "builtin:mcp", ["source"] = "builtin", ["scope"] = "temporary", ["origin"] = "top-level",
                            },
                        });
                }
                foreach (var t in _runtime.ResourceLoader.PromptTemplates)
                {
                    commands.Add(new JsonObject
                    {
                        ["name"] = t.Name,
                        ["description"] = t.Description,
                        ["source"] = "prompt",
                        ["sourceInfo"] = t.SourceInfo?.DeepClone() ?? new JsonObject
                        {
                            ["path"] = t.FilePath,
                            ["source"] = "local",
                            ["scope"] = PiPaths.IsPathWithin(PiPaths.ResolvePath(_runtime.AgentDir), t.FilePath) ? "user" : "project",
                            ["origin"] = "top-level",
                        },
                    });
                }
                foreach (var s in _runtime.ResourceLoader.Skills)
                {
                    commands.Add(new JsonObject
                    {
                        ["name"] = $"skill:{s.Name}",
                        ["description"] = s.Description,
                        ["source"] = "skill",
                        ["sourceInfo"] = s.SourceInfo?.DeepClone() ?? new JsonObject
                        {
                            ["path"] = s.FilePath,
                            ["source"] = "local",
                            ["scope"] = PiPaths.IsPathWithin(PiPaths.ResolvePath(_runtime.AgentDir), s.FilePath) ? "user" : "project",
                            ["origin"] = "top-level",
                        },
                    });
                }
                return Success(command, "get_commands", new JsonObject { ["commands"] = commands });
            }
            case "compact":
            {
                var result = await _session.CompactAsync(PiJson.Str(command, "customInstructions"));
                return Success(command, "compact", result.ToJson());
            }
            case "bash":
                return await HandleBashAsync(command);
            case "switch_session":
            {
                if (_session.IsStreaming) await _session.AbortAsync();
                var sessionPath = PiJson.Str(command, "sessionPath") ?? "";
                if (!File.Exists(PiPaths.ResolvePath(sessionPath, _session.Cwd)))
                    throw new InvalidOperationException($"Session file not found: {PiPaths.ResolvePath(sessionPath, _session.Cwd)}");
                var oldManager = _session.SessionManager;
                var previousFile = oldManager.SessionFile;
                var manager = SessionManager.Open(sessionPath, oldManager.SessionDir);
                if (!Directory.Exists(manager.Cwd))
                    throw new InvalidOperationException($"Session working directory does not exist: {manager.Cwd}");
                await ReplaceSessionWithExtensionsAsync(manager, "resume", previousFile, manager.SessionFile);
                return Success(command, "switch_session", new JsonObject { ["cancelled"] = false });
            }
            case "fork":
            {
                if (_session.IsStreaming) await _session.AbortAsync();
                var entryId = PiJson.Str(command, "entryId") ?? "";
                var selectedEntry = _session.SessionManager.GetEntry(entryId)
                    ?? throw new InvalidOperationException("Invalid entry ID for forking");
                if (PiJson.Str(selectedEntry, "type") != "message" ||
                    PiJson.Str(PiJson.Obj(selectedEntry, "message"), "role") != "user")
                    throw new InvalidOperationException("Invalid entry ID for forking");
                var targetLeafId = PiJson.Str(selectedEntry, "parentId");
                var selectedText = Transcript.ContentText(PiJson.Obj(selectedEntry, "message")?["content"], "");
                var oldManager = _session.SessionManager;
                var previousSessionFile = oldManager.SessionFile;
                SessionManager manager;
                if (oldManager.IsPersisted)
                {
                    var currentSessionFile = oldManager.SessionFile
                        ?? throw new InvalidOperationException("Persisted session is missing a session file");
                    if (!File.Exists(currentSessionFile))
                        throw new InvalidOperationException("This session has not been saved yet. Send a message before cloning or forking it.");
                    if (targetLeafId is null)
                    {
                        manager = SessionManager.Create(oldManager.Cwd, oldManager.SessionDir, null, currentSessionFile);
                    }
                    else
                    {
                        manager = SessionManager.Open(currentSessionFile, oldManager.SessionDir, oldManager.Cwd);
                        var forkedPath = manager.CreateBranchedSession(targetLeafId);
                        if (forkedPath is null) throw new InvalidOperationException("Failed to create forked session");
                    }
                }
                else
                {
                    if (targetLeafId is null) oldManager.ResetForFork(previousSessionFile);
                    else oldManager.ResetToBranched(targetLeafId);
                    manager = oldManager;
                }
                await ReplaceSessionWithExtensionsAsync(manager, "fork", previousSessionFile, manager.SessionFile);
                var data = new JsonObject { ["cancelled"] = false };
                data["text"] = selectedText;
                return Success(command, "fork", data);
            }
            case "clone":
            {
                var leafId = _session.SessionManager.LeafId
                    ?? throw new InvalidOperationException("Cannot clone session: no current entry selected");
                if (_session.IsStreaming) await _session.AbortAsync();
                var oldManager = _session.SessionManager;
                SessionManager manager;
                if (oldManager.IsPersisted)
                {
                    var currentSessionFile = oldManager.SessionFile
                        ?? throw new InvalidOperationException("Persisted session is missing a session file");
                    if (!File.Exists(currentSessionFile))
                        throw new InvalidOperationException("This session has not been saved yet. Send a message before cloning or forking it.");
                    manager = SessionManager.Open(currentSessionFile, oldManager.SessionDir, oldManager.Cwd);
                    var forkedPath = manager.CreateBranchedSession(leafId);
                    if (forkedPath is null) throw new InvalidOperationException("Failed to create forked session");
                }
                else
                {
                    oldManager.ResetToBranched(leafId);
                    manager = oldManager;
                }
                var clonePreviousFile = oldManager.SessionFile;
                await ReplaceSessionWithExtensionsAsync(manager, "fork", clonePreviousFile, manager.SessionFile);
                return Success(command, "clone", new JsonObject { ["cancelled"] = false });
            }
            case "export_html":
            {
                var outputPath = PiJson.Str(command, "outputPath");
                var tools = new JsonArray(_session.GetDeclaredTools().Select(t => (JsonNode?)new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = PiJson.Str(t.Declaration, "description"),
                    ["parameters"] = t.Declaration["parameters"]?.DeepClone(),
                }).ToArray());
                var exported = SessionExportHtml.ExportSessionToHtml(_session.SessionManager, outputPath, "", tools, _session.Cwd);
                return Success(command, "export_html", new JsonObject { ["path"] = exported });
            }
            default:
                return Error(command, type, $"Unknown command: {type}");
        }
    }

    private async Task<JsonObject> HandleBashAsync(JsonObject command)
    {
        var bashCommand = PiJson.Str(command, "command") ?? "";
        var exclude = PiJson.Bool(command, "excludeFromContext") ?? false;
        var id = command.TryGetPropertyValue("id", out var idNode) && idNode is not null ? PiJson.Str(command, "id") : null;
        var data = await _session.ExecuteBashAsync(bashCommand, exclude, id);
        return Success(command, "bash", data);
    }
}
