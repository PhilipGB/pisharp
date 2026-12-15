using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

internal sealed class OpenAiCompat
{
    public bool SupportsStore = true;
    public bool SupportsDeveloperRole;
    public bool SupportsReasoningEffort = true;
    public bool SupportsUsageInStreaming = true;
    public bool SupportsFinishReason = true;
    public string MaxTokensField = "max_completion_tokens";
    public bool RequiresToolResultName;
    public bool RequiresAssistantAfterToolResult;
    public bool RequiresNonNullAssistantContent;
    public bool RequiresToolsWithToolHistory;
    public bool RequiresThinkingAsText;
    public bool RequiresReasoningContentOnAssistantMessages;
    public string ThinkingFormat = "openai";
    public JsonObject? ChatTemplateKwargs;
    public JsonObject? ChatTemplateArgs;
    public bool ZaiToolStream;
    public bool SupportsThinkingTokenBudget;
    public string? ThinkingTokenBudgetField;
    public bool SupportsStrictMode;
    public bool SupportsOpenAIGrammarTools;
    public bool SupportsMidConvoSystemMessages;
    public bool SupportsMidConvoToolAdditions;
    public string? CacheControlFormat;
    public bool SendSessionAffinityHeaders;
    public string SessionAffinityFormat = "openai";
    public bool SupportsLongCacheRetention = true;
    public string? PromptCacheKeyMode;
    public int? VllmPriority;

    public static OpenAiCompat Resolve(ModelInfo model)
    {
        var provider = model.Provider;
        var baseUrl = model.BaseUrl;
        var lowerBase = baseUrl.ToLowerInvariant();
        var isZai = provider is "zai" or "zai-coding-cn" || baseUrl.Contains("api.z.ai") || baseUrl.Contains("open.bigmodel.cn");
        var isTogether = provider == "together" || baseUrl.Contains("api.together.ai") || baseUrl.Contains("api.together.xyz");
        var isMoonshot = provider is "moonshotai" or "moonshotai-cn" || baseUrl.Contains("api.moonshot.");
        var isOpenRouter = provider == "openrouter" || baseUrl.Contains("openrouter.ai");
        var isCloudflareWorkersAI = provider == "cloudflare-workers-ai" || baseUrl.Contains("api.cloudflare.com");
        var isCloudflareAiGateway = provider == "cloudflare-ai-gateway" || baseUrl.Contains("gateway.ai.cloudflare.com");
        var isNvidia = provider == "nvidia" || baseUrl.Contains("integrate.api.nvidia.com");
        var isAntLing = provider == "ant-ling" || baseUrl.Contains("api.ant-ling.com");
        var isCerebras = provider == "cerebras" || baseUrl.Contains("cerebras.ai");
        var isDeepSeek = provider == "deepseek" || lowerBase.Contains("deepseek.com");
        var isNonStandard = isNvidia || isCerebras || provider == "xai" || baseUrl.Contains("api.x.ai") || isTogether ||
            baseUrl.Contains("chutes.ai") || isDeepSeek || isZai || isMoonshot || provider == "opencode" || baseUrl.Contains("opencode.ai") ||
            isCloudflareWorkersAI || isCloudflareAiGateway || isAntLing;
        var useMaxTokens = baseUrl.Contains("chutes.ai") || isDeepSeek || isMoonshot || isCloudflareAiGateway || isTogether || isNvidia || isAntLing || isZai;
        var isGrok = provider == "xai" || baseUrl.Contains("api.x.ai");
        var isOpenAI = provider == "openai" || baseUrl.Contains("api.openai.com");
        var compat = new OpenAiCompat
        {
            SupportsStore = !isNonStandard,
            SupportsDeveloperRole = isOpenAI,
            SupportsReasoningEffort = !isGrok && !isZai && !isMoonshot && !isTogether && !isCloudflareAiGateway && !isNvidia && !isAntLing,
            SupportsUsageInStreaming = true,
            SupportsFinishReason = true,
            MaxTokensField = useMaxTokens ? "max_tokens" : "max_completion_tokens",
            RequiresToolResultName = false,
            RequiresAssistantAfterToolResult = false,
            RequiresNonNullAssistantContent = false,
            RequiresToolsWithToolHistory = false,
            RequiresThinkingAsText = false,
            RequiresReasoningContentOnAssistantMessages = isDeepSeek,
            ThinkingFormat = isDeepSeek || isAntLing ? "deepseek" : isZai ? "zai" : isTogether ? "together" : isOpenRouter ? "openrouter" : "openai",
            SupportsStrictMode = false,
            SupportsOpenAIGrammarTools = false,
            SupportsMidConvoSystemMessages = false,
            SupportsMidConvoToolAdditions = false,
            CacheControlFormat = provider == "openrouter" && model.Id.StartsWith("anthropic/", StringComparison.Ordinal) ? "anthropic" : null,
            SendSessionAffinityHeaders = isOpenRouter,
            SessionAffinityFormat = isOpenRouter ? "openrouter" : "openai",
            SupportsLongCacheRetention = !(isTogether || isCloudflareWorkersAI || isCloudflareAiGateway || isNvidia || isAntLing),
        };
        if (model.Compat is { } c)
        {
            bool? B(string key) => PiJson.Bool(c, key);
            string? S(string key) => PiJson.Str(c, key);
            compat.SupportsStore = B("supportsStore") ?? compat.SupportsStore;
            compat.SupportsDeveloperRole = B("supportsDeveloperRole") ?? compat.SupportsDeveloperRole;
            compat.SupportsReasoningEffort = B("supportsReasoningEffort") ?? compat.SupportsReasoningEffort;
            compat.SupportsUsageInStreaming = B("supportsUsageInStreaming") ?? compat.SupportsUsageInStreaming;
            compat.SupportsFinishReason = B("supportsFinishReason") ?? compat.SupportsFinishReason;
            compat.MaxTokensField = S("maxTokensField") ?? compat.MaxTokensField;
            compat.RequiresToolResultName = B("requiresToolResultName") ?? compat.RequiresToolResultName;
            compat.RequiresAssistantAfterToolResult = B("requiresAssistantAfterToolResult") ?? compat.RequiresAssistantAfterToolResult;
            compat.RequiresNonNullAssistantContent = B("requiresNonNullAssistantContent") ?? compat.RequiresNonNullAssistantContent;
            compat.RequiresToolsWithToolHistory = B("requiresToolsWithToolHistory") ?? compat.RequiresToolsWithToolHistory;
            compat.RequiresThinkingAsText = B("requiresThinkingAsText") ?? compat.RequiresThinkingAsText;
            compat.RequiresReasoningContentOnAssistantMessages = B("requiresReasoningContentOnAssistantMessages") ?? compat.RequiresReasoningContentOnAssistantMessages;
            var fmt = S("thinkingFormat");
            if (fmt == "ant-ling") fmt = "deepseek";
            compat.ThinkingFormat = fmt ?? compat.ThinkingFormat;
            compat.ChatTemplateKwargs = PiJson.Obj(c, "chatTemplateKwargs")?.DeepClone() as JsonObject;
            compat.ChatTemplateArgs = PiJson.Obj(c, "chatTemplateArgs")?.DeepClone() as JsonObject;
            compat.ZaiToolStream = B("zaiToolStream") ?? compat.ZaiToolStream;
            compat.SupportsThinkingTokenBudget = B("supportsThinkingTokenBudget") ?? compat.SupportsThinkingTokenBudget;
            compat.ThinkingTokenBudgetField = S("thinkingTokenBudgetField") ?? compat.ThinkingTokenBudgetField;
            compat.SupportsStrictMode = B("supportsStrictMode") ?? compat.SupportsStrictMode;
            compat.SupportsOpenAIGrammarTools = B("supportsOpenAIGrammarTools") ?? compat.SupportsOpenAIGrammarTools;
            compat.SupportsMidConvoSystemMessages = B("supportsMidConvoSystemMessages") ?? compat.SupportsMidConvoSystemMessages;
            compat.SupportsMidConvoToolAdditions = B("supportsMidConvoToolAdditions") ?? compat.SupportsMidConvoToolAdditions;
            compat.CacheControlFormat = S("cacheControlFormat") ?? compat.CacheControlFormat;
            compat.SendSessionAffinityHeaders = B("sendSessionAffinityHeaders") ?? compat.SendSessionAffinityHeaders;
            compat.SessionAffinityFormat = S("sessionAffinityFormat") ?? compat.SessionAffinityFormat;
            compat.SupportsLongCacheRetention = B("supportsLongCacheRetention") ?? compat.SupportsLongCacheRetention;
            compat.PromptCacheKeyMode = S("promptCacheKeyMode");
            compat.VllmPriority = PiJson.Long(c, "vllmPriority") is { } vp ? (int)vp : null;
        }
        return compat;
    }
}

public sealed class OpenAiCompletionsClient : ILlmClient
{
    private static readonly string[] ReasoningFields = ["reasoning_content", "reasoning", "reasoning_text"];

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

        var compat = OpenAiCompat.Resolve(model);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var output = Transcript.CreateAssistantMessage(model, "pending");
        var llmMessages = Transcript.ConvertToLlm(agentMessages);
        var collapsed = compat.SupportsMidConvoSystemMessages ? llmMessages : Transcript.CollapseSystemMessages(llmMessages);
        var requestMessages = Transcript.TransformMessages(collapsed, model, id => ProviderHelpers.NormalizeToolCallIdOpenAi(model, id));
        var requestTools = Transcript.GetCurrentTools(collapsed);
        var grammarInputProperties = ConstrainedSampling.GrammarInputProperties(requestTools, compat.SupportsOpenAIGrammarTools);

        string? apiKey = options.ApiKey;
        Dictionary<string, string>? requestHeaders = null;
        HttpResponseMessage? response = null;
        string? errorText = null;
        var errorStatus = 0;
        var blocksFinished = false;
        var blocksRef = (JsonArray)output["content"]!;
        var toolArgsRaw = new Dictionary<JsonObject, string>();
        var toolGrammarProperties = new Dictionary<JsonObject, string>();
        var toolGrammarBuffers = new Dictionary<JsonObject, GrammarToolInputJsonBuffer>();
        var isAzure = model.Provider == "azure";
        try
        {
            var hasAuthHeader = options.Headers is not null && options.Headers.Keys.Any(k => k.Equals("authorization", StringComparison.OrdinalIgnoreCase) || k.Equals("cf-aig-authorization", StringComparison.OrdinalIgnoreCase));
            apiKey = !string.IsNullOrEmpty(options.ApiKey) ? options.ApiKey : hasAuthHeader ? "unused" : throw new InvalidOperationException($"No API key for provider: {model.Provider}");
            var effectiveBaseUrl = isAzure ? AzureOpenAiConfig.ResolveBaseUrl(model, options) : model.BaseUrl;
            requestHeaders = IdentityHeaders.ForTarget(model.Provider, effectiveBaseUrl);
            if (model.Headers is not null)
                foreach (var (k, v) in model.Headers) requestHeaders[k] = v;
            var cacheRetention = options.CacheRetention ?? (options.Env?.TryGetValue("PI_CACHE_RETENTION", out var cr) == true && cr == "long" ? "long" : null) ?? "short";
            if (cacheRetention != "none" && options.SessionId is not null && compat.SendSessionAffinityHeaders)
            {
                if (compat.SessionAffinityFormat == "openrouter") requestHeaders["x-session-id"] = options.SessionId;
                else
                {
                    if (compat.SessionAffinityFormat == "openai") requestHeaders["session_id"] = options.SessionId;
                    requestHeaders["x-client-request-id"] = options.SessionId;
                    requestHeaders["x-session-affinity"] = options.SessionId;
                }
            }
            if (options.Headers is not null)
                foreach (var (k, v) in options.Headers) requestHeaders[k] = v;
            if (!requestHeaders.Keys.Any(k => k.Equals("authorization", StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrEmpty(apiKey))
                requestHeaders["Authorization"] = $"Bearer {apiKey}";
            requestHeaders["Content-Type"] = "application/json";
            requestHeaders["Accept"] = "application/json";
            requestHeaders["Accept-Language"] = "*";
            requestHeaders["Sec-Fetch-Mode"] = "cors";

            var parameters = BuildParams(model, compat, collapsed, requestMessages, requestTools, options, cacheRetention, grammarInputProperties);
            if (isAzure) parameters["model"] = AzureOpenAiConfig.ResolveDeployment(model, options);
            var url = effectiveBaseUrl.TrimEnd('/') + "/chat/completions";
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var json = PiJson.Stringify(parameters);
            response = await ProviderRetry.SendAsync(async attemptCt =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                foreach (var (k, v) in requestHeaders)
                {
                    if (k.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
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
                    throw new ProviderTimeoutException("Request timed out.: This operation was aborted (20)");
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
                string? bodyText = null;
                if (!string.IsNullOrWhiteSpace(body))
                {
                    try
                    {
                        var parsedErr = PiJson.Parse(body) as JsonObject;
                        if (parsedErr is not null && parsedErr["error"] is JsonObject errObj && errObj.Count > 0)
                            bodyText = PiJson.Stringify(errObj);
                        else if (parsedErr is not null && parsedErr.Count > 0)
                            bodyText = PiJson.Stringify(parsedErr);
                        else bodyText = body.Trim();
                    }
                    catch { bodyText = body.Trim(); }
                }
                errorText = bodyText is null ? $"{errorStatus} status code (no body)" : $"{errorStatus}: {bodyText}";
                return new ProviderHttpFailure(errorText) { Status = errorStatus, Headers = ProviderRetry.HeaderDict(resp), Body = body };
            }, options, ct);
            errorStatus = 0;
            errorText = null;
            Write(new ProviderEvent { Type = "start", EventData = new JsonObject { ["type"] = "start" }, Partial = (JsonObject)output.DeepClone() });

            // Streaming state
            JsonObject? textBlock = null;
            JsonObject? thinkingBlock = null;
            var toolBlocksByIndex = new Dictionary<int, JsonObject>();
            var toolBlocksById = new Dictionary<string, JsonObject>();
            var blocks = (JsonArray)output["content"]!;
            var hasFinishReason = false;
            string? responseId = null;
            string? responseModel = null;
            string? rawFinishReason = null;

            int ContentIndex(JsonObject block) => blocks.IndexOf(block);

            var sse = SseReader.ReadAsync(response.Content, ct);
            await foreach (var dataPayload in sse)
            {
                if (dataPayload == "[DONE]") break;
                JsonObject? chunk;
                try { chunk = PiJson.Parse(dataPayload) as JsonObject; }
                catch { continue; }
                if (chunk is null) continue;
                if (chunk["error"] is JsonObject errObj)
                    throw new InvalidOperationException(PiJson.Stringify(errObj));
                if (responseId is null && PiJson.Str(chunk, "id") is { Length: > 0 } cid)
                {
                    responseId = cid;
                    output["responseId"] = cid;
                }
                if (PiJson.Str(chunk, "model") is { Length: > 0 } cmodel && cmodel != model.Id)
                {
                    responseModel = cmodel;
                    output["responseModel"] = cmodel;
                }
                if (chunk["usage"] is JsonObject rawUsage)
                {
                    ParseChunkUsage(model, rawUsage, output);
                }
                if (chunk["choices"] is not JsonArray choices || choices.Count == 0 || choices[0] is not JsonObject choice) continue;
                if (chunk["usage"] is null && choice["usage"] is JsonObject cu) ParseChunkUsage(model, cu, output);
                if (PiJson.Str(choice, "finish_reason") is { } finishRaw)
                {
                    rawFinishReason = finishRaw;
                    output["rawStopReason"] = finishRaw;
                    var mapped = MapStopReason(finishRaw);
                    output["stopReason"] = mapped.StopReason;
                    if (mapped.ErrorMessage is not null) output["errorMessage"] = mapped.ErrorMessage;
                    hasFinishReason = true;
                }
                if (choice["delta"] is not JsonObject delta) continue;
                string? foundReasoningField = null;
                string? reasoningDelta = null;
                foreach (var field in ReasoningFields)
                {
                    if (PiJson.Str(delta, field) is { Length: > 0 } rd)
                    {
                        foundReasoningField = field;
                        reasoningDelta = rd;
                        break;
                    }
                }
                if (foundReasoningField is not null && reasoningDelta is not null)
                {
                    if (thinkingBlock is null)
                    {
                        thinkingBlock = new JsonObject
                        {
                            ["type"] = "thinking",
                            ["thinking"] = "",
                            ["thinkingSignature"] = model.Provider == "opencode-go" && foundReasoningField == "reasoning" ? "reasoning_content" : foundReasoningField,
                        };
                        blocks.Add(thinkingBlock);
                        Write(new ProviderEvent { Type = "thinking_start", EventData = new JsonObject { ["type"] = "thinking_start", ["contentIndex"] = ContentIndex(thinkingBlock) }, Partial = (JsonObject)output.DeepClone() });
                    }
                    thinkingBlock["thinking"] = (PiJson.Str(thinkingBlock, "thinking") ?? "") + reasoningDelta;
                    Write(new ProviderEvent { Type = "thinking_delta", EventData = new JsonObject { ["type"] = "thinking_delta", ["contentIndex"] = ContentIndex(thinkingBlock), ["delta"] = reasoningDelta }, Partial = (JsonObject)output.DeepClone() });
                }
                if (PiJson.Str(delta, "content") is { Length: > 0 } contentDelta)
                {
                    if (textBlock is null)
                    {
                        textBlock = new JsonObject { ["type"] = "text", ["text"] = "" };
                        blocks.Add(textBlock);
                        Write(new ProviderEvent { Type = "text_start", EventData = new JsonObject { ["type"] = "text_start", ["contentIndex"] = ContentIndex(textBlock) }, Partial = (JsonObject)output.DeepClone() });
                    }
                    textBlock["text"] = (PiJson.Str(textBlock, "text") ?? "") + contentDelta;
                    Write(new ProviderEvent { Type = "text_delta", EventData = new JsonObject { ["type"] = "text_delta", ["contentIndex"] = ContentIndex(textBlock), ["delta"] = contentDelta }, Partial = (JsonObject)output.DeepClone() });
                }
                if (delta["tool_calls"] is JsonArray toolCalls)
                {
                    foreach (var tcNode in toolCalls.OfType<JsonObject>())
                    {
                        int? streamIndex = PiJson.Long(tcNode, "index") is { } idx ? (int)idx : null;
                        var id = PiJson.Str(tcNode, "id");
                        var fn = PiJson.Obj(tcNode, "function");
                        var name = fn is not null ? PiJson.Str(fn, "name") : null;
                        var custom = PiJson.Obj(tcNode, "custom");
                        name ??= custom is not null ? PiJson.Str(custom, "name") : null;
                        JsonObject? block = null;
                        if (streamIndex is not null) toolBlocksByIndex.TryGetValue(streamIndex.Value, out block);
                        if (block is null && !string.IsNullOrEmpty(id)) toolBlocksById.TryGetValue(id, out block);
                        if (block is null)
                        {
                            block = new JsonObject
                            {
                                ["type"] = "toolCall",
                                ["id"] = id ?? "",
                                ["name"] = name ?? "",
                                ["arguments"] = new JsonObject(),
                            };
                            if (streamIndex is not null) toolBlocksByIndex[streamIndex.Value] = block;
                            if (!string.IsNullOrEmpty(id)) toolBlocksById[id] = block;
                            toolArgsRaw[block] = "";
                            if (custom is not null && fn is null)
                            {
                                var prop = grammarInputProperties.TryGetValue(name ?? "", out var gp) ? gp : "input";
                                toolGrammarProperties[block] = prop;
                                toolGrammarBuffers[block] = new GrammarToolInputJsonBuffer();
                                block["arguments"] = new JsonObject { [prop] = "" };
                            }
                            blocks.Add(block);
                            Write(new ProviderEvent {
                                Type = "toolcall_start",
                                EventData = new JsonObject { ["type"] = "toolcall_start", ["contentIndex"] = ContentIndex(block), ["id"] = block["id"]?.DeepClone(), ["toolName"] = block["name"]?.DeepClone() },
                                Partial = (JsonObject)output.DeepClone(),
                            });
                        }
                        if (string.IsNullOrEmpty(PiJson.Str(block, "id")) && !string.IsNullOrEmpty(id))
                        {
                            block["id"] = id;
                            toolBlocksById[id] = block;
                        }
                        if (string.IsNullOrEmpty(PiJson.Str(block, "name")) && !string.IsNullOrEmpty(name)) block["name"] = name;
                        var argsDelta = "";
                        if (fn is not null)
                        {
                            argsDelta = PiJson.Str(fn, "arguments") ?? "";
                            if (argsDelta.Length > 0)
                            {
                                toolArgsRaw[block] += argsDelta;
                                block["arguments"] = TryParsePartialObject(toolArgsRaw[block]);
                            }
                        }
                        else if (custom is not null)
                        {
                            var customInput = PiJson.Str(custom, "input") ?? "";
                            if (!toolGrammarProperties.TryGetValue(block, out var prop))
                            {
                                prop = grammarInputProperties.TryGetValue(PiJson.Str(block, "name") ?? "", out var gp) ? gp : "input";
                                toolGrammarProperties[block] = prop;
                                toolGrammarBuffers[block] = new GrammarToolInputJsonBuffer();
                            }
                            var buffer = toolGrammarBuffers[block];
                            if (customInput.Length > 0)
                            {
                                argsDelta = ConstrainedSampling.AppendGrammarInputDelta(buffer, prop, customInput) ?? "";
                                block["arguments"] = new JsonObject { [prop] = buffer.Input };
                            }
                        }
                        Write(new ProviderEvent {
                            Type = "toolcall_delta",
                            EventData = new JsonObject { ["type"] = "toolcall_delta", ["contentIndex"] = ContentIndex(block), ["delta"] = argsDelta },
                            Partial = (JsonObject)output.DeepClone(),
                        });
                    }
                }
            }
            // Finish blocks.
            blocksFinished = true;
            for (var i = 0; i < blocks.Count; i++)
            {
                if (blocks[i] is not JsonObject block) continue;
                var type = PiJson.Str(block, "type");
                if (type == "text")
                    Write(new ProviderEvent { Type = "text_end", EventData = new JsonObject { ["type"] = "text_end", ["contentIndex"] = i, ["content"] = PiJson.Str(block, "text") ?? "" }, Partial = (JsonObject)output.DeepClone() });
                else if (type == "thinking")
                    Write(new ProviderEvent { Type = "thinking_end", EventData = new JsonObject { ["type"] = "thinking_end", ["contentIndex"] = i, ["content"] = PiJson.Str(block, "thinking") ?? "" }, Partial = (JsonObject)output.DeepClone() });
                else if (type == "toolCall")
                {
                    if (toolGrammarBuffers.TryGetValue(block, out var gbuf))
                    {
                        var prop = toolGrammarProperties[block];
                        ConstrainedSampling.CloseGrammarInputJson(gbuf, prop, null);
                        block["arguments"] = new JsonObject { [prop] = gbuf.Input };
                    }
                    else if (toolArgsRaw.TryGetValue(block, out var raw))
                    {
                        var parsed = ParseToolCallArguments(raw);
                        block["arguments"] = parsed.Arguments;
                        if (parsed.Error is not null) block["argumentsError"] = parsed.Error;
                    }
                    Write(new ProviderEvent { Type = "toolcall_end", EventData = new JsonObject { ["type"] = "toolcall_end", ["contentIndex"] = i, ["toolCall"] = block.DeepClone() }, Partial = (JsonObject)output.DeepClone() });
                }
            }
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (!hasFinishReason && !compat.SupportsFinishReason)
                output["stopReason"] = blocks.OfType<JsonObject>().Any(b => PiJson.Str(b, "type") == "toolCall") ? "toolUse" : "stop";
            if ((compat.SupportsFinishReason && !hasFinishReason) || PiJson.Str(output, "stopReason") == "pending")
                throw new InvalidOperationException("Stream ended without finish_reason");
            if (PiJson.Str(output, "stopReason") == "error")
                throw new InvalidOperationException(PiJson.Str(output, "errorMessage") ?? "Provider returned an error stop reason");
            output["durationMs"] = (int)Math.Round(started.Elapsed.TotalMilliseconds);
            Write(new ProviderEvent {
                Type = "done",
                EventData = new JsonObject { ["type"] = "done", ["reason"] = PiJson.Str(output, "stopReason") },
                Partial = (JsonObject)output.DeepClone(),
                Final = (JsonObject)output.DeepClone(),
            });
        }
        catch (Exception ex)
        {
            if (!blocksFinished && output["content"] is JsonArray partialBlocks)
            {
                for (var i = 0; i < partialBlocks.Count; i++)
                {
                    if (partialBlocks[i] is not JsonObject block) continue;
                    var btype = PiJson.Str(block, "type");
                    if (btype == "text")
                        Write(new ProviderEvent { Type = "text_end", EventData = new JsonObject { ["type"] = "text_end", ["contentIndex"] = i, ["content"] = PiJson.Str(block, "text") ?? "" }, Partial = (JsonObject)output.DeepClone() });
                    else if (btype == "thinking")
                        Write(new ProviderEvent { Type = "thinking_end", EventData = new JsonObject { ["type"] = "thinking_end", ["contentIndex"] = i, ["content"] = PiJson.Str(block, "thinking") ?? "" }, Partial = (JsonObject)output.DeepClone() });
                    else if (btype == "toolCall")
                    {
                        if (toolGrammarBuffers.TryGetValue(block, out var gbuf))
                        {
                            var prop = toolGrammarProperties[block];
                            ConstrainedSampling.CloseGrammarInputJson(gbuf, prop, null);
                            block["arguments"] = new JsonObject { [prop] = gbuf.Input };
                        }
                        else if (toolArgsRaw.TryGetValue(block, out var raw))
                        {
                            var parsed = ParseToolCallArguments(raw);
                            block["arguments"] = parsed.Arguments;
                            if (parsed.Error is not null) block["argumentsError"] = parsed.Error;
                        }
                        Write(new ProviderEvent { Type = "toolcall_end", EventData = new JsonObject { ["type"] = "toolcall_end", ["contentIndex"] = i, ["toolCall"] = block.DeepClone() }, Partial = (JsonObject)output.DeepClone() });
                    }
                }
            }
            var isAbort = ct.IsCancellationRequested || ex is OperationCanceledException;
            output["stopReason"] = isAbort ? "aborted" : "error";
            output["errorMessage"] = isAbort
                ? (response is null && errorStatus == 0 && errorText is null ? "This operation was aborted" : "Request was aborted")
                : (errorStatus > 0 ? errorText : ProviderHelpers.NodeConnectionError(ex, "openai") ?? ex.Message);
            output["durationMs"] = (int)Math.Round(started.Elapsed.TotalMilliseconds);
            Write(new ProviderEvent {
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

    private static void ParseChunkUsage(ModelInfo model, JsonObject raw, JsonObject output)
    {
        long prompt = PiJson.Long(raw, "prompt_tokens") ?? 0;
        var details = PiJson.Obj(raw, "prompt_tokens_details");
        long cacheRead = PiJson.Long(details, "cached_tokens") ?? PiJson.Long(raw, "prompt_cache_hit_tokens") ?? PiJson.Long(raw, "cached_tokens") ?? 0;
        long cacheWrite = PiJson.Long(details, "cache_write_tokens") ?? 0;
        var input = Math.Max(0, prompt - cacheRead - cacheWrite);
        var outputTokens = PiJson.Long(raw, "completion_tokens") ?? 0;
        var compDetails = PiJson.Obj(raw, "completion_tokens_details");
        var reasoning = PiJson.Long(compDetails, "reasoning_tokens") ?? PiJson.Long(raw, "reasoning_tokens") ?? 0;
        var usage = new JsonObject
        {
            ["input"] = input,
            ["output"] = outputTokens,
            ["cacheRead"] = cacheRead,
            ["cacheWrite"] = cacheWrite,
            ["reasoning"] = reasoning,
            ["totalTokens"] = input + outputTokens + cacheRead + cacheWrite,
            ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0 },
        };
        Transcript.CalculateCost(model, usage);
        output["usage"] = usage;
    }

    private static (string StopReason, string? ErrorMessage) MapStopReason(string reason)
    {
        return reason switch
        {
            "stop" or "end" => ("stop", null),
            "length" => ("length", null),
            "function_call" or "tool_calls" => ("toolUse", null),
            "content_filter" => ("error", "Provider finish_reason: content_filter"),
            "network_error" => ("error", "Provider finish_reason: network_error"),
            _ => ("error", $"Provider finish_reason: {reason}"),
        };
    }

    private static JsonObject BuildParams(ModelInfo model, OpenAiCompat compat, List<JsonObject> collapsed, List<JsonObject> transformed, List<JsonObject> requestTools, LlmRequestOptions options, string cacheRetention, Dictionary<string, string> grammarInputProperties)
    {
        var systemMessage = collapsed.FirstOrDefault(m => PiJson.Str(m, "role") == "system");
        var assistantMessages = collapsed.Where(m => PiJson.Str(m, "role") == "assistant").ToList();
        var contextForClamp = new List<JsonObject> { systemMessage ?? new JsonObject { ["role"] = "system", ["content"] = "" } };
        contextForClamp.AddRange(transformed.Where(m => PiJson.Str(m, "role") != "system"));
        var maxTokens = options.MaxTokens ?? model.MaxTokens;
        maxTokens = ClampMaxTokensToContext(model, contextForClamp, maxTokens);
        var parameters = new JsonObject
        {
            ["model"] = model.Id,
            ["messages"] = ConvertMessages(model, compat, transformed, systemMessage, grammarInputProperties),
        };
        var promptCacheKeyMode = compat.PromptCacheKeyMode ?? "auto";
        var supportsPromptCacheKey = promptCacheKeyMode == "enabled" ||
            (promptCacheKeyMode == "auto" && (model.BaseUrl.Contains("api.openai.com") || (cacheRetention == "long" && compat.SupportsLongCacheRetention)));
        if (cacheRetention != "none" && supportsPromptCacheKey && options.SessionId is not null)
            parameters["prompt_cache_key"] = options.SessionId.Length > 64 ? options.SessionId[..64] : options.SessionId;
        if (cacheRetention == "long" && compat.SupportsLongCacheRetention) parameters["prompt_cache_retention"] = "24h";
        parameters["stream"] = true;
        if (compat.SupportsUsageInStreaming) parameters["stream_options"] = new JsonObject { ["include_usage"] = true };
        if (compat.SupportsStore) parameters["store"] = false;
        if (maxTokens > 0)
        {
            if (compat.MaxTokensField == "max_tokens") parameters["max_tokens"] = maxTokens;
            else parameters["max_completion_tokens"] = maxTokens;
        }
        if (options.Temperature is not null) parameters["temperature"] = options.Temperature.Value;
        if (requestTools.Count > 0)
        {
            parameters["tools"] = ConvertTools(requestTools, compat);
            if (compat.ZaiToolStream) parameters["tool_stream"] = true;
        }
        else if (compat.RequiresToolsWithToolHistory && HasToolHistory(collapsed)) parameters["tools"] = new JsonArray();
        if (!string.IsNullOrEmpty(options.ToolChoice)) parameters["tool_choice"] = options.ToolChoice;
        if (compat.VllmPriority is not null) parameters["priority"] = compat.VllmPriority.Value;

        var reasoningEffort = options.Reasoning == "off" ? null : options.Reasoning;
        var clampedReasoning = options.Reasoning is not null ? ThinkingLevels.Clamp(model, options.Reasoning) : null;
        reasoningEffort = clampedReasoning == "off" ? null : clampedReasoning;
        if (model.Reasoning)
        {
            if (compat.ThinkingFormat == "zai")
            {
                parameters["thinking"] = reasoningEffort is not null ? new JsonObject { ["type"] = "enabled", ["clear_thinking"] = false } : new JsonObject { ["type"] = "disabled" };
                if (reasoningEffort is not null && compat.SupportsReasoningEffort)
                {
                    var effort = model.ThinkingLevelMap?[reasoningEffort] is JsonValue ev && ev.TryGetValue<string>(out var s) ? s : reasoningEffort;
                    if (effort is not null) parameters["reasoning_effort"] = effort;
                }
            }
            else if (compat.ThinkingFormat == "qwen")
            {
                parameters["enable_thinking"] = reasoningEffort is not null;
                if (reasoningEffort is not null && compat.SupportsReasoningEffort)
                {
                    var effort = model.ThinkingLevelMap?[reasoningEffort] is JsonValue ev && ev.TryGetValue<string>(out var s) ? s : reasoningEffort;
                    if (effort is not null) parameters["reasoning_effort"] = effort;
                }
            }
            else if (compat.ThinkingFormat == "openrouter")
            {
                if (reasoningEffort is not null)
                {
                    var effort = model.ThinkingLevelMap?[reasoningEffort] is JsonValue ev && ev.TryGetValue<string>(out var s) ? s : reasoningEffort;
                    parameters["reasoning"] = new JsonObject { ["effort"] = effort };
                }
                else if (!(model.ThinkingLevelMap is not null && model.ThinkingLevelMap.TryGetPropertyValue("off", out var offNode) && offNode is null))
                {
                    var off = model.ThinkingLevelMap?["off"] is JsonValue ov && ov.TryGetValue<string>(out var os) ? os : "none";
                    parameters["reasoning"] = new JsonObject { ["effort"] = off };
                }
            }
            else if (compat.ThinkingFormat == "deepseek")
            {
                if (reasoningEffort is not null) parameters["thinking"] = new JsonObject { ["type"] = "enabled" };
                else if (!(model.ThinkingLevelMap is not null && model.ThinkingLevelMap.TryGetPropertyValue("off", out var offNode) && offNode is null))
                    parameters["thinking"] = new JsonObject { ["type"] = "disabled" };
                if (reasoningEffort is not null && compat.SupportsReasoningEffort)
                {
                    var effort = model.ThinkingLevelMap?[reasoningEffort] is JsonValue ev && ev.TryGetValue<string>(out var s) ? s : reasoningEffort;
                    parameters["reasoning_effort"] = effort;
                }
            }
            else if (compat.ThinkingFormat == "together")
            {
                parameters["reasoning"] = new JsonObject { ["enabled"] = reasoningEffort is not null };
                if (reasoningEffort is not null && compat.SupportsReasoningEffort)
                {
                    var effort = model.ThinkingLevelMap?[reasoningEffort] is JsonValue ev && ev.TryGetValue<string>(out var s) ? s : reasoningEffort;
                    parameters["reasoning_effort"] = effort;
                }
            }
            else if (reasoningEffort is not null && compat.SupportsReasoningEffort)
            {
                var effort = model.ThinkingLevelMap?[reasoningEffort] is JsonValue ev && ev.TryGetValue<string>(out var s) ? s : reasoningEffort;
                parameters["reasoning_effort"] = effort;
            }
            else if (reasoningEffort is null && compat.SupportsReasoningEffort && model.ThinkingLevelMap?["off"] is JsonValue offVal && offVal.TryGetValue<string>(out var offStr))
            {
                parameters["reasoning_effort"] = offStr;
            }
        }
        var thinkingBudgetField = compat.ThinkingTokenBudgetField ?? (compat.SupportsThinkingTokenBudget ? "thinking_token_budget" : null);
        if (thinkingBudgetField is not null && reasoningEffort is not null)
        {
            var budgets = options.ThinkingBudgets;
            var defaultBudget = reasoningEffort switch
            {
                "minimal" => 1024, "low" => 2048, "medium" => 8192, "high" => 16384, _ => 16384,
            };
            var levelForBudget = reasoningEffort is "xhigh" or "max" ? "high" : reasoningEffort;
            var budget = budgets is not null && PiJson.Long(budgets, levelForBudget) is { } b ? (int)b : defaultBudget;
            var ceiling = maxTokens;
            budget = Math.Min(budget, Math.Max(0, ceiling - 1024));
            if (budget > 0) parameters[thinkingBudgetField] = budget;
        }
        // Sampling params merge last.
        if (model.SamplingParams is { } sp) foreach (var (k, v) in sp) parameters[k] = v?.DeepClone();
        if (model.SamplingParamsByThinkingLevel is { } sb && reasoningEffort is not null && sb[reasoningEffort] is JsonObject levelParams)
            foreach (var (k, v) in levelParams) parameters[k] = v?.DeepClone();
        if (options.SamplingParams is { } rp) foreach (var (k, v) in rp) parameters[k] = v?.DeepClone();
        return parameters;
    }

    private static int ClampMaxTokensToContext(ModelInfo model, List<JsonObject> context, int maxTokens)
    {
        if (model.ContextWindow <= 0) return Math.Max(1, maxTokens);
        var input = Transcript.EstimateContextTokens(context);
        var margin = Math.Max(4096, (int)Math.Ceiling(input * 0.15));
        var room = model.ContextWindow - input - margin;
        if (room < 32768) room = Math.Min(32768, model.ContextWindow - input - 4096);
        return Math.Min(maxTokens, Math.Max(1, room));
    }

    private static bool HasToolHistory(List<JsonObject> messages) =>
        messages.Any(m => PiJson.Str(m, "role") == "toolResult" ||
            (PiJson.Str(m, "role") == "assistant" && (m["content"] as JsonArray)?.OfType<JsonObject>().Any(b => PiJson.Str(b, "type") == "toolCall") == true));

    private static JsonArray ConvertMessages(ModelInfo model, OpenAiCompat compat, List<JsonObject> transformed, JsonObject? systemMessage, Dictionary<string, string> grammarInputProperties)
    {
        var parameters = new JsonArray();
        var instructionRole = model.Reasoning && compat.SupportsDeveloperRole ? "developer" : "system";
        string? lastRole = null;
        for (var i = 0; i < transformed.Count; i++)
        {
            var msg = transformed[i];
            var role = PiJson.Str(msg, "role");
            if (compat.RequiresAssistantAfterToolResult && lastRole == "toolResult" && role == "user")
                parameters.Add(new JsonObject { ["role"] = "assistant", ["content"] = "I have processed the tool results." });
            if (role == "system")
            {
                var text = i == 0 ? SystemPromptBuilder.GetSystemMessageText(msg) : SystemPromptBuilder.RenderSystemMessageUpdate(msg);
                if (text.Length > 0) parameters.Add(new JsonObject { ["role"] = instructionRole, ["content"] = Transcript.SanitizeSurrogates(text) });
                lastRole = "system";
            }
            else if (role == "user")
            {
                if (msg["content"] is JsonValue uv && uv.TryGetValue<string>(out var us))
                {
                    parameters.Add(new JsonObject { ["role"] = "user", ["content"] = Transcript.SanitizeSurrogates(us) });
                }
                else if (msg["content"] is JsonArray uarr)
                {
                    var content = new JsonArray();
                    foreach (var item in uarr.OfType<JsonObject>())
                    {
                        var type = PiJson.Str(item, "type");
                        if (type == "text")
                        {
                            var t = PiJson.Str(item, "text") ?? "";
                            if (t.Length == 0) continue;
                            content.Add(new JsonObject { ["type"] = "text", ["text"] = Transcript.SanitizeSurrogates(t) });
                        }
                        else if (type == "image")
                        {
                            content.Add(new JsonObject
                            {
                                ["type"] = "image_url",
                                ["image_url"] = new JsonObject { ["url"] = $"data:{PiJson.Str(item, "mimeType")};base64,{PiJson.Str(item, "data")}" },
                            });
                        }
                    }
                    if (content.Count > 0) parameters.Add(new JsonObject { ["role"] = "user", ["content"] = content });
                }
                lastRole = "user";
            }
            else if (role == "assistant")
            {
                var assistant = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = compat.RequiresAssistantAfterToolResult || compat.RequiresNonNullAssistantContent ? "" : null,
                };
                var content = msg["content"] as JsonArray ?? new JsonArray();
                var textParts = content.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text" && !string.IsNullOrWhiteSpace(PiJson.Str(b, "text")))
                    .Select(b => Transcript.SanitizeSurrogates(PiJson.Str(b, "text")!)).ToList();
                var assistantText = string.Concat(textParts);
                var thinkingBlocks = content.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "thinking").ToList();
                var toolCalls = content.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "toolCall").ToList();
                var nonEmptyThinking = thinkingBlocks.Where(b => !string.IsNullOrWhiteSpace(PiJson.Str(b, "thinking"))).ToList();
                if (nonEmptyThinking.Count > 0)
                {
                    if (compat.RequiresThinkingAsText)
                    {
                        var arr = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = Transcript.SanitizeSurrogates(string.Join("\n\n", nonEmptyThinking.Select(b => PiJson.Str(b, "thinking") ?? ""))) } };
                        foreach (var p in textParts) arr.Add(new JsonObject { ["type"] = "text", ["text"] = p });
                        assistant["content"] = arr;
                    }
                    else if (assistantText.Length > 0) assistant["content"] = assistantText;
                    if (!compat.RequiresThinkingAsText)
                    {
                        var sig = thinkingBlocks.Select(b => PiJson.Str(b, "thinkingSignature")).FirstOrDefault(s => !string.IsNullOrEmpty(s));
                        var field = sig is "reasoning" or "reasoning_content" or "reasoning_text" ? sig : "reasoning_content";
                        if (model.Provider == "opencode-go" && field == "reasoning") field = "reasoning_content";
                        assistant[field!] = string.Join("\n", nonEmptyThinking.Select(b => PiJson.Str(b, "thinking") ?? ""));
                    }
                }
                else if (assistantText.Length > 0) assistant["content"] = assistantText;
                if (toolCalls.Count > 0)
                {
                    var arr = new JsonArray();
                    foreach (var tc in toolCalls)
                    {
                        var tcName = PiJson.Str(tc, "name") ?? "";
                        if (grammarInputProperties.TryGetValue(tcName, out var customProp))
                        {
                            var input = ConstrainedSampling.GetGrammarToolInput(tcName, PiJson.Obj(tc, "arguments") ?? new JsonObject(), customProp);
                            arr.Add(new JsonObject
                            {
                                ["id"] = PiJson.Str(tc, "id") ?? "",
                                ["type"] = "custom",
                                ["custom"] = new JsonObject
                                {
                                    ["name"] = tcName,
                                    ["input"] = Transcript.SanitizeSurrogates(input),
                                },
                            });
                        }
                        else
                        {
                            arr.Add(new JsonObject
                            {
                                ["id"] = PiJson.Str(tc, "id") ?? "",
                                ["type"] = "function",
                                ["function"] = new JsonObject
                                {
                                    ["name"] = tcName,
                                    ["arguments"] = PiJson.Stringify(tc["arguments"] ?? new JsonObject()),
                                },
                            });
                        }
                    }
                    assistant["tool_calls"] = arr;
                }
                if (compat.RequiresReasoningContentOnAssistantMessages && model.Reasoning && assistant["reasoning_content"] is null)
                    assistant["reasoning_content"] = "";
                var hasContent = assistant["content"] is JsonValue cv && cv.TryGetValue<string>(out var cvs) ? cvs.Length > 0 : (assistant["content"] as JsonArray)?.Count > 0;
                if (!hasContent && assistant["tool_calls"] is null) continue;
                parameters.Add(assistant);
                lastRole = "assistant";
            }
            else if (role == "toolResult")
            {
                var imageBlocks = new JsonArray();
                var j = i;
                for (; j < transformed.Count && PiJson.Str(transformed[j], "role") == "toolResult"; j++)
                {
                    var toolMsg = transformed[j];
                    var textResult = string.Join("\n", (toolMsg["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                        .Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));
                    var hasImages = (toolMsg["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Any(b => PiJson.Str(b, "type") == "image");
                    var hasText = !string.IsNullOrWhiteSpace(textResult);
                    var toolText = hasText ? textResult : hasImages ? "(see attached image)" : "(no tool output)";
                    var toolResult = new JsonObject
                    {
                        ["role"] = "tool",
                        ["content"] = Transcript.SanitizeSurrogates(toolText),
                        ["tool_call_id"] = PiJson.Str(toolMsg, "toolCallId") ?? "",
                    };
                    if (compat.RequiresToolResultName && !string.IsNullOrEmpty(PiJson.Str(toolMsg, "toolName"))) toolResult["name"] = PiJson.Str(toolMsg, "toolName");
                    parameters.Add(toolResult);
                    if (hasImages && model.Input.Contains("image"))
                    {
                        foreach (var block in (toolMsg["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "image"))
                        {
                            imageBlocks.Add(new JsonObject
                            {
                                ["type"] = "image_url",
                                ["image_url"] = new JsonObject { ["url"] = $"data:{PiJson.Str(block, "mimeType")};base64,{PiJson.Str(block, "data")}" },
                            });
                        }
                    }
                }
                i = j - 1;
                if (imageBlocks.Count > 0)
                {
                    if (compat.RequiresAssistantAfterToolResult)
                        parameters.Add(new JsonObject { ["role"] = "assistant", ["content"] = "I have processed the tool results." });
                    var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "Attached image(s) from tool result:" } };
                    foreach (var b in imageBlocks) content.Add(b);
                    parameters.Add(new JsonObject { ["role"] = "user", ["content"] = content });
                    lastRole = "user";
                }
                else lastRole = "toolResult";
            }
        }
        return parameters;
    }

    private static JsonArray ConvertTools(List<JsonObject> tools, OpenAiCompat compat)
    {
        var result = new JsonArray();
        foreach (var tool in tools)
        {
            var grammar = ConstrainedSampling.ResolveGrammar(tool, compat.SupportsOpenAIGrammarTools);
            if (grammar is not null)
            {
                result.Add(new JsonObject
                {
                    ["type"] = "custom",
                    ["custom"] = new JsonObject
                    {
                        ["name"] = PiJson.Str(tool, "name") ?? "",
                        ["description"] = PiJson.Str(tool, "description") ?? "",
                        ["format"] = ConstrainedSampling.GrammarFormatObject(grammar),
                    },
                });
                continue;
            }
            var strict = ConstrainedSampling.ResolveJsonSchemaStrict(tool, compat.SupportsStrictMode);
            var fn = new JsonObject
            {
                ["name"] = PiJson.Str(tool, "name") ?? "",
                ["description"] = PiJson.Str(tool, "description") ?? "",
                ["parameters"] = ConstrainedSampling.GetJsonSchemaParameters(tool, strict) ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            };
            if (compat.SupportsStrictMode) fn["strict"] = strict ?? false;
            result.Add(new JsonObject { ["type"] = "function", ["function"] = fn });
        }
        return result;
    }

    private static JsonObject TryParsePartialObject(string raw)
    {
        try
        {
            return PiJson.Parse(raw) as JsonObject ?? new JsonObject();
        }
        catch
        {
            // Best-effort partial object: close open strings/braces when possible.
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
                    if (inString) { }
                    attempt += new string('}', Math.Max(0, depth));
                    if (PiJson.Parse(attempt) is JsonObject obj) return obj;
                }
            }
            catch { }
            return new JsonObject();
        }
    }

    public static (JsonObject Arguments, string? Error) ParseToolCallArguments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (new JsonObject(), null);
        try
        {
            var parsed = PiJson.Parse(json);
            if (parsed is not JsonObject obj) throw new InvalidOperationException("Tool arguments must be a JSON object");
            return (obj, null);
        }
        catch (Exception e)
        {
            var message = NodeJsonParseError(json) ?? e.Message;
            return (new JsonObject(), $"{message}\n\nReceived arguments:\n{json}");
        }
    }

    private static string? NodeJsonParseError(string text)
    {
        var inString = false;
        var escape = false;
        var line = 1;
        var lineStart = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escape) escape = false;
                else if (c == '\\') escape = true;
                else if (c == '"') inString = false;
            }
            else if (c == '"') inString = true;
            if (c == '\n') { line++; lineStart = i + 1; }
        }
        if (inString)
        {
            var pos = text.Length;
            var column = pos - lineStart + 1;
            return $"Unterminated string in JSON at position {pos} (line {line} column {column})";
        }
        return null;
    }
}

internal static class SseReader
{
    public static async IAsyncEnumerable<string> ReadAsync(HttpContent content, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, new UTF8Encoding(false));
        var dataLines = new List<string>();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                if (dataLines.Count > 0) yield return string.Join("\n", dataLines);
                yield break;
            }
            if (line.Length == 0)
            {
                if (dataLines.Count > 0)
                {
                    yield return string.Join("\n", dataLines);
                    dataLines.Clear();
                }
                continue;
            }
            if (line.StartsWith(':')) continue;
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var value = line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..];
                dataLines.Add(value);
            }
        }
    }
}
