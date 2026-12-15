using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;
using PiSharp.Core.Providers;
using PiSharp.Core.Session;

static class ProbeCompactionHooks
{
    private static string? Str(JsonObject? obj, string name) =>
        obj is not null && obj.TryGetPropertyValue(name, out var node) ? MediaJson.String(node) : null;

    private static bool Has(JsonObject? obj, string name) => obj is not null && obj.ContainsKey(name);

    private static string ContentText(JsonNode? content)
    {
        if (content is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        if (content is not JsonArray arr) return "";
        return string.Join("\n", arr.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));
    }

    private static JsonObject BriefMessage(JsonNode? messageNode)
    {
        var message = messageNode as JsonObject ?? new JsonObject();
        var o = new JsonObject
        {
            ["role"] = PiJson.Str(message, "role"),
            ["text"] = ContentText(message["content"]),
        };
        return o;
    }

    private static int EntryIndex(SessionManager sm, string? id)
    {
        if (id is null) return -1;
        var entries = sm.Entries;
        for (var i = 0; i < entries.Count; i++)
            if (PiJson.Str(entries[i], "id") == id) return i;
        return -1;
    }

    private static JsonObject SnapshotBeforeCompact(JsonObject ev, SessionManager sm)
    {
        var prep = PiJson.Obj(ev, "preparation") ?? new JsonObject();
        var branchEntries = PiJson.Arr(ev, "branchEntries") ?? new JsonArray();
        var firstKept = Str(prep, "firstKeptEntryId");
        var firstKeptIndex = -1;
        for (var i = 0; i < branchEntries.Count; i++)
            if (branchEntries[i] is JsonObject e && PiJson.Str(e, "id") == firstKept) { firstKeptIndex = i; break; }
        var fileOps = PiJson.Obj(prep, "fileOps");
        JsonArray SortedArray(JsonArray? arr) => new((arr ?? []).OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : "")
            .OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        var briefMessages = new JsonArray((PiJson.Arr(prep, "messagesToSummarize") ?? []).Select(m => (JsonNode?)BriefMessage(m)).ToArray());
        var briefPrefix = new JsonArray((PiJson.Arr(prep, "turnPrefixMessages") ?? []).Select(m => (JsonNode?)BriefMessage(m)).ToArray());
        var branchTypes = new JsonArray(branchEntries.Select(e => (JsonNode?)JsonValue.Create(
            e is JsonObject eo ? PiJson.Str(eo, "type") + (PiJson.Obj(eo, "message") is { } em ? ":" + PiJson.Str(em, "role") : "") : "")).ToArray());
        var settings = PiJson.Obj(prep, "settings") ?? new JsonObject();
        return new JsonObject
        {
            ["hook"] = "session_before_compact",
            ["reason"] = PiJson.Str(ev, "reason"),
            ["willRetry"] = PiJson.Bool(ev, "willRetry") == true,
            ["customInstructions"] = Has(ev, "customInstructions") ? JsonValue.Create(Str(ev, "customInstructions")) : null,
            ["hasSignal"] = true,
            ["preparation"] = new JsonObject
            {
                ["firstKeptEntryIndex"] = firstKeptIndex,
                ["tokensBefore"] = PiJson.Long(prep, "tokensBefore") ?? 0,
                ["isSplitTurn"] = PiJson.Bool(prep, "isSplitTurn") == true,
                ["messagesToSummarize"] = briefMessages,
                ["turnPrefixMessages"] = briefPrefix,
                ["previousSummary"] = PiJson.Str(prep, "previousSummary"),
                ["fileOps"] = new JsonObject
                {
                    ["read"] = SortedArray(fileOps?["read"] as JsonArray),
                    ["written"] = SortedArray(fileOps?["written"] as JsonArray),
                    ["edited"] = SortedArray(fileOps?["edited"] as JsonArray),
                },
                ["settings"] = new JsonObject
                {
                    ["enabled"] = PiJson.Bool(settings, "enabled") == true,
                    ["reserveTokens"] = PiJson.Long(settings, "reserveTokens") ?? 0,
                    ["keepRecentTokens"] = PiJson.Long(settings, "keepRecentTokens") ?? 0,
                },
            },
            ["branchEntries"] = branchTypes,
        };
    }

    private static JsonObject SnapshotCompact(JsonObject ev, SessionManager sm)
    {
        var entry = PiJson.Obj(ev, "compactionEntry") ?? new JsonObject();
        return new JsonObject
        {
            ["hook"] = "session_compact",
            ["reason"] = PiJson.Str(ev, "reason"),
            ["willRetry"] = PiJson.Bool(ev, "willRetry") == true,
            ["fromExtension"] = PiJson.Bool(ev, "fromExtension") == true,
            ["compactionEntry"] = new JsonObject
            {
                ["summary"] = PiJson.Str(entry, "summary"),
                ["tokensBefore"] = PiJson.Long(entry, "tokensBefore") ?? 0,
                ["firstKeptEntryIndex"] = EntryIndex(sm, PiJson.Str(entry, "firstKeptEntryId")),
                ["fromHook"] = PiJson.Bool(entry, "fromHook"),
                ["details"] = entry["details"]?.DeepClone(),
                ["usage"] = entry["usage"]?.DeepClone(),
            },
        };
    }

    private static JsonObject SnapshotCompactFailed(JsonObject ev)
    {
        return new JsonObject
        {
            ["hook"] = "session_compact_failed",
            ["reason"] = PiJson.Str(ev, "reason"),
            ["errorMessage"] = PiJson.Str(ev, "errorMessage"),
            ["aborted"] = PiJson.Bool(ev, "aborted") == true,
            ["willRetry"] = PiJson.Bool(ev, "willRetry") == true,
            ["fromExtension"] = PiJson.Bool(ev, "fromExtension") == true,
        };
    }

    private static JsonObject EntryBrief(JsonObject entry)
    {
        var o = new JsonObject { ["type"] = PiJson.Str(entry, "type") };
        if (PiJson.Obj(entry, "message") is { } msg)
        {
            o["role"] = PiJson.Str(msg, "role");
            o["text"] = ContentText(msg["content"]);
        }
        if (entry["summary"] is not null) o["summary"] = PiJson.Str(entry, "summary");
        return o;
    }

    private static JsonObject SnapshotBeforeTree(JsonObject ev, SessionManager sm)
    {
        var prep = PiJson.Obj(ev, "preparation") ?? new JsonObject();
        var entries = new JsonArray((PiJson.Arr(prep, "entriesToSummarize") ?? []).OfType<JsonObject>()
            .Select(e => (JsonNode?)EntryBrief(e)).ToArray());
        return new JsonObject
        {
            ["hook"] = "session_before_tree",
            ["hasSignal"] = true,
            ["preparation"] = new JsonObject
            {
                ["targetIndex"] = EntryIndex(sm, PiJson.Str(prep, "targetId")),
                ["oldLeafIndex"] = EntryIndex(sm, PiJson.Str(prep, "oldLeafId")),
                ["commonAncestorIndex"] = EntryIndex(sm, PiJson.Str(prep, "commonAncestorId")),
                ["entriesToSummarize"] = entries,
                ["userWantsSummary"] = PiJson.Bool(prep, "userWantsSummary") == true,
                ["customInstructions"] = PiJson.Str(prep, "customInstructions"),
                ["replaceInstructions"] = Has(prep, "replaceInstructions") ? PiJson.Bool(prep, "replaceInstructions") ?? false : null,
                ["label"] = PiJson.Str(prep, "label"),
            },
        };
    }

    private static JsonObject SnapshotTree(JsonObject ev, SessionManager sm)
    {
        var summary = PiJson.Obj(ev, "summaryEntry");
        return new JsonObject
        {
            ["hook"] = "session_tree",
            ["newLeafIndex"] = EntryIndex(sm, PiJson.Str(ev, "newLeafId")),
            ["oldLeafIndex"] = EntryIndex(sm, PiJson.Str(ev, "oldLeafId")),
            ["summaryEntry"] = summary is null ? null : new JsonObject
            {
                ["type"] = PiJson.Str(summary, "type"),
                ["summary"] = PiJson.Str(summary, "summary"),
                ["fromHook"] = PiJson.Bool(summary, "fromHook"),
                ["details"] = summary["details"]?.DeepClone(),
                ["usage"] = summary["usage"]?.DeepClone(),
                ["parentIndex"] = EntryIndex(sm, PiJson.Str(summary, "parentId")),
                ["fromIdIndex"] = EntryIndex(sm, PiJson.Str(summary, "fromId")),
            },
            ["fromExtension"] = Has(ev, "fromExtension") ? PiJson.Bool(ev, "fromExtension") : null,
        };
    }

    private static JsonObject SnapshotEvents(IEnumerable<JsonObject> events)
    {
        var arr = new JsonArray();
        foreach (var ev in events)
        {
            var type = PiJson.Str(ev, "type");
            if (type == "compaction_start")
                arr.Add(new JsonObject { ["type"] = type, ["reason"] = PiJson.Str(ev, "reason") });
            else if (type == "compaction_end")
            {
                var o = new JsonObject
                {
                    ["type"] = type,
                    ["reason"] = PiJson.Str(ev, "reason"),
                    ["aborted"] = PiJson.Bool(ev, "aborted") == true,
                    ["willRetry"] = PiJson.Bool(ev, "willRetry") == true,
                };
                if (ev["errorMessage"] is not null) o["errorMessage"] = PiJson.Str(ev, "errorMessage");
                if (ev["result"] is JsonObject result)
                {
                    o["result"] = new JsonObject
                    {
                        ["summary"] = PiJson.Str(result, "summary"),
                        ["tokensBefore"] = PiJson.Long(result, "tokensBefore") ?? 0,
                        ["estimatedTokensAfter"] = PiJson.Long(result, "estimatedTokensAfter"),
                        ["usage"] = result["usage"]?.DeepClone(),
                        ["details"] = result["details"]?.DeepClone(),
                    };
                }
                arr.Add(o);
            }
        }
        return new JsonObject { ["events"] = arr };
    }

    private static JsonObject SnapshotEntries(SessionManager sm)
    {
        var entries = sm.Entries;
        var arr = new JsonArray();
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var type = PiJson.Str(entry, "type");
            var o = new JsonObject { ["type"] = type };
            if (PiJson.Obj(entry, "message") is { } msg)
            {
                o["role"] = PiJson.Str(msg, "role");
                o["text"] = ContentText(msg["content"]);
            }
            if (type == "compaction")
            {
                o["summary"] = PiJson.Str(entry, "summary");
                o["tokensBefore"] = PiJson.Long(entry, "tokensBefore") ?? 0;
                o["firstKeptEntryIndex"] = EntryIndex(sm, PiJson.Str(entry, "firstKeptEntryId"));
                o["fromHook"] = PiJson.Bool(entry, "fromHook");
                o["details"] = entry["details"]?.DeepClone();
                o["usage"] = entry["usage"]?.DeepClone();
            }
            else if (type == "branch_summary")
            {
                o["summary"] = PiJson.Str(entry, "summary");
                o["fromHook"] = PiJson.Bool(entry, "fromHook");
                o["details"] = entry["details"]?.DeepClone();
                o["usage"] = entry["usage"]?.DeepClone();
                o["parentIndex"] = EntryIndex(sm, PiJson.Str(entry, "parentId"));
                o["fromIdIndex"] = EntryIndex(sm, PiJson.Str(entry, "fromId"));
            }
            else if (type == "label")
            {
                o["targetIndex"] = EntryIndex(sm, PiJson.Str(entry, "targetId"));
                o["label"] = PiJson.Str(entry, "label");
            }
            arr.Add(o);
        }
        return new JsonObject { ["entries"] = arr };
    }

    public static async Task<JsonNode> RunAsync(JsonObject input, string agentDir, string cwd)
    {
        var modelRuntime = ModelRuntime.Create(agentDir);
        modelRuntime.SetRuntimeApiKey("faux", "sk-test");
        var mockModel = new ModelInfo
        {
            Id = "faux-1", Name = "Faux 1", Api = "probe-scripted", Provider = "faux",
            BaseUrl = "http://x", Reasoning = false, Input = ["text"],
            Cost = new ModelCost(), ContextWindow = 10000, MaxTokens = 1000,
        };
        var results = new JsonArray();
        foreach (var c in (PiJson.Arr(input, "cases") ?? []).OfType<JsonObject>())
        {
            var caseName = PiJson.Str(c, "name") ?? "";
            var summaryRequests = new List<string>();
            var responses = (PiJson.Arr(c, "responses") ?? new JsonArray()).OfType<JsonObject>().Select(o => (JsonObject)o.DeepClone()).ToList();
            var client = new ProbeCompactionLlmClient { Responses = responses, SummaryRequests = summaryRequests };
            LlmClients.Register("probe-scripted", client);
            var sm = SessionManager.InMemory(cwd);
            foreach (var init in (PiJson.Arr(c, "initial") ?? []).OfType<JsonObject>())
            {
                if (PiJson.Str(init, "role") == "assistant")
                {
                    var assistant = Transcript.CreateAssistantMessage(mockModel, "stop");
                    assistant["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = PiJson.Str(init, "text") ?? "" });
                    assistant["usage"] = init["usage"] is JsonObject usage ? usage.DeepClone() : new JsonObject
                    {
                        ["input"] = 10, ["output"] = 5, ["cacheRead"] = 0, ["cacheWrite"] = 0,
                        ["totalTokens"] = 15,
                        ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0 },
                    };
                    assistant["timestamp"] = PiJson.Long(init, "timestamp") ?? 1001;
                    sm.AppendMessage(assistant);
                }
                else
                {
                    var user = Transcript.CreateUserMessage(PiJson.Str(init, "text") ?? "");
                    user["timestamp"] = PiJson.Long(init, "timestamp") ?? 1000;
                    sm.AppendMessage(user);
                }
            }
            var settings = c["settings"] is JsonObject sObj ? (JsonObject)sObj.DeepClone() : new JsonObject();
            var compactionSettings = PiJson.Obj(settings, "compaction");
            var autoEnabled = compactionSettings is null || PiJson.Bool(compactionSettings, "enabled") != false;
            var session = new AgentSession(new AgentSessionOptions
            {
                Cwd = cwd,
                AgentDir = agentDir,
                ModelRuntime = modelRuntime,
                SessionManager = sm,
                ResourceLoader = new ResourceLoader(new ResourceLoaderOptions
                {
                    Cwd = cwd, AgentDir = agentDir, NoContextFiles = true, NoSkills = true,
                    NoPromptTemplates = true, NoThemes = true,
                }),
                Model = mockModel,
                ThinkingLevel = "off",
                Tools = [],
                Settings = settings,
                AutoCompactionEnabled = autoEnabled,
                AutoRetryEnabled = false,
            });
            var hookLogs = new JsonArray();
            var events = new List<JsonObject>();
            session.Subscribe(ev => events.Add((JsonObject)ev.DeepClone()));
            var hooks = PiJson.Obj(c, "hooks");
            var beforeCompactAction = Str(hooks, "beforeCompact");
            if (beforeCompactAction is not null)
            {
                session.SessionBeforeCompactHook = async (ev, ct) =>
                {
                    hookLogs.Add(SnapshotBeforeCompact(ev, sm));
                    await Task.CompletedTask;
                    if (beforeCompactAction == "throw") throw new InvalidOperationException("before compact boom");
                    if (beforeCompactAction is "cancel") return new JsonObject { ["cancel"] = true };
                    if (beforeCompactAction is "abort")
                    {
                        session.AbortCompaction();
                        return null;
                    }
                    if (beforeCompactAction is "custom" or "abortThenCustom")
                    {
                        if (beforeCompactAction == "abortThenCustom") session.AbortCompaction();
                        var prep = PiJson.Obj(ev, "preparation") ?? new JsonObject();
                        var compaction = new JsonObject
                        {
                            ["summary"] = Str(hooks, "customSummary") ?? "custom summary",
                            ["firstKeptEntryId"] = PiJson.Str(prep, "firstKeptEntryId") ?? "",
                            ["tokensBefore"] = PiJson.Double(hooks, "customTokensBefore") is { } ctb ? (long)ctb : PiJson.Long(prep, "tokensBefore") ?? 0,
                        };
                        if (hooks?["customDetails"] is not null) compaction["details"] = hooks["customDetails"]!.DeepClone();
                        if (hooks?["customUsage"] is not null) compaction["usage"] = hooks["customUsage"]!.DeepClone();
                        return new JsonObject { ["compaction"] = compaction };
                    }
                    return null;
                };
            }
            var compactAction = Str(hooks, "compact");
            if (compactAction is not null)
            {
                session.SessionCompactHook = ev =>
                {
                    hookLogs.Add(SnapshotCompact(ev, sm));
                    if (compactAction == "throw") throw new InvalidOperationException("compact boom");
                    return Task.CompletedTask;
                };
            }
            var compactFailedAction = Str(hooks, "compactFailed");
            if (compactFailedAction is not null)
            {
                session.SessionCompactFailedHook = ev =>
                {
                    hookLogs.Add(SnapshotCompactFailed(ev));
                    if (compactFailedAction == "throw") throw new InvalidOperationException("compact failed boom");
                    return Task.CompletedTask;
                };
            }
            var beforeTreeAction = Str(hooks, "beforeTree");
            if (beforeTreeAction is not null)
            {
                session.SessionBeforeTreeHook = async (ev, ct) =>
                {
                    hookLogs.Add(SnapshotBeforeTree(ev, sm));
                    await Task.CompletedTask;
                    if (beforeTreeAction == "throw") throw new InvalidOperationException("before tree boom");
                    if (beforeTreeAction == "cancel") return new JsonObject { ["cancel"] = true };
                    if (beforeTreeAction == "abort")
                    {
                        session.AbortBranchSummary();
                        return null;
                    }
                    if (beforeTreeAction == "summary")
                    {
                        var summary = new JsonObject { ["summary"] = Str(hooks, "treeSummary") ?? "extension branch summary" };
                        if (hooks?["treeDetails"] is not null) summary["details"] = hooks["treeDetails"]!.DeepClone();
                        if (hooks?["treeUsage"] is not null) summary["usage"] = hooks["treeUsage"]!.DeepClone();
                        return new JsonObject { ["summary"] = summary };
                    }
                    if (beforeTreeAction == "overrides")
                    {
                        var result = new JsonObject();
                        if (Has(hooks, "treeCustomInstructions"))
                            result["customInstructions"] = Str(hooks, "treeCustomInstructions");
                        if (Has(hooks, "treeReplaceInstructions"))
                            result["replaceInstructions"] = PiJson.Bool(hooks, "treeReplaceInstructions") == true;
                        if (Has(hooks, "treeLabel")) result["label"] = Str(hooks, "treeLabel");
                        return result;
                    }
                    return null;
                };
            }
            var treeAction = Str(hooks, "tree");
            if (treeAction is not null)
            {
                session.SessionTreeHook = ev =>
                {
                    hookLogs.Add(SnapshotTree(ev, sm));
                    if (treeAction == "throw") throw new InvalidOperationException("tree boom");
                    return Task.CompletedTask;
                };
            }

            var action = PiJson.Str(c, "action") ?? "compact";
            var actionArgs = PiJson.Obj(c, "actionArgs");
            string? error = null;
            JsonNode? actionResult = null;
            try
            {
                if (action == "compact")
                {
                    var customInstructions = Str(actionArgs, "customInstructions");
                    var result = await session.CompactAsync(customInstructions);
                    actionResult = new JsonObject
                    {
                        ["summary"] = result.Summary,
                        ["firstKeptEntryIndex"] = EntryIndex(sm, result.FirstKeptEntryId),
                        ["tokensBefore"] = result.TokensBefore,
                        ["estimatedTokensAfter"] = result.EstimatedTokensAfter,
                        ["usage"] = result.Usage?.DeepClone(),
                        ["details"] = result.Details?.DeepClone(),
                    };
                }
                else if (action == "autoCompact")
                {
                    var reason = Str(actionArgs, "reason") ?? "threshold";
                    var willRetry = PiJson.Bool(actionArgs, "willRetry") == true;
                    actionResult = new JsonObject { ["returned"] = await session.RunAutoCompactionAsync(reason, willRetry) };
                }
                else if (action == "navigate")
                {
                    var targetIndex = (int)(PiJson.Long(actionArgs, "targetEntryIndex") ?? 0);
                    var entries = sm.Entries;
                    if (targetIndex < 0 || targetIndex >= entries.Count)
                        throw new InvalidOperationException("target entry index out of range");
                    var targetId = PiJson.Str(entries[targetIndex], "id")!;
                    var options = await session.NavigateTreeAsync(
                        targetId,
                        PiJson.Bool(actionArgs, "summarize") == true,
                        Str(actionArgs, "customInstructions"),
                        PiJson.Bool(actionArgs, "replaceInstructions") == true,
                        Str(actionArgs, "label"));
                    var summaryEntry = options.SummaryEntry;
                    actionResult = new JsonObject
                    {
                        ["editorText"] = options.EditorText,
                        ["cancelled"] = options.Cancelled,
                        ["aborted"] = options.Aborted,
                        ["summaryEntry"] = summaryEntry is null ? null : new JsonObject
                        {
                            ["type"] = PiJson.Str(summaryEntry, "type"),
                            ["summary"] = PiJson.Str(summaryEntry, "summary"),
                            ["fromHook"] = PiJson.Bool(summaryEntry, "fromHook"),
                            ["details"] = summaryEntry["details"]?.DeepClone(),
                            ["usage"] = summaryEntry["usage"]?.DeepClone(),
                            ["parentIndex"] = EntryIndex(sm, PiJson.Str(summaryEntry, "parentId")),
                            ["fromIdIndex"] = EntryIndex(sm, PiJson.Str(summaryEntry, "fromId")),
                        },
                    };
                }
                else throw new InvalidOperationException($"unknown action: {action}");
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            var output = new JsonObject
            {
                ["hookLogs"] = hookLogs,
                ["events"] = SnapshotEvents(events)["events"]!.DeepClone(),
                ["result"] = actionResult,
                ["error"] = error,
                ["summaryRequests"] = new JsonArray(summaryRequests.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
                ["entries"] = SnapshotEntries(sm)["entries"]!.DeepClone(),
                ["stats"] = new JsonObject
                {
                    ["tokens"] = session.GetSessionStats()["tokens"]?.DeepClone(),
                    ["cost"] = session.GetSessionStats()["cost"]?.DeepClone(),
                },
            };
            results.Add(new JsonObject { ["name"] = caseName, ["output"] = output });
        }
        return new JsonObject { ["cases"] = results };
    }
}

sealed class ProbeCompactionLlmClient : ILlmClient
{
    public required List<JsonObject> Responses { get; init; }
    public required List<string> SummaryRequests { get; init; }
    private int _index;

    private static string ContentText(JsonNode? content)
    {
        if (content is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        if (content is not JsonArray arr) return "";
        return string.Join("\n", arr.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));
    }

    public async IAsyncEnumerable<ProviderEvent> StreamAsync(
        ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        var lastUser = agentMessages.LastOrDefault(m => PiJson.Str(m, "role") == "user");
        SummaryRequests.Add(lastUser is null ? "" : ContentText(lastUser["content"]));
        var spec = _index < Responses.Count ? Responses[_index++] : new JsonObject { ["text"] = "default summary" };
        var kind = PiJson.Str(spec, "kind") ?? "message";
        var message = Transcript.CreateAssistantMessage(model, kind == "error" ? "error" : "stop");
        if (PiJson.Str(spec, "text") is { Length: > 0 } text)
            message["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        if (kind == "error") message["errorMessage"] = PiJson.Str(spec, "errorMessage") ?? "error";
        static string MessageToText(JsonObject m)
        {
            var role = PiJson.Str(m, "role") ?? "";
            var text = ContentText(m["content"]);
            return $"{role}:{text}";
        }
        var promptParts = agentMessages.Select(MessageToText).ToList();
        var promptLength = promptParts.Count > 0 ? (promptParts.Count - 1) * 2 + promptParts.Sum(x => x.Length) : 0;
        var promptTokens = (promptLength + 3) / 4;
        var outputText = ContentText(message["content"]);
        var outputTokens = (outputText.Length + 3) / 4;
        message["usage"] = new JsonObject
        {
            ["input"] = promptTokens,
            ["output"] = outputTokens,
            ["cacheRead"] = 0,
            ["cacheWrite"] = 0,
            ["totalTokens"] = promptTokens + outputTokens,
            ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0 },
        };
        if (kind == "error")
        {
            yield return new ProviderEvent
            {
                Type = "error",
                EventData = new JsonObject { ["type"] = "error", ["reason"] = "error" },
                Partial = (JsonObject)message.DeepClone(),
                Final = message,
            };
            yield break;
        }
        yield return new ProviderEvent
        {
            Type = "done",
            EventData = new JsonObject { ["type"] = "done", ["reason"] = "stop", ["message"] = message.DeepClone() },
            Partial = (JsonObject)message.DeepClone(),
            Final = message,
        };
    }
}
