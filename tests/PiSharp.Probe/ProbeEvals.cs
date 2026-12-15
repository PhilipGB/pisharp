using System.Text.Json.Nodes;
using PiSharp.Core.Evals;
using PiSharp.Core.Json;

static class ProbeEvals
{

    private static List<EvalObservation> Obs(JsonArray? arr)
    {
        var list = new List<EvalObservation>();
        foreach (var n in arr ?? new JsonArray())
        {
            if (n is not JsonObject o) continue;
            list.Add(new EvalObservation
            {
                EvalSet = PiJson.Str(o, "evalSet") ?? "", CaseId = PiJson.Str(o, "caseId") ?? "",
                Variant = PiJson.Str(o, "variant") ?? "", Model = PiJson.Str(o, "model") ?? "",
                RunNumber = (int)(PiJson.Long(o, "runNumber") ?? 0),
                InputTokens = PiJson.Double(o, "inputTokens"), OutputTokens = PiJson.Double(o, "outputTokens"),
                CacheReadTokens = PiJson.Double(o, "cacheReadTokens"), CacheWriteTokens = PiJson.Double(o, "cacheWriteTokens"),
                TotalTokens = PiJson.Double(o, "totalTokens"), ToolCalls = PiJson.Double(o, "toolCalls"),
                TotalMs = PiJson.Double(o, "totalMs"), EstimatedCostUsd = PiJson.Double(o, "estimatedCostUsd"),
                Outcome = PiJson.Str(o, "outcome") ?? "errored", Score = PiJson.Double(o, "score"),
            });
        }
        return list;
    }

    private static JsonNode RunTry(Func<JsonNode?> fn)
    {
        try { return new JsonObject { ["ok"] = true, ["value"] = fn() }; }
        catch (Exception ex) { return new JsonObject { ["ok"] = false, ["error"] = ex.Message }; }
    }

    public static JsonNode Run(JsonObject input)
    {
        var cases = new JsonArray();
        foreach (var c in (input["cases"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var name = PiJson.Str(c, "name") ?? "";
            var kind = PiJson.Str(c, "kind");
            JsonNode result;
            if (kind == "parseCases")
            {
                result = RunTry(() =>
                {
                    var parsed = EvalsContracts.ParseDiscoveredCases(c["value"]);
                    return new JsonArray(parsed.Select(p => (JsonNode?)new JsonObject { ["file"] = p.File, ["fullName"] = p.FullName, ["evalSet"] = p.EvalSet, ["caseId"] = p.CaseId }).ToArray());
                });
            }
            else if (kind == "createPlan")
            {
                result = RunTry(() =>
                {
                    var parsed = EvalsContracts.ParseDiscoveredCases(c["cases"]);
                    var model = PiJson.Str(c, "model") ?? "";
                    var runs = (int)(c["runs"]?.GetValue<long>() ?? 0);
                    var tasks = EvalsContracts.CreateTaskPlan(parsed, model, runs);
                    return new JsonArray(tasks.Select(t => (JsonNode?)new JsonObject
                    {
                        ["file"] = t.File, ["fullName"] = t.FullName, ["evalSet"] = t.EvalSet, ["caseId"] = t.CaseId,
                        ["variant"] = t.Variant, ["model"] = t.Model, ["runNumber"] = t.RunNumber,
                    }).ToArray());
                });
            }
            else if (kind == "summarize")
            {
                result = RunTry(() => EvalsContracts.SummarizeEvalObservations(PiJson.Str(c, "protocolDigest") ?? "", Obs(c["expectedRuns"] as JsonArray), Obs(c["observations"] as JsonArray)));
            }
            else if (kind == "formatReport")
            {
                result = RunTry(() => JsonValue.Create(EvalsContracts.FormatReport((JsonObject)c["report"]!.DeepClone())));
            }
            else if (kind == "errored")
            {
                result = RunTry(() =>
                {
                    var t = c["task"] as JsonObject ?? new JsonObject();
                    var obs = new EvalObservation { EvalSet = PiJson.Str(t, "evalSet") ?? "", CaseId = PiJson.Str(t, "caseId") ?? "", Variant = PiJson.Str(t, "variant") ?? "", Model = PiJson.Str(t, "model") ?? "", RunNumber = (int)(PiJson.Long(t, "runNumber") ?? 0), Outcome = "errored" };
                    return new JsonObject { ["evalSet"] = obs.EvalSet, ["caseId"] = obs.CaseId, ["variant"] = obs.Variant, ["model"] = obs.Model, ["runNumber"] = obs.RunNumber, ["outcome"] = "errored" };
                });
            }
            else if (kind == "modelSelection")
            {
                result = RunTry(() =>
                {
                    var explicitModel = c["explicit"] as JsonObject;
                    var env = c["env"] as JsonObject;
                    var selection = EvalsContracts.ResolveModelSelection(
                        explicitModel is null ? null : PiJson.Str(explicitModel, "provider"),
                        explicitModel is null ? null : PiJson.Str(explicitModel, "id"),
                        env is null ? null : PiJson.Str(env, "PI_PROVIDER"),
                        env is null ? null : PiJson.Str(env, "PI_MODEL"));
                    var slash = selection.IndexOf('/');
                    return new JsonObject { ["provider"] = selection[..slash], ["id"] = selection[(slash + 1)..] };
                });
            }
            else if (kind == "docVariant")
            {
                result = RunTry(() => JsonValue.Create(EvalsContracts.ResolveDocumentationVariant(c["value"] is null ? null : PiJson.Str(c, "value"))));
            }
            else if (kind == "excludeDocs")
            {
                result = RunTry(() => JsonValue.Create(EvalsContracts.ExcludePiDocumentation(PiJson.Str(c, "prompt") ?? "")));
            }
            else if (kind == "docTools")
            {
                result = RunTry(() => new JsonArray(new[] { "read", "write", "edit", "grep", "find", "ls" }.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()));
            }
            else result = new JsonObject { ["ok"] = false, ["error"] = "unknown kind" };
            var merged = (JsonObject)result.DeepClone();
            merged["name"] = name;
            cases.Add(merged);
        }
        return new JsonObject { ["cases"] = cases };
    }
}
