using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

public sealed class FauxModelDefinition
{
    public required string Id { get; init; }
    public string? Name { get; init; }
    public bool? Reasoning { get; init; }
    public List<string>? Input { get; init; }
    public JsonObject? InputLimits { get; init; }
    public ModelCost? Cost { get; init; }
    public int? ContextWindow { get; init; }
    public int? MaxTokens { get; init; }
    public int? Rank { get; init; }
    public string? Label { get; init; }
}

public sealed class FauxDeferredOptions
{
    public int PendingFetches { get; init; }
    public double? PollAfterMs { get; init; }
}

public sealed class FauxTokenSize
{
    public int Min { get; init; } = 3;
    public int Max { get; init; } = 5;
}

public sealed class FauxProviderOptions
{
    public string? Api { get; init; }
    public string? Provider { get; init; }
    public List<FauxModelDefinition>? Models { get; init; }
    public FauxDeferredOptions? Deferred { get; init; }
    public double? TokensPerSecond { get; init; }
    public FauxTokenSize? TokenSize { get; init; }
}

public sealed class FauxProviderState
{
    public int CallCount { get; set; }
    public int DeferredFetchCount { get; set; }
    public List<JsonObject> CancelledDeferred { get; } = new();
}

public sealed class FauxContext
{
    public string? SystemPrompt { get; init; }
    public List<JsonObject> Messages { get; init; } = new();
    public JsonArray? Tools { get; init; }
}

public sealed class FauxStreamOptions
{
    public string? SessionId { get; init; }
    public string? CacheRetention { get; init; }
    public bool Deferred { get; init; }
    public CancellationToken Signal { get; init; }
    public Func<JsonObject, Task>? OnResponse { get; init; }
}

public sealed class FauxFetchOptions
{
    public double? Wait { get; init; }
    public CancellationToken Signal { get; init; }
    public Func<JsonObject, Task>? OnResponse { get; init; }
}

public sealed class FauxDeferredHandle
{
    public required string Provider { get; init; }
    public required string ModelId { get; init; }
    public required string Api { get; init; }
    public required string Id { get; init; }
    public double? PollAfterMs { get; init; }

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["provider"] = Provider, ["modelId"] = ModelId, ["api"] = Api, ["id"] = Id };
        if (PollAfterMs is not null) o["pollAfterMs"] = PollAfterMs.Value;
        return o;
    }

    public static FauxDeferredHandle FromJson(JsonObject o) => new()
    {
        Provider = PiJson.Str(o, "provider") ?? "",
        ModelId = PiJson.Str(o, "modelId") ?? "",
        Api = PiJson.Str(o, "api") ?? "",
        Id = PiJson.Str(o, "id") ?? "",
        PollAfterMs = PiJson.Double(o, "pollAfterMs"),
    };
}

public sealed class FauxResponseStep
{
    public JsonObject? Message { get; init; }
    public Func<FauxContext, FauxStreamOptions?, FauxProviderState, ModelInfo, Task<JsonObject>>? Factory { get; init; }

    public static FauxResponseStep FromMessage(JsonObject message) => new() { Message = message };
    public static FauxResponseStep FromFactory(Func<FauxContext, FauxStreamOptions?, FauxProviderState, ModelInfo, Task<JsonObject>> factory) => new() { Factory = factory };
}

public static class Faux
{
    public static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };
    public static JsonObject Thinking(string thinking) => new() { ["type"] = "thinking", ["thinking"] = thinking };
    public static JsonObject ToolCall(string name, JsonObject arguments, string? id = null) => new()
    {
        ["type"] = "toolCall",
        ["id"] = id ?? RandomId("tool"),
        ["name"] = name,
        ["arguments"] = arguments.DeepClone(),
    };

    public static JsonObject AssistantMessage(JsonNode content, string? stopReason = null, JsonObject? deferred = null, string? errorMessage = null, string? responseId = null, long? timestamp = null)
    {
        var blocks = new JsonArray();
        if (content is JsonArray arr) foreach (var b in arr) blocks.Add(b?.DeepClone());
        else if (content is JsonObject obj) blocks.Add(obj.DeepClone());
        else if (content is JsonValue v && v.TryGetValue<string>(out var s)) blocks.Add(Text(s));
        var message = new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = blocks,
            ["api"] = "faux",
            ["provider"] = "faux",
            ["model"] = "faux-1",
            ["usage"] = DefaultUsage().DeepClone(),
            ["stopReason"] = stopReason ?? "stop",
            ["timestamp"] = timestamp ?? PiJson.NowMs(),
        };
        if (deferred is not null) message["deferred"] = deferred.DeepClone();
        if (errorMessage is not null) message["errorMessage"] = errorMessage;
        if (responseId is not null) message["responseId"] = responseId;
        return message;
    }

    public static JsonObject CloneMessage(JsonObject message, string api, string provider, string modelId)
    {
        var cloned = (JsonObject)message.DeepClone();
        cloned["api"] = api;
        cloned["provider"] = provider;
        cloned["model"] = modelId;
        if (cloned["timestamp"] is null) cloned["timestamp"] = PiJson.NowMs();
        if (cloned["usage"] is null) cloned["usage"] = DefaultUsage();
        return cloned;
    }

    public static JsonObject DefaultUsage() => Transcript.CreateEmptyUsage();

    internal static string RandomId(string prefix) =>
        $"{prefix}:{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}:{Guid.NewGuid():N}"[..Math.Min(prefix.Length + 1 + 13 + 1 + 8, prefix.Length + 1 + 13 + 1 + 8)];
}

public sealed class FauxProvider
{
    private readonly string _api;
    private readonly string _provider;
    private readonly int _minTokenSize;
    private readonly int _maxTokenSize;
    private readonly double? _tokensPerSecond;
    private readonly FauxProviderOptions _options;
    private readonly Dictionary<string, (FauxDeferredHandle Handle, FauxResponseStep Step, FauxContext Context, FauxStreamOptions? Options, ModelInfo Model, int PendingFetches, bool Cancelled, JsonObject? Final)> _deferred = new();
    private readonly Dictionary<string, List<string>> _promptCache = new();
    private List<FauxResponseStep> _pendingResponses = new();
    private readonly List<ModelInfo> _models = new();

    public string Api => _api;
    public string Provider => _provider;
    public IReadOnlyList<ModelInfo> Models => _models;
    public FauxProviderState State { get; } = new();

    public FauxProvider(FauxProviderOptions? options = null)
    {
        _options = options ?? new FauxProviderOptions();
        _api = _options.Api ?? $"faux:{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}:{Guid.NewGuid():N}"[..];
        _provider = _options.Provider ?? "faux";
        var min = _options.TokenSize?.Min ?? 3;
        var max = _options.TokenSize?.Max ?? 5;
        _minTokenSize = Math.Max(1, Math.Min(min, max));
        _maxTokenSize = Math.Max(_minTokenSize, max);
        _tokensPerSecond = _options.TokensPerSecond;
        var definitions = _options.Models is { Count: > 0 } ? _options.Models : new List<FauxModelDefinition>
        {
            new() { Id = "faux-1", Name = "Faux Model", Reasoning = false, Input = ["text", "image"], Cost = new ModelCost(), ContextWindow = 128000, MaxTokens = 16384 },
        };
        foreach (var def in definitions)
        {
            var cost = def.Cost ?? new ModelCost();
            _models.Add(new ModelInfo
            {
                Id = def.Id,
                Name = def.Name ?? def.Id,
                Api = _api,
                Provider = _provider,
                BaseUrl = "http://localhost:0",
                Reasoning = def.Reasoning ?? false,
                Input = def.Input ?? ["text", "image"],
                InputLimits = def.InputLimits,
                Cost = cost,
                ContextWindow = def.ContextWindow ?? 128000,
                MaxTokens = def.MaxTokens ?? 16384,
                Rank = def.Rank,
                Label = def.Label,
            });
        }
    }

    public ModelInfo GetModel() => _models[0];
    public ModelInfo? GetModel(string modelId) => _models.FirstOrDefault(m => m.Id == modelId);
    public void SetResponses(IEnumerable<FauxResponseStep> responses) => _pendingResponses = responses.ToList();
    public void AppendResponses(IEnumerable<FauxResponseStep> responses) => _pendingResponses.AddRange(responses);
    public int PendingResponseCount => _pendingResponses.Count;

    private JsonObject CreateErrorMessage(string message, string modelId) => new()
    {
        ["role"] = "assistant",
        ["content"] = new JsonArray(),
        ["api"] = _api,
        ["provider"] = _provider,
        ["model"] = modelId,
        ["usage"] = Faux.DefaultUsage(),
        ["stopReason"] = "error",
        ["errorMessage"] = message,
        ["timestamp"] = PiJson.NowMs(),
        ["durationMs"] = 0,
    };

    private static JsonObject CreateDeferredMessage(ModelInfo model, FauxDeferredHandle handle) => new()
    {
        ["role"] = "assistant",
        ["content"] = new JsonArray(),
        ["api"] = model.Api,
        ["provider"] = model.Provider,
        ["model"] = model.Id,
        ["usage"] = Faux.DefaultUsage(),
        ["stopReason"] = "deferred",
        ["deferred"] = handle.ToJson(),
        ["timestamp"] = PiJson.NowMs(),
    };

    private static JsonObject CreateAbortedMessage(JsonObject partial)
    {
        var copy = (JsonObject)partial.DeepClone();
        copy["stopReason"] = "aborted";
        copy["errorMessage"] = "Request was aborted";
        copy["timestamp"] = PiJson.NowMs();
        copy["durationMs"] = 0;
        return copy;
    }

    private static string ContentToText(JsonNode? content)
    {
        if (content is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        if (content is JsonArray arr)
        {
            var parts = new List<string>();
            foreach (var block in arr.OfType<JsonObject>())
            {
                var type = PiJson.Str(block, "type");
                if (type == "text") parts.Add(PiJson.Str(block, "text") ?? "");
                else if (type == "image") parts.Add($"[image:{PiJson.Str(block, "mimeType")}:{(PiJson.Str(block, "data") ?? "").Length}]");
            }
            return string.Join("\n", parts);
        }
        return "";
    }

    private static string AssistantContentToText(JsonNode? content)
    {
        if (content is not JsonArray arr) return "";
        var parts = new List<string>();
        foreach (var block in arr.OfType<JsonObject>())
        {
            var type = PiJson.Str(block, "type");
            if (type == "text") parts.Add(PiJson.Str(block, "text") ?? "");
            else if (type == "thinking") parts.Add(PiJson.Str(block, "thinking") ?? "");
            else if (type == "toolCall") parts.Add($"{PiJson.Str(block, "name")}:{PiJson.Stringify(block["arguments"] ?? new JsonObject())}");
        }
        return string.Join("\n", parts);
    }

    private static string MessageToText(JsonObject message)
    {
        var role = PiJson.Str(message, "role");
        if (role == "system")
        {
            var parts = new List<string> { SystemPromptBuilder.GetSystemMessageText(message) };
            if (PiJson.Arr(message, "toolsRemoved") is { } removed)
                foreach (var tool in removed) parts.Add($"tool-:{PiJson.Stringify(tool)}");
            if (PiJson.Arr(message, "toolsAdded") is { } added)
                foreach (var tool in added) parts.Add($"tool+:{PiJson.Stringify(tool)}");
            return string.Join("\n", parts.Where(p => p.Length > 0));
        }
        if (role == "user") return ContentToText(message["content"]);
        if (role == "assistant") return AssistantContentToText(message["content"]);
        if (role == "toolResult")
        {
            var parts = new List<string> { PiJson.Str(message, "toolName") ?? "" };
            if (message["content"] is JsonArray arr)
                foreach (var block in arr) parts.Add(ContentToText(new JsonArray(block?.DeepClone())));
            return string.Join("\n", parts);
        }
        return "";
    }

    private static int JoinedLength(List<string> messages, int count = -1)
    {
        if (count < 0) count = messages.Count;
        var length = count > 0 ? (count - 1) * 2 : 0;
        for (var i = 0; i < count; i++) length += messages[i].Length;
        return length;
    }

    private static int CommonPrefixLength(string a, string b)
    {
        var length = Math.Min(a.Length, b.Length);
        var index = 0;
        while (index < length && a[index] == b[index]) index++;
        return index;
    }

    private static int CommonPromptPrefixLength(List<string> previous, List<string> current)
    {
        var index = 0;
        while (index < previous.Count && index < current.Count && previous[index] == current[index]) index++;
        string Rest(List<string> messages) => index == messages.Count ? "" : (index > 0 ? "\n\n" : "") + string.Join("\n\n", messages.Skip(index));
        return JoinedLength(previous, index) + CommonPrefixLength(Rest(previous), Rest(current));
    }

    private static int EstimateTokens(string text) => (int)Math.Ceiling(text.Length / 4.0);

    private JsonObject WithUsageEstimate(JsonObject message, FauxContext context, FauxStreamOptions? options)
    {
        var prompt = new List<string>();
        if (!string.IsNullOrEmpty(context.SystemPrompt) || (context.Tools is { Count: > 0 }))
        {
            var initial = new JsonObject { ["role"] = "system", ["content"] = context.SystemPrompt ?? "", ["timestamp"] = 0 };
            if (context.Tools is { Count: > 0 }) initial["toolsAdded"] = context.Tools.DeepClone();
            prompt.Add($"system:{MessageToText(initial)}");
        }
        foreach (var msg in context.Messages) prompt.Add($"{PiJson.Str(msg, "role")}:{MessageToText(msg)}");
        var promptLength = JoinedLength(prompt);
        var promptTokens = (int)Math.Ceiling(promptLength / 4.0);
        var outputTokens = EstimateTokens(AssistantContentToText(message["content"]));
        long input = promptTokens, cacheRead = 0, cacheWrite = 0;
        var sessionId = options?.SessionId;
        if (!string.IsNullOrEmpty(sessionId) && options?.CacheRetention != "none")
        {
            if (_promptCache.TryGetValue(sessionId, out var previousPrompt))
            {
                var cachedChars = CommonPromptPrefixLength(previousPrompt, prompt);
                cacheRead = (int)Math.Ceiling(cachedChars / 4.0);
                cacheWrite = Math.Max(0, promptTokens - cacheRead);
            }
            else cacheWrite = promptTokens;
            input = 0;
            _promptCache[sessionId] = prompt;
        }
        message["usage"] = new JsonObject
        {
            ["input"] = input,
            ["output"] = outputTokens,
            ["cacheRead"] = cacheRead,
            ["cacheWrite"] = cacheWrite,
            ["totalTokens"] = input + outputTokens + cacheRead + cacheWrite,
            ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0 },
        };
        return message;
    }

    private List<string> SplitByTokenSize(string text)
    {
        var chunks = new List<string>();
        var index = 0;
        while (index < text.Length)
        {
            var tokenSize = _minTokenSize + Random.Shared.Next(_maxTokenSize - _minTokenSize + 1);
            var charSize = Math.Max(1, tokenSize * 4);
            var length = Math.Min(charSize, text.Length - index);
            chunks.Add(text.Substring(index, length));
            index += length;
        }
        if (chunks.Count == 0) chunks.Add("");
        return chunks;
    }

    private async Task ScheduleChunkAsync(string chunk, CancellationToken signal)
    {
        if (_tokensPerSecond is not { } tps || tps <= 0)
        {
            await Task.Yield();
            return;
        }
        var delayMs = EstimateTokens(chunk) / tps * 1000.0;
        await Task.Delay(TimeSpan.FromMilliseconds(delayMs), signal).ContinueWith(_ => { });
    }

    private static ProviderEvent Event(string type, JsonObject data, JsonObject partial, JsonObject? final = null) => new()
    {
        Type = type,
        EventData = data,
        Partial = partial,
        Final = final,
    };

    private async IAsyncEnumerable<ProviderEvent> StreamWithDeltasAsync(JsonObject message, FauxStreamOptions? options, [EnumeratorCancellation] CancellationToken signal)
    {
        var partial = (JsonObject)message.DeepClone();
        partial["content"] = new JsonArray();
        partial["stopReason"] = "pending";
        var content = message["content"] as JsonArray ?? new JsonArray();
        if (signal.IsCancellationRequested)
        {
            var aborted = CreateAbortedMessage(partial);
            yield return Event("error", new JsonObject { ["type"] = "error", ["reason"] = "aborted" }, (JsonObject)aborted.DeepClone(), (JsonObject)aborted.DeepClone());
            yield break;
        }
        yield return Event("start", new JsonObject { ["type"] = "start" }, (JsonObject)partial.DeepClone());
        for (var index = 0; index < content.Count; index++)
        {
            if (signal.IsCancellationRequested)
            {
                var aborted = CreateAbortedMessage(partial);
                yield return Event("error", new JsonObject { ["type"] = "error", ["reason"] = "aborted" }, (JsonObject)aborted.DeepClone(), (JsonObject)aborted.DeepClone());
                yield break;
            }
            if (content[index] is not JsonObject block) continue;
            var type = PiJson.Str(block, "type");
            if (type == "thinking")
            {
                var thinkingBlock = new JsonObject { ["type"] = "thinking", ["thinking"] = "" };
                ((JsonArray)partial["content"]!).Add(thinkingBlock);
                yield return Event("thinking_start", new JsonObject { ["type"] = "thinking_start", ["contentIndex"] = index }, (JsonObject)partial.DeepClone());
                foreach (var chunk in SplitByTokenSize(PiJson.Str(block, "thinking") ?? ""))
                {
                    await ScheduleChunkAsync(chunk, signal);
                    if (signal.IsCancellationRequested)
                    {
                        var aborted = CreateAbortedMessage(partial);
                        yield return Event("error", new JsonObject { ["type"] = "error", ["reason"] = "aborted" }, (JsonObject)aborted.DeepClone(), (JsonObject)aborted.DeepClone());
                        yield break;
                    }
                    thinkingBlock["thinking"] = (PiJson.Str(thinkingBlock, "thinking") ?? "") + chunk;
                    yield return Event("thinking_delta", new JsonObject { ["type"] = "thinking_delta", ["contentIndex"] = index, ["delta"] = chunk }, (JsonObject)partial.DeepClone());
                }
                yield return Event("thinking_end", new JsonObject { ["type"] = "thinking_end", ["contentIndex"] = index, ["content"] = PiJson.Str(block, "thinking") ?? "" }, (JsonObject)partial.DeepClone());
                continue;
            }
            if (type == "text")
            {
                var textBlock = new JsonObject { ["type"] = "text", ["text"] = "" };
                ((JsonArray)partial["content"]!).Add(textBlock);
                yield return Event("text_start", new JsonObject { ["type"] = "text_start", ["contentIndex"] = index }, (JsonObject)partial.DeepClone());
                foreach (var chunk in SplitByTokenSize(PiJson.Str(block, "text") ?? ""))
                {
                    await ScheduleChunkAsync(chunk, signal);
                    if (signal.IsCancellationRequested)
                    {
                        var aborted = CreateAbortedMessage(partial);
                        yield return Event("error", new JsonObject { ["type"] = "error", ["reason"] = "aborted" }, (JsonObject)aborted.DeepClone(), (JsonObject)aborted.DeepClone());
                        yield break;
                    }
                    textBlock["text"] = (PiJson.Str(textBlock, "text") ?? "") + chunk;
                    yield return Event("text_delta", new JsonObject { ["type"] = "text_delta", ["contentIndex"] = index, ["delta"] = chunk }, (JsonObject)partial.DeepClone());
                }
                yield return Event("text_end", new JsonObject { ["type"] = "text_end", ["contentIndex"] = index, ["content"] = PiJson.Str(block, "text") ?? "" }, (JsonObject)partial.DeepClone());
                continue;
            }
            var toolBlock = new JsonObject
            {
                ["type"] = "toolCall",
                ["id"] = PiJson.Str(block, "id") ?? "",
                ["name"] = PiJson.Str(block, "name") ?? "",
                ["arguments"] = new JsonObject(),
            };
            ((JsonArray)partial["content"]!).Add(toolBlock);
            yield return Event("toolcall_start", new JsonObject { ["type"] = "toolcall_start", ["contentIndex"] = index }, (JsonObject)partial.DeepClone());
            var rawArgs = PiJson.Stringify(block["arguments"] ?? new JsonObject());
            var raw = "";
            foreach (var chunk in SplitByTokenSize(rawArgs))
            {
                await ScheduleChunkAsync(chunk, signal);
                if (signal.IsCancellationRequested)
                {
                    var aborted = CreateAbortedMessage(partial);
                    yield return Event("error", new JsonObject { ["type"] = "error", ["reason"] = "aborted" }, (JsonObject)aborted.DeepClone(), (JsonObject)aborted.DeepClone());
                    yield break;
                }
                raw += chunk;
                toolBlock["arguments"] = TryParsePartialObject(raw);
                yield return Event("toolcall_delta", new JsonObject { ["type"] = "toolcall_delta", ["contentIndex"] = index, ["delta"] = chunk }, (JsonObject)partial.DeepClone());
            }
            toolBlock["arguments"] = block["arguments"]?.DeepClone() ?? new JsonObject();
            yield return Event("toolcall_end", new JsonObject { ["type"] = "toolcall_end", ["contentIndex"] = index, ["toolCall"] = block.DeepClone() }, (JsonObject)partial.DeepClone());
        }
        var stopReason = PiJson.Str(message, "stopReason");
        if (stopReason == "pending")
            throw new InvalidOperationException("Faux response ended without a stop reason");
        var finalMessage = (JsonObject)message.DeepClone();
        finalMessage["durationMs"] = 0;
        if (stopReason is "error" or "aborted")
        {
            yield return Event("error", new JsonObject { ["type"] = "error", ["reason"] = stopReason }, (JsonObject)finalMessage.DeepClone(), (JsonObject)finalMessage.DeepClone());
            yield break;
        }
        yield return Event("done", new JsonObject { ["type"] = "done", ["reason"] = stopReason }, (JsonObject)finalMessage.DeepClone(), (JsonObject)finalMessage.DeepClone());
    }

    private static JsonObject TryParsePartialObject(string raw)
    {
        try { return PiJson.Parse(raw) as JsonObject ?? new JsonObject(); } catch { }
        try
        {
            var attempt = raw.TrimEnd();
            if (attempt.StartsWith('{'))
            {
                var inString = false; var escape = false; var depth = 0;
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
                if (PiJson.Parse(attempt) as JsonObject is { } obj) return obj;
            }
        }
        catch { }
        return new JsonObject();
    }

    private async Task<(JsonObject Message, bool ManagedError)> ResolveResponseAsync(FauxResponseStep step, FauxContext context, FauxStreamOptions? options, ModelInfo model)
    {
        if (step.Factory is not null)
            return (Faux.CloneMessage(await step.Factory(context, options, State, model), _api, _provider, model.Id), false);
        return (Faux.CloneMessage((JsonObject)(step.Message ?? new JsonObject()).DeepClone(), _api, _provider, model.Id), false);
    }

    private async IAsyncEnumerable<ProviderEvent> EmitStreamSafeAsync(JsonObject message, FauxStreamOptions? options, ModelInfo model, [EnumeratorCancellation] CancellationToken token)
    {
        var enumerator = StreamWithDeltasAsync(message, options, token).GetAsyncEnumerator(token);
        try
        {
            while (true)
            {
                ProviderEvent? current = null;
                string? errorMessage = null;
                try
                {
                    if (!await enumerator.MoveNextAsync()) break;
                    current = enumerator.Current;
                }
                catch (Exception ex) { errorMessage = ex.Message; }
                if (errorMessage is not null)
                {
                    var err = CreateErrorMessage(errorMessage, model.Id);
                    yield return Event("error", new JsonObject { ["type"] = "error", ["reason"] = "error" }, (JsonObject)err.DeepClone(), (JsonObject)err.DeepClone());
                    yield break;
                }
                yield return current!;
            }
        }
        finally { await enumerator.DisposeAsync(); }
    }

    public async IAsyncEnumerable<ProviderEvent> StreamAsync(ModelInfo model, FauxContext context, FauxStreamOptions? options, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var outer = new List<ProviderEvent>();
        var step = _pendingResponses.Count > 0 ? _pendingResponses[0] : null;
        if (_pendingResponses.Count > 0) _pendingResponses.RemoveAt(0);
        State.CallCount++;
        await Task.Yield();
        if (options?.OnResponse is not null) await options.OnResponse(new JsonObject { ["status"] = 200, ["headers"] = new JsonObject() });
        var signal = options?.Signal ?? default;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(signal, ct);
        var token = linked.Token;
        if (step is null)
        {
            var message = WithUsageEstimate(CreateErrorMessage("No more faux responses queued", model.Id), context, options);
            yield return Event("error", new JsonObject { ["type"] = "error", ["reason"] = "error" }, (JsonObject)message.DeepClone(), (JsonObject)message.DeepClone());
            yield break;
        }
        if (options?.Deferred == true)
        {
            var handle = new FauxDeferredHandle
            {
                Provider = model.Provider,
                ModelId = model.Id,
                Api = model.Api,
                Id = Faux.RandomId("deferred"),
                PollAfterMs = _options.Deferred?.PollAfterMs,
            };
            _deferred[handle.Id] = (handle, step, context, options, model, Math.Max(0, _options.Deferred?.PendingFetches ?? 0), false, null);
            var deferredMessage = CreateDeferredMessage(model, handle);
            await foreach (var ev in EmitStreamSafeAsync(deferredMessage, options, model, token)) yield return ev;
            yield break;
        }
        JsonObject? resolved = null;
        string? resolveError = null;
        try
        {
            resolved = WithUsageEstimate((await ResolveResponseAsync(step, context, options, model)).Message, context, options);
        }
        catch (Exception ex) { resolveError = ex.Message; }
        if (resolveError is not null)
        {
            var message = CreateErrorMessage(resolveError, model.Id);
            yield return Event("error", new JsonObject { ["type"] = "error", ["reason"] = "error" }, (JsonObject)message.DeepClone(), (JsonObject)message.DeepClone());
            yield break;
        }
        await foreach (var ev in EmitStreamSafeAsync(resolved!, options, model, token)) yield return ev;
    }

    public async Task<JsonObject> CompleteAsync(ModelInfo model, FauxContext context, FauxStreamOptions? options = null)
    {
        JsonObject? final = null;
        try
        {
            await foreach (var ev in StreamAsync(model, context, options)) final = ev.Final ?? ev.Partial;
        }
        catch (Exception ex)
        {
            final = CreateErrorMessage(ex.Message, model.Id);
        }
        return final ?? CreateErrorMessage("Faux response ended without a stop reason", model.Id);
    }

    public async IAsyncEnumerable<ProviderEvent> FetchDeferredAsync(ModelInfo model, FauxDeferredHandle handle, FauxFetchOptions? options = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        State.DeferredFetchCount++;
        await Task.Yield();
        if (options?.OnResponse is not null) await options.OnResponse(new JsonObject { ["status"] = 200, ["headers"] = new JsonObject() });
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(options?.Signal ?? default, ct);
        var token = linked.Token;
        if (!_deferred.TryGetValue(handle.Id, out var entry) ||
            entry.Handle.Provider != handle.Provider || entry.Handle.ModelId != handle.ModelId || entry.Handle.Api != handle.Api)
        {
            var err = CreateErrorMessage($"Unknown faux deferred response: {handle.Id}", model.Id);
            yield return Event("error", new JsonObject { ["type"] = "error", ["reason"] = "error" }, (JsonObject)err.DeepClone(), (JsonObject)err.DeepClone());
            yield break;
        }
        if (entry.Cancelled)
        {
            var err = CreateErrorMessage($"Faux deferred response was cancelled: {handle.Id}", model.Id);
            yield return Event("error", new JsonObject { ["type"] = "error", ["reason"] = "error" }, (JsonObject)err.DeepClone(), (JsonObject)err.DeepClone());
            yield break;
        }
        if (entry.PendingFetches > 0)
        {
            entry.PendingFetches--;
            _deferred[handle.Id] = entry;
            var pending = CreateDeferredMessage(model, entry.Handle);
            await foreach (var ev in EmitStreamSafeAsync(pending, new FauxStreamOptions { Signal = token }, model, token)) yield return ev;
            yield break;
        }
        if (entry.Final is null)
        {
            var submissionOptions = new FauxStreamOptions
            {
                SessionId = entry.Options?.SessionId,
                CacheRetention = entry.Options?.CacheRetention,
            };
            try
            {
                entry.Final = WithUsageEstimate((await ResolveResponseAsync(entry.Step, entry.Context, submissionOptions, entry.Model)).Message, entry.Context, submissionOptions);
            }
            catch (Exception ex)
            {
                entry.Final = CreateErrorMessage(ex.Message, entry.Model.Id);
            }
            _deferred[handle.Id] = entry;
        }
        await foreach (var ev in EmitStreamSafeAsync(entry.Final, new FauxStreamOptions { Signal = token }, model, token)) yield return ev;
    }

    public async Task CancelDeferredAsync(ModelInfo model, FauxDeferredHandle handle, FauxStreamOptions? options = null)
    {
        State.CancelledDeferred.Add(handle.ToJson());
        if (_deferred.TryGetValue(handle.Id, out var entry))
        {
            entry.Cancelled = true;
            _deferred[handle.Id] = entry;
        }
        if (options?.OnResponse is not null)
            await options.OnResponse(new JsonObject { ["status"] = 200, ["headers"] = new JsonObject() });
    }
}
