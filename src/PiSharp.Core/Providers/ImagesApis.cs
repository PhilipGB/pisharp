using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

public static class ImageApiHelpers
{
    public static readonly Regex DataUrlRegex = new(@"^data:([^;]+);base64,(.+)$", RegexOptions.Compiled);

    public static JsonObject CreateResult(ModelInfo model) => new()
    {
        ["api"] = model.Api,
        ["provider"] = model.Provider,
        ["model"] = model.Id,
        ["output"] = new JsonArray(),
        ["stopReason"] = "stop",
        ["timestamp"] = PiJson.NowMs(),
    };

    public static JsonObject Fail(JsonObject output, string message)
    {
        output["stopReason"] = "error";
        output["errorMessage"] = message;
        return output;
    }

    public static JsonObject ErrorResult(ModelInfo model, Exception error, bool aborted)
    {
        var result = CreateResult(model);
        result["stopReason"] = aborted ? "aborted" : "error";
        result["errorMessage"] = error.Message;
        return result;
    }

    public static JsonObject? ParseDataUrl(string value)
    {
        var match = DataUrlRegex.Match(value);
        if (!match.Success) return null;
        return new JsonObject
        {
            ["type"] = "image",
            ["mimeType"] = match.Groups[1].Value,
            ["data"] = match.Groups[2].Value,
        };
    }

    public static string? ParseOpenRouterError(JsonNode? value)
    {
        if (value is not JsonObject obj) return null;
        if (MediaJson.String(obj, "message") is { } message && message.Trim().Length > 0) return message.Trim();
        var code = obj.TryGetPropertyValue("code", out var codeNode) ? codeNode : null;
        if (MediaJson.String(code) is { } strCode && strCode.Trim().Length > 0) return $"Provider error ({strCode.Trim()})";
        if (MediaJson.Number(code) is { } numCode)
        {
            var codeText = MediaJson.jsString(code);
            if (codeText.Trim().Length > 0) return $"Provider error ({codeText.Trim()})";
        }
        return null;
    }

    public static void ApplyOpenRouterReportedCost(JsonObject usage, JsonObject reported)
    {
        if (!reported.TryGetPropertyValue("cost", out var costNode) || !MediaJson.IsValidCost(costNode)) return;
        var cost = MediaJson.Number(costNode)!.Value;
        var isByok = MediaJson.Bool(reported, "is_byok");
        if (isByok == false)
        {
            var usageCost = (JsonObject)usage["cost"]!;
            usageCost["total"] = cost;
            usageCost["totalFromProvider"] = true;
            return;
        }
        if (isByok == true)
        {
            if (reported["cost_details"] is not JsonObject details) return;
            if (!details.TryGetPropertyValue("upstream_inference_cost", out var upstreamNode)) return;
            double upstream;
            if (upstreamNode is null)
            {
                if (!MediaJson.IsValidCost(details, "upstream_inference_prompt_cost", out var promptCost) ||
                    !MediaJson.IsValidCost(details, "upstream_inference_completions_cost", out var completionCost)) return;
                upstream = promptCost + completionCost;
            }
            else
            {
                if (!MediaJson.IsValidCost(upstreamNode)) return;
                upstream = MediaJson.Number(upstreamNode)!.Value;
            }
            var usageCost = (JsonObject)usage["cost"]!;
            usageCost["total"] = cost + upstream;
            usageCost["totalFromProvider"] = true;
        }
    }

    public static JsonObject? ParseOpenRouterImageUsage(JsonNode? value, ModelInfo model, bool allowDirectCostWithoutByok = false)
    {
        if (value is not JsonObject obj) return null;
        var promptTokens = MediaJson.FiniteNonNegative(obj, "prompt_tokens");
        var promptDetails = obj["prompt_tokens_details"] as JsonObject;
        var reportedCachedTokens = MediaJson.FiniteNonNegative(promptDetails, "cached_tokens");
        var cacheWriteTokens = MediaJson.FiniteNonNegative(promptDetails, "cache_write_tokens");
        var cacheReadTokens = cacheWriteTokens > 0 ? Math.Max(0, reportedCachedTokens - cacheWriteTokens) : reportedCachedTokens;
        var input = Math.Max(0, promptTokens - cacheReadTokens - cacheWriteTokens);
        var output = MediaJson.FiniteNonNegative(obj, "completion_tokens");
        var completionDetails = obj["completion_tokens_details"] as JsonObject;
        var reasoning = MediaJson.FiniteNonNegative(completionDetails, "reasoning_tokens");
        double? imageOutput = null;
        if (completionDetails is not null && completionDetails.TryGetPropertyValue("image_tokens", out var imgNode) &&
            MediaJson.Number(imgNode) is { } img && double.IsFinite(img) && img >= 0)
            imageOutput = img;
        var totalTokens = Math.Max(input + output + cacheReadTokens + cacheWriteTokens, MediaJson.FiniteNonNegative(obj, "total_tokens"));
        var usage = MediaJson.NewUsage(input, output, cacheReadTokens, cacheWriteTokens, totalTokens, reasoning, imageOutput);
        usage["cost"] = MediaJson.CalculateCost(model, usage);
        if (MediaJson.Bool(obj, "is_byok") is not null)
        {
            ApplyOpenRouterReportedCost(usage, obj);
        }
        else if (allowDirectCostWithoutByok && obj.TryGetPropertyValue("cost", out var directCost) &&
                 MediaJson.Number(directCost) is { } dc && double.IsFinite(dc) && dc >= 0)
        {
            var costObj = (JsonObject)usage["cost"]!;
            costObj["total"] = dc;
            costObj["totalFromProvider"] = true;
        }
        return usage;
    }

    public static ImageRequestOptions CopyOptions(ImageRequestOptions? options, int? defaultMaxRetries = null)
    {
        if (options is null)
            return new ImageRequestOptions { MaxRetries = defaultMaxRetries };
        return new ImageRequestOptions
        {
            ApiKey = options.ApiKey,
            Headers = options.Headers,
            Env = options.Env,
            Signal = options.Signal,
            Fetch = options.Fetch,
            OnPayload = options.OnPayload,
            OnResponse = options.OnResponse,
            TransformHeaders = options.TransformHeaders,
            TimeoutMs = options.TimeoutMs,
            MaxRetries = options.MaxRetries ?? defaultMaxRetries,
            MaxRetryDelayMs = options.MaxRetryDelayMs,
            AspectRatio = options.AspectRatio,
            Size = options.Size,
            SessionId = options.SessionId,
            Metadata = options.Metadata,
        };
    }

    public static string JoinUrl(string baseUrl, string relative)
    {
        var baseWithSlash = baseUrl.TrimEnd('/') + "/";
        return new Uri(new Uri(baseWithSlash), relative).ToString();
    }
}

public static class OpenRouterImagesApi
{
    public static async Task<JsonObject> GenerateAsync(ModelInfo model, JsonObject context, ImageRequestOptions? options)
    {
        var output = ImageApiHelpers.CreateResult(model);
        try
        {
            var url = ImageApiHelpers.JoinUrl(model.BaseUrl, "images");
            var body = BuildParams(model, context, options);
            var requestOptions = ImageApiHelpers.CopyOptions(options, 0);
            var response = await ProviderJsonRequest.PostJsonAsync("OpenRouter Images", url, model, body, requestOptions);
            return ParseResponse(response, model, output);
        }
        catch (Exception error)
        {
            output["stopReason"] = options?.Signal.IsCancellationRequested == true ? "aborted" : "error";
            output["errorMessage"] = ProviderErrors.Format(error);
            return output;
        }
    }

    public static JsonObject BuildParams(ModelInfo model, JsonObject context, ImageRequestOptions? options)
    {
        var promptParts = new List<string>();
        var inputReferences = new JsonArray();
        if (context["input"] is JsonArray input)
        {
            foreach (var item in input.OfType<JsonObject>())
            {
                var type = MediaJson.String(item, "type");
                if (type == "text")
                {
                    promptParts.Add(Transcript.SanitizeSurrogates(MediaJson.String(item, "text") ?? ""));
                }
                else
                {
                    inputReferences.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject
                        {
                            ["url"] = $"data:{MediaJson.String(item, "mimeType")};base64,{MediaJson.String(item, "data")}",
                        },
                    });
                }
            }
        }
        var prompt = string.Join("\n\n", promptParts).Trim();
        if (prompt.Length == 0) throw new InvalidOperationException("Image generation request requires a text prompt");
        var body = new JsonObject
        {
            ["model"] = model.Id,
            ["prompt"] = prompt,
            ["response_format"] = "b64_json",
        };
        if (!string.IsNullOrEmpty(options?.AspectRatio)) body["aspect_ratio"] = options!.AspectRatio;
        if (!string.IsNullOrEmpty(options?.Size)) body["resolution"] = options!.Size;
        if (inputReferences.Count > 0) body["input_references"] = inputReferences;
        return body;
    }

    public static JsonObject ParseResponse(JsonNode? bodyNode, ModelInfo model, JsonObject output)
    {
        if (bodyNode is not JsonObject body)
            return ImageApiHelpers.Fail(output, "Provider returned an unexpected response");
        var usage = ImageApiHelpers.ParseOpenRouterImageUsage(body["usage"], model, allowDirectCostWithoutByok: true);
        if (usage is not null) output["usage"] = usage;
        var responseError = ImageApiHelpers.ParseOpenRouterError(body["error"]);
        if (responseError is not null) return ImageApiHelpers.Fail(output, responseError);
        if (body["data"] is not JsonArray data || data.Count == 0)
            return ImageApiHelpers.Fail(output, "Provider returned no images");
        var images = new JsonArray();
        foreach (var itemNode in data)
        {
            if (itemNode is not JsonObject item) continue;
            var b64 = MediaJson.String(item, "b64_json");
            if (string.IsNullOrEmpty(b64)) continue;
            var dataUrl = ImageApiHelpers.ParseDataUrl(b64);
            if (dataUrl is not null)
            {
                images.Add(dataUrl);
                continue;
            }
            var mimeType = (MediaJson.String(item, "media_type") ?? "").Trim();
            if (mimeType.Length == 0)
                return ImageApiHelpers.Fail(output, "Provider returned an image without a media type");
            images.Add(new JsonObject { ["type"] = "image", ["mimeType"] = mimeType, ["data"] = b64 });
        }
        if (images.Count == 0)
            return ImageApiHelpers.Fail(output, "Provider returned no inline image data");
        output["output"] = images;
        return output;
    }
}

public static class OpenRouterChatImagesApi
{
    public static async Task<JsonObject> GenerateAsync(ModelInfo model, JsonObject context, ImageRequestOptions? options)
    {
        var output = ImageApiHelpers.CreateResult(model);
        try
        {
            var url = ImageApiHelpers.JoinUrl(model.BaseUrl, "chat/completions");
            var body = BuildChatParams(model, context, options);
            var requestOptions = ImageApiHelpers.CopyOptions(options, 0);
            var response = await ProviderJsonRequest.PostJsonAsync("OpenRouter Images", url, model, body, requestOptions);
            return ParseChatResponse(response, model, output);
        }
        catch (Exception error)
        {
            output["stopReason"] = options?.Signal.IsCancellationRequested == true ? "aborted" : "error";
            output["errorMessage"] = ProviderErrors.Format(error);
            return output;
        }
    }

    public static JsonObject BuildChatParams(ModelInfo model, JsonObject context, ImageRequestOptions? options)
    {
        var content = new JsonArray();
        if (context["input"] is JsonArray input)
        {
            foreach (var item in input.OfType<JsonObject>())
            {
                if (MediaJson.String(item, "type") == "text")
                {
                    content.Add(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = Transcript.SanitizeSurrogates(MediaJson.String(item, "text") ?? ""),
                    });
                }
                else
                {
                    content.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject
                        {
                            ["url"] = $"data:{MediaJson.String(item, "mimeType")};base64,{MediaJson.String(item, "data")}",
                        },
                    });
                }
            }
        }
        var imageConfig = new JsonObject();
        if (!string.IsNullOrEmpty(options?.AspectRatio)) imageConfig["aspect_ratio"] = options!.AspectRatio;
        if (!string.IsNullOrEmpty(options?.Size)) imageConfig["image_size"] = options!.Size;
        var modalities = model.Output.Contains("text")
            ? new JsonArray("image", "text")
            : new JsonArray("image");
        var body = new JsonObject
        {
            ["model"] = model.Id,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = content }),
            ["stream"] = false,
            ["modalities"] = modalities,
        };
        if (imageConfig.Count > 0) body["image_config"] = imageConfig;
        return body;
    }

    public static JsonObject ParseChatResponse(JsonNode? bodyNode, ModelInfo model, JsonObject output)
    {
        if (bodyNode is not JsonObject body)
            return ImageApiHelpers.Fail(output, "Provider returned an unexpected response");
        if (MediaJson.String(body, "id") is { Length: > 0 } responseId) output["responseId"] = responseId;
        var usage = ImageApiHelpers.ParseOpenRouterImageUsage(body["usage"], model);
        if (usage is not null) output["usage"] = usage;
        var choice = body["choices"] is JsonArray choices && choices.Count > 0 && choices[0] is JsonObject first
            ? first : null;
        if (choice is null)
            return ImageApiHelpers.Fail(output, ImageApiHelpers.ParseOpenRouterError(body["error"]) ?? "Provider returned no choices");
        var choiceError = ImageApiHelpers.ParseOpenRouterError(choice["error"]) ?? ImageApiHelpers.ParseOpenRouterError(body["error"]);
        if (choiceError is not null) return ImageApiHelpers.Fail(output, choiceError);
        var finishReason = MediaJson.String(choice, "finish_reason");
        if (!string.IsNullOrEmpty(finishReason) && finishReason != "stop" && finishReason != "end")
        {
            string? nativeReason = MediaJson.String(choice, "native_finish_reason") is { Length: > 0 } nr ? nr : null;
            return ImageApiHelpers.Fail(output,
                nativeReason is not null && nativeReason != finishReason
                    ? $"Provider finish_reason: {finishReason} (native_finish_reason: {nativeReason})"
                    : $"Provider finish_reason: {finishReason}");
        }
        var message = choice["message"] as JsonObject;
        if (MediaJson.String(message, "content") is { Length: > 0 } text)
            ((JsonArray)output["output"]!).Add(new JsonObject { ["type"] = "text", ["text"] = text });
        if (message?["images"] is JsonArray images)
        {
            foreach (var imageNode in images)
            {
                if (imageNode is not JsonObject image) continue;
                string? imageUrl = MediaJson.String(image, "image_url");
                if (imageUrl is null && image["image_url"] is JsonObject imageUrlObj)
                    imageUrl = MediaJson.String(imageUrlObj, "url");
                if (imageUrl is null) continue;
                var parsed = ImageApiHelpers.ParseDataUrl(imageUrl);
                if (parsed is not null) ((JsonArray)output["output"]!).Add(parsed);
            }
        }
        return output;
    }
}

public static class PiImageApi
{
    public static async Task<JsonObject> GenerateAsync(ModelInfo model, JsonObject context, ImageRequestOptions? options)
    {
        var output = ImageApiHelpers.CreateResult(model);
        try
        {
            if (model.Api != "pi-image")
                throw new InvalidOperationException($"Unsupported image API: {model.Api}");
            var hasInputImages = context["input"] is JsonArray input &&
                                 input.OfType<JsonObject>().Any(item => MediaJson.String(item, "type") == "image");
            if (hasInputImages && !model.Input.Contains("image"))
                throw new InvalidOperationException($"Pi Image model {model.Id} does not support image input");
            var url = ImageApiHelpers.JoinUrl(model.BaseUrl, "image");
            var wireOptions = new JsonObject();
            if (options?.AspectRatio is not null) wireOptions["aspectRatio"] = options.AspectRatio;
            if (options?.Size is not null) wireOptions["size"] = options.Size;
            if (options?.SessionId is not null) wireOptions["sessionId"] = options.SessionId;
            if (options?.Metadata is not null) wireOptions["metadata"] = options.Metadata.DeepClone();
            var body = new JsonObject
            {
                ["model"] = model.Id,
                ["context"] = new JsonObject
                {
                    ["input"] = context["input"] is JsonNode inputNode ? inputNode.DeepClone() : new JsonArray(),
                },
            };
            if (wireOptions.Count > 0) body["options"] = wireOptions;
            var response = await ProviderJsonRequest.PostJsonAsync("Pi Image", url, model, body, options);
            if (response is not JsonObject obj)
                throw new InvalidOperationException("Pi Image returned an unexpected response");
            if (MediaJson.String(obj, "responseId") is { Length: > 0 } responseId) output["responseId"] = responseId;
            var usage = ProviderJsonRequest.ParsePiUsage(obj["usage"], model);
            if (usage is not null) output["usage"] = usage;
            output["output"] = ParseOutput(obj["output"]);
            return output;
        }
        catch (Exception error)
        {
            output["output"] = new JsonArray();
            output["stopReason"] = options?.Signal.IsCancellationRequested == true ? "aborted" : "error";
            output["errorMessage"] = ProviderErrors.Format(error, "Pi Image error");
            return output;
        }
    }

    private static JsonArray ParseOutput(JsonNode? value)
    {
        if (value is not JsonArray arr)
            throw new InvalidOperationException("Pi Image returned an unexpected response");
        var result = new JsonArray();
        for (var index = 0; index < arr.Count; index++)
        {
            if (arr[index] is not JsonObject item)
                throw new InvalidOperationException($"Pi Image returned an invalid output block at index {index}");
            var type = MediaJson.String(item, "type");
            if (type == "text")
            {
                if (MediaJson.String(item, "text") is not { } text)
                    throw new InvalidOperationException($"Pi Image returned an invalid text block at index {index}");
                result.Add(new JsonObject { ["type"] = "text", ["text"] = text });
            }
            else if (type == "image")
            {
                var data = MediaJson.String(item, "data");
                var mimeType = MediaJson.String(item, "mimeType");
                if (string.IsNullOrEmpty(data) || string.IsNullOrEmpty(mimeType))
                    throw new InvalidOperationException($"Pi Image returned an invalid image block at index {index}");
                result.Add(new JsonObject { ["type"] = "image", ["data"] = data, ["mimeType"] = mimeType });
            }
            else
            {
                throw new InvalidOperationException($"Pi Image returned an unknown output block type at index {index}");
            }
        }
        return result;
    }
}

public static class ImageApis
{
    /// <summary>Global image API registry matching the reference built-in image modules.</summary>
    public static async Task<JsonObject> GenerateImagesAsync(ModelInfo model, JsonObject context, ImageRequestOptions? options)
    {
        return model.Api switch
        {
            "openrouter-chat-images" => await OpenRouterChatImagesApi.GenerateAsync(model, context, options),
            "openrouter-images" => await OpenRouterImagesApi.GenerateAsync(model, context, options),
            _ => throw new InvalidOperationException($"No API provider registered for api: {model.Api}"),
        };
    }
}
