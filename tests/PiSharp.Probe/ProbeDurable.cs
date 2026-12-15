using System.Text.Json.Nodes;
using PiSharp.Core.Durable;
using PiSharp.Core.Json;

static class ProbeDurable
{
    private static JsonObject Ok(JsonNode? value) => new() { ["ok"] = true, ["value"] = value };
    private static JsonObject Err(Exception ex) =>
        new() { ["ok"] = false, ["error"] = (ex is StorageRequestError ? "StorageRequestError" : "Error") + ": " + ex.Message };

    public static JsonNode Run(JsonObject input)
    {
        var storage = new DurableMemoryStorage();
        var results = new JsonArray();
        foreach (var op in (input["ops"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var name = PiJson.Str(op, "name") ?? "";
            var kind = PiJson.Str(op, "op");
            JsonObject res;
            try
            {
                switch (kind)
                {
                    case "mintId": res = Ok(JsonValue.Create(storage.MintId())); break;
                    case "commit":
                    {
                        var received = new JsonArray();
                        var result = storage.CommitAsync((JsonArray)op["batches"]!.DeepClone(), (i, s) => received.Add(new JsonObject { ["index"] = i, ["seq"] = s })).GetAwaiter().GetResult();
                        var value = new JsonObject { ["kind"] = PiJson.Str(result, "kind"), ["stored"] = PiJson.Long(result, "stored"), ["received"] = received };
                        if (result.ContainsKey("refused")) value["refused"] = result["refused"]?.DeepClone();
                        res = Ok(value);
                        break;
                    }
                    case "conversation": res = Ok(storage.Conversation((int)(op["id"]?.GetValue<long>() ?? 0))); break;
                    case "scanConversations": res = Ok(storage.ScanConversations((JsonObject)(op["query"]?.DeepClone() ?? new JsonObject()), (int)(op["limit"]?.GetValue<long>() ?? 0), op["cursor"] as JsonObject)); break;
                    case "entry":
                    {
                        int id = (int)(op["id"]?.GetValue<long>() ?? 0);
                        var cid = op.ContainsKey("conversationId") ? (int?)op["conversationId"]!.GetValue<int>() : null;
                        res = Ok(storage.Entry(cid, id));
                        break;
                    }
                    case "scanEntries": res = Ok(storage.ScanEntries((JsonObject)op["query"]!.DeepClone(), (int)(op["limit"]?.GetValue<long>() ?? 0), op["cursor"] as JsonObject)); break;
                    case "latestHeadMarker":
                    {
                        int? at = op.ContainsKey("atOrBeforeEntryId") && op["atOrBeforeEntryId"] is not null ? (int?)op["atOrBeforeEntryId"]!.GetValue<int>() : null;
                        res = Ok(storage.FindLatestHeadMarker((int)(op["conversationId"]?.GetValue<long>() ?? 0), at));
                        break;
                    }
                    case "task": res = Ok(storage.GetTask((int)(op["id"]?.GetValue<long>() ?? 0))); break;
                    case "scanTasks": res = Ok(storage.ScanTasks((JsonObject)(op["query"]?.DeepClone() ?? new JsonObject()), (int)(op["limit"]?.GetValue<long>() ?? 0), op["cursor"] as JsonObject)); break;
                    case "submission": res = Ok(storage.Submission((int)(op["id"]?.GetValue<long>() ?? 0))); break;
                    case "scanSubmissions": res = Ok(storage.ScanSubmissions((JsonObject)(op["query"]?.DeepClone() ?? new JsonObject()), (int)(op["limit"]?.GetValue<long>() ?? 0), op["cursor"] as JsonObject)); break;
                    case "submissionByRequest": res = Ok(storage.SubmissionByRequest((int)(op["conversationId"]?.GetValue<long>() ?? 0), PiJson.Str(op, "requestId") ?? "")); break;
                    case "findDocument": res = Ok(storage.FindDocument((JsonObject)op["address"]!.DeepClone(), op["at"]?.DeepClone() ?? JsonValue.Create("current"))); break;
                    case "document": res = Ok(storage.Document((int)(op["id"]?.GetValue<long>() ?? 0), op["at"]?.DeepClone() ?? JsonValue.Create("current"))); break;
                    case "scanDocuments": res = Ok(storage.ScanDocuments((JsonObject)op["query"]!.DeepClone(), (int)(op["limit"]?.GetValue<long>() ?? 0), op["cursor"] as JsonObject)); break;
                    case "close": storage.Close(); res = Ok(null); break;
                    default: res = new JsonObject { ["ok"] = false, ["error"] = "unknown op" }; break;
                }
            }
            catch (Exception ex) { res = Err(ex); }
            res["name"] = name;
            results.Add(res);
        }
        return new JsonObject { ["results"] = results };
    }
}
