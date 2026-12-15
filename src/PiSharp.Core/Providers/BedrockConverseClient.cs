using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

internal sealed class BedrockServiceException : Exception
{
    public string ErrorName { get; }
    public int? Status { get; }
    public string? RequestId { get; }
    public BedrockServiceException(string errorName, string message, int? status = null, string? requestId = null) : base(message)
    {
        ErrorName = errorName; Status = status; RequestId = requestId;
    }
}

public sealed class BedrockConverseClient : ILlmClient
{
    private static readonly Dictionary<string, string> ErrorPrefixes = new()
    {
        ["InternalServerException"] = "Internal server error",
        ["ModelStreamErrorException"] = "Model stream error",
        ["ValidationException"] = "Validation error",
        ["ThrottlingException"] = "Throttling error",
        ["ServiceUnavailableException"] = "Service unavailable",
    };

    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase) { "authorization", "host" };

    private static bool IsReservedHeader(string key)
    {
        var lower = key.ToLowerInvariant();
        return lower.StartsWith("x-amz-", StringComparison.Ordinal) || ReservedHeaders.Contains(lower);
    }

    private static string EnvValue(LlmRequestOptions options, string name)
    {
        if (options.Env is not null && options.Env.TryGetValue(name, out var v) && !string.IsNullOrEmpty(v)) return v;
        return Environment.GetEnvironmentVariable(name) ?? "";
    }

    private static string? EnvOrNull(LlmRequestOptions options, string name)
    {
        var v = EnvValue(options, name);
        return string.IsNullOrEmpty(v) ? null : v;
    }

    private static bool IsClaude(ModelInfo model)
    {
        var id = model.Id.ToLowerInvariant();
        var name = model.Name.ToLowerInvariant();
        return id.Contains("anthropic.claude") || id.Contains("anthropic/claude") ||
               name.Contains("anthropic.claude") || name.Contains("anthropic/claude") || name.Contains("claude");
    }

    private static string[] MatchCandidates(ModelInfo model) =>
        new[] { model.Id, model.Name }.Where(x => !string.IsNullOrEmpty(x)).SelectMany(v =>
        {
            var l = v.ToLowerInvariant();
            return new[] { l, Regex.Replace(l, @"[\s_.:]+", "-") };
        }).ToArray();

    private static bool SupportsAdaptive(ModelInfo model) => MatchCandidates(model).Any(s =>
        s.Contains("opus-4-6") || s.Contains("opus-4-7") || s.Contains("opus-4-8") || s.Contains("opus-5") ||
        s.Contains("sonnet-4-6") || s.Contains("sonnet-5") || s.Contains("haiku-5") || s.Contains("fable-5"));

    private static bool SupportsNativeXhigh(ModelInfo model) => MatchCandidates(model).Any(s =>
        s.Contains("opus-4-7") || s.Contains("opus-4-8") || s.Contains("opus-5") || s.Contains("sonnet-5") ||
        s.Contains("haiku-5") || s.Contains("fable-5"));

    private static bool SupportsBlockBinding(ModelInfo model) => SupportsNativeXhigh(model);

    private static bool SupportsPromptCaching(ModelInfo model, LlmRequestOptions options)
    {
        var candidates = MatchCandidates(model);
        if (!candidates.Any(s => s.Contains("claude"))) return EnvValue(options, "AWS_BEDROCK_FORCE_CACHE") == "1";
        if (candidates.Any(s => s.Contains("fable-5") || s.Contains("opus-5") || s.Contains("sonnet-5") || s.Contains("haiku-5"))) return true;
        if (candidates.Any(s => s.Contains("-4-"))) return true;
        if (candidates.Any(s => s.Contains("claude-3-7-sonnet"))) return true;
        if (candidates.Any(s => s.Contains("claude-3-5-haiku"))) return true;
        return false;
    }

    private static string ResolveCacheRetention(LlmRequestOptions options)
    {
        if (!string.IsNullOrEmpty(options.CacheRetention)) return options.CacheRetention!;
        return EnvValue(options, "PI_CACHE_RETENTION") == "long" ? "long" : "short";
    }

    private static string? ConfiguredRegion(LlmRequestOptions options) =>
        EnvOrNull(options, "AWS_REGION") ?? EnvOrNull(options, "AWS_DEFAULT_REGION");

    private static string? StandardEndpointRegion(string? baseUrl)
    {
        if (string.IsNullOrEmpty(baseUrl)) return null;
        try
        {
            var host = new Uri(baseUrl).Host.ToLowerInvariant();
            var m = Regex.Match(host, @"^bedrock-runtime(?:-fips)?\.([a-z0-9-]+)\.amazonaws\.com(?:\.cn)?$");
            return m.Success ? m.Groups[1].Value : null;
        }
        catch { return null; }
    }

    private static bool SupportsReasoningSignature(ModelInfo model) => IsClaude(model);

    private static string Sanitize(string text) => Transcript.SanitizeSurrogates(text);

    private static JsonObject? TextBlockNonBlank(string? text)
    {
        var sanitized = Sanitize(text ?? "");
        return sanitized.Trim().Length == 0 ? null : new JsonObject { ["text"] = sanitized };
    }

    private static JsonObject RequiredTextBlock(string? text) => TextBlockNonBlank(text) ?? new JsonObject { ["text"] = "<empty>" };

    private static JsonNode SanitizeDocument(JsonNode? value)
    {
        if (value is JsonObject obj)
        {
            var outObj = new JsonObject();
            foreach (var (k, v) in obj)
            {
                if (k.Length == 0) continue;
                outObj[k] = SanitizeDocument(v);
            }
            return outObj;
        }
        if (value is JsonArray arr)
        {
            var outArr = new JsonArray();
            foreach (var v in arr) outArr.Add(SanitizeDocument(v));
            return outArr;
        }
        return value?.DeepClone() ?? JsonValue.Create((string?)null)!;
    }

    private static JsonObject CreateImageBlock(string mimeType, string data)
    {
        var format = mimeType switch
        {
            "image/jpeg" or "image/jpg" => "jpeg",
            "image/png" => "png",
            "image/gif" => "gif",
            "image/webp" => "webp",
            _ => throw new InvalidOperationException($"Unknown image type: {mimeType}"),
        };
        return new JsonObject
        {
            ["source"] = new JsonObject { ["bytes"] = data },
            ["format"] = format,
        };
    }

    private static JsonArray ConvertToolResultContent(JsonArray? content)
    {
        var result = new JsonArray();
        foreach (var block in (content ?? new JsonArray()).OfType<JsonObject>())
        {
            if (PiJson.Str(block, "type") == "image")
                result.Add(new JsonObject { ["image"] = CreateImageBlock(PiJson.Str(block, "mimeType") ?? "", PiJson.Str(block, "data") ?? "") });
            else if (PiJson.Str(block, "type") == "text")
            {
                var tb = TextBlockNonBlank(PiJson.Str(block, "text"));
                if (tb is not null) result.Add(tb);
            }
        }
        if (result.Count == 0) result.Add(new JsonObject { ["text"] = "<empty>" });
        return result;
    }

    private static (JsonArray Content, string Caption, List<JsonObject> Images)? SplitErrorToolResultImages(JsonObject msg, bool isClaude)
    {
        if (!isClaude || PiJson.Bool(msg, "isError") != true) return null;
        var content = msg["content"] as JsonArray ?? new JsonArray();
        var images = content.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "image").ToList();
        if (images.Count == 0) return null;
        const string errorPlaceholder = "(image attached after the tool results)";
        var replaced = new JsonArray();
        var prev = false;
        foreach (var block in content.OfType<JsonObject>())
        {
            if (PiJson.Str(block, "type") == "image")
            {
                if (!prev) replaced.Add(new JsonObject { ["type"] = "text", ["text"] = errorPlaceholder });
                prev = true;
            }
            else
            {
                replaced.Add(block.DeepClone());
                prev = PiJson.Str(block, "type") == "text" && PiJson.Str(block, "text") == errorPlaceholder;
            }
        }
        var toolId = PiJson.Str(msg, "toolCallId") ?? "";
        var toolName = PiJson.Str(msg, "toolName") ?? "";
        return (replaced, $"Images from the error result of tool call {toolId} ({toolName}):", images);
    }

    private static string NormalizeToolCallId(string id)
    {
        var sanitized = new string(id.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
        return sanitized.Length > 64 ? sanitized[..64] : sanitized;
    }

    private static JsonArray ConvertMessages(List<JsonObject> transformedMessages, ModelInfo model, string cacheRetention, LlmRequestOptions options)
    {
        var result = new JsonArray();
        var claude = IsClaude(model);
        for (var i = 0; i < transformedMessages.Count; i++)
        {
            var m = transformedMessages[i];
            var role = PiJson.Str(m, "role");
            if (role == "user")
            {
                var content = new JsonArray();
                if (m["content"] is JsonValue uv && uv.TryGetValue<string>(out var us))
                    content.Add(RequiredTextBlock(us));
                else if (m["content"] is JsonArray uarr)
                {
                    foreach (var c in uarr.OfType<JsonObject>())
                    {
                        var ctype = PiJson.Str(c, "type");
                        if (ctype == "text")
                        {
                            var tb = TextBlockNonBlank(PiJson.Str(c, "text"));
                            if (tb is not null) content.Add(tb);
                        }
                        else if (ctype == "image")
                            content.Add(new JsonObject { ["image"] = CreateImageBlock(PiJson.Str(c, "mimeType") ?? "", PiJson.Str(c, "data") ?? "") });
                    }
                    if (content.Count == 0) content.Add(new JsonObject { ["text"] = "<empty>" });
                }
                result.Add(new JsonObject { ["role"] = "user", ["content"] = content });
            }
            else if (role == "assistant")
            {
                var msgContent = m["content"] as JsonArray ?? new JsonArray();
                if (msgContent.Count == 0) continue;
                var contentBlocks = new JsonArray();
                foreach (var c in msgContent.OfType<JsonObject>())
                {
                    var ctype = PiJson.Str(c, "type");
                    if (ctype == "text")
                    {
                        var tb = TextBlockNonBlank(PiJson.Str(c, "text"));
                        if (tb is not null) contentBlocks.Add(tb);
                    }
                    else if (ctype == "toolCall")
                    {
                        contentBlocks.Add(new JsonObject
                        {
                            ["toolUse"] = new JsonObject
                            {
                                ["toolUseId"] = PiJson.Str(c, "id") ?? "",
                                ["name"] = PiJson.Str(c, "name") ?? "",
                                ["input"] = SanitizeDocument(c["arguments"] ?? new JsonObject()),
                            },
                        });
                    }
                    else if (ctype == "thinking")
                    {
                        if (model.Compat is not null && PiJson.Bool(model.Compat, "supportsReasoningReplay") == false) continue;
                        var redacted = PiJson.Bool(c, "redacted") == true;
                        var signature = PiJson.Str(c, "thinkingSignature");
                        if (redacted)
                        {
                            if (!string.IsNullOrEmpty(signature))
                            {
                                try
                                {
                                    // Replay the stored base64 payload as redactedContent.
                                    contentBlocks.Add(new JsonObject
                                    {
                                        ["reasoningContent"] = new JsonObject { ["redactedContent"] = signature },
                                    });
                                }
                                catch { }
                            }
                            continue;
                        }
                        var thinking = Sanitize(PiJson.Str(c, "thinking") ?? "");
                        if (thinking.Trim().Length == 0) continue;
                        if (SupportsReasoningSignature(model))
                        {
                            if (string.IsNullOrWhiteSpace(signature))
                                contentBlocks.Add(new JsonObject { ["text"] = thinking });
                            else
                                contentBlocks.Add(new JsonObject
                                {
                                    ["reasoningContent"] = new JsonObject
                                    {
                                        ["reasoningText"] = new JsonObject { ["text"] = thinking, ["signature"] = signature },
                                    },
                                });
                        }
                        else
                        {
                            contentBlocks.Add(new JsonObject
                            {
                                ["reasoningContent"] = new JsonObject { ["reasoningText"] = new JsonObject { ["text"] = thinking } },
                            });
                        }
                    }
                }
                if (contentBlocks.Count == 0) continue;
                result.Add(new JsonObject { ["role"] = "assistant", ["content"] = contentBlocks });
            }
            else if (role == "toolResult")
            {
                var toolResults = new JsonArray();
                var errorImages = new JsonArray();
                var j = i;
                while (j < transformedMessages.Count && PiJson.Str(transformedMessages[j], "role") == "toolResult")
                {
                    var toolMsg = transformedMessages[j];
                    var split = SplitErrorToolResultImages(toolMsg, claude);
                    var content = split?.Content ?? toolMsg["content"] as JsonArray;
                    toolResults.Add(new JsonObject
                    {
                        ["toolResult"] = new JsonObject
                        {
                            ["toolUseId"] = PiJson.Str(toolMsg, "toolCallId") ?? "",
                            ["content"] = ConvertToolResultContent(content),
                            ["status"] = PiJson.Bool(toolMsg, "isError") == true ? "error" : "success",
                        },
                    });
                    if (split is not null)
                    {
                        errorImages.Add(new JsonObject { ["text"] = split.Value.Caption });
                        foreach (var img in split.Value.Images)
                            errorImages.Add(new JsonObject { ["image"] = CreateImageBlock(PiJson.Str(img, "mimeType") ?? "", PiJson.Str(img, "data") ?? "") });
                    }
                    j++;
                }
                i = j - 1;
                var msgContent = new JsonArray();
                foreach (var t in toolResults) msgContent.Add(t);
                foreach (var t in errorImages) msgContent.Add(t);
                result.Add(new JsonObject { ["role"] = "user", ["content"] = msgContent });
            }
        }
        if (cacheRetention != "none" && SupportsPromptCaching(model, options) && result.Count > 0 && result[result.Count - 1] is JsonObject last && PiJson.Str(last, "role") == "user" && last["content"] is JsonArray lc)
        {
            var cp = new JsonObject { ["type"] = "default" };
            if (cacheRetention == "long") cp["ttl"] = "1h";
            lc.Add(new JsonObject { ["cachePoint"] = cp });
        }
        return result;
    }

    private static JsonArray? BuildSystemPrompt(string? prompt, ModelInfo model, string cacheRetention, LlmRequestOptions options)
    {
        if (string.IsNullOrEmpty(prompt)) return null;
        var blocks = new JsonArray { new JsonObject { ["text"] = Sanitize(prompt) } };
        if (cacheRetention != "none" && SupportsPromptCaching(model, options))
        {
            var cp = new JsonObject { ["type"] = "default" };
            if (cacheRetention == "long") cp["ttl"] = "1h";
            blocks.Add(new JsonObject { ["cachePoint"] = cp });
        }
        return blocks;
    }

    private static (JsonObject? ToolConfig, bool HasPreferredStrictTools) ConvertToolConfig(List<JsonObject> tools, string? toolChoice, bool supportsStrictMode, bool disablePreferredStrictTools)
    {
        if (tools.Count == 0 || toolChoice == "none") return (null, false);
        var hasPreferredStrict = false;
        var bedrockTools = new JsonArray();
        foreach (var tool in tools)
        {
            var config = PiJson.Obj(tool, "constrainedSampling");
            var preferred = config is not null && PiJson.Str(config, "type") == "json_schema" && PiJson.Str(config, "strict") == "prefer";
            bool? strict;
            if (disablePreferredStrictTools && preferred) strict = null;
            else strict = ConstrainedSampling.ResolveJsonSchemaStrict(tool, supportsStrictMode);
            if (strict == true && preferred) hasPreferredStrict = true;
            var spec = new JsonObject
            {
                ["name"] = PiJson.Str(tool, "name"),
                ["description"] = PiJson.Str(tool, "description"),
                ["inputSchema"] = new JsonObject { ["json"] = ConstrainedSampling.GetJsonSchemaParameters(tool, strict == true) },
            };
            if (strict == true) spec["strict"] = true;
            bedrockTools.Add(new JsonObject { ["toolSpec"] = spec });
        }
        JsonObject? choice = null;
        if (toolChoice == "auto") choice = new JsonObject { ["auto"] = new JsonObject() };
        else if (toolChoice == "any") choice = new JsonObject { ["any"] = new JsonObject() };
        else if (!string.IsNullOrEmpty(toolChoice) && toolChoice.StartsWith("tool:", StringComparison.Ordinal))
            choice = new JsonObject { ["tool"] = new JsonObject { ["name"] = toolChoice[5..] } };
        var tc = new JsonObject { ["tools"] = bedrockTools };
        if (choice is not null) tc["toolChoice"] = choice;
        return (tc, hasPreferredStrict);
    }

    private static JsonObject? BuildAdditionalModelRequestFields(ModelInfo model, LlmRequestOptions options)
    {
        if (!model.Reasoning) return null;
        var candidates = MatchCandidates(model);
        var isOpenAiGpt = candidates.Any(s => s.Contains("gpt-"));
        var claude = IsClaude(model);
        if (!claude && !isOpenAiGpt)
        {
            var level = string.IsNullOrEmpty(options.Reasoning) ? "off" : options.Reasoning!;
            var effort = model.ThinkingLevelMap?[level] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            return effort is null ? null : new JsonObject { ["reasoning_effort"] = effort };
        }
        if (string.IsNullOrEmpty(options.Reasoning) || options.Reasoning == "off")
        {
            if (claude) return null;
            // Reference for non-Claude GPT still reaches below with reasoning undefined? It returns undefined earlier for Claude only.
            if (string.IsNullOrEmpty(options.Reasoning)) return null;
        }
        async Task<string> MapEffort()
        {
            await Task.CompletedTask;
            var level = options.Reasoning ?? "high";
            if (level == "xhigh" && SupportsNativeXhigh(model)) return "xhigh";
            var mapped = model.ThinkingLevelMap?[level] is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms : null;
            if (mapped is not null) return mapped;
            return level switch { "minimal" or "low" => "low", "medium" => "medium", _ => "high" };
        }
        if (claude)
        {
            var isGov = (ConfiguredRegion(options)?.ToLowerInvariant().StartsWith("us-gov-") ?? false) ||
                        model.Id.StartsWith("us-gov.", StringComparison.OrdinalIgnoreCase) ||
                        model.Id.StartsWith("arn:aws-us-gov:", StringComparison.OrdinalIgnoreCase);
            string? display = isGov ? null : (options.ThinkingDisplay ?? "summarized");
            var useBlockBinding = !isGov && SupportsBlockBinding(model);
            var result = new JsonObject();
            if (SupportsAdaptive(model))
            {
                var thinking = new JsonObject { ["type"] = "adaptive" };
                if (display is not null) thinking["display"] = display;
                if (useBlockBinding) thinking["block_binding"] = new JsonObject { ["prefix_mismatch_behavior"] = "drop_block" };
                result["thinking"] = thinking;
                result["output_config"] = new JsonObject { ["effort"] = MapEffort().GetAwaiter().GetResult() };
                if (useBlockBinding) result["anthropic_beta"] = new JsonArray("thinking-binding-controls-2026-08-01");
            }
            else
            {
                var level = options.Reasoning ?? "high";
                var budgetKey = level is "xhigh" or "max" ? "high" : level;
                int defaultBudget = level switch { "minimal" => 1024, "low" => 2048, "medium" => 8192, _ => 16384 };
                var custom = options.ThinkingBudgets is not null && PiJson.Long(options.ThinkingBudgets, budgetKey) is { } cb ? cb : (long?)null;
                var budget = custom ?? defaultBudget;
                var thinking = new JsonObject { ["type"] = "enabled", ["budget_tokens"] = budget };
                if (display is not null) thinking["display"] = display;
                result["thinking"] = thinking;
                if (options.InterleavedThinking ?? true) result["anthropic_beta"] = new JsonArray("interleaved-thinking-2025-05-14");
            }
            return result;
        }
        if (candidates.Any(s => s.Contains("gpt-oss")))
        {
            var level = options.Reasoning ?? "high";
            return new JsonObject { ["reasoning_effort"] = level switch { "minimal" or "low" => "low", "medium" => "medium", _ => "high" } };
        }
        {
            var level = options.Reasoning ?? "off";
            var mapped = model.ThinkingLevelMap?[level] is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms : null;
            var effort = mapped ?? level switch { "minimal" or "low" => "low", "medium" => "medium", "high" => "high", "xhigh" => "xhigh", "max" => "max", _ => "low" };
            return new JsonObject { ["reasoning"] = new JsonObject { ["effort"] = effort } };
        }
    }

    private static string? BuildInitialSystemPrompt(List<JsonObject> collapsed)
    {
        if (collapsed.Count == 0 || PiJson.Str(collapsed[0], "role") != "system") return null;
        var text = SystemPromptBuilder.GetSystemMessageText(collapsed[0]);
        return text.Length == 0 ? null : text;
    }

    private static string EnvRegion(ModelInfo model, LlmRequestOptions options, out string baseUrl)
    {
        var configuredRegion = ConfiguredRegion(options);
        var hasAmbientProfile = EnvOrNull(options, "AWS_PROFILE") is not null;
        baseUrl = model.BaseUrl;
        var standardRegion = StandardEndpointRegion(baseUrl);
        var useExplicitEndpoint = standardRegion is null || (configuredRegion is null && !hasAmbientProfile);
        if (!useExplicitEndpoint)
        {
            // Standard endpoint overridden by explicit region/profile: use SDK's regional endpoint.
            if (!string.IsNullOrEmpty(baseUrl) && standardRegion == configuredRegion) return configuredRegion!;
            baseUrl = configuredRegion is not null ? $"https://bedrock-runtime.{configuredRegion}.amazonaws.com" : baseUrl;
            return configuredRegion ?? standardRegion ?? "us-east-1";
        }
        var arnMatch = Regex.Match(model.Id, @"^arn:aws(?:-[a-z0-9-]+)?:bedrock:([a-z0-9-]+):");
        if (arnMatch.Success) return arnMatch.Groups[1].Value;
        if (configuredRegion is not null) return configuredRegion;
        if (standardRegion is not null) return standardRegion;
        return !hasAmbientProfile ? "us-east-1" : configuredRegion ?? "us-east-1";
    }

    public async IAsyncEnumerable<ProviderEvent> StreamAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, [EnumeratorCancellation] CancellationToken ct)
    {
        var events = new List<ProviderEvent>();
        await StreamToEventsAsync(model, agentMessages, options, ct, events);
        foreach (var ev in events) yield return ev;
    }

    private static string ErrorMessage(Exception ex)
    {
        var retentionHint = Regex.IsMatch(ex.Message, "data retention mode", RegexOptions.IgnoreCase)
            ? " See https://docs.aws.amazon.com/bedrock/latest/userguide/data-retention.html for supported data retention modes."
            : "";
        if (ex is BedrockServiceException bse)
        {
            var prefix = ErrorPrefixes.TryGetValue(bse.ErrorName, out var p) ? p : bse.ErrorName;
            return $"{prefix}: {bse.Message}{retentionHint}";
        }
        return $"{ex.Message}{retentionHint}";
    }

    private static void AppendFailureDiagnostic(JsonObject output, Exception ex, string? fallbackRequestId)
    {
        var details = new JsonObject();
        if (ex is BedrockServiceException bse)
        {
            if (bse.Status is not null) details["status"] = bse.Status;
            if (bse.ErrorName.EndsWith("Exception", StringComparison.Ordinal)) details["errorCode"] = bse.ErrorName;
            var reqId = bse.RequestId ?? fallbackRequestId;
            if (!string.IsNullOrEmpty(reqId)) details["requestId"] = reqId;
        }
        else if (!string.IsNullOrEmpty(fallbackRequestId)) details["requestId"] = fallbackRequestId;
        if (details.Count == 0) return;
        if (output["diagnostics"] is not JsonArray diagnostics)
        {
            diagnostics = new JsonArray();
            output["diagnostics"] = diagnostics;
        }
        diagnostics.Add(new JsonObject { ["type"] = "bedrock_response_failure", ["timestamp"] = PiJson.NowMs(), ["details"] = details });
    }

    private static string FormatHttpError(int status, string? errorType, string body, string? requestId)
    {
        string name = "Unknown";
        if (!string.IsNullOrEmpty(errorType))
            name = errorType!.Split('#').Last().Split(':').Last();
        string message = body;
        try
        {
            var parsed = PiJson.Parse(body) as JsonObject;
            var kind = PiJson.Str(parsed, "__type") ?? PiJson.Str(parsed, "code");
            if (name == "Unknown" && !string.IsNullOrEmpty(kind)) name = kind.Split('#').Last().Split(':').Last();
            var msg = PiJson.Str(parsed, "message") ?? PiJson.Str(parsed, "Message");
            if (!string.IsNullOrEmpty(msg)) message = msg!;
        }
        catch { }
        return message;
    }

    private static string HmacHex(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(data))).ToLowerInvariant();
    }

    private static byte[] Hmac(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string SignV4(string method, string url, string region, string accessKey, string secretKey, string? sessionToken, byte[] body, Dictionary<string, string> headers, out string amzDate, out string authHeader)
    {
        var uri = new Uri(url);
        amzDate = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var date = amzDate[..8];
        region = string.IsNullOrEmpty(region) ? "us-east-1" : region;
        var payloadHash = Sha256Hex(body);
        headers["host"] = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        headers["content-length"] = body.Length.ToString(CultureInfo.InvariantCulture);
        headers["x-amz-content-sha256"] = payloadHash;
        headers["x-amz-date"] = amzDate;
        if (!string.IsNullOrEmpty(sessionToken)) headers["x-amz-security-token"] = sessionToken!;
        var sorted = headers.OrderBy(kv => kv.Key.ToLowerInvariant(), StringComparer.Ordinal).ToList();
        var canonicalHeaders = string.Join("", sorted.Select(kv => $"{kv.Key.ToLowerInvariant()}:{Regex.Replace(kv.Value.Trim(), @"\s+", " ")}\n"));
        var signedHeaders = string.Join(";", sorted.Select(kv => kv.Key.ToLowerInvariant()));
        var canonicalUri = uri.AbsolutePath.Length == 0 ? "/" : uri.AbsolutePath;
        var canonicalQuery = uri.Query.TrimStart('?');
        var canonicalRequest = $"{method}\n{canonicalUri}\n{canonicalQuery}\n{canonicalHeaders}\n{signedHeaders}\n{payloadHash}";
        var scope = $"{date}/{region}/bedrock/aws4_request";
        var stringToSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{scope}\n{Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest))}";
        var kDate = Hmac(Encoding.UTF8.GetBytes("AWS4" + secretKey), date);
        var kRegion = Hmac(kDate, region);
        var kService = Hmac(kRegion, "bedrock");
        var kSigning = Hmac(kService, "aws4_request");
        var signature = HmacHex(kSigning, stringToSign);
        authHeader = $"AWS4-HMAC-SHA256 Credential={accessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}";
        return authHeader;
    }

    private static uint Crc32(byte[] data, int offset, int count)
    {
        uint crc = 0xFFFFFFFF;
        for (var i = 0; i < count; i++)
        {
            crc ^= data[offset + i];
            for (var b = 0; b < 8; b++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    private sealed record EventStreamMessage(Dictionary<string, string> Headers, byte[] Payload);

    private static List<EventStreamMessage> DecodeEventStream(byte[] bytes)
    {
        var messages = new List<EventStreamMessage>();
        var pos = 0;
        while (pos + 16 <= bytes.Length)
        {
            var totalLength = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos, 4));
            var headersLength = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos + 4, 4));
            var preludeCrc = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos + 8, 4));
            if (totalLength < 16 || pos + totalLength > bytes.Length) throw new InvalidOperationException("Protocol error");
            var expectedPrelude = Crc32(bytes, pos, 8);
            if (preludeCrc != expectedPrelude) throw new InvalidOperationException("Protocol error");
            var messageCrc = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos + totalLength - 4, 4));
            var expectedMessage = Crc32(bytes, pos, totalLength - 4);
            if (messageCrc != expectedMessage) throw new InvalidOperationException("Protocol error");
            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            var hp = pos + 12;
            var hend = hp + headersLength;
            while (hp < hend)
            {
                var nameLen = bytes[hp++];
                var name = Encoding.UTF8.GetString(bytes, hp, nameLen); hp += nameLen;
                var type = bytes[hp++];
                string value;
                if (type == 7)
                {
                    var vlen = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(hp, 2)); hp += 2;
                    value = Encoding.UTF8.GetString(bytes, hp, vlen); hp += vlen;
                }
                else if (type == 0) { value = "true"; }
                else if (type == 1) { value = "false"; }
                else if (type == 4) { value = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(hp, 4)).ToString(); hp += 4; }
                else if (type == 5) { value = BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(hp, 8)).ToString(); hp += 8; }
                else if (type == 6)
                {
                    var vlen = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(hp, 2)); hp += 2;
                    value = Convert.ToBase64String(bytes, hp, vlen); hp += vlen;
                }
                else if (type == 9) { value = ""; }
                else throw new InvalidOperationException("Protocol error");
                headers[name] = value;
            }
            var payloadLen = totalLength - 16 - headersLength;
            var payload = bytes.AsSpan(pos + 12 + headersLength, payloadLen).ToArray();
            messages.Add(new EventStreamMessage(headers, payload));
            pos += totalLength;
        }
        return messages;
    }

    private async Task StreamToEventsAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, CancellationToken ct, List<ProviderEvent> events)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var output = Transcript.CreateAssistantMessage(model, "pending");
        var llmMessages = Transcript.ConvertToLlm(agentMessages);
        var collapsed = Transcript.CollapseSystemMessages(llmMessages);
        var cacheRetention = ResolveCacheRetention(options);
        string? responseRequestId = null;
        try
        {
            // Build request payload.
            var initialSystemPrompt = BuildInitialSystemPrompt(collapsed);
            var conversationMessages = collapsed.Count > 0 && PiJson.Str(collapsed[0], "role") == "system" ? collapsed.Skip(1).ToList() : collapsed;
            var transformed = Transcript.TransformMessages(conversationMessages, model, NormalizeToolCallId);
            var requestMessages = ConvertMessages(transformed, model, cacheRetention, options);
            var system = BuildSystemPrompt(initialSystemPrompt, model, cacheRetention, options);
            var currentTools = Transcript.GetCurrentTools(collapsed);
            var supportsStrict = model.Compat is not null && PiJson.Bool(model.Compat, "supportsStrictMode") == true;
            var tools = ConvertToolConfig(currentTools, options.ToolChoice, supportsStrict, false);
            var inferenceMaxTokens = options.MaxTokens ?? model.MaxTokens;
            var inferenceConfig = new JsonObject();
            if (inferenceMaxTokens > 0) inferenceConfig["maxTokens"] = inferenceMaxTokens;
            if (options.Temperature is not null) inferenceConfig["temperature"] = options.Temperature.Value;
            var body = new JsonObject
            {
                ["messages"] = requestMessages,
                ["inferenceConfig"] = inferenceConfig,
            };
            if (system is not null) body["system"] = system;
            if (tools.ToolConfig is not null) body["toolConfig"] = tools.ToolConfig;
            var additional = BuildAdditionalModelRequestFields(model, options);
            if (additional is not null) body["additionalModelRequestFields"] = additional;

            var region = EnvRegion(model, options, out var endpoint);
            var url = endpoint.TrimEnd('/') + "/model/" + Uri.EscapeDataString(model.Id) + "/converse-stream";
            var bodyBytes = Encoding.UTF8.GetBytes(PiJson.Stringify(body));

            var skipAuth = EnvValue(options, "AWS_BEDROCK_SKIP_AUTH") == "1";
            var bearer = options.ApiKey is not null && options.ApiKey != "ambient" ? options.ApiKey : EnvOrNull(options, "AWS_BEARER_TOKEN_BEDROCK");
            var useBearer = !skipAuth && !string.IsNullOrEmpty(bearer);
            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            headers["content-type"] = "application/json";
            headers["amz-sdk-invocation-id"] = Guid.NewGuid().ToString();
            headers["amz-sdk-request"] = "attempt=1; max=3";
            headers["x-amz-user-agent"] = $"aws-sdk-js/3.1126.0 pi/{VersionInfo.PiVersion}";
            headers["user-agent"] = $"aws-sdk-js/3.1126.0 ua/2.1 pi/{VersionInfo.PiVersion}";
            if (model.Headers is not null)
                foreach (var (k, v) in model.Headers)
                    if (!IsReservedHeader(k)) headers[k] = v;
            if (options.Headers is not null)
                foreach (var (k, v) in options.Headers)
                    if (!IsReservedHeader(k)) headers[k] = v;

            string? authHeader;
            string amzDate = "";
            if (useBearer)
            {
                authHeader = $"Bearer {bearer}";
            }
            else
            {
                string accessKey, secretKey;
                string? sessionToken = null;
                if (skipAuth)
                {
                    accessKey = "dummy-access-key"; secretKey = "dummy-secret-key";
                }
                else
                {
                    accessKey = EnvValue(options, "AWS_ACCESS_KEY_ID");
                    secretKey = EnvValue(options, "AWS_SECRET_ACCESS_KEY");
                    sessionToken = EnvOrNull(options, "AWS_SESSION_TOKEN");
                    if (string.IsNullOrEmpty(accessKey) || string.IsNullOrEmpty(secretKey))
                    {
                        accessKey = "dummy-access-key"; secretKey = "dummy-secret-key";
                    }
                }
                var signedHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (k, v) in headers)
                    if (!k.Equals("user-agent", StringComparison.OrdinalIgnoreCase) && !k.Equals("authorization", StringComparison.OrdinalIgnoreCase))
                        signedHeaders[k] = v;
                SignV4("POST", url, region, accessKey, secretKey, sessionToken, bodyBytes, signedHeaders, out amzDate, out authHeader);
                // Keep the signed x-amz headers in our outgoing header set.
                foreach (var (k, v) in signedHeaders)
                    if (k.Equals("x-amz-security-token", StringComparison.OrdinalIgnoreCase) || k.Equals("x-amz-content-sha256", StringComparison.OrdinalIgnoreCase) || k.Equals("x-amz-date", StringComparison.OrdinalIgnoreCase))
                        headers[k] = v;
            }
            headers["authorization"] = authHeader!;

            using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            HttpResponseMessage? response = null;
            try
            {
                response = await ProviderRetry.SendAsync(async attemptCt =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, url);
                    foreach (var (k, v) in headers)
                    {
                        if (k.Equals("content-type", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("content-length", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("host", StringComparison.OrdinalIgnoreCase)) continue;
                        req.Headers.TryAddWithoutValidation(k, v);
                    }
                    var content = new ByteArrayContent(bodyBytes);
                    content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
                    content.Headers.ContentLength = bodyBytes.Length;
                    req.Content = content;
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(attemptCt);
                    if (options.TimeoutMs is { } timeoutMs && timeoutMs > 0) cts.CancelAfter(timeoutMs);
                    try
                    {
                        var sent = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                        req.Dispose();
                        return sent;
                    }
                    catch (OperationCanceledException) when (!attemptCt.IsCancellationRequested)
                    {
                        req.Dispose();
                        throw new ProviderTimeoutException("Request timed out");
                    }
                    catch
                    {
                        req.Dispose();
                        throw;
                    }
                }, async (resp, failCt) =>
                {
                    responseRequestId = resp.Headers.TryGetValues("x-amzn-requestid", out var vals) ? vals.FirstOrDefault() : null;
                    var errorType = resp.Headers.TryGetValues("x-amzn-errortype", out var et) ? et.FirstOrDefault() : null;
                    var raw = await resp.Content.ReadAsStringAsync(failCt);
                    var message = FormatHttpError((int)resp.StatusCode, errorType, raw, responseRequestId);
                    var name = string.IsNullOrEmpty(errorType) ? "Unknown" : errorType!.Split('#').Last().Split(':').Last();
                    return new ProviderHttpFailure(message)
                    {
                        Status = (int)resp.StatusCode,
                        Headers = ProviderRetry.HeaderDict(resp),
                        Body = raw,
                    };
                }, options, ct);

                responseRequestId = response.Headers.TryGetValues("x-amzn-requestid", out var rv) ? rv.FirstOrDefault() : responseRequestId;
                events.Add(new ProviderEvent { Type = "start", EventData = new JsonObject { ["type"] = "start" }, Partial = (JsonObject)output.DeepClone() });

                var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                var messages = DecodeEventStream(bytes);
                var openBlocks = new Dictionary<int, OpenBlock>();
                var descriptors = new List<(string Type, JsonObject Data, JsonObject Partial)>();
                void Push(string type, JsonObject data)
                {
                    descriptors.Add((type, data, (JsonObject)output.DeepClone()));
                }
                var blocks = (JsonArray)output["content"]!;

                foreach (var msg in messages)
                {
                    if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                    msg.Headers.TryGetValue(":message-type", out var messageType);
                    msg.Headers.TryGetValue(":event-type", out var eventType);
                    JsonObject? payload = null;
                    if (msg.Payload.Length > 0)
                    {
                        try { payload = PiJson.Parse(Encoding.UTF8.GetString(msg.Payload)) as JsonObject; } catch { payload = null; }
                    }
                    if (messageType is "exception" or "error")
                    {
                        msg.Headers.TryGetValue(":exception-type", out var exceptionType);
                        var exName = exceptionType ?? "Unknown";
                        if (exName.Length > 0) exName = char.ToUpperInvariant(exName[0]) + exName[1..];
                        var remote = PiJson.Str(payload, "message") ?? PiJson.Str(payload, "Message") ?? eventType ?? exName;
                        throw new BedrockServiceException(exName, remote, null, responseRequestId);
                    }
                    if (eventType == "messageStart")
                    {
                        var role = PiJson.Str(payload, "role");
                        if (role is not null && role != "assistant")
                            throw new InvalidOperationException("Unexpected assistant message start but got user message start instead");
                    }
                    else if (eventType == "contentBlockStart" && payload is not null)
                    {
                        var idx = (int)(PiJson.Long(payload, "contentBlockIndex") ?? 0);
                        var startObj = PiJson.Obj(payload, "start");
                        var toolUse = PiJson.Obj(startObj, "toolUse");
                        if (toolUse is not null)
                        {
                            var block = new JsonObject
                            {
                                ["type"] = "toolCall",
                                ["id"] = PiJson.Str(toolUse, "toolUseId") ?? "",
                                ["name"] = PiJson.Str(toolUse, "name") ?? "",
                                ["arguments"] = new JsonObject(),
                            };
                            blocks.Add(block);
                            var ci = blocks.Count - 1;
                            openBlocks[idx] = new OpenBlock(ci, new ToolCallArgumentsBuffer());
                            Push("toolcall_start", new JsonObject { ["type"] = "toolcall_start", ["contentIndex"] = ci });
                        }
                    }
                    else if (eventType == "contentBlockDelta" && payload is not null)
                    {
                        var idx = (int)(PiJson.Long(payload, "contentBlockIndex") ?? 0);
                        var delta = PiJson.Obj(payload, "delta") ?? new JsonObject();
                        openBlocks.TryGetValue(idx, out var open);
                        JsonObject? block = open is null ? null : blocks[open.ContentIndex] as JsonObject;
                        if (delta.ContainsKey("text"))
                        {
                            var text = PiJson.Str(delta, "text") ?? "";
                            if (open is null)
                            {
                                block = new JsonObject { ["type"] = "text", ["text"] = "" };
                                blocks.Add(block);
                                open = new OpenBlock(blocks.Count - 1, null);
                                openBlocks[idx] = open;
                                Push("text_start", new JsonObject { ["type"] = "text_start", ["contentIndex"] = open.ContentIndex });
                            }
                            if (block is not null && PiJson.Str(block, "type") == "text")
                            {
                                block["text"] = (PiJson.Str(block, "text") ?? "") + text;
                                Push("text_delta", new JsonObject { ["type"] = "text_delta", ["contentIndex"] = open!.ContentIndex, ["delta"] = text });
                            }
                        }
                        else if (delta["toolUse"] is JsonObject tu && block is not null && PiJson.Str(block, "type") == "toolCall" && open?.Arguments is not null)
                        {
                            var input = PiJson.Str(tu, "input") ?? "";
                            block["arguments"] = open.Arguments.Append(input);
                            Push("toolcall_delta", new JsonObject { ["type"] = "toolcall_delta", ["contentIndex"] = open.ContentIndex, ["delta"] = input });
                        }
                        else if (delta["reasoningContent"] is JsonObject rc)
                        {
                            if (open is null)
                            {
                                block = new JsonObject { ["type"] = "thinking", ["thinking"] = "", ["thinkingSignature"] = "" };
                                blocks.Add(block);
                                open = new OpenBlock(blocks.Count - 1, null);
                                openBlocks[idx] = open;
                                Push("thinking_start", new JsonObject { ["type"] = "thinking_start", ["contentIndex"] = open.ContentIndex });
                            }
                            if (block is not null && PiJson.Str(block, "type") == "thinking")
                            {
                                if (PiJson.Str(rc, "text") is { } rtext && rtext.Length > 0)
                                {
                                    block["thinking"] = (PiJson.Str(block, "thinking") ?? "") + rtext;
                                    Push("thinking_delta", new JsonObject { ["type"] = "thinking_delta", ["contentIndex"] = open!.ContentIndex, ["delta"] = rtext });
                                }
                                if (PiJson.Str(rc, "signature") is { } sig && sig.Length > 0 && PiJson.Bool(block, "redacted") != true)
                                    block["thinkingSignature"] = (PiJson.Str(block, "thinkingSignature") ?? "") + sig;
                                if (PiJson.Str(rc, "redactedContent") is { } redactedB64 && redactedB64.Length > 0)
                                {
                                    if (PiJson.Bool(block, "redacted") != true)
                                    {
                                        block["redacted"] = true;
                                        block["thinkingSignature"] = "";
                                        block["thinking"] = (PiJson.Str(block, "thinking") ?? "") + "[Reasoning redacted]";
                                        Push("thinking_delta", new JsonObject { ["type"] = "thinking_delta", ["contentIndex"] = open!.ContentIndex, ["delta"] = "[Reasoning redacted]" });
                                    }
                                    open!.RedactedByteStrings.Add(redactedB64);
                                }
                            }
                        }
                    }
                    else if (eventType == "contentBlockStop" && payload is not null)
                    {
                        var idx = (int)(PiJson.Long(payload, "contentBlockIndex") ?? 0);
                        if (!openBlocks.TryGetValue(idx, out var open)) continue;
                        openBlocks.Remove(idx);
                        var block = blocks[open.ContentIndex] as JsonObject;
                        if (block is null) continue;
                        switch (PiJson.Str(block, "type"))
                        {
                            case "text":
                                Push("text_end", new JsonObject { ["type"] = "text_end", ["contentIndex"] = open.ContentIndex, ["content"] = PiJson.Str(block, "text") ?? "" });
                                break;
                            case "thinking":
                                if (open.RedactedByteStrings.Count > 0)
                                {
                                    var combined = open.RedactedByteStrings.SelectMany(Convert.FromBase64String).ToArray();
                                    block["thinkingSignature"] = Convert.ToBase64String(combined);
                                    open.RedactedByteStrings.Clear();
                                }
                                Push("thinking_end", new JsonObject { ["type"] = "thinking_end", ["contentIndex"] = open.ContentIndex, ["content"] = PiJson.Str(block, "thinking") ?? "" });
                                break;
                            case "toolCall":
                                if (open.Arguments is not null)
                                {
                                    var parsed = open.Arguments.Finish();
                                    block["arguments"] = parsed.Arguments;
                                    if (parsed.Error is not null) block["argumentsError"] = parsed.Error;
                                }
                                Push("toolcall_end", new JsonObject { ["type"] = "toolcall_end", ["contentIndex"] = open.ContentIndex, ["toolCall"] = block.DeepClone() });
                                break;
                        }
                    }
                    else if (eventType == "messageStop" && payload is not null)
                    {
                        var reason = PiJson.Str(payload, "stopReason");
                        output["rawStopReason"] = reason;
                        var (stopReason, errorMessage) = MapStopReason(reason);
                        output["stopReason"] = stopReason;
                        if (errorMessage is not null) output["errorMessage"] = errorMessage;
                    }
                    else if (eventType == "metadata" && payload is not null)
                    {
                        if (PiJson.Obj(payload, "usage") is { } usage)
                        {
                            var u = new JsonObject
                            {
                                ["input"] = PiJson.Long(usage, "inputTokens") ?? 0,
                                ["output"] = PiJson.Long(usage, "outputTokens") ?? 0,
                                ["cacheRead"] = PiJson.Long(usage, "cacheReadInputTokens") ?? 0,
                                ["cacheWrite"] = PiJson.Long(usage, "cacheWriteInputTokens") ?? 0,
                                ["totalTokens"] = PiJson.Long(usage, "totalTokens") ?? ((PiJson.Long(usage, "inputTokens") ?? 0) + (PiJson.Long(usage, "outputTokens") ?? 0)),
                            };
                            if (PiJson.Arr(usage, "cacheDetails") is { } details)
                            {
                                long c1h = 0;
                                foreach (var d in details.OfType<JsonObject>())
                                    if (PiJson.Str(d, "ttl") == "1h") c1h += PiJson.Long(d, "inputTokens") ?? 0;
                                u["cacheWrite1h"] = c1h;
                            }
                            Transcript.CalculateCost(model, u);
                            output["usage"] = u;
                        }
                    }
                }
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                if (PiJson.Str(output, "stopReason") == "pending") throw new InvalidOperationException("Bedrock stream ended without a stop reason");
                if (PiJson.Str(output, "stopReason") is "error" or "aborted")
                    throw new InvalidOperationException(PiJson.Str(output, "errorMessage") ?? "An unknown error occurred");
                // Flush any open redacted content (stream can end without contentBlockStop).
                foreach (var open in openBlocks.Values)
                {
                    if (open.RedactedByteStrings.Count > 0 && blocks[open.ContentIndex] is JsonObject ob)
                    {
                        ob["thinkingSignature"] = Convert.ToBase64String(open.RedactedByteStrings.SelectMany(Convert.FromBase64String).ToArray());
                    }
                }
                foreach (var d in descriptors)
                    events.Add(new ProviderEvent { Type = d.Type, EventData = d.Data, Partial = d.Partial });
                output["durationMs"] = (int)Math.Round(started.Elapsed.TotalMilliseconds);
                events.Add(new ProviderEvent
                {
                    Type = "done",
                    EventData = new JsonObject { ["type"] = "done", ["reason"] = PiJson.Str(output, "stopReason") },
                    Partial = (JsonObject)output.DeepClone(),
                    Final = (JsonObject)output.DeepClone(),
                });
            }
            finally
            {
                response?.Dispose();
            }
        }
        catch (Exception ex)
        {
            var isAbort = ct.IsCancellationRequested || ex is OperationCanceledException;
            output["stopReason"] = isAbort ? "aborted" : "error";
            if (isAbort) output["errorMessage"] = "Request was aborted";
            else if (ex is ProviderHttpFailure phf)
            {
                var name = phf.Headers.TryGetValue("x-amzn-errortype", out var et) ? et.Split('#').Last().Split(':').Last() : "Unknown";
                var bse = new BedrockServiceException(name, phf.Message, phf.Status, responseRequestId);
                output["errorMessage"] = ErrorMessage(bse);
                AppendFailureDiagnostic(output, bse, responseRequestId);
            }
            else if (ex is BedrockServiceException bse2)
            {
                output["errorMessage"] = ErrorMessage(bse2);
                AppendFailureDiagnostic(output, bse2, responseRequestId);
            }
            else
            {
                output["errorMessage"] = ErrorMessage(ex);
                AppendFailureDiagnostic(output, ex, responseRequestId);
            }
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

    private sealed class OpenBlock
    {
        public int ContentIndex { get; }
        public ToolCallArgumentsBuffer? Arguments { get; }
        public List<string> RedactedByteStrings { get; } = new();
        public OpenBlock(int contentIndex, ToolCallArgumentsBuffer? arguments) { ContentIndex = contentIndex; Arguments = arguments; }
    }

    private sealed class ToolCallArgumentsBuffer
    {
        private readonly StringBuilder _raw = new();
        public JsonObject Append(string delta)
        {
            _raw.Append(delta);
            return ParsePartial(_raw.ToString());
        }
        public (JsonObject Arguments, string? Error) Finish()
        {
            var parsed = OpenAiCompletionsClient.ParseToolCallArguments(_raw.ToString());
            return (parsed.Arguments, parsed.Error);
        }
        private static JsonObject ParsePartial(string raw)
        {
            try { return PiJson.Parse(raw) as JsonObject ?? new JsonObject(); }
            catch
            {
                var s = raw.TrimEnd();
                if (s.StartsWith('{'))
                {
                    var inString = false; var escape = false; var depth = 0;
                    foreach (var c in s)
                    {
                        if (escape) { escape = false; continue; }
                        if (c == '\\') { escape = true; continue; }
                        if (c == '"') inString = !inString;
                        else if (!inString && c == '{') depth++;
                        else if (!inString && c == '}') depth--;
                    }
                    if (inString) s += "\"";
                    s = s.TrimEnd(',', ':') + new string('}', Math.Max(0, depth));
                    try { return PiJson.Parse(s) as JsonObject ?? new JsonObject(); } catch { }
                }
                return new JsonObject();
            }
        }
    }

    private static (string StopReason, string? ErrorMessage) MapStopReason(string? reason) => reason switch
    {
        "end_turn" or "stop_sequence" => ("stop", null),
        "max_tokens" or "model_context_window_exceeded" => ("length", null),
        "tool_use" => ("toolUse", null),
        _ => ("error", string.IsNullOrEmpty(reason) ? null : $"Provider stopped with: {reason}"),
    };
}
