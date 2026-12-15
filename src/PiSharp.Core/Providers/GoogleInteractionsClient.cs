using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

public sealed class GoogleInteractionsClient : ILlmClient
{
    public async IAsyncEnumerable<ProviderEvent> StreamAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, [EnumeratorCancellation] CancellationToken ct)
    {
        var events = new List<ProviderEvent>();
        await StreamToEventsAsync(model, agentMessages, options, ct, events);
        foreach (var ev in events) yield return ev;
    }

    private static JsonObject ConvertUserContent(JsonNode? content)
    {
        var arr = new JsonArray();
        if (content is JsonValue v && v.TryGetValue<string>(out var s))
        {
            arr.Add(new JsonObject { ["type"] = "text", ["text"] = Transcript.SanitizeSurrogates(s) });
        }
        else if (content is JsonArray list)
        {
            foreach (var node in list.OfType<JsonObject>())
            {
                var type = PiJson.Str(node, "type");
                if (type == "text")
                    arr.Add(new JsonObject { ["type"] = "text", ["text"] = Transcript.SanitizeSurrogates(PiJson.Str(node, "text") ?? "") });
                else if (type == "image")
                    arr.Add(new JsonObject { ["type"] = "image", ["mime_type"] = PiJson.Str(node, "mimeType") ?? "", ["data"] = PiJson.Str(node, "data") ?? "" });
            }
        }
        return new JsonObject { ["type"] = "content_placeholder", ["items"] = arr };
    }

    private static JsonArray ConvertContent(JsonNode? content)
    {
        var arr = new JsonArray();
        if (content is JsonArray list)
        {
            foreach (var node in list.OfType<JsonObject>())
            {
                var type = PiJson.Str(node, "type");
                if (type == "text")
                    arr.Add(new JsonObject { ["type"] = "text", ["text"] = Transcript.SanitizeSurrogates(PiJson.Str(node, "text") ?? "") });
                else if (type == "image")
                    arr.Add(new JsonObject { ["type"] = "image", ["mime_type"] = PiJson.Str(node, "mimeType") ?? "", ["data"] = PiJson.Str(node, "data") ?? "" });
            }
        }
        return arr;
    }

    private static JsonArray ConvertMessages(ModelInfo model, List<JsonObject> normalized)
    {
        var messages = Transcript.TransformMessages(normalized, model, null);
        var steps = new JsonArray();
        foreach (var message in messages)
        {
            var role = PiJson.Str(message, "role");
            if (role == "user")
            {
                var content = ConvertContent(message["content"]);
                if (content.Count > 0) steps.Add(new JsonObject { ["type"] = "user_input", ["content"] = content });
            }
            else if (role == "assistant")
            {
                var signed = false;
                if (message["content"] is JsonArray blocks)
                {
                    foreach (var block in blocks.OfType<JsonObject>())
                    {
                        var type = PiJson.Str(block, "type");
                        if (type == "thinking")
                        {
                            var sig = PiJson.Str(block, "thinkingSignature");
                            if (!string.IsNullOrEmpty(sig)) signed = true;
                            var thought = new JsonObject { ["type"] = "thought" };
                            if (!string.IsNullOrEmpty(sig)) thought["signature"] = sig;
                            var thinking = PiJson.Str(block, "thinking") ?? "";
                            if (thinking.Trim().Length > 0)
                                thought["summary"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = Transcript.SanitizeSurrogates(thinking) });
                            steps.Add(thought);
                        }
                        else if (type == "text")
                        {
                            var text = PiJson.Str(block, "text") ?? "";
                            if (text.Length == 0) continue;
                            var textItem = new JsonObject { ["type"] = "text", ["text"] = Transcript.SanitizeSurrogates(text) };
                            var previous = steps.Count > 0 ? steps[^1] as JsonObject : null;
                            if (previous is not null && PiJson.Str(previous, "type") == "model_output")
                            {
                                var prevContent = previous["content"] as JsonArray ?? new JsonArray();
                                prevContent.Add(textItem);
                                previous["content"] = prevContent;
                            }
                            else
                            {
                                steps.Add(new JsonObject { ["type"] = "model_output", ["content"] = new JsonArray(textItem) });
                            }
                        }
                        else if (type == "toolCall")
                        {
                            if (!signed)
                            {
                                steps.Add(new JsonObject { ["type"] = "thought", ["signature"] = "skip_thought_signature_validator" });
                                signed = true;
                            }
                            steps.Add(new JsonObject
                            {
                                ["type"] = "function_call",
                                ["id"] = PiJson.Str(block, "id") ?? "",
                                ["name"] = PiJson.Str(block, "name") ?? "",
                                ["arguments"] = (block["arguments"] ?? new JsonObject()).DeepClone(),
                            });
                        }
                    }
                }
            }
            else if (role == "toolResult")
            {
                var content = message["content"] as JsonArray ?? new JsonArray();
                var images = content.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "image").ToList();
                var text = string.Join("\n", content.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));
                JsonNode result;
                if (images.Count > 0)
                {
                    var arr = new JsonArray();
                    if (text.Length > 0) arr.Add(new JsonObject { ["type"] = "text", ["text"] = Transcript.SanitizeSurrogates(text) });
                    foreach (var img in images)
                        arr.Add(new JsonObject { ["type"] = "image", ["mime_type"] = PiJson.Str(img, "mimeType") ?? "", ["data"] = PiJson.Str(img, "data") ?? "" });
                    result = arr;
                }
                else result = Transcript.SanitizeSurrogates(text);
                var step = new JsonObject
                {
                    ["type"] = "function_result",
                    ["call_id"] = PiJson.Str(message, "toolCallId") ?? "",
                    ["name"] = PiJson.Str(message, "toolName") ?? "",
                    ["result"] = result,
                };
                if (PiJson.Bool(message, "isError") == true) step["is_error"] = true;
                steps.Add(step);
            }
        }
        return steps;
    }

    private static string ResolveThinkingLevel(ModelInfo model, string level)
    {
        var mapped = model.ThinkingLevelMap?[level] is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms.ToLowerInvariant() : level;
        if (mapped is "minimal" or "low" or "medium" or "high" or "xhigh") return mapped;
        throw new InvalidOperationException($"Unsupported Google thinking level mapping for {model.Provider}/{model.Id}: {level} -> {PiJson.Stringify(model.ThinkingLevelMap?[level])}");
    }

    private static JsonObject BuildRequest(ModelInfo model, List<JsonObject> normalized, LlmRequestOptions options)
    {
        var systemMessage = normalized.Count > 0 && PiJson.Str(normalized[0], "role") == "system" ? normalized[0] : null;
        var systemInstruction = systemMessage is not null ? SystemPromptBuilder.GetSystemMessageText(systemMessage) : "";
        var tools = Transcript.GetCurrentTools(normalized);
        var generationConfig = new JsonObject();
        if (model.Reasoning)
        {
            var level = options.Reasoning ?? "off";
            var clamped = ThinkingLevels.Clamp(model, level);
            if (clamped != "off" && !string.IsNullOrEmpty(clamped))
            {
                generationConfig["thinking_level"] = ResolveThinkingLevel(model, clamped);
                generationConfig["thinking_summaries"] = "auto";
            }
        }
        var maxTokens = options.MaxTokens ?? model.MaxTokens;
        if (maxTokens > 0) generationConfig["max_output_tokens"] = maxTokens;
        if (tools.Count > 0 && !string.IsNullOrEmpty(options.ToolChoice)) generationConfig["tool_choice"] = options.ToolChoice;

        var request = new JsonObject
        {
            ["model"] = model.Id,
            ["store"] = false,
            ["stream"] = true,
        };
        if (systemInstruction.Length > 0) request["system_instruction"] = Transcript.SanitizeSurrogates(systemInstruction);
        if (tools.Count > 0)
        {
            var toolArr = new JsonArray();
            foreach (var tool in tools)
            {
                toolArr.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["name"] = PiJson.Str(tool, "name"),
                    ["description"] = PiJson.Str(tool, "description"),
                    ["parameters"] = (tool["parameters"] ?? new JsonObject()).DeepClone(),
                });
            }
            request["tools"] = toolArr;
        }
        if (generationConfig.Count > 0) request["generation_config"] = generationConfig;
        var messages = new List<JsonObject>();
        for (var i = 0; i < normalized.Count; i++)
            if (!(i == 0 && PiJson.Str(normalized[i], "role") == "system")) messages.Add(normalized[i]);
        request["input"] = ConvertMessages(model, messages);
        return request;
    }

    private static (string Message, bool Final) ClassifyError(int status, Dictionary<string, string> headers, string body, string modelId)
    {
        const string UpgradeUrl = "https://ai.dev/ultra";
        const string GuideUrl = "https://ai.dev/connect";
        const string SignInAgain = "Run /login to sign in again.";
        const int MinResetSeconds = 300;

        string ParseErrorBody(string raw, out string? reason, out bool hasQuota, out bool quotaAllowance, out double? quotaLimit)
        {
            reason = null; hasQuota = false; quotaAllowance = false; quotaLimit = null;
            var trimmed = raw.Trim();
            string? json = null;
            if (trimmed.StartsWith('[') || trimmed.StartsWith('{')) json = trimmed;
            else
            {
                foreach (var line in trimmed.Split('\n'))
                {
                    if (line.StartsWith("data:", StringComparison.Ordinal)) { json = line[5..].Trim(); break; }
                }
            }
            if (json is null) return trimmed;
            try
            {
                var parsed = PiJson.Parse(json);
                var first = parsed is JsonArray arr ? arr.FirstOrDefault() : parsed;
                var error = (first as JsonObject)?["error"] as JsonObject;
                if (error is null || PiJson.Str(error, "message") is not { } msg) return trimmed;
                var details = error["details"] as JsonArray ?? new JsonArray();
                foreach (var d in details.OfType<JsonObject>())
                {
                    var dt = PiJson.Str(d, "@type") ?? "";
                    if (dt.EndsWith("google.rpc.ErrorInfo", StringComparison.Ordinal) && PiJson.Str(d, "reason") is { } r) reason = r;
                    if (dt.EndsWith("google.rpc.QuotaFailure", StringComparison.Ordinal) && d["violations"] is JsonArray violations && violations.Count > 0)
                    {
                        JsonObject? selected = null;
                        foreach (var node in violations.OfType<JsonObject>())
                        {
                            var qid = PiJson.Str(node, "quotaId");
                            if (qid is not null && Regex.IsMatch(qid, "Month|Per30Days|Week|PerDay")) { selected = node; break; }
                        }
                        selected ??= violations.OfType<JsonObject>().FirstOrDefault();
                        if (selected is not null)
                        {
                            hasQuota = true;
                            var qid = PiJson.Str(selected, "quotaId");
                            quotaAllowance = qid is not null && Regex.IsMatch(qid, "Month|Per30Days|Week|PerDay");
                            var valNode = selected["quotaValue"];
                            if (valNode is JsonValue vv && double.TryParse(vv.ToJsonString().Trim('"'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ql))
                                quotaLimit = ql;
                        }
                    }
                }
                return msg;
            }
            catch { return trimmed; }
        }

        string NotOnPlan() => $"{modelId} is not available on the Google AI Ultra plan. Choose another model.";
        string FormatDuration(double seconds)
        {
            var totalMinutes = (int)Math.Ceiling(seconds / 60);
            var days = totalMinutes / 1440;
            var hours = (totalMinutes % 1440) / 60;
            var minutes = totalMinutes % 60;
            if (days > 0) return $"{days}d {hours}h";
            return hours > 0 ? $"{hours}h {minutes}m" : $"{minutes}m";
        }
        string Message(string? hint) => string.Join(" ", new[] { status.ToString(), ParseErrorBody(body, out _, out _, out _, out _), hint }.Where(x => !string.IsNullOrEmpty(x)));

        var msgBody = ParseErrorBody(body, out var reasonCode, out var hasQuota, out var quotaAllowance, out var quotaLimit);
        if (status == 429)
        {
            double? wait = null;
            foreach (var (k, v) in headers)
                if (k.Equals("retry-after", StringComparison.OrdinalIgnoreCase) && double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ra) && ra >= 0)
                    wait = ra;
            var allowanceMessage = Regex.IsMatch(msgBody, @"reached (?:your monthly|today's) .*?(?:allowance|limit)", RegexOptions.IgnoreCase);
            var sanitizedMatch = Regex.Match(msgBody, @"rate limit exceeded(?: for model \S+)? \((?:limit: (\d+) )?(?:tokens|requests|usage|allowance) per (?:month|day)\)", RegexOptions.IgnoreCase);
            var upgradeOnly = msgBody.Contains("Please upgrade your tier", StringComparison.Ordinal) && !msgBody.Contains("Please retry in", StringComparison.Ordinal) && wait is null;
            if ((sanitizedMatch.Success && sanitizedMatch.Groups[1].Value == "0") || (!allowanceMessage && ((hasQuota && quotaLimit == 0) || upgradeOnly)))
                return (Message(NotOnPlan()), true);
            if (allowanceMessage || sanitizedMatch.Success || (hasQuota && quotaAllowance) || (wait is not null && wait >= MinResetSeconds))
            {
                var resetsIn = wait is not null && wait >= MinResetSeconds ? FormatDuration(wait.Value) : null;
                var learnMore = $"Learn more: {GuideUrl}";
                var hint = allowanceMessage
                    ? string.Join(" ", new[] { resetsIn is not null ? $"Resets in {resetsIn}." : null, learnMore }.Where(x => x is not null))
                    : $"Monthly Google AI Ultra allowance reached{(resetsIn is not null ? $" (resets in {resetsIn})" : "")}. Use a Gemini API key until then. {learnMore}";
                return (Message(hint), true);
            }
            return (Message(null), false);
        }
        string? HintFor()
        {
            if (status == 400 && Regex.IsMatch(msgBody, @"not supported for per-user quota|(?:isn't|aren't) supported for this request", RegexOptions.IgnoreCase))
                return NotOnPlan();
            if (status == 401) return SignInAgain;
            if (status == 403 && (reasonCode == "ACCESS_TOKEN_SCOPE_INSUFFICIENT" || Regex.IsMatch(msgBody, @"insufficient authentication scopes", RegexOptions.IgnoreCase)))
                return SignInAgain;
            if (status == 403 && (reasonCode == "SERVICE_DISABLED" || Regex.IsMatch(msgBody, @"oauth client is not authorized", RegexOptions.IgnoreCase)))
                return "The Google AI Ultra plan is currently unavailable in Pi.";
            if (status is 402 or 403)
                return $"Your Google account does not have an eligible Google AI Ultra plan. Upgrade at {UpgradeUrl}, or use a Gemini API key.";
            return null;
        }
        return (Message(HintFor()), false);
    }

    private static JsonObject TryParsePartial(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new JsonObject();
        try { return PiJson.Parse(raw) as JsonObject ?? new JsonObject(); }
        catch
        {
            try
            {
                var attempt = raw.TrimEnd();
                if (attempt.StartsWith('{'))
                {
                    var inString = false; var escape = false; var depth = 0;
                    foreach (var c in attempt)
                    {
                        if (escape) { escape = false; continue; }
                        if (c == '\\') { escape = true; continue; }
                        if (c == '"') inString = !inString;
                        else if (!inString && c == '{') depth++;
                        else if (!inString && c == '}') depth--;
                    }
                    if (inString) attempt += "\"";
                    attempt = attempt.TrimEnd(',', ':');
                    attempt += new string('}', Math.Max(0, depth));
                    if (PiJson.Parse(attempt) is JsonObject obj) return obj;
                }
            }
            catch { }
            return new JsonObject();
        }
    }

    private async Task StreamToEventsAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, CancellationToken ct, List<ProviderEvent> events)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var output = Transcript.CreateAssistantMessage(model, "pending");
        try
        {
            var hasAuthorization = options.Headers is not null && options.Headers.Keys.Any(k => k.Equals("authorization", StringComparison.OrdinalIgnoreCase));
            if (!hasAuthorization) throw new InvalidOperationException($"No credentials for provider: {model.Provider}");
            var collapsed = Transcript.CollapseSystemMessages(agentMessages);
            var normalized = collapsed;
            var request = BuildRequest(model, normalized, options);
            var url = Regex.Replace(model.BaseUrl, @"/+$", "") + "/interactions:createPerUserQuota";
            var headers = IdentityHeaders.ForTarget(model.Provider, model.BaseUrl);
            headers["accept"] = "text/event-stream";
            headers["content-type"] = "application/json";
            if (model.Headers is not null) foreach (var (k, v) in model.Headers) headers[k] = v;
            if (options.Headers is not null) foreach (var (k, v) in options.Headers) headers[k] = v;

            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var json = PiJson.Stringify(request);
            using var response = await ProviderRetry.SendAsync(async attemptCt =>
            {
                var http = new HttpRequestMessage(HttpMethod.Post, url);
                foreach (var (k, v) in headers)
                {
                    if (k.Equals("content-type", StringComparison.OrdinalIgnoreCase)) continue;
                    http.Headers.TryAddWithoutValidation(k, v);
                }
                var content = new ByteArrayContent(new UTF8Encoding(false).GetBytes(json));
                content.Headers.TryAddWithoutValidation("content-type", "application/json");
                http.Content = content;
                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(attemptCt);
                var timeoutMs = options.TimeoutMs;
                if (timeoutMs is > 0) headerCts.CancelAfter(timeoutMs.Value);
                try
                {
                    var sent = await client.SendAsync(http, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
                    http.Dispose();
                    return sent;
                }
                catch (OperationCanceledException) when (!attemptCt.IsCancellationRequested)
                {
                    http.Dispose();
                    throw new ProviderTimeoutException($"Google response headers timed out after {timeoutMs}ms");
                }
                catch
                {
                    http.Dispose();
                    throw;
                }
            }, async (resp, failCt) =>
            {
                var body = await resp.Content.ReadAsStringAsync(failCt);
                var responseHeaders = ProviderRetry.HeaderDict(resp);
                var (message, isFinal) = ClassifyError((int)resp.StatusCode, responseHeaders, body, model.Id);
                if (isFinal) throw new InvalidOperationException(message);
                return new ProviderHttpFailure(message) { Status = (int)resp.StatusCode, Headers = responseHeaders, Body = body };
            }, options, ct);
            if (response.Content is null) throw new InvalidOperationException($"{model.Provider} response has no body");

            events.Add(new ProviderEvent { Type = "start", EventData = new JsonObject { ["type"] = "start" }, Partial = (JsonObject)output.DeepClone() });
            var blocksArr = (JsonArray)output["content"]!;
            var blockMap = new Dictionary<int, int>();
            var toolArgs = new Dictionary<int, StringBuilder>();
            string? status = null;

            void EmitEvent(ProviderEvent pe)
            {
                pe.Partial.Clear();
                foreach (var (k, v) in output) pe.Partial[k] = v?.DeepClone();
                events.Add(pe);
            }
            void StartStep(int index, JsonObject step)
            {
                var type = PiJson.Str(step, "type");
                if (type == "thought")
                {
                    var block = new JsonObject { ["type"] = "thinking", ["thinking"] = "" };
                    if (PiJson.Str(step, "signature") is { Length: > 0 } sig) block["thinkingSignature"] = sig;
                    blocksArr.Add(block);
                    blockMap[index] = blocksArr.Count - 1;
                    EmitEvent(new ProviderEvent { Type = "thinking_start", EventData = new JsonObject { ["type"] = "thinking_start", ["contentIndex"] = blocksArr.Count - 1 }, Partial = new JsonObject() });
                }
                else if (type == "model_output")
                {
                    blocksArr.Add(new JsonObject { ["type"] = "text", ["text"] = "" });
                    blockMap[index] = blocksArr.Count - 1;
                    EmitEvent(new ProviderEvent { Type = "text_start", EventData = new JsonObject { ["type"] = "text_start", ["contentIndex"] = blocksArr.Count - 1 }, Partial = new JsonObject() });
                }
                else if (type == "function_call")
                {
                    blocksArr.Add(new JsonObject
                    {
                        ["type"] = "toolCall",
                        ["id"] = PiJson.Str(step, "id") ?? "",
                        ["name"] = PiJson.Str(step, "name") ?? "",
                        ["arguments"] = new JsonObject(),
                    });
                    blockMap[index] = blocksArr.Count - 1;
                    toolArgs[index] = new StringBuilder();
                    EmitEvent(new ProviderEvent { Type = "toolcall_start", EventData = new JsonObject { ["type"] = "toolcall_start", ["contentIndex"] = blocksArr.Count - 1 }, Partial = new JsonObject() });
                }
            }
            void DeltaStep(int index, JsonObject delta)
            {
                if (!blockMap.TryGetValue(index, out var contentIndex)) return;
                var block = (JsonObject)blocksArr[contentIndex]!;
                var dtype = PiJson.Str(delta, "type");
                if (dtype == "text" && PiJson.Str(block, "type") == "text")
                {
                    var text = PiJson.Str(delta, "text") ?? "";
                    block["text"] = (PiJson.Str(block, "text") ?? "") + text;
                    EmitEvent(new ProviderEvent { Type = "text_delta", EventData = new JsonObject { ["type"] = "text_delta", ["contentIndex"] = contentIndex, ["delta"] = text }, Partial = new JsonObject() });
                }
                else if (dtype == "thought_summary" && PiJson.Str(block, "type") == "thinking")
                {
                    var content = PiJson.Obj(delta, "content");
                    var text = content is not null && PiJson.Str(content, "type") == "text" ? PiJson.Str(content, "text") ?? "" : "";
                    if (text.Length == 0) return;
                    block["thinking"] = (PiJson.Str(block, "thinking") ?? "") + text;
                    EmitEvent(new ProviderEvent { Type = "thinking_delta", EventData = new JsonObject { ["type"] = "thinking_delta", ["contentIndex"] = contentIndex, ["delta"] = text }, Partial = new JsonObject() });
                }
                else if (dtype == "thought_signature" && PiJson.Str(block, "type") == "thinking")
                {
                    block["thinkingSignature"] = (PiJson.Str(block, "thinkingSignature") ?? "") + (PiJson.Str(delta, "signature") ?? "");
                }
                else if (dtype == "arguments_delta" && PiJson.Str(block, "type") == "toolCall")
                {
                    var raw = PiJson.Str(delta, "arguments");
                    if (raw is null || !toolArgs.TryGetValue(index, out var sb)) return;
                    sb.Append(raw);
                    block["arguments"] = TryParsePartial(sb.ToString());
                    EmitEvent(new ProviderEvent { Type = "toolcall_delta", EventData = new JsonObject { ["type"] = "toolcall_delta", ["contentIndex"] = contentIndex, ["delta"] = raw }, Partial = new JsonObject() });
                }
            }
            void StopStep(int index)
            {
                if (!blockMap.TryGetValue(index, out var contentIndex)) return;
                blockMap.Remove(index);
                var block = (JsonObject)blocksArr[contentIndex]!;
                var type = PiJson.Str(block, "type");
                if (type == "text")
                    EmitEvent(new ProviderEvent { Type = "text_end", EventData = new JsonObject { ["type"] = "text_end", ["contentIndex"] = contentIndex, ["content"] = PiJson.Str(block, "text") ?? "" }, Partial = new JsonObject() });
                else if (type == "thinking")
                    EmitEvent(new ProviderEvent { Type = "thinking_end", EventData = new JsonObject { ["type"] = "thinking_end", ["contentIndex"] = contentIndex, ["content"] = PiJson.Str(block, "thinking") ?? "" }, Partial = new JsonObject() });
                else if (type == "toolCall")
                {
                    toolArgs.Remove(index, out var sb);
                    var (args, err) = OpenAiCompletionsClient.ParseToolCallArguments(sb?.ToString());
                    block["arguments"] = args;
                    if (err is not null) block["argumentsError"] = err;
                    EmitEvent(new ProviderEvent { Type = "toolcall_end", EventData = new JsonObject { ["type"] = "toolcall_end", ["contentIndex"] = contentIndex, ["toolCall"] = block.DeepClone() }, Partial = new JsonObject() });
                }
            }

            var sse = SseReader.ReadAsync(response.Content, ct);
            await foreach (var payload in sse)
            {
                if (string.IsNullOrWhiteSpace(payload) || payload == "[DONE]") continue;
                var ev = PiJson.Parse(payload) as JsonObject;
                if (ev is null) continue;
                var eventType = PiJson.Str(ev, "event_type");
                if (eventType == "step.start" && PiJson.Obj(ev, "step") is { } step && PiJson.Long(ev, "index") is { } idx)
                    StartStep((int)idx, step);
                else if (eventType == "step.delta" && PiJson.Obj(ev, "delta") is { } delta && PiJson.Long(ev, "index") is { } didx)
                    DeltaStep((int)didx, delta);
                else if (eventType == "step.stop" && PiJson.Long(ev, "index") is { } sidx)
                    StopStep((int)sidx);
                else if (eventType == "interaction.completed" && PiJson.Obj(ev, "interaction") is { } interaction)
                {
                    if (string.IsNullOrEmpty(PiJson.Str(output, "responseId")) && PiJson.Str(interaction, "id") is { } iid)
                        output["responseId"] = iid;
                    if (PiJson.Obj(interaction, "usage") is { } usage)
                    {
                        long cached = PiJson.Long(usage, "total_cached_tokens") ?? 0;
                        long thought = PiJson.Long(usage, "total_thought_tokens") ?? 0;
                        var usageObj = new JsonObject
                        {
                            ["input"] = (PiJson.Long(usage, "total_input_tokens") ?? 0) - cached,
                            ["output"] = (PiJson.Long(usage, "total_output_tokens") ?? 0) + thought,
                            ["cacheRead"] = cached,
                            ["cacheWrite"] = 0,
                            ["reasoning"] = thought,
                            ["totalTokens"] = PiJson.Long(usage, "total_tokens") ?? 0,
                            ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0 },
                        };
                        Transcript.CalculateCost(model, usageObj);
                        output["usage"] = usageObj;
                    }
                    status = PiJson.Str(interaction, "status");
                    break;
                }
                else if (eventType == "error")
                {
                    throw new InvalidOperationException(PiJson.Str(PiJson.Obj(ev, "error"), "message") ?? "Google stream error");
                }
            }
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (status is null) throw new InvalidOperationException("Google stream ended before interaction.completed");
            output["rawStopReason"] = status;
            var reason = status switch { "completed" => "stop", "requires_action" => "toolUse", "incomplete" => "length", _ => "error" };
            if (reason == "error") throw new InvalidOperationException($"Interaction ended with status {status}");
            output["stopReason"] = reason;
            output["durationMs"] = (int)Math.Round(started.Elapsed.TotalMilliseconds);
            events.Add(new ProviderEvent
            {
                Type = "done",
                EventData = new JsonObject { ["type"] = "done", ["reason"] = reason },
                Partial = (JsonObject)output.DeepClone(),
                Final = (JsonObject)output.DeepClone(),
            });
        }
        catch (Exception ex)
        {
            var isAbort = ct.IsCancellationRequested || ex is OperationCanceledException;
            output["stopReason"] = isAbort ? "aborted" : "error";
            output["errorMessage"] = isAbort ? "Request was aborted" : ex.Message;
            output["durationMs"] = (int)Math.Round(started.Elapsed.TotalMilliseconds);
            events.Add(new ProviderEvent
            {
                Type = "error",
                EventData = new JsonObject { ["type"] = "error", ["reason"] = PiJson.Str(output, "stopReason") },
                Partial = (JsonObject)output.DeepClone(),
                Final = (JsonObject)output.DeepClone(),
            });
        }
    }
}
