using System.Text.Json.Nodes;
using PiSharp.Core.Json;

namespace PiSharp.Core.Session;

public sealed partial class AgentSession
{
    private CancellationTokenSource? _manualCompactionCts;
    private CancellationTokenSource? _autoCompactionCts;
    private CancellationTokenSource? _branchSummaryCts;

    /// <summary>Invoked before manual or automatic context compaction. Returning {cancel:true} aborts
    /// compaction; returning {compaction:{...}} supplies the compaction content.</summary>
    public Func<JsonObject, CancellationToken, Task<JsonObject?>>? SessionBeforeCompactHook { get; set; }
    /// <summary>Invoked after a compaction entry has been persisted.</summary>
    public Func<JsonObject, Task>? SessionCompactHook { get; set; }
    /// <summary>Invoked after compaction fails, is aborted, or is cancelled by a hook.</summary>
    public Func<JsonObject, Task>? SessionCompactFailedHook { get; set; }
    /// <summary>Invoked before tree navigation. May cancel, supply a branch summary, or override
    /// custom instructions / replaceInstructions / label.</summary>
    public Func<JsonObject, CancellationToken, Task<JsonObject?>>? SessionBeforeTreeHook { get; set; }
    /// <summary>Invoked after tree navigation installs the selected branch.</summary>
    public Func<JsonObject, Task>? SessionTreeHook { get; set; }

    /// <summary>Cancel in-progress manual or automatic compaction.</summary>
    public void AbortCompaction()
    {
        try { _manualCompactionCts?.Cancel(); } catch { }
        try { _autoCompactionCts?.Cancel(); } catch { }
    }

    /// <summary>Cancel in-progress branch summarization.</summary>
    public void AbortBranchSummary()
    {
        try { _branchSummaryCts?.Cancel(); } catch { }
    }

    internal static JsonObject CompactionPreparationJson(CompactionPreparation preparation)
    {
        var o = new JsonObject
        {
            ["firstKeptEntryId"] = preparation.FirstKeptEntryId,
            ["messagesToSummarize"] = new JsonArray(preparation.MessagesToSummarize.Select(m => (JsonNode?)m.DeepClone()).ToArray()),
            ["turnPrefixMessages"] = new JsonArray(preparation.TurnPrefixMessages.Select(m => (JsonNode?)m.DeepClone()).ToArray()),
            ["isSplitTurn"] = preparation.IsSplitTurn,
            ["tokensBefore"] = preparation.TokensBefore,
        };
        if (preparation.PreviousSummary is not null) o["previousSummary"] = preparation.PreviousSummary;
        o["fileOps"] = new JsonObject
        {
            ["read"] = new JsonArray(preparation.FileOps.Read.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
            ["written"] = new JsonArray(preparation.FileOps.Written.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
            ["edited"] = new JsonArray(preparation.FileOps.Edited.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
        };
        o["settings"] = new JsonObject
        {
            ["enabled"] = preparation.Settings.Enabled,
            ["reserveTokens"] = preparation.Settings.ReserveTokens,
            ["keepRecentTokens"] = preparation.Settings.KeepRecentTokens,
        };
        return o;
    }

    private async Task<JsonObject?> InvokeBeforeCompactAsync(
        CompactionPreparation preparation, List<JsonObject> branchEntries, string? customInstructions,
        string reason, bool willRetry, CancellationToken ct)
    {
        if (SessionBeforeCompactHook is null) return null;
        var ev = new JsonObject
        {
            ["type"] = "session_before_compact",
            ["preparation"] = CompactionPreparationJson(preparation),
            ["branchEntries"] = new JsonArray(branchEntries.Select(e => (JsonNode?)e.DeepClone()).ToArray()),
            ["reason"] = reason,
            ["willRetry"] = willRetry,
        };
        if (customInstructions is not null) ev["customInstructions"] = customInstructions;
        try { return await SessionBeforeCompactHook(ev, ct); }
        catch { return null; }
    }

    private static bool HookRequestsCancel(JsonObject? result) =>
        result is not null && result["cancel"] is JsonValue cv && cv.TryGetValue<bool>(out var cancel) && cancel;

    private static CompactionResult? HookCompactionResult(JsonObject? result)
    {
        if (result?["compaction"] is not JsonObject compaction) return null;
        var tokensBefore = PiJson.Double(compaction, "tokensBefore") ?? PiJson.Double(compaction, "tokensBefore") ?? 0;
        return new CompactionResult
        {
            Summary = PiJson.Str(compaction, "summary") ?? "",
            FirstKeptEntryId = PiJson.Str(compaction, "firstKeptEntryId") ?? "",
            TokensBefore = (long)tokensBefore,
            Usage = compaction["usage"] is JsonObject usage ? (JsonObject)usage.DeepClone() : null,
            Details = compaction["details"]?.DeepClone(),
        };
    }

    private async Task EmitCompactAsync(JsonObject compactionEntry, bool fromExtension, string reason, bool willRetry)
    {
        if (SessionCompactHook is null) return;
        var ev = new JsonObject
        {
            ["type"] = "session_compact",
            ["compactionEntry"] = compactionEntry.DeepClone(),
            ["fromExtension"] = fromExtension,
            ["reason"] = reason,
            ["willRetry"] = willRetry,
        };
        try { await SessionCompactHook(ev); } catch { }
    }

    private async Task EmitCompactFailedAsync(string reason, string? errorMessage, bool aborted, bool willRetry, bool fromExtension)
    {
        if (SessionCompactFailedHook is null) return;
        var ev = new JsonObject
        {
            ["type"] = "session_compact_failed",
            ["reason"] = reason,
            ["aborted"] = aborted,
            ["willRetry"] = willRetry,
            ["fromExtension"] = fromExtension,
        };
        if (errorMessage is not null) ev["errorMessage"] = errorMessage;
        try { await SessionCompactFailedHook(ev); } catch { }
    }

    private async Task<JsonObject?> InvokeBeforeTreeAsync(
        string targetId, string? oldLeafId, string? commonAncestorId, List<JsonObject> entriesToSummarize,
        bool summarize, string? customInstructions, bool replaceInstructions, string? label, CancellationToken ct)
    {
        if (SessionBeforeTreeHook is null) return null;
        var preparation = new JsonObject
        {
            ["targetId"] = targetId,
            ["oldLeafId"] = oldLeafId,
            ["commonAncestorId"] = commonAncestorId,
            ["entriesToSummarize"] = new JsonArray(entriesToSummarize.Select(e => (JsonNode?)e.DeepClone()).ToArray()),
            ["userWantsSummary"] = summarize,
        };
        if (customInstructions is not null) preparation["customInstructions"] = customInstructions;
        if (replaceInstructions) preparation["replaceInstructions"] = true;
        if (label is not null) preparation["label"] = label;
        var ev = new JsonObject
        {
            ["type"] = "session_before_tree",
            ["preparation"] = preparation,
        };
        try { return await SessionBeforeTreeHook(ev, ct); }
        catch { return null; }
    }

    private async Task EmitTreeAsync(string? newLeafId, string? oldLeafId, JsonObject? summaryEntry, bool? fromExtension)
    {
        if (SessionTreeHook is null) return;
        var ev = new JsonObject
        {
            ["type"] = "session_tree",
            ["newLeafId"] = newLeafId,
            ["oldLeafId"] = oldLeafId,
        };
        if (summaryEntry is not null) ev["summaryEntry"] = summaryEntry.DeepClone();
        if (fromExtension is not null) ev["fromExtension"] = fromExtension.Value;
        try { await SessionTreeHook(ev); } catch { }
    }
}
