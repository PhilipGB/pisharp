using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Config;
using PiSharp.Core.Extensions;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;
using PiSharp.Core.Paths;
using PiSharp.Core.Providers;
using PiSharp.Core.Tools;

namespace PiSharp.Core.Session;

public sealed partial class AgentSessionOptions
{
    public required string Cwd { get; init; }
    public required string AgentDir { get; init; }
    public required ModelRuntime ModelRuntime { get; init; }
    public required SessionManager SessionManager { get; init; }
    public required ResourceLoader ResourceLoader { get; init; }
    public ModelInfo? Model { get; set; }
    public string ThinkingLevel { get; set; } = "medium";
    public List<ITool> Tools { get; set; } = new();
    public JsonObject Settings { get; set; } = new();
    public bool AutoCompactionEnabled { get; set; } = true;
    public bool AutoRetryEnabled { get; set; } = true;
    public int RetryMaxRetries { get; set; } = 3;
    public int RetryBaseDelayMs { get; set; } = 2000;
    public string SteeringMode { get; set; } = "one-at-a-time";
    public string FollowUpMode { get; set; } = "one-at-a-time";
    public string CacheWarmingMode { get; set; } = "idle";
    public string Transport { get; set; } = "auto";
    public int HttpIdleTimeoutMs { get; set; } = 300_000;
    public int? ProviderRetryTimeoutMs { get; set; }
    public int? ProviderRetryMaxRetries { get; set; }
    public int ProviderRetryMaxRetryDelayMs { get; set; } = 60_000;
}

public sealed class TreeNavigationTarget
{
    public string? NewLeafId { get; init; }
    public string? EditorText { get; init; }
}

public sealed class NavigateTreeResult
{
    public string? EditorText { get; init; }
    public bool Cancelled { get; init; }
    public bool Aborted { get; init; }
    public JsonObject? SummaryEntry { get; init; }
}

public sealed partial class AgentSession
{
    public string Cwd { get; }
    public string AgentDir { get; }
    public ModelRuntime ModelRuntime { get; }
    public SessionManager SessionManager { get; }
    public ResourceLoader ResourceLoader { get; }
    public ModelInfo? Model { get; set; }
    public string ThinkingLevel { get; set; }
    public List<ITool> Tools { get; }
    public Dictionary<string, ITool> ToolsByName => Tools.ToDictionary(t => t.Name);
    public JsonObject Settings { get; }
    public bool AutoCompactionEnabled { get; set; }
    public bool AutoRetryEnabled { get; set; }
    public int RetryMaxRetries { get; set; }
    public int RetryBaseDelayMs { get; set; }
    public string SteeringMode { get; set; }
    public string FollowUpMode { get; set; }
    public string CacheWarmingMode { get; set; }
    public string Transport { get; set; }
    public int HttpIdleTimeoutMs { get; set; }
    public int? ProviderRetryTimeoutMs { get; set; }
    public int? ProviderRetryMaxRetries { get; set; }
    public int ProviderRetryMaxRetryDelayMs { get; set; }
    public bool IsStreaming { get; private set; }
    public bool IsCompacting { get; private set; }
    public string? RetryInProgress { get; private set; }

    private readonly List<Action<JsonObject>> _listeners = new();
    private readonly Queue<(string Text, List<JsonObject>? Images)> _steering = new();
    private readonly Queue<(string Text, List<JsonObject>? Images)> _followUp = new();
    private CancellationTokenSource? _runCts;
    private List<JsonObject> _runMessages = new();
    private readonly List<JsonObject> _transcript = new();
    private bool _transcriptInitialized;
    private int _retryAttempt;
    private bool _aborted;
    private string? _lastAssistantText;
    private JsonObject? _lastAssistantMessage;
    private string? _lastAssistantEntryId;
    private bool _overflowRecoveryAttempted;
    private CancellationTokenSource? _retryDelayCts;
    private TaskCompletionSource? _retryAbortedSignal;
    private TaskCompletionSource? _retryAbortRelease;
    private readonly object _retryLock = new();
    private readonly CacheWarmer _cacheWarmer;

    public AgentSession(AgentSessionOptions options)
    {
        Cwd = PiPaths.ResolvePath(options.Cwd);
        AgentDir = PiPaths.ResolvePath(options.AgentDir);
        ModelRuntime = options.ModelRuntime;
        SessionManager = options.SessionManager;
        ResourceLoader = options.ResourceLoader;
        Model = options.Model;
        ThinkingLevel = options.ThinkingLevel;
        Tools = options.Tools;
        Settings = options.Settings;
        AutoCompactionEnabled = options.AutoCompactionEnabled;
        AutoRetryEnabled = options.AutoRetryEnabled;
        RetryMaxRetries = options.RetryMaxRetries;
        RetryBaseDelayMs = options.RetryBaseDelayMs;
        SteeringMode = options.SteeringMode;
        FollowUpMode = options.FollowUpMode;
        CacheWarmingMode = options.CacheWarmingMode;
        Transport = options.Transport;
        HttpIdleTimeoutMs = options.HttpIdleTimeoutMs;
        ProviderRetryTimeoutMs = options.ProviderRetryTimeoutMs;
        ProviderRetryMaxRetries = options.ProviderRetryMaxRetries;
        ProviderRetryMaxRetryDelayMs = options.ProviderRetryMaxRetryDelayMs;
        _cacheWarmer = new CacheWarmer(
            () => CacheWarmingMode,
            () => SessionManager.GetBranch(),
            (kind, provider, modelId, usage, note) => SessionManager.AppendUsage(kind, provider, modelId, usage, note));
        _cacheWarmer.OnWarmed = entry => Emit(new JsonObject { ["type"] = "entry_appended", ["entry"] = entry.DeepClone() });
        if (SessionManager.BuildSessionContext().Messages.Count > 0)
        {
            _transcript = SessionManager.BuildSessionContext().Messages;
            _transcriptInitialized = true;
        }
        var context = SessionManager.BuildSessionContext();
        var hasExisting = context.Messages.Count > 0;
        var hasThinkingEntry = SessionManager.Entries.Any(e => PiJson.Str(e, "type") == "thinking_level_change");
        if (Model is null)
        {
            var branchSelection = VirtualModels.GetBranchSelection(SessionManager.GetBranch(), (provider, id) => ModelRuntime.GetModel(provider, id));
            if (branchSelection is { } sel)
            {
                var restored = ModelRuntime.GetModel(sel.Provider, sel.ModelId);
                if (restored is not null) Model = restored;
            }
            if (Model is null && context.Model is { } m)
            {
                var restored = ModelRuntime.GetModel(m.Item1, m.Item2);
                if (restored is not null) Model = restored;
            }
        }
        if (hasThinkingEntry || SessionManager.Entries.Any(e => PiJson.Str(e, "type") == "model_change"))
            ThinkingLevel = context.ThinkingLevel;
        if (hasExisting)
        {
            if (!hasThinkingEntry) SessionManager.AppendThinkingLevelChange(ThinkingLevel);
        }
        else
        {
            if (Model is not null) SessionManager.AppendModelChange(Model.Provider, Model.Id);
            SessionManager.AppendThinkingLevelChange(ThinkingLevel);
        }
    }

    public IReadOnlyList<JsonObject> Messages => _transcript;
    public string SystemPrompt
    {
        get
        {
            var state = BuildSystemPromptState();
            var msg = new JsonObject
            {
                ["role"] = "system",
                ["content"] = state["content"]?.DeepClone(),
                ["sections"] = state["sections"]?.DeepClone(),
            };
            return SystemPromptBuilder.GetSystemMessageText(msg);
        }
    }
    public string? SessionName => SessionManager.GetSessionName();
    public string[] GetActiveToolNames() => GetDeclaredTools().Select(t => t.Name).ToArray();
    public string? LastAssistantText => _lastAssistantText;
    public JsonObject? LastAssistantMessage => _lastAssistantMessage;
    public int PendingMessageCount => _steering.Count + _followUp.Count;
    public IReadOnlyList<string> GetSteeringMessages() => _steering.Select(s => s.Text).ToList();
    public IReadOnlyList<string> GetFollowUpMessages() => _followUp.Select(s => s.Text).ToList();
    public JsonObject? CacheWarmingStatus => _cacheWarmer.Status();

    public ExtensionRunner? Extensions { get; set; }
    public Func<JsonObject, Task<JsonObject?>>? BeforeToolCallHook { get; set; }
    public Func<JsonObject, Task<JsonObject?>>? AfterToolCallHook { get; set; }
    public Func<JsonObject, Task<JsonObject?>>? InputHook { get; set; }
    public Func<JsonObject, Task>? ExtensionEventHook { get; set; }

    /// <summary>Runs immediately before every conversational provider request.</summary>
    public Func<JsonObject, CancellationToken, Task<JsonObject?>>? PrepareRequestHook { get; set; }
    /// <summary>Runs after a turn's assistant/tool messages are finalized and before turn_end.</summary>
    public Func<JsonObject, CancellationToken, Task<JsonObject?>>? FinishTurnHook { get; set; }
    /// <summary>Runs before every turn after the first to update context/messages/model/thinking level.</summary>
    public Func<JsonObject, CancellationToken, Task<JsonObject?>>? PrepareNextTurnHook { get; set; }
    /// <summary>Legacy signal-only prepareNextTurn hook, used when PrepareNextTurnHook is unset.</summary>
    public Func<CancellationToken, Task<JsonObject?>>? PrepareNextTurnSignalHook { get; set; }

    public Action Subscribe(Action<JsonObject> listener)
    {
        _listeners.Add(listener);
        return () => _listeners.Remove(listener);
    }

    private readonly object _emitLock = new();
    private void Emit(JsonObject ev)
    {
        lock (_emitLock)
        {
            foreach (var l in _listeners.ToList()) l(ev);
        }
    }

    public void EmitPublicEvent(JsonObject ev) => Emit(ev);

    private JsonObject ToolDeclarationForRequest(ITool tool)
    {
        var declaration = tool.Declaration;
        var hasCodemode = GetDeclaredTools().Any(t => t.Name == "codemode");
        if (!hasCodemode) return declaration;
        string? suffix = tool.Name switch
        {
            "read" => "\n\nCodemode: `tools.read(args)` resolves to `string | { data: string; mimeType: string; note: string; type: \"image\"; }`.",
            "bash" => "\n\nCodemode: `tools.bash(args)` resolves to `{ output, truncated, full_output_path?, full_output_error?, exit_code, wall_time_seconds }`.",
            _ => null,
        };
        if (suffix is null) return declaration;
        var desc = PiJson.Str(declaration, "description") ?? "";
        declaration["description"] = desc + suffix;
        return declaration;
    }

    private JsonObject BuildSystemPromptState()
    {
        var declaredTools = GetDeclaredTools();
        var opts = new SystemPromptOptions
        {
            CustomPrompt = ResourceLoader.SystemPrompt,
            SelectedTools = declaredTools.Select(t => t.Name).ToList(),
            ToolSnippets = declaredTools.Where(t => t.PromptSnippet is not null).ToDictionary(t => t.Name, t => t.PromptSnippet!),
            ToolGuidelines = declaredTools.ToDictionary(t => t.Name, t => t.PromptGuidelines.ToList()),
            AppendSystemPrompt = string.Join("\n\n", ResourceLoader.AppendSystemPrompt),
            Cwd = Cwd,
            ContextFiles = ResourceLoader.ContextFiles,
            Skills = ResourceLoader.Skills,
            Model = Model is null ? null : new PromptModel(Model.Id, Model.Name, Model.Provider),
        };
        var state = SystemPromptBuilder.BuildState(opts);
        return new JsonObject
        {
            ["content"] = state.Content,
            ["sections"] = state.Sections?.DeepClone(),
        };
    }

    private (JsonObject? SystemMessage, List<JsonObject> Messages) PrepareInitialPrompt(string text, List<JsonObject>? images, List<JsonObject> prompts)
    {
        var pending = new List<JsonObject>();
        var current = _transcriptInitialized ? _transcript : SessionManager.BuildSessionContext().Messages;
        if (!_transcriptInitialized)
        {
            _transcript.Clear();
            _transcript.AddRange(current);
            _transcriptInitialized = true;
        }
        var desired = BuildSystemPromptState();
        var desiredContent = _forcedSystemPromptForRun ?? PiJson.Str(desired, "content") ?? "";
        var desiredSections = _forcedSystemPromptForRun is not null ? null : desired["sections"] as JsonObject;
        var hasSystem = current.Any(m => PiJson.Str(m, "role") == "system");
        var prevSystem = Transcript.GetCurrentSystemMessage(current) ?? new JsonObject();
        var prevContent = SystemPromptBuilder.ContentText(prevSystem["content"]);
        var prevSections = new JsonObject();
        foreach (var msg in current)
        {
            if (PiJson.Str(msg, "role") != "system" || msg["sections"] is not JsonObject sec) continue;
            foreach (var (k, v) in sec)
            {
                if (v is null) prevSections.Remove(k);
                else prevSections[k] = v?.DeepClone();
            }
        }
        var prevTools = Transcript.GetCurrentTools(current);
        var desiredTools = GetDeclaredTools().Select(ToolDeclarationForRequest).ToList();
        var toolsAdded = new List<JsonObject>();
        var toolsRemoved = new List<JsonObject>();
        foreach (var t in desiredTools)
        {
            var name = PiJson.Str(t, "name")!;
            var old = prevTools.FirstOrDefault(p => PiJson.Str(p, "name") == name);
            if (old is null) toolsAdded.Add(t);
            else if (PiJson.Stringify(old) != PiJson.Stringify(t))
            {
                toolsRemoved.Add(new JsonObject { ["name"] = name });
                toolsAdded.Add(t);
            }
        }
        foreach (var t in prevTools)
        {
            var name = PiJson.Str(t, "name")!;
            if (!desiredTools.Any(d => PiJson.Str(d, "name") == name)) toolsRemoved.Add(new JsonObject { ["name"] = name });
        }
        JsonObject? systemMessage = null;
        if (!hasSystem)
        {
            systemMessage = new JsonObject
            {
                ["role"] = "system",
                ["content"] = desiredContent,
                ["timestamp"] = PiJson.NowMs(),
            };
            if (desiredSections is not null && desiredSections.Count > 0) systemMessage["sections"] = desiredSections.DeepClone();
            if (toolsAdded.Count > 0)
            {
                var arr = new JsonArray();
                foreach (var t in toolsAdded) arr.Add(t.DeepClone());
                systemMessage["toolsAdded"] = arr;
            }
        }
        else
        {
            JsonObject? patch = null;
            var contentChanged = desiredContent != prevContent;
            if (desiredSections is not null)
            {
                var diff = SystemPromptBuilder.DiffSections(prevSections, desiredSections);
                if (diff is not null) patch = diff;
            }
            if (contentChanged || (patch is not null && patch.Count > 0) || toolsAdded.Count > 0 || toolsRemoved.Count > 0)
            {
                systemMessage = new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = contentChanged ? desiredContent : "",
                    ["timestamp"] = PiJson.NowMs(),
                };
                if (patch is not null && patch.Count > 0) systemMessage["sections"] = patch;
                if (toolsAdded.Count > 0) systemMessage["toolsAdded"] = new JsonArray(toolsAdded.Select(t => (JsonNode?)t.DeepClone()).ToArray());
                if (toolsRemoved.Count > 0) systemMessage["toolsRemoved"] = new JsonArray(toolsRemoved.Select(t => (JsonNode?)t.DeepClone()).ToArray());
            }
        }
        if (systemMessage is not null) pending.Add(systemMessage);
        pending.AddRange(prompts);
        return (systemMessage, pending);
    }

    public async Task PromptAsync(string text, List<JsonObject>? images = null, bool expandTemplates = true, Action<string>? onPreflight = null, string? streamingBehavior = null, string source = "interactive")
    {
        var currentText = text;
        var currentImages = images;
        if (expandTemplates && currentText.StartsWith("/", StringComparison.Ordinal) && Extensions is not null)
        {
            var space = currentText.IndexOf(' ');
            var commandName = space == -1 ? currentText[1..] : currentText[1..space];
            var commandArgs = space == -1 ? "" : currentText[(space + 1)..];
            if (Extensions.Commands.Any(c => c.Name == commandName))
            {
                await Extensions.RunCommandAsync(commandName, commandArgs).ConfigureAwait(false);
                onPreflight?.Invoke("handled");
                return;
            }
        }
        if (Extensions is not null)
        {
            var inputEvent = new JsonObject
            {
                ["type"] = "input",
                ["text"] = currentText,
                ["source"] = source,
            };
            if (currentImages is { Count: > 0 })
                inputEvent["images"] = new JsonArray(currentImages.Select(i => (JsonNode?)i.DeepClone()).ToArray());
            if (streamingBehavior is not null) inputEvent["streamingBehavior"] = streamingBehavior;
            var inputResult = await Extensions.EmitEventAsync(inputEvent).ConfigureAwait(false) as JsonObject;
            var action = PiJson.Str(inputResult, "action");
            if (action == "handled")
            {
                onPreflight?.Invoke("handled");
                return;
            }
            if (action == "transform")
            {
                currentText = PiJson.Str(inputResult, "text") ?? currentText;
                if (inputResult?["images"] is JsonArray imgs)
                    currentImages = imgs.OfType<JsonObject>().Select(x => (JsonObject)x.DeepClone()).ToList();
            }
        }
        var expanded = currentText;
        if (expandTemplates)
        {
            expanded = ExpandSkillCommand(expanded);
            expanded = ResourceLoader.ExpandPromptTemplate(expanded, ResourceLoader.PromptTemplates);
        }
        if (IsStreaming)
        {
            if (string.IsNullOrEmpty(streamingBehavior))
                throw new InvalidOperationException("Agent is already processing. Specify streamingBehavior ('steer' or 'followUp') to queue the message.");
            if (streamingBehavior == "followUp")
            {
                _followUp.Enqueue((expanded, currentImages));
                EmitQueueUpdate();
            }
            else
            {
                _steering.Enqueue((expanded, currentImages));
                EmitQueueUpdate();
            }
            onPreflight?.Invoke("queued");
            await Task.CompletedTask;
            return;
        }
        if (Extensions is not null)
        {
            var hookEvent = new JsonObject
            {
                ["type"] = "before_agent_start",
                ["messageType"] = "user",
                ["prompt"] = expanded,
                ["systemPrompt"] = SystemPrompt,
            };
            if (currentImages is { Count: > 0 })
                hookEvent["images"] = new JsonArray(currentImages.Select(i => (JsonNode?)i.DeepClone()).ToArray());
            var hookResult = await Extensions.EmitEventAsync(hookEvent).ConfigureAwait(false) as JsonObject;
            if (hookResult is not null)
            {
                if (hookResult["messages"] is JsonArray hookMessages)
                {
                    _beforeAgentStartCustomMessages.Clear();
                    foreach (var hm in hookMessages.OfType<JsonObject>())
                    {
                        var custom = new JsonObject
                        {
                            ["role"] = "custom",
                            ["customType"] = PiJson.Str(hm, "customType") ?? "",
                            ["content"] = hm["content"]?.DeepClone() ?? new JsonArray(),
                            ["timestamp"] = PiJson.NowMs(),
                        };
                        if (hm.TryGetPropertyValue("display", out var disp)) custom["display"] = disp?.DeepClone();
                        if (hm.TryGetPropertyValue("details", out var det)) custom["details"] = det?.DeepClone();
                        _beforeAgentStartCustomMessages.Add(custom);
                    }
                }
                if (hookResult["systemPrompt"] is JsonValue spv && spv.TryGetValue<string>(out var sp))
                    _forcedSystemPromptForRun = sp;
            }
        }
        var userMessage = Transcript.CreateUserMessage(expanded, currentImages);
        // Validate model/auth before starting run, matching Pi's prompt preflight.
        if (Model is null) throw new InvalidOperationException("No model selected. Run '/login' or pass --model.");
        var auth = await ModelRuntime.GetAuthAsync(Model);
        if (auth is null) throw new InvalidOperationException(AuthGuidance.FormatNoApiKeyFoundMessage(Model.Provider));
        RecordModelSelection();
        onPreflight?.Invoke("started");
        await StartRunAsync(userMessage);
    }

    /// <summary>
    /// Continue from the current transcript. The tail must be a user or tool-result message, or ferry
    /// queued steering/follow-up input when the tail is an assistant message.
    /// </summary>
    public async Task ContinueAsync()
    {
        if (IsStreaming)
            throw new InvalidOperationException("Agent is already processing. Wait for completion before continuing.");
        if (!_transcriptInitialized)
        {
            _transcript.Clear();
            _transcript.AddRange(SessionManager.BuildSessionContext().Messages);
            _transcriptInitialized = true;
        }
        if (_transcript.Count == 0 || _transcript.All(m => PiJson.Str(m, "role") == "system"))
            throw new InvalidOperationException("No messages to continue from");
        if (Model is null) throw new InvalidOperationException("No model selected. Run '/login' or pass --model.");
        var auth = await ModelRuntime.GetAuthAsync(Model);
        if (auth is null) throw new InvalidOperationException(AuthGuidance.FormatNoApiKeyFoundMessage(Model.Provider));
        var last = _transcript[^1];
        if (PiJson.Str(last, "role") == "assistant")
        {
            var steering = PollQueued(_steering, SteeringMode);
            if (steering.Count > 0)
            {
                await StartContinuationAsync(steering, skipInitialSteeringPoll: true);
                return;
            }
            var followUps = PollQueued(_followUp, FollowUpMode);
            if (followUps.Count > 0)
            {
                await StartContinuationAsync(followUps, skipInitialSteeringPoll: false);
                return;
            }
            throw new InvalidOperationException("Cannot continue from message role: assistant");
        }
        await StartContinuationAsync(new List<PendingLoopMessage>(), skipInitialSteeringPoll: false);
    }

    private void RecordModelSelection()
    {
        var model = Model;
        if (model is null) return;
        var branch = SessionManager.GetBranch();
        var recorded = VirtualModels.GetBranchSelection(branch, (provider, id) => ModelRuntime.GetModel(provider, id));
        if (recorded is null || (recorded.Value.Provider == model.Provider && recorded.Value.ModelId == model.Id)) return;
        var recordedModel = ModelRuntime.GetModel(recorded.Value.Provider, recorded.Value.ModelId);
        if (!VirtualModels.IsVirtualModel(model) && !(recordedModel is not null && VirtualModels.IsVirtualModel(recordedModel))) return;
        SessionManager.AppendModelChange(model.Provider, model.Id);
    }

    private readonly record struct PendingLoopMessage(JsonObject Message, bool FromQueue, JsonArray? SteeringSnapshot = null, JsonArray? FollowUpSnapshot = null);

    private List<PendingLoopMessage> PollQueued(Queue<(string Text, List<JsonObject>? Images)> queue, string mode)
    {
        var result = new List<PendingLoopMessage>();
        void TakeOne()
        {
            var item = queue.Dequeue();
            var steeringSnapshot = new JsonArray(_steering.Select(s => (JsonNode?)JsonValue.Create(s.Text)).ToArray());
            var followUpSnapshot = new JsonArray(_followUp.Select(s => (JsonNode?)JsonValue.Create(s.Text)).ToArray());
            result.Add(new PendingLoopMessage(Transcript.CreateUserMessage(item.Text, item.Images), true, steeringSnapshot, followUpSnapshot));
        }
        if (mode == "all")
        {
            while (queue.Count > 0) TakeOne();
        }
        else if (queue.Count > 0)
        {
            TakeOne();
        }
        return result;
    }

    private async Task StartRunAsync(JsonObject userMessage)
    {
        IsStreaming = true;
        _aborted = false;
        _retryAttempt = 0;
        _runCts = new CancellationTokenSource();
        var runMessages = new List<JsonObject>();
        _runMessages = runMessages;
        try
        {
            var newPrompts = new List<JsonObject> { userMessage };
            if (_beforeAgentStartCustomMessages.Count > 0)
            {
                newPrompts.AddRange(_beforeAgentStartCustomMessages);
                _beforeAgentStartCustomMessages.Clear();
            }
            if (_pendingNextTurnCustomMessages.Count > 0)
            {
                newPrompts.AddRange(_pendingNextTurnCustomMessages);
                _pendingNextTurnCustomMessages.Clear();
            }
            var priorMessages = _transcriptInitialized ? _transcript : SessionManager.BuildSessionContext().Messages;
            var lastPriorAssistant = priorMessages.LastOrDefault(m => PiJson.Str(m, "role") == "assistant");
            if (lastPriorAssistant is not null)
                await CheckCompactionAsync(lastPriorAssistant, false);
            var (_, toEmit) = PrepareInitialPrompt("", null, newPrompts);
            _forcedSystemPromptForRun = null;
            var currentContext = _transcript;
            await PublishAgentStartAsync();
            await PublishTurnStartAsync();
            foreach (var msg in toEmit)
            {
                await PublishMessageStartAsync(msg);
                await PublishMessageEndAsync(msg);
                PersistMessage(msg);
                currentContext.Add((JsonObject)msg.DeepClone());
                runMessages.Add(msg);
            }
            var agentEndEmitted = await RunLoopAsync(currentContext, runMessages, skipInitialSteeringPoll: false, _runCts.Token);
            if (!agentEndEmitted)
                await PublishAgentEndAsync(runMessages, false);
            FlushPendingBashMessages();
            _cacheWarmer.OnAgentSettled();
            await PublishAgentSettledAsync(_aborted);
        }
        catch (Exception ex)
        {
            await EmitRunFailureAsync(ex);
        }
        finally
        {
            IsStreaming = false;
            _runCts?.Dispose();
            _runCts = null;
        }
    }

    private async Task StartContinuationAsync(List<PendingLoopMessage> initialMessages, bool skipInitialSteeringPoll)
    {
        IsStreaming = true;
        _aborted = false;
        _retryAttempt = 0;
        _runCts = new CancellationTokenSource();
        var runMessages = new List<JsonObject>();
        _runMessages = runMessages;
        try
        {
            var currentContext = _transcript;
            await PublishAgentStartAsync();
            await PublishTurnStartAsync();
            foreach (var pending in initialMessages)
            {
                if (pending.FromQueue)
                {
                    if (pending.SteeringSnapshot is not null && pending.FollowUpSnapshot is not null)
                        Emit(new JsonObject { ["type"] = "queue_update", ["steering"] = pending.SteeringSnapshot.DeepClone(), ["followUp"] = pending.FollowUpSnapshot.DeepClone() });
                    else EmitQueueUpdate();
                }
                await PublishMessageStartAsync(pending.Message);
                await PublishMessageEndAsync(pending.Message);
                PersistMessage(pending.Message);
                currentContext.Add((JsonObject)pending.Message.DeepClone());
                runMessages.Add((JsonObject)pending.Message.DeepClone());
            }
            var agentEndEmitted = await RunLoopAsync(currentContext, runMessages, skipInitialSteeringPoll, _runCts.Token);
            if (!agentEndEmitted)
                await PublishAgentEndAsync(runMessages, false);
            FlushPendingBashMessages();
            _cacheWarmer.OnAgentSettled();
            await PublishAgentSettledAsync(_aborted);
        }
        catch (Exception ex)
        {
            await EmitRunFailureAsync(ex);
        }
        finally
        {
            IsStreaming = false;
            _runCts?.Dispose();
            _runCts = null;
        }
    }

    private async Task EmitRunFailureAsync(Exception ex)
    {
        var errorMessage = ex is OperationCanceledException && _aborted ? "Request was aborted" : ex.Message;
        var assistant = Transcript.CreateAssistantMessage(Model!, _aborted ? "aborted" : "error");
        assistant["errorMessage"] = errorMessage;
        assistant["thinkingLevel"] = ThinkingLevel;
        await PublishMessageStartAsync(assistant);
        await PublishMessageEndAsync(assistant);
        await PublishTurnEndExtensionAsync(assistant, new List<JsonObject>());
        Emit(new JsonObject { ["type"] = "turn_end", ["message"] = assistant.DeepClone(), ["toolResults"] = new JsonArray() });
        await PublishAgentEndAsync(_runMessages, false);
        _cacheWarmer.OnAgentSettled();
        await PublishAgentSettledAsync(_aborted);
    }

    private JsonObject HookContextJson(List<JsonObject> context) => new()
    {
        ["messages"] = new JsonArray(context.Select(m => (JsonNode?)m.DeepClone()).ToArray()),
        ["tools"] = new JsonArray(GetDeclaredTools().Select(t => (JsonNode?)t.Declaration.DeepClone()).ToArray()),
    };

    private JsonObject BuildTurnSnapshot(JsonObject message, List<JsonObject> toolResults, List<JsonObject> context, List<JsonObject> newMessages) => new()
    {
        ["message"] = message.DeepClone(),
        ["toolResults"] = new JsonArray(toolResults.Select(t => (JsonNode?)t.DeepClone()).ToArray()),
        ["context"] = HookContextJson(context),
        ["newMessages"] = new JsonArray(newMessages.Select(m => (JsonNode?)m.DeepClone()).ToArray()),
    };

    private static ModelInfo ApplyHookModel(JsonObject hookModel, ModelInfo fallback)
    {
        var merged = fallback.ToJson();
        foreach (var (key, value) in hookModel)
            if (value is not null) merged[key] = value.DeepClone();
        var provider = PiJson.Str(merged, "provider") ?? fallback.Provider;
        return ModelInfo.FromProviderModelJson(provider, merged, PiJson.Str(merged, "baseUrl"), PiJson.Str(merged, "api"), null, null);
    }

    private async Task<JsonObject?> InvokePrepareNextTurnAsync(JsonObject lastCompletedTurn, ModelInfo model, string thinking, CancellationToken ct)
    {
        if (PrepareNextTurnHook is not null)
            return await PrepareNextTurnHook(lastCompletedTurn, ct);
        if (PrepareNextTurnSignalHook is not null)
            return await PrepareNextTurnSignalHook(ct);
        return null;
    }

    private async Task<bool> RunLoopAsync(List<JsonObject> initialContext, List<JsonObject> runMessages, bool skipInitialSteeringPoll, CancellationToken ct)
    {
        var currentContext = initialContext;
        var model = Model!;
        var thinking = ThinkingLevel;
        var pendingMessages = new List<PendingLoopMessage>();
        if (!skipInitialSteeringPoll) pendingMessages = PollQueued(_steering, SteeringMode);
        JsonObject? lastCompletedTurn = null;
        var explicitContinuation = false;
        JsonObject? lastNormalAssistant = null;
        var agentEndEmitted = false;
    RestartLoop:
        while (true)
        {
            var hasMoreToolCalls = true;
            while (hasMoreToolCalls || pendingMessages.Count > 0)
            {
                var preparedMessages = new List<JsonObject>();
                if (lastCompletedTurn is not null)
                {
                    var nextTurnSnapshot = await InvokePrepareNextTurnAsync(lastCompletedTurn, model, thinking, ct);
                    if (nextTurnSnapshot is not null)
                    {
                        if (nextTurnSnapshot["context"] is JsonObject nextContext && nextContext["messages"] is JsonArray nextMessages)
                            currentContext = nextMessages.OfType<JsonObject>().Select(m => (JsonObject)m.DeepClone()).ToList();
                        if (nextTurnSnapshot["messages"] is JsonArray prepared)
                            preparedMessages.AddRange(prepared.OfType<JsonObject>().Select(m => (JsonObject)m.DeepClone()));
                        if (nextTurnSnapshot["model"] is JsonObject nextModel) model = ApplyHookModel(nextModel, model);
                        if (nextTurnSnapshot.TryGetPropertyValue("thinkingLevel", out var nextLevelNode) && nextLevelNode is JsonValue nextLevelValue && nextLevelValue.TryGetValue<string>(out var nextLevel))
                            thinking = nextLevel;
                    }
                    if (pendingMessages.Count == 0) pendingMessages = PollQueued(_steering, SteeringMode);
                    await PublishTurnStartAsync();
                }
                async Task DeliverMessageAsync(JsonObject message, bool fromQueue, JsonArray? steeringSnapshot = null, JsonArray? followUpSnapshot = null)
                {
                    if (fromQueue)
                    {
                        if (steeringSnapshot is not null && followUpSnapshot is not null)
                        {
                            Emit(new JsonObject
                            {
                                ["type"] = "queue_update",
                                ["steering"] = steeringSnapshot.DeepClone(),
                                ["followUp"] = followUpSnapshot.DeepClone(),
                            });
                        }
                        else EmitQueueUpdate();
                    }
                    await PublishMessageStartAsync(message);
                    await PublishMessageEndAsync(message);
                    PersistMessage(message);
                    currentContext.Add((JsonObject)message.DeepClone());
                    runMessages.Add((JsonObject)message.DeepClone());
                }
                foreach (var message in preparedMessages) await DeliverMessageAsync(message, false);
                foreach (var pending in pendingMessages) await DeliverMessageAsync(pending.Message, pending.FromQueue, pending.SteeringSnapshot, pending.FollowUpSnapshot);
                pendingMessages.Clear();

                if (PrepareRequestHook is not null)
                {
                    var requestUpdate = await PrepareRequestHook(new JsonObject
                    {
                        ["context"] = HookContextJson(currentContext),
                        ["model"] = model.ToJson(),
                        ["thinkingLevel"] = thinking,
                    }, ct);
                    if (requestUpdate is not null)
                    {
                        if (requestUpdate["context"] is JsonObject nextContext && nextContext["messages"] is JsonArray nextMessages)
                            currentContext = nextMessages.OfType<JsonObject>().Select(m => (JsonObject)m.DeepClone()).ToList();
                        if (requestUpdate["model"] is JsonObject nextModel) model = ApplyHookModel(nextModel, model);
                        if (requestUpdate.TryGetPropertyValue("thinkingLevel", out var nextLevelNode) && nextLevelNode is JsonValue nextLevelValue && nextLevelValue.TryGetValue<string>(out var nextLevel))
                            thinking = nextLevel;
                    }
                }

                var (assistantFinal, toolResults, terminated) = await RunTurnAsync(currentContext, runMessages, model, thinking, ct);
                if (assistantFinal is null)
                {
                    await PublishAgentEndAsync(runMessages, false);
                    agentEndEmitted = true;
                    return true;
                }
                var stopReason = PiJson.Str(assistantFinal, "stopReason");
                if (stopReason is "error" or "aborted")
                {
                    lastCompletedTurn = BuildTurnSnapshot(assistantFinal, toolResults, currentContext, runMessages);
                    if (FinishTurnHook is not null) await FinishTurnHook((JsonObject)lastCompletedTurn.DeepClone(), ct);
                    await PublishTurnEndExtensionAsync(assistantFinal, toolResults);
                    await PublishTurnEndExtensionAsync(assistantFinal, toolResults);
                    Emit(new JsonObject { ["type"] = "turn_end", ["message"] = assistantFinal.DeepClone(), ["toolResults"] = new JsonArray() });
                    var retryable = stopReason == "error" && AutoRetryEnabled && !_aborted && _retryAttempt < RetryMaxRetries &&
                        IsRetryableError(PiJson.Str(assistantFinal, "errorMessage") ?? "");
                    await PublishAgentEndAsync(runMessages, retryable);
                    agentEndEmitted = true;
                    if (retryable)
                    {
                        _retryAttempt++;
                        var delay = RetryBaseDelayMs * (int)Math.Pow(2, _retryAttempt - 1);
                        CancellationTokenSource retryCts;
                        lock (_retryLock)
                        {
                            Emit(new JsonObject
                            {
                                ["type"] = "auto_retry_start",
                                ["attempt"] = _retryAttempt,
                                ["maxAttempts"] = RetryMaxRetries,
                                ["delayMs"] = delay,
                                ["errorMessage"] = PiJson.Str(assistantFinal, "errorMessage") ?? "Unknown error",
                            });
                            OmitRecoveryAttempt(assistantFinal);
                            retryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            _retryDelayCts = retryCts;
                            _retryAbortedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            _retryAbortRelease = null;
                        }
                        try { await Task.Delay(delay, retryCts.Token); }
                        catch (OperationCanceledException)
                        {
                            Emit(new JsonObject { ["type"] = "auto_retry_end", ["success"] = false, ["attempt"] = _retryAttempt, ["finalError"] = "Retry cancelled" });
                            _retryAttempt = 0;
                            TaskCompletionSource? release;
                            lock (_retryLock)
                            {
                                _retryAbortedSignal?.TrySetResult();
                                release = _retryAbortRelease;
                            }
                            if (release is not null) await release.Task;
                            return agentEndEmitted;
                        }
                        finally
                        {
                            lock (_retryLock)
                            {
                                _retryDelayCts?.Dispose();
                                _retryDelayCts = null;
                                _retryAbortedSignal = null;
                                _retryAbortRelease = null;
                            }
                        }
                        _transcript.Clear();
                        _transcript.AddRange(SessionManager.BuildSessionContext().Messages);
                        currentContext = _transcript;
                        runMessages.Clear();
                        agentEndEmitted = false;
                        lastCompletedTurn = null;
                        pendingMessages.Clear();
                        hasMoreToolCalls = true;
                        await PublishAgentStartAsync();
                        await PublishTurnStartAsync();
                        continue;
                    }
                    if (stopReason == "error" && _retryAttempt > 0)
                    {
                        Emit(new JsonObject { ["type"] = "auto_retry_end", ["success"] = false, ["attempt"] = _retryAttempt, ["finalError"] = PiJson.Str(assistantFinal, "errorMessage") ?? "" });
                        _retryAttempt = 0;
                    }
                    if (await CheckCompactionAsync(assistantFinal))
                    {
                        _transcript.Clear();
                        _transcript.AddRange(SessionManager.BuildSessionContext().Messages);
                        _transcriptInitialized = true;
                        currentContext = _transcript;
                        runMessages.Clear();
                        agentEndEmitted = false;
                        lastCompletedTurn = null;
                        pendingMessages.Clear();
                        hasMoreToolCalls = true;
                        await PublishAgentStartAsync();
                        await PublishTurnStartAsync();
                        continue;
                    }
                    return agentEndEmitted;
                }
                lastNormalAssistant = assistantFinal;
                hasMoreToolCalls = toolResults.Count > 0 && !terminated;
                lastCompletedTurn = BuildTurnSnapshot(assistantFinal, toolResults, currentContext, runMessages);
                JsonObject? decision = null;
                if (FinishTurnHook is not null) decision = await FinishTurnHook((JsonObject)lastCompletedTurn.DeepClone(), ct);
                var extensionContinue = await PublishTurnEndExtensionAsync(assistantFinal, toolResults);
                if (extensionContinue && PiJson.Str(decision, "action") != "end") decision = new JsonObject { ["action"] = "continue" };
                Emit(new JsonObject
                {
                    ["type"] = "turn_end",
                    ["message"] = assistantFinal.DeepClone(),
                    ["toolResults"] = new JsonArray(toolResults.Select(t => (JsonNode?)t.DeepClone()).ToArray()),
                });
                if (PiJson.Str(decision, "action") == "end")
                {
                    await PublishAgentEndAsync(runMessages, false);
                    return true;
                }
                explicitContinuation = PiJson.Str(decision, "action") == "continue";
                pendingMessages = PollQueued(_steering, SteeringMode);
                if (hasMoreToolCalls || pendingMessages.Count > 0) explicitContinuation = false;
            }
            var followUpMessages = PollQueued(_followUp, FollowUpMode);
            if (followUpMessages.Count > 0)
            {
                explicitContinuation = false;
                pendingMessages = followUpMessages;
                continue;
            }
            if (explicitContinuation)
            {
                explicitContinuation = false;
                continue;
            }
            break;
        }
        await PublishAgentEndAsync(runMessages, false);
        agentEndEmitted = true;
        if (lastNormalAssistant is not null && await CheckCompactionAsync(lastNormalAssistant))
        {
            _transcript.Clear();
            _transcript.AddRange(SessionManager.BuildSessionContext().Messages);
            _transcriptInitialized = true;
            currentContext = _transcript;
            runMessages.Clear();
            agentEndEmitted = false;
            lastCompletedTurn = null;
            pendingMessages.Clear();
            explicitContinuation = false;
            Emit(new JsonObject { ["type"] = "agent_start" });
            Emit(new JsonObject { ["type"] = "turn_start" });
            goto RestartLoop;
        }
        return agentEndEmitted;
    }

    private void OmitRecoveryAttempt(JsonObject assistantMessage)
    {
        var targetId = _lastAssistantEntryId;
        if (string.IsNullOrEmpty(targetId)) return;
        var editId = SessionManager.AppendContextEdit(targetId!, null);
        var entry = SessionManager.GetEntry(editId);
        if (entry is not null)
            Emit(new JsonObject { ["type"] = "entry_appended", ["entry"] = entry.DeepClone() });
    }

    private async Task<(JsonObject? Final, List<JsonObject> ToolResults, bool Terminated)> RunTurnAsync(List<JsonObject> context, List<JsonObject> runMessages, ModelInfo model, string thinkingLevel, CancellationToken ct)
    {
        if (VirtualModels.IsVirtualModel(model))
        {
            var branch = SessionManager.GetBranch();
            var routeState = VirtualModels.GetVirtualModelState(branch, model.Provider, model.Id);
            var routingMessages = Transcript.ConvertToLlm(context);
            string reason;
            JsonObject? failedMessage = null;
            if (_retryAttempt > 0 && _lastAssistantMessage is not null && PiJson.Str(_lastAssistantMessage, "stopReason") == "error")
            {
                reason = "retry";
                failedMessage = _lastAssistantMessage;
            }
            else
            {
                var lastAssistantIndex = context.FindLastIndex(m => PiJson.Str(m, "role") == "assistant");
                var userTurn = context.Skip(lastAssistantIndex + 1).Any(m => PiJson.Str(m, "role") == "user");
                reason = userTurn ? "user" : "continuation";
            }
            var route = await ModelRuntime.ResolveModelAsync(model, routingMessages, reason, thinkingLevel, failedMessage, routeState, ct);
            if (route.State is not null && !JsonNode.DeepEquals(route.State, routeState))
            {
                var data = new JsonObject
                {
                    ["provider"] = model.Provider,
                    ["modelId"] = model.Id,
                    ["state"] = route.State.DeepClone(),
                };
                var entryId = SessionManager.AppendCustomEntry(VirtualModelConstants.StateEntry, data);
                if (SessionManager.GetEntry(entryId) is { } entry)
                    Emit(new JsonObject { ["type"] = "entry_appended", ["entry"] = entry.DeepClone() });
            }
            model = route.Model;
            thinkingLevel = route.ThinkingLevel;
        }
        var auth = await ModelRuntime.GetAuthAsync(model) ?? throw new InvalidOperationException(AuthGuidance.FormatNoApiKeyFoundMessage(model.Provider));
        var requestOptions = new LlmRequestOptions
        {
            ApiKey = auth.ApiKey,
            Headers = IdentityHeaders.WithOpenCodeSession(model.Provider, model.BaseUrl, SessionManager.SessionId, ConfigValueBridge.ResolveHeaders(auth.Headers, auth.Env)),
            Env = auth.Env,
            SessionId = SessionManager.SessionId,
            Reasoning = thinkingLevel,
            ThinkingEnabled = thinkingLevel is not ("off" or ""),
            CacheRetention = Environment.GetEnvironmentVariable("PI_CACHE_RETENTION") == "long" ? "long" : null,
            TimeoutMs = ProviderRetryTimeoutMs ?? (HttpIdleTimeoutMs == 0 ? 2147483647 : HttpIdleTimeoutMs),
            MaxRetries = ProviderRetryMaxRetries,
            MaxRetryDelayMs = ProviderRetryMaxRetryDelayMs,
            Transport = Transport,
        };
        var client = LlmClients.ForApi(model.Api);
        var requestRefs = context.ToArray();
        _cacheWarmer.Start(model, context, requestOptions, () =>
            Model is not null && Model.Provider == model.Provider && Model.Id == model.Id &&
            context.Count >= requestRefs.Length &&
            Enumerable.Range(0, requestRefs.Length).All(i => ReferenceEquals(context[i], requestRefs[i])));
        JsonObject final = Transcript.CreateAssistantMessage(model, "pending");
        var sawStart = false;
        try
        {
            await foreach (var ev in client.StreamAsync(model, context, requestOptions, ct))
            {
                if (ev.Type == "start")
                {
                    sawStart = true;
                    await PublishMessageStartAsync((JsonObject)ev.Partial.DeepClone());
                }
                else if (ev.Type is "text_start" or "text_delta" or "text_end" or "thinking_start" or "thinking_delta" or "thinking_end" or "toolcall_start" or "toolcall_delta" or "toolcall_end")
                {
                    var assistantEvent = (JsonObject)ev.EventData.DeepClone();
                    assistantEvent["partial"] = ev.Partial.DeepClone();
                    var updateEvent = new JsonObject
                    {
                        ["type"] = "message_update",
                        ["message"] = ev.Partial.DeepClone(),
                        ["assistantMessageEvent"] = assistantEvent,
                    };
                    await PublishMessageUpdateAsync(updateEvent);
                }
                else if (ev.Type is "done" or "error")
                {
                    final = (JsonObject)ev.Final!.DeepClone();
                    final["thinkingLevel"] = thinkingLevel;
                    if (!sawStart) await PublishMessageStartAsync(final);
                    await PublishMessageEndAsync(final);
                    var finalEntryId = PersistMessage(final);
                    if (PiJson.Str(final, "role") == "assistant")
                    {
                        _lastAssistantEntryId = finalEntryId;
                        _lastAssistantText = ExtractAssistantText(final);
                        _lastAssistantMessage = (JsonObject)final.DeepClone();
                        var finalStop = PiJson.Str(final, "stopReason");
                        if (finalStop is not ("error" or "length")) _overflowRecoveryAttempted = false;
                        if (_retryAttempt > 0 && finalStop is not ("error" or "length"))
                        {
                            Emit(new JsonObject { ["type"] = "auto_retry_end", ["success"] = true, ["attempt"] = _retryAttempt });
                            _retryAttempt = 0;
                        }
                    }
                    context.Add(final);
                    runMessages.Add(final);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            final["stopReason"] = "aborted";
            final["errorMessage"] = "Request was aborted";
            final["thinkingLevel"] = thinkingLevel;
            await PublishMessageStartAsync(final);
            await PublishMessageEndAsync(final);
            PersistMessage(final);
            context.Add(final);
            runMessages.Add(final);
        }

        var finalStopForTools = PiJson.Str(final, "stopReason");
        if (finalStopForTools is "error" or "aborted")
            return (final, new List<JsonObject>(), false);
        var toolCalls = (final["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Where(b => PiJson.Str(b, "type") == "toolCall").ToList();
        var toolResults = new List<JsonObject>();
        var terminated = false;
        if (toolCalls.Count > 0)
        {
            if (PiJson.Str(final, "stopReason") == "length")
            {
                foreach (var tc in toolCalls)
                {
                    var toolCallId = PiJson.Str(tc, "id") ?? "";
                    var toolName = PiJson.Str(tc, "name") ?? "";
                    var args = PiJson.Obj(tc, "arguments") ?? new JsonObject();
                    await PublishToolExecutionStartAsync(toolCallId, toolName, args);
                    var errorResult = new JsonObject
                    {
                        ["content"] = Transcript.TextContent($"Tool call \"{toolName}\" was not executed: the response hit the output token limit, so its arguments may be truncated. Re-issue the tool call with complete arguments."),
                        ["details"] = new JsonObject(),
                    };
                    Emit(new JsonObject { ["type"] = "tool_execution_end", ["toolCallId"] = toolCallId, ["toolName"] = toolName, ["result"] = errorResult.DeepClone(), ["isError"] = true });
                    var trMsg = Transcript.CreateToolResultMessage(toolCallId, toolName, new Transcript.ToolResultContent((JsonArray)errorResult["content"]!.DeepClone(), new JsonObject(), null), true);
                    await PublishMessageStartAsync(trMsg);
                    await PublishMessageEndAsync(trMsg);
                    PersistMessage(trMsg);
                    context.Add((JsonObject)trMsg.DeepClone());
                    runMessages.Add(trMsg);
                    toolResults.Add(trMsg);
                }
            }
            else
            {
                var slots = new List<FinalizedToolCall?>();
                var prepared = new List<(int Index, ITool Tool, JsonObject Tc, JsonObject Args)>();
                foreach (var tc in toolCalls)
                {
                    var toolCallId = PiJson.Str(tc, "id") ?? "";
                    var toolName = PiJson.Str(tc, "name") ?? "";
                    var args = PiJson.Obj(tc, "arguments") ?? new JsonObject();
                    await PublishToolExecutionStartAsync(toolCallId, toolName, args);
                    if (ct.IsCancellationRequested)
                    {
                        var immediate = MakeImmediateError(toolCallId, toolName, "Operation aborted", false);
                        await EmitToolEndAsync(immediate);
                        slots.Add(immediate);
                        continue;
                    }
                    var tool = GetDeclaredTools().FirstOrDefault(t => t.Name == toolName);
                    if (tool is null)
                    {
                        var immediate = MakeImmediateError(toolCallId, toolName, $"Tool {toolName} not found", false);
                        await EmitToolEndAsync(immediate);
                        slots.Add(immediate);
                        continue;
                    }
                    try
                    {
                        if (PiJson.Str(tc, "argumentsError") is { } argErr)
                            throw new ToolException($"Invalid arguments for tool \"{toolName}\": {argErr}");
                        var prepArgs = tool is EditTool ? EditTool.PrepareArguments(args) : await tool.PrepareArgumentsAsync((JsonObject)args.DeepClone(), ct).ConfigureAwait(false);
                        var validated = ToolSchemaValidator.PrepareAndValidate(tool, prepArgs, out _);
                        var terminate = false;
                        if (BeforeToolCallHook is not null)
                        {
                            var beforeContext = new JsonObject
                            {
                                ["assistantMessage"] = assistantForHooks(final),
                                ["toolCall"] = tc.DeepClone(),
                                ["args"] = validated.DeepClone(),
                                ["context"] = new JsonObject { ["messages"] = new JsonArray(context.Select(m => (JsonNode?)m.DeepClone()).ToArray()) },
                            };
                            var before = await BeforeToolCallHook(beforeContext);
                            // Hooks may mutate args in place; execute the mutated object without revalidation.
                            if (PiJson.Obj(beforeContext, "args") is { } mutatedArgs)
                                validated = (JsonObject)mutatedArgs.DeepClone();
                            if (ct.IsCancellationRequested)
                            {
                                var aborted = MakeImmediateError(toolCallId, toolName, "Operation aborted", false);
                                await EmitToolEndAsync(aborted);
                                slots.Add(aborted);
                                continue;
                            }
                            if (PiJson.Bool(before, "block") == true)
                            {
                                terminate = PiJson.Bool(before, "terminate") == true;
                                var blocked = MakeImmediateError(toolCallId, toolName, PiJson.Str(before, "reason") ?? "Tool execution was blocked", terminate);
                                await EmitToolEndAsync(blocked);
                                slots.Add(blocked);
                                continue;
                            }
                        }
                        slots.Add(null);
                        prepared.Add((slots.Count - 1, tool, tc, validated));
                    }
                    catch (ToolException ex)
                    {
                        var immediate = MakeImmediateError(toolCallId, toolName, ex.Message, false);
                        await EmitToolEndAsync(immediate);
                        slots.Add(immediate);
                    }
                }
                var tasks = new List<Task<(int Index, FinalizedToolCall Final)>>();
                foreach (var p in prepared) tasks.Add(RunPreparedToolAsync(p.Index, p.Tool, p.Tc, p.Args, final, ct));
                var results = await Task.WhenAll(tasks);
                foreach (var (index, finalized) in results)
                {
                    slots[index] = finalized;
                    await EmitToolEndAsync(finalized);
                }
                var finalizedList = slots.Where(x => x is not null).Select(x => x!).ToList();
                terminated = finalizedList.Count > 0 && finalizedList.All(f => f.Terminate);
                foreach (var f in finalizedList)
                {
                    var trMsg = new JsonObject
                    {
                        ["role"] = "toolResult",
                        ["toolCallId"] = f.ToolCallId,
                        ["toolName"] = f.ToolName,
                        ["content"] = f.Content.DeepClone(),
                        ["isError"] = f.IsError,
                        ["timestamp"] = PiJson.NowMs(),
                    };
                    if (f.Details is not null) trMsg["details"] = f.Details.DeepClone();
                    if (f.Usage is not null) trMsg["usage"] = f.Usage.DeepClone();
                    if (f.NestedCalls is not null) trMsg["nestedCalls"] = f.NestedCalls.DeepClone();
                    if (f.DurationMs is not null) trMsg["durationMs"] = f.DurationMs.Value;
                    await PublishMessageStartAsync(trMsg);
                    await PublishMessageEndAsync(trMsg);
                    PersistMessage(trMsg);
                    context.Add((JsonObject)trMsg.DeepClone());
                    runMessages.Add(trMsg);
                    toolResults.Add(trMsg);
                }
            }
        }
        return (final, toolResults, terminated);
    }

    private sealed record FinalizedToolCall(string ToolCallId, string ToolName, JsonArray Content, JsonNode? Details, JsonObject? Usage, bool IsError, bool Terminate, int? DurationMs, JsonNode? StructuredContent, bool ExplicitIsError = false, JsonObject? NestedCalls = null);

    private static JsonObject assistantForHooks(JsonObject assistant) => (JsonObject)assistant.DeepClone();

    private static FinalizedToolCall MakeImmediateError(string toolCallId, string toolName, string message, bool terminate) =>
        new(toolCallId, toolName, Transcript.TextContent(message), new JsonObject(), null, true, terminate, null, null);

    private async Task EmitToolEndAsync(FinalizedToolCall f)
    {
        var resultJson = new JsonObject { ["content"] = f.Content.DeepClone() };
        if (f.Details is not null) resultJson["details"] = f.Details.DeepClone();
        if (f.Usage is not null) resultJson["usage"] = f.Usage.DeepClone();
        if (f.StructuredContent is not null) resultJson["structuredContent"] = f.StructuredContent.DeepClone();
        if (f.Terminate) resultJson["terminate"] = true;
        if (f.ExplicitIsError) resultJson["isError"] = true;
        var ev = new JsonObject
        {
            ["type"] = "tool_execution_end",
            ["toolCallId"] = f.ToolCallId,
            ["toolName"] = f.ToolName,
            ["result"] = resultJson,
            ["isError"] = f.IsError,
        };
        if (f.DurationMs is not null) ev["durationMs"] = f.DurationMs.Value;
        if (Extensions is not null)
            await EmitExtensionEventAsync((JsonObject)ev.DeepClone()).ConfigureAwait(false);
        Emit(ev);
    }

    private async Task<(int Index, FinalizedToolCall Final)> RunPreparedToolAsync(int index, ITool tool, JsonObject tc, JsonObject args, JsonObject assistant, CancellationToken ct)
    {
        var toolCallId = PiJson.Str(tc, "id") ?? "";
        var toolName = PiJson.Str(tc, "name") ?? "";
        if (ct.IsCancellationRequested)
            return (index, new FinalizedToolCall(toolCallId, toolName, Transcript.TextContent("Operation aborted"), new JsonObject(), null, true, false, null, null));
        var started = System.Diagnostics.Stopwatch.StartNew();
        ToolResult result;
        bool isError;
        try
        {
            var ctx = new ToolContext { Cwd = Cwd, Session = SessionManager, Model = Model, ThinkingLevel = ThinkingLevel, CancellationToken = ct, AgentSession = this };
            result = await tool.ExecuteAsync(toolCallId, args, ctx, async partial =>
            {
                var updateEv = new JsonObject
                {
                    ["type"] = "tool_execution_update",
                    ["toolCallId"] = toolCallId,
                    ["toolName"] = toolName,
                    ["args"] = (PiJson.Obj(tc, "arguments") ?? new JsonObject()).DeepClone(),
                    ["partialResult"] = partial.DeepClone(),
                };
                if (Extensions is not null && tool is not ExtensionTool)
                    await EmitExtensionEventAsync((JsonObject)updateEv.DeepClone()).ConfigureAwait(false);
                Emit(updateEv);
            }, ct);
            isError = result.IsError;
        }
        catch (ToolException ex)
        {
            result = new ToolResult { Content = Transcript.TextContent(ex.Message), IsError = true, Details = new JsonObject() };
            isError = true;
        }
        catch (OperationCanceledException)
        {
            result = new ToolResult { Content = Transcript.TextContent("Operation aborted"), IsError = true, Details = new JsonObject() };
            isError = true;
        }
        catch (Exception ex)
        {
            result = new ToolResult { Content = Transcript.TextContent(ex.Message), IsError = true, Details = new JsonObject() };
            isError = true;
        }
        if (AfterToolCallHook is not null)
        {
            try
            {
                var after = await AfterToolCallHook(new JsonObject
                {
                    ["assistantMessage"] = assistant.DeepClone(),
                    ["toolCall"] = tc.DeepClone(),
                    ["args"] = args.DeepClone(),
                    ["result"] = result.ToJson(true),
                    ["isError"] = isError,
                    ["context"] = new JsonObject(),
                });
                if (after is not null)
                    (result, isError) = AgentToolRunner.ApplyAfterResult(result, isError, after);
            }
            catch (Exception ex)
            {
                result = new ToolResult { Content = Transcript.TextContent(ex.Message), IsError = true, Details = new JsonObject() };
                isError = true;
            }
        }
        var (nestedCalls, nestedUsage) = TakeNestedSummary(toolCallId);
        var combinedUsage = result.Usage;
        if (nestedUsage is not null)
        {
            if (combinedUsage is null) combinedUsage = nestedUsage;
            else
            {
                var merged = (JsonObject)combinedUsage.DeepClone();
                foreach (var (k, v) in nestedUsage)
                {
                    if (v is JsonValue nv && nv.TryGetValue<double>(out var nd) && merged[k] is JsonValue mv && mv.TryGetValue<double>(out var md))
                        merged[k] = md + nd;
                    else if (k == "cost" && v is JsonObject cost && merged[k] is JsonObject mc)
                    {
                        foreach (var (ck, cv) in cost)
                            if (cv is JsonValue cnv && cnv.TryGetValue<double>(out var cd) && mc[ck] is JsonValue cmv && cmv.TryGetValue<double>(out var cmd))
                                mc[ck] = cmd + cd;
                    }
                }
                combinedUsage = merged;
            }
        }
        var durationMs = (int)Math.Round(started.Elapsed.TotalMilliseconds);
        return (index, new FinalizedToolCall(toolCallId, toolName, result.Content, result.Details, combinedUsage, isError, result.Terminate, durationMs, result.StructuredContent, result.ExplicitIsError, nestedCalls));
    }

    private static string ExtractAssistantText(JsonObject msg)
    {
        if (msg["content"] is not JsonArray arr) return "";
        return string.Join("", arr.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));
    }

    private string? PersistMessage(JsonObject message)
    {
        var role = PiJson.Str(message, "role");
        if (role == "user") _overflowRecoveryAttempted = false;
        if (role == "custom")
        {
            var customType = PiJson.Str(message, "customType") ?? "";
            var content = message["content"]?.DeepClone() ?? new JsonArray();
            var display = PiJson.Bool(message, "display") ?? false;
            var details = message["details"]?.DeepClone();
            var customId = SessionManager.AppendCustomMessageEntry(customType, content, display, details);
            _entryIdsByMessage[message] = customId;
            return customId;
        }
        if (role is "system" or "user" or "assistant" or "toolResult" or "bashExecution")
        {
            var id = SessionManager.AppendMessage(message);
            _entryIdsByMessage[message] = id;
            return id;
        }
        return null;
    }

    public void RefreshContext()
    {
        _transcript.Clear();
        _transcript.AddRange(SessionManager.BuildSessionContext().Messages);
        _transcriptInitialized = true;
    }

    public void AbortRetry()
    {
        lock (_retryLock) _retryDelayCts?.Cancel();
    }

    /// <summary>
    /// Cancels retry backoff, waits for auto_retry_end to be emitted, then invokes
    /// <paramref name="onAborted"/> before allowing the run to emit agent_settled.
    /// </summary>
    public async Task AbortRetryAsync(Action onAborted)
    {
        TaskCompletionSource? aborted;
        TaskCompletionSource release;
        lock (_retryLock)
        {
            if (_retryDelayCts is null)
            {
                onAborted();
                return;
            }
            _retryAbortedSignal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _retryAbortRelease ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            aborted = _retryAbortedSignal;
            release = _retryAbortRelease;
            _retryDelayCts.Cancel();
        }
        await aborted.Task;
        try { onAborted(); }
        finally { release.TrySetResult(); }
    }

    public void AbortBash()
    {
        foreach (var cts in _bashAbortControllers.ToList())
        {
            try { cts.Cancel(); } catch { }
        }
    }

    public async Task<JsonObject> ExecuteBashAsync(string command, bool excludeFromContext, string? id, CancellationToken externalCt = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _bashAbortControllers.Add(cts);
        try
        {
            var prefix = Settings["shellCommandPrefix"] is JsonValue pv && pv.TryGetValue<string>(out var ps) ? ps : null;
            var shellPath = Settings["shellPath"] is JsonValue sv && sv.TryGetValue<string>(out var ss) ? ss : null;
            var resolvedCommand = !string.IsNullOrEmpty(prefix) ? $"{prefix}\n{command}" : command;
            var ctx = new ToolContext { Cwd = Cwd, Session = SessionManager, Model = Model, ThinkingLevel = ThinkingLevel };
            var env = ShellTool.BuildEnv(ctx, "bash");
            var result = await BashExecutor.ExecuteAsync(resolvedCommand, Cwd, env, delta =>
            {
                var ev = new JsonObject { ["type"] = "bash_execution_update" };
                if (id is not null) ev["id"] = id;
                ev["delta"] = delta;
                Emit(ev);
            }, cts.Token, shellPath);
            var data = result.ToJson();
            var bashMessage = new JsonObject
            {
                ["role"] = "bashExecution",
                ["command"] = command,
                ["output"] = result.Output,
            };
            if (result.ExitCode is not null) bashMessage["exitCode"] = result.ExitCode.Value;
            bashMessage["cancelled"] = result.Cancelled;
            bashMessage["truncated"] = result.Truncated;
            if (result.FullOutputPath is not null) bashMessage["fullOutputPath"] = result.FullOutputPath;
            if (result.FullOutputError is not null) bashMessage["fullOutputError"] = result.FullOutputError;
            bashMessage["timestamp"] = PiJson.NowMs();
            if (excludeFromContext) bashMessage["excludeFromContext"] = true;
            if (IsStreaming) _pendingBashMessages.Add(bashMessage);
            else
            {
                SessionManager.AppendMessage(bashMessage);
                RefreshContext();
            }
            return data;
        }
        finally
        {
            _bashAbortControllers.Remove(cts);
        }
    }

    private readonly HashSet<CancellationTokenSource> _bashAbortControllers = new();
    private readonly List<JsonObject> _pendingBashMessages = new();

    private void FlushPendingBashMessages()
    {
        if (_pendingBashMessages.Count == 0) return;
        foreach (var msg in _pendingBashMessages) SessionManager.AppendMessage(msg);
        _pendingBashMessages.Clear();
        RefreshContext();
    }

    private string ExpandSkillCommand(string text)
    {
        if (!text.StartsWith("/skill:", StringComparison.Ordinal)) return text;
        var space = text.IndexOf(' ');
        var name = space == -1 ? text[7..] : text[7..space];
        var args = space == -1 ? "" : text[(space + 1)..].Trim();
        var skill = ResourceLoader.Skills.FirstOrDefault(s => s.Name == name);
        if (skill is null) return text;
        try
        {
            var content = File.ReadAllText(skill.FilePath);
            var body = ResourceLoader.StripFrontmatter(content).Trim();
            var skillBlock = $"<skill name=\"{skill.Name}\" location=\"{skill.FilePath}\">\nReferences are relative to {skill.BaseDir}.\n\n{body}\n</skill>";
            return args.Length > 0 ? $"{skillBlock}\n\n{args}" : skillBlock;
        }
        catch { return text; }
    }

    private List<(string Text, List<JsonObject>? Images)> DrainQueue(Queue<(string Text, List<JsonObject>? Images)> queue, string mode)
    {
        var result = new List<(string, List<JsonObject>?)>();
        if (mode == "all")
        {
            while (queue.Count > 0) result.Add(queue.Dequeue());
        }
        else if (queue.Count > 0) result.Add(queue.Dequeue());
        return result;
    }

    private void EmitQueueUpdate()
    {
        Emit(new JsonObject
        {
            ["type"] = "queue_update",
            ["steering"] = new JsonArray(_steering.Select(s => (JsonNode?)JsonValue.Create(s.Text)).ToArray()),
            ["followUp"] = new JsonArray(_followUp.Select(s => (JsonNode?)JsonValue.Create(s.Text)).ToArray()),
        });
    }

    public async Task<string> SteerAsync(string text, List<JsonObject>? images = null)
    {
        var expanded = ResourceLoader.ExpandPromptTemplate(ExpandSkillCommand(text), ResourceLoader.PromptTemplates);
        _steering.Enqueue((expanded, images));
        EmitQueueUpdate();
        if (text.StartsWith('/')) { }
        await Task.CompletedTask;
        return IsStreaming ? "queued" : "queued";
    }

    public async Task<string> FollowUpAsync(string text, List<JsonObject>? images = null)
    {
        var expanded = ResourceLoader.ExpandPromptTemplate(ExpandSkillCommand(text), ResourceLoader.PromptTemplates);
        _followUp.Enqueue((expanded, images));
        EmitQueueUpdate();
        await Task.CompletedTask;
        return "queued";
    }

    public (List<string> Steering, List<string> FollowUp) ClearQueue()
    {
        var s = _steering.Select(x => x.Text).ToList();
        var f = _followUp.Select(x => x.Text).ToList();
        _steering.Clear();
        _followUp.Clear();
        EmitQueueUpdate();
        return (s, f);
    }

    public async Task AbortAsync()
    {
        _aborted = true;
        _runCts?.Cancel();
        AbortCompaction();
        AbortBranchSummary();
        while (IsStreaming) await Task.Delay(5);
    }

    public void SetModel(ModelInfo model)
    {
        Model = model;
        ThinkingLevel = ThinkingLevels.Clamp(model, ThinkingLevel);
        SessionManager.AppendModelChange(model.Provider, model.Id);
    }

    public void SetThinkingLevel(string level)
    {
        if (Model is not null) level = ThinkingLevels.Clamp(Model, level);
        if (level == ThinkingLevel) return;
        ThinkingLevel = level;
        SessionManager.AppendThinkingLevelChange(level);
        Emit(new JsonObject { ["type"] = "thinking_level_changed", ["level"] = level });
    }

    public string[] GetAvailableThinkingLevels() => Model is null ? ["off"] : ThinkingLevels.Available(Model).ToArray();

    public string? CycleThinkingLevel()
    {
        if (Model is null || !Model.Reasoning) return null;
        var levels = ThinkingLevels.Available(Model);
        var idx = levels.IndexOf(ThinkingLevel);
        var next = levels[(idx + 1) % levels.Count];
        SetThinkingLevel(next);
        return next;
    }

    public void SetSessionName(string? name, bool emitExtensionEvent = true)
    {
        SessionManager.AppendSessionInfo(name);
        var normalized = SessionManager.GetSessionName();
        Emit(new JsonObject { ["type"] = "session_info_changed", ["name"] = normalized });
        if (emitExtensionEvent && Extensions is not null)
            _ = Extensions.EmitEventAsync(new JsonObject { ["type"] = "session_info_changed", ["name"] = normalized });
    }

    public static TreeNavigationTarget ResolveTreeNavigationTarget(JsonObject entry)
    {
        var type = PiJson.Str(entry, "type");
        if (type == "message" && PiJson.Obj(entry, "message") is { } message && PiJson.Str(message, "role") == "user")
            return new TreeNavigationTarget
            {
                NewLeafId = PiJson.Str(entry, "parentId"),
                EditorText = Transcript.ContentText(message["content"], ""),
            };
        if (type == "custom_message")
            return new TreeNavigationTarget
            {
                NewLeafId = PiJson.Str(entry, "parentId"),
                EditorText = Transcript.ContentText(entry["content"], ""),
            };
        return new TreeNavigationTarget { NewLeafId = PiJson.Str(entry, "id") };
    }

    public async Task<NavigateTreeResult> NavigateTreeAsync(
        string targetId, bool summarize = false, string? customInstructions = null,
        bool replaceInstructions = false, string? label = null, CancellationToken ct = default)
    {
        if (IsStreaming)
            throw new InvalidOperationException("Wait for the current response to finish before navigating the session tree.");
        if (IsCompacting)
            throw new InvalidOperationException("Wait for the current compaction or tree navigation to finish before navigating the session tree.");
        var oldLeafId = SessionManager.LeafId;
        var targetEntry = SessionManager.GetEntry(targetId) ?? throw new InvalidOperationException($"Entry {targetId} not found");
        var navTarget = ResolveTreeNavigationTarget(targetEntry);
        var newLeafId = navTarget.NewLeafId;
        var editorText = navTarget.EditorText;
        if (targetId == oldLeafId && newLeafId == targetId)
            return new NavigateTreeResult { Cancelled = false };
        if (summarize && Model is null)
            throw new InvalidOperationException("No model available for summarization");
        var collected = BranchSummarization.CollectEntriesForBranchSummary(SessionManager, oldLeafId, newLeafId);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _branchSummaryCts = cts;
        var token = cts.Token;
        var wasCompacting = IsCompacting;
        IsCompacting = true;
        try
        {
            JsonNode? summaryDetails = null;
            JsonObject? summaryUsage = null;
            var fromExtension = false;
            var hookResult = await InvokeBeforeTreeAsync(
                targetId, oldLeafId, collected.CommonAncestorId, collected.Entries,
                summarize, customInstructions, replaceInstructions, label, token);
            if (HookRequestsCancel(hookResult)) return new NavigateTreeResult { Cancelled = true };
            JsonObject? extensionSummary = null;
            if (hookResult is not null)
            {
                if (hookResult.TryGetPropertyValue("summary", out var summaryNode) && summaryNode is JsonObject summaryObject)
                {
                    if (summarize)
                    {
                        extensionSummary = summaryObject;
                        fromExtension = true;
                    }
                }
                if (hookResult.TryGetPropertyValue("customInstructions", out var ciNode))
                    customInstructions = MediaJson.String(ciNode);
                if (hookResult.TryGetPropertyValue("replaceInstructions", out var riNode) && MediaJson.Bool(riNode) is { } ri)
                    replaceInstructions = ri;
                if (hookResult.TryGetPropertyValue("label", out var labelNode))
                {
                    if (labelNode is null) label = null;
                    else label = MediaJson.String(labelNode);
                }
            }
            string? summaryText = null;
            if (extensionSummary is not null)
            {
                summaryText = PiJson.Str(extensionSummary, "summary") ?? "";
                summaryDetails = extensionSummary["details"]?.DeepClone();
                summaryUsage = extensionSummary["usage"] is JsonObject su ? (JsonObject)su.DeepClone() : null;
            }
            else if (summarize && collected.Entries.Count > 0)
            {
                var model = Model!;
                var auth = await ModelRuntime.GetAuthAsync(model, ct: token);
                var headers = auth is null ? null : ConfigValueBridge.ResolveHeaders(auth.Headers, auth.Env);
                var retryPolicy = new CompactionRetryPolicy { Enabled = AutoRetryEnabled, MaxRetries = RetryMaxRetries, BaseDelayMs = RetryBaseDelayMs };
                var result = await BranchSummarization.GenerateBranchSummaryAsync(collected.Entries, new GenerateBranchSummaryOptions
                {
                    Model = model,
                    ApiKey = auth?.ApiKey,
                    Headers = headers,
                    Env = auth?.Env,
                    ThinkingLevel = ThinkingLevel,
                    CustomInstructions = customInstructions,
                    ReplaceInstructions = replaceInstructions,
                    ReserveTokens = Settings["branchSummary"] is JsonObject bs && PiJson.Long(bs, "reserveTokens") is { } br ? (int)br : 16384,
                    RetryPolicy = retryPolicy,
                    Emit = Emit,
                }, token);
                if (result.Aborted) return new NavigateTreeResult { Cancelled = true, Aborted = true };
                if (result.Error is not null) throw new InvalidOperationException(result.Error);
                summaryText = result.Summary;
                summaryUsage = result.Usage;
                summaryDetails = new JsonObject
                {
                    ["readFiles"] = new JsonArray((result.ReadFiles ?? []).Select(x => (JsonNode?)x).ToArray()),
                    ["modifiedFiles"] = new JsonArray((result.ModifiedFiles ?? []).Select(x => (JsonNode?)x).ToArray()),
                };
            }
            JsonObject? summaryEntry = null;
            if (!string.IsNullOrEmpty(summaryText))
            {
                var summaryId = SessionManager.BranchWithSummary(newLeafId, summaryText, summaryDetails, fromExtension, summaryUsage);
                summaryEntry = SessionManager.GetEntry(summaryId);
                if (!string.IsNullOrEmpty(label)) SessionManager.AppendLabel(summaryId, label);
            }
            else if (newLeafId is null)
            {
                SessionManager.ResetLeaf();
            }
            else
            {
                SessionManager.Branch(newLeafId);
            }
            if (!string.IsNullOrEmpty(label) && string.IsNullOrEmpty(summaryText))
                SessionManager.AppendLabel(targetId, label);
            _transcript.Clear();
            _transcript.AddRange(SessionManager.BuildSessionContext().Messages);
            _transcriptInitialized = true;
            if (ReferenceEquals(_branchSummaryCts, cts)) _branchSummaryCts = null;
            IsCompacting = wasCompacting;
            await EmitTreeAsync(SessionManager.LeafId, oldLeafId,
                summaryEntry is null ? null : (JsonObject)summaryEntry.DeepClone(),
                summaryText is null ? null : fromExtension);
            return new NavigateTreeResult
            {
                EditorText = editorText,
                Cancelled = false,
                SummaryEntry = summaryEntry is null ? null : (JsonObject)summaryEntry.DeepClone(),
            };
        }
        finally
        {
            if (ReferenceEquals(_branchSummaryCts, cts)) _branchSummaryCts = null;
            IsCompacting = wasCompacting;
        }
    }

    public async Task<bool> WaitForIdleAsync()
    {
        while (IsStreaming) await Task.Delay(5);
        return true;
    }

    public (ModelInfo Model, string ThinkingLevel, bool IsScoped)? CycleModel()
    {
        var available = ModelRuntime.GetAvailable();
        if (available.Count <= 1 || Model is null) return null;
        var idx = -1;
        for (var i = 0; i < available.Count; i++)
            if (available[i].Provider == Model.Provider && available[i].Id == Model.Id) { idx = i; break; }
        var next = available[(idx + 1) % available.Count];
        SetModel(next);
        return (next, ThinkingLevel, false);
    }

    public CompactionSettings GetCompactionSettings()
    {
        return new CompactionSettings
        {
            Enabled = AutoCompactionEnabled,
            ReserveTokens = Settings["compaction"] is JsonObject c && PiJson.Long(c, "reserveTokens") is { } r ? (int)r : 16384,
            KeepRecentTokens = Settings["compaction"] is JsonObject c2 && PiJson.Long(c2, "keepRecentTokens") is { } k ? (int)k : 20000,
        };
    }

    private static readonly Regex[] OverflowPatterns =
    [
        new(@"prompt (?:is )?too long", RegexOptions.IgnoreCase),
        new(@"prompt exceeds max length", RegexOptions.IgnoreCase),
        new(@"(?<![a-z0-9_])request_too_large(?![a-z0-9_])", RegexOptions.IgnoreCase),
        new(@"decoded body exceeds \d+ bytes", RegexOptions.IgnoreCase),
        new(@"input is too long for requested model", RegexOptions.IgnoreCase),
        new(@"exceeds the context window", RegexOptions.IgnoreCase),
        new(@"exceeds (?:the )?(?:model'?s )?maximum context length(?: of [\d,]+ tokens?|\s*\([\d,]+\))", RegexOptions.IgnoreCase),
        new(@"context window exceeded", RegexOptions.IgnoreCase),
        new(@"input token count.*exceeds the maximum", RegexOptions.IgnoreCase),
        new(@"maximum prompt length is \d+", RegexOptions.IgnoreCase),
        new(@"reduce the length of the messages", RegexOptions.IgnoreCase),
        new(@"maximum context length is \d+ tokens", RegexOptions.IgnoreCase),
        new(@"exceeds (?:the )?maximum allowed input length of [\d,]+ tokens?", RegexOptions.IgnoreCase),
        new(@"input \(\d+ tokens\) is longer than the model'?s context length \(\d+ tokens\)", RegexOptions.IgnoreCase),
        new(@"exceeds the limit of \d+", RegexOptions.IgnoreCase),
        new(@"exceeds the available context size", RegexOptions.IgnoreCase),
        new(@"greater than the context length", RegexOptions.IgnoreCase),
        new(@"context window exceeds limit", RegexOptions.IgnoreCase),
        new(@"exceeded model token limit", RegexOptions.IgnoreCase),
        new(@"too large for model with \d+ maximum context length", RegexOptions.IgnoreCase),
        new(@"prompt has [\d,]+ tokens?, but the configured context size is [\d,]+ tokens?", RegexOptions.IgnoreCase),
        new(@"model_context_window_exceeded", RegexOptions.IgnoreCase),
        new(@"prompt too long; exceeded (?:max )?context length", RegexOptions.IgnoreCase),
        new(@"range of input length should be", RegexOptions.IgnoreCase),
        new(@"context[_ ]length[_ ]exceeded", RegexOptions.IgnoreCase),
        new(@"too many tokens", RegexOptions.IgnoreCase),
        new(@"token limit exceeded", RegexOptions.IgnoreCase),
        new(@"^(?:[\w -]+ API error \(413\):|413(?:\s|:|$))", RegexOptions.IgnoreCase),
    ];
    private static readonly Regex[] NonOverflowPatterns =
    [
        new(@"^(Throttling error|Service unavailable):", RegexOptions.IgnoreCase),
        new(@"rate limit", RegexOptions.IgnoreCase),
        new(@"too many requests", RegexOptions.IgnoreCase),
    ];
    private static readonly Regex CerebrasBodylessOverflow = new(@"^4(?:00|13)\s*(?:status code)?\s*\(no body\)", RegexOptions.IgnoreCase);

    public static bool IsContextOverflow(JsonObject message, int contextWindow = 0)
    {
        var stop = PiJson.Str(message, "stopReason");
        var errorMessage = PiJson.Str(message, "errorMessage");
        var usage = PiJson.Obj(message, "usage") ?? new JsonObject();
        long input = PiJson.Long(usage, "input") ?? 0;
        long cacheRead = PiJson.Long(usage, "cacheRead") ?? 0;
        long output = PiJson.Long(usage, "output") ?? 0;
        if (stop == "error" && !string.IsNullOrEmpty(errorMessage))
        {
            var isNonOverflow = NonOverflowPatterns.Any(p => p.IsMatch(errorMessage));
            if (!isNonOverflow)
            {
                if (OverflowPatterns.Any(p => p.IsMatch(errorMessage))) return true;
                if (PiJson.Str(message, "provider") == "cerebras" && CerebrasBodylessOverflow.IsMatch(errorMessage)) return true;
            }
        }
        if (contextWindow > 0 && stop == "stop" && input + cacheRead > contextWindow) return true;
        if (contextWindow > 0 && stop == "length" && output == 0 && input + cacheRead >= contextWindow * 0.99) return true;
        return false;
    }

    public static bool IsRecoverableLength(JsonObject message, int desiredMaxOutput)
    {
        if (PiJson.Str(message, "stopReason") != "length" || desiredMaxOutput <= 0) return false;
        var usage = PiJson.Obj(message, "usage");
        return (PiJson.Long(usage, "output") ?? 0) < desiredMaxOutput;
    }

    private string? FindPersistedMessageEntryId(JsonObject message)
    {
        var role = PiJson.Str(message, "role");
        var ts = PiJson.Long(message, "timestamp");
        var entries = SessionManager.Entries;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            if (PiJson.Str(entry, "type") != "message") continue;
            var m = PiJson.Obj(entry, "message");
            if (m is null) continue;
            if (PiJson.Str(m, "role") != role) continue;
            if (ts is not null && PiJson.Long(m, "timestamp") != ts) continue;
            if (role == "assistant" && PiJson.Str(m, "model") != PiJson.Str(message, "model")) continue;
            return PiJson.Str(entry, "id");
        }
        return null;
    }

    private async Task<bool> CheckCompactionAsync(JsonObject assistantMessage, bool skipAbortedCheck = true)
    {
        var settings = GetCompactionSettings();
        if (!settings.Enabled) return false;
        var stopReason = PiJson.Str(assistantMessage, "stopReason");
        if (skipAbortedCheck && stopReason == "aborted") return false;
        var messageModel = Model is not null &&
            PiJson.Str(assistantMessage, "provider") == Model.Provider &&
            PiJson.Str(assistantMessage, "model") == Model.Id ? Model : null;
        var sameModel = messageModel is not null;
        var contextWindow = (messageModel ?? Model)?.ContextWindow ?? 0;
        var branch = SessionManager.GetBranch();
        JsonObject? compactionEntry = null;
        foreach (var entry in branch)
            if (PiJson.Str(entry, "type") == "compaction") compactionEntry = entry;
        var assistantTs = PiJson.Long(assistantMessage, "timestamp") ?? 0;
        if (compactionEntry is not null && DateTimeOffset.TryParse(PiJson.Str(compactionEntry, "timestamp"), out var compDto) &&
            assistantTs <= compDto.ToUnixTimeMilliseconds()) return false;
        var currentProjection = SessionManager.BuildSessionProjection();
        var assistantEntryId = FindPersistedMessageEntryId(assistantMessage);
        var assistantIsProjected = assistantEntryId is null || currentProjection.Entries.Any(entry =>
            PiJson.Str(entry.SourceEntry, "id") == assistantEntryId &&
            entry.Messages.Any(m => PiJson.Str(m, "role") == "assistant"));
        var assistantIndex = assistantEntryId is not null ? branch.FindIndex(e => PiJson.Str(e, "id") == assistantEntryId) : -1;
        var entriesAfterAssistant = assistantIndex >= 0 ? branch.Skip(assistantIndex + 1).ToList() : new List<JsonObject>();
        var hasPostAssistantContextEdit = entriesAfterAssistant.Any(e => PiJson.Str(e, "type") == "context_edit");
        JsonObject? latestAssistantEdit = null;
        foreach (var entry in entriesAfterAssistant)
            if (PiJson.Str(entry, "type") == "context_edit" && PiJson.Str(entry, "targetId") == assistantEntryId)
                latestAssistantEdit = entry;
        var assistantRetainedForExplicitRecovery = assistantEntryId is null ||
            (!entriesAfterAssistant.Any(e => PiJson.Str(e, "type") == "compaction") &&
             (latestAssistantEdit is null || latestAssistantEdit["replacement"] is not null));
        var assistantUsageMatchesProjection = assistantIsProjected && !hasPostAssistantContextEdit;
        var explicitOverflow = stopReason == "error" && IsContextOverflow(assistantMessage);
        var contextOverflow = sameModel &&
            ((explicitOverflow && assistantRetainedForExplicitRecovery) ||
             (assistantUsageMatchesProjection && IsContextOverflow(assistantMessage, contextWindow)));
        var recoverableLength = sameModel && assistantIsProjected && messageModel is not null && IsRecoverableLength(assistantMessage, messageModel.MaxTokens);
        if (contextOverflow || recoverableLength)
        {
            var willRetry = stopReason != "stop";
            if (!willRetry) return await RunAutoCompactionAsync("overflow", false);
            if (_overflowRecoveryAttempted)
            {
                var errorMessage = contextOverflow
                    ? "Context overflow recovery failed after one compact-and-retry attempt. Try reducing context or switching to a larger-context model."
                    : "Truncated response recovery failed after one compact-and-retry attempt.";
                Emit(new JsonObject
                {
                    ["type"] = "compaction_end", ["reason"] = "overflow", ["aborted"] = false,
                    ["willRetry"] = false, ["errorMessage"] = errorMessage,
                });
                await EmitCompactFailedAsync("overflow", errorMessage, false, false, false);
                return false;
            }
            _overflowRecoveryAttempted = true;
            OmitRecoveryAttempt(assistantMessage);
            var retry = await RunAutoCompactionAsync("overflow", willRetry);
            return retry;
        }
        long contextTokens;
        var projection = currentProjection;
        var hasContextEdits = projection.Entries.Any(e => PiJson.Str(e.SourceEntry, "type") == "context_edit");
        var directContextTokens = PiJson.Obj(assistantMessage, "usage") is { } usage ? Compaction.CalculateContextTokens(usage) : 0;
        if (hasContextEdits)
        {
            contextTokens = Compaction.EstimateProjectedContextTokens(projection, branch).Tokens;
        }
        else if (stopReason == "error" || directContextTokens == 0)
        {
            var messages = _transcript;
            var estimate = Compaction.EstimateContextTokens(messages);
            if (estimate.LastUsageIndex is int idx)
            {
                var usageMsg = messages[idx];
                if (compactionEntry is not null && PiJson.Str(usageMsg, "role") == "assistant" &&
                    (PiJson.Long(usageMsg, "timestamp") ?? 0) <= (DateTimeOffset.TryParse(PiJson.Str(compactionEntry, "timestamp"), out var cd) ? cd.ToUnixTimeMilliseconds() : 0))
                    return false;
            }
            contextTokens = estimate.Tokens;
        }
        else contextTokens = directContextTokens;
        if (Compaction.ShouldCompact(contextTokens, contextWindow, settings))
            return await RunAutoCompactionAsync("threshold", false);
        return false;
    }

    internal async Task<bool> RunAutoCompactionAsync(string reason, bool willRetry)
    {
        var model = Model;
        if (model is null) return false;
        var settings = GetCompactionSettings();
        var pathEntries = SessionManager.GetBranch();
        var preparation = Compaction.PrepareCompaction(pathEntries, settings);
        if (preparation is null) return false;
        using var cts = new CancellationTokenSource();
        _autoCompactionCts = cts;
        var ct = cts.Token;
        IsCompacting = true;
        Emit(new JsonObject { ["type"] = "compaction_start", ["reason"] = reason });
        var fromExtension = false;
        var cancelledByExtension = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var hookResult = await InvokeBeforeCompactAsync(preparation, pathEntries, null, reason, willRetry, ct);
            if (HookRequestsCancel(hookResult))
            {
                cancelledByExtension = true;
                throw new InvalidOperationException("Compaction cancelled");
            }
            var extensionCompaction = HookCompactionResult(hookResult);
            if (extensionCompaction is not null) fromExtension = true;
            if (ct.IsCancellationRequested) throw new OperationCanceledException("Compaction cancelled");

            CompactionResult result;
            if (extensionCompaction is not null)
            {
                result = new CompactionResult
                {
                    Summary = extensionCompaction.Summary,
                    FirstKeptEntryId = extensionCompaction.FirstKeptEntryId,
                    TokensBefore = extensionCompaction.TokensBefore,
                    Usage = extensionCompaction.Usage,
                    Details = extensionCompaction.Details,
                };
            }
            else
            {
                var auth = await ModelRuntime.GetAuthAsync(model, ct: ct);
                var headers = auth is null ? null : ConfigValueBridge.ResolveHeaders(auth.Headers, auth.Env);
                var retryPolicy = new CompactionRetryPolicy { Enabled = AutoRetryEnabled, MaxRetries = RetryMaxRetries, BaseDelayMs = RetryBaseDelayMs };
                result = await Compaction.CompactAsync(preparation, model, auth?.ApiKey, headers, null, ct, ThinkingLevel, auth?.Env, null, retryPolicy, Emit, reason);
            }
            if (ct.IsCancellationRequested) throw new OperationCanceledException("Compaction cancelled");
            var entryId = SessionManager.AppendCompaction(result.Summary, result.FirstKeptEntryId, (int)result.TokensBefore, result.Details, fromExtension, result.Usage);
            var estimatedTokensAfter = Compaction.EstimateMessagesTokens(SessionManager.BuildSessionProjection().Messages);
            _transcript.Clear();
            _transcript.AddRange(SessionManager.BuildSessionContext().Messages);
            _transcriptInitialized = true;
            var finalResult = new CompactionResult
            {
                Summary = result.Summary,
                FirstKeptEntryId = result.FirstKeptEntryId,
                TokensBefore = result.TokensBefore,
                EstimatedTokensAfter = estimatedTokensAfter,
                Usage = result.Usage,
                Details = result.Details,
            };
            var saved = SessionManager.GetEntry(entryId);
            if (saved is not null)
                await EmitCompactAsync((JsonObject)saved.DeepClone(), fromExtension, reason, willRetry);
            Emit(new JsonObject
            {
                ["type"] = "compaction_end",
                ["reason"] = reason,
                ["result"] = finalResult.ToJson(),
                ["aborted"] = false,
                ["willRetry"] = willRetry,
            });
            if (willRetry) return true;
            return PendingMessageCount > 0;
        }
        catch (Exception ex)
        {
            var aborted = ct.IsCancellationRequested || cancelledByExtension;
            var errorMessage = aborted
                ? null
                : reason == "overflow"
                    ? $"Context overflow recovery failed: {ex.Message}"
                    : $"Auto-compaction failed: {ex.Message}";
            var endEvent = new JsonObject
            {
                ["type"] = "compaction_end", ["reason"] = reason, ["aborted"] = aborted,
                ["willRetry"] = false,
            };
            if (errorMessage is not null) endEvent["errorMessage"] = errorMessage;
            Emit(endEvent);
            await EmitCompactFailedAsync(reason, errorMessage, aborted, false, fromExtension);
            return false;
        }
        finally
        {
            if (ReferenceEquals(_autoCompactionCts, cts)) _autoCompactionCts = null;
            IsCompacting = false;
        }
    }

    public async Task<CompactionResult> CompactAsync(string? customInstructions = null, CancellationToken? externalCt = null)
    {
        if (IsStreaming) await AbortAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt ?? CancellationToken.None);
        _manualCompactionCts = cts;
        var ct = cts.Token;
        IsCompacting = true;
        Emit(new JsonObject { ["type"] = "compaction_start", ["reason"] = "manual" });
        var fromExtension = false;
        var cancelledByExtension = false;
        try
        {
            var model = Model ?? throw new InvalidOperationException("No model selected. Run '/login' or pass --model.");
            var settings = GetCompactionSettings();
            var pathEntries = SessionManager.GetBranch();
            var preparation = Compaction.PrepareCompaction(pathEntries, settings);
            if (preparation is null)
            {
                var lastEntry = pathEntries.Count > 0 ? pathEntries[^1] : null;
                if (lastEntry is not null && PiJson.Str(lastEntry, "type") == "compaction")
                    throw new InvalidOperationException("Already compacted");
                throw new InvalidOperationException("Nothing to compact (session too small)");
            }
            var hookResult = await InvokeBeforeCompactAsync(preparation, pathEntries, customInstructions, "manual", false, ct);
            if (HookRequestsCancel(hookResult))
            {
                cancelledByExtension = true;
                throw new InvalidOperationException("Compaction cancelled");
            }
            var extensionCompaction = HookCompactionResult(hookResult);
            if (extensionCompaction is not null) fromExtension = true;

            CompactionResult result;
            if (extensionCompaction is not null)
            {
                result = new CompactionResult
                {
                    Summary = extensionCompaction.Summary,
                    FirstKeptEntryId = extensionCompaction.FirstKeptEntryId,
                    TokensBefore = extensionCompaction.TokensBefore,
                    Usage = extensionCompaction.Usage,
                    Details = extensionCompaction.Details,
                };
            }
            else
            {
                var auth = await ModelRuntime.GetAuthAsync(model, ct: ct);
                var headers = auth is null ? null : ConfigValueBridge.ResolveHeaders(auth.Headers, auth.Env);
                var retryPolicy = new CompactionRetryPolicy { Enabled = AutoRetryEnabled, MaxRetries = RetryMaxRetries, BaseDelayMs = RetryBaseDelayMs };
                result = await Compaction.CompactAsync(preparation, model, auth?.ApiKey, headers, customInstructions, ct, ThinkingLevel, auth?.Env, null, retryPolicy, Emit, "manual");
            }
            if (ct.IsCancellationRequested) throw new OperationCanceledException("Compaction cancelled");
            var entryId = SessionManager.AppendCompaction(result.Summary, result.FirstKeptEntryId, (int)result.TokensBefore, result.Details, fromExtension, result.Usage);
            var estimatedTokensAfter = Compaction.EstimateMessagesTokens(SessionManager.BuildSessionProjection().Messages);
            _transcript.Clear();
            _transcript.AddRange(SessionManager.BuildSessionContext().Messages);
            _transcriptInitialized = true;
            var finalResult = new CompactionResult
            {
                Summary = result.Summary,
                FirstKeptEntryId = result.FirstKeptEntryId,
                TokensBefore = result.TokensBefore,
                EstimatedTokensAfter = estimatedTokensAfter,
                Usage = result.Usage,
                Details = result.Details,
            };
            var saved = SessionManager.GetEntry(entryId);
            if (saved is not null)
                await EmitCompactAsync((JsonObject)saved.DeepClone(), fromExtension, "manual", false);
            if (ReferenceEquals(_manualCompactionCts, cts)) _manualCompactionCts = null;
            IsCompacting = false;
            Emit(new JsonObject
            {
                ["type"] = "compaction_end",
                ["reason"] = "manual",
                ["result"] = finalResult.ToJson(),
                ["aborted"] = false,
                ["willRetry"] = false,
            });
            return finalResult;
        }
        catch (Exception ex)
        {
            var aborted = ct.IsCancellationRequested || cancelledByExtension;
            var errorMessage = aborted ? (string?)null : $"Compaction failed: {ex.Message}";
            if (ReferenceEquals(_manualCompactionCts, cts)) _manualCompactionCts = null;
            IsCompacting = false;
            var endEvent = new JsonObject
            {
                ["type"] = "compaction_end",
                ["reason"] = "manual",
                ["aborted"] = aborted,
                ["willRetry"] = false,
            };
            if (errorMessage is not null) endEvent["errorMessage"] = errorMessage;
            Emit(endEvent);
            await EmitCompactFailedAsync("manual", errorMessage, aborted, false, fromExtension);
            throw;
        }
        finally
        {
            if (ReferenceEquals(_manualCompactionCts, cts)) _manualCompactionCts = null;
            IsCompacting = false;
        }
    }

    public JsonObject? GetContextUsage()
    {
        var model = Model;
        if (model is null) return null;
        var contextWindow = model.ContextWindow;
        if (contextWindow <= 0) return null;
        var projection = SessionManager.BuildSessionProjection();
        var branch = SessionManager.GetBranch();
        JsonObject? latestCompaction = null;
        foreach (var entry in branch)
            if (PiJson.Str(entry, "type") == "compaction") latestCompaction = entry;
        if (latestCompaction is not null)
        {
            var projectedAssistants = new HashSet<string>();
            foreach (var entry in projection.Entries)
            {
                if (entry.Messages.Any(m => PiJson.Str(m, "role") == "assistant" &&
                        PiJson.Str(m, "stopReason") is not ("aborted" or "error") &&
                        PiJson.Obj(m, "usage") is { } u && Compaction.CalculateContextTokens(u) > 0))
                {
                    var id = PiJson.Str(entry.SourceEntry, "id");
                    if (id is not null) projectedAssistants.Add(id);
                }
            }
            var compactionIndex = branch.FindIndex(e => PiJson.Str(e, "id") == PiJson.Str(latestCompaction, "id"));
            var hasPostCompactionUsage = false;
            for (var i = compactionIndex + 1; i < branch.Count; i++)
                if (projectedAssistants.Contains(PiJson.Str(branch[i], "id") ?? "")) { hasPostCompactionUsage = true; break; }
            if (!hasPostCompactionUsage)
                return new JsonObject { ["tokens"] = null, ["contextWindow"] = contextWindow, ["percent"] = null };
        }
        var estimate = Compaction.EstimateProjectedContextTokens(projection, branch);
        var percent = estimate.Tokens / (double)contextWindow * 100.0;
        return new JsonObject { ["tokens"] = estimate.Tokens, ["contextWindow"] = contextWindow, ["percent"] = percent };
    }

    public JsonObject GetSessionStats()
    {
        var entries = SessionManager.Entries;
        var userMessages = 0; var assistantMessages = 0; var toolCalls = 0; var toolResults = 0;
        long input = 0, output = 0, cacheRead = 0, cacheWrite = 0;
        double cost = 0;
        void AddUsage(JsonObject? usage)
        {
            if (usage is null) return;
            input += PiJson.Long(usage, "input") ?? 0;
            output += PiJson.Long(usage, "output") ?? 0;
            cacheRead += PiJson.Long(usage, "cacheRead") ?? 0;
            cacheWrite += PiJson.Long(usage, "cacheWrite") ?? 0;
            if (usage["cost"] is JsonObject c) cost += PiJson.Double(c, "total") ?? 0;
        }
        foreach (var entry in entries)
        {
            var type = PiJson.Str(entry, "type");
            if (type == "usage") AddUsage(PiJson.Obj(entry, "usage"));
            if (type == "compaction" || type == "branch_summary") AddUsage(PiJson.Obj(entry, "usage"));
            if (type != "message") continue;
            var msg = PiJson.Obj(entry, "message");
            if (msg is null) continue;
            var role = PiJson.Str(msg, "role");
            switch (role)
            {
                case "user": userMessages++; break;
                case "assistant":
                    assistantMessages++;
                    AddUsage(PiJson.Obj(msg, "usage"));
                    if (msg["content"] is JsonArray ac) toolCalls += ac.OfType<JsonObject>().Count(b => PiJson.Str(b, "type") == "toolCall");
                    break;
                case "toolResult":
                    toolResults++;
                    AddUsage(PiJson.Obj(msg, "usage"));
                    break;
            }
        }
        var result = new JsonObject
        {
            ["sessionFile"] = SessionManager.SessionFile,
            ["sessionId"] = SessionManager.SessionId,
            ["userMessages"] = userMessages,
            ["assistantMessages"] = assistantMessages,
            ["toolCalls"] = toolCalls,
            ["toolResults"] = toolResults,
            ["totalMessages"] = entries.Count(e => PiJson.Str(e, "type") == "message"),
            ["tokens"] = new JsonObject
            {
                ["input"] = input, ["output"] = output, ["cacheRead"] = cacheRead, ["cacheWrite"] = cacheWrite,
                ["total"] = input + output + cacheRead + cacheWrite,
            },
            ["cost"] = cost,
        };
        if (SessionManager.SessionFile is null) result.Remove("sessionFile");
        var contextUsage = GetContextUsage();
        if (contextUsage is not null) result["contextUsage"] = contextUsage;
        return result;
    }

    public string? GetLastAssistantTextFromBranch()
    {
        foreach (var entry in SessionManager.GetBranch().AsEnumerable().Reverse())
        {
            if (PiJson.Str(entry, "type") != "message") continue;
            var msg = PiJson.Obj(entry, "message");
            if (msg is null || PiJson.Str(msg, "role") != "assistant") continue;
            var stop = PiJson.Str(msg, "stopReason");
            if (stop is "error" or "aborted") continue;
            var text = ExtractAssistantText(msg);
            if (!string.IsNullOrEmpty(text)) return text;
        }
        return null;
    }

    public List<JsonObject> GetUserMessagesForForking()
    {
        var result = new List<JsonObject>();
        foreach (var entry in SessionManager.GetBranch())
        {
            if (PiJson.Str(entry, "type") != "message") continue;
            var msg = PiJson.Obj(entry, "message");
            if (msg is null || PiJson.Str(msg, "role") != "user") continue;
            var text = SystemPromptBuilder.ContentText(msg["content"]);
            result.Add(new JsonObject { ["entryId"] = PiJson.Str(entry, "id"), ["text"] = text });
        }
        return result;
    }

    private static readonly Regex[] NonRetryableLimitPatterns =
    [
        new("GoUsageLimitError|FreeUsageLimitError|Monthly usage limit reached|available balance|insufficient_quota|out of budget|quota exceeded|billing|subscription_sharing_usage_limit_exceeded|subscription_sharing_workplace_individual_usage_limit_exceeded", RegexOptions.IgnoreCase),
        new("\"code\"\\s*:\\s*\"?1308(?![0-9])", RegexOptions.IgnoreCase),
        new("reached (?:your monthly|today's) .*?(?:allowance|limit)|Monthly Google AI Ultra allowance reached|is not available on the Google AI Ultra plan", RegexOptions.IgnoreCase),
    ];

    private static readonly Regex[] RetryableErrorPatterns =
    [
        new("overloaded|server_busy|servers are currently busy|currently experiencing high demand|model is at capacity|admission ceiling|rate.?limit|too many requests|^throttling error:|rate increased too quickly", RegexOptions.IgnoreCase),
        new("(?<![a-z0-9])(?:429|500|502|503|504|520|524|525)(?![a-z0-9])", RegexOptions.IgnoreCase),
        new("service.?(?:is.?)?(?:temporarily.?)?unavailable|provider.?(?:is.?)?temporarily.?unavailable|server.?error|internal.?error", RegexOptions.IgnoreCase),
        new("provider.?returned.?(?:an.?)?error|\"type\"\\s*:\\s*\"api_error\"|exceeded request buffer limit while retrying upstream|unable to forward upstream|upstream.?request.?failed|upstream_stream_read_error|stream was interrupted|http/?2 stream failed|upstream.?sse.?stream.?failed", RegexOptions.IgnoreCase),
        new("network.?error|connection.?error|connection.?refused|connection.?lost|connection.?closed|other side closed|fetch failed|request to \\S+ failed, reason:|getaddrinfo|(?<![a-z0-9_])(?:ECONNRESET|ECONNABORTED|ECONNREFUSED|ETIMEDOUT|EPIPE)(?![a-z0-9_])|connection reset by peer|ENOTFOUND|EAI_AGAIN|upstream.?connect|reset before headers|socket hang up|socket connection was closed|timed? out|timeout|terminated", RegexOptions.IgnoreCase),
        new("websocket.?closed|websocket.?error|websocket.?connection.?limit.?reached", RegexOptions.IgnoreCase),
        new("ended without|stream ended before message_stop|stream ended before a terminal response event|http2 request did not get a response|provider finish_reason: error|provider stopped with: error|provider stopped with: malformed_response|returned an empty response|stopped before completing the response|stream disconnected before completion|cut short after the reply had begun|ended the response before it was complete|connection to the provider was reset|reported a failure while generating the response|pending stream has been canceled", RegexOptions.IgnoreCase),
        new("retry delay|you can retry your request|try your request again|please retry your request|repeat the request later|ResourceExhausted|subscription_sharing_usage_unavailable|subscription_sharing_user_unavailable", RegexOptions.IgnoreCase),
    ];

    internal static bool IsRetryableErrorMessage(string message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        if (NonRetryableLimitPatterns.Any(p => p.IsMatch(message))) return false;
        return RetryableErrorPatterns.Any(p => p.IsMatch(message));
    }

    private static bool IsRetryableError(string message) => IsRetryableErrorMessage(message);
}
