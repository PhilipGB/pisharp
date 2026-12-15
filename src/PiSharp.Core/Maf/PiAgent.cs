using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using PiSharp.Core.Json;
using PiSharp.Core.Session;
using MafAgentSession = Microsoft.Agents.AI.AgentSession;
using PiSession = PiSharp.Core.Session.AgentSession;

namespace PiSharp.Core.Maf;

/// <summary>
/// MAF <see cref="AIAgent"/> adapter over Pi's AgentSession. Pi's session/event contract stays
/// authoritative; MAF callers get RunAsync/RunStreamingAsync, sessions and serialization.
/// </summary>
public sealed class PiMafSession : MafAgentSession
{
}

public sealed class PiAgent : AIAgent
{
    private const string SessionIdKey = "pi.sessionId";
    private readonly PiSession _session;

    public PiAgent(PiSession session)
    {
        _session = session;
    }

    public PiSession Session => _session;

    protected override string IdCore => "pi";
    public override string? Name => "Pi";
    public override string? Description => "Pi coding agent (MAF adapter)";

    protected override ValueTask<MafAgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken)
    {
        var session = new PiMafSession();
        session.StateBag.SetValue(SessionIdKey, _session.SessionManager.SessionId);
        return ValueTask.FromResult<MafAgentSession>(session);
    }

    protected override ValueTask<JsonElement> SerializeSessionCoreAsync(MafAgentSession session, JsonSerializerOptions? jsonSerializerOptions, CancellationToken cancellationToken)
    {
        var state = new JsonObject
        {
            ["sessionId"] = _session.SessionManager.SessionId,
            ["sessionFile"] = _session.SessionManager.SessionFile,
        };
        return ValueTask.FromResult(JsonSerializer.SerializeToElement(state, jsonSerializerOptions));
    }

    protected override ValueTask<MafAgentSession> DeserializeSessionCoreAsync(JsonElement serializedState, JsonSerializerOptions? jsonSerializerOptions, CancellationToken cancellationToken)
    {
        var session = new PiMafSession();
        if (serializedState.ValueKind == JsonValueKind.Object && serializedState.TryGetProperty("sessionId", out var id) && id.ValueKind == JsonValueKind.String)
            session.StateBag.SetValue(SessionIdKey, id.GetString());
        return ValueTask.FromResult<MafAgentSession>(session);
    }

    public static string ExtractUserText(IEnumerable<ChatMessage> messages)
    {
        var list = messages.ToList();
        var lastUser = list.LastOrDefault(m => m.Role == ChatRole.User) ?? list.LastOrDefault();
        if (lastUser is null) return "";
        var sb = new StringBuilder();
        foreach (var content in lastUser.Contents)
        {
            if (content is TextContent text) sb.Append(text.Text);
        }
        if (sb.Length > 0) return sb.ToString();
        return lastUser.Text ?? "";
    }

    protected override async Task<AgentResponse> RunCoreAsync(IEnumerable<ChatMessage> messages, MafAgentSession? session, AgentRunOptions? options, CancellationToken cancellationToken)
    {
        var text = ExtractUserText(messages);
        await _session.PromptAsync(text);
        var last = _session.LastAssistantMessage;
        var assistantText = last?["content"] is JsonArray arr
            ? string.Concat(arr.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""))
            : "";
        var response = new AgentResponse(new ChatMessage(ChatRole.Assistant, assistantText))
        {
            AgentId = Id,
            RawRepresentation = last?.DeepClone(),
        };
        if (last is not null && PiJson.Str(last, "responseId") is { } rid) response.ResponseId = rid;
        return response;
    }

    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(IEnumerable<ChatMessage> messages, MafAgentSession? session, AgentRunOptions? options, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var text = ExtractUserText(messages);
        var channel = Channel.CreateUnbounded<string>();
        var sub = _session.Subscribe(ev =>
        {
            if (PiJson.Str(ev, "type") != "message_update") return;
            if (PiJson.Obj(ev, "assistantMessageEvent") is not { } ame) return;
            var type = PiJson.Str(ame, "type");
            if (type == "text_delta" && PiJson.Str(ame, "delta") is { Length: > 0 } delta)
                channel.Writer.TryWrite(delta);
        });
        var run = Task.Run(async () =>
        {
            try { await _session.PromptAsync(text); }
            finally { sub(); channel.Writer.TryComplete(); }
        }, CancellationToken.None);
        await foreach (var delta in channel.Reader.ReadAllAsync(cancellationToken))
        {
            yield return new AgentResponseUpdate(ChatRole.Assistant, delta) { AgentId = Id };
        }
        await run;
    }
}
