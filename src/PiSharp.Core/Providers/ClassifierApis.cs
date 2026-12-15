using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

public static class ClassifierApiHelpers
{
    public static JsonObject CreateResult(ModelInfo model) => new()
    {
        ["api"] = model.Api,
        ["provider"] = model.Provider,
        ["model"] = model.Id,
        ["answers"] = new JsonObject(),
        ["stopReason"] = "stop",
        ["timestamp"] = PiJson.NowMs(),
    };

    public static double RequiredNumber(string label, JsonNode? value, string field)
    {
        var number = MediaJson.Number(value);
        if (number is not { } n || !double.IsFinite(n))
            throw new InvalidOperationException($"{label} returned an invalid {field}");
        return n;
    }

    public static IEnumerable<(string Id, JsonObject Question)> Questions(JsonObject context)
    {
        if (context["questions"] is JsonObject questions)
        {
            foreach (var (id, value) in questions)
            {
                if (value is JsonObject question) yield return (id, question);
            }
        }
    }

    public static JsonObject? ParseClassifierUsage(JsonNode? value, ModelInfo model)
    {
        if (value is not JsonObject obj) return null;
        var hasInput = obj.TryGetPropertyValue("input_tokens", out _);
        var hasOutput = obj.TryGetPropertyValue("output_tokens", out _);
        if (!hasInput && !hasOutput) return null;
        static double TokenCount(JsonNode? node)
        {
            var n = MediaJson.Number(node);
            return n is { } v && double.IsFinite(v) && v > 0 ? v : 0;
        }
        var totalInput = TokenCount(obj["input_tokens"]);
        var output = TokenCount(obj["output_tokens"]);
        var details = obj["input_tokens_details"] as JsonObject;
        var cacheRead = Math.Min(TokenCount(details?["cached_tokens"]), totalInput);
        var cacheWrite = Math.Min(TokenCount(details?["cache_write_tokens"]), totalInput - cacheRead);
        var usage = MediaJson.NewUsage(
            totalInput - cacheRead - cacheWrite, output, cacheRead, cacheWrite, totalInput + output);
        usage["cost"] = MediaJson.CalculateCost(model, usage);
        return usage;
    }

    public static Task<JsonNode?> PostClassifierRequest(
        string label, string url, ModelInfo model, JsonNode? body, ClassifierRequestOptions? options,
        int[]? noRetryStatuses = null) =>
        ProviderJsonRequest.PostJsonAsync(label, url, model, body, options, noRetryStatuses);

    public static ClassifierRequestOptions CopyOptions(ClassifierRequestOptions? options, Dictionary<string, string?>? headers = null)
    {
        if (options is null)
            return new ClassifierRequestOptions { Headers = headers };
        return new ClassifierRequestOptions
        {
            ApiKey = options.ApiKey,
            Headers = headers ?? options.Headers,
            Env = options.Env,
            Signal = options.Signal,
            Fetch = options.Fetch,
            OnPayload = options.OnPayload,
            OnResponse = options.OnResponse,
            TransformHeaders = options.TransformHeaders,
            TimeoutMs = options.TimeoutMs,
            MaxRetries = options.MaxRetries,
            MaxRetryDelayMs = options.MaxRetryDelayMs,
            Temperature = options.Temperature,
            SessionId = options.SessionId,
        };
    }

    public static string? QuestionType(JsonObject question) => MediaJson.String(question, "type");

    public static string QuestionInstructions(JsonObject question) => MediaJson.String(question, "instructions") ?? "";

    public static string JoinUrl(string baseUrl, string relative) => ImageApiHelpers.JoinUrl(baseUrl, relative);
}

public sealed record SystemOneCompat(string ImageInput, bool SendImageOptInHeader);

public sealed class SystemOneTransport
{
    public required string Api { get; init; }
    public required string Label { get; init; }
    public required Func<ModelInfo, SystemOneCompat> DetectCompat { get; init; }
    public required Func<ModelInfo, string> Url { get; init; }
    public required Func<ModelInfo, JsonObject, JsonNode?> Payload { get; init; }
    public required Func<JsonNode?, JsonObject> Output { get; init; }
}

public static class SystemOneClassifier
{
    private const int MaxDataUrlImages = 4;

    public static readonly SystemOneTransport TypesafeTransport = new()
    {
        Api = "typesafe-system-one",
        Label = "System One API",
        DetectCompat = model => IsOpenRouterModel(model)
            ? new SystemOneCompat("state-image-urls", false)
            : new SystemOneCompat("assets", true),
        Url = model => ClassifierApiHelpers.JoinUrl(model.BaseUrl, "systemone"),
        Payload = (model, request) =>
        {
            var body = new JsonObject { ["model"] = model.Id };
            foreach (var (key, value) in request) body[key] = value?.DeepClone();
            return body;
        },
        Output = body =>
        {
            if (body is not JsonObject obj)
                throw new InvalidOperationException("System One API returned an unexpected response");
            return obj;
        },
    };

    public static readonly SystemOneTransport CloudflareTransport = new()
    {
        Api = "cloudflare-workers-ai-system-one",
        Label = "Cloudflare Workers AI",
        DetectCompat = model => new SystemOneCompat(
            model.Id.StartsWith("@cf/cloudflare/clef", StringComparison.Ordinal) ? "images" : "assets", false),
        Url = model => ClassifierApiHelpers.JoinUrl(model.BaseUrl, "run"),
        Payload = (model, request) => new JsonObject
        {
            ["model"] = model.Id,
            ["input"] = request.DeepClone(),
        },
        Output = body =>
        {
            const string label = "Cloudflare Workers AI";
            if (body is not JsonObject obj)
                throw new InvalidOperationException($"{label} returned an unexpected response");
            if (MediaJson.Bool(obj, "success") == false)
            {
                var errors = obj["errors"];
                if (errors is JsonArray arr)
                {
                    var messages = new List<string>();
                    foreach (var item in arr)
                    {
                        if (item is JsonObject error && MediaJson.String(error, "message") is { } msg)
                            messages.Add(msg);
                    }
                    if (messages.Count > 0)
                        throw new InvalidOperationException($"{label} error: {string.Join("; ", messages)}");
                }
                throw new InvalidOperationException($"{label} request failed");
            }
            if (obj["result"] is not JsonObject result)
                throw new InvalidOperationException($"{label} returned an unexpected response");
            if (result.ContainsKey("answers")) return result;
            var state = result.TryGetPropertyValue("state", out var stateNode)
                ? MediaJson.jsString(stateNode) : "undefined";
            if (state != "Completed")
                throw new InvalidOperationException($"{label} run did not complete (state: {state})");
            if (result["result"] is not JsonObject inner)
                throw new InvalidOperationException($"{label} returned an unexpected response");
            return inner;
        },
    };

    public static bool IsOpenRouterModel(ModelInfo model) =>
        model.Provider == "openrouter" || model.BaseUrl.Contains("openrouter.ai", StringComparison.Ordinal);

    public static Task<JsonObject> ClassifyTypesafeAsync(ModelInfo model, JsonObject context, ClassifierRequestOptions? options) =>
        ClassifyAsync(TypesafeTransport, model, context, options);

    public static Task<JsonObject> ClassifyCloudflareAsync(ModelInfo model, JsonObject context, ClassifierRequestOptions? options) =>
        ClassifyAsync(CloudflareTransport, model, context, options);

    public static async Task<JsonObject> ClassifyAsync(SystemOneTransport transport, ModelInfo model, JsonObject context, ClassifierRequestOptions? options)
    {
        var output = ClassifierApiHelpers.CreateResult(model);
        try
        {
            if (model.Api != transport.Api)
                throw new InvalidOperationException($"Unsupported classifier API: {model.Api}");
            var request = WireRequest(context);
            var requestOptions = options;
            var images = context["images"] as JsonArray;
            if (images is { Count: > 0 })
            {
                if (!model.Input.Contains("image"))
                    throw new InvalidOperationException($"{transport.Label} does not support image input for {model.Id}");
                var detected = transport.DetectCompat(model);
                var imageInput = MediaJson.String(model.Compat, "imageInput") ?? detected.ImageInput;
                AddImages(transport.Label, model, imageInput, images, request);
                var sendHeader = MediaJson.Bool(model.Compat, "sendImageOptInHeader") ?? detected.SendImageOptInHeader;
                if (sendHeader)
                {
                    var headers = new Dictionary<string, string?>
                    {
                        ["TypeSafe-Danger-Zone-Images"] = "true",
                    };
                    if (options?.Headers is not null)
                    {
                        foreach (var (key, value) in options.Headers) headers[key] = value;
                    }
                    requestOptions = ClassifierApiHelpers.CopyOptions(options, headers);
                }
            }
            var body = await ClassifierApiHelpers.PostClassifierRequest(
                transport.Label, transport.Url(model), model, transport.Payload(model, request), requestOptions);
            var result = transport.Output(body);
            if (MediaJson.String(result, "id") is { Length: > 0 } responseId) output["responseId"] = responseId;
            var rawUsage = result["usage"];
            var usage = ClassifierApiHelpers.ParseClassifierUsage(rawUsage, model);
            if (usage is not null)
            {
                if (IsOpenRouterModel(model) && rawUsage is JsonObject usageObject)
                    ImageApiHelpers.ApplyOpenRouterReportedCost(usage, usageObject);
                output["usage"] = usage;
            }
            output["answers"] = ParseAnswers(transport.Label, result["answers"], context);
            return output;
        }
        catch (Exception error)
        {
            output["stopReason"] = options?.Signal.IsCancellationRequested == true ? "aborted" : "error";
            output["errorMessage"] = ProviderErrors.Format(error, $"{transport.Label} error");
            return output;
        }
    }

    private static JsonObject WireRequest(JsonObject context)
    {
        var questions = new JsonObject();
        foreach (var (id, question) in ClassifierApiHelpers.Questions(context))
        {
            var copy = (JsonObject)question.DeepClone();
            if (ClassifierApiHelpers.QuestionType(question) == "bool")
                copy["type"] = "noul";
            questions[id] = copy;
        }
        return new JsonObject
        {
            ["state"] = context["state"]?.DeepClone(),
            ["questions"] = questions,
        };
    }

    private static void AddImages(string label, ModelInfo model, string imageInput, JsonArray images, JsonObject request)
    {
        if (imageInput == "images")
        {
            if (images.Count > MaxDataUrlImages)
                throw new InvalidOperationException(
                    $"{label} accepts at most {MaxDataUrlImages} images for {model.Id}, got {images.Count}");
            var imageList = new JsonArray();
            foreach (var node in images)
            {
                var image = node as JsonObject;
                var mimeType = MediaJson.String(image, "mimeType") ?? "";
                if (mimeType is not ("image/png" or "image/jpeg" or "image/webp"))
                    throw new InvalidOperationException(
                        $"{label} accepts PNG, JPEG, and WebP images for {model.Id}, got {mimeType}");
                imageList.Add($"data:{mimeType};base64,{MediaJson.String(image, "data")}");
            }
            request["images"] = imageList;
            return;
        }
        if (imageInput == "state-image-urls")
        {
            var parts = new JsonArray();
            foreach (var node in images)
            {
                var image = node as JsonObject;
                var mimeType = MediaJson.String(image, "mimeType") ?? "";
                var data = MediaJson.String(image, "data") ?? "";
                parts.Add(new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject { ["url"] = $"data:{mimeType};base64,{data}" },
                });
            }
            parts.Add(request["state"]?.DeepClone());
            request["state"] = parts;
            return;
        }
        var assets = new JsonObject();
        for (var index = 0; index < images.Count; index++)
        {
            var image = images[index] as JsonObject;
            var mimeType = MediaJson.String(image, "mimeType") ?? "";
            var format = mimeType switch { "image/png" => "png", "image/jpeg" => "jpeg", _ => null };
            if (format is null)
                throw new InvalidOperationException(
                    $"{label} accepts PNG and JPEG images for {model.Id}, got {mimeType}");
            assets[$"<image-{index + 1}>"] = new JsonObject
            {
                ["type"] = "image",
                ["format"] = format,
                ["data_base64"] = MediaJson.String(image, "data") ?? "",
            };
        }
        request["assets"] = assets;
        var state = new JsonArray();
        foreach (var (key, _) in assets) state.Add(key);
        state.Add(request["state"]?.DeepClone());
        request["state"] = state;
    }

    private static JsonObject ParseAnswers(string label, JsonNode? value, JsonObject context)
    {
        if (value is not JsonObject obj)
            throw new InvalidOperationException($"{label} returned an unexpected response");
        var answers = new JsonObject();
        foreach (var (id, question) in ClassifierApiHelpers.Questions(context))
        {
            if (!obj.TryGetPropertyValue(id, out var answerNode) || answerNode is not JsonObject answer)
                throw new InvalidOperationException($"{label} did not return an answer for {id}");
            var type = ClassifierApiHelpers.QuestionType(question);
            if (type == "choice")
            {
                if (MediaJson.String(answer, "type") != "choice" || MediaJson.String(answer, "choice") is not { } choice)
                    throw new InvalidOperationException($"{label} did not return a choice answer for {id}");
                if (answer["probabilities"] is not JsonObject probabilitiesNode)
                    throw new InvalidOperationException($"{label} returned invalid probabilities for {id}");
                var probabilities = new JsonObject();
                foreach (var (key, probabilityNode) in probabilitiesNode)
                {
                    probabilities[key] = ClassifierApiHelpers.RequiredNumber(
                        label, probabilityNode, $"probability for {id}.{key}");
                }
                var confidence = ClassifierApiHelpers.RequiredNumber(label, answer["confidence"], $"confidence for {id}");
                answers[id] = new JsonObject
                {
                    ["type"] = "choice",
                    ["choice"] = choice,
                    ["probabilities"] = probabilities,
                    ["confidence"] = confidence,
                };
            }
            else if (type == "score")
            {
                if (MediaJson.String(answer, "type") != "score")
                    throw new InvalidOperationException($"{label} did not return a score answer for {id}");
                var score = ClassifierApiHelpers.RequiredNumber(label, answer["score"], $"score for {id}");
                var confidence = ClassifierApiHelpers.RequiredNumber(label, answer["confidence"], $"confidence for {id}");
                answers[id] = new JsonObject
                {
                    ["type"] = "score",
                    ["score"] = score,
                    ["confidence"] = confidence,
                };
            }
            else
            {
                if (MediaJson.String(answer, "type") != "noul")
                    throw new InvalidOperationException($"{label} did not return a bool answer for {id}");
                var probability = ClassifierApiHelpers.RequiredNumber(label, answer["noul"], $"probability for {id}");
                answers[id] = new JsonObject
                {
                    ["type"] = "bool",
                    ["probability"] = probability,
                };
            }
        }
        return answers;
    }
}

public static class OpenAiDecisionsClassifier
{
    private const string Label = "OpenAI Decisions";
    private const int MaxImages = 128;
    private static readonly int[] NoRetryStatuses = [504];

    public static async Task<JsonObject> ClassifyAsync(ModelInfo model, JsonObject context, ClassifierRequestOptions? options)
    {
        var output = ClassifierApiHelpers.CreateResult(model);
        try
        {
            if (model.Api != "openai-decisions")
                throw new InvalidOperationException($"Unsupported classifier API: {model.Api}");
            var questions = new JsonArray();
            foreach (var (id, question) in ClassifierApiHelpers.Questions(context))
                questions.Add(WireQuestion(id, question));
            var body = new JsonObject
            {
                ["model"] = model.Id,
                ["input"] = WireInput(context),
                ["questions"] = questions,
            };
            var response = await ClassifierApiHelpers.PostClassifierRequest(
                Label, ClassifierApiHelpers.JoinUrl(model.BaseUrl, "decisions"), model, body, options, NoRetryStatuses);
            if (response is not JsonObject responseObject)
                throw new InvalidOperationException($"{Label} returned an unexpected response");
            var usage = ClassifierApiHelpers.ParseClassifierUsage(responseObject["usage"], model);
            if (usage is not null) output["usage"] = usage;
            output["answers"] = ParseAnswers(responseObject["answers"], context);
            return output;
        }
        catch (Exception error)
        {
            output["answers"] = new JsonObject();
            output["stopReason"] = options?.Signal.IsCancellationRequested == true ? "aborted" : "error";
            if (error is JsonHttpException { Status: 504 })
                output["errorMessage"] =
                    $"{Label} error (504): the request timed out at the gateway. Very large inputs (above roughly 600K tokens) currently exceed its time limit.";
            else
                output["errorMessage"] = ProviderErrors.Format(error, $"{Label} error");
            return output;
        }
    }

    private static string PredicateInstructions(JsonObject question)
    {
        var criteria = question["criteria"] as JsonObject;
        var trueMeaning = MediaJson.String(criteria, "true") ?? "";
        var falseMeaning = MediaJson.String(criteria, "false") ?? "";
        var meanings = new List<string>();
        if (trueMeaning.Length > 0) meanings.Add($"True means: {trueMeaning}");
        if (falseMeaning.Length > 0) meanings.Add($"False means: {falseMeaning}");
        var instructions = ClassifierApiHelpers.QuestionInstructions(question);
        return meanings.Count > 0 ? $"{instructions}\n\n{string.Join("\n", meanings)}" : instructions;
    }

    private static JsonObject WireQuestion(string name, JsonObject question)
    {
        var type = ClassifierApiHelpers.QuestionType(question);
        if (type == "choice")
        {
            var choices = new JsonArray();
            if (question["criteria"] is JsonObject criteria)
            {
                foreach (var (value, descriptionNode) in criteria)
                {
                    var description = MediaJson.String(descriptionNode) ?? "";
                    var choice = new JsonObject { ["value"] = value };
                    if (description.Length > 0) choice["description"] = description;
                    choices.Add(choice);
                }
            }
            return new JsonObject
            {
                ["type"] = "choice",
                ["name"] = name,
                ["instructions"] = ClassifierApiHelpers.QuestionInstructions(question),
                ["choices"] = choices,
            };
        }
        if (type == "score")
        {
            var levels = new JsonArray();
            if (question["criteria"] is JsonArray criteria)
            {
                foreach (var label in criteria)
                    levels.Add(new JsonObject { ["label"] = MediaJson.String(label) ?? "" });
            }
            return new JsonObject
            {
                ["type"] = "score",
                ["name"] = name,
                ["instructions"] = ClassifierApiHelpers.QuestionInstructions(question),
                ["levels"] = levels,
            };
        }
        return new JsonObject
        {
            ["type"] = "predicate",
            ["name"] = name,
            ["instructions"] = PredicateInstructions(question),
        };
    }

    private static JsonNode WireInput(JsonObject context)
    {
        var state = PiJson.Stringify(context["state"]);
        var images = context["images"] as JsonArray ?? [];
        if (images.Count == 0) return JsonValue.Create(state)!;
        if (images.Count > MaxImages)
            throw new InvalidOperationException($"{Label} accepts at most {MaxImages} images, got {images.Count}");
        var content = new JsonArray { new JsonObject { ["type"] = "input_text", ["text"] = state } };
        foreach (var imageNode in images)
        {
            var image = imageNode as JsonObject;
            content.Add(new JsonObject
            {
                ["type"] = "input_image",
                ["image_url"] = $"data:{MediaJson.String(image, "mimeType")};base64,{MediaJson.String(image, "data")}",
            });
        }
        return new JsonArray(new JsonObject
        {
            ["role"] = "user",
            ["content"] = content,
        });
    }

    private static JsonObject ChoiceProbabilities(JsonNode? value, string id)
    {
        if (value is not JsonArray arr)
            throw new InvalidOperationException($"{Label} returned invalid probabilities for {id}");
        var result = new JsonObject();
        foreach (var entryNode in arr)
        {
            if (entryNode is not JsonObject entry || MediaJson.String(entry, "value") is not { } entryValue)
                throw new InvalidOperationException($"{Label} returned invalid probabilities for {id}");
            result[entryValue] = ClassifierApiHelpers.RequiredNumber(
                Label, entry["probability"], $"probability for {id}.{entryValue}");
        }
        return result;
    }

    private static JsonObject ParseAnswer(string id, JsonObject question, JsonObject answer)
    {
        if (MediaJson.String(answer, "type") == "refusal")
            throw new InvalidOperationException($"{Label} refused to answer {id}");
        var type = ClassifierApiHelpers.QuestionType(question);
        if (type == "choice")
        {
            if (MediaJson.String(answer, "type") != "choice" || MediaJson.String(answer, "choice") is not { } choice)
                throw new InvalidOperationException($"{Label} did not return a choice answer for {id}");
            return new JsonObject
            {
                ["type"] = "choice",
                ["choice"] = choice,
                ["probabilities"] = ChoiceProbabilities(answer["probabilities"], id),
                ["confidence"] = ClassifierApiHelpers.RequiredNumber(Label, answer["confidence"], $"confidence for {id}"),
            };
        }
        if (type == "score")
        {
            if (MediaJson.String(answer, "type") != "score")
                throw new InvalidOperationException($"{Label} did not return a score answer for {id}");
            return new JsonObject
            {
                ["type"] = "score",
                ["score"] = ClassifierApiHelpers.RequiredNumber(Label, answer["score"], $"score for {id}"),
                ["confidence"] = ClassifierApiHelpers.RequiredNumber(Label, answer["confidence"], $"confidence for {id}"),
            };
        }
        if (MediaJson.String(answer, "type") != "predicate")
            throw new InvalidOperationException($"{Label} did not return a predicate answer for {id}");
        return new JsonObject
        {
            ["type"] = "bool",
            ["probability"] = ClassifierApiHelpers.RequiredNumber(Label, answer["probability"], $"probability for {id}"),
        };
    }

    private static JsonObject ParseAnswers(JsonNode? value, JsonObject context)
    {
        if (value is not JsonArray arr)
            throw new InvalidOperationException($"{Label} returned an unexpected response");
        var byName = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var node in arr)
        {
            if (node is JsonObject answer && MediaJson.String(answer, "name") is { } name)
                byName[name] = answer;
        }
        var answers = new JsonObject();
        foreach (var (id, question) in ClassifierApiHelpers.Questions(context))
        {
            if (!byName.TryGetValue(id, out var answer))
                throw new InvalidOperationException($"{Label} did not return an answer for {id}");
            answers[id] = ParseAnswer(id, question, answer);
        }
        return answers;
    }
}

public static class PiDecisionClassifier
{
    private const string Label = "Pi Decision";

    public static async Task<JsonObject> ClassifyAsync(ModelInfo model, JsonObject context, ClassifierRequestOptions? options)
    {
        var output = ClassifierApiHelpers.CreateResult(model);
        try
        {
            if (model.Api != "pi-decision")
                throw new InvalidOperationException($"Unsupported classifier API: {model.Api}");
            var images = context["images"] as JsonArray ?? [];
            if (images.Count > 0 && !model.Input.Contains("image"))
                throw new InvalidOperationException($"{Label} model {model.Id} does not support image input");
            var requestContext = new JsonObject
            {
                ["state"] = context["state"]?.DeepClone(),
            };
            if (images.Count > 0) requestContext["images"] = images.DeepClone();
            requestContext["questions"] = context["questions"]?.DeepClone() ?? new JsonObject();
            var body = new JsonObject
            {
                ["model"] = model.Id,
                ["context"] = requestContext,
            };
            if (options?.SessionId is not null)
                body["options"] = new JsonObject { ["sessionId"] = options.SessionId };
            var response = await ClassifierApiHelpers.PostClassifierRequest(
                Label, ClassifierApiHelpers.JoinUrl(model.BaseUrl, "decision"), model, body, options);
            if (response is not JsonObject responseObject)
                throw new InvalidOperationException($"{Label} returned an unexpected response");
            if (MediaJson.String(responseObject, "responseId") is { Length: > 0 } responseId)
                output["responseId"] = responseId;
            var usage = ProviderJsonRequest.ParsePiUsage(responseObject["usage"], model);
            if (usage is not null) output["usage"] = usage;
            output["answers"] = ParseAnswers(responseObject["answers"], context);
            return output;
        }
        catch (Exception error)
        {
            output["answers"] = new JsonObject();
            output["stopReason"] = options?.Signal.IsCancellationRequested == true ? "aborted" : "error";
            output["errorMessage"] = ProviderErrors.Format(error, $"{Label} error");
            return output;
        }
    }

    private static double RequiredUnitInterval(JsonNode? value, string field)
    {
        var number = ClassifierApiHelpers.RequiredNumber(Label, value, field);
        if (number < 0 || number > 1)
            throw new InvalidOperationException($"{Label} returned out-of-range {field}: {MediaJson.NumString(number)}");
        return number;
    }

    private static JsonObject ParseProbabilities(JsonNode? value, string id, JsonObject criteria)
    {
        if (value is not JsonObject obj)
            throw new InvalidOperationException($"{Label} returned invalid probabilities for {id}");
        var result = new JsonObject();
        foreach (var (choice, probNode) in obj)
        {
            if (!criteria.ContainsKey(choice))
                throw new InvalidOperationException($"{Label} returned unknown choice \"{choice}\" in probabilities for {id}");
            result[choice] = RequiredUnitInterval(probNode, $"probability for {id}.{choice}");
        }
        return result;
    }

    private static JsonObject ParseAnswer(string id, JsonObject question, JsonNode? answerNode)
    {
        if (answerNode is not JsonObject answer)
            throw new InvalidOperationException($"{Label} returned an invalid answer for {id}");
        var type = ClassifierApiHelpers.QuestionType(question);
        if (type == "choice")
        {
            if (MediaJson.String(answer, "type") != "choice" || MediaJson.String(answer, "choice") is not { } choice)
                throw new InvalidOperationException($"{Label} did not return a choice answer for {id}");
            var criteria = question["criteria"] as JsonObject ?? new JsonObject();
            if (!criteria.ContainsKey(choice))
                throw new InvalidOperationException($"{Label} returned unknown choice \"{choice}\" for {id}");
            return new JsonObject
            {
                ["type"] = "choice",
                ["choice"] = choice,
                ["probabilities"] = ParseProbabilities(answer["probabilities"], id, criteria),
                ["confidence"] = RequiredUnitInterval(answer["confidence"], $"confidence for {id}"),
            };
        }
        if (type == "score")
        {
            if (MediaJson.String(answer, "type") != "score")
                throw new InvalidOperationException($"{Label} did not return a score answer for {id}");
            var score = ClassifierApiHelpers.RequiredNumber(Label, answer["score"], $"score for {id}");
            var criteria = question["criteria"] as JsonArray ?? [];
            var maxScore = Math.Max(0, criteria.Count - 1);
            if (score < 0 || score > maxScore)
                throw new InvalidOperationException(
                    $"{Label} returned out-of-range score for {id}: {MediaJson.NumString(score)}");
            return new JsonObject
            {
                ["type"] = "score",
                ["score"] = score,
                ["confidence"] = RequiredUnitInterval(answer["confidence"], $"confidence for {id}"),
            };
        }
        if (MediaJson.String(answer, "type") != "bool")
            throw new InvalidOperationException($"{Label} did not return a bool answer for {id}");
        return new JsonObject
        {
            ["type"] = "bool",
            ["probability"] = RequiredUnitInterval(answer["probability"], $"probability for {id}"),
        };
    }

    private static JsonObject ParseAnswers(JsonNode? value, JsonObject context)
    {
        if (value is not JsonObject obj)
            throw new InvalidOperationException($"{Label} returned an unexpected response");
        var answers = new JsonObject();
        foreach (var (id, question) in ClassifierApiHelpers.Questions(context))
        {
            if (!obj.TryGetPropertyValue(id, out var answer))
                throw new InvalidOperationException($"{Label} did not return an answer for {id}");
            answers[id] = ParseAnswer(id, question, answer);
        }
        return answers;
    }
}

public static class ClassifierApis
{
    public static Task<JsonObject> TypesafeAsync(ModelInfo model, JsonObject context, ClassifierRequestOptions? options) =>
        SystemOneClassifier.ClassifyTypesafeAsync(model, context, options);

    public static Task<JsonObject> CloudflareAsync(ModelInfo model, JsonObject context, ClassifierRequestOptions? options) =>
        SystemOneClassifier.ClassifyCloudflareAsync(model, context, options);

    public static Task<JsonObject> OpenAiDecisionsAsync(ModelInfo model, JsonObject context, ClassifierRequestOptions? options) =>
        OpenAiDecisionsClassifier.ClassifyAsync(model, context, options);

    public static Task<JsonObject> PiDecisionAsync(ModelInfo model, JsonObject context, ClassifierRequestOptions? options) =>
        PiDecisionClassifier.ClassifyAsync(model, context, options);

    public static Task<JsonObject> LlamaCppAsync(ModelInfo model, JsonObject context, ClassifierRequestOptions? options) =>
        LlamaCppClassifier.ClassifyAsync(model, context, options);
}
