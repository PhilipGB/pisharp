using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;
using PiSharp.Core.Providers;

namespace PiSharp.Core.Session;

public sealed class BranchSummaryResult
{
    public string? Summary { get; init; }
    public JsonObject? Usage { get; init; }
    public List<string>? ReadFiles { get; init; }
    public List<string>? ModifiedFiles { get; init; }
    public bool Aborted { get; init; }
    public string? Error { get; init; }
}

public sealed class BranchPreparation
{
    public required List<JsonObject> Messages { get; init; }
    public required FileOperations FileOps { get; init; }
    public required long TotalTokens { get; init; }
}

public sealed class CollectEntriesResult
{
    public required List<JsonObject> Entries { get; init; }
    public required string? CommonAncestorId { get; init; }
}

public delegate IAsyncEnumerable<ProviderEvent> BranchSummaryStreamFn(
    ModelInfo model, List<JsonObject> context, LlmRequestOptions options, CancellationToken ct);

public sealed class GenerateBranchSummaryOptions
{
    public required ModelInfo Model { get; init; }
    public string? ApiKey { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    public IReadOnlyDictionary<string, string>? Env { get; init; }
    public string? ThinkingLevel { get; init; }
    public string? CustomInstructions { get; init; }
    public bool ReplaceInstructions { get; init; }
    public int ReserveTokens { get; init; } = 16384;
    public BranchSummaryStreamFn? StreamFn { get; init; }
    public CompactionRetryPolicy? RetryPolicy { get; init; }
    public Action<JsonObject>? Emit { get; init; }
}

public static class BranchSummarization
{
    public const string BranchSummaryPreamble =
        "The user explored a different conversation branch before returning here.\nSummary of that exploration:\n\n";

    public const string BranchSummaryPrompt =
        "Create a structured summary of this conversation branch for context when returning later.\n\n" +
        "Use this EXACT format:\n\n" +
        "## Goal\n[What was the user trying to accomplish in this branch?]\n\n" +
        "## Constraints & Preferences\n- [Any constraints, preferences, or requirements mentioned]\n- [Or \"(none)\" if none were mentioned]\n\n" +
        "## Progress\n### Done\n- [x] [Completed tasks/changes]\n\n### In Progress\n- [ ] [Work that was started but not finished]\n\n### Blocked\n- [Issues preventing progress, if any]\n\n" +
        "## Key Decisions\n- **[Decision]**: [Brief rationale]\n\n## Next Steps\n1. [What should happen next to continue this work]\n\n" +
        "Keep each section concise. Preserve exact file paths, function names, and error messages.";

    public static CollectEntriesResult CollectEntriesForBranchSummary(SessionManager session, string? oldLeafId, string? newLeafId)
    {
        if (string.IsNullOrEmpty(oldLeafId))
            return new CollectEntriesResult { Entries = [], CommonAncestorId = null };
        var oldPath = new HashSet<string>(StringComparer.Ordinal);
        var cursor = session.GetEntry(oldLeafId);
        var guard = 0;
        while (cursor is not null && guard++ < 100000)
        {
            if (PiJson.Str(cursor, "id") is { } cid) oldPath.Add(cid);
            var parent = PiJson.Str(cursor, "parentId");
            cursor = parent is null ? null : session.GetEntry(parent);
        }
        string? commonAncestorId = null;
        if (newLeafId is not null)
        {
            var ncur = session.GetEntry(newLeafId);
            var nguard = 0;
            while (ncur is not null && nguard++ < 100000)
            {
                var id = PiJson.Str(ncur, "id");
                if (id is not null && oldPath.Contains(id))
                {
                    commonAncestorId = id;
                    break;
                }
                var parent = PiJson.Str(ncur, "parentId");
                ncur = parent is null ? null : session.GetEntry(parent);
            }
        }
        var entries = new List<JsonObject>();
        var currentId = oldLeafId;
        while (!string.IsNullOrEmpty(currentId) && currentId != commonAncestorId)
        {
            var entry = session.GetEntry(currentId);
            if (entry is null) break;
            entries.Add(entry);
            currentId = PiJson.Str(entry, "parentId");
        }
        entries.Reverse();
        return new CollectEntriesResult { Entries = entries, CommonAncestorId = commonAncestorId };
    }

    private static long TimestampToMs(string? iso)
    {
        if (iso is null) return 0;
        return DateTimeOffset.TryParse(iso, out var dto) ? dto.ToUnixTimeMilliseconds() : 0;
    }

    private static JsonObject? GetMessageFromEntry(JsonObject entry, JsonObject? edit)
    {
        var type = PiJson.Str(entry, "type");
        JsonObject? message = null;
        if (type == "message")
        {
            var source = PiJson.Obj(entry, "message");
            if (source is null) return null;
            if (PiJson.Str(source, "role") == "toolResult") return null;
            message = (JsonObject)source.DeepClone();
        }
        else if (type == "custom_message")
        {
            message = new JsonObject
            {
                ["role"] = "custom",
                ["customType"] = PiJson.Str(entry, "customType") ?? "",
                ["content"] = entry.TryGetPropertyValue("content", out var content) && content is not null ? content.DeepClone() : new JsonArray(),
                ["display"] = PiJson.Bool(entry, "display") ?? false,
                ["timestamp"] = TimestampToMs(PiJson.Str(entry, "timestamp")),
            };
            if (entry.TryGetPropertyValue("details", out var details) && details is not null) message["details"] = details.DeepClone();
        }
        else if (type == "branch_summary")
        {
            return new JsonObject
            {
                ["role"] = "branchSummary",
                ["summary"] = PiJson.Str(entry, "summary") ?? "",
                ["fromId"] = PiJson.Str(entry, "fromId"),
                ["timestamp"] = TimestampToMs(PiJson.Str(entry, "timestamp")),
            };
        }
        else if (type == "compaction")
        {
            return new JsonObject
            {
                ["role"] = "compactionSummary",
                ["summary"] = PiJson.Str(entry, "summary") ?? "",
                ["tokensBefore"] = PiJson.Long(entry, "tokensBefore") ?? 0,
                ["timestamp"] = TimestampToMs(PiJson.Str(entry, "timestamp")),
            };
        }
        else return null;
        if (message is null) return null;
        if (edit is not null)
        {
            if (!edit.TryGetPropertyValue("replacement", out var replacement) || replacement is null) return null;
            var replacementContent = PiJson.Obj(edit, "replacement") is { } ro && ro.TryGetPropertyValue("content", out var rc) ? rc : null;
            var role = PiJson.Str(message, "role");
            if ((role is "assistant" or "toolResult") && replacementContent is JsonValue rv && rv.TryGetValue<string>(out var text))
                message["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
            else
                message["content"] = replacementContent?.DeepClone();
        }
        return message;
    }

    public static BranchPreparation PrepareBranchEntries(List<JsonObject> entries, long tokenBudget = 0)
    {
        var messages = new List<JsonObject>();
        var fileOps = Compaction.CreateFileOps();
        long totalTokens = 0;
        foreach (var entry in entries)
        {
            if (PiJson.Str(entry, "type") != "branch_summary" || PiJson.Bool(entry, "fromHook") == true) continue;
            if (PiJson.Obj(entry, "details") is not { } details) continue;
            if (details["readFiles"] is JsonArray read)
                foreach (var f in read) if (f is JsonValue fv && fv.TryGetValue<string>(out var s)) fileOps.Read.Add(s);
            if (details["modifiedFiles"] is JsonArray modified)
                foreach (var f in modified) if (f is JsonValue fv && fv.TryGetValue<string>(out var s)) fileOps.Edited.Add(s);
        }
        var edits = new Dictionary<string, JsonObject>();
        foreach (var entry in entries)
        {
            if (PiJson.Str(entry, "type") == "context_edit" && PiJson.Str(entry, "targetId") is { } target)
                edits[target] = entry;
        }
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            var entryId = PiJson.Str(entry, "id");
            var message = GetMessageFromEntry(entry, entryId is not null ? edits.GetValueOrDefault(entryId) : null);
            if (message is null) continue;
            Compaction.ExtractFileOpsFromMessage(message, fileOps);
            var tokens = Compaction.EstimateTokens(message);
            if (tokenBudget > 0 && totalTokens + tokens > tokenBudget)
            {
                var entryType = PiJson.Str(entry, "type");
                if (entryType is "compaction" or "branch_summary")
                {
                    if (totalTokens < tokenBudget * 0.9)
                    {
                        messages.Insert(0, message);
                        totalTokens += tokens;
                    }
                }
                break;
            }
            messages.Insert(0, message);
            totalTokens += tokens;
        }
        return new BranchPreparation { Messages = messages, FileOps = fileOps, TotalTokens = totalTokens };
    }

    private static async Task<JsonObject> CompleteOnceAsync(
        GenerateBranchSummaryOptions options, List<JsonObject> context, LlmRequestOptions requestOptions, CancellationToken ct)
    {
        JsonObject? final = null;
        if (options.StreamFn is not null)
        {
            await foreach (var ev in options.StreamFn(options.Model, context, requestOptions, ct))
            {
                if (ev.Type is "done" or "error") final = ev.Final;
            }
        }
        else
        {
            var client = LlmClients.ForApi(options.Model.Api);
            await foreach (var ev in client.StreamAsync(options.Model, context, requestOptions, ct))
            {
                if (ev.Type is "done" or "error") final = ev.Final;
            }
        }
        if (final is null)
            return new JsonObject { ["role"] = "assistant", ["content"] = new JsonArray(), ["stopReason"] = "error", ["errorMessage"] = "Branch summarization failed: no response" };
        return final;
    }

    private static async Task<JsonObject> CompleteBranchAsync(
        GenerateBranchSummaryOptions options, List<JsonObject> context, LlmRequestOptions requestOptions, CancellationToken ct)
    {
        var policy = options.RetryPolicy;
        var maxAttempts = policy?.Enabled == true ? policy.MaxRetries : 0;
        var attempt = 0;
        var hadRetry = false;
        void EmitFinished()
        {
            if (!hadRetry) return;
            options.Emit?.Invoke(new JsonObject { ["type"] = "summarization_retry_finished" });
            hadRetry = false;
        }
        while (true)
        {
            JsonObject response;
            try { response = await CompleteOnceAsync(options, context, requestOptions, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                response = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = new JsonArray(),
                    ["stopReason"] = "error",
                    ["errorMessage"] = ex.Message,
                };
            }
            var stop = PiJson.Str(response, "stopReason");
            if (stop == "aborted")
            {
                EmitFinished();
                return response;
            }
            if (stop != "error")
            {
                EmitFinished();
                return response;
            }
            var errorMessage = PiJson.Str(response, "errorMessage") ?? "";
            if (attempt >= maxAttempts || !AgentSession.IsRetryableErrorMessage(errorMessage))
            {
                EmitFinished();
                return response;
            }
            attempt++;
            hadRetry = true;
            var delay = Math.Min((long)policy!.BaseDelayMs * (long)Math.Pow(2, attempt - 1), 60000);
            options.Emit?.Invoke(new JsonObject
            {
                ["type"] = "summarization_retry_scheduled",
                ["attempt"] = attempt,
                ["maxAttempts"] = maxAttempts,
                ["delayMs"] = delay,
                ["errorMessage"] = errorMessage.Length > 0 ? errorMessage : "Unknown error",
            });
            try { await Task.Delay((int)delay, ct); }
            catch (OperationCanceledException)
            {
                EmitFinished();
                var aborted = (JsonObject)response.DeepClone();
                aborted.Remove("errorMessage");
                aborted["stopReason"] = "aborted";
                return aborted;
            }
            options.Emit?.Invoke(new JsonObject
            {
                ["type"] = "summarization_retry_attempt_start",
                ["source"] = "branchSummary",
            });
        }
    }

    public static async Task<BranchSummaryResult> GenerateBranchSummaryAsync(
        List<JsonObject> entries, GenerateBranchSummaryOptions options, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return new BranchSummaryResult { Aborted = true };
        var contextWindow = options.Model.ContextWindow > 0 ? options.Model.ContextWindow : 128000;
        var tokenBudget = contextWindow - options.ReserveTokens;
        var preparation = PrepareBranchEntries(entries, tokenBudget);
        if (preparation.Messages.Count == 0)
            return new BranchSummaryResult { Summary = "No content to summarize" };
        var llmMessages = Transcript.ConvertToLlm(preparation.Messages);
        var conversationText = Compaction.SerializeConversation(llmMessages);
        string instructions;
        if (options.ReplaceInstructions && !string.IsNullOrEmpty(options.CustomInstructions))
            instructions = options.CustomInstructions;
        else if (!string.IsNullOrEmpty(options.CustomInstructions))
            instructions = $"{BranchSummaryPrompt}\n\nAdditional focus: {options.CustomInstructions}";
        else
            instructions = BranchSummaryPrompt;
        var promptText = $"<conversation>\n{conversationText}\n</conversation>\n\n{instructions}";
        var context = Compaction.BuildSummarizationContext(promptText);
        var reasoning = options.Model.Reasoning && !string.IsNullOrEmpty(options.ThinkingLevel) && options.ThinkingLevel != "off"
            ? options.ThinkingLevel
            : null;
        var requestOptions = new LlmRequestOptions
        {
            ApiKey = options.ApiKey,
            Headers = options.Headers,
            Env = options.Env,
            SessionId = PiJson.UuidV7(),
            CacheRetention = "none",
            Reasoning = reasoning,
            ThinkingEnabled = reasoning is not null,
        };
        var response = await CompleteBranchAsync(options, context, requestOptions, ct);
        if (PiJson.Str(response, "stopReason") == "aborted")
            return new BranchSummaryResult { Aborted = true };
        var failure = Compaction.GetSummarizationFailure(response, "Branch summarization");
        if (failure.Length > 0) return new BranchSummaryResult { Error = failure };
        if (response["content"] is JsonArray blocks && blocks.OfType<JsonObject>().Any(b => PiJson.Str(b, "type") == "toolCall"))
            return new BranchSummaryResult { Error = "Branch summarization attempted to call a tool" };
        var summaryText = Transcript.ContentText(response["content"]);
        var summary = BranchSummaryPreamble + summaryText;
        var (readFiles, modifiedFiles) = Compaction.ComputeFileLists(preparation.FileOps);
        summary += Compaction.FormatFileOperations(readFiles, modifiedFiles);
        return new BranchSummaryResult
        {
            Summary = summary,
            Usage = PiJson.Obj(response, "usage")?.DeepClone() as JsonObject ?? Transcript.CreateEmptyUsage(),
            ReadFiles = readFiles,
            ModifiedFiles = modifiedFiles,
        };
    }
}
