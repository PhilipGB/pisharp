using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

public sealed class GoogleGenerativeAiClient : ILlmClient
{
    private readonly bool _vertex;
    public GoogleGenerativeAiClient() { }
    public GoogleGenerativeAiClient(bool vertex) { _vertex = vertex; }

    private static string? EnvGet(LlmRequestOptions options, string name)
    {
        if (options.Env is not null && options.Env.TryGetValue(name, out var v) && !string.IsNullOrEmpty(v)) return v;
        var p = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrEmpty(p) ? null : p;
    }

    private static bool BaseUrlHasVersion(string baseUrl)
    {
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
            return uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(part => Regex.IsMatch(part, @"^v\d+(?:beta\d*)?$"));
        return Regex.IsMatch(baseUrl, @"(?:^|/)v\d+(?:beta\d*)?(?:/|$)");
    }

    private static string BuildVertexUrl(ModelInfo model, LlmRequestOptions options)
    {
        var baseUrl = model.BaseUrl.Trim();
        if (!string.IsNullOrEmpty(baseUrl) && !baseUrl.Contains("{location}"))
        {
            var trimmed = baseUrl.TrimEnd('/');
            var prefix = BaseUrlHasVersion(trimmed) ? trimmed : trimmed + "/v1";
            return prefix + $"/publishers/google/models/{model.Id}:streamGenerateContent?alt=sse";
        }
        var project = EnvGet(options, "GOOGLE_CLOUD_PROJECT") ?? EnvGet(options, "GCLOUD_PROJECT");
        if (string.IsNullOrEmpty(project))
            throw new InvalidOperationException("Vertex AI requires a project ID. Set GOOGLE_CLOUD_PROJECT/GCLOUD_PROJECT or pass project in options.");
        var location = EnvGet(options, "GOOGLE_CLOUD_LOCATION");
        if (string.IsNullOrEmpty(location))
            throw new InvalidOperationException("Vertex AI requires a location. Set GOOGLE_CLOUD_LOCATION or pass location in options.");
        var host = (string.IsNullOrEmpty(baseUrl) ? "https://{location}-aiplatform.googleapis.com" : baseUrl).Replace("{location}", location).TrimEnd('/');
        return host + $"/v1/projects/{project}/locations/{location}/publishers/google/models/{model.Id}:streamGenerateContent?alt=sse";
    }

    public async IAsyncEnumerable<ProviderEvent> StreamAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, [EnumeratorCancellation] CancellationToken ct)
    {
        var events = new List<ProviderEvent>();
        await StreamToEventsAsync(model, agentMessages, options, ct, events);
        foreach (var ev in events) yield return ev;
    }

    private static int GetGeminiMajorVersion(string modelId)
    {
        var m = Regex.Match(modelId.ToLowerInvariant(), @"gemini(?:-live)?-(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var v) ? v : 0;
    }

    private static bool UsesGoogleThinkingLevel(ModelInfo model)
    {
        var id = model.Id.ToLowerInvariant();
        return Regex.IsMatch(id, @"gemini-3(?:\.\d+)?-(?:pro|flash)") || GetGeminiMajorVersion(id) >= 4 ||
               id is "gemini-flash-latest" or "gemini-flash-lite-latest" || Regex.IsMatch(id, @"gemma-?4");
    }

    private static string ResolveGoogleThinkingLevel(ModelInfo model, string level)
    {
        var mapped = model.ThinkingLevelMap?[level] is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms.ToLowerInvariant() : level;
        if (mapped is "minimal" or "low" or "medium" or "high" or "xhigh") return mapped;
        throw new InvalidOperationException($"Unsupported Google thinking level mapping for {model.Provider}/{model.Id}: {level} -> {PiJson.Stringify(model.ThinkingLevelMap?[level])}");
    }

    private static int GetGoogleBudget(ModelInfo model, string resolvedLevel, JsonObject? customBudgets)
    {
        var level = resolvedLevel == "xhigh" ? "high" : resolvedLevel;
        if (customBudgets is not null && PiJson.Long(customBudgets, level) is { } cb) return (int)cb;
        var id = model.Id;
        if (id.Contains("2.5-pro")) return level switch { "minimal" => 128, "low" => 2048, "medium" => 8192, "high" => 32768, _ => -1 };
        if (id.Contains("2.5-flash-lite")) return level switch { "minimal" => 512, "low" => 2048, "medium" => 8192, "high" => 24576, _ => -1 };
        if (id.Contains("2.5-flash")) return level switch { "minimal" => 128, "low" => 2048, "medium" => 8192, "high" => 24576, _ => -1 };
        return -1;
    }

    private static string FormatGooglePromptBlockError(string providerName, JsonObject feedback)
    {
        var details = new List<string> { $"{providerName} prompt blocked: {PiJson.Str(feedback, "blockReason") ?? "unknown reason"}" };
        if (PiJson.Str(feedback, "blockReasonMessage") is { Length: > 0 } brm) details.Add(brm);
        if (PiJson.Arr(feedback, "safetyRatings") is { Count: > 0 } ratings)
        {
            var list = new List<string>();
            foreach (var r in ratings.OfType<JsonObject>())
            {
                if (PiJson.Str(r, "category") is { Length: > 0 } cat)
                    list.Add(PiJson.Str(r, "probability") is { Length: > 0 } prob ? $"{cat} ({prob})" : cat);
            }
            if (list.Count > 0) details.Add($"Safety rating{(list.Count == 1 ? "" : "s")}: {string.Join(", ", list)}");
        }
        return string.Join(". ", details);
    }

    private static bool RequiresToolCallId(string modelId)
    {
        var major = GetGeminiMajorVersion(modelId);
        return modelId.StartsWith("claude-", StringComparison.Ordinal) || modelId.StartsWith("gpt-oss-", StringComparison.Ordinal) || major >= 3;
    }

    private static bool SupportsGoogleStrictToolSampling(ModelInfo model)
    {
        if (model.Compat is not null && PiJson.Bool(model.Compat, "supportsStrictMode") is { } b) return b;
        var major = GetGeminiMajorVersion(model.Id);
        return major >= 3;
    }

    private static string? ResolveThoughtSignature(bool sameProviderAndModel, string? signature)
    {
        if (!sameProviderAndModel || string.IsNullOrEmpty(signature)) return null;
        if (signature.Length % 4 != 0) return null;
        return Regex.IsMatch(signature, @"^[A-Za-z0-9+/_-]+={0,2}$") ? signature : null;
    }

    private static JsonArray? ConvertTools(List<JsonObject> tools, bool supportsStrict)
    {
        if (tools.Count == 0) return null;
        var decls = new JsonArray();
        foreach (var tool in tools)
        {
            var name = PiJson.Str(tool, "name") ?? "";
            var strict = ConstrainedSampling.ResolveJsonSchemaStrict(tool, supportsStrict);
            var parameters = ConstrainedSampling.GetJsonSchemaParameters(tool, strict);
            var decl = new JsonObject
            {
                ["name"] = name,
                ["description"] = PiJson.Str(tool, "description"),
            };
            if (parameters is not null) decl["parametersJsonSchema"] = RewriteConstAsEnum(parameters);
            decls.Add(decl);
        }
        return new JsonArray(new JsonObject { ["functionDeclarations"] = decls });
    }

    private static JsonNode? RewriteConstAsEnum(JsonNode? node)
    {
        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr) copy.Add(RewriteConstAsEnum(item));
            return copy;
        }
        if (node is not JsonObject obj) return node?.DeepClone();
        var result = new JsonObject();
        foreach (var (key, value) in obj)
        {
            if (key is "properties" or "patternProperties" or "$defs" or "definitions" or "dependentSchemas" or "dependencies")
                result[key] = RewriteConstAsEnum(value);
            else result[key] = RewriteConstAsEnum(value);
        }
        if (result["const"] is JsonValue cv && (cv.TryGetValue<string>(out _) || cv.TryGetValue<double>(out _) || cv.TryGetValue<long>(out _)) && result["enum"] is null)
        {
            result["enum"] = new JsonArray(result["const"]!.DeepClone());
            result.Remove("const");
        }
        return result;
    }

    private static JsonNode? MakeStrictJsonSchema(JsonNode? schema)
    {
        if (schema is not JsonObject obj) return schema?.DeepClone();
        var clone = (JsonObject)obj.DeepClone();
        var type = PiJson.Str(clone, "type");
        if (type != "object") return clone;
        var props = clone["properties"] as JsonObject ?? new JsonObject();
        var required = new HashSet<string>((clone["required"] as JsonArray ?? new JsonArray()).Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0));
        foreach (var (name, prop) in props.ToList())
        {
            var strictProp = MakeStrictJsonSchema(prop);
            if (!required.Contains(name) && !(strictProp is JsonObject po && (PiJson.Str(po, "type") == "null" || po["anyOf"] is not null)))
            {
                strictProp = new JsonObject { ["anyOf"] = new JsonArray(strictProp, new JsonObject { ["type"] = "null" }) };
            }
            props[name] = strictProp;
        }
        clone["properties"] = props;
        clone["required"] = new JsonArray(props.Select(kv => (JsonNode?)JsonValue.Create(kv.Key)).ToArray());
        clone["additionalProperties"] = false;
        return clone;
    }

    private static JsonArray ConvertMessages(ModelInfo model, List<JsonObject> messages)
    {
        var collapsed = Transcript.CollapseSystemMessages(messages);
        var conversation = collapsed.Skip(collapsed.Count > 0 && PiJson.Str(collapsed[0], "role") == "system" ? 1 : 0).ToList();
        var transformed = Transcript.TransformMessages(conversation, model, id =>
        {
            if (!RequiresToolCallId(model.Id)) return id;
            var cleaned = Regex.Replace(id, @"[^a-zA-Z0-9_-]", "_");
            return cleaned.Length > 64 ? cleaned[..64] : cleaned;
        });
        var contents = new JsonArray();
        foreach (var msg in transformed)
        {
            var role = PiJson.Str(msg, "role");
            if (role == "user")
            {
                JsonArray parts = new();
                if (msg["content"] is JsonValue uv && uv.TryGetValue<string>(out var us))
                    parts.Add(new JsonObject { ["text"] = Transcript.SanitizeSurrogates(us) });
                else if (msg["content"] is JsonArray uarr)
                {
                    foreach (var item in uarr.OfType<JsonObject>())
                    {
                        if (PiJson.Str(item, "type") == "text") parts.Add(new JsonObject { ["text"] = Transcript.SanitizeSurrogates(PiJson.Str(item, "text") ?? "") });
                        else if (PiJson.Str(item, "type") == "image")
                            parts.Add(new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = PiJson.Str(item, "mimeType"), ["data"] = PiJson.Str(item, "data") } });
                    }
                }
                if (parts.Count > 0) contents.Add(new JsonObject { ["role"] = "user", ["parts"] = parts });
            }
            else if (role == "assistant")
            {
                var parts = new JsonArray();
                var same = PiJson.Str(msg, "provider") == model.Provider && PiJson.Str(msg, "model") == model.Id;
                foreach (var block in (msg["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var bt = PiJson.Str(block, "type");
                    if (bt == "text")
                    {
                        var sig = ResolveThoughtSignature(same, PiJson.Str(block, "textSignature"));
                        var text = PiJson.Str(block, "text") ?? "";
                        if (string.IsNullOrWhiteSpace(text) && sig is null) continue;
                        var part = new JsonObject { ["text"] = Transcript.SanitizeSurrogates(text) };
                        if (sig is not null) part["thoughtSignature"] = sig;
                        parts.Add(part);
                    }
                    else if (bt == "thinking")
                    {
                        var thinking = PiJson.Str(block, "thinking") ?? "";
                        if (same)
                        {
                            var sig = ResolveThoughtSignature(same, PiJson.Str(block, "thinkingSignature"));
                            if (string.IsNullOrWhiteSpace(thinking) && sig is null) continue;
                            var part = new JsonObject { ["thought"] = true, ["text"] = Transcript.SanitizeSurrogates(thinking) };
                            if (sig is not null) part["thoughtSignature"] = sig;
                            parts.Add(part);
                        }
                        else if (!string.IsNullOrWhiteSpace(thinking)) parts.Add(new JsonObject { ["text"] = Transcript.SanitizeSurrogates(thinking) });
                    }
                    else if (bt == "toolCall")
                    {
                        var sig = ResolveThoughtSignature(same, PiJson.Str(block, "thoughtSignature"));
                        var fc = new JsonObject
                        {
                            ["name"] = PiJson.Str(block, "name") ?? "",
                            ["args"] = block["arguments"]?.DeepClone() ?? new JsonObject(),
                        };
                        if (RequiresToolCallId(model.Id)) fc["id"] = PiJson.Str(block, "id") ?? "";
                        var part = new JsonObject { ["functionCall"] = fc };
                        if (sig is not null) part["thoughtSignature"] = sig;
                        parts.Add(part);
                    }
                }
                if (parts.Count > 0) contents.Add(new JsonObject { ["role"] = "model", ["parts"] = parts });
            }
            else if (role == "toolResult")
            {
                var blocks = msg["content"] as JsonArray ?? new JsonArray();
                var textResult = string.Join("\n", blocks.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));
                var images = model.Input.Contains("image") ? blocks.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "image").ToList() : new List<JsonObject>();
                var hasText = textResult.Trim().Length > 0;
                var hasImages = images.Count > 0;
                var major = GetGeminiMajorVersion(model.Id);
                var supportsMultimodal = major == 0 || major >= 3;
                var responseValue = hasText ? Transcript.SanitizeSurrogates(textResult) : hasImages ? "(see attached image)" : "";
                var imageParts = new JsonArray();
                foreach (var img in images)
                    imageParts.Add(new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = PiJson.Str(img, "mimeType"), ["data"] = PiJson.Str(img, "data") } });
                var fr = new JsonObject
                {
                    ["name"] = PiJson.Str(msg, "toolName") ?? "",
                    ["response"] = PiJson.Bool(msg, "isError") == true
                        ? new JsonObject { ["error"] = responseValue }
                        : new JsonObject { ["output"] = responseValue },
                };
                if (hasImages && supportsMultimodal) fr["parts"] = imageParts.DeepClone();
                if (RequiresToolCallId(model.Id)) fr["id"] = PiJson.Str(msg, "toolCallId") ?? "";
                var frPart = new JsonObject { ["functionResponse"] = fr };
                var last = contents.Count > 0 ? contents[^1] as JsonObject : null;
                if (last is not null && PiJson.Str(last, "role") == "user" &&
                    (last["parts"] as JsonArray)?.OfType<JsonObject>().Any(p => p["functionResponse"] is not null) == true)
                    ((JsonArray)last["parts"]!).Add(frPart);
                else contents.Add(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(frPart) });
                if (hasImages && !supportsMultimodal)
                {
                    var extra = new JsonArray(new JsonObject { ["text"] = "Tool result image:" });
                    foreach (var p in imageParts) extra.Add(p!.DeepClone());
                    contents.Add(new JsonObject { ["role"] = "user", ["parts"] = extra });
                }
            }
        }
        return contents;
    }

    private async Task StreamToEventsAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, CancellationToken ct, List<ProviderEvent> events)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var output = Transcript.CreateAssistantMessage(model, "pending");
        var errorStatus = 0;
        string? errorBodyText = null;
        try
        {
            var apiKey = options.ApiKey?.Trim();
            if (_vertex && (string.IsNullOrEmpty(apiKey) || apiKey == "gcp-vertex-credentials" || apiKey == "ambient" || Regex.IsMatch(apiKey, @"^<[^>]+>$")))
                apiKey = null;
            if (!_vertex && string.IsNullOrEmpty(apiKey)) throw new InvalidOperationException($"No API key for provider: {model.Provider}");
            if (_vertex && apiKey is null)
            {
                // ADC path validates project/location before authentication.
                _ = BuildVertexUrl(model, options);
                throw new InvalidOperationException("Vertex AI application default credentials require network token acquisition");
            }
            var collapsed = Transcript.CollapseSystemMessages(agentMessages);
            var contents = ConvertMessages(model, agentMessages);
            var initialSystem = collapsed.Count > 0 && PiJson.Str(collapsed[0], "role") == "system" ? collapsed[0] : null;
            var currentTools = Transcript.GetCurrentTools(collapsed);
            var generationConfig = new JsonObject();
            if (options.Temperature is not null) generationConfig["temperature"] = options.Temperature.Value;
            var maxTokens = options.MaxTokens ?? model.MaxTokens;
            if (maxTokens > 0) generationConfig["maxOutputTokens"] = maxTokens;
            var supportsStrict = SupportsGoogleStrictToolSampling(model);
            string? functionCallingMode = null;
            if (currentTools.Count > 0)
            {
                var usesStrict = currentTools.Any(t => ConstrainedSampling.ResolveJsonSchemaStrict(t, supportsStrict) == true);
                if (options.ToolChoice is "none" or "any") functionCallingMode = options.ToolChoice == "none" ? "NONE" : "ANY";
                else if (usesStrict) functionCallingMode = "VALIDATED";
                else if (!string.IsNullOrEmpty(options.ToolChoice)) functionCallingMode = options.ToolChoice == "auto" ? "AUTO" : "AUTO";
            }
            var config = new JsonObject();
            if (generationConfig.Count > 0) foreach (var (k, v) in generationConfig) config[k] = v?.DeepClone();
            var systemText = initialSystem is not null ? SystemPromptBuilder.GetSystemMessageText(initialSystem) : "";
            if (systemText.Length > 0) config["systemInstruction"] = new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = Transcript.SanitizeSurrogates(systemText) }) };
            if (currentTools.Count > 0)
            {
                var tools = ConvertTools(currentTools, supportsStrict);
                if (tools is not null) config["tools"] = tools;
            }
            if (functionCallingMode is not null) config["toolConfig"] = new JsonObject { ["functionCallingConfig"] = new JsonObject { ["mode"] = functionCallingMode } };
            if (model.Reasoning)
            {
                var reasoning = options.Reasoning;
                string? clamped = reasoning is null ? null : ThinkingLevels.Clamp(model, reasoning);
                if (clamped is not null && clamped != "off" && !string.IsNullOrEmpty(clamped))
                {
                    var resolved = ResolveGoogleThinkingLevel(model, clamped);
                    var tc = new JsonObject { ["includeThoughts"] = true };
                    if (UsesGoogleThinkingLevel(model))
                    {
                        tc["thinkingLevel"] = resolved switch { "minimal" => "MINIMAL", "low" => "LOW", "medium" => "MEDIUM", "high" => "HIGH", "xhigh" => "XHIGH", _ => "THINKING_LEVEL_UNSPECIFIED" };
                    }
                    else tc["thinkingBudget"] = GetGoogleBudget(model, resolved, options.ThinkingBudgets);
                    config["thinkingConfig"] = tc;
                }
                else
                {
                    if (!UsesGoogleThinkingLevel(model)) config["thinkingConfig"] = new JsonObject { ["thinkingBudget"] = 0 };
                    else
                    {
                        var fallback = ThinkingLevels.Clamp(model, "off");
                        if (fallback != "off")
                        {
                            var resolved = ResolveGoogleThinkingLevel(model, fallback);
                            config["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = resolved switch { "minimal" => "MINIMAL", "low" => "LOW", "medium" => "MEDIUM", "high" => "HIGH", "xhigh" => "XHIGH", _ => "THINKING_LEVEL_UNSPECIFIED" } };
                        }
                        else config["thinkingConfig"] = new JsonObject { ["thinkingBudget"] = 0 };
                    }
                }
            }
            var parameters = new JsonObject
            {
                ["contents"] = contents,
                ["systemInstruction"] = config["systemInstruction"]?.DeepClone(),
                ["generationConfig"] = new JsonObject(),
                ["tools"] = config["tools"]?.DeepClone(),
            };
            parameters.Remove("systemInstruction");
            parameters.Remove("tools");
            if (config["systemInstruction"] is not null) parameters["systemInstruction"] = config["systemInstruction"]!.DeepClone();
            var genConfig = new JsonObject();
            foreach (var (k, v) in generationConfig) genConfig[k] = v?.DeepClone();
            if (config["thinkingConfig"] is not null) genConfig["thinkingConfig"] = config["thinkingConfig"]!.DeepClone();
            parameters["generationConfig"] = genConfig;
            if (config["tools"] is not null) parameters["tools"] = config["tools"]!.DeepClone();
            if (config["toolConfig"] is not null) parameters["toolConfig"] = config["toolConfig"]!.DeepClone();

            var headers = IdentityHeaders.ForTarget(model.Provider, model.BaseUrl);
            headers["x-goog-api-client"] = $"google-genai-sdk/3.6.1 gl-dotnet/{Environment.Version}";
            if (model.Headers is not null) foreach (var (k, v) in model.Headers) headers[k] = v;
            if (options.Headers is not null) foreach (var (k, v) in options.Headers) headers[k] = v;
            if (!string.IsNullOrEmpty(apiKey)) headers["x-goog-api-key"] = apiKey;
            headers["content-type"] = "application/json";
            headers["accept"] = "*/*";

            var url = _vertex
                ? BuildVertexUrl(model, options)
                : model.BaseUrl.TrimEnd('/') + $"/models/{model.Id}:streamGenerateContent?alt=sse";
            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var json = PiJson.Stringify(parameters);
            using var response = await ProviderRetry.SendAsync(async attemptCt =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, url);
                foreach (var (k, v) in headers)
                {
                    if (k.Equals("content-type", StringComparison.OrdinalIgnoreCase)) continue;
                    request.Headers.TryAddWithoutValidation(k, v);
                }
                var content = new ByteArrayContent(new UTF8Encoding(false).GetBytes(json));
                content.Headers.TryAddWithoutValidation("content-type", "application/json");
                request.Content = content;
                var sent = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptCt);
                request.Dispose();
                return sent;
            }, async (resp, failCt) =>
            {
                var body = await resp.Content.ReadAsStringAsync(failCt);
                errorStatus = (int)resp.StatusCode;
                errorBodyText = body;
                string? parsedMessage = null;
                try
                {
                    var parsed = PiJson.Parse(body) as JsonObject;
                    if (parsed?["error"] is JsonObject err)
                        parsedMessage = PiJson.Str(err, "message") ?? PiJson.Stringify(err);
                }
                catch { }
                return new ProviderHttpFailure(parsedMessage ?? body) { Status = errorStatus, Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), Body = body };
            }, options, ct);
            errorStatus = 0;
            errorBodyText = null;
            events.Add(new ProviderEvent { Type = "start", EventData = new JsonObject { ["type"] = "start" }, Partial = (JsonObject)output.DeepClone() });
            JsonObject? currentBlock = null;
            var receivedChunks = 0;
            string? promptBlockError = null;
            var blocks = (JsonArray)output["content"]!;
            void FinishCurrentBlock(bool emit, List<ProviderEvent>? target = null)
            {
                if (currentBlock is null) return;
                var idx = blocks.IndexOf(currentBlock);
                var list = target ?? events;
                if (currentBlock["type"]?.GetValue<string>() == "text")
                {
                    if (emit) list.Add(new ProviderEvent { Type = "text_end", EventData = new JsonObject { ["type"] = "text_end", ["contentIndex"] = idx, ["content"] = PiJson.Str(currentBlock, "text") ?? "" }, Partial = (JsonObject)output.DeepClone() });
                }
                else if (emit)
                    list.Add(new ProviderEvent { Type = "thinking_end", EventData = new JsonObject { ["type"] = "thinking_end", ["contentIndex"] = idx, ["content"] = PiJson.Str(currentBlock, "thinking") ?? "" }, Partial = (JsonObject)output.DeepClone() });
                currentBlock = null;
            }
            var sse = SseReader.ReadAsync(response.Content, ct);
            await foreach (var dataPayload in sse)
            {
                if (string.IsNullOrWhiteSpace(dataPayload)) continue;
                JsonObject? chunk;
                try { chunk = PiJson.Parse(dataPayload) as JsonObject; }
                catch { continue; }
                if (chunk is null) continue;
                receivedChunks++;
                if (PiJson.Obj(chunk, "promptFeedback") is { } feedback && PiJson.Str(feedback, "blockReason") is { Length: > 0 })
                    promptBlockError ??= FormatGooglePromptBlockError(_vertex ? "Google Vertex" : "Google", feedback);
                if (string.IsNullOrEmpty(PiJson.Str(output, "responseId")) && PiJson.Str(chunk, "responseId") is { Length: > 0 } rid)
                    output["responseId"] = rid;
                var pendingEvents = new List<ProviderEvent>();
                var candidate = (PiJson.Arr(chunk, "candidates")?.FirstOrDefault() as JsonObject);
                if (PiJson.Obj(candidate, "content") is { } cc && PiJson.Arr(cc, "parts") is { } parts)
                {
                    foreach (var part in parts.OfType<JsonObject>())
                    {
                        if (part.TryGetPropertyValue("text", out var textNode) && textNode is not null)
                        {
                            var text = PiJson.Str(part, "text") ?? "";
                            var isThinking = PiJson.Bool(part, "thought") == true;
                            if (currentBlock is null || (isThinking && PiJson.Str(currentBlock, "type") != "thinking") || (!isThinking && PiJson.Str(currentBlock, "type") != "text"))
                            {
                                FinishCurrentBlock(true, pendingEvents);
                                if (isThinking)
                                {
                                    currentBlock = new JsonObject { ["type"] = "thinking", ["thinking"] = "" };
                                    blocks.Add(currentBlock);
                                    pendingEvents.Add(new ProviderEvent { Type = "thinking_start", EventData = new JsonObject { ["type"] = "thinking_start", ["contentIndex"] = blocks.Count - 1 }, Partial = (JsonObject)output.DeepClone() });
                                }
                                else
                                {
                                    currentBlock = new JsonObject { ["type"] = "text", ["text"] = "" };
                                    blocks.Add(currentBlock);
                                    pendingEvents.Add(new ProviderEvent { Type = "text_start", EventData = new JsonObject { ["type"] = "text_start", ["contentIndex"] = blocks.Count - 1 }, Partial = (JsonObject)output.DeepClone() });
                                }
                            }
                            var sig = PiJson.Str(part, "thoughtSignature");
                            if (isThinking)
                            {
                                currentBlock!["thinking"] = (PiJson.Str(currentBlock, "thinking") ?? "") + text;
                                if (!string.IsNullOrEmpty(sig)) currentBlock["thinkingSignature"] = sig;
                                else if (currentBlock["thinkingSignature"] is null) currentBlock.Remove("thinkingSignature");
                                pendingEvents.Add(new ProviderEvent { Type = "thinking_delta", EventData = new JsonObject { ["type"] = "thinking_delta", ["contentIndex"] = blocks.IndexOf(currentBlock), ["delta"] = text }, Partial = (JsonObject)output.DeepClone() });
                            }
                            else
                            {
                                currentBlock!["text"] = (PiJson.Str(currentBlock, "text") ?? "") + text;
                                if (!string.IsNullOrEmpty(sig)) currentBlock["textSignature"] = sig;
                                else if (currentBlock["textSignature"] is null) currentBlock.Remove("textSignature");
                                pendingEvents.Add(new ProviderEvent { Type = "text_delta", EventData = new JsonObject { ["type"] = "text_delta", ["contentIndex"] = blocks.IndexOf(currentBlock), ["delta"] = text }, Partial = (JsonObject)output.DeepClone() });
                            }
                        }
                        if (part["functionCall"] is JsonObject fc)
                        {
                            FinishCurrentBlock(true, pendingEvents);
                            var name = PiJson.Str(fc, "name") ?? "";
                            var providedId = PiJson.Str(fc, "id");
                            var needsNew = string.IsNullOrEmpty(providedId) || blocks.OfType<JsonObject>().Any(b => PiJson.Str(b, "type") == "toolCall" && PiJson.Str(b, "id") == providedId);
                            var toolCallId = needsNew ? $"{name}_{PiJson.NowMs()}_{blocks.OfType<JsonObject>().Count(b => PiJson.Str(b, "type") == "toolCall") + 1}" : providedId!;
                            var args = PiJson.Obj(fc, "args") ?? new JsonObject();
                            var toolCall = new JsonObject
                            {
                                ["type"] = "toolCall",
                                ["id"] = toolCallId,
                                ["name"] = name,
                                ["arguments"] = args.DeepClone(),
                            };
                            if (PiJson.Str(part, "thoughtSignature") is { Length: > 0 } tsig) toolCall["thoughtSignature"] = tsig;
                            blocks.Add(toolCall);
                            var idx = blocks.Count - 1;
                            pendingEvents.Add(new ProviderEvent { Type = "toolcall_start", EventData = new JsonObject { ["type"] = "toolcall_start", ["contentIndex"] = idx }, Partial = (JsonObject)output.DeepClone() });
                            pendingEvents.Add(new ProviderEvent { Type = "toolcall_delta", EventData = new JsonObject { ["type"] = "toolcall_delta", ["contentIndex"] = idx, ["delta"] = PiJson.Stringify(args) }, Partial = (JsonObject)output.DeepClone() });
                            pendingEvents.Add(new ProviderEvent { Type = "toolcall_end", EventData = new JsonObject { ["type"] = "toolcall_end", ["contentIndex"] = idx, ["toolCall"] = toolCall.DeepClone() }, Partial = (JsonObject)output.DeepClone() });
                        }
                    }
                }
                if (candidate is not null && PiJson.Str(candidate, "finishReason") is { Length: > 0 } fr)
                {
                    output["rawStopReason"] = fr;
                    output["stopReason"] = fr switch
                    {
                        "STOP" => "stop",
                        "MAX_TOKENS" or "CONTINUATION" => "length",
                        _ => "error",
                    };
                    if (blocks.OfType<JsonObject>().Any(b => PiJson.Str(b, "type") == "toolCall") && PiJson.Str(output, "stopReason") == "stop")
                        output["stopReason"] = "toolUse";
                }
                if (PiJson.Obj(chunk, "usageMetadata") is { } um)
                {
                    long prompt = PiJson.Long(um, "promptTokenCount") ?? 0;
                    long cached = PiJson.Long(um, "cachedContentTokenCount") ?? 0;
                    long cand = PiJson.Long(um, "candidatesTokenCount") ?? 0;
                    long thoughts = PiJson.Long(um, "thoughtsTokenCount") ?? 0;
                    long total = PiJson.Long(um, "totalTokenCount") ?? 0;
                    var usage = new JsonObject
                    {
                        ["input"] = prompt - cached,
                        ["output"] = cand + thoughts,
                        ["cacheRead"] = cached,
                        ["cacheWrite"] = 0,
                        ["reasoning"] = thoughts,
                        ["totalTokens"] = total,
                        ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0 },
                    };
                    Transcript.CalculateCost(model, usage);
                    output["usage"] = usage;
                }
                foreach (var pe in pendingEvents)
                {
                    pe.Partial.Clear();
                    foreach (var (k, v) in output) pe.Partial[k] = v?.DeepClone();
                    events.Add(pe);
                }
            }
            FinishCurrentBlock(true);
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (PiJson.Str(output, "stopReason") == "pending")
            {
                if (promptBlockError is not null) throw new InvalidOperationException(promptBlockError);
                var label = receivedChunks == 1 ? "chunk" : "chunks";
                throw new InvalidOperationException($"{"Google" + (_vertex ? " Vertex" : "")} stream ended without a finish reason after receiving {receivedChunks} {label}");
            }
            if (PiJson.Str(output, "stopReason") is "aborted" or "error")
            {
                var errorMessage = PiJson.Str(output, "rawStopReason") is { Length: > 0 } raw ? $"Provider stopped with: {raw}" : "An unknown error occurred";
                throw new InvalidOperationException(errorMessage);
            }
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
            string errorMessage;
            if (isAbort) errorMessage = "Request was aborted";
            else if (errorStatus > 0)
            {
                try
                {
                    var parsed = PiJson.Parse(errorBodyText ?? "");
                    errorMessage = PiJson.Stringify(parsed!);
                }
                catch { errorMessage = errorBodyText ?? ex.Message; }
            }
            else errorMessage = ProviderHelpers.NodeConnectionError(ex, "google") ?? ex.Message;
            output["errorMessage"] = errorMessage;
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
