using System.Text.Json.Nodes;
using PiSharp.Core.Extensions;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Tools;

namespace PiSharp.Core.Session;

public sealed partial class AgentSession
{
    private List<string>? _activeToolNames;
    private readonly List<JsonObject> _pendingNextTurnCustomMessages = new();

    public IReadOnlyList<ITool> GetDeclaredTools()
    {
        if (_activeToolNames is null)
            return Tools.Where(t => t.Exposure != "hidden").ToList();
        var byName = Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var list = new List<ITool>();
        foreach (var name in _activeToolNames)
        {
            if (byName.TryGetValue(name, out var tool) && tool.Exposure != "hidden" && !list.Contains(tool))
                list.Add(tool);
        }
        return list;
    }

    public void SetActiveToolNames(IEnumerable<string> names)
    {
        var requested = names.ToList();
        var requestedSet = new HashSet<string>(requested, StringComparer.Ordinal);
        var current = _activeToolNames ?? Tools.Select(t => t.Name).ToList();
        var result = new List<string>();
        foreach (var name in current)
        {
            if (requestedSet.Contains(name) && Tools.Any(t => t.Name == name && t.Exposure != "hidden") && !result.Contains(name))
                result.Add(name);
        }
        foreach (var name in requested)
        {
            if (!result.Contains(name) && Tools.Any(t => t.Name == name && t.Exposure != "hidden"))
                result.Add(name);
        }
        _activeToolNames = result;
    }

    public void InitializeActiveToolNames(IEnumerable<string> names) => _activeToolNames = names.Distinct().ToList();

    private int _extensionTurnIndex;
    private string? _forcedSystemPromptForRun;
    private string _lastActivityOutcome = "completed";
    private readonly List<JsonObject> _beforeAgentStartCustomMessages = new();
    private readonly Dictionary<JsonObject, string> _entryIdsByMessage = new(ReferenceEqualityComparer.Instance);

    private async Task<JsonObject?> EmitExtensionEventAsync(JsonObject ev, CancellationToken ct = default)
    {
        if (Extensions is null) return null;
        return await Extensions.EmitEventAsync(ev, ct: ct).ConfigureAwait(false) as JsonObject;
    }

    private async Task PublishMessageStartAsync(JsonObject message)
    {
        if (Extensions is not null)
            await EmitExtensionEventAsync(new JsonObject { ["type"] = "message_start", ["message"] = message.DeepClone() }).ConfigureAwait(false);
        Emit(new JsonObject { ["type"] = "message_start", ["message"] = message.DeepClone() });
    }

    private async Task PublishMessageUpdateAsync(JsonObject updateEvent)
    {
        if (Extensions is not null)
        {
            var extEvent = new JsonObject
            {
                ["type"] = "message_update",
                ["message"] = updateEvent["message"]?.DeepClone(),
                ["assistantMessageEvent"] = updateEvent["assistantMessageEvent"]?.DeepClone(),
            };
            await EmitExtensionEventAsync(extEvent).ConfigureAwait(false);
        }
        Emit((JsonObject)updateEvent.DeepClone());
    }

    private async Task PublishMessageEndAsync(JsonObject message)
    {
        if (Extensions is not null)
        {
            var extEvent = new JsonObject { ["type"] = "message_end", ["message"] = message.DeepClone() };
            var result = await EmitExtensionEventAsync(extEvent).ConfigureAwait(false);
            if (result?["message"] is JsonObject replacement)
            {
                var oldRole = PiJson.Str(message, "role");
                var newRole = PiJson.Str(replacement, "role");
                if (oldRole == newRole)
                {
                    message.Clear();
                    foreach (var (key, value) in replacement)
                        message[key] = value?.DeepClone();
                    if ((oldRole is "user" or "assistant" or "toolResult" or "custom") && message["content"] is null)
                        message["content"] = new JsonArray();
                }
                else
                {
                    ReportExtensionError("<runtime>", "message_end", "message_end handlers must return a message with the same role");
                }
            }
        }
        Emit(new JsonObject { ["type"] = "message_end", ["message"] = message.DeepClone() });
    }

    private void ReportExtensionError(string path, string eventName, string message)
    {
        if (Extensions is not null)
            Extensions.ErrorHandler?.Invoke(new ExtensionErrorInfo { ExtensionPath = path, Event = eventName, Error = message });
        else
            Console.Error.WriteLine($"Extension error ({path}): {message}");
    }

    private async Task PublishAgentStartAsync()
    {
        _extensionTurnIndex = 0;
        if (Extensions is not null)
            await EmitExtensionEventAsync(new JsonObject { ["type"] = "agent_start" }).ConfigureAwait(false);
        Emit(new JsonObject { ["type"] = "agent_start" });
    }

    private async Task PublishTurnStartAsync()
    {
        if (Extensions is not null)
            await EmitExtensionEventAsync(new JsonObject
            {
                ["type"] = "turn_start",
                ["turnIndex"] = _extensionTurnIndex,
                ["timestamp"] = PiJson.NowMs(),
            }).ConfigureAwait(false);
        Emit(new JsonObject { ["type"] = "turn_start" });
    }

    private JsonObject BuildBoundaryContextPreview()
    {
        var projection = SessionManager.BuildSessionProjection();
        var contextEntries = new JsonArray();
        foreach (var entry in projection.Entries)
        {
            contextEntries.Add(new JsonObject
            {
                ["sourceEntry"] = entry.SourceEntry.DeepClone(),
                ["messages"] = new JsonArray(entry.Messages.Select(m => (JsonNode?)m.DeepClone()).ToArray()),
            });
        }
        var contextMessages = new JsonArray(projection.Messages.Select(m => (JsonNode?)m.DeepClone()).ToArray());
        var llm = Transcript.ConvertToLlm(projection.Messages);
        var llmMessages = new JsonArray(llm.Select(m => (JsonNode?)m.DeepClone()).ToArray());
        var pendingMessages = new JsonArray();
        foreach (var item in _steering)
            pendingMessages.Add(Transcript.CreateUserMessage(item.Text, item.Images));
        foreach (var item in _followUp)
            pendingMessages.Add(Transcript.CreateUserMessage(item.Text, item.Images));
        foreach (var custom in _pendingNextTurnCustomMessages)
            pendingMessages.Add(custom.DeepClone());
        var lastRole = llm.Count > 0 ? PiJson.Str(llm[^1], "role") : null;
        var hasNonSystem = llm.Any(m => PiJson.Str(m, "role") != "system");
        var canContinue = (hasNonSystem && lastRole != "assistant") ||
            _pendingNextTurnCustomMessages.Count > 0 ||
            PendingMessageCount > 0;
        return new JsonObject
        {
            ["contextEntries"] = contextEntries,
            ["contextMessages"] = contextMessages,
            ["llmMessages"] = llmMessages,
            ["pendingMessages"] = pendingMessages,
            ["canContinue"] = canContinue,
        };
    }

    private bool ApplyBoundaryEntries(JsonArray entries)
    {
        var changed = false;
        foreach (var draft in entries.OfType<JsonObject>())
        {
            var type = PiJson.Str(draft, "type");
            string? id = null;
            if (type == "custom")
            {
                id = SessionManager.AppendCustomEntry(PiJson.Str(draft, "customType") ?? "", draft["data"]?.DeepClone());
            }
            else if (type == "custom_message")
            {
                id = SessionManager.AppendCustomMessageEntry(
                    PiJson.Str(draft, "customType") ?? "",
                    draft["content"]?.DeepClone() ?? new JsonArray(),
                    PiJson.Bool(draft, "display") ?? false,
                    draft["details"]?.DeepClone());
            }
            else if (type == "context_edit" && PiJson.Str(draft, "targetId") is { } targetId)
            {
                id = SessionManager.AppendContextEdit(targetId, PiJson.Obj(draft, "replacement"));
            }
            else if (type == "compaction")
            {
                var usageNow = GetContextUsage();
                var tokensBefore = usageNow is null ? 0 : PiJson.Long(usageNow, "tokens") ?? 0;
                id = SessionManager.AppendCompaction(
                    PiJson.Str(draft, "summary") ?? "",
                    PiJson.Str(draft, "firstKeptEntryId") ?? "",
                    (int)tokensBefore,
                    draft["details"]?.DeepClone(),
                    true,
                    PiJson.Obj(draft, "usage"));
            }
            if (id is not null && SessionManager.GetEntry(id) is { } appended)
            {
                Emit(new JsonObject { ["type"] = "entry_appended", ["entry"] = appended.DeepClone() });
                changed = true;
            }
        }
        if (changed) RefreshContext();
        return changed;
    }

    private async Task<bool> PublishTurnEndExtensionAsync(JsonObject message, List<JsonObject> toolResults)
    {
        _lastActivityOutcome = PiJson.Str(message, "stopReason") switch
        {
            "aborted" => "aborted",
            "error" => "error",
            _ => "completed",
        };
        var extensionContinue = false;
        if (Extensions is not null)
        {
            _entryIdsByMessage.TryGetValue(message, out var messageEntryId);
            if (messageEntryId is null && PiJson.Str(message, "role") == "assistant" && _lastAssistantEntryId is not null)
                messageEntryId = _lastAssistantEntryId;
            var toolResultEntryIds = new JsonArray();
            foreach (var tr in toolResults)
                if (_entryIdsByMessage.TryGetValue(tr, out var trEntry))
                    toolResultEntryIds.Add(trEntry);
            var result = await EmitExtensionEventAsync(new JsonObject
            {
                ["type"] = "turn_end",
                ["turnIndex"] = _extensionTurnIndex,
                ["message"] = message.DeepClone(),
                ["toolResults"] = new JsonArray(toolResults.Select(t => (JsonNode?)t.DeepClone()).ToArray()),
                ["messageEntryId"] = messageEntryId,
                ["toolResultEntryIds"] = toolResultEntryIds,
                ["outcome"] = _lastActivityOutcome,
                ["entries"] = new JsonArray(),
                ["continue"] = false,
                ["context"] = BuildBoundaryContextPreview(),
            }).ConfigureAwait(false);
            if (result is not null)
            {
                if (result["entries"] is JsonArray drafts) ApplyBoundaryEntries(drafts);
                if (PiJson.Bool(result, "continue") == true)
                {
                    var context = BuildBoundaryContextPreview();
                    if (PiJson.Bool(context, "canContinue") == true) extensionContinue = true;
                    else ReportExtensionError("<boundary>", "turn_end", "turn_end requested continuation without runnable model context");
                }
            }
        }
        _extensionTurnIndex++;
        return extensionContinue;
    }

    private async Task PublishAgentEndAsync(List<JsonObject> runMessages, bool willRetry)
    {
        var messages = new JsonArray(runMessages.Select(m => (JsonNode?)m.DeepClone()).ToArray());
        if (Extensions is not null)
            await EmitExtensionEventAsync(new JsonObject { ["type"] = "agent_end", ["messages"] = messages.DeepClone() }).ConfigureAwait(false);
        Emit(new JsonObject { ["type"] = "agent_end", ["messages"] = messages, ["willRetry"] = willRetry });
    }

    private async Task PublishAgentSettledAsync(bool aborted)
    {
        if (Extensions is not null)
            await EmitExtensionEventAsync(new JsonObject { ["type"] = "agent_settled", ["aborted"] = aborted }).ConfigureAwait(false);
        Emit(new JsonObject { ["type"] = "agent_settled", ["aborted"] = aborted });
    }

    private async Task PublishToolExecutionStartAsync(string toolCallId, string toolName, JsonObject args)
    {
        if (Extensions is not null)
            await EmitExtensionEventAsync(new JsonObject
            {
                ["type"] = "tool_execution_start",
                ["toolCallId"] = toolCallId,
                ["toolName"] = toolName,
                ["args"] = args.DeepClone(),
            }).ConfigureAwait(false);
        Emit(new JsonObject
        {
            ["type"] = "tool_execution_start",
            ["toolCallId"] = toolCallId,
            ["toolName"] = toolName,
            ["args"] = args.DeepClone(),
        });
    }

    private JsonObject? EmitExtensionEventSyncless(JsonObject ev)
    {
        if (Extensions is null) return null;
        try { return Extensions.EmitEventAsync(ev).GetAwaiter().GetResult() as JsonObject; }
        catch { return null; }
    }

    public async Task SendCustomMessageAsync(JsonObject message, JsonObject? options)
    {
        var appMessage = new JsonObject
        {
            ["role"] = "custom",
            ["customType"] = PiJson.Str(message, "customType") ?? "",
            ["content"] = message["content"]?.DeepClone() ?? new JsonArray(),
            ["timestamp"] = PiJson.NowMs(),
        };
        if (message.TryGetPropertyValue("display", out var displayNode)) appMessage["display"] = displayNode?.DeepClone();
        if (message.TryGetPropertyValue("details", out var detailsNode)) appMessage["details"] = detailsNode?.DeepClone();
        var deliverAs = PiJson.Str(options, "deliverAs");
        var triggerTurn = PiJson.Bool(options, "triggerTurn");
        if (deliverAs == "nextTurn")
        {
            _pendingNextTurnCustomMessages.Add(appMessage);
            return;
        }
        if (IsStreaming && triggerTurn != false)
        {
            // Queue as a custom message to be flushed after the current turn; text-only queue fallback for now.
            _pendingNextTurnCustomMessages.Add(appMessage);
            return;
        }
        if (triggerTurn == true && !IsStreaming)
        {
            await StartUserLikeRunAsync(appMessage, isCustom: true).ConfigureAwait(false);
            return;
        }
        if (IsStreaming)
        {
            _pendingNextTurnCustomMessages.Add(appMessage);
            return;
        }
        AppendCustomMessageNow(appMessage);
        await Task.CompletedTask;
    }

    public async Task SendUserMessageFromExtensionAsync(JsonNode? content, JsonObject? options)
    {
        var textBuilder = new System.Text.StringBuilder();
        List<JsonObject>? images = null;
        if (content is JsonValue v && v.TryGetValue<string>(out var text))
        {
            textBuilder.Append(text);
        }
        else if (content is JsonArray arr)
        {
            foreach (var part in arr.OfType<JsonObject>())
            {
                if (PiJson.Str(part, "type") == "text") textBuilder.Append(PiJson.Str(part, "text") ?? "");
                else
                {
                    images ??= new List<JsonObject>();
                    images.Add((JsonObject)part.DeepClone());
                }
            }
        }
        else if (content is JsonValue v2 && v2.TryGetValue<string>(out var s2))
        {
            textBuilder.Append(s2);
        }
        var expand = PiJson.Bool(options, "expandPromptTemplates") ?? false;
        var deliverAs = PiJson.Str(options, "deliverAs");
        await PromptAsync(textBuilder.ToString(), images, expand, null, deliverAs, "extension").ConfigureAwait(false);
    }

    private void AppendCustomMessageNow(JsonObject appMessage)
    {
        var customType = PiJson.Str(appMessage, "customType") ?? "";
        var content = appMessage["content"]?.DeepClone() ?? new JsonArray();
        var display = PiJson.Bool(appMessage, "display") ?? false;
        var details = appMessage["details"]?.DeepClone();
        SessionManager.AppendCustomMessageEntry(customType, content, display, details);
        RefreshContext();
        Emit(new JsonObject { ["type"] = "message_start", ["message"] = appMessage.DeepClone() });
        Emit(new JsonObject { ["type"] = "message_end", ["message"] = appMessage.DeepClone() });
    }

    private async Task StartUserLikeRunAsync(JsonObject message, bool isCustom)
    {
        // Wrap custom trigger through the standard run loop using a custom message as the sole starting message.
        IsStreaming = true;
        _aborted = false;
        _retryAttempt = 0;
        _runCts = new CancellationTokenSource();
        var runMessages = new List<JsonObject> { message };
        _runMessages = runMessages;
        try
        {
            var currentContext = _transcriptInitialized ? _transcript : SessionManager.BuildSessionContext().Messages;
            if (!_transcriptInitialized)
            {
                _transcript.Clear();
                _transcript.AddRange(currentContext);
                _transcriptInitialized = true;
            }
            await PublishAgentStartAsync();
            await PublishTurnStartAsync();
            await PublishMessageStartAsync(message);
            await PublishMessageEndAsync(message);
            PersistMessage(message);
            _transcript.Add((JsonObject)message.DeepClone());
            var agentEndEmitted = await RunLoopAsync(_transcript, runMessages, skipInitialSteeringPoll: false, _runCts.Token).ConfigureAwait(false);
            if (!agentEndEmitted)
                await PublishAgentEndAsync(runMessages, false);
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
}
