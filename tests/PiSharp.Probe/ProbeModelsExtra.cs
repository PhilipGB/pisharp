using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Models;
using PiSharp.Core.Providers;

static class ProbeModelsExtra
{
    private static string? Str(JsonObject obj, string name) =>
        obj.TryGetPropertyValue(name, out var node) ? MediaJson.String(node) : null;

    private static bool Has(JsonObject obj, string name) => obj.ContainsKey(name);

    private static JsonObject NormalizeResult(JsonNode? result)
    {
        if (result is JsonObject obj && obj.ContainsKey("timestamp"))
        {
            var clone = (JsonObject)obj.DeepClone();
            clone["timestamp"] = "<TS>";
            return clone;
        }
        return result?.DeepClone() as JsonObject ?? new JsonObject();
    }

    private static JsonObject HeadersJson(IReadOnlyDictionary<string, string> headers)
    {
        var o = new JsonObject();
        foreach (var (key, value) in headers) o[key.ToLowerInvariant()] = value;
        return o;
    }

    private static JsonObject RequestHeadersJson(Dictionary<string, string> headers)
    {
        var o = new JsonObject();
        foreach (var (key, value) in headers)
        {
            var lower = key.ToLowerInvariant();
            o[lower] = lower == "user-agent" && value.StartsWith("pi/1.10.0 (", StringComparison.Ordinal) ? "<UA>" : value;
        }
        return o;
    }

    private static ProviderFetchResponse FakeResponse(JsonObject spec)
    {
        var status = (int)(MediaJson.Number(spec, "status") ?? 200);
        var headers = ParseStringMap(spec["headers"] as JsonObject);
        if (!headers.ContainsKey("content-type"))
            headers["content-type"] = Str(spec, "contentType") ?? "application/json";
        if (Has(spec, "bodyError"))
        {
            var message = Str(spec, "bodyError") ?? "";
            return new ProviderFetchResponse
            {
                Status = status,
                Headers = headers,
                ReadBodyAsync = _ => throw new InvalidOperationException(message),
            };
        }
        if (Has(spec, "raw"))
        {
            var rawNode = spec["raw"];
            var rawText = MediaJson.String(rawNode) ?? PiJson.Stringify(rawNode);
            return new ProviderFetchResponse
            {
                Status = status,
                Headers = headers,
                ReadBodyAsync = _ => Task.FromResult(rawText),
            };
        }
        var jsonNode = spec.TryGetPropertyValue("json", out var json) ? json : new JsonObject();
        var bodyText = PiJson.Stringify(jsonNode);
        return new ProviderFetchResponse
        {
            Status = status,
            Headers = headers,
            ReadBodyAsync = _ => Task.FromResult(bodyText),
        };
    }

    private static Dictionary<string, string> ParseStringMap(JsonObject? obj)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (obj is null) return map;
        foreach (var (key, value) in obj)
        {
            var stringValue = MediaJson.String(value);
            if (stringValue is not null) map[key] = stringValue;
        }
        return map;
    }

    private static Dictionary<string, string?>? ParseNullableHeaderMap(JsonObject? obj)
    {
        if (obj is null) return null;
        var map = new Dictionary<string, string?>();
        foreach (var (key, value) in obj)
        {
            if (value is null) map[key] = null;
            else map[key] = MediaJson.String(value) ?? PiJson.Stringify(value);
        }
        return map;
    }

    private static Dictionary<string, string>? ParseEnvMap(JsonObject? obj)
    {
        if (obj is null) return null;
        var map = new Dictionary<string, string>();
        foreach (var (key, value) in obj)
        {
            if (MediaJson.String(value) is { } s) map[key] = s;
        }
        return map;
    }

    private static ProviderFetch MakeFetch(JsonArray script, List<JsonObject> requests)
    {
        var index = 0;
        return async (request, ct) =>
        {
            JsonNode? parsedBody = null;
            try { parsedBody = PiJson.Parse(request.Body); }
            catch { parsedBody = JsonValue.Create(request.Body); }
            requests.Add(new JsonObject
            {
                ["url"] = request.Url,
                ["method"] = request.Method,
                ["headers"] = RequestHeadersJson(request.Headers),
                ["body"] = parsedBody?.DeepClone(),
                ["signalAborted"] = ct.IsCancellationRequested,
            });
            if (index >= script.Count)
            {
                return FakeResponse(new JsonObject
                {
                    ["status"] = 500,
                    ["json"] = new JsonObject { ["error"] = new JsonObject { ["message"] = "no scripted response" } },
                });
            }
            var spec = script[index++] as JsonObject ?? new JsonObject();
            if (Has(spec, "throw"))
                throw new InvalidOperationException(Str(spec, "throw") ?? "");
            if (MediaJson.Bool(spec, "waitForAbort") == true)
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { throw new OperationCanceledException("Request aborted"); }
            }
            return FakeResponse(spec);
        };
    }

    private static void ApplyCommonOptions(
        ProviderJsonOptions target, JsonObject raw, JsonArray script,
        List<JsonObject> requests, List<JsonObject> responses, List<JsonObject> payloads,
        CancellationTokenSource? abortCts)
    {
        if (Has(raw, "apiKey")) target.ApiKey = MediaJson.String(raw["apiKey"]);
        target.Headers = ParseNullableHeaderMap(raw["headers"] as JsonObject);
        target.Env = ParseEnvMap(raw["env"] as JsonObject);
        if (abortCts is not null) target.Signal = abortCts.Token;
        target.Fetch = MakeFetch(script, requests);
        if (Has(raw, "timeoutMs") && MediaJson.Number(raw, "timeoutMs") is { } timeout)
            target.TimeoutMs = (int)timeout;
        if (Has(raw, "maxRetries") && MediaJson.Number(raw, "maxRetries") is { } maxRetries)
            target.MaxRetries = (int)maxRetries;
        if (Has(raw, "maxRetryDelayMs") && MediaJson.Number(raw, "maxRetryDelayMs") is { } maxDelay)
            target.MaxRetryDelayMs = (int)maxDelay;
        if (Has(raw, "onPayloadMerge") && raw["onPayloadMerge"] is JsonObject merge)
        {
            target.OnPayload = (payload, _) =>
            {
                payloads.Add(payload is null ? new JsonObject() : (JsonObject)payload.DeepClone());
                if (payload is JsonObject obj)
                {
                    foreach (var (key, value) in merge) obj[key] = value?.DeepClone();
                }
                return Task.FromResult(payload);
            };
        }
        target.OnResponse = (response, _) =>
        {
            responses.Add(new JsonObject
            {
                ["status"] = response.Status,
                ["headers"] = HeadersJson(response.Headers),
            });
            return Task.CompletedTask;
        };
    }

    private static ImageRequestOptions BuildImageOptions(
        JsonObject raw, JsonArray script, List<JsonObject> requests, List<JsonObject> responses,
        List<JsonObject> payloads, CancellationTokenSource? abortCts)
    {
        var options = new ImageRequestOptions();
        ApplyCommonOptions(options, raw, script, requests, responses, payloads, abortCts);
        if (Has(raw, "aspectRatio")) options.AspectRatio = MediaJson.String(raw["aspectRatio"]);
        if (Has(raw, "size")) options.Size = MediaJson.String(raw["size"]);
        if (Has(raw, "sessionId")) options.SessionId = MediaJson.String(raw["sessionId"]);
        if (raw["metadata"] is JsonObject metadata) options.Metadata = (JsonObject)metadata.DeepClone();
        return options;
    }

    private static ClassifierRequestOptions BuildClassifierOptions(
        JsonObject raw, JsonArray script, List<JsonObject> requests, List<JsonObject> responses,
        List<JsonObject> payloads, CancellationTokenSource? abortCts)
    {
        var options = new ClassifierRequestOptions();
        ApplyCommonOptions(options, raw, script, requests, responses, payloads, abortCts);
        if (Has(raw, "temperature") && MediaJson.Number(raw, "temperature") is { } temperature)
            options.Temperature = temperature;
        if (Has(raw, "sessionId")) options.SessionId = MediaJson.String(raw["sessionId"]);
        return options;
    }

    private static ModelInfo ModelFromJson(JsonObject modelJson)
    {
        var provider = MediaJson.String(modelJson, "provider") ?? "";
        return ModelInfo.FromProviderModelJson(provider, modelJson, null, null, null, null);
    }

    private static ModelInfo LookupModel(ModelRuntime runtime, string kind, JsonObject op)
    {
        if (op["model"] is JsonObject directModel) return ModelFromJson(directModel);
        var provider = Str(op, "provider") ?? "";
        var id = Str(op, "id") ?? "";
        var type = kind.Contains("image", StringComparison.Ordinal) ? "image" : "classifier";
        var baseModel = runtime.GetModelOfType(type, provider, id);
        if (baseModel is null) throw new InvalidOperationException($"missing model {provider}/{id}");
        if (op["modelOverrides"] is not JsonObject overrides) return baseModel;
        var raw = baseModel.ToCatalogJson();
        foreach (var (key, value) in overrides) raw[key] = value?.DeepClone();
        return ModelFromJson(raw);
    }

    private static string WriteAuthFile(string agentDir, JsonObject? credentials, int index)
    {
        var path = Path.Combine(agentDir, $"probe-auth-{index}.json");
        if (credentials is not null)
            File.WriteAllText(path, PiJson.Stringify(credentials));
        else if (File.Exists(path))
            File.Delete(path);
        return path;
    }

    private static ModelRuntime CreateRuntime(string agentDir, JsonObject? credentials, int index)
    {
        var authPath = WriteAuthFile(agentDir, credentials, index);
        return ModelRuntime.Create(agentDir, "", authPath);
    }

    private static JsonObject ModelSummary(ModelInfo model) => new()
    {
        ["provider"] = model.Provider,
        ["id"] = model.Id,
        ["type"] = model.Type,
        ["api"] = model.Api,
    };

    private static async Task<JsonObject> RunCatalog(JsonObject op, string agentDir, int opIndex)
    {
        var credentials = op["credentials"] as JsonObject;
        var selectedProviders = (op["providers"] as JsonArray)?.OfType<JsonValue>()
            .Select(v => v.GetValue<string>()).ToList()
            ?? ["openrouter", "radius", "typesafe", "openai", "github-copilot", "cloudflare-workers-ai",
                "baseten", "opencode", "opencode-go", "vercel-ai-gateway"];
        var builtinSamples = new JsonArray();
        var runtimeSamples = new JsonArray();
        var runtime = CreateRuntime(agentDir, credentials, opIndex);
        foreach (var sampleNode in (op["samples"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var kind = Str(sampleNode, "kind") ?? "chat";
            var provider = Str(sampleNode, "provider") ?? "";
            var id = Str(sampleNode, "id") ?? "";
            ModelInfo? builtinModel = kind switch
            {
                "chat" => BuiltinCatalog.GetBuiltinModel(provider, id),
                "image" => BuiltinCatalog.GetBuiltinImageModel(provider, id),
                "classifier" => BuiltinCatalog.GetBuiltinClassifierModel(provider, id),
                "imageLegacy" => BuiltinCatalog.GetImageModel(provider, id),
                _ => null,
            };
            builtinSamples.Add(new JsonObject
            {
                ["kind"] = kind,
                ["provider"] = provider,
                ["id"] = id,
                ["model"] = builtinModel?.ToCatalogJson(),
            });
            ModelInfo? runtimeModel = kind switch
            {
                "chat" => runtime.GetModel(provider, id),
                "image" or "imageLegacy" => runtime.GetModelOfType("image", provider, id),
                "classifier" => runtime.GetModelOfType("classifier", provider, id),
                _ => null,
            };
            runtimeSamples.Add(new JsonObject
            {
                ["kind"] = kind,
                ["provider"] = provider,
                ["id"] = id,
                ["model"] = runtimeModel?.ToCatalogJson(),
            });
        }
        var builtinProviderCounts = new JsonObject();
        var runtimeProviderCounts = new JsonObject();
        foreach (var provider in selectedProviders)
        {
            var chat = BuiltinCatalog.GetBuiltinModels(provider).Count;
            var image = BuiltinCatalog.GetBuiltinImageModels(provider).Count;
            var classifier = BuiltinCatalog.GetBuiltinClassifierModels(provider).Count;
            builtinProviderCounts[provider] = new JsonObject
            {
                ["chat"] = chat, ["image"] = image, ["classifier"] = classifier, ["all"] = chat + image + classifier,
            };
            runtimeProviderCounts[provider] = new JsonObject
            {
                ["chat"] = runtime.GetModelsOfType("chat", provider).Count,
                ["image"] = runtime.GetModelsOfType("image", provider).Count,
                ["classifier"] = runtime.GetModelsOfType("classifier", provider).Count,
                ["all"] = runtime.GetAllModels(provider).Count,
            };
        }
        var available = new JsonArray();
        foreach (var model in runtime.GetAllAvailable())
            available.Add(ModelSummary(model));
        var imageCounts = new JsonObject();
        foreach (var provider in BuiltinCatalog.GetImageProviders())
            imageCounts[provider] = BuiltinCatalog.GetImageModels(provider).Count;
        return new JsonObject
        {
            ["builtin"] = new JsonObject
            {
                ["imageProviders"] = new JsonArray(BuiltinCatalog.GetImageProviders().Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
                ["imageCounts"] = imageCounts,
                ["providerCounts"] = builtinProviderCounts,
                ["samples"] = builtinSamples,
            },
            ["runtime"] = new JsonObject
            {
                ["counts"] = new JsonObject
                {
                    ["chat"] = runtime.GetModels().Count,
                    ["image"] = runtime.GetModelsOfType("image").Count,
                    ["classifier"] = runtime.GetModelsOfType("classifier").Count,
                    ["all"] = runtime.GetAllModels().Count,
                },
                ["providerCounts"] = runtimeProviderCounts,
                ["samples"] = runtimeSamples,
                ["available"] = available,
            },
        };
    }

    private static async Task<JsonObject> RunCall(JsonObject op, string agentDir, int opIndex)
    {
        var kind = Str(op, "kind") ?? "";
        var rawOptions = op["options"] as JsonObject ?? new JsonObject();
        var script = rawOptions["fetch"] as JsonArray ?? [];
        var requests = new List<JsonObject>();
        var responses = new List<JsonObject>();
        var payloads = new List<JsonObject>();
        var abortAtStart = MediaJson.Bool(rawOptions, "abortAtStart") == true;
        using var abortCts = abortAtStart ? new CancellationTokenSource() : null;
        if (abortCts is not null) abortCts.Cancel();
        var context = op["context"] is JsonObject contextObj ? (JsonObject)contextObj.DeepClone() : new JsonObject();
        JsonObject result;
        if (kind == "direct-image")
        {
            var options = BuildImageOptions(rawOptions, script, requests, responses, payloads, abortCts);
            var model = ModelFromJson(op["model"] as JsonObject ?? new JsonObject());
            var api = Str(op, "api") ?? model.Api;
            result = api switch
            {
                "global" => await ImageApis.GenerateImagesAsync(model, context, options),
                "pi-image" => await PiImageApi.GenerateAsync(model, context, options),
                "openrouter-images" => await OpenRouterImagesApi.GenerateAsync(model, context, options),
                "openrouter-chat-images" => await OpenRouterChatImagesApi.GenerateAsync(model, context, options),
                _ => throw new InvalidOperationException($"unknown direct image api {api}"),
            };
        }
        else if (kind == "direct-classify")
        {
            var options = BuildClassifierOptions(rawOptions, script, requests, responses, payloads, abortCts);
            var model = ModelFromJson(op["model"] as JsonObject ?? new JsonObject());
            var api = Str(op, "api") ?? model.Api;
            result = api switch
            {
                "typesafe-system-one" => await SystemOneClassifier.ClassifyTypesafeAsync(model, context, options),
                "cloudflare-workers-ai-system-one" => await SystemOneClassifier.ClassifyCloudflareAsync(model, context, options),
                "openai-decisions" => await OpenAiDecisionsClassifier.ClassifyAsync(model, context, options),
                "pi-decision" => await PiDecisionClassifier.ClassifyAsync(model, context, options),
                "llama-cpp-classify" => await LlamaCppClassifier.ClassifyAsync(model, context, options),
                _ => throw new InvalidOperationException($"unknown direct classifier api {api}"),
            };
        }
        else if (kind is "models-image" or "models-raw-image")
        {
            var options = BuildImageOptions(rawOptions, script, requests, responses, payloads, abortCts);
            var runtime = CreateRuntime(agentDir, op["credentials"] as JsonObject, opIndex);
            var model = LookupModel(runtime, kind, op);
            result = await runtime.GenerateImagesAsync(model, context, options);
        }
        else if (kind is "models-classify" or "models-raw-classify")
        {
            var options = BuildClassifierOptions(rawOptions, script, requests, responses, payloads, abortCts);
            var runtime = CreateRuntime(agentDir, op["credentials"] as JsonObject, opIndex);
            var model = LookupModel(runtime, kind, op);
            result = await runtime.ClassifyAsync(model, context, options);
        }
        else
        {
            throw new InvalidOperationException($"unknown models-extra call kind: {kind}");
        }
        var requestsArray = new JsonArray(requests.Select(r => (JsonNode?)r.DeepClone()).ToArray());
        var responsesArray = new JsonArray(responses.Select(r => (JsonNode?)r.DeepClone()).ToArray());
        var payloadsArray = new JsonArray(payloads.Select(r => (JsonNode?)r.DeepClone()).ToArray());
        return new JsonObject
        {
            ["result"] = NormalizeResult(result),
            ["requests"] = requestsArray,
            ["responses"] = responsesArray,
            ["payloads"] = payloadsArray,
        };
    }

    private static JsonObject RunLlamaUtils(JsonObject op)
    {
        var output = new JsonObject();
        if (op["utils"] is not JsonObject utils) return output;
        if (utils["serverRoots"] is JsonArray roots)
            output["serverRoots"] = new JsonArray(roots.Select(r => (JsonNode?)JsonValue.Create(LlamaCppClassifier.LlamaServerRoot(MediaJson.String(r) ?? ""))).ToArray());
        if (utils["question"] is JsonObject questionSpec && utils["questionContext"] is JsonObject questionContext)
        {
            var rendered = LlamaCppClassifier.RenderQuestion(questionContext, Str(questionSpec, "id") ?? "");
            output["question"] = new JsonObject
            {
                ["content"] = rendered.Content,
                ["labels"] = new JsonArray(rendered.Labels.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
                ["keys"] = new JsonArray(rendered.Keys.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
            };
        }
        if (utils["labelProbabilities"] is JsonObject probSpec)
        {
            var logprobs = (probSpec["logprobs"] as JsonArray ?? []).Select(x => MediaJson.Number(x) ?? 0).ToList();
            var temperature = MediaJson.Number(probSpec, "temperature") ?? 1;
            output["labelProbabilities"] = new JsonArray(LlamaCppClassifier.LabelProbabilities(logprobs, temperature)
                .Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        }
        if (utils["peakConfidence"] is JsonArray peakSpec)
        {
            var probabilities = peakSpec.Select(x => MediaJson.Number(x) ?? 0).ToList();
            output["peakConfidence"] = LlamaCppClassifier.PeakConfidence(probabilities);
        }
        if (utils["answerFromProbabilities"] is JsonObject answerSpec && utils["questionObject"] is JsonObject questionObject)
        {
            var keys = (answerSpec["keys"] as JsonArray ?? []).Select(x => MediaJson.String(x) ?? "").ToList();
            var probabilities = (answerSpec["probabilities"] as JsonArray ?? []).Select(x => MediaJson.Number(x) ?? 0).ToList();
            output["answerFromProbabilities"] = LlamaCppClassifier.AnswerFromProbabilities(questionObject, keys, probabilities);
        }
        return output;
    }

    public static async Task<JsonNode> RunAsync(JsonObject input, string agentDir)
    {
        var results = new JsonArray();
        var ops = input["ops"] as JsonArray ?? [];
        for (var index = 0; index < ops.Count; index++)
        {
            if (ops[index] is not JsonObject op) continue;
            var name = Str(op, "name") ?? "";
            var opKind = Str(op, "op") ?? "";
            JsonObject output = opKind switch
            {
                "catalog" => await RunCatalog(op, agentDir, index),
                "call" => await RunCall(op, agentDir, index),
                "llama-utils" => RunLlamaUtils(op),
                _ => throw new InvalidOperationException($"unknown op: {opKind}"),
            };
            output["name"] = name;
            results.Add(output);
        }
        return new JsonObject { ["results"] = results };
    }
}
