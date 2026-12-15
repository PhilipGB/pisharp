using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Models;

namespace PiSharp.Core.Messages;

/// <summary>Pi transcript/message helpers shared by agent loop and provider adapters.</summary>
public static class Transcript
{
    public static readonly string CompactionSummaryPrefix = "The conversation history before this point was compacted into the following summary:\n\n<summary>\n";
    public static readonly string CompactionSummarySuffix = "\n</summary>";
    public static readonly string BranchSummaryPrefix = "The following is a summary of a branch that this conversation came back from:\n\n<summary>\n";
    public static readonly string BranchSummarySuffix = "</summary>";

    public static JsonObject CreateEmptyUsage() => new()
    {
        ["input"] = 0,
        ["output"] = 0,
        ["cacheRead"] = 0,
        ["cacheWrite"] = 0,
        ["totalTokens"] = 0,
        ["cost"] = new JsonObject
        {
            ["input"] = 0,
            ["output"] = 0,
            ["cacheRead"] = 0,
            ["cacheWrite"] = 0,
            ["total"] = 0,
        },
    };

    public static JsonObject CreateAssistantMessage(ModelInfo model, string stopReason = "pending")
    {
        return new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = new JsonArray(),
            ["api"] = model.Api,
            ["provider"] = model.Provider,
            ["model"] = model.Id,
            ["usage"] = CreateEmptyUsage(),
            ["stopReason"] = stopReason,
            ["timestamp"] = PiJson.NowMs(),
        };
    }

    public static JsonObject CreateUserMessage(string text, IEnumerable<JsonObject>? images = null)
    {
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        if (images is not null)
            foreach (var img in images) content.Add(img.DeepClone());
        return new JsonObject
        {
            ["role"] = "user",
            ["content"] = content,
            ["timestamp"] = PiJson.NowMs(),
        };
    }

    public static JsonObject CreateToolResultMessage(string toolCallId, string toolName, ToolResultContent result, bool isError)
    {
        var o = new JsonObject
        {
            ["role"] = "toolResult",
            ["toolCallId"] = toolCallId,
            ["toolName"] = toolName,
            ["content"] = result.Content.DeepClone(),
            ["isError"] = isError,
            ["timestamp"] = PiJson.NowMs(),
        };
        if (result.Details is not null) o["details"] = result.Details.DeepClone();
        if (result.Usage is not null) o["usage"] = result.Usage.DeepClone();
        return o;
    }

    public sealed record ToolResultContent(JsonArray Content, JsonNode? Details, JsonObject? Usage);

    public static JsonArray TextContent(string text) => new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });

    public static JsonObject ErrorToolResult(string message, bool isError = true)
    {
        var content = TextContent(message);
        return new JsonObject
        {
            ["content"] = content,
            ["details"] = new JsonObject(),
        };
    }

    public static JsonObject? GetCurrentSystemMessage(IEnumerable<JsonObject> messages)
    {
        var contentParts = new List<string>();
        var sections = new Dictionary<string, string>();
        long? timestamp = null;
        foreach (var msg in messages)
        {
            if (PiJson.Str(msg, "role") != "system") continue;
            timestamp ??= PiJson.Long(msg, "timestamp");
            var text = SystemPromptBuilder.ContentText(msg["content"]);
            if (text.Length > 0) contentParts.Add(text);
            if (msg["sections"] is JsonObject sec)
            {
                foreach (var (name, value) in sec)
                {
                    if (value is null) sections.Remove(name);
                    else if (value is JsonValue v && v.TryGetValue<string>(out var s)) sections[name] = s;
                }
            }
        }
        var tools = GetCurrentTools(messages);
        if (timestamp is null && tools.Count == 0) return null;
        var result = new JsonObject
        {
            ["role"] = "system",
            ["content"] = string.Join("\n\n", contentParts),
            ["timestamp"] = timestamp ?? 0,
        };
        if (sections.Count > 0)
        {
            var so = new JsonObject();
            foreach (var (k, v) in sections) so[k] = v;
            result["sections"] = so;
        }
        if (tools.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var t in tools) arr.Add(t.DeepClone());
            result["toolsAdded"] = arr;
        }
        return result;
    }

    public static List<JsonObject> GetCurrentTools(IEnumerable<JsonObject> messages)
    {
        var map = new Dictionary<string, JsonObject>();
        var order = new List<string>();
        foreach (var msg in messages)
        {
            if (PiJson.Str(msg, "role") != "system") continue;
            if (msg["toolsRemoved"] is JsonArray removed)
                foreach (var r in removed.OfType<JsonObject>())
                {
                    var name = PiJson.Str(r, "name");
                    if (name is not null) map.Remove(name);
                }
            if (msg["toolsAdded"] is JsonArray added)
                foreach (var a in added.OfType<JsonObject>())
                {
                    var name = PiJson.Str(a, "name");
                    if (name is null) continue;
                    if (!map.ContainsKey(name)) order.Add(name);
                    map[name] = a;
                }
        }
        return order.Where(map.ContainsKey).Select(n => map[n]).ToList();
    }

    public static List<JsonObject> CollapseSystemMessages(List<JsonObject> messages)
    {
        var head = GetCurrentSystemMessage(messages);
        var result = new List<JsonObject>();
        if (head is not null) result.Add(head);
        foreach (var msg in messages)
            if (PiJson.Str(msg, "role") != "system") result.Add(msg);
        return result;
    }

    public static List<JsonObject> ConvertToLlm(IEnumerable<JsonObject> messages)
    {
        var result = new List<JsonObject>();
        foreach (var m in messages)
        {
            var role = PiJson.Str(m, "role");
            switch (role)
            {
                case "bashExecution":
                    if (PiJson.Bool(m, "excludeFromContext") == true) continue;
                    var text = BashExecutionToText(m);
                    result.Add(new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = TextContent(text),
                        ["timestamp"] = PiJson.Long(m, "timestamp") ?? PiJson.NowMs(),
                    });
                    break;
                case "custom":
                    var content = m["content"];
                    JsonNode contentNode = content is JsonValue cv && cv.TryGetValue<string>(out var cs)
                        ? TextContent(cs)
                        : content?.DeepClone() ?? new JsonArray();
                    result.Add(new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = contentNode,
                        ["timestamp"] = PiJson.Long(m, "timestamp") ?? PiJson.NowMs(),
                    });
                    break;
                case "branchSummary":
                    result.Add(new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = TextContent(BranchSummaryPrefix + (PiJson.Str(m, "summary") ?? "") + BranchSummarySuffix),
                        ["timestamp"] = PiJson.Long(m, "timestamp") ?? PiJson.NowMs(),
                    });
                    break;
                case "compactionSummary":
                    result.Add(new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = TextContent(CompactionSummaryPrefix + (PiJson.Str(m, "summary") ?? "") + CompactionSummarySuffix),
                        ["timestamp"] = PiJson.Long(m, "timestamp") ?? PiJson.NowMs(),
                    });
                    break;
                case "system":
                case "user":
                case "assistant":
                case "toolResult":
                    result.Add((JsonObject)m.DeepClone());
                    break;
            }
        }
        return result;
    }

    public static string BashExecutionToText(JsonObject msg)
    {
        var text = $"Ran `{PiJson.Str(msg, "command") ?? ""}`\n";
        var output = PiJson.Str(msg, "output") ?? "";
        text += output.Length > 0 ? $"```\n{output}\n```" : "(no output)";
        if (PiJson.Bool(msg, "cancelled") == true) text += "\n\n(command cancelled)";
        else if (PiJson.Long(msg, "exitCode") is { } code && code != 0) text += $"\n\nCommand exited with code {code}";
        if (PiJson.Bool(msg, "truncated") == true)
        {
            var fullPath = PiJson.Str(msg, "fullOutputPath");
            var fullError = PiJson.Str(msg, "fullOutputError");
            text += fullPath is not null ? $"\n\n[Output truncated. Full output: {fullPath}]"
                : fullError is not null ? $"\n\n[Output truncated. Could not save the full output: {fullError}]"
                : "\n\n[Output truncated]";
        }
        return text;
    }

    public static List<JsonObject> TransformMessages(List<JsonObject> messages, ModelInfo model, Func<string, string>? normalizeToolCallId = null)
    {
        var supportsImages = model.Input.Contains("image");
        var normalized = new List<JsonObject>();
        foreach (var m in messages)
        {
            var copy = (JsonObject)m.DeepClone();
            if (copy["content"] is null) copy["content"] = new JsonArray();
            if (!supportsImages)
            {
                var role = PiJson.Str(copy, "role");
                if (role == "user" && copy["content"] is JsonArray uarr)
                    copy["content"] = ReplaceImagesWithPlaceholder(uarr, "(image omitted: model does not support images)");
                else if (role == "toolResult" && copy["content"] is JsonArray tarr)
                    copy["content"] = ReplaceImagesWithPlaceholder(tarr, "(tool image omitted: model does not support images)");
            }
            normalized.Add(copy);
        }
        var idMap = new Dictionary<string, string>();
        var transformed = new List<JsonObject>();
        foreach (var msg in normalized)
        {
            var role = PiJson.Str(msg, "role");
            if (role is "system" or "user") { transformed.Add(msg); continue; }
            if (role == "toolResult")
            {
                var id = PiJson.Str(msg, "toolCallId") ?? "";
                if (idMap.TryGetValue(id, out var normalizedId) && normalizedId != id) msg["toolCallId"] = normalizedId;
                transformed.Add(msg);
                continue;
            }
            if (role == "assistant")
            {
                var isSameModel = PiJson.Str(msg, "provider") == model.Provider && PiJson.Str(msg, "api") == model.Api && PiJson.Str(msg, "model") == model.Id;
                var content = msg["content"] as JsonArray ?? new JsonArray();
                var outContent = new JsonArray();
                foreach (var blockNode in content)
                {
                    if (blockNode is not JsonObject block) continue;
                    var type = PiJson.Str(block, "type");
                    if (type == "thinking")
                    {
                        if (!isSameModel) continue;
                        if (PiJson.Bool(block, "redacted") == true || !string.IsNullOrEmpty(PiJson.Str(block, "thinkingSignature"))) { outContent.Add(block.DeepClone()); continue; }
                        var t = PiJson.Str(block, "thinking") ?? "";
                        if (string.IsNullOrWhiteSpace(t)) continue;
                        outContent.Add(block.DeepClone());
                    }
                    else if (type == "text")
                    {
                        if (isSameModel) outContent.Add(block.DeepClone());
                        else outContent.Add(new JsonObject { ["type"] = "text", ["text"] = PiJson.Str(block, "text") ?? "" });
                    }
                    else if (type == "toolCall")
                    {
                        var tc = (JsonObject)block.DeepClone();
                        if (!isSameModel) tc.Remove("thoughtSignature");
                        var id = PiJson.Str(tc, "id") ?? "";
                        if (!isSameModel && normalizeToolCallId is not null)
                        {
                            var newId = normalizeToolCallId(id);
                            if (newId != id)
                            {
                                idMap[id] = newId;
                                tc["id"] = newId;
                            }
                        }
                        outContent.Add(tc);
                    }
                    else outContent.Add(block.DeepClone());
                }
                msg["content"] = outContent;
                transformed.Add(msg);
            }
            else transformed.Add(msg);
        }
        // Second pass: orphan tool calls get synthetic tool results; errored/aborted assistant dropped.
        var result = new List<JsonObject>();
        var pendingToolCalls = new List<(string Id, string Name)>();
        var existingResults = new HashSet<string>();
        var heldSystem = new List<JsonObject>();
        void ClosePending()
        {
            if (pendingToolCalls.Count > 0)
            {
                foreach (var tc in pendingToolCalls)
                {
                    if (existingResults.Contains(tc.Id)) continue;
                    result.Add(new JsonObject
                    {
                        ["role"] = "toolResult",
                        ["toolCallId"] = tc.Id,
                        ["toolName"] = tc.Name,
                        ["content"] = TextContent("No result provided"),
                        ["isError"] = true,
                        ["timestamp"] = PiJson.NowMs(),
                    });
                }
                pendingToolCalls.Clear();
                existingResults.Clear();
            }
            result.AddRange(heldSystem);
            heldSystem.Clear();
        }
        foreach (var msg in transformed)
        {
            var role = PiJson.Str(msg, "role");
            if (role == "assistant")
            {
                ClosePending();
                var stopReason = PiJson.Str(msg, "stopReason");
                if (stopReason is "error" or "aborted") continue;
                var calls = (msg["content"] as JsonArray ?? []).OfType<JsonObject>()
                    .Where(b => PiJson.Str(b, "type") == "toolCall")
                    .Select(b => (PiJson.Str(b, "id") ?? "", PiJson.Str(b, "name") ?? "")).ToList();
                if (calls.Count > 0)
                {
                    pendingToolCalls = calls;
                    existingResults = new HashSet<string>();
                }
                result.Add(msg);
            }
            else if (role == "toolResult")
            {
                existingResults.Add(PiJson.Str(msg, "toolCallId") ?? "");
                result.Add(msg);
            }
            else if (role == "system")
            {
                if (pendingToolCalls.Count > 0) heldSystem.Add(msg);
                else result.Add(msg);
            }
            else if (role == "user")
            {
                ClosePending();
                result.Add(msg);
            }
            else result.Add(msg);
        }
        ClosePending();
        return result;
    }

    private static JsonArray ReplaceImagesWithPlaceholder(JsonArray content, string placeholder)
    {
        var result = new JsonArray();
        var previousWasPlaceholder = false;
        foreach (var blockNode in content)
        {
            if (blockNode is not JsonObject block) continue;
            if (PiJson.Str(block, "type") == "image")
            {
                if (!previousWasPlaceholder) result.Add(new JsonObject { ["type"] = "text", ["text"] = placeholder });
                previousWasPlaceholder = true;
                continue;
            }
            result.Add(block.DeepClone());
            previousWasPlaceholder = PiJson.Str(block, "type") == "text" && PiJson.Str(block, "text") == placeholder;
        }
        return result;
    }

    public static string ContentText(JsonNode? content, string separator = "\n")
    {
        if (content is null) return "";
        if (content is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        if (content is JsonArray arr)
            return string.Join(separator, arr.OfType<JsonObject>()
                .Where(b => PiJson.Str(b, "type") == "text")
                .Select(b => PiJson.Str(b, "text") ?? ""));
        return "";
    }

    public static string SanitizeSurrogates(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    sb.Append(c);
                    sb.Append(text[++i]);
                }
            }
            else if (!char.IsLowSurrogate(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    public static int EstimateContextTokens(List<JsonObject> messages)
    {
        const double charsPerToken = 3.5;
        int lastUsageIndex = -1;
        var usageTokens = 0L;
        long latestPrefixTs = long.MinValue;
        for (var i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            if (PiJson.Str(msg, "role") == "assistant")
            {
                var ts = PiJson.Long(msg, "timestamp") ?? 0;
                var stop = PiJson.Str(msg, "stopReason");
                var usage = PiJson.Obj(msg, "usage");
                var total = usage is null ? 0 : (PiJson.Long(usage, "totalTokens") ?? ((PiJson.Long(usage, "input") ?? 0) + (PiJson.Long(usage, "output") ?? 0) + (PiJson.Long(usage, "cacheRead") ?? 0) + (PiJson.Long(usage, "cacheWrite") ?? 0)));
                if (ts >= latestPrefixTs && stop is not ("aborted" or "error") && total > 0)
                {
                    usageTokens = total;
                    lastUsageIndex = i;
                }
            }
            latestPrefixTs = Math.Max(latestPrefixTs, PiJson.Long(msg, "timestamp") ?? 0);
        }
        long Eval(int from, int to)
        {
            long sum = 0;
            for (var i = from; i <= to && i < messages.Count; i++)
            {
                var m = messages[i];
                var role = PiJson.Str(m, "role");
                if (role == "system")
                {
                    var text = SystemPromptBuilder.GetSystemMessageText(m);
                    var chars = text.Length;
                    if (m["toolsAdded"] is JsonArray ta) chars += PiJson.Stringify(ta).Length;
                    if (m["toolsRemoved"] is JsonArray tr) chars += PiJson.Stringify(tr).Length;
                    sum += (long)Math.Ceiling(chars / charsPerToken);
                }
                else if (role is "user" or "toolResult")
                {
                    sum += (long)Math.Ceiling(ContentChars(m["content"]) / charsPerToken);
                }
                else if (role == "assistant")
                {
                    long chars = 0;
                    if (m["content"] is JsonArray arr)
                        foreach (var b in arr.OfType<JsonObject>())
                        {
                            var type = PiJson.Str(b, "type");
                            if (type == "text") chars += (PiJson.Str(b, "text") ?? "").Length;
                            else if (type == "thinking") chars += (PiJson.Str(b, "thinking") ?? "").Length;
                            else chars += (PiJson.Str(b, "name") ?? "").Length + PiJson.Stringify(b["arguments"]).Length;
                        }
                    sum += (long)Math.Ceiling(chars / charsPerToken);
                }
            }
            return sum;
        }
        if (lastUsageIndex >= 0) return (int)(usageTokens + Eval(lastUsageIndex + 1, messages.Count - 1));
        return (int)Eval(0, messages.Count - 1);
    }

    private static int ContentChars(JsonNode? content)
    {
        if (content is null) return 0;
        if (content is JsonValue v && v.TryGetValue<string>(out var s)) return s.Length;
        if (content is JsonArray arr)
        {
            var chars = 0;
            foreach (var b in arr.OfType<JsonObject>())
            {
                if (PiJson.Str(b, "type") == "text") chars += (PiJson.Str(b, "text") ?? "").Length;
                else if (PiJson.Str(b, "type") == "image") chars += 4800;
            }
            return chars;
        }
        return 0;
    }

    public static void CalculateCost(ModelInfo model, JsonObject usage)
    {
        var input = PiJson.Long(usage, "input") ?? 0;
        var output = PiJson.Long(usage, "output") ?? 0;
        var cacheRead = PiJson.Long(usage, "cacheRead") ?? 0;
        var cacheWrite = PiJson.Long(usage, "cacheWrite") ?? 0;
        var cacheWrite1h = PiJson.Long(usage, "cacheWrite1h") ?? 0;
        var imageOutput = PiJson.Long(usage, "imageOutput") ?? 0;
        var inputTokens = input + cacheRead + cacheWrite;
        var inputRate = model.Cost.Input;
        var outputRate = model.Cost.Output;
        var cacheReadRate = model.Cost.CacheRead;
        var cacheWriteRate = model.Cost.CacheWrite;
        double matchedThreshold = -1;
        if (model.Cost.Tiers is { } tiers)
            foreach (var t in tiers.OfType<JsonObject>())
            {
                var above = PiJson.Double(t, "inputTokensAbove") ?? 0;
                if (inputTokens > above && above > matchedThreshold)
                {
                    matchedThreshold = above;
                    inputRate = PiJson.Double(t, "input") ?? inputRate;
                    outputRate = PiJson.Double(t, "output") ?? outputRate;
                    cacheReadRate = PiJson.Double(t, "cacheRead") ?? cacheReadRate;
                    cacheWriteRate = PiJson.Double(t, "cacheWrite") ?? cacheWriteRate;
                }
            }
        var longWrite = cacheWrite1h;
        var shortWrite = cacheWrite - longWrite;
        var imageRate = model.Cost.ImageOutput;
        var imageTokens = imageRate is null ? 0 : Math.Min(output, imageOutput > 0 ? imageOutput : output);
        var costInput = (inputRate / 1000000.0) * input;
        var costOutput = ((outputRate * (output - imageTokens)) + (imageRate ?? 0) * imageTokens) / 1000000.0;
        var costCacheRead = (cacheReadRate / 1000000.0) * cacheRead;
        var costCacheWrite = ((cacheWriteRate * shortWrite) + inputRate * 2 * longWrite) / 1000000.0;
        var total = costInput + costOutput + costCacheRead + costCacheWrite;
        usage["cost"] = new JsonObject
        {
            ["input"] = costInput,
            ["output"] = costOutput,
            ["cacheRead"] = costCacheRead,
            ["cacheWrite"] = costCacheWrite,
            ["total"] = total,
            ["totalFromProvider"] = false,
        };
    }
}
