using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

internal sealed class PiMessagesResponseException(string message, string? code, JsonObject details) : Exception(message)
{
    public string? Code { get; } = code;
    public JsonObject Details { get; } = details;
}

public sealed class PiMessagesClient : ILlmClient
{
    public async IAsyncEnumerable<ProviderEvent> StreamAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, [EnumeratorCancellation] CancellationToken ct)
    {
        var events = new List<ProviderEvent>();
        await StreamToEventsAsync(model, agentMessages, options, ct, events);
        foreach (var ev in events) yield return ev;
    }

    private static JsonObject CreateEmptyUsage() => Transcript.CreateEmptyUsage();

    private async Task StreamToEventsAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, CancellationToken ct, List<ProviderEvent> events)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var partial = Transcript.CreateAssistantMessage(model, "pending");
        PiMessagesResponseException? responseException = null;
        try
        {
            if (string.IsNullOrEmpty(options.ApiKey))
                throw new InvalidOperationException($"No API key provided for provider \"{model.Provider}\"");
            var payload = new JsonObject
            {
                ["model"] = model.Id,
                ["context"] = new JsonObject
                {
                    ["messages"] = new JsonArray(agentMessages.Select(m => (JsonNode?)m.DeepClone()).ToArray()),
                },
            };
            var opts = new JsonObject();
            if (options.Temperature is not null) opts["temperature"] = options.Temperature.Value;
            if (options.MaxTokens is not null) opts["maxTokens"] = options.MaxTokens.Value;
            if (!string.IsNullOrEmpty(options.Reasoning)) opts["reasoning"] = options.Reasoning;
            var cacheRetention = options.CacheRetention ??
                (options.Env?.TryGetValue("PI_CACHE_RETENTION", out var cr) == true && cr == "long" ? "long" : null);
            if (!string.IsNullOrEmpty(cacheRetention)) opts["cacheRetention"] = cacheRetention;
            if (!string.IsNullOrEmpty(options.SessionId)) opts["sessionId"] = options.SessionId;
            if (!string.IsNullOrEmpty(options.ToolChoice)) opts["toolChoice"] = options.ToolChoice;
            payload["options"] = opts;

            var headers = IdentityHeaders.ForTarget(model.Provider, model.BaseUrl);
            headers["authorization"] = $"Bearer {options.ApiKey}";
            headers["accept"] = "text/event-stream";
            headers["content-type"] = "application/json";
            if (options.Headers is not null)
                foreach (var (k, v) in options.Headers) headers[k] = v;

            var url = model.BaseUrl.TrimEnd('/') + "/messages";
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            foreach (var (k, v) in headers)
            {
                if (k.Equals("content-type", StringComparison.OrdinalIgnoreCase)) continue;
                request.Headers.TryAddWithoutValidation(k, v);
            }
            var content = new ByteArrayContent(new UTF8Encoding(false).GetBytes(PiJson.Stringify(payload)));
            content.Headers.TryAddWithoutValidation("content-type", "application/json");
            request.Content = content;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                var errorBody = TryParseErrorBody(body);
                var errObj = PiJson.Obj(errorBody, "error");
                var message = PiJson.Str(errObj, "message");
                var code = PiJson.Str(errObj, "code");
                var suffix = message ?? body;
                var codeSuffix = !string.IsNullOrEmpty(code) ? $" ({code})" : "";
                var errorMessage = $"{(int)response.StatusCode} {response.ReasonPhrase}: {suffix}{codeSuffix}";
                var details = new JsonObject
                {
                    ["version"] = 1,
                    ["provider"] = model.Provider,
                    ["model"] = model.Id,
                    ["url"] = url,
                    ["status"] = (int)response.StatusCode,
                    ["statusText"] = response.ReasonPhrase,
                };
                if (errObj is not null) details["error"] = errObj.DeepClone();
                else if (errorBody is null) details["body"] = body.Length > 8192 ? body[..8192] + "…" : body;
                details["timestampMs"] = PiJson.NowMs();
                responseException = new PiMessagesResponseException(errorMessage, code, details);
                throw responseException;
            }
            var sse = SseReader.ReadAsync(response.Content, ct);
            await foreach (var dataPayload in sse)
            {
                var text = dataPayload.Trim();
                if (text.Length == 0 || text == "[DONE]") continue;
                JsonObject? ev;
                try { ev = PiJson.Parse(text) as JsonObject; }
                catch { continue; }
                if (ev is null) continue;

                // Validate contentIndex like reference.
                if (ev.TryGetPropertyValue("contentIndex", out var indexNode))
                {
                    var evType = PiJson.Str(ev, "type") ?? "";
                    var isStart = evType.EndsWith("_start", StringComparison.Ordinal);
                    var limit = isStart ? (partial["content"] as JsonArray)!.Count : (partial["content"] as JsonArray)!.Count - 1;
                    var valid = indexNode is JsonValue iv && iv.TryGetValue<int>(out var intIndex) && intIndex >= 0 && intIndex <= limit;
                    if (!valid)
                        throw new InvalidOperationException($"Invalid contentIndex {PiJson.Stringify(indexNode)} in pi-messages {evType} event");
                }

                var type = PiJson.Str(ev, "type") ?? "";
                var blocks = (JsonArray)partial["content"]!;
                if (type == "done")
                {
                    partial["stopReason"] = PiJson.Str(ev, "reason");
                    if (ev["usage"] is JsonObject usage) partial["usage"] = usage.DeepClone();
                    if (PiJson.Str(ev, "responseId") is { } rid) partial["responseId"] = rid;
                    if (PiJson.Str(ev, "responseModel") is { } rmodel) partial["responseModel"] = rmodel;
                    if (PiJson.Str(ev, "providerThinkingLevel") is { } ptl) partial["providerThinkingLevel"] = ptl;
                    if (PiJson.Obj(ev, "rewrite") is { } rewrite) AppendDiagnostic(partial, "pi_messages_rewrite", rewrite.DeepClone());
                    partial["durationMs"] = (int)Math.Round(started.Elapsed.TotalMilliseconds);
                    events.Add(new ProviderEvent
                    {
                        Type = "done",
                        EventData = new JsonObject { ["type"] = "done", ["reason"] = PiJson.Str(ev, "reason"), ["message"] = partial.DeepClone() },
                        Partial = (JsonObject)partial.DeepClone(),
                        Final = (JsonObject)partial.DeepClone(),
                    });
                    return;
                }
                if (type == "error")
                {
                    partial["stopReason"] = PiJson.Str(ev, "reason");
                    if (ev["usage"] is JsonObject usage) partial["usage"] = usage.DeepClone();
                    if (PiJson.Str(ev, "errorMessage") is { } em) partial["errorMessage"] = em;
                    if (PiJson.Str(ev, "responseId") is { } rid) partial["responseId"] = rid;
                    if (PiJson.Str(ev, "responseModel") is { } rmodel) partial["responseModel"] = rmodel;
                    if (PiJson.Str(ev, "providerThinkingLevel") is { } ptl) partial["providerThinkingLevel"] = ptl;
                    partial["durationMs"] = (int)Math.Round(started.Elapsed.TotalMilliseconds);
                    events.Add(new ProviderEvent
                    {
                        Type = "error",
                        EventData = new JsonObject { ["type"] = "error", ["reason"] = PiJson.Str(ev, "reason") },
                        Partial = (JsonObject)partial.DeepClone(),
                        Final = (JsonObject)partial.DeepClone(),
                    });
                    return;
                }
                if (type == "start")
                {
                    events.Add(new ProviderEvent { Type = "start", EventData = new JsonObject { ["type"] = "start" }, Partial = (JsonObject)partial.DeepClone() });
                    continue;
                }
                var idx = (int)(PiJson.Long(ev, "contentIndex") ?? 0);
                if (type == "text_start")
                {
                    while (blocks.Count <= idx) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = "" });
                    blocks[idx] = new JsonObject { ["type"] = "text", ["text"] = "" };
                    events.Add(new ProviderEvent { Type = "text_start", EventData = new JsonObject { ["type"] = "text_start", ["contentIndex"] = idx }, Partial = (JsonObject)partial.DeepClone() });
                }
                else if (type == "text_delta")
                {
                    var delta = PiJson.Str(ev, "delta") ?? "";
                    var block = blocks[idx] as JsonObject;
                    block!["text"] = (PiJson.Str(block, "text") ?? "") + delta;
                    events.Add(new ProviderEvent { Type = "text_delta", EventData = new JsonObject { ["type"] = "text_delta", ["contentIndex"] = idx, ["delta"] = delta }, Partial = (JsonObject)partial.DeepClone() });
                }
                else if (type == "text_end")
                {
                    var block = blocks[idx] as JsonObject;
                    var textValue = PiJson.Str(ev, "content") ?? "";
                    block!["text"] = textValue;
                    if (PiJson.Str(ev, "contentSignature") is { } sig) block["textSignature"] = sig;
                    else block.Remove("textSignature");
                    var data = new JsonObject { ["type"] = "text_end", ["contentIndex"] = idx, ["content"] = textValue };
                    if (PiJson.Str(ev, "contentSignature") is { } sig2) data["contentSignature"] = sig2;
                    events.Add(new ProviderEvent { Type = "text_end", EventData = data, Partial = (JsonObject)partial.DeepClone() });
                }
                else if (type == "thinking_start")
                {
                    while (blocks.Count <= idx) blocks.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = "" });
                    blocks[idx] = new JsonObject { ["type"] = "thinking", ["thinking"] = "" };
                    events.Add(new ProviderEvent { Type = "thinking_start", EventData = new JsonObject { ["type"] = "thinking_start", ["contentIndex"] = idx }, Partial = (JsonObject)partial.DeepClone() });
                }
                else if (type == "thinking_delta")
                {
                    var delta = PiJson.Str(ev, "delta") ?? "";
                    var block = blocks[idx] as JsonObject;
                    block!["thinking"] = (PiJson.Str(block, "thinking") ?? "") + delta;
                    events.Add(new ProviderEvent { Type = "thinking_delta", EventData = new JsonObject { ["type"] = "thinking_delta", ["contentIndex"] = idx, ["delta"] = delta }, Partial = (JsonObject)partial.DeepClone() });
                }
                else if (type == "thinking_end")
                {
                    var block = blocks[idx] as JsonObject;
                    var thinkingValue = PiJson.Str(ev, "content") ?? "";
                    block!["thinking"] = thinkingValue;
                    if (PiJson.Str(ev, "contentSignature") is { } sig) block["thinkingSignature"] = sig;
                    else block.Remove("thinkingSignature");
                    if (PiJson.Bool(ev, "redacted") is { } redacted) block["redacted"] = redacted;
                    var data = new JsonObject { ["type"] = "thinking_end", ["contentIndex"] = idx, ["content"] = thinkingValue };
                    if (PiJson.Str(ev, "contentSignature") is { } sig2) data["contentSignature"] = sig2;
                    if (PiJson.Bool(ev, "redacted") is { } red2) data["redacted"] = red2;
                    events.Add(new ProviderEvent { Type = "thinking_end", EventData = data, Partial = (JsonObject)partial.DeepClone() });
                }
                else if (type == "toolcall_start")
                {
                    while (blocks.Count <= idx) blocks.Add(new JsonObject { ["type"] = "toolCall", ["id"] = "", ["name"] = "", ["arguments"] = new JsonObject() });
                    blocks[idx] = new JsonObject
                    {
                        ["type"] = "toolCall",
                        ["id"] = PiJson.Str(ev, "id") ?? "",
                        ["name"] = PiJson.Str(ev, "toolName") ?? "",
                        ["arguments"] = new JsonObject(),
                    };
                    events.Add(new ProviderEvent
                    {
                        Type = "toolcall_start",
                        EventData = new JsonObject
                        {
                            ["type"] = "toolcall_start", ["contentIndex"] = idx,
                            ["id"] = PiJson.Str(ev, "id") ?? "", ["toolName"] = PiJson.Str(ev, "toolName") ?? "",
                        },
                        Partial = (JsonObject)partial.DeepClone(),
                    });
                }
                else if (type == "toolcall_delta")
                {
                    var delta = PiJson.Str(ev, "delta") ?? "";
                    var block = blocks[idx] as JsonObject;
                    var raw = (PiJson.Str(block, "_argsRaw") ?? "") + delta;
                    block!["_argsRaw"] = raw;
                    block["arguments"] = TryParsePartial(raw);
                    events.Add(new ProviderEvent { Type = "toolcall_delta", EventData = new JsonObject { ["type"] = "toolcall_delta", ["contentIndex"] = idx, ["delta"] = delta }, Partial = (JsonObject)partial.DeepClone() });
                }
                else if (type == "toolcall_end")
                {
                    var block = blocks[idx] as JsonObject;
                    if (ev["toolCall"] is JsonObject tc)
                    {
                        foreach (var (k, v) in tc) block![k] = v?.DeepClone();
                    }
                    block!.Remove("_argsRaw");
                    var data = new JsonObject
                    {
                        ["type"] = "toolcall_end", ["contentIndex"] = idx,
                        ["toolCall"] = block.DeepClone(),
                    };
                    events.Add(new ProviderEvent { Type = "toolcall_end", EventData = data, Partial = (JsonObject)partial.DeepClone() });
                }
            }
            throw new InvalidOperationException($"{model.Provider} stream ended without a terminal event");
        }
        catch (Exception ex)
        {
            var aborted = ct.IsCancellationRequested || ex is OperationCanceledException;
            var reason = aborted ? "aborted" : "error";
            var assistant = new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = new JsonArray(),
                ["api"] = model.Api,
                ["provider"] = model.Provider,
                ["model"] = model.Id,
                ["usage"] = CreateEmptyUsage(),
                ["stopReason"] = reason,
                ["errorMessage"] = aborted ? "Request was aborted" : ex.Message,
                ["timestamp"] = PiJson.NowMs(),
            };
            if (!aborted && responseException is not null)
            {
                var errorObj = new JsonObject
                {
                    ["name"] = "PiMessagesResponseError",
                    ["message"] = responseException.Message,
                };
                if (!string.IsNullOrEmpty(responseException.Code)) errorObj["code"] = responseException.Code;
                var diagnostics = new JsonArray(new JsonObject
                {
                    ["type"] = "pi_messages_response_failure",
                    ["timestamp"] = PiJson.NowMs(),
                    ["error"] = errorObj,
                    ["details"] = responseException.Details.DeepClone(),
                });
                assistant["diagnostics"] = diagnostics;
            }
            assistant["durationMs"] = (int)Math.Round(started.Elapsed.TotalMilliseconds);
            events.Add(new ProviderEvent
            {
                Type = "error",
                EventData = new JsonObject { ["type"] = "error", ["reason"] = reason },
                Partial = (JsonObject)assistant.DeepClone(),
                Final = (JsonObject)assistant.DeepClone(),
            });
        }
    }

    private static void AppendDiagnostic(JsonObject message, string type, JsonNode? details)
    {
        var diagnostics = message["diagnostics"] as JsonArray ?? new JsonArray();
        diagnostics.Add(new JsonObject { ["type"] = type, ["timestamp"] = PiJson.NowMs(), ["details"] = details });
        message["diagnostics"] = diagnostics;
    }

    private static JsonObject? TryParseErrorBody(string body)
    {
        try
        {
            var parsed = PiJson.Parse(body) as JsonObject;
            return parsed?["error"] is JsonObject ? parsed : null;
        }
        catch { return null; }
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
