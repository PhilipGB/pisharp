using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Tools;

static class ProbeToolSearch
{
    private static JsonArray StringArray(JsonNode? node)
    {
        var arr = new JsonArray();
        if (node is JsonArray list)
            foreach (var item in list)
                if (item is JsonValue v && v.TryGetValue<string>(out var text))
                    arr.Add(JsonValue.Create(text));
        return arr;
    }

    private static ToolSearchNamespace ParseNamespace(JsonObject ns) => new()
    {
        Name = PiJson.Str(ns, "name") ?? "",
        Description = PiJson.Str(ns, "description"),
        Instructions = PiJson.Str(ns, "instructions"),
        Aliases = PiJson.Arr(ns, "aliases")?.OfType<JsonValue>()
            .Where(v => v.TryGetValue<string>(out _))
            .Select(v => v.GetValue<string>()).ToList(),
        Pending = PiJson.Bool(ns, "pending") == true,
    };

    public static JsonNode Run(JsonObject input)
    {
        var results = new JsonArray();
        foreach (var caseNode in PiJson.Arr(input, "cases") ?? new JsonArray())
        {
            var c = caseNode as JsonObject ?? new JsonObject();
            var name = PiJson.Str(c, "name") ?? "";
            var op = PiJson.Str(c, "op") ?? "";
            var output = new JsonObject { ["name"] = name };
            switch (op)
            {
                case "tokenize":
                    output["tokens"] = new JsonArray(ToolSearchRanking.Tokenize(PiJson.Str(c, "text") ?? "")
                        .Select(t => (JsonNode?)JsonValue.Create(t)).ToArray());
                    break;
                case "rank":
                {
                    var docs = new List<ToolSearchDocument>();
                    foreach (var d in (PiJson.Arr(c, "documents") ?? new JsonArray()).OfType<JsonObject>())
                        docs.Add(new ToolSearchDocument(
                            PiJson.Str(d, "name") ?? "",
                            PiJson.Str(d, "text") ?? "",
                            d.ContainsKey("namespaceText") ? PiJson.Str(d, "namespaceText") : null));
                    var limit = (int)(PiJson.Long(c, "limit") ?? ToolSearchConstants.DefaultLimit);
                    output["names"] = new JsonArray(ToolSearchRanking.RankDocuments(PiJson.Str(c, "query") ?? "", docs, limit)
                        .Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
                    break;
                }
                case "tool_search_text":
                {
                    var description = c.ContainsKey("description") ? PiJson.Str(c, "description") : null;
                    var schema = c.TryGetPropertyValue("inputSchema", out var schemaNode) ? schemaNode?.DeepClone() : null;
                    output["text"] = ToolSearchRanking.ToolSearchText(description, schema);
                    break;
                }
                case "search_catalog":
                {
                    var catalogObj = PiJson.Obj(c, "catalog") ?? new JsonObject();
                    var catalog = new ToolSearchCatalog();
                    foreach (var t in (PiJson.Arr(catalogObj, "tools") ?? new JsonArray()).OfType<JsonObject>())
                        catalog.Tools.Add(new ToolSearchCatalogTool
                        {
                            Name = PiJson.Str(t, "name") ?? "",
                            Description = PiJson.Str(t, "description"),
                            InputSchema = t.TryGetPropertyValue("inputSchema", out var schema) ? schema?.DeepClone() : null,
                            OutputSchema = t.TryGetPropertyValue("outputSchema", out var outSchema) ? outSchema?.DeepClone() : null,
                            Namespace = PiJson.Str(t, "namespace"),
                        });
                    foreach (var ns in (PiJson.Arr(catalogObj, "namespaces") ?? new JsonArray()).OfType<JsonObject>())
                        catalog.Namespaces.Add(ParseNamespace(ns));
                    List<ToolSearchNamespace>? within = null;
                    if (PiJson.Arr(c, "within") is { } withinNames)
                    {
                        within = new List<ToolSearchNamespace>();
                        foreach (var item in withinNames)
                        {
                            var wanted = item is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                            if (wanted is null) continue;
                            var match = catalog.Namespaces.FirstOrDefault(ns => ns.Name == wanted);
                            if (match is not null) within.Add(match);
                        }
                    }
                    var limit = (int)(PiJson.Long(c, "limit") ?? ToolSearchConstants.DefaultLimit);
                    var found = ToolSearchRanking.SearchCatalog(catalog, PiJson.Str(c, "query") ?? "", limit, within);
                    output["names"] = new JsonArray(found.Select(t => (JsonNode?)JsonValue.Create(t.Name)).ToArray());
                    break;
                }
                case "execute":
                {
                    var withTools = PiJson.Bool(c, "withTools") != false;
                    var activeInput = (PiJson.Arr(c, "active") ?? new JsonArray()).OfType<JsonValue>()
                        .Where(v => v.TryGetValue<string>(out _)).Select(v => v.GetValue<string>()).ToList();
                    InMemoryToolSearchEnvironment? env = null;
                    ToolSearchTool tool;
                    if (withTools)
                    {
                        var tools = new List<ToolSearchToolInfo>();
                        foreach (var t in (PiJson.Arr(c, "tools") ?? new JsonArray()).OfType<JsonObject>())
                        {
                            var ns = PiJson.Obj(t, "namespace") is { } nsObj ? ParseNamespace(nsObj) : null;
                            tools.Add(new ToolSearchToolInfo
                            {
                                Name = PiJson.Str(t, "name") ?? "",
                                Description = PiJson.Str(t, "description") ?? "",
                                Parameters = PiJson.Obj(t, "parameters") is { } parameters ? (JsonObject)parameters.DeepClone() : new JsonObject(),
                                OutputSchema = t.TryGetPropertyValue("outputSchema", out var outSchema) ? outSchema?.DeepClone() : null,
                                Exposure = PiJson.Str(t, "exposure") ?? "direct",
                                Namespace = ns,
                            });
                        }
                        env = new InMemoryToolSearchEnvironment(tools, activeInput);
                        tool = new ToolSearchTool(env);
                    }
                    else
                    {
                        tool = new ToolSearchTool();
                    }
                    var args = PiJson.Obj(c, "args") is { } argsObj ? (JsonObject)argsObj.DeepClone() : new JsonObject();
                    JsonObject? result = null;
                    string? error = null;
                    try
                    {
                        var toolResult = tool.ExecuteAsync("call-1", args, new ToolContext(), null, CancellationToken.None)
                            .GetAwaiter().GetResult();
                        result = toolResult.ToJson(includeStructured: false);
                    }
                    catch (Exception ex)
                    {
                        error = ex.Message;
                    }
                    output["result"] = result;
                    output["error"] = error;
                    var active = env is not null ? env.GetActiveTools() : activeInput;
                    output["active"] = new JsonArray(active.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
                    break;
                }
                case "metadata":
                {
                    var tool = new ToolSearchTool();
                    output["metadata"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["label"] = tool.Label,
                        ["description"] = ToolSearchConstants.Description,
                        ["promptSnippet"] = tool.PromptSnippet,
                        ["parameters"] = tool.Declaration["parameters"]?.DeepClone(),
                        ["exposure"] = tool.Exposure,
                        ["defaultActive"] = tool.DefaultActive,
                        ["reachesTools"] = tool.ReachesTools,
                    };
                    break;
                }
                default:
                    throw new InvalidOperationException($"unknown op: {op}");
            }
            results.Add(output);
        }
        return new JsonObject { ["cases"] = results };
    }
}
