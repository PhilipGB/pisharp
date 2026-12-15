using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

public sealed class MistralConversationsClient : ILlmClient
{
    public async IAsyncEnumerable<ProviderEvent> StreamAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, [EnumeratorCancellation] CancellationToken ct)
    {
        var events = new List<ProviderEvent>();
        await StreamToEventsAsync(model, agentMessages, options, ct, events);
        foreach (var ev in events) yield return ev;
    }

    private static string DeriveToolCallId(string id, int attempt = 0)
    {
        var normalized = new string(id.Where(c => char.IsLetterOrDigit(c)).ToArray());
        if (attempt == 0 && normalized.Length == 9) return normalized;
        var seedBase = normalized.Length > 0 ? normalized : id;
        var seed = attempt == 0 ? seedBase : $"{seedBase}:{attempt}";
        var hash = new string(PiJson.ShortHash(seed).Where(c => char.IsLetterOrDigit(c)).ToArray());
        return hash[..Math.Min(9, hash.Length)];
    }

    private sealed class ToolCallIdNormalizer
    {
        private readonly Dictionary<string, string> _idMap = new();
        private readonly Dictionary<string, string> _reverseMap = new();
        public string Normalize(string id)
        {
            if (_idMap.TryGetValue(id, out var existing)) return existing;
            var attempt = 0;
            while (true)
            {
                var candidate = DeriveToolCallId(id, attempt);
                if (!_reverseMap.TryGetValue(candidate, out var owner) || owner == id)
                {
                    _idMap[id] = candidate;
                    _reverseMap[candidate] = id;
                    return candidate;
                }
                attempt++;
            }
        }
    }

    private static string Sanitize(string text) => Transcript.SanitizeSurrogates(text);

    private static string BuildToolResultText(string text, bool hasImages, bool supportsImages, bool isError)
    {
        var trimmed = text.Trim();
        var errorPrefix = isError ? "[tool error] " : "";
        if (trimmed.Length > 0)
        {
            var suffix = hasImages && !supportsImages ? "\n[tool image omitted: model does not support images]" : "";
            return $"{errorPrefix}{trimmed}{suffix}";
        }
        if (hasImages)
        {
            if (supportsImages) return isError ? "[tool error] (see attached image)" : "(see attached image)";
            return isError ? "[tool error] (image omitted: model does not support images)" : "(image omitted: model does not support images)";
        }
        return isError ? "[tool error] (no tool output)" : "(no tool output)";
    }

    private static JsonArray ToChatMessages(List<JsonObject> messages, bool supportsImages)
    {
        var result = new JsonArray();
        for (var index = 0; index < messages.Count; index++)
        {
            var msg = messages[index];
            var role = PiJson.Str(msg, "role");
            if (role == "system")
            {
                var text = index == 0 ? SystemPromptBuilder.GetSystemMessageText(msg) : SystemPromptBuilder.RenderSystemMessageUpdate(msg);
                if (text.Length > 0) result.Add(new JsonObject { ["role"] = "system", ["content"] = Sanitize(text) });
                continue;
            }
            if (role == "user")
            {
                if (msg["content"] is JsonValue uv && uv.TryGetValue<string>(out var us))
                {
                    result.Add(new JsonObject { ["role"] = "user", ["content"] = Sanitize(us) });
                    continue;
                }
                var itemsArr = msg["content"] as JsonArray ?? new JsonArray();
                var hadImages = itemsArr.OfType<JsonObject>().Any(x => PiJson.Str(x, "type") == "image");
                var content = new JsonArray();
                foreach (var item in itemsArr.OfType<JsonObject>())
                {
                    var type = PiJson.Str(item, "type");
                    if (type == "text") content.Add(new JsonObject { ["type"] = "text", ["text"] = Sanitize(PiJson.Str(item, "text") ?? "") });
                    else if (type == "image" && supportsImages)
                        content.Add(new JsonObject { ["type"] = "image_url", ["imageUrl"] = $"data:{PiJson.Str(item, "mimeType")};base64,{PiJson.Str(item, "data")}" });
                }
                if (content.Count > 0) result.Add(new JsonObject { ["role"] = "user", ["content"] = content });
                else if (hadImages && !supportsImages) result.Add(new JsonObject { ["role"] = "user", ["content"] = "(image omitted: model does not support images)" });
                continue;
            }
            if (role == "assistant")
            {
                var contentParts = new JsonArray();
                var toolCalls = new JsonArray();
                foreach (var block in (msg["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var type = PiJson.Str(block, "type");
                    if (type == "text")
                    {
                        var text = PiJson.Str(block, "text") ?? "";
                        if (text.Trim().Length > 0) contentParts.Add(new JsonObject { ["type"] = "text", ["text"] = Sanitize(text) });
                    }
                    else if (type == "thinking")
                    {
                        var thinking = PiJson.Str(block, "thinking") ?? "";
                        if (thinking.Trim().Length > 0)
                            contentParts.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = Sanitize(thinking) }) });
                    }
                    else if (type == "toolCall")
                    {
                        toolCalls.Add(new JsonObject
                        {
                            ["id"] = PiJson.Str(block, "id") ?? "",
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = PiJson.Str(block, "name") ?? "",
                                ["arguments"] = PiJson.Stringify(block["arguments"] ?? new JsonObject()),
                            },
                            ["index"] = 0,
                        });
                    }
                }
                var assistant = new JsonObject { ["role"] = "assistant", ["prefix"] = false };
                if (contentParts.Count > 0) assistant["content"] = contentParts;
                if (toolCalls.Count > 0) assistant["toolCalls"] = toolCalls;
                if (contentParts.Count > 0 || toolCalls.Count > 0) result.Add(assistant);
                continue;
            }
            var blocks = msg["content"] as JsonArray ?? new JsonArray();
            var textResult = string.Join("\n", blocks.OfType<JsonObject>().Where(x => PiJson.Str(x, "type") == "text").Select(x => Sanitize(PiJson.Str(x, "text") ?? "")));
            var hasImages = blocks.OfType<JsonObject>().Any(x => PiJson.Str(x, "type") == "image");
            var toolContent = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = BuildToolResultText(textResult, hasImages, supportsImages, PiJson.Bool(msg, "isError") == true) });
            if (supportsImages)
                foreach (var img in blocks.OfType<JsonObject>().Where(x => PiJson.Str(x, "type") == "image"))
                    toolContent.Add(new JsonObject { ["type"] = "image_url", ["imageUrl"] = $"data:{PiJson.Str(img, "mimeType")};base64,{PiJson.Str(img, "data")}" });
            result.Add(new JsonObject
            {
                ["role"] = "tool",
                ["toolCallId"] = PiJson.Str(msg, "toolCallId") ?? "",
                ["name"] = PiJson.Str(msg, "toolName") ?? "",
                ["content"] = toolContent,
            });
        }
        return result;
    }

    private sealed class MistralHttpException(int statusCode, string body, string statusText)
        : Exception(string.IsNullOrEmpty(statusText) ? $"Request failed with status {statusCode}" : statusText)
    {
        public int StatusCode { get; } = statusCode;
        public string Body { get; } = body;
    }

    private static JsonArray BuildMessagesWire(List<JsonObject> messages, bool supportsImages)
    {
        // Build directly using wire property names where needed.
        var chat = ToChatMessages(messages, supportsImages);
        foreach (var msg in chat.OfType<JsonObject>())
        {
            if (msg["toolCalls"] is JsonArray tcs) { msg["tool_calls"] = tcs.DeepClone(); msg.Remove("toolCalls"); }
            if (msg["toolCallId"] is not null) { msg["tool_call_id"] = msg["toolCallId"]?.DeepClone(); msg.Remove("toolCallId"); }
            if (msg["content"] is JsonArray content)
            {
                foreach (var chunk in content.OfType<JsonObject>())
                {
                    if (chunk["imageUrl"] is not null) { chunk["image_url"] = chunk["imageUrl"]?.DeepClone(); chunk.Remove("imageUrl"); }
                }
            }
        }
        return chat;
    }

    private async Task StreamToEventsAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, CancellationToken ct, List<ProviderEvent> events)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var output = Transcript.CreateAssistantMessage(model, "pending");
        try
        {
            if (string.IsNullOrEmpty(options.ApiKey)) throw new InvalidOperationException($"No API key for provider: {model.Provider}");
            var collapsed = Transcript.CollapseSystemMessages(agentMessages);
            var normalizer = new ToolCallIdNormalizer();
            var transformed = Transcript.TransformMessages(collapsed, model, id => normalizer.Normalize(id));
            var payload = new JsonObject
            {
                ["model"] = model.Id,
                ["stream"] = true,
                ["messages"] = BuildMessagesWire(transformed, model.Input.Contains("image")),
            };
            var currentTools = Transcript.GetCurrentTools(collapsed);
            if (currentTools.Count > 0)
            {
                var supportsStrict = model.Compat is not null && PiJson.Bool(model.Compat, "supportsStrictMode") == true;
                var tools = new JsonArray();
                foreach (var tool in currentTools)
                {
                    var strict = ConstrainedSampling.ResolveJsonSchemaStrict(tool, supportsStrict);
                    tools.Add(new JsonObject
                    {
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = PiJson.Str(tool, "name"),
                            ["description"] = PiJson.Str(tool, "description"),
                            ["parameters"] = ConstrainedSampling.GetJsonSchemaParameters(tool, strict) ?? new JsonObject(),
                            ["strict"] = strict ?? false,
                        },
                    });
                }
                payload["tools"] = tools;
            }
            if (options.Temperature is not null) payload["temperature"] = options.Temperature.Value;
            var maxTokens = options.MaxTokens ?? model.MaxTokens;
            if (maxTokens > 0) payload["maxTokens"] = maxTokens;
            if (!string.IsNullOrEmpty(options.ToolChoice)) payload["toolChoice"] = options.ToolChoice;
            var reasoning = options.Reasoning is null ? null : ThinkingLevels.Clamp(model, options.Reasoning);
            if (reasoning == "off") reasoning = null;
            if (model.Reasoning && model.ThinkingLevelMap is { } map)
            {
                if (reasoning is not null)
                {
                    var eff = PiJson.Str(map, reasoning) ?? "high";
                    payload["reasoningEffort"] = eff;
                }
                else if (PiJson.Str(map, "off") is { } offEff) payload["reasoningEffort"] = offEff;
            }
            else if (model.Reasoning && reasoning is not null) payload["promptMode"] = "reasoning";
            var cacheRetention = options.CacheRetention ??
                (options.Env?.TryGetValue("PI_CACHE_RETENTION", out var cr) == true ? cr : null);
            var sessionId = options.SessionId;
            if (cacheRetention != "none" && !string.IsNullOrEmpty(sessionId)) payload["promptCacheKey"] = sessionId;
            // Wire remaps camelCase keys.
            var wire = new JsonObject();
            foreach (var (k, v) in payload)
            {
                var target = k switch
                {
                    "maxTokens" => "max_tokens", "toolChoice" => "tool_choice",
                    "promptMode" => "prompt_mode", "reasoningEffort" => "reasoning_effort",
                    "promptCacheKey" => "prompt_cache_key", _ => k,
                };
                wire[target] = v?.DeepClone();
            }

            var headers = IdentityHeaders.ForTarget(model.Provider, model.BaseUrl);
            headers["accept"] = "text/event-stream";
            headers["authorization"] = $"Bearer {options.ApiKey}";
            headers["content-type"] = "application/json";
            if (model.Headers is not null) foreach (var (k, v) in model.Headers) headers[k] = v;
            if (options.Headers is not null) foreach (var (k, v) in options.Headers) headers[k] = v;
            var hasExplicitAffinity = (model.Headers?.Keys.Any(k => k.Equals("x-affinity", StringComparison.OrdinalIgnoreCase)) ?? false) ||
                (options.Headers?.Keys.Any(k => k.Equals("x-affinity", StringComparison.OrdinalIgnoreCase)) ?? false);
            if (cacheRetention != "none" && !string.IsNullOrEmpty(sessionId) && !hasExplicitAffinity)
                headers["x-affinity"] = sessionId;

            var baseUri = new Uri(model.BaseUrl);
            var basePath = baseUri.AbsolutePath.TrimEnd('/') + "/";
            var url = new Uri(new Uri(baseUri.GetLeftPart(UriPartial.Authority) + basePath), "v1/chat/completions").ToString();
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            foreach (var (k, v) in headers)
            {
                if (k.Equals("content-type", StringComparison.OrdinalIgnoreCase)) continue;
                request.Headers.TryAddWithoutValidation(k, v);
            }
            var content = new ByteArrayContent(new UTF8Encoding(false).GetBytes(PiJson.Stringify(wire)));
            content.Headers.TryAddWithoutValidation("content-type", "application/json");
            request.Content = content;
            var headerTimeoutMs = options.TimeoutMs ?? 60_000;
            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (headerTimeoutMs > 0) headerCts.CancelAfter(headerTimeoutMs);
            HttpResponseMessage response;
            try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException($"Mistral response headers timed out after {headerTimeoutMs}ms");
            }
            using var responseScope = response;
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                throw new MistralHttpException((int)response.StatusCode, body, response.ReasonPhrase ?? "");
            }
            events.Add(new ProviderEvent { Type = "start", EventData = new JsonObject { ["type"] = "start" }, Partial = (JsonObject)output.DeepClone() });
            JsonObject? currentBlock = null;
            var blocks = (JsonArray)output["content"]!;
            var toolCalls = new Dictionary<int, (int ContentIndex, JsonObject Block, string Raw)>();
            void FinishCurrentBlock(bool emit, List<ProviderEvent>? target = null)
            {
                if (currentBlock is null) return;
                var idx = blocks.IndexOf(currentBlock);
                var list = target ?? events;
                if (emit)
                {
                    if (PiJson.Str(currentBlock, "type") == "text")
                        list.Add(new ProviderEvent { Type = "text_end", EventData = new JsonObject { ["type"] = "text_end", ["contentIndex"] = idx, ["content"] = PiJson.Str(currentBlock, "text") ?? "" }, Partial = (JsonObject)output.DeepClone() });
                    else
                        list.Add(new ProviderEvent { Type = "thinking_end", EventData = new JsonObject { ["type"] = "thinking_end", ["contentIndex"] = idx, ["content"] = PiJson.Str(currentBlock, "thinking") ?? "" }, Partial = (JsonObject)output.DeepClone() });
                }
                currentBlock = null;
            }
            var sse = SseReader.ReadAsync(response.Content, ct);
            await foreach (var dataPayload in sse)
            {
                var text = dataPayload.Trim();
                if (text.Length == 0) continue;
                if (text == "[DONE]") break;
                JsonObject? chunk;
                try { chunk = PiJson.Parse(text) as JsonObject; }
                catch { throw new InvalidOperationException("Invalid Mistral streaming event"); }
                if (chunk is null || chunk["choices"] is not JsonArray) throw new InvalidOperationException("Invalid Mistral streaming event");
                var pending = new List<ProviderEvent>();
                if (string.IsNullOrEmpty(PiJson.Str(output, "responseId")) && PiJson.Str(chunk, "id") is { Length: > 0 } cid)
                    output["responseId"] = cid;
                if (PiJson.Obj(chunk, "usage") is { } chunkUsage)
                {
                    long prompt = PiJson.Long(chunkUsage, "prompt_tokens") ?? 0;
                    var details = PiJson.Obj(chunkUsage, "prompt_tokens_details") ?? PiJson.Obj(chunkUsage, "promptTokensDetails") ?? PiJson.Obj(chunkUsage, "prompt_token_details") ?? PiJson.Obj(chunkUsage, "promptTokenDetails");
                    long cachedRaw = PiJson.Long(details, "cached_tokens") ?? PiJson.Long(details, "cachedTokens") ?? PiJson.Long(chunkUsage, "num_cached_tokens") ?? PiJson.Long(chunkUsage, "numCachedTokens") ?? 0;
                    long cached = Math.Min(prompt, Math.Max(0, cachedRaw));
                    long input = Math.Max(0, prompt - cached);
                    long outputTokens = PiJson.Long(chunkUsage, "completion_tokens") ?? 0;
                    long total = PiJson.Long(chunkUsage, "total_tokens") ?? (input + outputTokens + cached);
                    var usage = PiJson.Obj(output, "usage")!;
                    usage["input"] = input;
                    usage["output"] = outputTokens;
                    usage["cacheRead"] = cached;
                    usage["cacheWrite"] = 0;
                    usage["totalTokens"] = total;
                    Transcript.CalculateCost(model, usage);
                }
                var choice = (PiJson.Arr(chunk, "choices") ?? new JsonArray()).OfType<JsonObject>().FirstOrDefault();
                if (choice is null) { events.AddRange(pending); continue; }
                if (PiJson.Str(choice, "finish_reason") is { Length: > 0 } fr)
                {
                    output["rawStopReason"] = fr;
                    if (fr == "stop") { output["stopReason"] = "stop"; output.Remove("errorMessage"); }
                    else if (fr is "length" or "model_length") { output["stopReason"] = "length"; output.Remove("errorMessage"); }
                    else if (fr == "tool_calls") { output["stopReason"] = "toolUse"; output.Remove("errorMessage"); }
                    else { output["stopReason"] = "error"; output["errorMessage"] = $"Provider stopped with: {fr}"; }
                }
                var delta = PiJson.Obj(choice, "delta") ?? new JsonObject();
                if (delta["content"] is not null)
                {
                    var items = delta["content"] is JsonValue dv && dv.TryGetValue<string>(out var dstr)
                        ? new List<JsonNode?> { JsonValue.Create(dstr) }
                        : (delta["content"] as JsonArray)?.ToList() ?? new List<JsonNode?>();
                    foreach (var item in items)
                    {
                        if (item is JsonValue sv && sv.TryGetValue<string>(out var s))
                        {
                            var textDelta = Sanitize(s);
                            if (textDelta.Length == 0) continue;
                            if (currentBlock is null || PiJson.Str(currentBlock, "type") != "text")
                            {
                                FinishCurrentBlock(true, pending);
                                currentBlock = new JsonObject { ["type"] = "text", ["text"] = "" };
                                blocks.Add(currentBlock);
                                pending.Add(new ProviderEvent { Type = "text_start", EventData = new JsonObject { ["type"] = "text_start", ["contentIndex"] = blocks.Count - 1 }, Partial = (JsonObject)output.DeepClone() });
                            }
                            currentBlock!["text"] = (PiJson.Str(currentBlock, "text") ?? "") + textDelta;
                            pending.Add(new ProviderEvent { Type = "text_delta", EventData = new JsonObject { ["type"] = "text_delta", ["contentIndex"] = blocks.IndexOf(currentBlock), ["delta"] = textDelta }, Partial = (JsonObject)output.DeepClone() });
                            continue;
                        }
                        if (item is JsonObject cio)
                        {
                            var type = PiJson.Str(cio, "type");
                            if (type == "thinking")
                            {
                                var dt = string.Concat((PiJson.Arr(cio, "thinking") ?? new JsonArray()).OfType<JsonObject>().Select(p => PiJson.Str(p, "text") ?? ""));
                                var td = Sanitize(dt);
                                if (td.Length == 0) continue;
                                if (currentBlock is null || PiJson.Str(currentBlock, "type") != "thinking")
                                {
                                    FinishCurrentBlock(true, pending);
                                    currentBlock = new JsonObject { ["type"] = "thinking", ["thinking"] = "" };
                                    blocks.Add(currentBlock);
                                    pending.Add(new ProviderEvent { Type = "thinking_start", EventData = new JsonObject { ["type"] = "thinking_start", ["contentIndex"] = blocks.Count - 1 }, Partial = (JsonObject)output.DeepClone() });
                                }
                                currentBlock!["thinking"] = (PiJson.Str(currentBlock, "thinking") ?? "") + td;
                                pending.Add(new ProviderEvent { Type = "thinking_delta", EventData = new JsonObject { ["type"] = "thinking_delta", ["contentIndex"] = blocks.IndexOf(currentBlock), ["delta"] = td }, Partial = (JsonObject)output.DeepClone() });
                                continue;
                            }
                            if (type == "text")
                            {
                                var td = Sanitize(PiJson.Str(cio, "text") ?? "");
                                if (td.Length == 0) continue;
                                if (currentBlock is null || PiJson.Str(currentBlock, "type") != "text")
                                {
                                    FinishCurrentBlock(true, pending);
                                    currentBlock = new JsonObject { ["type"] = "text", ["text"] = "" };
                                    blocks.Add(currentBlock);
                                    pending.Add(new ProviderEvent { Type = "text_start", EventData = new JsonObject { ["type"] = "text_start", ["contentIndex"] = blocks.Count - 1 }, Partial = (JsonObject)output.DeepClone() });
                                }
                                currentBlock!["text"] = (PiJson.Str(currentBlock, "text") ?? "") + td;
                                pending.Add(new ProviderEvent { Type = "text_delta", EventData = new JsonObject { ["type"] = "text_delta", ["contentIndex"] = blocks.IndexOf(currentBlock), ["delta"] = td }, Partial = (JsonObject)output.DeepClone() });
                            }
                        }
                    }
                }
                foreach (var tc in (PiJson.Arr(delta, "tool_calls") ?? new JsonArray()).OfType<JsonObject>())
                {
                    if (currentBlock is not null) { FinishCurrentBlock(true, pending); currentBlock = null; }
                    var rawId = PiJson.Str(tc, "id");
                    var callId = !string.IsNullOrEmpty(rawId) && rawId != "null" ? rawId : DeriveToolCallId($"toolcall:{PiJson.Long(tc, "index") ?? 0}");
                    var key = (int)(PiJson.Long(tc, "index") ?? 0);
                    if (!toolCalls.TryGetValue(key, out var open))
                    {
                        var block = new JsonObject { ["type"] = "toolCall", ["id"] = callId, ["name"] = PiJson.Str(PiJson.Obj(tc, "function"), "name") ?? "", ["arguments"] = new JsonObject() };
                        blocks.Add(block);
                        open = (blocks.Count - 1, block, "");
                        toolCalls[key] = open;
                        pending.Add(new ProviderEvent { Type = "toolcall_start", EventData = new JsonObject { ["type"] = "toolcall_start", ["contentIndex"] = open.ContentIndex }, Partial = (JsonObject)output.DeepClone() });
                    }
                    var fnArgs = PiJson.Obj(tc, "function")?["arguments"];
                    var argsDelta = fnArgs is JsonValue av && av.TryGetValue<string>(out var astr) ? astr : PiJson.Stringify(fnArgs ?? new JsonObject());
                    var newRaw = open.Raw + argsDelta;
                    open = (open.ContentIndex, open.Block, newRaw);
                    toolCalls[key] = open;
                    open.Block["arguments"] = TryParsePartial(newRaw);
                    pending.Add(new ProviderEvent { Type = "toolcall_delta", EventData = new JsonObject { ["type"] = "toolcall_delta", ["contentIndex"] = open.ContentIndex, ["delta"] = argsDelta }, Partial = (JsonObject)output.DeepClone() });
                }
                events.AddRange(pending);
            }
            FinishCurrentBlock(true);
            foreach (var open in toolCalls.Values)
            {
                var parsed = OpenAiCompletionsClient.ParseToolCallArguments(open.Raw);
                open.Block["arguments"] = parsed.Arguments;
                if (parsed.Error is not null) open.Block["argumentsError"] = parsed.Error;
                events.Add(new ProviderEvent
                {
                    Type = "toolcall_end",
                    EventData = new JsonObject { ["type"] = "toolcall_end", ["contentIndex"] = open.ContentIndex, ["toolCall"] = open.Block.DeepClone() },
                    Partial = (JsonObject)output.DeepClone(),
                });
            }
            if (PiJson.Str(output, "stopReason") == "pending")
                throw new InvalidOperationException("Mistral stream ended without a finish reason");
            if (PiJson.Str(output, "stopReason") is "aborted" or "error")
                throw new InvalidOperationException(PiJson.Str(output, "errorMessage") ?? "An unknown error occurred");
            output["durationMs"] = (int)Math.Round(started.Elapsed.TotalMilliseconds);
            events.Add(new ProviderEvent
            {
                Type = "done",
                EventData = new JsonObject { ["type"] = "done", ["reason"] = PiJson.Str(output, "stopReason") },
                Partial = (JsonObject)output.DeepClone(),
                Final = (JsonObject)output.DeepClone(),
            });
        }
        catch (Exception ex)
        {
            var isAbort = ct.IsCancellationRequested || ex is OperationCanceledException;
            output["stopReason"] = isAbort ? "aborted" : "error";
            if (isAbort) output["errorMessage"] = "Request was aborted";
            else if (ex is MistralHttpException he && !string.IsNullOrEmpty(he.Body))
            {
                var bodyText = he.Body.Trim();
                if (bodyText.Length > 4000) bodyText = bodyText[..4000] + $"... [truncated {he.Body.Trim().Length - 4000} chars]";
                output["errorMessage"] = $"Mistral API error ({he.StatusCode}): {bodyText}";
            }
            else if (ex is MistralHttpException he2)
                output["errorMessage"] = $"Mistral API error ({he2.StatusCode}): {he2.Message}";
            else output["errorMessage"] = ProviderHelpers.NodeConnectionError(ex, "mistral") ?? ex.Message;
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

    private static JsonObject TryParsePartial(string raw)
    {
        try { return PiJson.Parse(raw) as JsonObject ?? new JsonObject(); }
        catch
        {
            try
            {
                var attempt = raw.TrimEnd();
                if (attempt.StartsWith('{'))
                {
                    var inString = false;
                    var escape = false;
                    var depth = 0;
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
}
