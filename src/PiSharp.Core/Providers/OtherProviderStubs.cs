using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;

namespace PiSharp.Core.Providers;

public sealed class OpenAiResponsesClient : ILlmClient
{
    public async IAsyncEnumerable<ProviderEvent> StreamAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        var output = Transcript.CreateAssistantMessage(model, "error");
        output["errorMessage"] = "OpenAI Responses API is not implemented yet";
        yield return new ProviderEvent { Type = "error", EventData = new JsonObject { ["type"] = "error", ["reason"] = "error" }, Partial = (JsonObject)output.DeepClone(), Final = output };
    }
}
