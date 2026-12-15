using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

internal sealed class AnthropicCompat
{
    public bool SupportsEagerToolInputStreaming = true;
    public bool SupportsLongCacheRetention = true;
    public bool SendSessionAffinityHeaders;
    public string? SessionAffinityFormat;
    public bool SupportsCacheControlOnTools = true;
    public bool SupportsTemperature = true;
    public bool AllowEmptySignature;
    public bool SupportsStrictTools;
    public bool SupportsMidConvoSystemMessages;
    public bool SupportsMidConvoToolChanges;
    public bool SupportsMidConvoEffort;
    public bool SupportsMessageThreads;
    public bool ForceAdaptiveThinking;
    public JsonArray? AllowedFallbackModels;

    public static AnthropicCompat Resolve(ModelInfo model)
    {
        var isOpenRouter = model.Provider == "openrouter" || model.BaseUrl.Contains("openrouter.ai");
        var compat = new AnthropicCompat
        {
            SupportsEagerToolInputStreaming = true,
            SupportsLongCacheRetention = true,
            SendSessionAffinityHeaders = isOpenRouter,
            SessionAffinityFormat = isOpenRouter ? "openrouter" : null,
            SupportsCacheControlOnTools = true,
            SupportsTemperature = true,
            AllowEmptySignature = false,
            SupportsStrictTools = false,
            SupportsMidConvoSystemMessages = false,
            SupportsMidConvoToolChanges = false,
            SupportsMidConvoEffort = false,
            SupportsMessageThreads = model.BaseUrl.Contains("api.anthropic.com"),
        };
        if (model.Compat is { } c)
        {
            bool? B(string k) => PiJson.Bool(c, k);
            string? S(string k) => PiJson.Str(c, k);
            compat.SupportsEagerToolInputStreaming = B("supportsEagerToolInputStreaming") ?? compat.SupportsEagerToolInputStreaming;
            compat.SupportsLongCacheRetention = B("supportsLongCacheRetention") ?? compat.SupportsLongCacheRetention;
            compat.SendSessionAffinityHeaders = B("sendSessionAffinityHeaders") ?? compat.SendSessionAffinityHeaders;
            compat.SessionAffinityFormat = S("sessionAffinityFormat") ?? compat.SessionAffinityFormat;
            compat.SupportsCacheControlOnTools = B("supportsCacheControlOnTools") ?? compat.SupportsCacheControlOnTools;
            compat.SupportsTemperature = B("supportsTemperature") ?? compat.SupportsTemperature;
            compat.AllowEmptySignature = B("allowEmptySignature") ?? compat.AllowEmptySignature;
            compat.SupportsStrictTools = B("supportsStrictTools") ?? compat.SupportsStrictTools;
            compat.SupportsMidConvoSystemMessages = B("supportsMidConvoSystemMessages") ?? compat.SupportsMidConvoSystemMessages;
            compat.SupportsMidConvoToolChanges = B("supportsMidConvoToolChanges") ?? compat.SupportsMidConvoToolChanges;
            compat.SupportsMidConvoEffort = B("supportsMidConvoEffort") ?? compat.SupportsMidConvoEffort;
            compat.SupportsMessageThreads = B("supportsMessageThreads") ?? compat.SupportsMessageThreads;
            compat.ForceAdaptiveThinking = B("forceAdaptiveThinking") ?? compat.ForceAdaptiveThinking;
            compat.AllowedFallbackModels = PiJson.Arr(c, "allowedFallbackModels")?.DeepClone() as JsonArray;
        }
        return compat;
    }
}

public sealed class AnthropicMessagesClient : ILlmClient
{
    private static readonly string ClaudeCodeVersion = "2.1.322";
    private static readonly string[] ClaudeCodeTools = ["Read", "Write", "Edit", "Bash", "Grep", "Glob", "AskUserQuestion", "EnterPlanMode", "ExitPlanMode", "KillShell", "NotebookEdit", "Skill", "Task", "TaskOutput", "TodoWrite", "WebFetch", "WebSearch"];

    public async IAsyncEnumerable<ProviderEvent> StreamAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, [EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<ProviderEvent>();
        async Task ProduceAsync()
        {
            try { await StreamToEventsAsync(model, agentMessages, options, ct, channel.Writer); }
            catch (Exception ex) { channel.Writer.TryComplete(ex); return; }
            channel.Writer.TryComplete();
        }
        var producer = ProduceAsync();
        await foreach (var ev in channel.Reader.ReadAllAsync(CancellationToken.None)) yield return ev;
        await producer;
    }

    private async Task StreamToEventsAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, CancellationToken ct, ChannelWriter<ProviderEvent> writer)
    {
        void Write(ProviderEvent ev) => writer.TryWrite(ev);

        var compat = AnthropicCompat.Resolve(model);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var output = Transcript.CreateAssistantMessage(model, "pending");
        output.Remove("usage");
        output["usage"] = new JsonObject
        {
            ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0,
            ["totalTokens"] = 0,
            ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0 },
        };
        HttpResponseMessage? response = null;
        var errorStatus = 0;
        string? errorText = null;
        try
        {
            var apiKey = options.ApiKey;
            var hasAuthHeader = options.Headers is not null && options.Headers.Keys.Any(k => k.Equals("authorization", StringComparison.OrdinalIgnoreCase) || k.Equals("x-api-key", StringComparison.OrdinalIgnoreCase) || k.Equals("cf-aig-authorization", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(apiKey) && !hasAuthHeader)
                throw new InvalidOperationException($"No API key for provider: {model.Provider}");
            apiKey ??= hasAuthHeader ? "unused" : "";
            var isOAuth = apiKey.Contains("sk-ant-oat");
            var cacheRetention = options.CacheRetention ?? (options.Env?.TryGetValue("PI_CACHE_RETENTION", out var cr) == true && cr == "long" ? "long" : null) ?? "short";
            JsonObject? cacheControl = null;
            if (cacheRetention != "none")
            {
                cacheControl = new JsonObject { ["type"] = "ephemeral" };
                if (cacheRetention == "long" && compat.SupportsLongCacheRetention) cacheControl["ttl"] = "1h";
            }

            // Resolve simple options (clamp max tokens to context, thinking budget).
            var llmMessages = Transcript.ConvertToLlm(agentMessages);
            var collapsed = compat.SupportsMidConvoSystemMessages ? llmMessages : Transcript.CollapseSystemMessages(llmMessages);
            int maxTokens = options.MaxTokens ?? model.MaxTokens;
            var thinkingEnabled = false;
            var effort = (string?)null;
            int? thinkingBudgetTokens = null;
            if (!string.IsNullOrEmpty(options.Reasoning) && options.Reasoning != "off")
            {
                thinkingEnabled = true;
                if (compat.ForceAdaptiveThinking)
                {
                    var mapped = model.ThinkingLevelMap?[options.Reasoning] is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms : null;
                    effort = mapped ?? options.Reasoning switch { "minimal" or "low" => "low", "medium" => "medium", "high" => "high", _ => "high" };
                    var inputEstimate = Transcript.EstimateContextTokens(collapsed);
                    maxTokens = ClampMaxTokensToContext(model, inputEstimate, maxTokens);
                }
                else
                {
                    var level = options.Reasoning is "xhigh" or "max" ? "high" : options.Reasoning;
                    var defaultBudget = level switch { "minimal" => 1024, "low" => 2048, "medium" => 8192, "high" => 16384, _ => 8192 };
                    var budget = options.ThinkingBudgets is not null && PiJson.Long(options.ThinkingBudgets, level) is { } b ? (int)b : defaultBudget;
                    var ceiling = model.MaxTokens;
                    var baseMax = options.MaxTokens is { } requested ? Math.Min(requested + budget, model.MaxTokens) : ceiling;
                    var adjusted = baseMax;
                    if (adjusted <= budget) budget = Math.Min(budget, Math.Max(0, adjusted - 1024));
                    var inputEstimate = Transcript.EstimateContextTokens(collapsed);
                    maxTokens = ClampMaxTokensToContext(model, inputEstimate, adjusted);
                    thinkingBudgetTokens = Math.Min(budget, Math.Max(0, maxTokens - 1024));
                }
            }
            else
            {
                var inputEstimate = Transcript.EstimateContextTokens(collapsed);
                maxTokens = ClampMaxTokensToContext(model, inputEstimate, maxTokens);
            }

            var transform = Transcript.TransformMessages(collapsed, model, NormalizeToolCallId);
            var initialSystemMessage = transform.Count > 0 && PiJson.Str(transform[0], "role") == "system" ? transform[0] : null;
            var initialSystemText = initialSystemMessage is not null ? SystemPromptBuilder.GetSystemMessageText(initialSystemMessage) : "";
            var conversation = initialSystemMessage is not null ? transform.Skip(1).ToList() : transform;
            var claudeCodeToolNames = isOAuth;
            var currentTools = Transcript.GetCurrentTools(collapsed);
            var converted = ConvertMessages(conversation, claudeCodeToolNames, cacheControl, compat.AllowEmptySignature, currentTools);
            var betaFeatures = GetBetaFeatures(model, collapsed, options, isOAuth, compat);
            var parameters = new JsonObject
            {
                ["model"] = model.Id,
                ["messages"] = converted,
                ["max_tokens"] = maxTokens,
                ["stream"] = true,
            };

            if (isOAuth)
            {
                var sys = new JsonArray
                {
                    MakeTextBlock("You are Claude Code, Anthropic's official CLI for Claude.", cacheControl),
                };
                if (initialSystemText.Length > 0) sys.Add(MakeTextBlock(Transcript.SanitizeSurrogates(initialSystemText), cacheControl));
                parameters["system"] = sys;
            }
            else if (initialSystemText.Length > 0)
            {
                parameters["system"] = new JsonArray { MakeTextBlock(Transcript.SanitizeSurrogates(initialSystemText), cacheControl) };
            }
            if (options.Temperature is not null && !thinkingEnabled && !compat.SupportsMidConvoEffort && compat.SupportsTemperature)
                parameters["temperature"] = options.Temperature.Value;
            if (currentTools.Count > 0)
                parameters["tools"] = ConvertTools(currentTools, claudeCodeToolNames, compat, cacheControl);
            if (thinkingEnabled)
            {
                if (compat.SupportsMidConvoEffort)
                {
                    parameters["thinking"] = new JsonObject
                    {
                        ["type"] = "adaptive",
                        ["display"] = options.ThinkingDisplay ?? "summarized",
                        ["block_binding"] = new JsonObject { ["prefix_mismatch_behavior"] = "drop_block" },
                    };
                    parameters["output_config"] = new JsonObject { ["effort"] = "low" };
                }
                else if (compat.ForceAdaptiveThinking)
                {
                    parameters["thinking"] = new JsonObject { ["type"] = "adaptive", ["display"] = options.ThinkingDisplay ?? "summarized" };
                    if (!string.IsNullOrEmpty(effort)) parameters["output_config"] = new JsonObject { ["effort"] = effort };
                }
                else
                {
                    parameters["thinking"] = new JsonObject
                    {
                        ["type"] = "enabled",
                        ["budget_tokens"] = thinkingBudgetTokens is > 0 ? thinkingBudgetTokens.Value : 1024,
                        ["display"] = options.ThinkingDisplay ?? "summarized",
                    };
                }
            }
            if (options.Metadata is not null && PiJson.Str(options.Metadata, "user_id") is { } userId)
                parameters["metadata"] = new JsonObject { ["user_id"] = userId };
            if (!string.IsNullOrEmpty(options.ToolChoice))
                parameters["tool_choice"] = new JsonObject { ["type"] = options.ToolChoice };
            if (compat.AllowedFallbackModels is { Count: > 0 } fallbacks)
            {
                var arr = new JsonArray();
                foreach (var f in fallbacks.OfType<JsonObject>())
                    if (PiJson.Str(f, "model") is { } fm) arr.Add(new JsonObject { ["model"] = fm });
                if (arr.Count > 0) parameters["fallbacks"] = arr;
            }

            // Headers
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (isOAuth)
            {
                headers["accept"] = "application/json";
                headers["anthropic-dangerous-direct-browser-access"] = "true";
                headers["user-agent"] = $"claude-cli/{ClaudeCodeVersion}";
                headers["x-app"] = "cli";
            }
            else
            {
                foreach (var (k, v) in IdentityHeaders.ForTarget(model.Provider, model.BaseUrl)) headers[k] = v;
                headers["accept"] = "application/json";
                headers["anthropic-dangerous-direct-browser-access"] = "true";
                if (compat.SendSessionAffinityHeaders && options.SessionId is not null && cacheRetention != "none")
                {
                    var hn = compat.SessionAffinityFormat == "openrouter" ? "x-session-id" : "x-session-affinity";
                    headers[hn] = options.SessionId;
                }
            }
            if (model.Headers is not null)
                foreach (var (k, v) in model.Headers) headers[k] = v;
            if (options.Headers is not null)
                foreach (var (k, v) in options.Headers) headers[k] = v;
            headers["anthropic-version"] = headers.TryGetValue("anthropic-version", out var av) ? av : "2023-06-01";
            if (!isOAuth)
            {
                if (!headers.ContainsKey("x-api-key") && !headers.ContainsKey("authorization"))
                    headers["x-api-key"] = apiKey;
            }
            else if (!headers.ContainsKey("authorization")) headers["authorization"] = $"Bearer {apiKey}";
            headers["content-type"] = "application/json";
            if (betaFeatures.Count > 0) headers["anthropic-beta"] = string.Join(",", betaFeatures);

            var url = model.BaseUrl.TrimEnd('/') + "/v1/messages?beta=true";
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var json = PiJson.Stringify(parameters);
            response = await ProviderRetry.SendAsync(async attemptCt =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                foreach (var (k, v) in headers)
                {
                    if (k.Equals("content-type", StringComparison.OrdinalIgnoreCase)) continue;
                    req.Headers.TryAddWithoutValidation(k, v);
                }
                var bodyContent = new ByteArrayContent(new UTF8Encoding(false).GetBytes(json));
                bodyContent.Headers.TryAddWithoutValidation("Content-Type", "application/json");
                req.Content = bodyContent;
                using var headersCts = CancellationTokenSource.CreateLinkedTokenSource(attemptCt);
                if (options.TimeoutMs is { } timeoutMs && timeoutMs > 0) headersCts.CancelAfter(timeoutMs);
                try
                {
                    var sent = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headersCts.Token);
                    req.Dispose();
                    return sent;
                }
                catch (OperationCanceledException) when (!attemptCt.IsCancellationRequested)
                {
                    req.Dispose();
                    throw new ProviderTimeoutException("Request timed out.");
                }
                catch
                {
                    req.Dispose();
                    throw;
                }
            }, async (resp, failCt) =>
            {
                var body = await resp.Content.ReadAsStringAsync(failCt);
                errorStatus = (int)resp.StatusCode;
                string bodyText;
                if (string.IsNullOrWhiteSpace(body)) bodyText = $"{errorStatus} status code (no body)";
                else
                {
                    try { bodyText = $"{errorStatus} {PiJson.Stringify(PiJson.Parse(body))}"; }
                    catch { bodyText = $"{errorStatus} {body.Trim()}"; }
                }
                errorText = bodyText;
                return new ProviderHttpFailure(bodyText) { Status = errorStatus, Headers = ProviderRetry.HeaderDict(resp), Body = body };
            }, options, ct);
            errorStatus = 0;
            errorText = null;
            Write(new ProviderEvent { Type = "start", EventData = new JsonObject { ["type"] = "start" }, Partial = (JsonObject)output.DeepClone() });

            var blocks = (JsonArray)output["content"]!;
            var openBlocks = new Dictionary<int, (int ContentIndex, JsonObject Block, StringBuilder? Args)>();
            var stopReasonSet = false;
            await foreach (var data in SseReader.ReadAsync(response.Content, ct))
            {
                JsonObject? ev;
                try { ev = PiJson.Parse(data) as JsonObject; } catch { continue; }
                if (ev is null) continue;
                var type = PiJson.Str(ev, "type");
                if (type == "error")
                {
                    var err = PiJson.Obj(ev, "error");
                    throw new InvalidOperationException(PiJson.Str(err, "message") ?? PiJson.Stringify(err));
                }
                if (type == "message_start")
                {
                    var msg = PiJson.Obj(ev, "message") ?? new JsonObject();
                    if (PiJson.Str(msg, "id") is { Length: > 0 } mid)
                    {
                        output["responseId"] = mid;
                    }
                    if (PiJson.Str(msg, "model") is { Length: > 0 } rmodel && rmodel != model.Id)
                        output["responseModel"] = rmodel;
                    var u = PiJson.Obj(msg, "usage");
                    var usage = (JsonObject)output["usage"]!;
                    usage["input"] = PiJson.Long(u, "input_tokens") ?? 0;
                    usage["output"] = PiJson.Long(u, "output_tokens") ?? 0;
                    usage["cacheRead"] = PiJson.Long(u, "cache_read_input_tokens") ?? 0;
                    usage["cacheWrite"] = PiJson.Long(u, "cache_creation_input_tokens") ?? 0;
                    usage["cacheWrite1h"] = PiJson.Long(PiJson.Obj(u, "cache_creation"), "ephemeral_1h_input_tokens") ?? 0;
                    FinalizeAnthropicUsage(model, usage);
                }
                else if (type == "content_block_start")
                {
                    var index = (int)(PiJson.Long(ev, "index") ?? 0);
                    var cb = PiJson.Obj(ev, "content_block") ?? new JsonObject();
                    var cbType = PiJson.Str(cb, "type");
                    if (cbType == "text")
                    {
                        var block = new JsonObject { ["type"] = "text", ["text"] = PiJson.Str(cb, "text") ?? "" };
                        blocks.Add(block);
                        var ci = blocks.Count - 1;
                        openBlocks[index] = (ci, block, null);
                        Write(new ProviderEvent { Type = "text_start", EventData = new JsonObject { ["type"] = "text_start", ["contentIndex"] = ci }, Partial = (JsonObject)output.DeepClone() });
                    }
                    else if (cbType == "thinking")
                    {
                        var block = new JsonObject { ["type"] = "thinking", ["thinking"] = PiJson.Str(cb, "thinking") ?? "", ["thinkingSignature"] = PiJson.Str(cb, "signature") ?? "" };
                        blocks.Add(block);
                        var ci = blocks.Count - 1;
                        openBlocks[index] = (ci, block, null);
                        Write(new ProviderEvent { Type = "thinking_start", EventData = new JsonObject { ["type"] = "thinking_start", ["contentIndex"] = ci }, Partial = (JsonObject)output.DeepClone() });
                    }
                    else if (cbType == "redacted_thinking")
                    {
                        var block = new JsonObject { ["type"] = "thinking", ["thinking"] = "[Reasoning redacted]", ["thinkingSignature"] = PiJson.Str(cb, "data") ?? "", ["redacted"] = true };
                        blocks.Add(block);
                        var ci = blocks.Count - 1;
                        openBlocks[index] = (ci, block, null);
                        Write(new ProviderEvent { Type = "thinking_start", EventData = new JsonObject { ["type"] = "thinking_start", ["contentIndex"] = ci }, Partial = (JsonObject)output.DeepClone() });
                    }
                    else if (cbType == "tool_use")
                    {
                        var rawName = PiJson.Str(cb, "name") ?? "";
                        var block = new JsonObject
                        {
                            ["type"] = "toolCall",
                            ["id"] = PiJson.Str(cb, "id") ?? "",
                            ["name"] = claudeCodeToolNames ? FromClaudeCodeName(rawName, currentTools) : rawName,
                            ["arguments"] = (cb["input"] as JsonObject)?.DeepClone() ?? new JsonObject(),
                        };
                        blocks.Add(block);
                        var ci = blocks.Count - 1;
                        openBlocks[index] = (ci, block, new StringBuilder());
                        Write(new ProviderEvent
                        {
                            Type = "toolcall_start",
                            EventData = new JsonObject { ["type"] = "toolcall_start", ["contentIndex"] = ci, ["id"] = block["id"]?.DeepClone(), ["toolName"] = block["name"]?.DeepClone() },
                            Partial = (JsonObject)output.DeepClone(),
                        });
                    }
                }
                else if (type == "content_block_delta")
                {
                    var index = (int)(PiJson.Long(ev, "index") ?? 0);
                    if (!openBlocks.TryGetValue(index, out var open)) continue;
                    var delta = PiJson.Obj(ev, "delta") ?? new JsonObject();
                    var dtype = PiJson.Str(delta, "type");
                    if (dtype == "text_delta" && PiJson.Str(open.Block, "type") == "text")
                    {
                        var text = PiJson.Str(delta, "text") ?? "";
                        open.Block["text"] = (PiJson.Str(open.Block, "text") ?? "") + text;
                        Write(new ProviderEvent { Type = "text_delta", EventData = new JsonObject { ["type"] = "text_delta", ["contentIndex"] = open.ContentIndex, ["delta"] = text }, Partial = (JsonObject)output.DeepClone() });
                    }
                    else if (dtype == "thinking_delta" && PiJson.Str(open.Block, "type") == "thinking")
                    {
                        var thinking = PiJson.Str(delta, "thinking") ?? "";
                        open.Block["thinking"] = (PiJson.Str(open.Block, "thinking") ?? "") + thinking;
                        Write(new ProviderEvent { Type = "thinking_delta", EventData = new JsonObject { ["type"] = "thinking_delta", ["contentIndex"] = open.ContentIndex, ["delta"] = thinking }, Partial = (JsonObject)output.DeepClone() });
                    }
                    else if (dtype == "input_json_delta" && PiJson.Str(open.Block, "type") == "toolCall" && open.Args is not null)
                    {
                        var partial = PiJson.Str(delta, "partial_json") ?? "";
                        open.Args.Append(partial);
                        if (partial.Length > 0) open.Block["arguments"] = TryParsePartial(open.Args.ToString());
                        Write(new ProviderEvent { Type = "toolcall_delta", EventData = new JsonObject { ["type"] = "toolcall_delta", ["contentIndex"] = open.ContentIndex, ["delta"] = partial }, Partial = (JsonObject)output.DeepClone() });
                    }
                    else if (dtype == "signature_delta" && PiJson.Str(open.Block, "type") == "thinking")
                    {
                        open.Block["thinkingSignature"] = (PiJson.Str(open.Block, "thinkingSignature") ?? "") + (PiJson.Str(delta, "signature") ?? "");
                    }
                }
                else if (type == "content_block_stop")
                {
                    var index = (int)(PiJson.Long(ev, "index") ?? 0);
                    if (!openBlocks.Remove(index, out var open)) continue;
                    var btype = PiJson.Str(open.Block, "type");
                    if (btype == "text")
                        Write(new ProviderEvent { Type = "text_end", EventData = new JsonObject { ["type"] = "text_end", ["contentIndex"] = open.ContentIndex, ["content"] = PiJson.Str(open.Block, "text") ?? "" }, Partial = (JsonObject)output.DeepClone() });
                    else if (btype == "thinking")
                        Write(new ProviderEvent { Type = "thinking_end", EventData = new JsonObject { ["type"] = "thinking_end", ["contentIndex"] = open.ContentIndex, ["content"] = PiJson.Str(open.Block, "thinking") ?? "" }, Partial = (JsonObject)output.DeepClone() });
                    else if (btype == "toolCall" && open.Args is not null)
                    {
                        var raw = open.Args.ToString();
                        if (raw.Length > 0)
                        {
                            var (argsObj, err) = OpenAiCompletionsClient.ParseToolCallArguments(raw);
                            open.Block["arguments"] = argsObj;
                            if (err is not null) open.Block["argumentsError"] = err;
                        }
                        Write(new ProviderEvent { Type = "toolcall_end", EventData = new JsonObject { ["type"] = "toolcall_end", ["contentIndex"] = open.ContentIndex, ["toolCall"] = open.Block.DeepClone() }, Partial = (JsonObject)output.DeepClone() });
                    }
                }
                else if (type == "message_delta")
                {
                    var delta = PiJson.Obj(ev, "delta") ?? new JsonObject();
                    if (PiJson.Str(delta, "stop_reason") is { } sr)
                    {
                        output["rawStopReason"] = sr;
                        var mapped = MapStopReason(sr, PiJson.Obj(delta, "stop_details"));
                        output["stopReason"] = mapped.StopReason;
                        if (mapped.ErrorMessage is not null) output["errorMessage"] = mapped.ErrorMessage;
                        stopReasonSet = true;
                    }
                    var usage = (JsonObject)output["usage"]!;
                    if (PiJson.Obj(ev, "usage") is { } u)
                    {
                        if (PiJson.Long(u, "input_tokens") is { } it) usage["input"] = it;
                        if (PiJson.Long(u, "output_tokens") is { } ot) usage["output"] = ot;
                        if (PiJson.Long(u, "cache_read_input_tokens") is { } crt) usage["cacheRead"] = crt;
                        if (PiJson.Long(u, "cache_creation_input_tokens") is { } cct) usage["cacheWrite"] = cct;
                        if (PiJson.Long(PiJson.Obj(u, "cache_creation"), "ephemeral_1h_input_tokens") is { } c1) usage["cacheWrite1h"] = c1;
                        if (PiJson.Long(PiJson.Obj(u, "output_tokens_details"), "thinking_tokens") is { } tt) usage["reasoning"] = tt;
                    }
                    FinalizeAnthropicUsage(model, usage);
                }
            }
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (!stopReasonSet || PiJson.Str(output, "stopReason") == "pending")
                throw new InvalidOperationException("Anthropic stream ended without a stop reason");
            var stop = PiJson.Str(output, "stopReason");
            if (stop is "aborted" or "error")
                throw new InvalidOperationException(PiJson.Str(output, "errorMessage") ?? "An unknown error occurred");
            output["durationMs"] = (int)Math.Round(started.Elapsed.TotalMilliseconds);
            Write(new ProviderEvent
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
            output["errorMessage"] = isAbort ? "Request was aborted" : (errorStatus > 0 ? errorText : ProviderHelpers.NodeConnectionError(ex, "anthropic") ?? ex.Message);
            output["durationMs"] = (int)Math.Round(started.Elapsed.TotalMilliseconds);
            Write(new ProviderEvent
            {
                Type = "error",
                EventData = new JsonObject { ["type"] = "error", ["reason"] = PiJson.Str(output, "stopReason") },
                Partial = (JsonObject)output.DeepClone(),
                Final = (JsonObject)output.DeepClone(),
            });
        }
        finally
        {
            response?.Dispose();
        }
    }

    private static void FinalizeAnthropicUsage(ModelInfo model, JsonObject usage)
    {
        var input = PiJson.Long(usage, "input") ?? 0;
        var output = PiJson.Long(usage, "output") ?? 0;
        var cacheRead = PiJson.Long(usage, "cacheRead") ?? 0;
        var cacheWrite = PiJson.Long(usage, "cacheWrite") ?? 0;
        usage["totalTokens"] = input + output + cacheRead + cacheWrite;
        Transcript.CalculateCost(model, usage);
    }

    private static int ClampMaxTokensToContext(ModelInfo model, int inputEstimate, int maxTokens)
    {
        if (model.ContextWindow <= 0) return Math.Max(1, maxTokens);
        var margin = Math.Max(4096, (int)Math.Ceiling(inputEstimate * 0.15));
        var room = model.ContextWindow - inputEstimate - margin;
        if (room < 32768) room = Math.Min(32768, model.ContextWindow - inputEstimate - 4096);
        return Math.Min(maxTokens, Math.Max(1, room));
    }

    private static List<string> GetBetaFeatures(ModelInfo model, List<JsonObject> context, LlmRequestOptions options, bool isOAuth, AnthropicCompat compat)
    {
        string? configured = null;
        foreach (var headers in new[] { model.Headers, options.Headers })
        {
            if (headers is null) continue;
            foreach (var (k, v) in headers)
                if (k.Equals("anthropic-beta", StringComparison.OrdinalIgnoreCase)) configured = v;
        }
        if (configured is null && (model.Headers?.Keys.Any(k => k.Equals("anthropic-beta", StringComparison.OrdinalIgnoreCase)) == true || options.Headers?.Keys.Any(k => k.Equals("anthropic-beta", StringComparison.OrdinalIgnoreCase)) == true))
            return [];
        if (configured is not null)
            return configured.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).Distinct().ToList();
        var features = new List<string>();
        if (isOAuth) { features.Add("claude-code-20250219"); features.Add("oauth-2025-04-20"); }
        var tools = Transcript.GetCurrentTools(context);
        if (!compat.SupportsEagerToolInputStreaming && tools.Count > 0) features.Add("fine-grained-tool-streaming-2025-05-14");
        var thinkingOn = options.ThinkingEnabled || (options.Reasoning is not null and not "off");
        if (model.Reasoning && thinkingOn && (options.InterleavedThinking ?? true) && !compat.ForceAdaptiveThinking)
            features.Add("interleaved-thinking-2025-05-14");
        if (compat.AllowedFallbackModels is { Count: > 0 }) features.Add("server-side-fallback-2026-07-01");
        if (compat.SupportsMidConvoEffort) { features.Add("mid-conversation-output-config-2026-07-01"); features.Add("thinking-binding-controls-2026-08-01"); }
        return features.Distinct().ToList();
    }

    private static string NormalizeToolCallId(string id) =>
        Regex.Replace(id, "[^a-zA-Z0-9_-]", "_") is var s && s.Length > 64 ? s[..64] : s;

    private static string ToClaudeCodeName(string name)
    {
        var match = ClaudeCodeTools.FirstOrDefault(t => t.Equals(name, StringComparison.OrdinalIgnoreCase));
        return match ?? name;
    }

    private static string FromClaudeCodeName(string name, List<JsonObject> tools)
    {
        var match = tools.FirstOrDefault(t => (PiJson.Str(t, "name") ?? "").Equals(name, StringComparison.OrdinalIgnoreCase));
        return match is not null ? PiJson.Str(match, "name")! : name;
    }

    private static JsonObject MakeTextBlock(string text, JsonObject? cacheControl)
    {
        var o = new JsonObject { ["type"] = "text", ["text"] = text };
        if (cacheControl is not null) o["cache_control"] = cacheControl.DeepClone();
        return o;
    }

    private static string ConvertContentBlocks(JsonArray content)
    {
        var hasImages = content.OfType<JsonObject>().Any(b => PiJson.Str(b, "type") == "image");
        if (!hasImages)
            return Transcript.SanitizeSurrogates(string.Join("\n", content.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? "")));
        throw new InvalidOperationException("Anthropic image tool result conversion is handled by the caller");
    }

    private static JsonArray ConvertMessages(List<JsonObject> transformedMessages, bool claudeCodeToolNames, JsonObject? cacheControl, bool allowEmptySignature, List<JsonObject> currentTools)
    {
        var parameters = new JsonArray();
        for (var i = 0; i < transformedMessages.Count; i++)
        {
            var msg = transformedMessages[i];
            var role = PiJson.Str(msg, "role");
            if (role == "system")
            {
                var text = SystemPromptBuilder.RenderSystemMessageUpdate(msg);
                if (text.Length > 0)
                    parameters.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = Transcript.SanitizeSurrogates(text) }) });
            }
            else if (role == "user")
            {
                if (msg["content"] is JsonValue uv && uv.TryGetValue<string>(out var us))
                {
                    if (!string.IsNullOrWhiteSpace(us))
                        parameters.Add(new JsonObject { ["role"] = "user", ["content"] = Transcript.SanitizeSurrogates(us) });
                }
                else if (msg["content"] is JsonArray uarr)
                {
                    var blocks = new JsonArray();
                    foreach (var item in uarr.OfType<JsonObject>())
                    {
                        var type = PiJson.Str(item, "type");
                        if (type == "text")
                        {
                            var t = Transcript.SanitizeSurrogates(PiJson.Str(item, "text") ?? "");
                            if (t.Trim().Length == 0) continue;
                            blocks.Add(new JsonObject { ["type"] = "text", ["text"] = t });
                        }
                        else if (type == "image")
                        {
                            blocks.Add(new JsonObject
                            {
                                ["type"] = "image",
                                ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = PiJson.Str(item, "mimeType"), ["data"] = PiJson.Str(item, "data") },
                            });
                        }
                    }
                    if (blocks.Count == 0) continue;
                    parameters.Add(new JsonObject { ["role"] = "user", ["content"] = blocks });
                }
            }
            else if (role == "assistant")
            {
                var blocks = new JsonArray();
                foreach (var block in (msg["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var type = PiJson.Str(block, "type");
                    if (type == "text")
                    {
                        var t = Transcript.SanitizeSurrogates(PiJson.Str(block, "text") ?? "");
                        if (t.Trim().Length == 0) continue;
                        blocks.Add(new JsonObject { ["type"] = "text", ["text"] = t });
                    }
                    else if (type == "thinking")
                    {
                        if (PiJson.Bool(block, "redacted") == true)
                        {
                            blocks.Add(new JsonObject { ["type"] = "redacted_thinking", ["data"] = PiJson.Str(block, "thinkingSignature") ?? "" });
                            continue;
                        }
                        var sig = PiJson.Str(block, "thinkingSignature");
                        var hasSig = !string.IsNullOrWhiteSpace(sig);
                        var thinking = PiJson.Str(block, "thinking") ?? "";
                        if (thinking.Trim().Length == 0 && !hasSig) continue;
                        if (!hasSig)
                        {
                            if (allowEmptySignature) blocks.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = Transcript.SanitizeSurrogates(thinking), ["signature"] = "" });
                            else blocks.Add(new JsonObject { ["type"] = "text", ["text"] = Transcript.SanitizeSurrogates(thinking) });
                        }
                        else blocks.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = Transcript.SanitizeSurrogates(thinking), ["signature"] = sig });
                    }
                    else if (type == "toolCall")
                    {
                        var name = PiJson.Str(block, "name") ?? "";
                        blocks.Add(new JsonObject
                        {
                            ["type"] = "tool_use",
                            ["id"] = PiJson.Str(block, "id") ?? "",
                            ["name"] = claudeCodeToolNames ? ToClaudeCodeName(name) : name,
                            ["input"] = (PiJson.Obj(block, "arguments") ?? new JsonObject()).DeepClone(),
                        });
                    }
                }
                if (blocks.Count == 0) continue;
                parameters.Add(new JsonObject { ["role"] = "assistant", ["content"] = blocks });
            }
            else if (role == "toolResult")
            {
                var toolResults = new JsonArray();
                var errorImages = new JsonArray();
                var j = i;
                for (; j < transformedMessages.Count && PiJson.Str(transformedMessages[j], "role") == "toolResult"; j++)
                {
                    var toolMsg = transformedMessages[j];
                    var contentArr = toolMsg["content"] as JsonArray ?? new JsonArray();
                    JsonNode resultContent;
                    var hasImages = contentArr.OfType<JsonObject>().Any(b => PiJson.Str(b, "type") == "image");
                    var hasText = contentArr.OfType<JsonObject>().Any(b => PiJson.Str(b, "type") == "text" && !string.IsNullOrWhiteSpace(PiJson.Str(b, "text")));
                    if (!hasImages)
                    {
                        resultContent = Transcript.SanitizeSurrogates(string.Join("\n", contentArr.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? "")));
                    }
                    else
                    {
                        var blocks = new JsonArray();
                        foreach (var b in contentArr.OfType<JsonObject>())
                        {
                            if (PiJson.Str(b, "type") == "text") blocks.Add(new JsonObject { ["type"] = "text", ["text"] = Transcript.SanitizeSurrogates(PiJson.Str(b, "text") ?? "") });
                            else if (PiJson.Str(b, "type") == "image") blocks.Add(new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = PiJson.Str(b, "mimeType"), ["data"] = PiJson.Str(b, "data") } });
                        }
                        if (!blocks.OfType<JsonObject>().Any(b => PiJson.Str(b, "type") == "text"))
                            blocks.Insert(0, new JsonObject { ["type"] = "text", ["text"] = "(see attached image)" });
                        resultContent = blocks;
                    }
                    toolResults.Add(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = PiJson.Str(toolMsg, "toolCallId") ?? "",
                        ["content"] = resultContent,
                        ["is_error"] = PiJson.Bool(toolMsg, "isError") ?? false,
                    });
                }
                i = j - 1;
                var content = new JsonArray();
                foreach (var tr in toolResults) content.Add(tr?.DeepClone());
                foreach (var ei in errorImages) content.Add(ei?.DeepClone());
                parameters.Add(new JsonObject { ["role"] = "user", ["content"] = content });
            }
        }
        if (cacheControl is not null && parameters.Count > 0 && parameters[^1] is JsonObject last)
        {
            var lastRole = PiJson.Str(last, "role");
            if (lastRole is "user" or "system")
            {
                if (last["content"] is JsonArray content && content.Count > 0 && content[^1] is JsonObject lastBlock)
                {
                    var bt = PiJson.Str(lastBlock, "type");
                    if (bt is "text" or "image" or "tool_result" or "tool_addition" or "tool_removal")
                        lastBlock["cache_control"] = cacheControl.DeepClone();
                }
                else if (last["content"] is JsonValue cv && cv.TryGetValue<string>(out var cs))
                {
                    last["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = cs, ["cache_control"] = cacheControl.DeepClone() });
                }
            }
        }
        return parameters;
    }

    private static JsonArray ConvertTools(List<JsonObject> tools, bool claudeCodeToolNames, AnthropicCompat compat, JsonObject? cacheControl)
    {
        var arr = new JsonArray();
        for (var index = 0; index < tools.Count; index++)
        {
            var tool = tools[index];
            var strict = ConstrainedSampling.ResolveJsonSchemaStrict(tool, compat.SupportsStrictTools, IsAnthropicStrictUnsupportedKeyword);
            var parametersNode = ConstrainedSampling.GetJsonSchemaParameters(tool, strict);
            var parameters = parametersNode as JsonObject ?? new JsonObject();
            var legacyInputSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = (PiJson.Obj(parameters, "properties")?.DeepClone() ?? new JsonObject()),
                ["required"] = (PiJson.Arr(parameters, "required")?.DeepClone() ?? new JsonArray()),
            };
            foreach (var key in new[] { "additionalProperties", "$schema", "$defs", "definitions" })
                if (parameters.TryGetPropertyValue(key, out var value) && value is not null) legacyInputSchema[key] = value.DeepClone();
            JsonObject inputSchema;
            if (strict == true)
            {
                inputSchema = (JsonObject)parameters.DeepClone();
                foreach (var (k, v) in legacyInputSchema) inputSchema[k] = v?.DeepClone();
            }
            else inputSchema = legacyInputSchema;
            var name = PiJson.Str(tool, "name") ?? "";
            var def = new JsonObject
            {
                ["name"] = claudeCodeToolNames ? ToClaudeCodeName(name) : name,
                ["description"] = PiJson.Str(tool, "description") ?? "",
            };
            if (compat.SupportsEagerToolInputStreaming) def["eager_input_streaming"] = true;
            if (strict == true) def["strict"] = true;
            def["input_schema"] = inputSchema;
            if (cacheControl is not null && compat.SupportsCacheControlOnTools && index == tools.Count - 1)
                def["cache_control"] = cacheControl.DeepClone();
            arr.Add(def);
        }
        return arr;
    }

    private static readonly HashSet<string> AnthropicStrictUnsupportedKeywords =
    [
        "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "maxItems", "uniqueItems",
        "minContains", "maxContains", "minProperties", "maxProperties",
    ];

    private static readonly HashSet<string> AnthropicStrictStringFormats =
    [
        "date-time", "time", "date", "duration", "email", "hostname", "uri", "ipv4", "ipv6", "uuid",
    ];

    private static bool IsAnthropicStrictUnsupportedKeyword(string key, JsonNode? value)
    {
        if (AnthropicStrictUnsupportedKeywords.Contains(key)) return true;
        if (key == "minItems")
            return !(value is JsonValue v && ((v.TryGetValue<long>(out var l) && (l == 0 || l == 1)) || (v.TryGetValue<double>(out var d) && (d == 0 || d == 1))));
        if (key == "format")
            return !(value is JsonValue fv && fv.TryGetValue<string>(out var fs) && AnthropicStrictStringFormats.Contains(fs));
        return false;
    }

    private static (string StopReason, string? ErrorMessage) MapStopReason(string reason, JsonObject? stopDetails)
    {
        return reason switch
        {
            "end_turn" => ("stop", null),
            "max_tokens" => ("length", null),
            "tool_use" => ("toolUse", null),
            "refusal" => ("error", PiJson.Str(stopDetails, "explanation") ?? "The model refused to complete the request"),
            "pause_turn" => ("stop", null),
            "stop_sequence" => ("stop", null),
            "sensitive" => ("error", "Provider stopped with: sensitive"),
            _ => throw new InvalidOperationException($"Unhandled stop reason: {reason}"),
        };
    }

    private static JsonObject TryParsePartial(string raw)
    {
        try { return PiJson.Parse(raw) as JsonObject ?? new JsonObject(); } catch { return new JsonObject(); }
    }
}
