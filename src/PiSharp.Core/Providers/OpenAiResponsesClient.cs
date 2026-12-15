using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

internal sealed class ResponsesCompat
{
    public bool SupportsDeveloperRole = true;
    public bool SupportsMidConvoSystemMessages;
    public string SessionAffinityFormat = "openai";
    public string PromptCacheKeyMode = "auto";
    public bool SupportsLongCacheRetention = true;
    public bool SupportsStrictMode;
    public bool SupportsOpenAIGrammarTools;
    public bool SupportsAdditionalTools;
    public bool SupportsToolSearch;
    public bool SupportsExplicitPromptCacheMode;
    public bool SupportsMaxOutputTokens = true;
    public bool SupportsMidConvoEffort;
    public bool OmitUnsupportedFields;
    public string? ConfigurationUpdateEffort;

    public static ResponsesCompat Resolve(ModelInfo model, string? apiKey, bool azure = false)
    {
        var c = new ResponsesCompat
        {
            SessionAffinityFormat = model.Provider == "openrouter" || model.BaseUrl.Contains("openrouter.ai") ? "openrouter" : "openai",
            SupportsStrictMode = azure,
        };
        if (model.Compat is { } compat)
        {
            bool? B(string key) => PiJson.Bool(compat, key);
            string? S(string key) => PiJson.Str(compat, key);
            c.SupportsDeveloperRole = B("supportsDeveloperRole") ?? c.SupportsDeveloperRole;
            c.SupportsMidConvoSystemMessages = B("supportsMidConvoSystemMessages") ?? c.SupportsMidConvoSystemMessages;
            c.SessionAffinityFormat = S("sessionAffinityFormat") ?? c.SessionAffinityFormat;
            c.PromptCacheKeyMode = S("promptCacheKeyMode") ?? c.PromptCacheKeyMode;
            c.SupportsLongCacheRetention = B("supportsLongCacheRetention") ?? c.SupportsLongCacheRetention;
            c.SupportsStrictMode = B("supportsStrictMode") ?? c.SupportsStrictMode;
            c.SupportsOpenAIGrammarTools = B("supportsOpenAIGrammarTools") ?? c.SupportsOpenAIGrammarTools;
            c.SupportsAdditionalTools = B("supportsAdditionalTools") ?? c.SupportsAdditionalTools;
            c.SupportsToolSearch = B("supportsToolSearch") ?? c.SupportsToolSearch;
            c.SupportsExplicitPromptCacheMode = B("supportsExplicitPromptCacheMode") ?? c.SupportsExplicitPromptCacheMode;
            c.SupportsMaxOutputTokens = B("supportsMaxOutputTokens") ?? c.SupportsMaxOutputTokens;
            c.SupportsMidConvoEffort = B("supportsMidConvoEffort") ?? c.SupportsMidConvoEffort;
        }
        c.OmitUnsupportedFields = model.Provider == "openai" && model.BaseUrl == "https://api.openai.com/v1" &&
            !string.IsNullOrEmpty(apiKey) && !apiKey.StartsWith("sk-", StringComparison.Ordinal);
        if (c.SupportsMidConvoEffort && !c.OmitUnsupportedFields && !string.IsNullOrEmpty(model.Provider)) c.ConfigurationUpdateEffort = "medium";
        return c;
    }
}

public sealed class OpenAiResponsesClient : ILlmClient
{
    private readonly bool _azure;
    private readonly bool _codex;
    public OpenAiResponsesClient() { }
    public OpenAiResponsesClient(bool azure) { _azure = azure; }
    internal OpenAiResponsesClient(bool azure, bool codex) { _azure = azure; _codex = codex; }
    private static readonly HashSet<string> OpenAiToolCallProviders = ["openai", "openai-codex", "opencode", "azure"];

    public async IAsyncEnumerable<ProviderEvent> StreamAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, [EnumeratorCancellation] CancellationToken ct)
    {
        var events = new List<ProviderEvent>();
        await StreamToEventsAsync(model, agentMessages, options, ct, events);
        foreach (var ev in events) yield return ev;
    }

    private static async Task<HttpResponseMessage> SendWithRetriesAsync(HttpClient client, Func<HttpRequestMessage> requestFactory, int maxRetries, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage response;
            using var request = requestFactory();
            try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
            catch when (attempt < maxRetries && !ct.IsCancellationRequested) { await Task.Delay(Math.Min(250 * (1 << attempt), 2000), ct); continue; }
            if (response.IsSuccessStatusCode) return response;
            if (attempt >= maxRetries || (int)response.StatusCode < 500 && (int)response.StatusCode != 429)
            {
                return response;
            }
            response.Dispose();
            await Task.Delay(Math.Min(250 * (1 << attempt), 2000), ct);
        }
    }

    private static bool SchemaAllowsNull(JsonNode? schema)
    {
        if (schema is not JsonObject obj) return false;
        if (PiJson.Str(obj, "type") == "null") return true;
        if (obj["type"] is JsonArray ta && ta.Any(x => x is JsonValue v && v.TryGetValue<string>(out var s) && s == "null")) return true;
        if (obj["const"] is null && obj.ContainsKey("const")) return true;
        if (obj["enum"] is JsonArray ea && ea.Any(x => x is null)) return true;
        if (obj["anyOf"] is JsonArray aa && aa.Any(SchemaAllowsNull)) return true;
        return false;
    }

    private static bool IsStructuredSchema(JsonNode? schema)
    {
        if (schema is not JsonObject obj) return false;
        if (obj["type"] is JsonValue tv && tv.TryGetValue<string>(out var ts) && (ts == "object" || ts == "array")) return true;
        if (obj["type"] is JsonArray ta && ta.Any(x => x is JsonValue v && v.TryGetValue<string>(out var s) && (s == "object" || s == "array"))) return true;
        return obj.ContainsKey("properties") || obj.ContainsKey("items");
    }

    private static readonly string[] UnsupportedStrictKeys = ["$ref", "$defs", "definitions", "allOf", "oneOf", "patternProperties", "dependentSchemas", "dependencies", "unevaluatedProperties", "propertyNames", "contains", "prefixItems", "not", "if", "then", "else"];

    private static void MakeStrictNode(JsonNode? node)
    {
        if (node is not JsonObject schema) throw new InvalidOperationException("boolean schemas are unsupported");
        foreach (var key in UnsupportedStrictKeys)
            if (schema[key] is not null) throw new InvalidOperationException($"{key} schemas are unsupported");
        if (schema["type"] is null && schema["anyOf"] is null && schema["enum"] is null)
            throw new InvalidOperationException("schemas without a type are unsupported");
        if (schema["anyOf"] is { } anyOfNode)
        {
            if (anyOfNode is not JsonArray anyOf || anyOf.Count == 0) throw new InvalidOperationException("anyOf must contain at least one schema");
            foreach (var variant in anyOf)
            {
                if (IsStructuredSchema(variant)) throw new InvalidOperationException("object and array unions are unsupported");
                MakeStrictNode(variant);
            }
        }
        if (schema["items"] is { } items)
        {
            if (items is JsonArray) throw new InvalidOperationException("tuple schemas are unsupported");
            MakeStrictNode(items);
        }
        var isObjectSchema = PiJson.Str(schema, "type") == "object";
        if (schema["properties"] is not null && !isObjectSchema) throw new InvalidOperationException("properties require type object");
        if (!isObjectSchema) return;
        if (schema["additionalProperties"] is not null && !(schema["additionalProperties"] is JsonValue apv && apv.TryGetValue<bool>(out var apb) && !apb))
            throw new InvalidOperationException("schema-valued or true additionalProperties is unsupported");
        if (schema["properties"] is not null && schema["properties"] is not JsonObject) throw new InvalidOperationException("object properties must be a schema map");
        if (schema["required"] is not null && (schema["required"] is not JsonArray reqA || reqA.Any(x => x is not JsonValue v || !v.TryGetValue<string>(out _))))
            throw new InvalidOperationException("object required must be a string array");
        var properties = schema["properties"] as JsonObject ?? new JsonObject();
        var propertyNames = properties.Select(kv => kv.Key).ToList();
        var required = new HashSet<string>((schema["required"] as JsonArray ?? new JsonArray()).Select(x => x!.GetValue<string>()));
        if (required.Any(k => !propertyNames.Contains(k))) throw new InvalidOperationException("required contains an unknown property");
        foreach (var name in propertyNames)
        {
            var property = properties[name]!;
            MakeStrictNode(property);
            if (!required.Contains(name) && !SchemaAllowsNull(property))
                properties[name] = new JsonObject { ["anyOf"] = new JsonArray(property.DeepClone(), new JsonObject { ["type"] = "null" }) };
        }
        schema["properties"] = properties;
        schema["required"] = new JsonArray(propertyNames.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
        schema["additionalProperties"] = false;
    }

    private static JsonNode? MakeStrictSchema(JsonNode? schema)
    {
        var clone = schema?.DeepClone();
        if (clone is not JsonObject obj) throw new InvalidOperationException("root schema must have type object");
        MakeStrictNode(obj);
        if (PiJson.Str(obj, "type") != "object") throw new InvalidOperationException("root schema must have type object");
        return obj;
    }

    private static bool? ResolveStrictSampling(JsonObject tool, bool supportsStrictMode)
    {
        var config = PiJson.Obj(tool, "constrainedSampling");
        if (config is null || PiJson.Str(config, "type") != "json_schema") return null;
        if (supportsStrictMode)
        {
            try { MakeStrictSchema(tool["parameters"]); return true; }
            catch (InvalidOperationException)
            {
                if (PiJson.Str(config, "strict") != "require") return null;
                throw;
            }
        }
        if (PiJson.Str(config, "strict") == "require")
            throw new InvalidOperationException($"Tool \"{PiJson.Str(tool, "name")}\" requires JSON-schema constrained sampling, but strict tools are unsupported.");
        return null;
    }

    internal static JsonArray ConvertTools(
        List<JsonObject> tools,
        bool supportsStrictMode = true,
        bool supportsOpenAIGrammarTools = false,
        bool? defaultStrict = null,
        bool toolSearchResult = false)
    {
        var strictDefault = defaultStrict ?? false;
        var result = new JsonArray();
        foreach (var tool in tools)
        {
            var grammar = ConstrainedSampling.ResolveGrammar(tool, supportsOpenAIGrammarTools);
            if (grammar is not null)
            {
                var custom = new JsonObject
                {
                    ["type"] = "custom",
                    ["name"] = PiJson.Str(tool, "name"),
                    ["description"] = PiJson.Str(tool, "description"),
                    ["format"] = new JsonObject
                    {
                        ["type"] = "grammar",
                        ["syntax"] = grammar.Format,
                        ["definition"] = grammar.Definition,
                    },
                };
                if (toolSearchResult) custom["defer_loading"] = true;
                result.Add(custom);
                continue;
            }
            var constrainedStrict = ConstrainedSampling.ResolveJsonSchemaStrict(tool, supportsStrictMode);
            var strict = constrainedStrict ?? strictDefault;
            var parametersNode = ConstrainedSampling.GetJsonSchemaParameters(tool, strict);
            var functionTool = new JsonObject
            {
                ["type"] = "function",
                ["name"] = PiJson.Str(tool, "name"),
                ["description"] = PiJson.Str(tool, "description"),
                ["parameters"] = parametersNode,
            };
            if (toolSearchResult) functionTool["defer_loading"] = true;
            if (supportsStrictMode) functionTool["strict"] = strict;
            result.Add(functionTool);
        }
        return result;
    }

    private async Task StreamToEventsAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, CancellationToken ct, List<ProviderEvent> events)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var output = Transcript.CreateAssistantMessage(model, "pending");
        var compat = ResponsesCompat.Resolve(model, options.ApiKey, _azure);
        if (_codex)
        {
            compat.SupportsStrictMode = model.Compat is null || !model.Compat.ContainsKey("supportsStrictMode") || compat.SupportsStrictMode;
            compat.SessionAffinityFormat = "openai";
        }
        var llmMessages = Transcript.ConvertToLlm(agentMessages);
        var collapsed = compat.SupportsMidConvoSystemMessages ? llmMessages : Transcript.CollapseSystemMessages(llmMessages);
        string? errorText = null;
        var errorStatus = 0;
        HttpResponseMessage? response = null;
        try
        {
            var apiKey = options.ApiKey;
            var hasAuthHeader = options.Headers is not null && options.Headers.Keys.Any(k =>
                k.Equals("authorization", StringComparison.OrdinalIgnoreCase) || k.Equals("cf-aig-authorization", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(apiKey) && !(!_azure && !_codex && hasAuthHeader)) throw new InvalidOperationException($"No API key for provider: {model.Provider}");
            if (string.IsNullOrEmpty(apiKey)) apiKey = "unused";
            string? codexAccountId = null;
            if (_codex) codexAccountId = ExtractCodexAccountId(apiKey!);
            var cacheRetention = options.CacheRetention ??
                (options.Env?.TryGetValue("PI_CACHE_RETENTION", out var cr) == true && cr == "long" ? "long" : null) ?? "short";
            var cacheSessionId = cacheRetention == "none" ? null : options.SessionId;
            var effectiveBaseUrl = _azure ? AzureOpenAiConfig.ResolveBaseUrl(model, options) : model.BaseUrl;
            var azureDeployment = _azure ? AzureOpenAiConfig.ResolveDeployment(model, options) : model.Id;
            var azureApiVersion = _azure ? AzureOpenAiConfig.ResolveApiVersion(options) : null;
            var headers = IdentityHeaders.ForTarget(model.Provider, effectiveBaseUrl);
            if (_codex)
            {
                headers["originator"] = "pi";
                if (model.Headers is not null) foreach (var (k, v) in model.Headers) headers[k] = v;
                if (options.Headers is not null) foreach (var (k, v) in options.Headers) headers[k] = v;
                headers["Authorization"] = $"Bearer {apiKey}";
                headers["chatgpt-account-id"] = codexAccountId!;
                headers["OpenAI-Beta"] = "responses=experimental";
                headers["accept"] = "text/event-stream";
                headers["content-type"] = "application/json";
                var codexSession = options.CacheRetention == "none" ? null : options.SessionId;
                if (!string.IsNullOrEmpty(codexSession))
                {
                    var clamped = codexSession!.Length > 64 ? codexSession[..64] : codexSession;
                    headers["session-id"] = clamped;
                    headers["x-client-request-id"] = clamped;
                }
            }
            else
            {
                if (model.Headers is not null) foreach (var (k, v) in model.Headers) headers[k] = v;
                if (!_azure && cacheSessionId is not null)
                {
                    if (compat.SessionAffinityFormat == "openrouter") headers["x-session-id"] = cacheSessionId;
                    else
                    {
                        if (compat.SessionAffinityFormat == "openai") headers["session-id"] = cacheSessionId;
                        headers["x-client-request-id"] = cacheSessionId;
                    }
                }
                if (options.Headers is not null) foreach (var (k, v) in options.Headers) headers[k] = v;
                if (_azure) headers["api-key"] = apiKey;
                else if (!headers.Keys.Any(k => k.Equals("authorization", StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrEmpty(apiKey))
                    headers["Authorization"] = $"Bearer {apiKey}";
                headers["Content-Type"] = "application/json";
                headers["Accept"] = "application/json";
            }

            var requestTools = Transcript.GetCurrentTools(collapsed);
            var grammarInputProperties = ConstrainedSampling.GrammarInputProperties(requestTools, compat.SupportsOpenAIGrammarTools);
            var input = ConvertInput(model, collapsed, options, compat, grammarInputProperties);
            var maxTokens = options.MaxTokens ?? model.MaxTokens;
            maxTokens = Math.Max(1, maxTokens);
            var parameters = new JsonObject
            {
                ["model"] = azureDeployment,
                ["input"] = input,
                ["stream"] = true,
                ["store"] = false,
            };
            if (_codex)
            {
                var codexSession = options.CacheRetention == "none" ? null : options.SessionId;
                if (!string.IsNullOrEmpty(codexSession))
                    parameters["prompt_cache_key"] = codexSession!.Length > 64 ? codexSession[..64] : codexSession;
                parameters["text"] = new JsonObject { ["verbosity"] = "low" };
                parameters["include"] = new JsonArray("reasoning.encrypted_content");
                parameters["tool_choice"] = string.IsNullOrEmpty(options.ToolChoice) ? "auto" : options.ToolChoice;
                parameters["parallel_tool_calls"] = true;
                if (compat.SupportsMaxOutputTokens && maxTokens > 0)
                    parameters["max_output_tokens"] = Math.Max(16, maxTokens);
                if (options.Temperature is not null) parameters["temperature"] = options.Temperature.Value;
                if (requestTools.Count > 0)
                    parameters["tools"] = ConvertTools(requestTools, compat.SupportsStrictMode, compat.SupportsOpenAIGrammarTools);
                var codexEffort = options.Reasoning == "off" ? null : options.Reasoning;
                if (codexEffort is not null && model.Reasoning)
                {
                    var clamped = ThinkingLevels.Clamp(model, codexEffort);
                    codexEffort = clamped == "off" ? null : clamped;
                }
                if (codexEffort is not null)
                {
                    var mapped = model.ThinkingLevelMap?[codexEffort] is JsonValue ev && ev.TryGetValue<string>(out var es) ? es : codexEffort;
                    parameters["reasoning"] = new JsonObject { ["effort"] = mapped, ["summary"] = options.ThinkingDisplay ?? "auto" };
                }
                else if (model.Reasoning && !(model.ThinkingLevelMap is not null && model.ThinkingLevelMap.TryGetPropertyValue("off", out var offNode) && offNode is null))
                {
                    var off = model.ThinkingLevelMap?["off"] is JsonValue ov && ov.TryGetValue<string>(out var os) ? os : "none";
                    parameters["reasoning"] = new JsonObject { ["effort"] = off };
                }
                if (model.SamplingParams is { } csp) foreach (var (k, v) in csp) parameters[k] = v?.DeepClone();
                if (options.SamplingParams is { } crp) foreach (var (k, v) in crp) parameters[k] = v?.DeepClone();
            }
            else
            {
                if (_azure)
                {
                    if (compat.PromptCacheKeyMode != "disabled" && options.SessionId is not null)
                    {
                        var key = options.SessionId.Length > 64 ? options.SessionId[..64] : options.SessionId;
                        parameters["prompt_cache_key"] = key;
                    }
                }
                else
                {
                    if (cacheRetention != "none" && compat.PromptCacheKeyMode != "disabled" && options.SessionId is not null)
                    {
                        var key = options.SessionId.Length > 64 ? options.SessionId[..64] : options.SessionId;
                        parameters["prompt_cache_key"] = key;
                    }
                    if (!compat.OmitUnsupportedFields && cacheRetention == "long" && compat.SupportsLongCacheRetention && !compat.SupportsExplicitPromptCacheMode)
                        parameters["prompt_cache_retention"] = "24h";
                    if (!compat.OmitUnsupportedFields && compat.SupportsExplicitPromptCacheMode)
                    {
                        if (cacheRetention == "none") parameters["prompt_cache_options"] = new JsonObject { ["mode"] = "explicit" };
                        else if (cacheRetention == "long" && compat.SupportsLongCacheRetention) parameters["prompt_cache_options"] = new JsonObject { ["ttl"] = "30m" };
                    }
                }
                if (compat.SupportsMaxOutputTokens && !compat.OmitUnsupportedFields)
                    parameters["max_output_tokens"] = Math.Max(16, maxTokens);
                if (options.Temperature is not null && !compat.OmitUnsupportedFields) parameters["temperature"] = options.Temperature.Value;
                if (requestTools.Count > 0)
                    parameters["tools"] = ConvertTools(requestTools, compat.SupportsStrictMode, compat.SupportsOpenAIGrammarTools);
                if (!string.IsNullOrEmpty(options.ToolChoice)) parameters["tool_choice"] = options.ToolChoice;
                var reasoningEffort = options.Reasoning == "off" ? null : options.Reasoning;
                if (model.Reasoning && reasoningEffort is not null)
                {
                    var clamped = ThinkingLevels.Clamp(model, reasoningEffort);
                    if (clamped == "off") reasoningEffort = null; else reasoningEffort = clamped;
                }
                if (model.Reasoning)
                {
                    if (reasoningEffort is not null)
                    {
                        var mapped = model.ThinkingLevelMap?[reasoningEffort] is JsonValue ev && ev.TryGetValue<string>(out var es) ? es : reasoningEffort;
                        parameters["reasoning"] = new JsonObject { ["effort"] = mapped, ["summary"] = options.ThinkingDisplay ?? "auto" };
                        parameters["include"] = new JsonArray("reasoning.encrypted_content");
                    }
                    else if (model.Provider != "github-copilot" && !(model.ThinkingLevelMap is not null && model.ThinkingLevelMap.TryGetPropertyValue("off", out var offNode) && offNode is null))
                    {
                        var off = model.ThinkingLevelMap?["off"] is JsonValue ov && ov.TryGetValue<string>(out var os) ? os : "none";
                        parameters["reasoning"] = new JsonObject { ["effort"] = off };
                    }
                    if (model.Provider == "xai" && parameters["include"] is null) parameters["include"] = new JsonArray("reasoning.encrypted_content");
                }
                if (model.SamplingParams is { } sp) foreach (var (k, v) in sp) parameters[k] = v?.DeepClone();
                if (options.SamplingParams is { } rp) foreach (var (k, v) in rp) parameters[k] = v?.DeepClone();
            }

            var url = _codex
                ? ResolveCodexUrl(model.BaseUrl)
                : _azure
                ? $"{effectiveBaseUrl.TrimEnd('/')}/responses?api-version={Uri.EscapeDataString(azureApiVersion!)}"
                : model.BaseUrl.TrimEnd('/') + "/responses";
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var json = PiJson.Stringify(parameters);
            byte[] requestBodyBytes;
            if (_codex)
            {
                var compressedBody = ZstdCompression.TryCompress(new UTF8Encoding(false).GetBytes(json), 3);
                if (compressedBody is not null)
                {
                    headers["content-encoding"] = "zstd";
                    requestBodyBytes = compressedBody;
                }
                else requestBodyBytes = new UTF8Encoding(false).GetBytes(json);
            }
            else requestBodyBytes = new UTF8Encoding(false).GetBytes(json);
            response = await ProviderRetry.SendAsync(async attemptCt =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, url);
                string? contentEncoding = null;
                foreach (var (k, v) in headers)
                {
                    if (k.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
                    if (k.Equals("content-encoding", StringComparison.OrdinalIgnoreCase)) { contentEncoding = v; continue; }
                    req.Headers.TryAddWithoutValidation(k, v);
                }
                var bodyContent = new ByteArrayContent(requestBodyBytes);
                bodyContent.Headers.TryAddWithoutValidation("Content-Type", "application/json");
                if (contentEncoding is not null) bodyContent.Headers.TryAddWithoutValidation("Content-Encoding", contentEncoding);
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
                if (_codex)
                {
                    errorText = ParseCodexErrorMessage(body, errorStatus, resp.ReasonPhrase ?? "");
                    return new ProviderHttpFailure(errorText) { Status = errorStatus, Headers = ProviderRetry.HeaderDict(resp), Body = body };
                }
                string? bodyText = null;
                if (!string.IsNullOrWhiteSpace(body))
                {
                    try
                    {
                        var parsed = PiJson.Parse(body) as JsonObject;
                        if (parsed is not null && parsed["error"] is JsonObject eo && eo.Count > 0) bodyText = PiJson.Stringify(eo);
                        else if (parsed is not null && parsed.Count > 0) bodyText = PiJson.Stringify(parsed);
                        else bodyText = body.Trim();
                    }
                    catch { bodyText = body.Trim(); }
                    if (bodyText is not null && bodyText.Length > 4000) bodyText = bodyText[..4000] + "... [truncated]";
                }
                errorText = bodyText is null ? $"{errorStatus} status code (no body)" : $"{errorStatus}: {bodyText}";
                return new ProviderHttpFailure(errorText) { Status = errorStatus, Headers = ProviderRetry.HeaderDict(resp), Body = body };
            }, options, ct);
            errorStatus = 0;
            errorText = null;
            events.Add(new ProviderEvent { Type = "start", EventData = new JsonObject { ["type"] = "start" }, Partial = (JsonObject)output.DeepClone() });

            var slots = new Dictionary<int, ResponseSlot>();
            var blocks = (JsonArray)output["content"]!;
            var sawTerminal = false;
            var pendingToolCalls = new HashSet<JsonObject>();
            void Push(string type, JsonObject data)
            {
                events.Add(new ProviderEvent { Type = type, EventData = data, Partial = (JsonObject)output.DeepClone() });
            }
            ResponseSlot? GetOrCreate(int outputIndex, JsonObject item)
            {
                if (slots.TryGetValue(outputIndex, out var existing)) return existing;
                var itemType = PiJson.Str(item, "type");
                if (itemType == "reasoning")
                {
                    var block = new JsonObject { ["type"] = "thinking", ["thinking"] = "" };
                    blocks.Add(block);
                    var slot = new ResponseSlot("thinking", outputIndex, blocks.Count - 1, block);
                    slots[outputIndex] = slot;
                    Push("thinking_start", new JsonObject { ["type"] = "thinking_start", ["contentIndex"] = slot.ContentIndex });
                    return slot;
                }
                if (itemType == "message")
                {
                    if (PiJson.Str(item, "phase") == "final_answer") output["stopReason"] = "stop";
                    var block = new JsonObject { ["type"] = "text", ["text"] = "" };
                    blocks.Add(block);
                    var slot = new ResponseSlot("text", outputIndex, blocks.Count - 1, block);
                    slots[outputIndex] = slot;
                    Push("text_start", new JsonObject { ["type"] = "text_start", ["contentIndex"] = slot.ContentIndex });
                    return slot;
                }
                if (itemType == "function_call")
                {
                    var block = new JsonObject
                    {
                        ["type"] = "toolCall",
                        ["id"] = $"{PiJson.Str(item, "call_id") ?? ""}|{PiJson.Str(item, "id") ?? ""}",
                        ["name"] = PiJson.Str(item, "name") ?? "",
                        ["arguments"] = new JsonObject(),
                    };
                    if (item["namespace"] is not null) block["namespace"] = item["namespace"]!.DeepClone();
                    blocks.Add(block);
                    var slot = new ResponseSlot("toolCall", outputIndex, blocks.Count - 1, block) { IsJson = true };
                    slots[outputIndex] = slot;
                    pendingToolCalls.Add(block);
                    Push("toolcall_start", new JsonObject { ["type"] = "toolcall_start", ["contentIndex"] = slot.ContentIndex });
                    return slot;
                }
                if (itemType == "custom_tool_call")
                {
                    var name = PiJson.Str(item, "name") ?? "";
                    var inputProp = grammarInputProperties.TryGetValue(name, out var gp) ? gp : "input";
                    var initial = PiJson.Str(item, "input") ?? "";
                    var block = new JsonObject
                    {
                        ["type"] = "toolCall",
                        ["id"] = $"{PiJson.Str(item, "call_id") ?? ""}|{PiJson.Str(item, "id") ?? ""}",
                        ["name"] = name,
                        ["arguments"] = new JsonObject { [inputProp] = initial },
                    };
                    if (item["namespace"] is not null) block["namespace"] = item["namespace"]!.DeepClone();
                    blocks.Add(block);
                    var customBuffer = new GrammarToolInputJsonBuffer();
                    var unsent = ConstrainedSampling.AppendGrammarInputDelta(customBuffer, inputProp, initial) ?? "";
                    var slot = new ResponseSlot("toolCall", outputIndex, blocks.Count - 1, block)
                    {
                        IsCustom = true,
                        CustomProperty = inputProp,
                        CustomBuffer = customBuffer,
                        CustomUnsent = unsent,
                    };
                    slots[outputIndex] = slot;
                    pendingToolCalls.Add(block);
                    Push("toolcall_start", new JsonObject { ["type"] = "toolcall_start", ["contentIndex"] = slot.ContentIndex });
                    return slot;
                }
                return null;
            }
            var sse = SseReader.ReadAsync(response.Content, ct);
            await foreach (var dataPayload in sse)
            {
                if (dataPayload == "[DONE]") continue;
                JsonObject? ev;
                try { ev = PiJson.Parse(dataPayload) as JsonObject; }
                catch { continue; }
                if (ev is null) continue;
                var type = PiJson.Str(ev, "type") ?? "";
                if (_codex && type == "error")
                {
                    var nested = PiJson.Obj(ev, "error");
                    var msg = PiJson.Str(ev, "message") ?? PiJson.Str(nested, "message") ?? PiJson.Str(ev, "code") ?? PiJson.Str(nested, "code") ?? PiJson.Stringify(ev);
                    throw new InvalidOperationException($"Codex error: {msg}");
                }
                if (_codex && type == "response.done") type = "response.completed";
                if (_codex && type == "response.failed")
                {
                    sawTerminal = true;
                    var respObj = PiJson.Obj(ev, "response") ?? new JsonObject();
                    output["rawStopReason"] = PiJson.Str(respObj, "status");
                    var errObj = PiJson.Obj(respObj, "error");
                    var msg = PiJson.Str(errObj, "message") ?? "Codex response failed";
                    throw new InvalidOperationException(msg);
                }
                if (type == "response.created" && PiJson.Obj(ev, "response") is { } created && PiJson.Str(created, "id") is { } rid)
                    output["responseId"] = rid;
                else if (type == "response.output_item.added" && PiJson.Obj(ev, "item") is { } item)
                {
                    var idx = (int)(PiJson.Long(ev, "output_index") ?? 0);
                    GetOrCreate(idx, item);
                }
                else if (type == "response.reasoning_summary_text.delta" || type == "response.reasoning_text.delta")
                {
                    var idx = (int)(PiJson.Long(ev, "output_index") ?? 0);
                    if (slots.TryGetValue(idx, out var slot) && slot.Kind == "thinking")
                    {
                        var delta = PiJson.Str(ev, "delta") ?? "";
                        slot.Block!["thinking"] = (PiJson.Str(slot.Block, "thinking") ?? "") + delta;
                        Push("thinking_delta", new JsonObject { ["type"] = "thinking_delta", ["contentIndex"] = slot.ContentIndex, ["delta"] = delta });
                    }
                }
                else if (type == "response.reasoning_summary_part.done")
                {
                    var idx = (int)(PiJson.Long(ev, "output_index") ?? 0);
                    if (slots.TryGetValue(idx, out var slot) && slot.Kind == "thinking")
                    {
                        slot.Block!["thinking"] = (PiJson.Str(slot.Block, "thinking") ?? "") + "\n\n";
                        Push("thinking_delta", new JsonObject { ["type"] = "thinking_delta", ["contentIndex"] = slot.ContentIndex, ["delta"] = "\n\n" });
                    }
                }
                else if (type == "response.output_text.delta" || type == "response.refusal.delta")
                {
                    var idx = (int)(PiJson.Long(ev, "output_index") ?? 0);
                    if (slots.TryGetValue(idx, out var slot) && slot.Kind == "text")
                    {
                        var delta = PiJson.Str(ev, "delta") ?? "";
                        slot.Block!["text"] = (PiJson.Str(slot.Block, "text") ?? "") + delta;
                        Push("text_delta", new JsonObject { ["type"] = "text_delta", ["contentIndex"] = slot.ContentIndex, ["delta"] = delta });
                    }
                }
                else if (type == "response.function_call_arguments.delta")
                {
                    var idx = (int)(PiJson.Long(ev, "output_index") ?? 0);
                    if (slots.TryGetValue(idx, out var slot) && slot.Kind == "toolCall" && slot.IsJson)
                    {
                        var delta = PiJson.Str(ev, "delta") ?? "";
                        slot.ArgsRaw += delta;
                        slot.Block!["arguments"] = TryParsePartialObject(slot.ArgsRaw);
                        Push("toolcall_delta", new JsonObject { ["type"] = "toolcall_delta", ["contentIndex"] = slot.ContentIndex, ["delta"] = delta });
                    }
                }
                else if (type == "response.function_call_arguments.done")
                {
                    var idx = (int)(PiJson.Long(ev, "output_index") ?? 0);
                    if (slots.TryGetValue(idx, out var slot) && slot.Kind == "toolCall" && slot.IsJson)
                    {
                        var finalArgs = PiJson.Str(ev, "arguments") ?? slot.ArgsRaw;
                        var old = slot.ArgsRaw;
                        slot.ArgsRaw = finalArgs;
                        if (finalArgs != old)
                        {
                            slot.Block!["arguments"] = TryParsePartialObject(finalArgs);
                            Push("toolcall_delta", new JsonObject { ["type"] = "toolcall_delta", ["contentIndex"] = slot.ContentIndex, ["delta"] = finalArgs });
                        }
                    }
                }
                else if (type == "response.custom_tool_call_input.delta")
                {
                    var idx = (int)(PiJson.Long(ev, "output_index") ?? 0);
                    if (slots.TryGetValue(idx, out var slot) && slot.Kind == "toolCall" && slot.IsCustom)
                    {
                        var delta = PiJson.Str(ev, "delta") ?? "";
                        var send = AppendCustomInput(slot.Block!, slot, delta);
                        if (send is not null) Push("toolcall_delta", new JsonObject { ["type"] = "toolcall_delta", ["contentIndex"] = slot.ContentIndex, ["delta"] = send });
                    }
                }
                else if (type == "response.custom_tool_call_input.done")
                {
                    var idx = (int)(PiJson.Long(ev, "output_index") ?? 0);
                    if (slots.TryGetValue(idx, out var slot) && slot.Kind == "toolCall" && slot.IsCustom)
                    {
                        var send = CloseCustomInput(slot.Block!, slot, PiJson.Str(ev, "input"));
                        if (send is not null) Push("toolcall_delta", new JsonObject { ["type"] = "toolcall_delta", ["contentIndex"] = slot.ContentIndex, ["delta"] = send });
                    }
                }
                else if (type == "response.output_item.done" && PiJson.Obj(ev, "item") is { } doneItem)
                {
                    var idx = (int)(PiJson.Long(ev, "output_index") ?? 0);
                    var slot = GetOrCreate(idx, doneItem);
                    var itemType = PiJson.Str(doneItem, "type");
                    if (slot is not null)
                    {
                        if (itemType == "reasoning" && slot.Kind == "thinking")
                        {
                            string summaryText = string.Join("\n\n", (PiJson.Arr(doneItem, "summary") ?? new JsonArray()).OfType<JsonObject>().Select(x => PiJson.Str(x, "text") ?? ""));
                            string contentText = string.Join("\n\n", (PiJson.Arr(doneItem, "content") ?? new JsonArray()).OfType<JsonObject>().Select(x => PiJson.Str(x, "text") ?? ""));
                            slot.Block!["thinking"] = !string.IsNullOrEmpty(summaryText) ? summaryText : !string.IsNullOrEmpty(contentText) ? contentText : (PiJson.Str(slot.Block, "thinking") ?? "");
                            slot.Block["thinkingSignature"] = PiJson.Stringify(doneItem);
                            Push("thinking_end", new JsonObject { ["type"] = "thinking_end", ["contentIndex"] = slot.ContentIndex, ["content"] = PiJson.Str(slot.Block, "thinking") ?? "" });
                            slots.Remove(idx);
                        }
                        else if (itemType == "message" && slot.Kind == "text")
                        {
                            if (PiJson.Str(doneItem, "phase") == "final_answer") output["stopReason"] = "stop";
                            var text = string.Concat((PiJson.Arr(doneItem, "content") ?? new JsonArray()).OfType<JsonObject>()
                                .Select(c => PiJson.Str(c, "type") == "output_text" ? PiJson.Str(c, "text") ?? "" : PiJson.Str(c, "refusal") ?? ""));
                            slot.Block!["text"] = text;
                            var sig = new JsonObject { ["v"] = 1, ["id"] = PiJson.Str(doneItem, "id") };
                            if (PiJson.Str(doneItem, "phase") is { Length: > 0 } phase) sig["phase"] = phase;
                            slot.Block["textSignature"] = PiJson.Stringify(sig);
                            Push("text_end", new JsonObject { ["type"] = "text_end", ["contentIndex"] = slot.ContentIndex, ["content"] = text });
                            slots.Remove(idx);
                        }
                        else if (itemType == "function_call" && slot.Kind == "toolCall" && slot.IsJson)
                        {
                            if (PiJson.Str(doneItem, "arguments") is { } args && args.Length > 0) slot.ArgsRaw = args;
                            var parsed = OpenAiCompletionsClient.ParseToolCallArguments(slot.ArgsRaw);
                            slot.Block!["arguments"] = parsed.Arguments;
                            if (parsed.Error is not null) slot.Block["argumentsError"] = parsed.Error;
                            if (doneItem["namespace"] is not null) slot.Block!["namespace"] = doneItem["namespace"]!.DeepClone();
                            pendingToolCalls.Remove(slot.Block!);
                            Push("toolcall_end", new JsonObject { ["type"] = "toolcall_end", ["contentIndex"] = slot.ContentIndex, ["toolCall"] = slot.Block!.DeepClone() });
                            slots.Remove(idx);
                        }
                        else if (itemType == "custom_tool_call" && slot.Kind == "toolCall" && slot.IsCustom)
                        {
                            var send = CloseCustomInput(slot.Block!, slot, PiJson.Str(doneItem, "input"));
                            if (send is not null) Push("toolcall_delta", new JsonObject { ["type"] = "toolcall_delta", ["contentIndex"] = slot.ContentIndex, ["delta"] = send });
                            if (doneItem["namespace"] is not null) slot.Block!["namespace"] = doneItem["namespace"]!.DeepClone();
                            pendingToolCalls.Remove(slot.Block!);
                            Push("toolcall_end", new JsonObject { ["type"] = "toolcall_end", ["contentIndex"] = slot.ContentIndex, ["toolCall"] = slot.Block!.DeepClone() });
                            slots.Remove(idx);
                        }
                    }
                }
                else if (type is "response.completed" or "response.incomplete")
                {
                    sawTerminal = true;
                    var resp = PiJson.Obj(ev, "response") ?? new JsonObject();
                    if (_codex)
                    {
                        if (resp["end_turn"] is JsonValue endTurn && endTurn.TryGetValue<bool>(out var endTurnBool)) output["endTurn"] = endTurnBool;
                        var rawStatus = PiJson.Str(resp, "status");
                        if (rawStatus is not null && rawStatus is not ("completed" or "incomplete" or "failed" or "cancelled" or "queued" or "in_progress"))
                            resp.Remove("status");
                    }
                    if (PiJson.Str(resp, "id") is { } respId) output["responseId"] = respId;
                    if (PiJson.Obj(resp, "usage") is { } usage)
                    {
                        var inputDetails = PiJson.Obj(usage, "input_tokens_details");
                        long cached = PiJson.Long(inputDetails, "cached_tokens") ?? 0;
                        long cacheWrite = PiJson.Long(inputDetails, "cache_write_tokens") ?? 0;
                        long rawInput = PiJson.Long(usage, "input_tokens") ?? 0;
                        long outTokens = PiJson.Long(usage, "output_tokens") ?? 0;
                        long reasoning = PiJson.Long(PiJson.Obj(usage, "output_tokens_details"), "reasoning_tokens") ?? 0;
                        var u = new JsonObject
                        {
                            ["input"] = Math.Max(0, rawInput - cached - cacheWrite),
                            ["output"] = outTokens,
                            ["cacheRead"] = cached,
                            ["cacheWrite"] = cacheWrite,
                            ["reasoning"] = reasoning,
                            ["totalTokens"] = PiJson.Long(usage, "total_tokens") ?? 0,
                            ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0 },
                        };
                        Transcript.CalculateCost(model, u);
                        output["usage"] = u;
                    }
                    var status = PiJson.Str(resp, "status");
                    var incompleteReason = PiJson.Str(PiJson.Obj(resp, "incomplete_details"), "reason");
                    output["rawStopReason"] = incompleteReason is not null ? $"{status}.{incompleteReason}" : status;
                    if (status is null or "completed" or "in_progress" or "queued")
                    {
                        output["stopReason"] = "stop";
                        output.Remove("errorMessage");
                    }
                    else if (status == "incomplete")
                    {
                        if (incompleteReason == "max_output_tokens") { output["stopReason"] = "length"; output.Remove("errorMessage"); }
                        else
                        {
                            output["stopReason"] = "error";
                            output["errorMessage"] = incompleteReason is not null ? $"Response incomplete: {incompleteReason}" : "Response incomplete without a provider reason";
                        }
                    }
                    else if (status is "failed" or "cancelled")
                    {
                        output["stopReason"] = "error";
                    }
                    else output["stopReason"] = "stop";
                    if ((output["content"] as JsonArray)?.OfType<JsonObject>().Any(b => PiJson.Str(b, "type") == "toolCall") == true && PiJson.Str(output, "stopReason") == "stop")
                        output["stopReason"] = "toolUse";
                }
                else if (type == "error")
                {
                    throw new InvalidOperationException($"Error Code {PiJson.Str(ev, "code")}: {PiJson.Str(ev, "message")}");
                }
                else if (type == "response.failed")
                {
                    sawTerminal = true;
                    var resp = PiJson.Obj(ev, "response") ?? new JsonObject();
                    output["rawStopReason"] = PiJson.Str(resp, "status");
                    var err = PiJson.Obj(resp, "error");
                    var details = PiJson.Obj(resp, "incomplete_details");
                    var msg = err is not null
                        ? $"{PiJson.Str(err, "code") ?? "unknown"}: {PiJson.Str(err, "message") ?? "no message"}"
                        : details is not null && PiJson.Str(details, "reason") is { } reason ? $"incomplete: {reason}" : "Unknown error (no error details in response)";
                    throw new InvalidOperationException(msg);
                }
            }
            if (!sawTerminal) throw new InvalidOperationException((_azure ? "Azure OpenAI" : "OpenAI") + " Responses stream ended before a terminal response event");
            if (PiJson.Str(output, "stopReason") == "pending") throw new InvalidOperationException((_azure ? "Azure OpenAI" : "OpenAI") + " Responses stream ended without a stop reason");
            if (PiJson.Str(output, "stopReason") == "toolUse")
            {
                foreach (var tc in pendingToolCalls)
                    throw new InvalidOperationException($"OpenAI Responses stream completed with an unfinished tool call: {PiJson.Str(tc, "name")} ({PiJson.Str(tc, "id")})");
            }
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
            var httpError = errorText is not null && errorText.Contains(": ", StringComparison.Ordinal)
                ? errorText[(errorText.IndexOf(": ", StringComparison.Ordinal) + 2)..]
                : errorText;
            var providerPrefix = _azure ? "Azure OpenAI" : model.Provider == "openai" ? "OpenAI" : model.Provider;
            output["errorMessage"] = isAbort ? "Request was aborted"
                : _codex && errorStatus > 0 ? (errorText ?? ex.Message)
                : errorStatus > 0 ? $"{providerPrefix} API error ({errorStatus}): {httpError}"
                : ProviderHelpers.NodeConnectionError(ex, "openai") ?? ex.Message;
            output["durationMs"] = (int)Math.Round(started.Elapsed.TotalMilliseconds);
            events.Add(new ProviderEvent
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

    private sealed class ResponseSlot(string kind, int outputIndex, int contentIndex, JsonObject? block)
    {
        public string Kind { get; } = kind;
        public int OutputIndex { get; } = outputIndex;
        public int ContentIndex { get; } = contentIndex;
        public JsonObject? Block { get; } = block;
        public string ArgsRaw { get; set; } = "";
        public bool IsJson { get; init; }
        public bool IsCustom { get; init; }
        public string? CustomProperty { get; init; }
        public GrammarToolInputJsonBuffer? CustomBuffer { get; init; }
        public string CustomUnsent { get; set; } = "";
    }

    private static string JsonEscape(string s) => PiJson.Stringify(JsonValue.Create(s)!).Trim('"');

    private static string? AppendCustomInput(JsonObject block, ResponseSlot slot, string delta)
    {
        var buffer = slot.CustomBuffer!;
        var prop = slot.CustomProperty ?? "input";
        var jsonDelta = ConstrainedSampling.AppendGrammarInputDelta(buffer, prop, delta);
        block["arguments"] = new JsonObject { [prop] = buffer.Input };
        if (slot.CustomUnsent.Length == 0) return jsonDelta;
        var sent = slot.CustomUnsent + (jsonDelta ?? "");
        slot.CustomUnsent = "";
        return sent;
    }

    private static string? CloseCustomInput(JsonObject block, ResponseSlot slot, string? finalInput)
    {
        var buffer = slot.CustomBuffer!;
        var prop = slot.CustomProperty ?? "input";
        var jsonDelta = ConstrainedSampling.CloseGrammarInputJson(buffer, prop, finalInput);
        block["arguments"] = new JsonObject { [prop] = buffer.Input };
        if (slot.CustomUnsent.Length == 0) return jsonDelta;
        var sent = slot.CustomUnsent + (jsonDelta ?? "");
        slot.CustomUnsent = "";
        return sent;
    }

    private static JsonObject TryParsePartialObject(string raw)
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

    private static string ParseCodexErrorMessage(string raw, int status, string statusText)
    {
        var message = string.IsNullOrEmpty(raw) ? (string.IsNullOrEmpty(statusText) ? "Request failed" : statusText) : raw;
        string? friendly = null;
        try
        {
            var parsed = PiJson.Parse(raw) as JsonObject;
            var err = PiJson.Obj(parsed, "error");
            if (err is not null)
            {
                var code = PiJson.Str(err, "code") ?? PiJson.Str(err, "type") ?? "";
                if (status == 429 || System.Text.RegularExpressions.Regex.IsMatch(code, "usage_limit_reached|usage_not_included|rate_limit_exceeded", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    var planType = PiJson.Str(err, "plan_type");
                    var plan = !string.IsNullOrEmpty(planType) ? $" ({planType!.ToLowerInvariant()} plan)" : "";
                    string when = "";
                    if (PiJson.Double(err, "resets_at") is { } resets)
                    {
                        var mins = Math.Max(0, (long)Math.Round((resets * 1000 - PiJson.NowMs()) / 60000.0));
                        when = $" Try again in ~{mins} min.";
                    }
                    friendly = $"You have hit your ChatGPT usage limit{plan}.{when}".Trim();
                }
                message = PiJson.Str(err, "message") ?? friendly ?? message;
            }
        }
        catch { }
        return friendly ?? message;
    }

    internal static string ResolveCodexUrl(string? baseUrl)
    {
        var raw = string.IsNullOrWhiteSpace(baseUrl) ? "https://chatgpt.com/backend-api" : baseUrl.Trim();
        var normalized = raw.TrimEnd('/');
        if (normalized.EndsWith("/codex/responses", StringComparison.Ordinal)) return normalized;
        if (normalized.EndsWith("/codex", StringComparison.Ordinal)) return normalized + "/responses";
        return normalized + "/codex/responses";
    }

    internal static string ExtractCodexAccountId(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3) throw new InvalidOperationException("Invalid token");
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
            var obj = PiJson.Parse(json) as JsonObject;
            var auth = PiJson.Obj(obj, "https://api.openai.com/auth");
            var accountId = PiJson.Str(auth, "chatgpt_account_id");
            if (string.IsNullOrEmpty(accountId)) throw new InvalidOperationException("No account ID in token");
            return accountId;
        }
        catch
        {
            throw new InvalidOperationException("Failed to extract accountId from token");
        }
    }

    private static string SanitizeSurrogates(string text) => Transcript.SanitizeSurrogates(text);

    private static JsonNode ConvertToolResultOutput(ModelInfo model, JsonNode? content)
    {
        var blocks = content as JsonArray ?? new JsonArray();
        var textResult = string.Join("\n", blocks.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));
        var images = blocks.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "image").ToList();
        var hasText = textResult.Trim().Length > 0;
        if (images.Count == 0 || !model.Input.Contains("image"))
            return JsonValue.Create(SanitizeSurrogates(hasText ? textResult : images.Count > 0 ? "(see attached image)" : "(no tool output)"))!;
        var output = new JsonArray();
        if (hasText) output.Add(new JsonObject { ["type"] = "input_text", ["text"] = SanitizeSurrogates(textResult) });
        foreach (var image in images)
            output.Add(new JsonObject { ["type"] = "input_image", ["detail"] = "auto", ["image_url"] = $"data:{PiJson.Str(image, "mimeType")};base64,{PiJson.Str(image, "data")}" });
        return output;
    }

    internal static JsonArray ConvertInput(ModelInfo model, List<JsonObject> messages, LlmRequestOptions options, ResponsesCompat compat, Dictionary<string, string>? grammarInputProperties = null)
    {
        var transformed = Transcript.TransformMessages(messages, model, id =>
        {
            if (!OpenAiToolCallProviders.Contains(model.Provider))
            {
                var cleaned = new string(id.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
                if (cleaned.Length > 64) cleaned = cleaned[..64];
                return cleaned.TrimEnd('_');
            }
            if (!id.Contains('|'))
            {
                var cleaned = new string(id.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
                if (cleaned.Length > 64) cleaned = cleaned[..64];
                return cleaned.TrimEnd('_');
            }
            var parts = id.Split('|', 2);
            string Norm(string part)
            {
                var cleaned = new string(part.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
                if (cleaned.Length > 64) cleaned = cleaned[..64];
                return cleaned.TrimEnd('_');
            }
            var callId = Norm(parts[0]);
            var itemId = Norm(parts[1]);
            if (!itemId.StartsWith("fc_", StringComparison.Ordinal)) itemId = Norm("fc_" + itemId);
            return $"{callId}|{itemId}";
        });
        var input = new JsonArray();
        var instructionRole = model.Reasoning && compat.SupportsDeveloperRole ? "developer" : "system";
        var msgIndex = 0;
        var sourceIndex = 0;
        foreach (var msg in transformed)
        {
            var role = PiJson.Str(msg, "role");
            var isLeadingSystem = sourceIndex++ == 0 && role == "system";
            if (role == "system")
            {
                var text = isLeadingSystem ? SystemPromptBuilder.GetSystemMessageText(msg) : SystemPromptBuilder.RenderSystemMessageUpdate(msg);
                if (text.Length > 0) input.Add(new JsonObject { ["role"] = instructionRole, ["content"] = SanitizeSurrogates(text) });
            }
            else if (role == "user")
            {
                if (msg["content"] is JsonValue uv && uv.TryGetValue<string>(out var us))
                {
                    input.Add(new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = SanitizeSurrogates(us) }),
                    });
                }
                else if (msg["content"] is JsonArray uarr)
                {
                    var content = new JsonArray();
                    foreach (var item in uarr.OfType<JsonObject>())
                    {
                        var itemType = PiJson.Str(item, "type");
                        if (itemType == "text")
                            content.Add(new JsonObject { ["type"] = "input_text", ["text"] = SanitizeSurrogates(PiJson.Str(item, "text") ?? "") });
                        else if (itemType == "image")
                            content.Add(new JsonObject { ["type"] = "input_image", ["detail"] = "auto", ["image_url"] = $"data:{PiJson.Str(item, "mimeType")};base64,{PiJson.Str(item, "data")}" });
                    }
                    if (content.Count > 0) input.Add(new JsonObject { ["role"] = "user", ["content"] = content });
                }
            }
            else if (role == "assistant")
            {
                var output = new JsonArray();
                var sameProviderAndApi = PiJson.Str(msg, "provider") == model.Provider && PiJson.Str(msg, "api") == model.Api;
                var sameModel = sameProviderAndApi && PiJson.Str(msg, "model") == model.Id;
                var differentModel = sameProviderAndApi && PiJson.Str(msg, "model") != model.Id;
                var textBlockIndex = 0;
                foreach (var block in (msg["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var blockType = PiJson.Str(block, "type");
                    if (blockType == "thinking")
                    {
                        if (PiJson.Str(block, "thinkingSignature") is { Length: > 0 } sig)
                        {
                            try { if (PiJson.Parse(sig) is JsonNode itemNode) output.Add(itemNode.DeepClone()); } catch { }
                        }
                    }
                    else if (blockType == "text")
                    {
                        var fallbackId = textBlockIndex == 0 ? $"msg_pi_{msgIndex}" : $"msg_pi_{msgIndex}_{textBlockIndex}";
                        textBlockIndex++;
                        string msgId = fallbackId;
                        string? phase = null;
                        if (PiJson.Str(block, "textSignature") is { Length: > 0 } tsig)
                        {
                            try
                            {
                                var parsedSig = PiJson.Parse(tsig) as JsonObject;
                                if (parsedSig is not null && PiJson.Long(parsedSig, "v") == 1 && PiJson.Str(parsedSig, "id") is { } sid)
                                {
                                    msgId = sid;
                                    phase = PiJson.Str(parsedSig, "phase");
                                }
                                else msgId = tsig;
                            }
                            catch { msgId = tsig; }
                        }
                        var msgItem = new JsonObject
                        {
                            ["type"] = "message",
                            ["role"] = "assistant",
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = SanitizeSurrogates(PiJson.Str(block, "text") ?? ""), ["annotations"] = new JsonArray() }),
                            ["status"] = "completed",
                            ["id"] = msgId,
                        };
                        if (phase is not null) msgItem["phase"] = phase;
                        output.Add(msgItem);
                    }
                    else if (blockType == "toolCall")
                    {
                        var id = PiJson.Str(block, "id") ?? "";
                        var sep = id.IndexOf('|');
                        var callId = sep >= 0 ? id[..sep] : id;
                        var toolName = PiJson.Str(block, "name") ?? "";
                        string? customInputProperty = null;
                        if (grammarInputProperties is not null && grammarInputProperties.TryGetValue(toolName, out var gp)) customInputProperty = gp;
                        var rawItemId = sep >= 0 ? id[(sep + 1)..] : null;
                        var itemIdPrefix = customInputProperty is null ? "fc_" : "ctc_";
                        var itemId = differentModel || rawItemId is null || !rawItemId.StartsWith(itemIdPrefix, StringComparison.Ordinal) ? null : rawItemId;
                        var call = new JsonObject
                        {
                            ["call_id"] = callId,
                            ["name"] = toolName,
                            ["status"] = "completed",
                        };
                        if (itemId is not null) call["id"] = itemId;
                        if (sameModel && block["namespace"] is not null) call["namespace"] = block["namespace"]!.DeepClone();
                        if (customInputProperty is not null)
                        {
                            var argsObj = PiJson.Obj(block, "arguments") ?? new JsonObject();
                            call["type"] = "custom_tool_call";
                            call["input"] = SanitizeSurrogates(ConstrainedSampling.GetGrammarToolInput(toolName, argsObj, customInputProperty));
                        }
                        else
                        {
                            call["type"] = "function_call";
                            call["arguments"] = PiJson.Stringify(block["arguments"] ?? new JsonObject());
                        }
                        output.Add(call);
                    }
                }
                if (output.Count > 0) foreach (var item in output) input.Add(item?.DeepClone());
            }
            else if (role == "toolResult")
            {
                var toolCallId = PiJson.Str(msg, "toolCallId") ?? "";
                var sep = toolCallId.IndexOf('|');
                var callId = sep >= 0 ? toolCallId[..sep] : toolCallId;
                var toolName = PiJson.Str(msg, "toolName");
                var isCustomOutput = grammarInputProperties is not null && toolName is not null && grammarInputProperties.ContainsKey(toolName);
                input.Add(new JsonObject
                {
                    ["type"] = isCustomOutput ? "custom_tool_call_output" : "function_call_output",
                    ["call_id"] = callId,
                    ["output"] = ConvertToolResultOutput(model, msg["content"]),
                });
            }
            if (!isLeadingSystem) msgIndex++;
        }
        return input;
    }
}
