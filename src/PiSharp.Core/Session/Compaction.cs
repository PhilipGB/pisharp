using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;
using PiSharp.Core.Providers;
using PiSharp.Core.Util;

namespace PiSharp.Core.Session;

public sealed class CompactionSettings
{
    public bool Enabled { get; init; } = true;
    public int ReserveTokens { get; init; } = 16384;
    public int KeepRecentTokens { get; init; } = 20000;
}

public sealed class CompactionRetryPolicy
{
    public bool Enabled { get; init; }
    public int MaxRetries { get; init; }
    public int BaseDelayMs { get; init; }
}

public sealed class CompactionPreparation
{
    public required string FirstKeptEntryId { get; init; }
    public required List<JsonObject> MessagesToSummarize { get; init; }
    public required List<JsonObject> TurnPrefixMessages { get; init; }
    public bool IsSplitTurn { get; init; }
    public int TokensBefore { get; init; }
    public string? PreviousSummary { get; init; }
    public required FileOperations FileOps { get; init; }
    public required CompactionSettings Settings { get; init; }
}

public sealed class FileOperations
{
    public HashSet<string> Read { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Written { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Edited { get; } = new(StringComparer.Ordinal);
}

public sealed class CompactionResult
{
    public required string Summary { get; init; }
    public required string FirstKeptEntryId { get; init; }
    public long TokensBefore { get; init; }
    public long? EstimatedTokensAfter { get; init; }
    public JsonObject? Usage { get; init; }
    public JsonObject? Details { get; init; }

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["summary"] = Summary,
            ["firstKeptEntryId"] = FirstKeptEntryId,
            ["tokensBefore"] = TokensBefore,
        };
        if (EstimatedTokensAfter is not null) o["estimatedTokensAfter"] = EstimatedTokensAfter.Value;
        if (Usage is not null) o["usage"] = Usage.DeepClone();
        if (Details is not null) o["details"] = Details.DeepClone();
        return o;
    }
}

public sealed class ContextUsageEstimate
{
    public long Tokens { get; init; }
    public long UsageTokens { get; init; }
    public long TrailingTokens { get; init; }
    public int? LastUsageIndex { get; init; }
}

public static class Compaction
{
    public const string SummarizationSystemPrompt = "You are a context summarization assistant. Your task is to read a conversation between a user and an AI assistant, then produce a structured summary following the exact format specified.\n\nDo NOT continue the conversation. Do NOT respond to any questions in the conversation. ONLY output the structured summary.";

    private const string SummarizationPrompt = "The messages above are a conversation to summarize. Create a structured context checkpoint summary that another LLM will use to continue the work.\n\nUse this EXACT format:\n\n## Goal\n[What is the user trying to accomplish? Can be multiple items if the session covers different tasks.]\n\n## Constraints & Preferences\n- [Any constraints, preferences, or requirements mentioned by user]\n- [Or \"(none)\" if none were mentioned]\n\n## Progress\n### Done\n- [x] [Completed tasks/changes]\n\n### In Progress\n- [ ] [Current work]\n\n### Blocked\n- [Issues preventing progress, if any]\n\n## Key Decisions\n- **[Decision]**: [Brief rationale]\n\n## Next Steps\n1. [Ordered list of what should happen next]\n\n## Critical Context\n- [Any data, examples, or references needed to continue]\n- [Or \"(none)\" if not applicable]\n\nKeep each section concise. Preserve exact file paths, function names, and error messages.";

    private const string UpdateSummarizationInstructions = "Update the existing structured summary with new information. RULES:\n- PRESERVE all existing information from the previous summary\n- ADD new progress, decisions, and context from the new messages\n- UPDATE the Progress section: move items from \"In Progress\" to \"Done\" when completed\n- UPDATE \"Next Steps\" based on what was accomplished\n- PRESERVE exact file paths, function names, and error messages\n- If something is no longer relevant, you may remove it\n\nUse this EXACT format:\n\n## Goal\n[Preserve existing goals, add new ones if the task expanded]\n\n## Constraints & Preferences\n- [Preserve existing, add new ones discovered]\n\n## Progress\n### Done\n- [x] [Include previously done items AND newly completed items]\n\n### In Progress\n- [ ] [Current work - update based on progress]\n\n### Blocked\n- [Current blockers - remove if resolved]\n\n## Key Decisions\n- **[Decision]**: [Brief rationale] (preserve all previous, add new)\n\n## Next Steps\n1. [Update based on current state]\n\n## Critical Context\n- [Preserve important context, add new if needed]\n\nKeep each section concise. Preserve exact file paths, function names, and error messages.";

    private const string UpdateSummarizationPrompt = "The messages above are NEW conversation messages to incorporate into the existing summary provided in <previous-summary> tags.\n\n" + UpdateSummarizationInstructions;

    private const string TurnPrefixSummarizationPrompt = "The messages above are earlier context from an ongoing conversation. Later messages are stored separately and do not need to be reconstructed.\n\nCreate a concise checkpoint of the user's request and the progress shown above. This checkpoint will be placed before the later messages so the conversation can continue with the necessary context.\n\n## Original Request\n[What did the user ask for?]\n\n## Progress So Far\n- [Key decisions and work completed in these messages]\n\n## Context Needed to Continue\n- [Information from these messages needed to understand the later work]\n\nOnly summarize information explicitly present above. Do not infer or recreate later messages.";

    public static long CalculateContextTokens(JsonObject usage)
    {
        var total = PiJson.Long(usage, "totalTokens") ?? 0;
        if (total != 0) return total;
        return (PiJson.Long(usage, "input") ?? 0) + (PiJson.Long(usage, "output") ?? 0) +
               (PiJson.Long(usage, "cacheRead") ?? 0) + (PiJson.Long(usage, "cacheWrite") ?? 0);
    }

    private static JsonObject? GetAssistantUsage(JsonObject message)
    {
        if (PiJson.Str(message, "role") != "assistant") return null;
        var stop = PiJson.Str(message, "stopReason");
        if (stop is "aborted" or "error") return null;
        var usage = PiJson.Obj(message, "usage");
        if (usage is null || CalculateContextTokens(usage) <= 0) return null;
        return usage;
    }

    public static JsonObject? GetLastAssistantUsage(IEnumerable<JsonObject> entries)
    {
        foreach (var entry in entries.Reverse())
        {
            if (PiJson.Str(entry, "type") != "message") continue;
            var msg = PiJson.Obj(entry, "message");
            if (msg is null) continue;
            var usage = GetAssistantUsage(msg);
            if (usage is not null) return usage;
        }
        return null;
    }

    public static ContextUsageEstimate EstimateContextTokens(IReadOnlyList<JsonObject> messages)
    {
        var usageIndex = -1;
        JsonObject? usage = null;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var u = GetAssistantUsage(messages[i]);
            if (u is not null) { usage = u; usageIndex = i; break; }
        }
        if (usage is null)
        {
            long estimated = 0;
            foreach (var message in messages) estimated += EstimateTokens(message);
            return new ContextUsageEstimate { Tokens = estimated, UsageTokens = 0, TrailingTokens = estimated, LastUsageIndex = null };
        }
        var usageTokens = CalculateContextTokens(usage);
        long trailing = 0;
        for (var i = usageIndex + 1; i < messages.Count; i++) trailing += EstimateTokens(messages[i]);
        return new ContextUsageEstimate { Tokens = usageTokens + trailing, UsageTokens = usageTokens, TrailingTokens = trailing, LastUsageIndex = usageIndex };
    }

    public static ContextUsageEstimate EstimateProjectedContextTokens(SessionProjection projection, IReadOnlyList<JsonObject> branchEntries)
    {
        var estimate = EstimateContextTokens(projection.Messages);
        if (estimate.LastUsageIndex is not null)
        {
            var projectedMessageIndex = 0;
            string? usageEntryId = null;
            foreach (var entry in projection.Entries)
            {
                var nextMessageIndex = projectedMessageIndex + entry.Messages.Count;
                if (estimate.LastUsageIndex < nextMessageIndex)
                {
                    usageEntryId = PiJson.Str(entry.SourceEntry, "id");
                    break;
                }
                projectedMessageIndex = nextMessageIndex;
            }
            var usageEntryIndex = -1;
            if (usageEntryId is not null)
                for (var i = 0; i < branchEntries.Count; i++)
                    if (PiJson.Str(branchEntries[i], "id") == usageEntryId) { usageEntryIndex = i; break; }
            var latestInvalidatingEntryIndex = -1;
            for (var i = branchEntries.Count - 1; i >= 0; i--)
            {
                var type = PiJson.Str(branchEntries[i], "type");
                if (type is "context_edit" or "compaction") { latestInvalidatingEntryIndex = i; break; }
            }
            if (usageEntryIndex > latestInvalidatingEntryIndex) return estimate;
        }
        var currentSystem = Transcript.GetCurrentSystemMessage(projection.Messages);
        long tokens = currentSystem is null ? 0 : EstimateTokens(currentSystem);
        foreach (var message in projection.Messages)
            if (PiJson.Str(message, "role") != "system") tokens += EstimateTokens(message);
        return new ContextUsageEstimate { Tokens = tokens, UsageTokens = 0, TrailingTokens = tokens, LastUsageIndex = null };
    }

    public static bool ShouldCompact(long contextTokens, int contextWindow, CompactionSettings settings)
    {
        if (!settings.Enabled) return false;
        return contextTokens > contextWindow - settings.ReserveTokens;
    }

    private static int EstimateTextAndImageContentChars(JsonNode? content)
    {
        if (content is JsonValue cv && cv.TryGetValue<string>(out var s)) return s.Length;
        if (content is JsonArray arr)
        {
            var chars = 0;
            foreach (var block in arr.OfType<JsonObject>())
            {
                var type = PiJson.Str(block, "type");
                if (type == "text" && PiJson.Str(block, "text") is { } text) chars += text.Length;
                else if (type == "image") chars += 4800;
            }
            return chars;
        }
        return 0;
    }

    public static long EstimateTokens(JsonObject message)
    {
        long chars = 0;
        var role = PiJson.Str(message, "role");
        switch (role)
        {
            case "system":
                chars = EstimateTextAndImageContentChars(message["content"]);
                if (message["sections"] is JsonObject sections)
                    foreach (var (_, section) in sections)
                        if (section is JsonValue sv && sv.TryGetValue<string>(out var s)) chars += s.Length;
                if (message["toolsAdded"] is not null) chars += PiJson.Stringify(message["toolsAdded"]).Length;
                return (long)Math.Ceiling(chars / 4.0);
            case "user":
                chars = EstimateTextAndImageContentChars(message["content"]);
                return (long)Math.Ceiling(chars / 4.0);
            case "assistant":
                if (message["content"] is JsonArray ac)
                    foreach (var block in ac.OfType<JsonObject>())
                    {
                        var type = PiJson.Str(block, "type");
                        if (type == "text") chars += (PiJson.Str(block, "text") ?? "").Length;
                        else if (type == "thinking") chars += (PiJson.Str(block, "thinking") ?? "").Length;
                        else if (type == "toolCall") chars += (PiJson.Str(block, "name") ?? "").Length + PiJson.Stringify(block["arguments"]).Length;
                    }
                return (long)Math.Ceiling(chars / 4.0);
            case "custom":
            case "toolResult":
                chars = EstimateTextAndImageContentChars(message["content"]);
                return (long)Math.Ceiling(chars / 4.0);
            case "bashExecution":
                if (PiJson.Bool(message, "excludeFromContext") == true) return 0;
                chars = (PiJson.Str(message, "command") ?? "").Length + (PiJson.Str(message, "output") ?? "").Length;
                return (long)Math.Ceiling(chars / 4.0);
            case "branchSummary":
            case "compactionSummary":
                chars = (PiJson.Str(message, "summary") ?? "").Length;
                return (long)Math.Ceiling(chars / 4.0);
        }
        return 0;
    }

    public static long EstimateMessagesTokens(IEnumerable<JsonObject> messages)
    {
        long tokens = 0;
        foreach (var message in messages) tokens += EstimateTokens(message);
        return tokens;
    }

    private static bool IsCutPointMessage(JsonObject message) => PiJson.Str(message, "role") switch
    {
        "user" or "assistant" or "bashExecution" or "custom" or "branchSummary" or "compactionSummary" => true,
        _ => false,
    };

    private static bool IsTurnStartMessage(JsonObject message) => PiJson.Str(message, "role") switch
    {
        "user" or "bashExecution" or "custom" or "branchSummary" or "compactionSummary" => true,
        _ => false,
    };

    private static bool IsTurnStartEntry(JsonObject entry)
    {
        if (PiJson.Str(entry, "type") == "compaction") return false;
        return SessionManager.EntryToContextMessages(entry).Any(IsTurnStartMessage);
    }

    private static bool IsProjectedTurnStart(ProjectedSessionEntry entry) =>
        PiJson.Str(entry.SourceEntry, "type") != "compaction" && entry.Messages.Any(IsTurnStartMessage);

    private static int FindProjectedTurnStartIndex(List<ProjectedSessionEntry> entries, int entryIndex, int startIndex)
    {
        for (var i = entryIndex; i >= startIndex; i--)
            if (IsProjectedTurnStart(entries[i])) return i;
        return -1;
    }

    private sealed record CutPointResult(int FirstKeptEntryIndex, int TurnStartIndex, bool IsSplitTurn);

    private static CutPointResult FindProjectedCutPoint(List<ProjectedSessionEntry> entries, int startIndex, int endIndex, long keepRecentTokens)
    {
        var cutPoints = new List<int>();
        for (var i = startIndex; i < endIndex; i++)
        {
            var entry = entries[i];
            if (PiJson.Str(entry.SourceEntry, "type") != "compaction" && entry.Messages.Any(IsCutPointMessage)) cutPoints.Add(i);
        }
        if (cutPoints.Count == 0) return new CutPointResult(startIndex, -1, false);
        long accumulatedTokens = 0;
        var exceededBudget = false;
        var cutIndex = cutPoints[0];
        for (var i = endIndex - 1; i >= startIndex; i--)
        {
            var messageTokens = entries[i].Messages.Sum(EstimateTokens);
            if (messageTokens == 0) continue;
            accumulatedTokens += messageTokens;
            if (accumulatedTokens >= keepRecentTokens)
            {
                exceededBudget = true;
                cutIndex = cutPoints.FirstOrDefault(c => c >= i, cutPoints[^1]);
                break;
            }
        }
        var suffix = entries.Skip(cutIndex + 1).Take(endIndex - cutIndex - 1).ToList();
        bool IsIntrinsicallyVisible(ProjectedSessionEntry entry) =>
            PiJson.Str(entry.SourceEntry, "type") != "context_edit" && SessionManager.EntryToContextMessages(entry.SourceEntry).Count > 0;
        bool IsOmitted(ProjectedSessionEntry entry) => IsIntrinsicallyVisible(entry) && entry.Messages.Count == 0;
        var omittedSuffixIds = suffix.Where(IsOmitted).Select(e => PiJson.Str(e.SourceEntry, "id") ?? "").ToHashSet();
        var hasExternalReplacement = suffix.Any(entry =>
            PiJson.Str(entry.SourceEntry, "type") == "context_edit" &&
            entry.SourceEntry.TryGetPropertyValue("replacement", out var rep) && rep is not null &&
            !omittedSuffixIds.Contains(PiJson.Str(entry.SourceEntry, "targetId") ?? ""));
        var isRecoveryOmissionSuffix = exceededBudget && !hasExternalReplacement &&
            suffix.Any(entry => PiJson.Str(entry.SourceEntry, "type") == "message" &&
                PiJson.Str(PiJson.Obj(entry.SourceEntry, "message"), "role") == "assistant" && IsOmitted(entry)) &&
            suffix.All(entry => PiJson.Str(entry.SourceEntry, "type") != "compaction" && (!IsIntrinsicallyVisible(entry) || IsOmitted(entry)));
        if (isRecoveryOmissionSuffix) cutIndex++;
        while (cutIndex > startIndex)
        {
            var previous = entries[cutIndex - 1];
            if (PiJson.Str(previous.SourceEntry, "type") == "compaction" || previous.Messages.Count > 0) break;
            cutIndex--;
        }
        var startsTurn = IsProjectedTurnStart(entries[cutIndex]);
        var turnStartIndex = startsTurn ? -1 : FindProjectedTurnStartIndex(entries, cutIndex, startIndex);
        return new CutPointResult(cutIndex, turnStartIndex, !startsTurn && turnStartIndex != -1);
    }

    internal static FileOperations CreateFileOps() => new();

    internal static void ExtractFileOpsFromMessage(JsonObject message, FileOperations fileOps)
    {
        var role = PiJson.Str(message, "role");
        if (role == "toolResult")
        {
            var nested = PiJson.Obj(message, "nestedCalls");
            if (nested?["calls"] is JsonArray calls)
                foreach (var c in calls.OfType<JsonObject>())
                    AddFileOp(PiJson.Str(c, "name") ?? "", PiJson.Obj(c, "arguments"), fileOps);
            return;
        }
        if (role != "assistant") return;
        if (message["content"] is not JsonArray content) return;
        foreach (var block in content.OfType<JsonObject>())
        {
            if (PiJson.Str(block, "type") != "toolCall") continue;
            AddFileOp(PiJson.Str(block, "name") ?? "", PiJson.Obj(block, "arguments"), fileOps);
        }
    }

    private static void AddFileOp(string toolName, JsonObject? args, FileOperations fileOps)
    {
        var path = PiJson.Str(args, "path");
        if (string.IsNullOrEmpty(path)) return;
        switch (toolName)
        {
            case "read": fileOps.Read.Add(path); break;
            case "write": fileOps.Written.Add(path); break;
            case "edit": fileOps.Edited.Add(path); break;
        }
    }

    public static (List<string> ReadFiles, List<string> ModifiedFiles) ComputeFileLists(FileOperations fileOps)
    {
        var modified = new HashSet<string>(fileOps.Edited, StringComparer.Ordinal);
        modified.UnionWith(fileOps.Written);
        var readOnly = fileOps.Read.Where(f => !modified.Contains(f)).OrderBy(f => f, StringComparer.Ordinal).ToList();
        var modifiedFiles = modified.OrderBy(f => f, StringComparer.Ordinal).ToList();
        return (readOnly, modifiedFiles);
    }

    public static string FormatFileOperations(List<string> readFiles, List<string> modifiedFiles)
    {
        var sections = new List<string>();
        if (readFiles.Count > 0) sections.Add($"<read-files>\n{string.Join("\n", readFiles)}\n</read-files>");
        if (modifiedFiles.Count > 0) sections.Add($"<modified-files>\n{string.Join("\n", modifiedFiles)}\n</modified-files>");
        if (sections.Count == 0) return "";
        return "\n\n" + string.Join("\n\n", sections);
    }

    private static string TruncateForSummary(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        var truncatedChars = text.Length - maxChars;
        var head = Truncate.SliceHead(text, maxChars);
        return $"{head}\n\n[... {truncatedChars} more characters truncated]";
    }

    public static string SerializeConversation(IEnumerable<JsonObject> messages)
    {
        var parts = new List<string>();
        foreach (var msg in messages)
        {
            var role = PiJson.Str(msg, "role");
            if (role == "user")
            {
                var content = Transcript.ContentText(msg["content"], "");
                if (content.Length > 0) parts.Add($"[User]: {content}");
            }
            else if (role == "assistant")
            {
                var toolCalls = new List<string>();
                if (msg["content"] is JsonArray content)
                {
                    foreach (var block in content.OfType<JsonObject>())
                    {
                        if (PiJson.Str(block, "type") != "toolCall") continue;
                        var args = PiJson.Obj(block, "arguments") ?? new JsonObject();
                        var argsStr = string.Join(", ", args.Select(kv => $"{kv.Key}={PiJson.Stringify(kv.Value)}"));
                        toolCalls.Add($"{PiJson.Str(block, "name") ?? ""}({argsStr})");
                    }
                    if (content.OfType<JsonObject>().Any(b => PiJson.Str(b, "type") == "text"))
                        parts.Add($"[Assistant]: {Transcript.ContentText(msg["content"])}");
                }
                if (toolCalls.Count > 0) parts.Add($"[Assistant tool calls]: {string.Join("; ", toolCalls)}");
            }
            else if (role == "toolResult")
            {
                var content = Transcript.ContentText(msg["content"], "");
                if (content.Length > 0) parts.Add($"[Tool result]: {TruncateForSummary(content, 2000)}");
            }
        }
        return string.Join("\n\n", parts);
    }

    private static FileOperations ExtractFileOperations(List<JsonObject> messages, List<JsonObject> entries, int prevCompactionIndex)
    {
        var fileOps = CreateFileOps();
        if (prevCompactionIndex >= 0 && prevCompactionIndex < entries.Count)
        {
            var prevCompaction = entries[prevCompactionIndex];
            if (PiJson.Bool(prevCompaction, "fromHook") != true && PiJson.Obj(prevCompaction, "details") is { } details)
            {
                if (details["readFiles"] is JsonArray read)
                    foreach (var f in read) if (f is JsonValue fv && fv.TryGetValue<string>(out var s)) fileOps.Read.Add(s);
                if (details["modifiedFiles"] is JsonArray modified)
                    foreach (var f in modified) if (f is JsonValue fv && fv.TryGetValue<string>(out var s)) fileOps.Edited.Add(s);
            }
        }
        foreach (var msg in messages) ExtractFileOpsFromMessage(msg, fileOps);
        return fileOps;
    }

    private static List<JsonObject> GetMessagesFromProjectedEntryForCompaction(ProjectedSessionEntry entry)
    {
        if (PiJson.Str(entry.SourceEntry, "type") == "compaction") return [];
        return entry.Messages.Where(m => PiJson.Str(m, "role") != "system").ToList();
    }

    public static CompactionPreparation? PrepareCompaction(List<JsonObject> pathEntries, CompactionSettings settings)
    {
        if (pathEntries.Count > 0 && PiJson.Str(pathEntries[^1], "type") == "compaction") return null;
        // Build projection over the branch path itself.
        var byId = pathEntries.Where(e => PiJson.Str(e, "id") is not null)
            .GroupBy(e => PiJson.Str(e, "id")!).ToDictionary(g => g.Key, g => g.First());
        var leafId = pathEntries.Count > 0 ? PiJson.Str(pathEntries[^1], "id") : null;
        var projection = BuildProjectionForPath(pathEntries, leafId, byId);
        var projectedEntries = projection.Entries;
        var sourceEntries = projectedEntries.Select(e => e.SourceEntry).ToList();
        var prevCompactionIndex = projectedEntries.FindIndex(e => PiJson.Str(e.SourceEntry, "type") == "compaction" && e.Messages.Count > 0);
        string? previousSummary = null;
        var boundaryStart = 0;
        if (prevCompactionIndex >= 0)
        {
            previousSummary = PiJson.Str(projectedEntries[prevCompactionIndex].SourceEntry, "summary");
            boundaryStart = prevCompactionIndex + 1;
        }
        var boundaryEnd = projectedEntries.Count;
        var tokensBefore = EstimateProjectedContextTokens(projection, pathEntries).Tokens;
        var cutPoint = FindProjectedCutPoint(projectedEntries, boundaryStart, boundaryEnd, settings.KeepRecentTokens);
        if (cutPoint.FirstKeptEntryIndex < 0 || cutPoint.FirstKeptEntryIndex >= projectedEntries.Count) return null;
        var firstKeptEntry = projectedEntries[cutPoint.FirstKeptEntryIndex].SourceEntry;
        var firstKeptEntryId = PiJson.Str(firstKeptEntry, "id");
        if (string.IsNullOrEmpty(firstKeptEntryId)) return null;
        var historyEnd = cutPoint.IsSplitTurn ? cutPoint.TurnStartIndex : cutPoint.FirstKeptEntryIndex;
        var messagesToSummarize = new List<JsonObject>();
        for (var i = boundaryStart; i < historyEnd && i < projectedEntries.Count; i++)
            messagesToSummarize.AddRange(GetMessagesFromProjectedEntryForCompaction(projectedEntries[i]));
        var turnPrefixMessages = new List<JsonObject>();
        if (cutPoint.IsSplitTurn)
            for (var i = cutPoint.TurnStartIndex; i < cutPoint.FirstKeptEntryIndex && i < projectedEntries.Count; i++)
                turnPrefixMessages.AddRange(GetMessagesFromProjectedEntryForCompaction(projectedEntries[i]));
        if (messagesToSummarize.Count == 0 && turnPrefixMessages.Count == 0) return null;
        var fileOps = ExtractFileOperations(messagesToSummarize, sourceEntries, prevCompactionIndex);
        if (cutPoint.IsSplitTurn)
            foreach (var msg in turnPrefixMessages) ExtractFileOpsFromMessage(msg, fileOps);
        return new CompactionPreparation
        {
            FirstKeptEntryId = firstKeptEntryId!,
            MessagesToSummarize = messagesToSummarize,
            TurnPrefixMessages = turnPrefixMessages,
            IsSplitTurn = cutPoint.IsSplitTurn,
            TokensBefore = (int)tokensBefore,
            PreviousSummary = previousSummary,
            FileOps = fileOps,
            Settings = settings,
        };
    }

    private static SessionProjection BuildProjectionForPath(List<JsonObject> pathEntries, string? leafId, Dictionary<string, JsonObject> byId)
    {
        // Mirror SessionManager.BuildSessionProjection but on the supplied branch path.
        var compIdx = -1;
        for (var i = pathEntries.Count - 1; i >= 0; i--)
            if (PiJson.Str(pathEntries[i], "type") == "compaction") { compIdx = i; break; }
        List<JsonObject> contextEntries;
        if (compIdx < 0) contextEntries = pathEntries;
        else
        {
            contextEntries = new List<JsonObject> { pathEntries[compIdx] };
            var foundFirstKept = false;
            var firstKeptId = PiJson.Str(pathEntries[compIdx], "firstKeptEntryId");
            for (var i = 0; i < compIdx; i++)
            {
                var entry = pathEntries[i];
                if (PiJson.Str(entry, "id") == firstKeptId) foundFirstKept = true;
                var isSystemMessage = PiJson.Str(entry, "type") == "message" &&
                    PiJson.Str(PiJson.Obj(entry, "message"), "role") == "system";
                if (foundFirstKept && !isSystemMessage) contextEntries.Add(entry);
            }
            for (var i = compIdx + 1; i < pathEntries.Count; i++) contextEntries.Add(pathEntries[i]);
        }
        var edits = new Dictionary<string, JsonObject>();
        foreach (var entry in contextEntries)
            if (PiJson.Str(entry, "type") == "context_edit" && PiJson.Str(entry, "targetId") is { } target)
                edits[target] = entry;
        var projected = new List<ProjectedSessionEntry>();
        for (var i = 0; i < contextEntries.Count; i++)
        {
            var source = contextEntries[i];
            var isOldCompaction = PiJson.Str(source, "type") == "compaction" && i > 0;
            var messages = isOldCompaction ? new List<JsonObject>() : ProjectEntryWithEdit(source, edits.GetValueOrDefault(PiJson.Str(source, "id") ?? ""));
            projected.Add(new ProjectedSessionEntry { SourceEntry = source, Messages = messages });
        }
        return new SessionProjection
        {
            Entries = projected,
            Messages = projected.SelectMany(p => p.Messages).ToList(),
            ThinkingLevel = "off",
            Model = null,
        };
    }

    private static List<JsonObject> ProjectEntryWithEdit(JsonObject entry, JsonObject? edit)
    {
        var messages = SessionManager.EntryToContextMessages(entry);
        if (edit is null) return messages;
        if (!edit.TryGetPropertyValue("replacement", out var replacement) || replacement is null) return [];
        var replacementContent = PiJson.Obj(edit, "replacement") is { } ro && ro.TryGetPropertyValue("content", out var rc) ? rc : null;
        var result = new List<JsonObject>();
        foreach (var message in messages)
        {
            var role = PiJson.Str(message, "role");
            if (role is not ("user" or "assistant" or "toolResult" or "custom"))
            {
                result.Add(message);
                continue;
            }
            var copy = (JsonObject)message.DeepClone();
            if ((role is "assistant" or "toolResult") && replacementContent is JsonValue rv && rv.TryGetValue<string>(out var text))
                copy["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
            else
                copy["content"] = replacementContent?.DeepClone();
            result.Add(copy);
        }
        return result;
    }

    internal static string GetSummarizationFailure(JsonObject response, string label)
    {
        var stop = PiJson.Str(response, "stopReason");
        if (stop == "error") return $"{label} failed: {PiJson.Str(response, "errorMessage") ?? "Unknown error"}";
        if (stop == "length") return $"{label} failed: generation hit the token cap and the summary is incomplete";
        return "";
    }

    internal static List<JsonObject> BuildSummarizationContext(string promptText) =>
    [
        new JsonObject { ["role"] = "system", ["content"] = SummarizationSystemPrompt, ["timestamp"] = 0 },
        new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = promptText }),
            ["timestamp"] = PiJson.NowMs(),
        },
    ];

    private static async Task<JsonObject> CompleteOnceAsync(ModelInfo model, List<JsonObject> context, LlmRequestOptions options, CancellationToken ct)
    {
        var client = LlmClients.ForApi(model.Api);
        JsonObject? final = null;
        await foreach (var ev in client.StreamAsync(model, context, options, ct))
        {
            if (ev.Type is "done" or "error") final = ev.Final;
        }
        if (final is null) throw new InvalidOperationException("Summarization failed: no response");
        return final;
    }

    private static async Task<JsonObject> CompleteAsync(ModelInfo model, List<JsonObject> context, LlmRequestOptions options, CancellationToken ct, CompactionRetryPolicy? policy, Action<JsonObject>? emit, string reason)
    {
        var maxAttempts = policy?.Enabled == true ? policy.MaxRetries : 0;
        var attempt = 0;
        var hadRetry = false;
        void EmitFinished()
        {
            if (!hadRetry) return;
            emit?.Invoke(new JsonObject { ["type"] = "summarization_retry_finished" });
            hadRetry = false;
        }
        while (true)
        {
            JsonObject response;
            try { response = await CompleteOnceAsync(model, context, options, ct); }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A provider throw is treated like an error assistant response for retry policy purposes.
                response = new JsonObject { ["stopReason"] = "error", ["errorMessage"] = "Provider stream failed" };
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
            long delay = Math.Min((long)policy!.BaseDelayMs * (long)Math.Pow(2, attempt - 1), 60000);
            emit?.Invoke(new JsonObject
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
            emit?.Invoke(new JsonObject
            {
                ["type"] = "summarization_retry_attempt_start",
                ["source"] = "compaction",
                ["reason"] = reason,
            });
        }
    }

    private static LlmRequestOptions BuildOptions(ModelInfo model, string? apiKey, Dictionary<string, string>? headers, IReadOnlyDictionary<string, string>? env, string? sessionId, string? thinkingLevel)
    {
        var reasoning = model.Reasoning && !string.IsNullOrEmpty(thinkingLevel) && thinkingLevel != "off" ? thinkingLevel : null;
        return new LlmRequestOptions
        {
            ApiKey = apiKey,
            Headers = PiSharp.Core.Providers.IdentityHeaders.WithOpenCodeSession(model.Provider, model.BaseUrl, sessionId, headers),
            Env = env,
            SessionId = sessionId ?? PiJson.UuidV7(),
            CacheRetention = "none",
            Reasoning = reasoning,
            ThinkingEnabled = reasoning is not null,
        };
    }

    private static async Task<(string Text, JsonObject Usage)> GenerateSummaryWithUsageAsync(
        List<JsonObject> currentMessages, ModelInfo model, string? apiKey, Dictionary<string, string>? headers,
        CancellationToken ct, string? customInstructions, string? previousSummary, string? thinkingLevel,
        IReadOnlyDictionary<string, string>? env, string? sessionId, CompactionRetryPolicy? retryPolicy, Action<JsonObject>? emit, string reason)
    {
        var basePrompt = previousSummary is not null ? UpdateSummarizationPrompt : SummarizationPrompt;
        if (!string.IsNullOrEmpty(customInstructions)) basePrompt = $"{basePrompt}\n\nAdditional focus: {customInstructions}";
        var llmMessages = Transcript.ConvertToLlm(currentMessages);
        var conversationText = SerializeConversation(llmMessages);
        var promptText = $"<conversation>\n{conversationText}\n</conversation>\n\n";
        if (previousSummary is not null) promptText += $"<previous-summary>\n{previousSummary}\n</previous-summary>\n\n";
        promptText += basePrompt;
        var options = BuildOptions(model, apiKey, headers, env, sessionId, thinkingLevel);
        var response = await CompleteAsync(model, BuildSummarizationContext(promptText), options, ct, retryPolicy, emit, reason);
        var failure = GetSummarizationFailure(response, "Summarization");
        if (failure.Length > 0) throw new InvalidOperationException(failure);
        if (response["content"] is JsonArray blocks && blocks.OfType<JsonObject>().Any(b => PiJson.Str(b, "type") == "toolCall"))
            throw new InvalidOperationException("Summarization attempted to call a tool");
        var text = Transcript.ContentText(response["content"]);
        var usage = PiJson.Obj(response, "usage")?.DeepClone() as JsonObject ?? Transcript.CreateEmptyUsage();
        return (text, usage);
    }

    private static async Task<(string Text, JsonObject Usage)> GenerateTurnPrefixSummaryAsync(
        List<JsonObject> messages, ModelInfo model, string? apiKey, Dictionary<string, string>? headers,
        IReadOnlyDictionary<string, string>? env, CancellationToken ct, string? thinkingLevel, string? sessionId, string? customInstructions,
        CompactionRetryPolicy? retryPolicy, Action<JsonObject>? emit, string reason)
    {
        var llmMessages = Transcript.ConvertToLlm(messages);
        var conversationText = SerializeConversation(llmMessages);
        var promptText = $"# Conversation\n{conversationText}\n\n# Instructions\n{TurnPrefixSummarizationPrompt}";
        if (!string.IsNullOrEmpty(customInstructions)) promptText = $"{promptText}\n\nAdditional focus: {customInstructions}";
        var options = BuildOptions(model, apiKey, headers, env, sessionId, thinkingLevel);
        var response = await CompleteAsync(model, BuildSummarizationContext(promptText), options, ct, retryPolicy, emit, reason);
        var failure = GetSummarizationFailure(response, "Turn prefix summarization");
        if (failure.Length > 0) throw new InvalidOperationException(failure);
        if (response["content"] is JsonArray blocks && blocks.OfType<JsonObject>().Any(b => PiJson.Str(b, "type") == "toolCall"))
            throw new InvalidOperationException("Turn prefix summarization attempted to call a tool");
        var text = Transcript.ContentText(response["content"]);
        var usage = PiJson.Obj(response, "usage")?.DeepClone() as JsonObject ?? Transcript.CreateEmptyUsage();
        return (text, usage);
    }

    public static JsonObject CombineUsage(JsonObject first, JsonObject second)
    {
        var result = new JsonObject
        {
            ["input"] = (PiJson.Long(first, "input") ?? 0) + (PiJson.Long(second, "input") ?? 0),
            ["output"] = (PiJson.Long(first, "output") ?? 0) + (PiJson.Long(second, "output") ?? 0),
            ["cacheRead"] = (PiJson.Long(first, "cacheRead") ?? 0) + (PiJson.Long(second, "cacheRead") ?? 0),
            ["cacheWrite"] = (PiJson.Long(first, "cacheWrite") ?? 0) + (PiJson.Long(second, "cacheWrite") ?? 0),
            ["totalTokens"] = (PiJson.Long(first, "totalTokens") ?? 0) + (PiJson.Long(second, "totalTokens") ?? 0),
        };
        if (first.ContainsKey("cacheWrite1h") || second.ContainsKey("cacheWrite1h"))
            result["cacheWrite1h"] = (PiJson.Long(first, "cacheWrite1h") ?? 0) + (PiJson.Long(second, "cacheWrite1h") ?? 0);
        if (first.ContainsKey("reasoning") || second.ContainsKey("reasoning"))
            result["reasoning"] = (PiJson.Long(first, "reasoning") ?? 0) + (PiJson.Long(second, "reasoning") ?? 0);
        if (first.ContainsKey("imageOutput") || second.ContainsKey("imageOutput"))
            result["imageOutput"] = (PiJson.Long(first, "imageOutput") ?? 0) + (PiJson.Long(second, "imageOutput") ?? 0);
        var c1 = PiJson.Obj(first, "cost") ?? new JsonObject();
        var c2 = PiJson.Obj(second, "cost") ?? new JsonObject();
        double cd(string key) => (PiJson.Double(c1, key) ?? 0) + (PiJson.Double(c2, key) ?? 0);
        result["cost"] = new JsonObject
        {
            ["input"] = cd("input"),
            ["output"] = cd("output"),
            ["cacheRead"] = cd("cacheRead"),
            ["cacheWrite"] = cd("cacheWrite"),
            ["total"] = cd("total"),
            ["totalFromProvider"] = PiJson.Bool(c1, "totalFromProvider") == true && PiJson.Bool(c2, "totalFromProvider") == true,
        };
        return result;
    }

    public static async Task<CompactionResult> CompactAsync(
        CompactionPreparation preparation, ModelInfo model, string? apiKey, Dictionary<string, string>? headers,
        string? customInstructions, CancellationToken ct, string? thinkingLevel, IReadOnlyDictionary<string, string>? env, string? sessionId = null,
        CompactionRetryPolicy? retryPolicy = null, Action<JsonObject>? emit = null, string reason = "manual")
    {
        string summary;
        JsonObject summaryUsage;
        if (preparation.IsSplitTurn && preparation.TurnPrefixMessages.Count > 0)
        {
            var historyText = preparation.PreviousSummary ?? "No prior history.";
            JsonObject? historyUsage = null;
            if (preparation.MessagesToSummarize.Count > 0)
            {
                var historyResult = await GenerateSummaryWithUsageAsync(
                    preparation.MessagesToSummarize, model, apiKey, headers, ct, customInstructions,
                    preparation.PreviousSummary, thinkingLevel, env, sessionId, retryPolicy, emit, reason);
                historyText = historyResult.Text;
                historyUsage = historyResult.Usage;
            }
            var turnPrefixResult = await GenerateTurnPrefixSummaryAsync(
                preparation.TurnPrefixMessages, model, apiKey, headers, env, ct, thinkingLevel, sessionId, customInstructions, retryPolicy, emit, reason);
            summary = $"{historyText}\n\n---\n\n**Turn Context (split turn):**\n\n{turnPrefixResult.Text}";
            summaryUsage = historyUsage is not null ? CombineUsage(historyUsage, turnPrefixResult.Usage) : turnPrefixResult.Usage;
        }
        else
        {
            var result = await GenerateSummaryWithUsageAsync(
                preparation.MessagesToSummarize, model, apiKey, headers, ct, customInstructions,
                preparation.PreviousSummary, thinkingLevel, env, sessionId, retryPolicy, emit, reason);
            summary = result.Text;
            summaryUsage = result.Usage;
        }
        var (readFiles, modifiedFiles) = ComputeFileLists(preparation.FileOps);
        summary += FormatFileOperations(readFiles, modifiedFiles);
        var details = new JsonObject
        {
            ["readFiles"] = new JsonArray(readFiles.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()),
            ["modifiedFiles"] = new JsonArray(modifiedFiles.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()),
        };
        return new CompactionResult
        {
            Summary = summary,
            FirstKeptEntryId = preparation.FirstKeptEntryId,
            TokensBefore = preparation.TokensBefore,
            Usage = summaryUsage,
            Details = details,
        };
    }
}
