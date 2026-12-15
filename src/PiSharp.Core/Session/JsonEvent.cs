using System.Text.Json.Nodes;
using PiSharp.Core.Json;

namespace PiSharp.Core.Session;

public static class JsonEvent
{
    public static JsonObject ToJson(JsonObject ev)
    {
        if (PiJson.Str(ev, "type") != "message_update") return (JsonObject)ev.DeepClone();
        var message = PiJson.Obj(ev, "message");
        var usage = message?["usage"]?.DeepClone() ?? new JsonObject();
        var ame = PiJson.Obj(ev, "assistantMessageEvent") is { } a ? (JsonObject)a.DeepClone() : new JsonObject();
        var partial = PiJson.Obj(ame, "partial");
        if (PiJson.Str(ame, "type") == "toolcall_start" && partial is not null)
        {
            var idx = (int)(PiJson.Long(ame, "contentIndex") ?? 0);
            if (partial["content"] is JsonArray content && idx >= 0 && idx < content.Count && content[idx] is JsonObject tc)
            {
                ame["id"] = tc["id"]?.DeepClone();
                ame["toolName"] = tc["name"]?.DeepClone();
            }
        }
        ame.Remove("partial");
        return new JsonObject
        {
            ["type"] = "message_update",
            ["usage"] = usage,
            ["assistantMessageEvent"] = ame,
        };
    }
}
