using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Tools;

namespace PiSharp.Core.Session;

public sealed partial class AgentSession
{
    private sealed class NestedScope
    {
        public int NextId = 1;
        public List<JsonObject> Calls { get; } = new();
        public bool Complete = true;
        public int ArgumentBytes;
        public JsonObject? Usage;
    }

    private readonly Dictionary<string, NestedScope> _nestedScopes = new(StringComparer.Ordinal);
    private readonly object _nestedLock = new();

    public IReadOnlyList<ITool> GetNestedCallableTools()
    {
        var active = GetActiveToolNames().ToHashSet(StringComparer.Ordinal);
        return Tools.Where(t =>
            t.Exposure is "codemode" or "deferred" ||
            (t.Exposure == "direct" && active.Contains(t.Name)))
            .Where(t => t.Exposure is not ("model-only" or "hidden"))
            .ToList();
    }

    private async Task PublishNestedEventAsync(JsonObject ev)
    {
        if (Extensions is not null)
            await EmitExtensionEventAsync((JsonObject)ev.DeepClone()).ConfigureAwait(false);
        Emit(ev);
    }

    public async Task<JsonObject> ExecuteNestedToolJsonAsync(string callerId, string name, JsonObject args, CancellationToken ct = default, Func<JsonObject, Task>? onUpdate = null)
    {
        NestedScope scope;
        string id;
        JsonObject record;
        lock (_nestedLock)
        {
            if (!_nestedScopes.TryGetValue(callerId, out scope!))
            {
                scope = new NestedScope();
                _nestedScopes[callerId] = scope;
            }
            id = $"{callerId}/{scope.NextId++}";
            record = new JsonObject { ["id"] = id, ["name"] = name, ["status"] = "unfinished" };
            if (scope.Calls.Count >= 256)
            {
                scope.Complete = false;
            }
            else
            {
                var json = PiJson.Stringify(args);
                var argBytes = System.Text.Encoding.UTF8.GetByteCount(json);
                if (argBytes > 8 * 1024 || scope.ArgumentBytes + argBytes > 32 * 1024)
                {
                    record["argumentsBytes"] = argBytes;
                    scope.Complete = false;
                }
                else
                {
                    record["arguments"] = args.DeepClone();
                    scope.ArgumentBytes += argBytes;
                }
                scope.Calls.Add(record);
            }
        }
        var toolCall = new JsonObject
        {
            ["type"] = "toolCall",
            ["id"] = id,
            ["name"] = name,
            ["arguments"] = args.DeepClone(),
        };
        var startEvent = new JsonObject
        {
            ["type"] = "tool_execution_start",
            ["toolCallId"] = id,
            ["toolName"] = name,
            ["args"] = args.DeepClone(),
            ["parentToolCallId"] = callerId,
        };
        await PublishNestedEventAsync(startEvent).ConfigureAwait(false);

        var started = System.Diagnostics.Stopwatch.StartNew();
        var context = new JsonObject
        {
            ["messages"] = new JsonArray(_transcriptInitialized ? _transcript.Select(m => (JsonNode?)m.DeepClone()).ToArray() : SessionManager.BuildSessionContext().Messages.Select(m => (JsonNode?)m.DeepClone()).ToArray()),
            ["parentToolCallId"] = callerId,
        };
        var options = new AgentToolCallOptions
        {
            Tools = GetNestedCallableTools().ToList(),
            AssistantMessage = _lastAssistantMessage is not null ? (JsonObject)_lastAssistantMessage.DeepClone() : new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray() },
            Context = context,
            BeforeToolCall = BeforeToolCallHook,
            AfterToolCall = AfterToolCallHook,
            OnUpdate = async partial =>
            {
                var updateEvent = new JsonObject
                {
                    ["type"] = "tool_execution_update",
                    ["toolCallId"] = id,
                    ["toolName"] = name,
                    ["args"] = args.DeepClone(),
                    ["partialResult"] = partial.DeepClone(),
                    ["parentToolCallId"] = callerId,
                };
                await PublishNestedEventAsync(updateEvent).ConfigureAwait(false);
                if (onUpdate is not null) await onUpdate(partial).ConfigureAwait(false);
            },
            Signal = ct,
            ToolContext = new ToolContext
            {
                Cwd = Cwd,
                Session = SessionManager,
                Model = Model,
                ThinkingLevel = ThinkingLevel,
                CancellationToken = ct,
                AgentSession = this,
            },
        };
        var outcome = await AgentToolRunner.RunToolCallAsync(toolCall, options).ConfigureAwait(false);
        var durationMs = outcome.DurationMs ?? (int)Math.Round(started.Elapsed.TotalMilliseconds);
        var text = string.Join("\n", outcome.Result.Content.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));
        lock (_nestedLock)
        {
            if (scope.Calls.Contains(record))
            {
                record["status"] = outcome.IsError ? "error" : "ok";
                record["durationMs"] = durationMs;
                if (outcome.IsError && text.Length > 0) record["error"] = text.Length > 500 ? text[..500] : text;
            }
            if (outcome.Result.Usage is not null)
            {
                scope.Usage ??= new JsonObject();
                // Sum usage fields conservatively into a combined object.
                var prev = scope.Usage;
                foreach (var (k, v) in outcome.Result.Usage)
                {
                    if (v is JsonValue nv && nv.TryGetValue<double>(out var d))
                        prev[k] = (prev[k] is JsonValue pv && pv.TryGetValue<double>(out var pd) ? pd : 0) + d;
                    else if (k == "cost" && v is JsonObject cost)
                    {
                        var pc = prev["cost"] is JsonObject existing ? existing : new JsonObject();
                        foreach (var (ck, cv) in cost)
                            if (cv is JsonValue cnv && cnv.TryGetValue<double>(out var cd))
                                pc[ck] = (pc[ck] is JsonValue cpv && cpv.TryGetValue<double>(out var cpd) ? cpd : 0) + cd;
                        prev["cost"] = pc;
                    }
                }
            }
        }
        var resultJson = new JsonObject { ["content"] = outcome.Result.Content.DeepClone() };
        if (outcome.Result.Details is not null) resultJson["details"] = outcome.Result.Details.DeepClone();
        if (outcome.Result.StructuredContent is not null) resultJson["structuredContent"] = outcome.Result.StructuredContent.DeepClone();
        if (outcome.Result.Usage is not null) resultJson["usage"] = outcome.Result.Usage.DeepClone();
        if (outcome.Result.Terminate) resultJson["terminate"] = true;
        if (outcome.Result.ExplicitIsError) resultJson["isError"] = true;
        var endEvent = new JsonObject
        {
            ["type"] = "tool_execution_end",
            ["toolCallId"] = id,
            ["toolName"] = name,
            ["result"] = resultJson.DeepClone(),
            ["isError"] = outcome.IsError,
            ["durationMs"] = durationMs,
            ["parentToolCallId"] = callerId,
        };
        await PublishNestedEventAsync(endEvent).ConfigureAwait(false);
        var response = new JsonObject
        {
            ["toolCall"] = outcome.ToolCall.DeepClone(),
            ["result"] = resultJson,
            ["isError"] = outcome.IsError,
            ["durationMs"] = durationMs,
        };
        return response;
    }

    public (JsonObject? NestedCalls, JsonObject? Usage) TakeNestedSummary(string callerId)
    {
        NestedScope? scope;
        lock (_nestedLock)
        {
            if (!_nestedScopes.TryGetValue(callerId, out scope)) return (null, null);
            _nestedScopes.Remove(callerId);
        }
        if (scope.Calls.Count == 0 && scope.Complete) return (null, scope.Usage);
        var calls = new JsonArray();
        foreach (var c in scope.Calls) calls.Add(c.DeepClone());
        var complete = scope.Complete && scope.Calls.All(c => PiJson.Str(c, "status") != "unfinished");
        return (new JsonObject { ["calls"] = calls, ["complete"] = complete }, scope.Usage);
    }

    public JsonObject ReadCodemodeStore()
    {
        var store = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var entry in SessionManager.GetBranch())
        {
            if (PiJson.Str(entry, "type") != "custom" || PiJson.Str(entry, "customType") != "codemode-store") continue;
            var data = PiJson.Obj(entry, "data");
            if (data is null) continue;
            if (data["delete"] is JsonArray del)
                foreach (var k in del.OfType<JsonValue>())
                    if (k.TryGetValue<string>(out var key)) store.Remove(key);
            if (data["set"] is JsonObject set)
                foreach (var (key, value) in set) store[key] = value?.DeepClone();
        }
        var result = new JsonObject();
        foreach (var (key, value) in store) result[key] = value?.DeepClone();
        return result;
    }

    public void AppendCodemodeStoreEntry(JsonObject set, JsonArray deleted)
    {
        var data = new JsonObject { ["set"] = set.DeepClone(), ["delete"] = deleted.DeepClone() };
        var id = SessionManager.AppendCustomEntry("codemode-store", data);
        if (SessionManager.GetEntry(id) is { } entry)
            Emit(new JsonObject { ["type"] = "entry_appended", ["entry"] = entry.DeepClone() });
    }
}
