using System.Text.Json.Nodes;
using PiSharp.Core.Json;

namespace PiSharp.Core.Session;

public partial class AgentSessionHelpers
{
    public static JsonObject? LastAssistantMessage(IReadOnlyList<JsonObject> messages)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
            if (PiJson.Str(messages[i], "role") == "assistant") return messages[i];
        return null;
    }
}
