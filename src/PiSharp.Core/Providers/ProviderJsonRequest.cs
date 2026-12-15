using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

public sealed class ProviderHttpRequest
{
    public required string Url { get; init; }
    public string Method { get; init; } = "POST";
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public required string Body { get; init; }
}

public sealed class ProviderFetchResponse
{
    public required int Status { get; init; }
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public required Func<CancellationToken, Task<string>> ReadBodyAsync { get; init; }
}

public delegate Task<ProviderFetchResponse> ProviderFetch(ProviderHttpRequest request, CancellationToken ct);

public sealed class ProviderResponseInfo
{
    public required int Status { get; init; }
    public required Dictionary<string, string> Headers { get; init; }
}

public class ProviderJsonOptions
{
    public string? ApiKey { get; set; }
    public Dictionary<string, string?>? Headers { get; set; }
    public IReadOnlyDictionary<string, string>? Env { get; set; }
    public CancellationToken Signal { get; set; }
    public ProviderFetch? Fetch { get; set; }
    public Func<JsonNode?, ModelInfo, Task<JsonNode?>>? OnPayload { get; set; }
    public Func<ProviderResponseInfo, ModelInfo, Task>? OnResponse { get; set; }
    public Func<Dictionary<string, string?>, Dictionary<string, string?>>? TransformHeaders { get; set; }
    public int? TimeoutMs { get; set; }
    public int? MaxRetries { get; set; }
    public int? MaxRetryDelayMs { get; set; }
}

public sealed class ImageRequestOptions : ProviderJsonOptions
{
    public string? AspectRatio { get; set; }
    public string? Size { get; set; }
    public string? SessionId { get; set; }
    public JsonObject? Metadata { get; set; }
}

public sealed class ClassifierRequestOptions : ProviderJsonOptions
{
    public double? Temperature { get; set; }
    public string? SessionId { get; set; }
}

public sealed class JsonHttpException : Exception
{
    public int? Status { get; init; }
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string Body { get; init; } = "";
    public JsonHttpException(string message) : base(message) { }
}

public sealed class ProviderJsonTimeoutException : Exception
{
    public ProviderJsonTimeoutException(string message) : base(message) { }
}

public sealed record ProviderErrorInfo(int? Status, string? Body, string Message, bool MessageCarriesBody);

public static class ProviderErrors
{
    public const int MaxProviderErrorBodyChars = 4000;

    public static ProviderErrorInfo Normalize(Exception error)
    {
        if (error is JsonHttpException http)
        {
            var trimmed = http.Body.Trim();
            string? body = trimmed.Length == 0 ? null : Truncate(trimmed, MaxProviderErrorBodyChars);
            var carries = body is null || http.Message.Contains(body, StringComparison.Ordinal);
            return new ProviderErrorInfo(http.Status, body, http.Message, carries);
        }
        if (error is OperationCanceledException)
            return new ProviderErrorInfo(null, null, "Request aborted", false);
        return new ProviderErrorInfo(null, null, error.Message, false);
    }

    public static string Format(ProviderErrorInfo info, string? prefix = null)
    {
        if (info.MessageCarriesBody || info.Status is null || info.Body is null)
        {
            return prefix is not null && info.Status is not null
                ? $"{prefix} ({info.Status}): {info.Message}"
                : info.Message;
        }
        return prefix is not null ? $"{prefix} ({info.Status}): {info.Body}" : $"{info.Status}: {info.Body}";
    }

    public static string Format(Exception error, string? prefix = null) => Format(Normalize(error), prefix);

    public static string Truncate(string text, int maxChars) =>
        text.Length <= maxChars ? text : $"{text[..maxChars]}... [truncated {text.Length - maxChars} chars]";
}

public static class MediaJson
{
    public static bool IsRecord(JsonNode? node) => node is JsonObject;

    public static double? Number(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<decimal>(out var m)) return (double)m;
        if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
            return el.GetDouble();
        return null;
    }

    public static double? Number(JsonObject? obj, string name) =>
        obj is not null && obj.TryGetPropertyValue(name, out var value) ? Number(value) : null;

    public static string? String(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s)) return s;
        if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.String)
            return el.GetString();
        return null;
    }

    public static string? String(JsonObject? obj, string name) =>
        obj is not null && obj.TryGetPropertyValue(name, out var value) ? String(value) : null;

    public static bool? Bool(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<bool>(out var b)) return b;
        if (v.TryGetValue<JsonElement>(out var el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False))
            return el.GetBoolean();
        return null;
    }

    public static bool? Bool(JsonObject? obj, string name) =>
        obj is not null && obj.TryGetPropertyValue(name, out var value) ? Bool(value) : null;

    public static JsonObject? Obj(JsonNode? node) => node as JsonObject;
    public static JsonArray? Arr(JsonNode? node) => node as JsonArray;

    public static string NumString(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsPositiveInfinity(value)) return "Infinity";
        if (double.IsNegativeInfinity(value)) return "-Infinity";
        if (value == 0) return "0";
        return value.ToString("R", CultureInfo.InvariantCulture);
    }

    public static string jsString(JsonNode? node)
    {
        if (node is null) return "null";
        if (String(node) is { } s) return s;
        if (Bool(node) is { } b) return b ? "true" : "false";
        if (Number(node) is { } n) return n.ToString(CultureInfo.InvariantCulture);
        return PiJson.Stringify(node);
    }

    public static JsonObject CreateEmptyCost() => new()
    {
        ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0,
    };

    public static double FiniteNonNegative(JsonNode? node)
    {
        var n = Number(node);
        return n is { } v && double.IsFinite(v) && v >= 0 ? v : 0;
    }

    public static double FiniteNonNegative(JsonObject? obj, string name) =>
        obj is not null && obj.TryGetPropertyValue(name, out var node) ? FiniteNonNegative(node) : 0;

    public static bool IsValidCost(JsonNode? node)
    {
        var n = Number(node);
        return n is { } v && double.IsFinite(v) && v >= 0;
    }

    public static bool IsValidCost(JsonObject? obj, string name, out double value)
    {
        value = 0;
        if (obj is null || !obj.TryGetPropertyValue(name, out var node)) return false;
        var n = Number(node);
        if (n is { } v && double.IsFinite(v) && v >= 0) { value = v; return true; }
        return false;
    }

    public static double? OptionalNonNegative(JsonObject? obj, string name)
    {
        if (obj is null || !obj.TryGetPropertyValue(name, out var node)) return null;
        var n = Number(node);
        return n is { } v && double.IsFinite(v) && v >= 0 ? v : null;
    }

    /// <summary>Reference calculateCost(model, usage) for media/classifier usages.</summary>
    public static JsonObject CalculateCost(ModelInfo model, JsonObject usage)
    {
        var input = Number(usage, "input") ?? 0;
        var output = Number(usage, "output") ?? 0;
        var cacheRead = Number(usage, "cacheRead") ?? 0;
        var cacheWrite = Number(usage, "cacheWrite") ?? 0;
        var cacheWrite1h = Number(usage, "cacheWrite1h") ?? 0;
        var inputTokens = input + cacheRead + cacheWrite;
        var inputRate = model.Cost.Input;
        var outputRate = model.Cost.Output;
        var cacheReadRate = model.Cost.CacheRead;
        var cacheWriteRate = model.Cost.CacheWrite;
        double matchedThreshold = -1;
        if (model.Cost.Tiers is { } tiers)
        {
            foreach (var t in tiers.OfType<JsonObject>())
            {
                var above = Number(t, "inputTokensAbove") ?? 0;
                if (inputTokens > above && above > matchedThreshold)
                {
                    matchedThreshold = above;
                    inputRate = Number(t, "input") ?? inputRate;
                    outputRate = Number(t, "output") ?? outputRate;
                    cacheReadRate = Number(t, "cacheRead") ?? cacheReadRate;
                    cacheWriteRate = Number(t, "cacheWrite") ?? cacheWriteRate;
                }
            }
        }
        var longWrite = Math.Min(cacheWrite1h, cacheWrite);
        var shortWrite = cacheWrite - longWrite;
        var imageRate = model.Cost.ImageOutput;
        var reportedImageOutput = Number(usage, "imageOutput");
        var imageTokens = imageRate is null ? 0 : Math.Min(output, reportedImageOutput ?? output);
        var costInput = (inputRate / 1_000_000.0) * input;
        var costOutput = ((outputRate * (output - imageTokens)) + (imageRate ?? 0) * imageTokens) / 1_000_000.0;
        var costCacheRead = (cacheReadRate / 1_000_000.0) * cacheRead;
        var costCacheWrite = ((cacheWriteRate * shortWrite) + inputRate * 2 * longWrite) / 1_000_000.0;
        var total = costInput + costOutput + costCacheRead + costCacheWrite;
        return new JsonObject
        {
            ["input"] = costInput,
            ["output"] = costOutput,
            ["cacheRead"] = costCacheRead,
            ["cacheWrite"] = costCacheWrite,
            ["total"] = total,
            ["totalFromProvider"] = false,
        };
    }

    public static JsonObject NewUsage(
        double input, double output, double cacheRead, double cacheWrite, double totalTokens,
        double? reasoning = null, double? imageOutput = null, JsonObject? cost = null)
    {
        var usage = new JsonObject
        {
            ["input"] = input,
            ["output"] = output,
            ["cacheRead"] = cacheRead,
            ["cacheWrite"] = cacheWrite,
        };
        if (reasoning is not null) usage["reasoning"] = reasoning.Value;
        if (imageOutput is not null) usage["imageOutput"] = imageOutput.Value;
        usage["totalTokens"] = totalTokens;
        usage["cost"] = cost ?? CreateEmptyCost();
        return usage;
    }
}

public static class ProviderJsonRequest
{
    private const int DefaultMaxRetryDelayMs = 60_000;

    public static Dictionary<string, string> MergeHeaderSources(params IEnumerable<KeyValuePair<string, string?>>?[] sources)
    {
        var merged = new Dictionary<string, (string Name, string Value)>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            if (source is null) continue;
            foreach (var (name, value) in source)
            {
                var lower = name.ToLowerInvariant();
                merged.Remove(lower);
                if (value is not null) merged[lower] = (name, value);
            }
        }
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, pair) in merged) result[pair.Name] = pair.Value;
        return result;
    }

    private static async Task<ProviderFetchResponse> DefaultFetchAsync(ProviderHttpRequest request, CancellationToken ct)
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var httpRequest = new HttpRequestMessage(new HttpMethod(request.Method), request.Url);
        var hasContentType = false;
        string? contentType = null;
        foreach (var (key, value) in request.Headers)
        {
            if (key.Equals("content-type", StringComparison.OrdinalIgnoreCase))
            {
                hasContentType = true;
                contentType = value;
                continue;
            }
            httpRequest.Headers.TryAddWithoutValidation(key, value);
        }
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(request.Body));
        if (hasContentType && contentType is not null)
            content.Headers.TryAddWithoutValidation("content-type", contentType);
        else
            content.Headers.TryAddWithoutValidation("content-type", "application/json");
        httpRequest.Content = content;
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch
        {
            client.Dispose();
            httpRequest.Dispose();
            throw;
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in response.Headers) headers[k.ToLowerInvariant()] = string.Join(", ", v);
        foreach (var (k, v) in response.Content.Headers) headers[k.ToLowerInvariant()] = string.Join(", ", v);
        return new ProviderFetchResponse
        {
            Status = (int)response.StatusCode,
            Headers = headers,
            ReadBodyAsync = async token =>
            {
                try
                {
                    return await response.Content.ReadAsStringAsync(token);
                }
                finally
                {
                    response.Dispose();
                    httpRequest.Dispose();
                    client.Dispose();
                }
            },
        };
    }

    public static async Task<JsonNode?> PostJsonAsync(
        string label,
        string url,
        ModelInfo model,
        JsonNode? body,
        ProviderJsonOptions? options,
        int[]? noRetryStatuses = null,
        bool requireApiKey = true,
        bool observe = true)
    {
        var opts = options ?? new ProviderJsonOptions();
        if (requireApiKey && string.IsNullOrEmpty(opts.ApiKey))
            throw new InvalidOperationException($"No API key for provider: {model.Provider}");
        var apiKey = opts.ApiKey ?? "";
        var payload = body?.DeepClone();
        if (observe && opts.OnPayload is not null)
        {
            var transformed = await opts.OnPayload(payload, model);
            if (transformed is not null) payload = transformed;
        }
        var requestFetch = opts.Fetch ?? DefaultFetchAsync;
        var headers = BuildHeaders(model, apiKey, opts.Headers);
        var maxRetries = opts.MaxRetries ?? 2;
        var retriesRemaining = maxRetries;
        var retryIndex = 0;
        while (true)
        {
            Exception error;
            using (var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(opts.Signal))
            {
                if (opts.TimeoutMs is { } timeoutMs) attemptCts.CancelAfter(timeoutMs);
                var token = attemptCts.Token;
                try
                {
                    var request = new ProviderHttpRequest
                    {
                        Url = url,
                        Method = "POST",
                        Headers = headers,
                        Body = PiJson.Stringify(payload),
                    };
                    var response = await requestFetch(request, token);
                    var responseHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (k, v) in response.Headers) responseHeaders[k.ToLowerInvariant()] = v;
                    if (observe && opts.OnResponse is not null)
                        await opts.OnResponse(new ProviderResponseInfo { Status = response.Status, Headers = responseHeaders }, model);
                    if (response.Status < 200 || response.Status >= 300)
                    {
                        var failureBody = await response.ReadBodyAsync(token);
                        throw new JsonHttpException($"{label} returned {response.Status}")
                        {
                            Status = response.Status,
                            Headers = responseHeaders,
                            Body = failureBody,
                        };
                    }
                    var text = await response.ReadBodyAsync(token);
                    return PiJson.Parse(text);
                }
                catch (OperationCanceledException) when (opts.Signal.IsCancellationRequested)
                {
                    throw new OperationCanceledException("Request aborted", opts.Signal);
                }
                catch (Exception ex)
                {
                    if (opts.TimeoutMs is not null && !opts.Signal.IsCancellationRequested && attemptCts.IsCancellationRequested)
                        error = new ProviderJsonTimeoutException($"Request timed out after {opts.TimeoutMs}ms");
                    else
                        error = ex;
                }
            }
            if (opts.Signal.IsCancellationRequested)
                throw new OperationCanceledException("Request aborted", opts.Signal);
            if (retriesRemaining <= 0 || !IsRetryable(error, noRetryStatuses))
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            var delayMs = GetRetryDelayMs(error, retryIndex, opts.MaxRetryDelayMs);
            retryIndex++;
            retriesRemaining--;
            if (delayMs > 0)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(delayMs), opts.Signal);
                }
                catch (OperationCanceledException)
                {
                    throw new OperationCanceledException("Request aborted", opts.Signal);
                }
            }
        }
    }

    private static Dictionary<string, string> BuildHeaders(ModelInfo model, string apiKey, Dictionary<string, string?>? extra)
    {
        var identity = new[]
        {
            new KeyValuePair<string, string?>("User-Agent", IdentityHeaders.UserAgent()),
        }.AsEnumerable();
        var defaultsList = new List<KeyValuePair<string, string?>>();
        if (!string.IsNullOrEmpty(apiKey))
            defaultsList.Add(new KeyValuePair<string, string?>("authorization", $"Bearer {apiKey}"));
        defaultsList.Add(new KeyValuePair<string, string?>("content-type", "application/json"));
        var defaults = defaultsList.ToArray();
        var modelHeaders = model.Headers?.Select(kv => new KeyValuePair<string, string?>(kv.Key, kv.Value));
        var extraHeaders = extra?.Select(kv => new KeyValuePair<string, string?>(kv.Key, kv.Value));
        return MergeHeaderSources(identity, defaults, modelHeaders, extraHeaders);
    }

    private static bool IsRetryable(Exception error, int[]? noRetryStatuses)
    {
        if (error is ProviderJsonTimeoutException) return true;
        if (error is not JsonHttpException http) return false;
        if (http.Status is not { } status) return true;
        if (noRetryStatuses is not null && noRetryStatuses.Contains(status)) return false;
        if (http.Headers.TryGetValue("x-should-retry", out var should))
        {
            if (should == "true") return true;
            if (should == "false") return false;
        }
        return status is 408 or 409 or 429 || status >= 500;
    }

    private static double ValidateServerRetryDelayMs(double delayMs, int? maxRetryDelayMs, string providerErrorMessage)
    {
        var maxDelayMs = maxRetryDelayMs ?? DefaultMaxRetryDelayMs;
        if (maxDelayMs > 0 && delayMs > maxDelayMs)
            throw new InvalidOperationException(
                $"Server requested {(int)Math.Ceiling(delayMs / 1000.0)}s retry delay (max: {(int)Math.Ceiling(maxDelayMs / 1000.0)}s). {providerErrorMessage}");
        return delayMs;
    }

    private static double GetRetryDelayMs(Exception error, int retryIndex, int? maxRetryDelayMs)
    {
        Dictionary<string, string>? headers = error is JsonHttpException http ? http.Headers : null;
        if (headers is not null)
        {
            if (headers.TryGetValue("retry-after-ms", out var retryAfterMs) &&
                double.TryParse(retryAfterMs, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) &&
                double.IsFinite(ms))
                return ValidateServerRetryDelayMs(ms, maxRetryDelayMs, error.Message);
            if (headers.TryGetValue("retry-after", out var retryAfter))
            {
                if (double.TryParse(retryAfter, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                {
                    var delay = seconds * 1000;
                    if (double.IsFinite(delay)) return ValidateServerRetryDelayMs(delay, maxRetryDelayMs, error.Message);
                }
                else if (DateTimeOffset.TryParse(retryAfter, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                {
                    var delay = (date - DateTimeOffset.UtcNow).TotalMilliseconds;
                    if (double.IsFinite(delay)) return ValidateServerRetryDelayMs(delay, maxRetryDelayMs, error.Message);
                }
            }
        }
        var exponential = Math.Min(0.5 * Math.Pow(2, retryIndex), 8) * 1000;
        return exponential * (1 - Random.Shared.NextDouble() * 0.25);
    }

    public static JsonObject? ParsePiUsage(JsonNode? value, ModelInfo model)
    {
        if (value is not JsonObject obj) return null;
        var hasTokens = (obj.TryGetPropertyValue("input", out var inNode) && MediaJson.Number(inNode) is not null) ||
                        (obj.TryGetPropertyValue("output", out var outNode) && MediaJson.Number(outNode) is not null);
        var rawCost = obj["cost"] as JsonObject;
        var hasProviderCost = rawCost is not null && rawCost.TryGetPropertyValue("total", out var totalNode) && MediaJson.Number(totalNode) is { } tv && double.IsFinite(tv);
        if (!hasTokens && !hasProviderCost) return null!;
        var input = MediaJson.FiniteNonNegative(obj["input"]);
        var output = MediaJson.FiniteNonNegative(obj["output"]);
        var cacheRead = MediaJson.FiniteNonNegative(obj["cacheRead"]);
        var cacheWrite = MediaJson.FiniteNonNegative(obj["cacheWrite"]);
        double totalTokens = input + output + cacheRead + cacheWrite;
        if (obj.TryGetPropertyValue("totalTokens", out var totalTokensNode) && MediaJson.Number(totalTokensNode) is { } tt && double.IsFinite(tt) && tt >= 0)
            totalTokens = tt;
        var usage = new JsonObject
        {
            ["input"] = input,
            ["output"] = output,
            ["cacheRead"] = cacheRead,
            ["cacheWrite"] = cacheWrite,
        };
        if (MediaJson.OptionalNonNegative(obj, "reasoning") is { } reasoning) usage["reasoning"] = reasoning;
        if (MediaJson.OptionalNonNegative(obj, "imageOutput") is { } imageOutput) usage["imageOutput"] = imageOutput;
        usage["totalTokens"] = totalTokens;
        if (hasProviderCost)
        {
            var cost = new JsonObject
            {
                ["input"] = MediaJson.FiniteNonNegative(rawCost!["input"]),
                ["output"] = MediaJson.FiniteNonNegative(rawCost["output"]),
                ["cacheRead"] = MediaJson.FiniteNonNegative(rawCost["cacheRead"]),
                ["cacheWrite"] = MediaJson.FiniteNonNegative(rawCost["cacheWrite"]),
                ["total"] = MediaJson.FiniteNonNegative(rawCost["total"]),
            };
            if (MediaJson.Bool(rawCost, "totalFromProvider") is { } tfp) cost["totalFromProvider"] = tfp;
            usage["cost"] = cost;
        }
        else
        {
            usage["cost"] = MediaJson.CalculateCost(model, usage);
        }
        return usage;
    }
}
