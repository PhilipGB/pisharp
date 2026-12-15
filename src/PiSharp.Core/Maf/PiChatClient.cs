using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using PiSharp.Core.Json;
using PiSharp.Core.Session;
using PiSession = PiSharp.Core.Session.AgentSession;

namespace PiSharp.Core.Maf;

/// <summary>
/// MAF <see cref="IChatClient"/> bridge over a Pi <see cref="AgentSession"/>. Pi's session
/// JSONL, wire transforms and events remain authoritative; this adapter lets MAF callers invoke
/// the Pi runtime through the standard chat-client abstraction.
/// </summary>
public sealed class PiChatClient : IChatClient
{
    private readonly PiSession _session;

    public PiChatClient(PiSession session)
    {
        _session = session;
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var text = PiAgent.ExtractUserText(messages);
        await _session.PromptAsync(text);
        var last = _session.LastAssistantMessage;
        var assistantText = last?["content"] is System.Text.Json.Nodes.JsonArray arr
            ? string.Concat(arr.OfType<System.Text.Json.Nodes.JsonObject>()
                .Where(b => PiJson.Str(b, "type") == "text")
                .Select(b => PiJson.Str(b, "text") ?? ""))
            : "";
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, assistantText))
        {
            RawRepresentation = last?.DeepClone(),
        };
        if (last is not null && PiJson.Str(last, "responseId") is { } rid) response.ResponseId = rid;
        if (last is not null && PiJson.Obj(last, "usage") is { } usage)
        {
            response.Usage = new UsageDetails
            {
                InputTokenCount = PiJson.Long(usage, "input") ?? 0,
                OutputTokenCount = PiJson.Long(usage, "output") ?? 0,
                TotalTokenCount = PiJson.Long(usage, "totalTokens") ?? 0,
            };
        }
        return response;
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var text = PiAgent.ExtractUserText(messages);
        var channel = System.Threading.Channels.Channel.CreateUnbounded<string>();
        var sub = _session.Subscribe(ev =>
        {
            if (PiJson.Str(ev, "type") != "message_update") return;
            if (PiJson.Obj(ev, "assistantMessageEvent") is not { } ame) return;
            if (PiJson.Str(ame, "type") == "text_delta" && PiJson.Str(ame, "delta") is { Length: > 0 } delta)
                channel.Writer.TryWrite(delta);
        });
        var run = Task.Run(async () =>
        {
            try { await _session.PromptAsync(text); }
            finally { sub(); channel.Writer.TryComplete(); }
        }, CancellationToken.None);
        await foreach (var delta in channel.Reader.ReadAllAsync(cancellationToken))
            yield return new ChatResponseUpdate(ChatRole.Assistant, delta);
        await run;
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceType == typeof(PiSession) || serviceType == typeof(PiSharp.Core.Session.AgentSession)) return _session;
        if (serviceType == typeof(IChatClient)) return this;
        return null;
    }

    public void Dispose()
    {
    }
}
