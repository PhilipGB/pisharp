using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

public sealed class LlmRequestOptions
{
    public string? ApiKey { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    public IReadOnlyDictionary<string, string>? Env { get; init; }
    public string? SessionId { get; init; }
    public string? Reasoning { get; init; }
    public bool ThinkingEnabled { get; init; }
    public string? ThinkingBudgetTokens { get; init; }
    public string? ThinkingDisplay { get; init; }
    public bool? InterleavedThinking { get; init; }
    public double? Temperature { get; init; }
    public int? MaxTokens { get; init; }
    public string? ToolChoice { get; init; }
    public JsonObject? SamplingParams { get; init; }
    public string? CacheRetention { get; init; }
    public JsonObject? ThinkingBudgets { get; init; }
    public string? Transport { get; init; }
    public int? TimeoutMs { get; init; }
    public int? MaxRetries { get; init; }
    public int? MaxRetryDelayMs { get; init; }
    public bool DisableContinuation { get; init; }
    public JsonObject? Metadata { get; init; }
}

public sealed class ProviderEvent
{
    public required string Type { get; init; }
    public required JsonObject EventData { get; init; }
    public required JsonObject Partial { get; init; }
    public JsonObject? Final { get; init; }
}

public interface ILlmClient
{
    IAsyncEnumerable<ProviderEvent> StreamAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, CancellationToken ct);
}

public static class LlmClients
{
    private static readonly object RegistryLock = new();
    private static readonly Dictionary<string, ILlmClient> RegisteredClients = new(StringComparer.Ordinal);

    /// <summary>Register a custom/faux API transport, e.g. for embeddings or tests.</summary>
    public static void Register(string api, ILlmClient client)
    {
        lock (RegistryLock) RegisteredClients[api] = client;
    }

    public static bool Unregister(string api)
    {
        lock (RegistryLock) return RegisteredClients.Remove(api);
    }

    public static ILlmClient ForApi(string api)
    {
        lock (RegistryLock)
            if (RegisteredClients.TryGetValue(api, out var registered)) return registered;
        return api switch
        {
            "openai-completions" => new OpenAiCompletionsClient(),
            "anthropic-messages" => new AnthropicMessagesClient(),
            "openai-responses" => new OpenAiResponsesClient(),
            "openai-codex-responses" => new OpenAiResponsesClient(false, true),
            "azure-openai-responses" => new OpenAiResponsesClient(true),
            "pi-messages" => new PiMessagesClient(),
            "google-generative-ai" => new GoogleGenerativeAiClient(),
            "google-vertex" => new GoogleGenerativeAiClient(true),
            "google-interactions" => new GoogleInteractionsClient(),
            "mistral-conversations" => new MistralConversationsClient(),
            "bedrock-converse-stream" => new BedrockConverseClient(),
            _ => new UnsupportedApiClient(api),
        };
    }
}

public static class IdentityHeaders
{
    public static string UserAgent()
    {
        var runtime = $"dotnet/{Environment.Version}";
        return $"pi/{VersionInfo.PiVersion} ({Paths.PiPaths.PlatformName}; {runtime}; {Paths.PiPaths.ArchName})";
    }

    public static Dictionary<string, string> ForTarget(string provider, string baseUrl)
    {
        var headers = new Dictionary<string, string> { ["User-Agent"] = UserAgent() };
        if (provider == "openrouter" || baseUrl.Contains("openrouter.ai"))
        {
            headers["HTTP-Referer"] = "https://pi.dev";
            headers["X-OpenRouter-Title"] = "pi";
            headers["X-OpenRouter-Categories"] = "cli-agent";
        }
        else if (provider == "nvidia" || baseUrl.Contains("integrate.api.nvidia.com"))
            headers["X-BILLING-INVOKE-ORIGIN"] = "Pi";
        else if (provider is "opencode" or "opencode-go" || baseUrl.Contains("opencode.ai"))
            headers["x-opencode-client"] = "pi";
        return headers;
    }

    public static Dictionary<string, string>? WithOpenCodeSession(string provider, string baseUrl, string? sessionId, Dictionary<string, string>? headers)
    {
        if (string.IsNullOrEmpty(sessionId)) return headers;
        var isOpenCode = provider is "opencode" or "opencode-go" || baseUrl.Contains("opencode.ai");
        if (!isOpenCode) return headers;
        if (headers is not null && headers.Keys.Any(k => k.Equals("x-opencode-session", StringComparison.OrdinalIgnoreCase))) return headers;
        var result = headers is null ? new Dictionary<string, string>() : new Dictionary<string, string>(headers);
        result["x-opencode-session"] = sessionId;
        return result;
    }
}

public sealed class UnsupportedApiClient : ILlmClient
{
    private readonly string _api;
    public UnsupportedApiClient(string api) { _api = api; }

    public async IAsyncEnumerable<ProviderEvent> StreamAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        var output = Messages.Transcript.CreateAssistantMessage(model, "error");
        output["errorMessage"] = $"Unsupported API: {_api}";
        yield return new ProviderEvent { Type = "error", EventData = new JsonObject { ["type"] = "error", ["reason"] = "error" }, Partial = (JsonObject)output.DeepClone(), Final = output };
    }
}

internal static class ProviderHelpers
{
    private static System.Net.Sockets.SocketException? FindSocket(Exception? ex)
    {
        while (ex is not null)
        {
            if (ex is System.Net.Sockets.SocketException se) return se;
            ex = ex.InnerException;
        }
        return null;
    }

    public static string? NodeConnectionError(Exception ex, string style)
    {
        if (ex is ProviderTimeoutException || ex is OperationCanceledException) return null;
        var socket = FindSocket(ex);
        if (socket is null && ex is not HttpRequestException) return null;
        var text = ex.Message;
        for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
            if (!string.IsNullOrEmpty(inner.Message) && inner.Message != text) text += " " + inner.Message;
        var match = System.Text.RegularExpressions.Regex.Match(text, @"\(([^()\s]+):(\d+)\)");
        string cause;
        if (socket?.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused || text.Contains("Connection refused", StringComparison.OrdinalIgnoreCase))
            cause = match.Success ? $"connect ECONNREFUSED {match.Groups[1].Value}:{match.Groups[2].Value}" : "connect ECONNREFUSED";
        else if (socket?.SocketErrorCode == System.Net.Sockets.SocketError.HostNotFound)
            cause = "getaddrinfo ENOTFOUND";
        else
            cause = socket?.Message ?? ex.Message;
        return style switch
        {
            "openai" or "anthropic" => $"Connection error.: {cause}",
            "google" => $"fetch failed: {cause}",
            "mistral" => "fetch failed",
            _ => cause,
        };
    }

    public static JsonArray ContentToArray(JsonNode? content)
    {
        if (content is JsonArray arr) return (JsonArray)arr.DeepClone();
        if (content is JsonValue v && v.TryGetValue<string>(out var s)) return Messages.Transcript.TextContent(s);
        return new JsonArray();
    }

    public static string ContentText(JsonNode? content)
    {
        if (content is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        if (content is JsonArray arr)
            return string.Join("\n", arr.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));
        return "";
    }

    public static string NormalizeToolCallIdOpenAi(ModelInfo model, string id)
    {
        if (id.Contains('|'))
        {
            var sep = id.IndexOf('|');
            static string Clean(string s) => new string(s.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
            var callId = Clean(id[..sep]);
            var itemId = Clean(id[(sep + 1)..]);
            var combined = itemId.Length > 0 ? $"{callId}_{itemId}" : callId;
            if (combined.Length <= 40) return combined;
            var hash = PiJson.RandomHex(4);
            var prefix = callId[..Math.Min(callId.Length, Math.Max(1, 40 - hash.Length - 1))];
            return $"{prefix}_{hash}";
        }
        if (model.Provider == "openai" && id.Length > 40) return id[..40];
        return id;
    }
}
