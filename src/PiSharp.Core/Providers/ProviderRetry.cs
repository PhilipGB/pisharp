using System.Globalization;

namespace PiSharp.Core.Providers;

public sealed class ProviderTimeoutException : Exception
{
    public ProviderTimeoutException(string message) : base(message) { }
}

public sealed class ProviderHttpFailure : Exception
{
    public int Status { get; init; }
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string Body { get; init; } = "";
    public ProviderHttpFailure(string message) : base(message) { }
}

public static class ProviderRetry
{
    public static async Task<HttpResponseMessage> SendAsync(
        Func<CancellationToken, Task<HttpResponseMessage>> sendAttempt,
        Func<HttpResponseMessage, CancellationToken, Task<ProviderHttpFailure>> buildFailure,
        LlmRequestOptions options,
        CancellationToken ct)
    {
        var maxRetries = options.MaxRetries ?? 0;
        var retriesRemaining = maxRetries;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            HttpResponseMessage? response = null;
            ProviderHttpFailure? failure = null;
            try
            {
                response = await sendAttempt(ct);
                if (response.IsSuccessStatusCode) return response;
                failure = await buildFailure(response, ct);
            }
            catch (ProviderTimeoutException)
            {
                response?.Dispose();
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                response?.Dispose();
                throw new OperationCanceledException("Request aborted", ct);
            }
            catch (ProviderHttpFailure f)
            {
                failure = f;
            }
            catch
            {
                response?.Dispose();
                throw;
            }
            response?.Dispose();
            if (failure is null) throw new InvalidOperationException("Provider request failed");
            if (retriesRemaining <= 0 || !IsRetryable(failure)) throw failure;
            var retryIndex = maxRetries - retriesRemaining;
            retriesRemaining--;
            var delayMs = GetRetryDelayMs(failure, retryIndex, options.MaxRetryDelayMs);
            if (delayMs > 0)
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct);
        }
    }

    private static bool IsRetryable(ProviderHttpFailure failure)
    {
        if (failure.Headers.TryGetValue("x-should-retry", out var should))
        {
            if (should == "true") return true;
            if (should == "false") return false;
        }
        return failure.Status is 408 or 409 or 429 || failure.Status >= 500;
    }

    private static double ValidateServerRetryDelayMs(double delayMs, int? maxRetryDelayMs, string providerErrorMessage)
    {
        var maxDelayMs = maxRetryDelayMs ?? 60_000;
        if (maxDelayMs > 0 && delayMs > maxDelayMs)
            throw new InvalidOperationException($"Server requested {(int)Math.Ceiling(delayMs / 1000.0)}s retry delay (max: {(int)Math.Ceiling(maxDelayMs / 1000.0)}s). {providerErrorMessage}");
        return delayMs;
    }

    private static double GetRetryDelayMs(ProviderHttpFailure failure, int retryIndex, int? maxRetryDelayMs)
    {
        if (failure.Headers.TryGetValue("retry-after-ms", out var retryAfterMs) &&
            double.TryParse(retryAfterMs, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && double.IsFinite(ms))
            return ValidateServerRetryDelayMs(ms, maxRetryDelayMs, failure.Message);
        if (failure.Headers.TryGetValue("retry-after", out var retryAfter))
        {
            if (double.TryParse(retryAfter, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            {
                var delayMs = seconds * 1000;
                if (double.IsFinite(delayMs)) return ValidateServerRetryDelayMs(delayMs, maxRetryDelayMs, failure.Message);
            }
            else if (DateTimeOffset.TryParse(retryAfter, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            {
                var delayMs = (date - DateTimeOffset.UtcNow).TotalMilliseconds;
                if (double.IsFinite(delayMs)) return ValidateServerRetryDelayMs(delayMs, maxRetryDelayMs, failure.Message);
            }
        }
        var exponential = Math.Min(0.5 * Math.Pow(2, retryIndex), 8) * 1000;
        return exponential * (1 - Random.Shared.NextDouble() * 0.25);
    }

    public static Dictionary<string, string> HeaderDict(HttpResponseMessage response)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in response.Headers) dict[k] = string.Join(", ", v);
        foreach (var (k, v) in response.Content.Headers) dict[k] = string.Join(", ", v);
        return dict;
    }
}
