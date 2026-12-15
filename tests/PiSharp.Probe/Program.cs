using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;
using PiSharp.Core.Paths;
using PiSharp.Core.Platform;
using PiSharp.Core.Providers;
using PiSharp.Core.Session;
using PiSharp.Core.Telemetry;
using PiSharp.Core.Terminal;
using PiSharp.Core.Themes;
using PiSharp.Core.Tools;

static void WriteOutput(string path, JsonNode? node)
{
    var dir = Path.GetDirectoryName(Path.GetFullPath(path));
    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    File.WriteAllText(path, PiJson.Stringify(node, indented: true), new UTF8Encoding(false));
}

static JsonObject JsonAttrs(JsonObject? attrs) => attrs is null ? new JsonObject() : (JsonObject)attrs.DeepClone();
static JsonObject? CarrierJson(IReadOnlyDictionary<string, string>? carrier)
{
    if (carrier is null) return null;
    var o = new JsonObject();
    foreach (var (k, v) in carrier) o[k] = v;
    return o;
}
static JsonObject StatusJson(TelemetryStatus status)
{
    var o = new JsonObject { ["status"] = status.Status };
    if (status.Error is not null)
        o["error"] = new JsonObject { ["name"] = status.Error.Name, ["message"] = status.Error.Message };
    return o;
}
static JsonObject StoredSpanJson(StoredSpan s) => new()
{
    ["id"] = s.Id, ["traceId"] = s.TraceId, ["parentId"] = s.ParentId, ["name"] = s.Name,
    ["startedMs"] = s.StartedMs, ["endedMs"] = s.EndedMs, ["attributes"] = JsonAttrs(s.Attributes),
    ["events"] = new JsonArray(s.Events.Select(e => (JsonNode?)new JsonObject { ["name"] = e.Name, ["timeMs"] = e.TimeMs, ["attributes"] = JsonAttrs(e.Attributes) }).ToArray()),
    ["links"] = new JsonArray(s.Links.Select(l => (JsonNode?)new JsonObject { ["traceId"] = l.TraceId, ["spanId"] = l.SpanId, ["attributes"] = JsonAttrs(l.Attributes) }).ToArray()),
    ["status"] = StatusJson(s.Status),
};
static JsonObject StoredTraceJson(StoredTrace t) => new()
{
    ["traceId"] = t.TraceId,
    ["spans"] = new JsonArray(t.Spans.Select(sp => (JsonNode?)StoredSpanJson(sp)).ToArray()),
};
static JsonObject RecordedSpanJson(RecordedTelemetrySpan s) => new()
{
    ["id"] = s.Id, ["parentId"] = s.ParentId, ["context"] = CarrierJson(s.Context), ["parentContext"] = CarrierJson(s.ParentContext),
    ["links"] = new JsonArray(s.Links.Select(l => (JsonNode?)new JsonObject { ["context"] = CarrierJson(l.Context), ["attributes"] = JsonAttrs(l.Attributes) }).ToArray()),
    ["name"] = s.Name, ["attributes"] = JsonAttrs(s.Attributes),
    ["events"] = new JsonArray(s.Events.Select(e => (JsonNode?)new JsonObject { ["name"] = e.Name, ["attributes"] = JsonAttrs(e.Attributes) }).ToArray()),
    ["status"] = StatusJson(s.Status), ["settled"] = s.Settled, ["endSequence"] = s.EndSequence,
};
static JsonObject MeasurementJson(RecordedTelemetryMeasurement m)
{
    var o = new JsonObject { ["kind"] = m.Kind, ["name"] = m.Name, ["value"] = m.Value, ["attributes"] = JsonAttrs(m.Attributes), ["context"] = CarrierJson(m.Context) };
    if (m.Description is not null) o["description"] = m.Description;
    if (m.Unit is not null) o["unit"] = m.Unit;
    if (m.Boundaries is not null) o["boundaries"] = new JsonArray(m.Boundaries.Select(b => (JsonNode?)JsonValue.Create(b)).ToArray());
    return o;
}
static JsonArray SerializeFauxEvents(IEnumerable<ProviderEvent> events, bool includeStartPartial = true, bool includeStartOnly = false)
{
    var list = new JsonArray();
    foreach (var ev in events)
    {
        JsonObject o;
        if (ev.Type == "start")
            o = new JsonObject { ["type"] = "start", ["partial"] = includeStartPartial ? ev.Partial.DeepClone() : null };
        else if (ev.Type == "done")
            o = new JsonObject { ["type"] = "done", ["reason"] = PiJson.Str(ev.EventData, "reason"), ["message"] = ev.Final?.DeepClone() };
        else if (ev.Type == "error")
            o = new JsonObject { ["type"] = "error", ["reason"] = PiJson.Str(ev.EventData, "reason"), ["error"] = ev.Final?.DeepClone() };
        else o = (JsonObject)ev.EventData.DeepClone();
        list.Add(o);
    }
    return list;
}
static async Task<List<ProviderEvent>> CollectFauxEvents(IAsyncEnumerable<ProviderEvent> stream)
{
    var events = new List<ProviderEvent>();
    await foreach (var ev in stream) events.Add(ev);
    return events;
}
const long FauxFutureTs = 4102444800000L;
static JsonObject FauxMsg(string text) => Faux.AssistantMessage(text, timestamp: FauxFutureTs);
if (args.Length < 3)
{
    Console.Error.WriteLine("usage: PiSharp.Probe <probe> <input.json> <output.json>");
    return 2;
}
var probe = args[0];
var inputPath = args[1];
var outputPath = args[2];
var input = PiJson.Parse(File.ReadAllText(inputPath)) as JsonObject ?? new JsonObject();
var agentDir = PiPaths.GetAgentDir();
JsonNode? result = null;
try
{
    switch (probe)
    {
        case "keybindings":
        {
            var op = PiJson.Str(input, "op") ?? "load";
            if (op == "platform-defaults")
            {
                var cases = new JsonArray();
                foreach (var item in (PiJson.Arr(input, "cases") ?? new JsonArray()).OfType<JsonObject>())
                {
                    var platform = PiJson.Str(item, "platform");
                    var env = PiJson.Obj(item, "env");
                    Func<string, string?>? getEnv = env is null ? null : name =>
                        env[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                    var defs = PiSharp.Core.Config.Keybindings.Definitions(platform, getEnv);
                    var selected = new JsonObject();
                    foreach (var key in (PiJson.Arr(item, "keys") ?? new JsonArray()).OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>())
                    {
                        selected[key] = defs.TryGetValue(key, out var def)
                            ? new JsonArray(def.DefaultKeys.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray())
                            : null;
                    }
                    cases.Add(selected);
                }
                result = new JsonObject { ["cases"] = cases };
            }
            else if (op == "windows-check")
            {
                var cases = new JsonArray();
                foreach (var item in (PiJson.Arr(input, "cases") ?? new JsonArray()).OfType<JsonObject>())
                {
                    var platform = PiJson.Str(item, "platform");
                    var env = PiJson.Obj(item, "env");
                    Func<string, string?>? getEnv = env is null ? null : name =>
                        env[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                    cases.Add(PiSharp.Core.Config.Keybindings.UseWindowsKeybindings(platform, getEnv));
                }
                result = new JsonObject { ["results"] = cases };
            }
            else
            {
                var results = new JsonArray();
                foreach (var c in (PiJson.Arr(input, "cases") ?? new JsonArray()).OfType<JsonObject>())
                {
                    var path = Path.Combine(agentDir, "keybindings.json");
                    Directory.CreateDirectory(agentDir);
                    if (c.ContainsKey("content") && c["content"] is not null)
                        File.WriteAllText(path, c["content"]!.GetValue<string>(), new UTF8Encoding(false));
                    var manager = KeybindingsManager.Create(agentDir);
                    var keys = new JsonObject();
                    foreach (var keyName in (PiJson.Arr(c, "getKeys") ?? new JsonArray()).OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>())
                        keys[keyName] = new JsonArray(manager.GetKeys(keyName).Select(k => (JsonNode?)JsonValue.Create(k)).ToArray());
                    results.Add(new JsonObject
                    {
                        ["name"] = PiJson.Str(c, "name") ?? "",
                        ["loadError"] = manager.GetLoadError(),
                        ["userBindings"] = Keybindings.ConfigToJson(manager.GetUserBindings()),
                        ["keys"] = keys,
                        ["resolved"] = Keybindings.ConfigToJson(manager.GetResolvedBindings()),
                    });
                }
                result = new JsonObject { ["cases"] = results };
            }
            break;
        }
        case "session-export-jsonl":
        {
            var cwd = Environment.CurrentDirectory;
            var file = PiJson.Str(input, "file") ?? "session.jsonl";
            var sessionFile = PiPaths.ResolvePath(file, cwd);
            var manager = SessionManager.Open(sessionFile);
            var output = PiJson.Str(input, "output");
            var trailing = PiJson.Bool(input, "trailing") == true;
            Func<string?, string, IEnumerable<JsonObject>>? createTrailing = null;
            if (trailing)
            {
                createTrailing = (parentId, timestamp) =>
                [
                    new JsonObject
                    {
                        ["type"] = "custom",
                        ["customType"] = "pi.share",
                        ["id"] = "abcd1234",
                        ["parentId"] = parentId,
                        ["timestamp"] = timestamp,
                        ["data"] = new JsonObject { ["note"] = "trailing" },
                    },
                ];
            }
            var exported = SessionExportJsonl.ExportSessionToJsonl(manager, output, cwd, createTrailing);
            var text = File.ReadAllText(exported);
            var records = new JsonArray();
            foreach (var line in text.Split('\n'))
            {
                if (line.Length == 0) continue;
                records.Add(PiJson.Parse(line));
            }
            var relativePath = Path.GetRelativePath(cwd, exported).Replace('\\', '/');
            result = new JsonObject { ["path"] = relativePath, ["records"] = records, ["endsWithNewline"] = text.EndsWith('\n') };
            break;
        }
        case "telemetry":
        {
            var ctx = new InMemoryTelemetryContext();
            TelemetrySpan? rootSpan = null;
            TelemetrySpan? childSpan = null;
            var ctx2 = new InMemoryTelemetryContext();
            TelemetrySpan? otherSpan = null;
            await ctx2.StartSpanAsync(new SpanOptions { Name = "other", Attributes = new JsonObject { ["remote"] = true } }, span => { otherSpan = span; return Task.FromResult(0); });
            var otherContext = otherSpan!;
            await ctx.StartSpanAsync(new SpanOptions
            {
                Name = "root",
                Attributes = new JsonObject { ["env"] = "test", ["number"] = 42, ["tags"] = new JsonArray("a", "b") },
                Links = [new SpanLink { Context = otherContext, Attributes = new JsonObject { ["kind"] = "external" } }],
            }, async span =>
            {
                rootSpan = span;
                span.AddEvent("start", new JsonObject { ["phase"] = 1 });
                span.SetAttributes(new JsonObject { ["extra"] = "merged" });
                await span.StartSpanAsync(new SpanOptions { Name = "child", Attributes = new JsonObject { ["n"] = 2 } }, child =>
                {
                    childSpan = child;
                    child.AddLink(new SpanLink { Context = otherContext, Attributes = new JsonObject { ["from"] = "child" } });
                    child.AddEvent("child_event", new JsonObject { ["ok"] = true });
                    return Task.FromResult(7);
                });
                return 1;
            });
            await ctx.StartSpanAsync<int>(new SpanOptions { Name = "explicit-error" }, span =>
            {
                span.SetStatus(TelemetryStatus.ErrorStatus("Custom", "explicit", true));
                throw new Exception("ignored");
            }).ContinueWith(_ => { });
            await ctx.StartSpanAsync<int>(new SpanOptions { Name = "throws" }, _ => throw new Exception("boom")).ContinueWith(_ => { });
            // Root link to other context uses captured other span? Link context must be a span object; otherContext is TelemetrySpan.
            // Settled child span cannot record.
            var lateResult = await childSpan!.StartSpanAsync(new SpanOptions { Name = "late" }, _ => Task.FromResult(99));
            // Extracted parent and malformed carrier.
            var carrier = ctx.Inject(rootSpan!)!;
            var extracted = ctx.Extract(carrier);
            await extracted.StartSpanAsync(new SpanOptions { Name = "extracted-child" }, _ => Task.FromResult(0));
            await ctx.Extract(new TelemetryCarrier { ["pi-memory-scope"] = "x" }).StartSpanAsync(new SpanOptions { Name = "fallback-child" }, _ => Task.FromResult(0));
            var unknownInject = ctx.Inject(otherContext) is not null;
            var malformedInject = ctx.Inject(new NoopTelemetryContextProbe()) is not null;
            // Metrics.
            ctx.Counter("requests", new InstrumentOptions { Description = "Request count", Unit = "1" }).Add(2, new SpanAttributes(new JsonObject { ["route"] = "/a" }));
            ctx.Counter("requests", new InstrumentOptions { Description = "Request count", Unit = "1" }).Add(1, new SpanAttributes(new JsonObject { ["route"] = "/b" }));
            ctx.UpDownCounter("inflight").Add(-1);
            ctx.Histogram("latency", new HistogramOptions { Description = "Latency", Unit = "ms", Boundaries = [1, 5, 10] }).Record(3, new SpanAttributes(new JsonObject { ["route"] = "/a" }), childSpan!);
            var metrics = ctx.GetMetrics();
            var requestMetrics = await ctx.FindMetrics(new MetricQuery { Name = "requests" });
            var requestA = await ctx.FindMetrics(new MetricQuery { Name = "requests", Attributes = new JsonObject { ["route"] = "/a" } });
            var interval = requestMetrics.Count > 0 ? requestMetrics[0].IntervalMs : 0;
            var boundedIn = await ctx.FindMetrics(new MetricQuery { Name = "requests", StartMin = interval, StartMax = interval });
            var boundedOut = await ctx.FindMetrics(new MetricQuery { Name = "requests", StartMin = interval + 10000 });
            // Traces and queries.
            var traceId = carrier["pi-memory-trace"];
            var trace = await ctx.GetTrace(traceId);
            var byName = await ctx.FindTraces(new TraceQuery { Name = "root" });
            var byAttr = await ctx.FindTraces(new TraceQuery { Attributes = new JsonObject { ["env"] = "test" } });
            var errors = await ctx.FindTraces(new TraceQuery { Errors = true });
            var page1 = await ctx.FindTraces(new TraceQuery { Limit = 1 });
            var page2 = page1.Cursor is null ? (new List<StoredTrace>(), (string?)null) : await ctx.FindTraces(new TraceQuery { Limit = 1, Cursor = page1.Cursor });
            // Typed APIs.
            var typedCtx = new InMemoryTelemetryContext();
            var schema = new JsonObject
            {
                ["version"] = 1,
                ["metrics"] = new JsonObject
                {
                    ["typed_counter"] = new JsonObject { ["description"] = "Typed", ["unit"] = "ms", ["kind"] = "counter", ["attributes"] = new JsonObject() },
                    ["typed_hist"] = new JsonObject { ["description"] = "Hist", ["unit"] = "ms", ["kind"] = "histogram", ["boundaries"] = new JsonArray(1, 5), ["attributes"] = new JsonObject() },
                },
                ["spans"] = new JsonObject(),
            };
            var typedMetrics = TelemetryHelpers.CreateTypedMetrics(typedCtx, [schema]);
            typedMetrics.Counter("typed_counter").Add(4, new SpanAttributes(new JsonObject { ["x"] = true }));
            typedMetrics.Histogram("typed_hist").Record(2, null, typedCtx);
            var typedStarter = TelemetryHelpers.CreateTypedSpanStarter(typedCtx, [schema]);
            await typedStarter.StartSpanAsync<int>("outer", new JsonObject { ["a"] = 1 }, async (outer, startChild) =>
            {
                await startChild.StartSpanAsync<int>("inner", new JsonObject { ["b"] = 2 }, (_, _) => Task.FromResult(1));
                return 0;
            });
            // No-op.
            var noopValue = await NoopTelemetry.Context.StartSpanAsync(new SpanOptions { Name = "noop" }, async span =>
            {
                span.AddEvent("x", new JsonObject { ["y"] = 1 });
                span.SetStatus(TelemetryStatus.ErrorStatus());
                await span.StartSpanAsync(new SpanOptions { Name = "noop-child" }, _ => Task.FromResult(1));
                return 123;
            });
            var noopInject = NoopTelemetry.Propagation.Inject(NoopTelemetry.Context) is null;
            var noopExtractIsRoot = ReferenceEquals(NoopTelemetry.Propagation.Extract(new TelemetryCarrier { ["a"] = "b" }), NoopTelemetry.Context);
            // Synthetic renderTrace.
            var synthetic = new List<StoredSpan>
            {
                new() { Id = "s1", TraceId = "t1", ParentId = null, Name = "root\nname", StartedMs = 1000.123, EndedMs = 1001.5, Attributes = new JsonObject { ["k"] = "v", ["bad\u0001key"] = new JsonArray(1, 2) }, Events = new List<StoredSpanEvent> { new() { Name = "ev\tent", TimeMs = 0.25, Attributes = new JsonObject { ["ok"] = true } } }, Links = new List<StoredSpanLink> { new() { TraceId = "t\u0000x", SpanId = "s9", Attributes = new JsonObject { ["l"] = 1 } } }, Status = TelemetryStatus.Ok() },
                new() { Id = "s2", TraceId = "t1", ParentId = "s1", Name = "child", StartedMs = 1000.2, EndedMs = 1000.7, Attributes = new JsonObject(), Events = new List<StoredSpanEvent>(), Links = new List<StoredSpanLink>(), Status = TelemetryStatus.ErrorStatus("Err", "bad\nmsg", true) },
                new() { Id = "s3", TraceId = "t2", ParentId = "missing", Name = "orphan", StartedMs = 1000.3, EndedMs = 1000.4, Attributes = new JsonObject(), Events = new List<StoredSpanEvent>(), Links = new List<StoredSpanLink>(), Status = TelemetryStatus.ErrorStatus() },
            };
            result = new JsonObject
            {
                ["spans"] = new JsonArray(ctx.GetSpans().Select(sp => (JsonNode?)RecordedSpanJson(sp)).ToArray()),
                ["metrics"] = new JsonArray(metrics.Select(m => (JsonNode?)MeasurementJson(m)).ToArray()),
                ["typedMetrics"] = new JsonArray(typedCtx.GetMetrics().Select(m => (JsonNode?)MeasurementJson(m)).ToArray()),
                ["typedSpans"] = new JsonArray(typedCtx.GetSpans().Select(sp => (JsonNode?)RecordedSpanJson(sp)).ToArray()),
                ["trace"] = trace is null ? null : StoredTraceJson(trace),
                ["byName"] = new JsonObject { ["count"] = byName.Traces.Count, ["names"] = new JsonArray(byName.Traces.Select(t => (JsonNode?)t.Spans[0].Name).ToArray()) },
                ["byAttr"] = new JsonObject { ["count"] = byAttr.Traces.Count },
                ["errors"] = new JsonObject { ["count"] = errors.Traces.Count, ["names"] = new JsonArray(errors.Traces.SelectMany(t => t.Spans).Where(sp => sp.Status.Status == "error").Select(sp => (JsonNode?)sp.Name).ToArray()) },
                ["page1"] = new JsonObject { ["hasCursor"] = page1.Cursor is not null, ["names"] = new JsonArray(page1.Traces.Select(t => (JsonNode?)t.Spans[0].Name).ToArray()) },
                ["page2"] = new JsonObject { ["hasCursor"] = page2.Item2 is not null, ["names"] = new JsonArray(page2.Item1.Select(t => (JsonNode?)t.Spans[0].Name).ToArray()) },
                ["findMetrics"] = new JsonObject
                {
                    ["requests"] = new JsonArray(requestMetrics.Select(m => (JsonNode?)new JsonObject { ["name"] = m.Name, ["kind"] = m.Kind, ["unit"] = m.Unit, ["attributes"] = JsonAttrs(m.Attributes), ["count"] = m.Count, ["sum"] = m.Sum, ["min"] = m.Min, ["max"] = m.Max }).ToArray()),
                    ["requestACount"] = requestA.Count,
                    ["boundedIn"] = boundedIn.Count,
                    ["boundedOut"] = boundedOut.Count,
                },
                ["inject"] = new JsonObject { ["own"] = ctx.Inject(rootSpan!) is not null, ["other"] = unknownInject, ["foreignUnknown"] = ctx.Inject(otherContext) is not null, ["noopCtx"] = malformedInject },
                ["carrier"] = CarrierJson(carrier),
                ["lateResult"] = lateResult,
                ["noop"] = new JsonObject { ["value"] = noopValue, ["inject"] = noopInject, ["extractIsRoot"] = noopExtractIsRoot },
                ["render"] = TelemetryHelpers.RenderTrace(synthetic),
            };
            break;
        }
        case "faux":
        {
            var results = new JsonObject();
            // 1. basic registration, usage and helpers
            var basic = new FauxProvider(new FauxProviderOptions { Api = "faux-basic" });
            basic.SetResponses([FauxResponseStep.FromMessage(FauxMsg("hello world"))]);
            var basicModel = basic.GetModel();
            var basicContext = new FauxContext { Messages = [new JsonObject { ["role"] = "user", ["content"] = "hi there", ["timestamp"] = 1 }] };
            var basicResp = await basic.CompleteAsync(basicModel, basicContext);
            results["basic"] = new JsonObject
            {
                ["message"] = basicResp.DeepClone(),
                ["callCount"] = basic.State.CallCount,
                ["model"] = new JsonObject { ["id"] = basicModel.Id, ["name"] = basicModel.Name, ["reasoning"] = basicModel.Reasoning, ["input"] = new JsonArray(basicModel.Input.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()), ["contextWindow"] = basicModel.ContextWindow, ["maxTokens"] = basicModel.MaxTokens, ["baseUrl"] = basicModel.BaseUrl },
            };
            // helpers blocks
            var basic2 = new FauxProvider(new FauxProviderOptions { Api = "faux-helpers" });
            basic2.SetResponses([FauxResponseStep.FromMessage(Faux.AssistantMessage(new JsonArray(Faux.Thinking("think"), Faux.ToolCall("echo", new JsonObject { ["text"] = "hi" }, "tool-1"), Faux.Text("done")), "toolUse", timestamp: FauxFutureTs))]);
            var helperResp = await basic2.CompleteAsync(basic2.GetModel(), basicContext);
            results["helpers"] = helperResp.DeepClone();
            // models
            var multi = new FauxProvider(new FauxProviderOptions
            {
                Api = "faux-multi",
                Models = [new FauxModelDefinition { Id = "faux-fast", Name = "Faux Fast", Reasoning = false }, new FauxModelDefinition { Id = "faux-thinker", Name = "Faux Thinker", Reasoning = true }],
            });
            multi.SetResponses([
                FauxResponseStep.FromFactory((ctx, options, state, model) => Task.FromResult(Faux.AssistantMessage($"{model.Id}:{model.Reasoning.ToString().ToLowerInvariant()}"))),
                FauxResponseStep.FromFactory((ctx, options, state, model) => Task.FromResult(Faux.AssistantMessage($"{model.Id}:{model.Reasoning.ToString().ToLowerInvariant()}"))),
            ]);
            var fast = await multi.CompleteAsync(multi.GetModel("faux-fast")!, basicContext);
            var thinker = await multi.CompleteAsync(multi.GetModel("faux-thinker")!, basicContext);
            results["models"] = new JsonObject
            {
                ["ids"] = new JsonArray(multi.Models.Select(m => (JsonNode?)JsonValue.Create(m.Id)).ToArray()),
                ["first"] = multi.GetModel().Id,
                ["fastReasoning"] = multi.GetModel("faux-fast")!.Reasoning,
                ["thinkerReasoning"] = multi.GetModel("faux-thinker")!.Reasoning,
                ["fast"] = fast["content"]?.DeepClone(),
                ["thinker"] = thinker["content"]?.DeepClone(),
                ["unknownNull"] = multi.GetModel("nope") is null,
            };
            // rewrite api/provider/model
            var rewritten = new FauxProvider(new FauxProviderOptions { Api = "custom-api", Provider = "custom-provider", Models = [new FauxModelDefinition { Id = "custom-model" }] });
            rewritten.SetResponses([FauxResponseStep.FromMessage(FauxMsg("hello"))]);
            var rewriteResp = await rewritten.CompleteAsync(rewritten.GetModel(), basicContext);
            results["rewrite"] = new JsonObject { ["api"] = rewriteResp["api"]?.DeepClone(), ["provider"] = rewriteResp["provider"]?.DeepClone(), ["model"] = rewriteResp["model"]?.DeepClone() };
            // queue order and exhaustion, replace/append
            var queue = new FauxProvider(new FauxProviderOptions { Api = "faux-queue" });
            queue.SetResponses([FauxResponseStep.FromMessage(FauxMsg("first")), FauxResponseStep.FromMessage(FauxMsg("second"))]);
            var q1 = await queue.CompleteAsync(queue.GetModel(), basicContext);
            var q2 = await queue.CompleteAsync(queue.GetModel(), basicContext);
            var q3 = await queue.CompleteAsync(queue.GetModel(), basicContext);
            results["queue"] = new JsonObject
            {
                ["first"] = (JsonArray)q1["content"]!.DeepClone(),
                ["second"] = (JsonArray)q2["content"]!.DeepClone(),
                ["exhaustedStop"] = q3["stopReason"]?.DeepClone(),
                ["exhaustedError"] = q3["errorMessage"]?.DeepClone(),
                ["pending"] = queue.PendingResponseCount,
                ["calls"] = queue.State.CallCount,
            };
            var queue2 = new FauxProvider(new FauxProviderOptions { Api = "faux-queue2" });
            queue2.SetResponses([FauxResponseStep.FromMessage(FauxMsg("first"))]);
            var qa = await queue2.CompleteAsync(queue2.GetModel(), basicContext);
            queue2.SetResponses([FauxResponseStep.FromMessage(FauxMsg("second"))]);
            var pendingAfterSet = queue2.PendingResponseCount;
            var qb = await queue2.CompleteAsync(queue2.GetModel(), basicContext);
            queue2.AppendResponses([FauxResponseStep.FromMessage(FauxMsg("third")), FauxResponseStep.FromMessage(FauxMsg("fourth"))]);
            var pendingAfterAppend = queue2.PendingResponseCount;
            var qc = await queue2.CompleteAsync(queue2.GetModel(), basicContext);
            var qd = await queue2.CompleteAsync(queue2.GetModel(), basicContext);
            results["replaceAppend"] = new JsonObject
            {
                ["a"] = (JsonArray)qa["content"]!.DeepClone(),
                ["pendingAfterSet"] = pendingAfterSet,
                ["b"] = (JsonArray)qb["content"]!.DeepClone(),
                ["pendingAfterAppend"] = pendingAfterAppend,
                ["c"] = (JsonArray)qc["content"]!.DeepClone(),
                ["d"] = (JsonArray)qd["content"]!.DeepClone(),
                ["pendingFinal"] = queue2.PendingResponseCount,
            };
            // async factory and throwing factory
            var factory = new FauxProvider(new FauxProviderOptions { Api = "faux-factory" });
            factory.SetResponses([FauxResponseStep.FromFactory((ctx, options, state, model) => Task.FromResult(Faux.AssistantMessage($"{ctx.Messages.Count}:{state.CallCount}")))]);
            var factoryResp = await factory.CompleteAsync(factory.GetModel(), basicContext);
            results["factory"] = factoryResp["content"]?.DeepClone();
            var throwing = new FauxProvider(new FauxProviderOptions { Api = "faux-throw" });
            throwing.SetResponses([FauxResponseStep.FromFactory((ctx, options, state, model) => Task.FromException<JsonObject>(new Exception("boom")))]);
            var throwEvents = await CollectFauxEvents(throwing.StreamAsync(throwing.GetModel(), basicContext, null));
            results["factoryThrow"] = SerializeFauxEvents(throwEvents);
            // pending stop reason
            var pendingP = new FauxProvider(new FauxProviderOptions { Api = "faux-pending" });
            pendingP.SetResponses([FauxResponseStep.FromMessage(Faux.AssistantMessage("partial", "pending", timestamp: FauxFutureTs))]);
            var pendingEvents = await CollectFauxEvents(pendingP.StreamAsync(pendingP.GetModel(), basicContext, null));
            results["pendingStop"] = SerializeFauxEvents(pendingEvents);
            // usage estimation (system prompt, tools, image, prior assistant, tool result)
            var usageP = new FauxProvider(new FauxProviderOptions { Api = "faux-usage" });
            usageP.SetResponses([FauxResponseStep.FromMessage(FauxMsg("done"))]);
            var toolDef = new JsonObject { ["name"] = "echo", ["description"] = "Echo back text", ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["text"] = new JsonObject { ["type"] = "string" } } } };
            var usageCtx = new FauxContext
            {
                SystemPrompt = "sys",
                Tools = new JsonArray(toolDef.DeepClone()),
                Messages =
                [
                    new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "hello" }, new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = "abcd" }), ["timestamp"] = 1 },
                    Faux.AssistantMessage("prior"),
                    new JsonObject { ["role"] = "toolResult", ["toolCallId"] = "tool-1", ["toolName"] = "echo", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "tool out" }), ["isError"] = false, ["timestamp"] = 2 },
                ],
            };
            var usageResp = await usageP.CompleteAsync(usageP.GetModel(), usageCtx);
            results["usageEstimate"] = usageResp["usage"]?.DeepClone();
            // cache per session
            var cacheP = new FauxProvider(new FauxProviderOptions { Api = "faux-cache" });
            cacheP.SetResponses([FauxResponseStep.FromMessage(FauxMsg("first")), FauxResponseStep.FromMessage(FauxMsg("second")), FauxResponseStep.FromMessage(FauxMsg("third"))]);
            var cacheCtx = new FauxContext { SystemPrompt = "Be concise.", Messages = [new JsonObject { ["role"] = "user", ["content"] = "hello", ["timestamp"] = 1 }] };
            var c1 = await cacheP.CompleteAsync(cacheP.GetModel(), cacheCtx, new FauxStreamOptions { SessionId = "session-1", CacheRetention = "short" });
            cacheCtx.Messages.Add((JsonObject)c1.DeepClone());
            cacheCtx.Messages.Add(new JsonObject { ["role"] = "user", ["content"] = "follow up", ["timestamp"] = 2 });
            var c2 = await cacheP.CompleteAsync(cacheP.GetModel(), cacheCtx, new FauxStreamOptions { SessionId = "session-1", CacheRetention = "short" });
            results["cache"] = new JsonObject { ["first"] = c1["usage"]?.DeepClone(), ["second"] = c2["usage"]?.DeepClone() };
            // cache prefix differences / none
            var cacheP2 = new FauxProvider(new FauxProviderOptions { Api = "faux-cache2" });
            cacheP2.SetResponses([FauxResponseStep.FromMessage(FauxMsg("a")), FauxResponseStep.FromMessage(FauxMsg("b")), FauxResponseStep.FromMessage(FauxMsg("c")), FauxResponseStep.FromMessage(FauxMsg("d"))]);
            JsonObject User(string content) => new() { ["role"] = "user", ["content"] = content, ["timestamp"] = 1 };
            var opt = new FauxStreamOptions { SessionId = "session-1", CacheRetention = "short" };
            var p1 = await cacheP2.CompleteAsync(cacheP2.GetModel(), new FauxContext { Messages = [User("hello world")] }, opt);
            var p2 = await cacheP2.CompleteAsync(cacheP2.GetModel(), new FauxContext { Messages = [User("hello world"), User("next")] }, opt);
            var p3 = await cacheP2.CompleteAsync(cacheP2.GetModel(), new FauxContext { Messages = [User("hello wide"), User("next")] }, opt);
            var none1 = await cacheP2.CompleteAsync(cacheP2.GetModel(), new FauxContext { Messages = [User("hello world")] }, new FauxStreamOptions { SessionId = "s2", CacheRetention = "none" });
            results["cachePrefix"] = new JsonObject { ["p1"] = p1["usage"]?.DeepClone(), ["p2"] = p2["usage"]?.DeepClone(), ["p3"] = p3["usage"]?.DeepClone(), ["none"] = none1["usage"]?.DeepClone() };
            // fixed-size event order
            var orderP = new FauxProvider(new FauxProviderOptions { Api = "faux-order", TokenSize = new FauxTokenSize { Min = 1, Max = 1 } });
            orderP.SetResponses([FauxResponseStep.FromMessage(Faux.AssistantMessage(new JsonArray(Faux.Thinking("go"), Faux.Text("ok"), Faux.ToolCall("echo", new JsonObject(), "tool-1")), "toolUse", timestamp: FauxFutureTs))]);
            var orderEvents = await CollectFauxEvents(orderP.StreamAsync(orderP.GetModel(), basicContext, null));
            results["eventOrder"] = SerializeFauxEvents(orderEvents);
            // explicit error and aborted messages
            var errP = new FauxProvider(new FauxProviderOptions { Api = "faux-err", TokenSize = new FauxTokenSize { Min = 2, Max = 2 } });
            errP.SetResponses([FauxResponseStep.FromMessage(Faux.AssistantMessage("partial", "error", errorMessage: "upstream failed", timestamp: FauxFutureTs))]);
            results["explicitError"] = SerializeFauxEvents(await CollectFauxEvents(errP.StreamAsync(errP.GetModel(), basicContext, null)));
            var abortP = new FauxProvider(new FauxProviderOptions { Api = "faux-abortmsg", TokenSize = new FauxTokenSize { Min = 2, Max = 2 } });
            abortP.SetResponses([FauxResponseStep.FromMessage(Faux.AssistantMessage("partial", "aborted", errorMessage: "Request was aborted", timestamp: FauxFutureTs))]);
            results["explicitAborted"] = SerializeFauxEvents(await CollectFauxEvents(abortP.StreamAsync(abortP.GetModel(), basicContext, null)));
            // abort before first chunk
            var abortBefore = new FauxProvider(new FauxProviderOptions { Api = "faux-abort-before", TokensPerSecond = 50, TokenSize = new FauxTokenSize { Min = 3, Max = 3 } });
            abortBefore.SetResponses([FauxResponseStep.FromMessage(FauxMsg("abcdefghijklmnopqrstuvwxyz"))]);
            using var ctsBefore = new CancellationTokenSource(); ctsBefore.Cancel();
            results["abortBefore"] = SerializeFauxEvents(await CollectFauxEvents(abortBefore.StreamAsync(abortBefore.GetModel(), basicContext, new FauxStreamOptions { Signal = ctsBefore.Token })));
            // abort mid-text
            var abortMid = new FauxProvider(new FauxProviderOptions { Api = "faux-abort-mid", TokensPerSecond = 100, TokenSize = new FauxTokenSize { Min = 3, Max = 3 } });
            abortMid.SetResponses([FauxResponseStep.FromMessage(FauxMsg("abcdefghijklmnopqrstuvwxyz"))]);
            using var ctsMid = new CancellationTokenSource();
            var midEvents = new List<ProviderEvent>();
            await foreach (var ev in abortMid.StreamAsync(abortMid.GetModel(), basicContext, new FauxStreamOptions { Signal = ctsMid.Token }))
            {
                midEvents.Add(ev);
                if (ev.Type == "text_delta") ctsMid.Cancel();
            }
            results["abortMid"] = SerializeFauxEvents(midEvents);
            // deferred submit/poll/fetch
            var deferredP = new FauxProvider(new FauxProviderOptions { Api = "faux-deferred", Deferred = new FauxDeferredOptions { PendingFetches = 1, PollAfterMs = 25 } });
            deferredP.SetResponses([FauxResponseStep.FromMessage(FauxMsg("ready"))]);
            var dModel = deferredP.GetModel();
            var submissionEvents = await CollectFauxEvents(deferredP.StreamAsync(dModel, basicContext, new FauxStreamOptions { Deferred = true }));
            var dEvents = SerializeFauxEvents(submissionEvents);
            var submission = submissionEvents.Last().Final!;
            var handle = FauxDeferredHandle.FromJson(PiJson.Obj(submission, "deferred")!);
            var pendingList = await CollectFauxEvents(deferredP.FetchDeferredAsync(dModel, handle));
            var pendingMsg = pendingList.Last().Final!;
            var readyList = await CollectFauxEvents(deferredP.FetchDeferredAsync(dModel, handle));
            var readyMsg = readyList.Last().Final!;
            results["deferred"] = new JsonObject
            {
                ["eventTypes"] = new JsonArray(submissionEvents.Select(e => (JsonNode?)JsonValue.Create(e.Type)).ToArray()),
                ["submit"] = submission.DeepClone(),
                ["pending"] = pendingMsg.DeepClone(),
                ["ready"] = readyMsg.DeepClone(),
                ["state"] = new JsonObject { ["callCount"] = deferredP.State.CallCount, ["deferredFetchCount"] = deferredP.State.DeferredFetchCount },
            };
            var cancelledP = new FauxProvider(new FauxProviderOptions { Api = "faux-deferred2" });
            cancelledP.SetResponses([
                FauxResponseStep.FromFactory((ctx, options, state, model) => Task.FromException<JsonObject>(new Exception("deferred failed"))),
                FauxResponseStep.FromMessage(FauxMsg("cancelled")),
            ]);
            var cModel = cancelledP.GetModel();
            var failedSubmissionEvents = await CollectFauxEvents(cancelledP.StreamAsync(cModel, basicContext, new FauxStreamOptions { Deferred = true }));
            var failedHandle = FauxDeferredHandle.FromJson(PiJson.Obj(failedSubmissionEvents.Last().Final!, "deferred")!);
            var failedList = await CollectFauxEvents(cancelledP.FetchDeferredAsync(cModel, failedHandle));
            var cancelledSubmissionEvents = await CollectFauxEvents(cancelledP.StreamAsync(cModel, basicContext, new FauxStreamOptions { Deferred = true }));
            var cancelledHandle = FauxDeferredHandle.FromJson(PiJson.Obj(cancelledSubmissionEvents.Last().Final!, "deferred")!);
            await cancelledP.CancelDeferredAsync(cModel, cancelledHandle);
            var cancelledList = await CollectFauxEvents(cancelledP.FetchDeferredAsync(cModel, cancelledHandle));
            results["deferredFailures"] = new JsonObject
            {
                ["failed"] = failedList.Last().Final?.DeepClone(),
                ["cancelled"] = cancelledList.Last().Final?.DeepClone(),
                ["cancelledState"] = new JsonArray(cancelledP.State.CancelledDeferred.Select(h => (JsonNode?)h.DeepClone()).ToArray()),
            };
            result = results;
            break;
        }
        case "agent-tool-runner":
        {
            var hookCalls = new JsonArray();
            var executed = new JsonArray();
            var updates = new JsonArray();
            var echoSchema = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["value"] = new JsonObject { ["type"] = "string" } },
                ["required"] = new JsonArray("value"),
                ["additionalProperties"] = false,
            };
            JsonObject MakeDecl(string name, string desc, JsonObject? schema = null) => new()
            {
                ["name"] = name,
                ["description"] = desc,
                ["parameters"] = schema ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            };
            var echo = new ProbeScriptedTool
            {
                Name = "echo",
                Declaration = MakeDecl("echo", "Echo tool", echoSchema),
                Execute = async (id, args, ctx, onUpdate, ct) =>
                {
                    var valueNode = args["value"]?.DeepClone();
                    var valueText = valueNode is JsonValue vv && vv.TryGetValue<string>(out var s) ? s : PiJson.Stringify(valueNode);
                    executed.Add(valueText);
                    if (onUpdate is not null)
                    {
                        await onUpdate(new JsonObject
                        {
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "partial" }),
                            ["details"] = new JsonObject(),
                        });
                    }
                    return new ToolResult
                    {
                        Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = valueNode?.DeepClone() }),
                        Details = new JsonObject(),
                        StructuredContent = new JsonObject { ["value"] = valueNode?.DeepClone() },
                    };
                },
            };
            var failing = new ProbeScriptedTool
            {
                Name = "failing",
                Declaration = MakeDecl("failing", "Returns an error result"),
                Execute = (id, args, ctx, onUpdate, ct) =>
                {
                    executed.Add("failing");
                    return Task.FromResult(new ToolResult
                    {
                        Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "bad" }),
                        Details = new JsonObject { ["partial"] = true },
                        IsError = true,
                    });
                },
            };
            var throwing = new ProbeScriptedTool
            {
                Name = "throwing",
                Declaration = MakeDecl("throwing", "Throws"),
                Execute = (id, args, ctx, onUpdate, ct) =>
                {
                    executed.Add("throwing");
                    throw new InvalidOperationException("boom");
                },
            };
            var terminating = new ProbeScriptedTool
            {
                Name = "terminating",
                Declaration = MakeDecl("terminating", "Terminates"),
                Execute = (id, args, ctx, onUpdate, ct) =>
                {
                    executed.Add("terminating");
                    return Task.FromResult(new ToolResult
                    {
                        Content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "done" }),
                        Details = new JsonObject(),
                        Terminate = true,
                    });
                },
            };
            var tools = new List<ITool> { echo, failing, throwing, terminating };
            var assistantMessage = new JsonObject
            {
                ["role"] = "assistant", ["content"] = new JsonArray(), ["api"] = "openai-responses",
                ["provider"] = "openai", ["model"] = "mock",
                ["usage"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["totalTokens"] = 0,
                    ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0 } },
                ["stopReason"] = "stop", ["timestamp"] = 1,
            };
            var runContext = new JsonObject { ["messages"] = new JsonArray(), ["tools"] = new JsonArray() };
            Task<JsonObject?> Before(JsonObject ctx)
            {
                var toolCall = PiJson.Obj(ctx, "toolCall")!;
                var id = PiJson.Str(toolCall, "id") ?? "";
                hookCalls.Add($"before {id}");
                var args = PiJson.Obj(ctx, "args") ?? new JsonObject();
                var value = PiJson.Str(args, "value");
                if (value == "blocked") return Task.FromResult<JsonObject?>(new JsonObject { ["block"] = true, ["reason"] = "nope" });
                if (value == "blocked-default") return Task.FromResult<JsonObject?>(new JsonObject { ["block"] = true });
                if (value == "blocked-terminate") return Task.FromResult<JsonObject?>(new JsonObject { ["block"] = true, ["reason"] = "stop", ["terminate"] = true });
                if (value == "mutate") args["value"] = 123;
                if (value == "throw-before") throw new InvalidOperationException("before boom");
                return Task.FromResult<JsonObject?>(null);
            }
            Task<JsonObject?> After(JsonObject ctx)
            {
                var toolCall = PiJson.Obj(ctx, "toolCall")!;
                var id = PiJson.Str(toolCall, "id") ?? "";
                hookCalls.Add($"after {id}:{(PiJson.Bool(ctx, "isError") == true ? "true" : "false")}");
                if (id == "redact") return Task.FromResult<JsonObject?>(new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "redacted" }) });
                if (id == "structured-replace") return Task.FromResult<JsonObject?>(new JsonObject { ["structuredContent"] = new JsonObject { ["value"] = "replaced" } });
                if (id == "both") return Task.FromResult<JsonObject?>(new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "redacted" }),
                    ["structuredContent"] = new JsonObject { ["value"] = "both" },
                });
                if (id == "details-note") return Task.FromResult<JsonObject?>(new JsonObject { ["details"] = new JsonObject { ["note"] = "kept" } });
                if (id == "throw-after") throw new InvalidOperationException("after boom");
                if (id == "terminate-after") return Task.FromResult<JsonObject?>(new JsonObject { ["terminate"] = true });
                if (id == "unfail") return Task.FromResult<JsonObject?>(new JsonObject { ["isError"] = false });
                return Task.FromResult<JsonObject?>(null);
            }
            JsonObject Call(string id, string name, JsonObject args, bool aborted = false)
            {
                var o = new JsonObject { ["type"] = "toolCall", ["id"] = id, ["name"] = name, ["arguments"] = args };
                if (aborted) o["aborted"] = true;
                return o;
            }
            var calls = new[]
            {
                Call("normal", "echo", new() { ["value"] = "a" }),
                Call("invalid", "echo", new() { ["value"] = new JsonObject { ["nested"] = true } }),
                Call("blocked", "echo", new() { ["value"] = "blocked" }),
                Call("missing", "missing", new()),
                Call("fail", "failing", new()),
                Call("throw", "throwing", new()),
                Call("blocked-default", "echo", new() { ["value"] = "blocked-default" }),
                Call("blocked-terminate", "echo", new() { ["value"] = "blocked-terminate" }),
                Call("mutate", "echo", new() { ["value"] = "mutate" }),
                Call("redact", "echo", new() { ["value"] = "x" }),
                Call("structured-replace", "echo", new() { ["value"] = "x" }),
                Call("both", "echo", new() { ["value"] = "x" }),
                Call("details-note", "echo", new() { ["value"] = "x" }),
                Call("throw-before", "echo", new() { ["value"] = "throw-before" }),
                Call("terminate-after", "echo", new() { ["value"] = "x" }),
                Call("unfail", "failing", new()),
                Call("throw-after", "throwing", new()),
                Call("terminating", "terminating", new()),
                Call("aborted", "echo", new() { ["value"] = "a" }, true),
            };
            var casesOut = new JsonArray();
            foreach (var call in calls)
            {
                var aborted = PiJson.Bool(call, "aborted") == true;
                call.Remove("aborted");
                using var cts = new CancellationTokenSource();
                if (aborted) cts.Cancel();
                var outcome = await AgentToolRunner.RunToolCallAsync(call, new AgentToolCallOptions
                {
                    Tools = tools,
                    AssistantMessage = assistantMessage,
                    Context = runContext,
                    BeforeToolCall = Before,
                    AfterToolCall = After,
                    OnUpdate = p => { updates.Add(p.DeepClone()); return Task.CompletedTask; },
                    Signal = cts.Token,
                });
                var resultOut = new JsonObject { ["content"] = outcome.Result.Content.DeepClone() };
                if (outcome.Result.Details is not null) resultOut["details"] = outcome.Result.Details.DeepClone();
                if (outcome.Result.StructuredContent is not null) resultOut["structuredContent"] = outcome.Result.StructuredContent.DeepClone();
                if (outcome.Result.Usage is not null) resultOut["usage"] = outcome.Result.Usage.DeepClone();
                if (outcome.Result.Terminate) resultOut["terminate"] = true;
                casesOut.Add(new JsonObject
                {
                    ["id"] = PiJson.Str(call, "id"),
                    ["toolCall"] = outcome.ToolCall.DeepClone(),
                    ["isError"] = outcome.IsError,
                    ["result"] = resultOut,
                });
            }
            var batchRule = new JsonArray(
                AgentToolRunner.ShouldTerminateToolBatch([new ToolResult { Terminate = true }, new ToolResult()]),
                AgentToolRunner.ShouldTerminateToolBatch([new ToolResult { Terminate = true }, new ToolResult { Terminate = true }]));
            result = new JsonObject
            {
                ["cases"] = casesOut,
                ["hookCalls"] = hookCalls,
                ["executed"] = executed,
                ["updates"] = updates,
                ["batchRule"] = batchRule,
            };
            break;
        }
        case "powershell-tool":
        {
            var invocation = new JsonArray();
            var tool = new PowerShellTool();
            const string pwsh = "C:\\Program Files\\PowerShell\\7\\pwsh.exe";
            const string winps = "C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe";
            JsonObject InvocationJson(string name, string shellPath, string command, string? envOptout = null)
            {
                var args = ShellResolver.PowerShellArgs.Concat([ShellResolver.BuildPowerShellCommand(command, shellPath)]).ToArray();
                return new JsonObject
                {
                    ["name"] = name,
                    ["file"] = shellPath,
                    ["args"] = new JsonArray(args.Select(a => (JsonNode?)a).ToArray()),
                    ["telemetryOptout"] = ShellResolver.ResolvePowerShellTelemetryOptout(envOptout),
                    ["stdio0"] = "ignore",
                    ["windowsHide"] = true,
                };
            }
            invocation.Add(InvocationJson("powershell_utf8_suffix", winps, "Write-Output hi"));
            invocation.Add(InvocationJson("pwsh_no_suffix", pwsh, "Write-Output hi"));
            invocation.Add(InvocationJson("powershell_trailing_backtick", winps, "Write-Output hi `"));
            invocation.Add(InvocationJson("telemetry_env_preserved", pwsh, "Write-Output hi", "0"));
            var decl = (JsonObject)tool.Declaration.DeepClone();
            var toolDef = new JsonObject
            {
                ["name"] = tool.Name,
                ["label"] = tool.Name,
                ["description"] = PiJson.Str(decl, "description"),
                ["promptSnippet"] = tool.PromptSnippet,
                ["promptGuidelines"] = new JsonArray(tool.PromptGuidelines.Select(g => (JsonNode?)g).ToArray()),
                ["parameters"] = decl["parameters"]?.DeepClone(),
                ["constrainedSampling"] = decl["constrainedSampling"]?.DeepClone(),
            };
            result = new JsonObject { ["invocation"] = invocation, ["toolDef"] = toolDef };
            break;
        }
        case "clipboard":
        {
            var clipBin = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "clipbin"));
            Directory.CreateDirectory(clipBin);
            var clipLog = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "clip.log"));
            var oldPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            Environment.SetEnvironmentVariable("PATH", clipBin + Path.PathSeparator + oldPath);
            Environment.SetEnvironmentVariable("CLIP_LOG", clipLog);
            static void MakeExecutable(string path)
            {
                if (!OperatingSystem.IsWindows())
                {
                    try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
                }
            }
            List<string> ReadCalls() => File.Exists(clipLog)
                ? File.ReadAllLines(clipLog).Where(l => l.Length > 0).ToList()
                : new List<string>();
            void SetupCommands(Dictionary<string, (string? Output, int Exit, string? Script)> commands)
            {
                foreach (var existing in Directory.GetFiles(clipBin)) File.Delete(existing);
                if (File.Exists(clipLog)) File.Delete(clipLog);
                foreach (var (name, spec) in commands)
                {
                    string script;
                    if (spec.Script is not null) script = spec.Script;
                    else
                    {
                        var outputLine = string.IsNullOrEmpty(spec.Output)
                            ? ""
                            : $"printf '%s' '{spec.Output.Replace("'", "'\\''")}'\n";
                        script = "#!/bin/sh\n" +
                                 "in=$(cat)\n" +
                                 "printf '%s %s|%s\\n' '" + name + "' \"$*\" \"$in\" >> \"$CLIP_LOG\"\n" +
                                 outputLine +
                                 "exit " + spec.Exit + "\n";
                    }
                    var file = Path.Combine(clipBin, name);
                    File.WriteAllText(file, script, new UTF8Encoding(false));
                    MakeExecutable(file);
                }
            }
            var casesOut = new JsonArray();
            async Task RunClipCase(
                string name, string platform, Dictionary<string, string?> env,
                Dictionary<string, (string? Output, int Exit, string? Script)> commands,
                bool copy, string? text = null)
            {
                SetupCommands(commands);
                var osc = new List<string>();
                JsonNode? resultVal;
                try
                {
                    if (!copy)
                    {
                        var value = await Clipboard.ReadClipboardTextAsync(platform, env);
                        resultVal = value;
                    }
                    else
                    {
                        await Clipboard.CopyToClipboardAsync(text ?? "", platform, env, null, s => osc.Add(s));
                        resultVal = "ok";
                    }
                }
                catch (Exception ex)
                {
                    resultVal = new JsonObject { ["error"] = ex.Message };
                }
                casesOut.Add(new JsonObject
                {
                    ["name"] = name,
                    ["result"] = resultVal?.DeepClone(),
                    ["osc52"] = new JsonArray(osc.Select(x => (JsonNode?)x).ToArray()),
                    ["calls"] = new JsonArray(ReadCalls().Select(x => (JsonNode?)x).ToArray()),
                });
            }
            await RunClipCase("read_wayland", "linux", new() { ["WAYLAND_DISPLAY"] = "wayland-0", ["DISPLAY"] = ":0" },
                new() { ["wl-paste"] = ("wayland text", 0, null) }, false);
            await RunClipCase("read_wayland_empty", "linux", new() { ["WAYLAND_DISPLAY"] = "wayland-0", ["DISPLAY"] = ":0" },
                new() { ["wl-paste"] = ("", 0, null), ["xclip"] = ("stale", 0, null) }, false);
            await RunClipCase("read_x11_fallback", "linux", new() { ["DISPLAY"] = ":0" },
                new() { ["xclip"] = (null, 1, null), ["xsel"] = ("X11 text", 0, null) }, false);
            await RunClipCase("read_missing", "linux", new(), new(), false);
            await RunClipCase("read_termux", "android", new() { ["TERMUX_VERSION"] = "0.119" },
                new() { ["termux-clipboard-get"] = ("term", 0, null) }, false);
            await RunClipCase("read_termux_missing", "android", new() { ["TERMUX_VERSION"] = "0.119" }, new(), false);
            await RunClipCase("copy_darwin_pbcopy", "darwin", new(), new() { ["pbcopy"] = (null, 0, null) }, true, "hello");
            await RunClipCase("copy_win_clip", "win32", new(), new() { ["clip"] = (null, 0, null) }, true, "hello");
            await RunClipCase("copy_linux_xclip", "linux", new() { ["DISPLAY"] = ":0" }, new() { ["xclip"] = (null, 0, null) }, true, "hello");
            await RunClipCase("copy_linux_wl_fallback", "linux", new() { ["WAYLAND_DISPLAY"] = "wayland-0", ["DISPLAY"] = ":0" },
                new() { ["wl-copy"] = (null, 1, null), ["xclip"] = (null, 1, null), ["xsel"] = (null, 0, null) }, true, "hello");
            await RunClipCase("copy_termux", "android", new() { ["TERMUX_VERSION"] = "0.119" }, new() { ["termux-clipboard-set"] = (null, 0, null) }, true, "hello");
            await RunClipCase("copy_termux_fail", "android", new() { ["TERMUX_VERSION"] = "0.119" }, new(), true, "hello");
            await RunClipCase("copy_wayland_fail", "linux", new() { ["WAYLAND_DISPLAY"] = "wayland-0", ["DISPLAY"] = ":0" },
                new() { ["wl-copy"] = (null, 1, null), ["xclip"] = (null, 1, null), ["xsel"] = (null, 1, null) }, true, "hello");
            await RunClipCase("copy_x11_fail", "linux", new() { ["DISPLAY"] = ":0" },
                new() { ["xclip"] = (null, 1, null), ["xsel"] = (null, 1, null) }, true, "hello");
            await RunClipCase("copy_headless_osc52", "linux", new(), new(), true, "hello");
            await RunClipCase("copy_remote_osc52", "darwin", new() { ["SSH_CONNECTION"] = "client server" }, new() { ["pbcopy"] = (null, 0, null) }, true, "hello");
            await RunClipCase("copy_pi_osc52", "linux", new() { ["DISPLAY"] = ":0", ["PI_CLIPBOARD_OSC52"] = "1" }, new() { ["xclip"] = (null, 0, null) }, true, "hello");
            await RunClipCase("copy_oversized_remote", "darwin", new() { ["SSH_CONNECTION"] = "client server" }, new(), true, new string('x', 80000));
            await RunClipCase("copy_wsl_wt_osc52", "linux", new() { ["WSL_DISTRO_NAME"] = "Ubuntu", ["WT_SESSION"] = "session" }, new(), true, "hello");
            const string wslWslpathNormal =
                "#!/bin/sh\n" +
                "content=$(cat \"$2\")\n" +
                "printf 'wslpath|%s\\n' \"$content\" >> \"$CLIP_LOG\"\n" +
                "printf '%s\\n' '\\\\wsl.localhost\\Ubuntu\\tmp\\clip.txt'\n";
            const string wslPowershellNormal =
                "#!/bin/sh\n" +
                "printf 'powershell.exe|%s\\n' \"$3\" >> \"$CLIP_LOG\"\n";
            await RunClipCase("copy_wsl_powershell", "linux", new() { ["WSL_DISTRO_NAME"] = "Ubuntu" },
                new() { ["wslpath"] = (null, 0, wslWslpathNormal), ["powershell.exe"] = (null, 0, wslPowershellNormal) }, true, "héllo");
            const string wslWslpathSize =
                "#!/bin/sh\n" +
                "size=$(wc -c < \"$2\")\n" +
                "printf 'wslpath|%s\\n' \"$size\" >> \"$CLIP_LOG\"\n" +
                "printf '%s\\n' '\\\\wsl.localhost\\Ubuntu\\tmp\\clip.txt'\n";
            const string wslPowershellSize =
                "#!/bin/sh\n" +
                "printf 'powershell.exe|%s\\n' \"$3\" >> \"$CLIP_LOG\"\n";
            await RunClipCase("copy_wsl_wt_oversized", "linux", new() { ["WSL_DISTRO_NAME"] = "Ubuntu", ["WT_SESSION"] = "session" },
                new() { ["wslpath"] = (null, 0, wslWslpathSize), ["powershell.exe"] = (null, 0, wslPowershellSize) }, true, new string('x', 80000));
            await RunClipCase("copy_wsl_interop_fail", "linux", new() { ["WSL_DISTRO_NAME"] = "Ubuntu" }, new(), true, "hello");
            await RunClipCase("copy_wsl_wayland", "linux", new() { ["WSL_DISTRO_NAME"] = "Ubuntu", ["WAYLAND_DISPLAY"] = "wayland-0" },
                new() { ["wl-copy"] = (null, 0, null) }, true, "hello");
            Environment.SetEnvironmentVariable("PATH", oldPath);
            Environment.SetEnvironmentVariable("CLIP_LOG", null);
            result = new JsonObject { ["cases"] = casesOut };
            break;
        }
        case "platform-utils":
        {
            static JsonObject Attempt(Func<JsonObject> fn)
            {
                try { return fn(); }
                catch (Exception ex) { return new JsonObject { ["error"] = ex.Message }; }
            }
            static JsonObject CfgJson(ShellConfig c)
            {
                var o = new JsonObject
                {
                    ["shell"] = c.Shell,
                    ["args"] = new JsonArray(c.Args.Select(x => (JsonNode?)x).ToArray()),
                };
                if (c.CommandTransport is not null) o["commandTransport"] = c.CommandTransport;
                return o;
            }
            var outObj = new JsonObject();
            // custom shell cases
            var customCases = new (string? SystemRoot, string Shell, bool Legacy)[]
            {
                ("D:\\WinNT\\", "d:/WINNT/System32/BASH.EXE", true),
                ("D:\\WinNT", "D:\\WinNT\\Sysnative\\bash.exe", true),
                (null, "E:\\Windows\\System32\\bash.exe", true),
                ("D:\\WinNT", "D:\\Git\\bin\\bash.exe", false),
                ("D:\\WinNT", "E:\\Windows\\System32\\bash.exe", false),
                ("WinNT", "C:\\Windows\\System32\\bash.exe", false),
                ("C:\\Program Files\\Git\\bin\\bash.exe", "C:\\Program Files\\Git\\bin\\bash.exe", false),
                ("C:\\msys64\\usr\\bin\\bash", "C:\\msys64\\usr\\bin\\bash", false),
                ("C:\\Users\\me\\AppData\\Local\\Microsoft\\WindowsApps\\bash.exe", "C:\\Users\\me\\AppData\\Local\\Microsoft\\WindowsApps\\bash.exe", false),
                ("C:\\Users\\me\\AppData\\Local\\Microsoft\\WindowsApps\\CanonicalGroupLimited.Ubuntu_79rhkp1fndgsc\\bash.exe", "C:\\Users\\me\\AppData\\Local\\Microsoft\\WindowsApps\\CanonicalGroupLimited.Ubuntu_79rhkp1fndgsc\\bash.exe", false),
                ("C:\\Program Files\\Git\\usr\\bin\\dash.exe", "C:\\Program Files\\Git\\usr\\bin\\dash.exe", false),
                ("C:\\Program Files\\PowerShell\\7\\pwsh.exe", "C:\\Program Files\\PowerShell\\7\\pwsh.exe", false),
            };
            // The custom case list above uses (systemRoot, shell) pairs matching the oracle probe.
            customCases = new (string? SystemRoot, string Shell, bool Legacy)[]
            {
                ("D:\\WinNT\\", "d:/WINNT/System32/BASH.EXE", true),
                ("D:\\WinNT", "D:\\WinNT\\Sysnative\\bash.exe", true),
                (null, "E:\\Windows\\System32\\bash.exe", true),
                ("D:\\WinNT", "D:\\Git\\bin\\bash.exe", false),
                ("D:\\WinNT", "E:\\Windows\\System32\\bash.exe", false),
                ("WinNT", "C:\\Windows\\System32\\bash.exe", false),
                (null, "C:\\Program Files\\Git\\bin\\bash.exe", false),
                (null, "C:\\msys64\\usr\\bin\\bash", false),
                (null, "C:\\Users\\me\\AppData\\Local\\Microsoft\\WindowsApps\\bash.exe", false),
                (null, "C:\\Users\\me\\AppData\\Local\\Microsoft\\WindowsApps\\CanonicalGroupLimited.Ubuntu_79rhkp1fndgsc\\bash.exe", false),
                (null, "C:\\Program Files\\Git\\usr\\bin\\dash.exe", false),
                (null, "C:\\Program Files\\PowerShell\\7\\pwsh.exe", false),
            };
            var customArr = new JsonArray();
            foreach (var (systemRoot, shellPath, legacy) in customCases)
            {
                var env = new Dictionary<string, string?>();
                if (systemRoot is not null) env["SystemRoot"] = systemRoot;
                var installed = new HashSet<string> { shellPath };
                var calls = new List<string[]>();
                Func<string, bool> pathExists = p => installed.Contains(p);
                Func<string, string[], SpawnSyncResult> spawn = (cmd, args) => { calls.Add([cmd, .. args]); return new SpawnSyncResult(1, ""); };
                var res = Attempt(() => CfgJson(ShellResolver.GetShellConfig(shellPath, "win32", env, pathExists, spawn)));
                customArr.Add(new JsonObject
                {
                    ["systemRoot"] = systemRoot,
                    ["shell"] = shellPath,
                    ["result"] = res,
                    ["spawnCalls"] = calls.Count,
                });
            }
            outObj["customShell"] = customArr;
            const string git = "G:\\Programmi Aggiuntivi\\Git\\cmd\\git.exe";
            const string gitBash = "G:\\Programmi Aggiuntivi\\Git\\bin\\bash.exe";
            const string wslBash = "C:\\Windows\\System32\\bash.exe";
            const string programFilesBash = "C:\\Program Files\\Git\\bin\\bash.exe";
            var winEnv = new Dictionary<string, string?>
            {
                ["ProgramFiles"] = "C:\\Program Files",
                ["ProgramFiles(x86)"] = "C:\\Program Files (x86)",
                ["SystemRoot"] = "C:\\Windows",
            };
            JsonObject GitCase(string name, string[] installedList, string? gitShellPath, Dictionary<string, string>? where)
            {
                where ??= new Dictionary<string, string> { ["git.exe"] = git, ["bash.exe"] = wslBash };
                var installed = installedList.ToHashSet();
                var calls = new List<string[]>();
                Func<string, bool> pathExists = p => installed.Contains(p);
                SpawnSyncResult Spawn(string cmd, string[] args)
                {
                    calls.Add([cmd, .. args]);
                    if (cmd == "where")
                    {
                        if (where.TryGetValue(args[0], out var found)) return new SpawnSyncResult(0, found + "\r\n");
                        return new SpawnSyncResult(1, "");
                    }
                    if (cmd == git && string.Join(" ", args) == "var GIT_SHELL_PATH")
                        return gitShellPath is null ? new SpawnSyncResult(1, "") : new SpawnSyncResult(0, gitShellPath + "\n");
                    throw new InvalidOperationException($"unexpected spawn: {cmd} {string.Join(" ", args)}");
                }
                var res = Attempt(() => CfgJson(ShellResolver.GetShellConfig(null, "win32", winEnv, pathExists, Spawn)));
                return new JsonObject
                {
                    ["name"] = name,
                    ["result"] = res,
                    ["spawnCalls"] = new JsonArray(calls.Select(c => (JsonNode?)new JsonArray(c.Select(x => (JsonNode?)x).ToArray())).ToArray()),
                };
            }
            outObj["gitShell"] = new JsonArray(
                GitCase("git_on_path", [git, gitBash, wslBash], "G:/Programmi Aggiuntivi/Git/usr/bin/sh.exe", null),
                GitCase("programfiles_first", [programFilesBash, git, gitBash], "G:/Programmi Aggiuntivi/Git/usr/bin/sh.exe", null),
                GitCase("no_shell_path", [git, gitBash, wslBash], null, null),
                GitCase("outside_layout", [git, gitBash, wslBash], "G:/Tools/sh.exe", null),
                GitCase("missing_launcher", [git, "G:\\Programmi Aggiuntivi\\Other\\usr\\bin\\sh.exe", wslBash], "G:/Programmi Aggiuntivi/Other/usr/bin/sh.exe", null),
                GitCase("no_bash", [], null, new Dictionary<string, string>())
            );
            var psEnv = new Dictionary<string, string?> { ["ProgramFiles"] = "D:\\Applications", ["SystemRoot"] = "E:\\WinNT" };
            const string pwsh7 = "D:\\Applications\\PowerShell\\7\\pwsh.exe";
            const string windowsPowerShell = "E:\\WinNT\\System32\\WindowsPowerShell\\v1.0\\powershell.exe";
            JsonObject PsCase(string name, string platform, string[] installedList, Dictionary<string, string> where, bool spawnError = false)
            {
                var installed = installedList.ToHashSet();
                var calls = new List<string[]>();
                Func<string, bool> pathExists = p => installed.Contains(p);
                SpawnSyncResult Spawn(string cmd, string[] args)
                {
                    calls.Add([cmd, .. args]);
                    if (spawnError) return new SpawnSyncResult(null, null, new Exception("spawn where ENOENT"));
                    if (cmd == "where")
                    {
                        if (where.TryGetValue(args[0], out var found)) return new SpawnSyncResult(0, found + "\r\n");
                        return new SpawnSyncResult(1, "");
                    }
                    throw new InvalidOperationException($"unexpected spawn: {cmd} {string.Join(" ", args)}");
                }
                var res = Attempt(() => CfgJson(ShellResolver.GetPowerShellConfig(platform, psEnv, pathExists, Spawn)));
                return new JsonObject
                {
                    ["name"] = name,
                    ["result"] = res,
                    ["spawnCalls"] = new JsonArray(calls.Select(c => (JsonNode?)new JsonArray(c.Select(x => (JsonNode?)x).ToArray())).ToArray()),
                };
            }
            outObj["powerShell"] = new JsonArray(
                PsCase("pwsh_on_path", "win32", ["E:\\Tools\\pwsh.exe"], new() { ["pwsh.exe"] = "E:\\Tools\\pwsh.exe" }),
                PsCase("programfiles_pwsh7", "win32", [pwsh7, windowsPowerShell], new() { ["powershell.exe"] = windowsPowerShell }),
                PsCase("winps_on_path", "win32", ["E:\\Tools\\powershell.exe", windowsPowerShell], new() { ["powershell.exe"] = "E:\\Tools\\powershell.exe" }),
                PsCase("systemroot_fallback", "win32", [windowsPowerShell], new(), true),
                PsCase("missing", "win32", [], new(), false),
                PsCase("non_windows", "linux", [], new(), false)
            );
            JsonObject UnixCase(string name, string[] installedList, Dictionary<string, string> which, string? custom = null)
            {
                var installed = installedList.ToHashSet();
                var calls = new List<string[]>();
                Func<string, bool> pathExists = p => installed.Contains(p);
                SpawnSyncResult Spawn(string cmd, string[] args)
                {
                    calls.Add([cmd, .. args]);
                    if (cmd == "which")
                    {
                        if (which.TryGetValue(args[0], out var found)) return new SpawnSyncResult(0, found + "\n");
                        return new SpawnSyncResult(1, "");
                    }
                    throw new InvalidOperationException($"unexpected spawn: {cmd} {string.Join(" ", args)}");
                }
                var res = Attempt(() => CfgJson(ShellResolver.GetShellConfig(custom, "linux", new Dictionary<string, string?>(), pathExists, Spawn)));
                return new JsonObject
                {
                    ["name"] = name,
                    ["result"] = res,
                    ["spawnCalls"] = new JsonArray(calls.Select(c => (JsonNode?)new JsonArray(c.Select(x => (JsonNode?)x).ToArray())).ToArray()),
                };
            }
            outObj["unixShell"] = new JsonArray(
                UnixCase("bin_bash", ["/bin/bash"], new()),
                UnixCase("bash_on_path", [], new() { ["bash"] = "/usr/local/bin/bash" }),
                UnixCase("fallback_sh", [], new()),
                UnixCase("custom_missing", [], new(), "/missing/bash")
            );
            var wslArr = new JsonArray();
            JsonObject WslCase(string name, string platform, Dictionary<string, string?> env, string? version, bool error = false)
            {
                var reads = 0;
                string? Reader()
                {
                    reads++;
                    if (error) throw new IOException("ENOENT");
                    return version;
                }
                var res = Attempt(() => new JsonObject { ["value"] = PlatformWsl.IsWSL(platform, env, Reader) });
                var item = new JsonObject { ["name"] = name };
                foreach (var (k, v) in res) item[k] = v?.DeepClone();
                item["procReads"] = reads;
                return item;
            }
            wslArr.Add(WslCase("distro", "linux", new() { ["WSL_DISTRO_NAME"] = "Ubuntu" }, "plain"));
            wslArr.Add(WslCase("interop", "linux", new() { ["WSL_INTEROP"] = "/run/WSL/1_interop" }, "plain"));
            wslArr.Add(WslCase("wsl_env", "linux", new() { ["WSLENV"] = "WT_SESSION/u" }, "plain"));
            wslArr.Add(WslCase("kernel", "linux", new(), "Linux version 6.6.87.2-microsoft-standard-WSL2 (root@...)"));
            wslArr.Add(WslCase("plain", "linux", new(), "Linux version 6.8.0-45-generic"));
            wslArr.Add(WslCase("read_error", "linux", new(), null, true));
            wslArr.Add(WslCase("win32", "win32", new() { ["WSLENV"] = "WT_SESSION/u" }, "microsoft"));
            wslArr.Add(WslCase("darwin", "darwin", new() { ["WSL_DISTRO_NAME"] = "Ubuntu" }, "microsoft"));
            outObj["wsl"] = wslArr;
            var pathsObj = new JsonObject
            {
                ["comparison"] = new JsonObject
                {
                    ["winKeys"] = new JsonArray(
                        PlatformPaths.GetPathComparisonKey("c:\\Users\\me\\.agents\\skills", "win32"),
                        PlatformPaths.GetPathComparisonKey("C:\\Users\\Me\\.agents\\skills", "win32")),
                    ["winEqual"] = PlatformPaths.PathsEqual("c:\\Users\\me", "C:/Users/Me/", "win32"),
                    ["winDiffer"] = PlatformPaths.PathsEqual("C:\\Users\\me", "D:\\Users\\me", "win32"),
                    ["winWithin"] = new JsonArray(
                        PlatformPaths.IsPathWithin("C:\\Users\\Me", "c:\\users\\me\\project", "win32"),
                        PlatformPaths.IsPathWithin("C:\\Users\\Me", "C:\\Users\\Me2", "win32"),
                        PlatformPaths.IsPathWithin("C:\\", "c:\\Users", "win32"),
                        PlatformPaths.IsPathWithin("\\\\server\\share", "\\\\SERVER\\Share\\folder", "win32")),
                    ["linuxEqual"] = PlatformPaths.PathsEqual("/home/me", "/home/Me", "linux"),
                    ["linuxWithin"] = new JsonArray(
                        PlatformPaths.IsPathWithin("/home/me", "/home/me", "linux"),
                        PlatformPaths.IsPathWithin("/home/me", "/home/me/project", "linux"),
                        PlatformPaths.IsPathWithin("/home/me/", "/home/me/project", "linux"),
                        PlatformPaths.IsPathWithin("/home/me", "/home/me2", "linux"),
                        PlatformPaths.IsPathWithin("/", "/home", "linux")),
                },
                ["shorten"] = new JsonArray(
                    PlatformPaths.ShortenHomePath("/home/me", "/home/me", "linux"),
                    PlatformPaths.ShortenHomePath("/home/me/project", "/home/me", "linux"),
                    PlatformPaths.ShortenHomePath("/home/me2/project", "/home/me", "linux"),
                    PlatformPaths.ShortenHomePath("/home/Me/project", "/home/me", "linux"),
                    PlatformPaths.ShortenHomePath("/etc/passwd", "/", "linux"),
                    PlatformPaths.ShortenHomePath("home/me/project", "/home/me", "linux"),
                    PlatformPaths.ShortenHomePath("/home/me/project", "", "linux"),
                    PlatformPaths.ShortenHomePath("c:\\users\\me\\project", "C:\\Users\\Me", "win32"),
                    PlatformPaths.ShortenHomePath("\\\\server\\share\\folder", "\\\\server\\share", "win32")),
                ["windowsShellPaths"] = new JsonArray(new[] { "/c/Users/example/project", "/cygdrive/d/work", "/mnt/e/source", "/c", "C:/Users/example", "C:\\Users\\example", "//server/share/file", "/c/Users\\example", "relative/file", "/tmp/file" }
                    .Select(p => (JsonNode?)new JsonObject { ["input"] = p, ["output"] = PlatformPaths.NormalizeWindowsShellPath(p) }).ToArray()),
                ["normalize"] = new JsonArray(
                    PlatformPaths.NormalizePath("~", new PathInputOptions(HomeDir: "/home/me"), "linux"),
                    PlatformPaths.NormalizePath("~/file.txt", new PathInputOptions(HomeDir: "/home/me"), "linux"),
                    PlatformPaths.NormalizePath("~draft.md", new PathInputOptions(HomeDir: "/home/me"), "linux"),
                    PlatformPaths.NormalizePath("  padded  ", new PathInputOptions(Trim: true, HomeDir: "/home/me"), "linux")),
                ["resolve"] = new JsonArray(
                    PlatformPaths.ResolvePath("~draft.md", "/tmp/pi-paths-cwd", null, "linux"),
                    PlatformPaths.ResolvePath("subdir/file.txt", "/tmp/pi-paths-cwd", null, "linux"),
                    PlatformPaths.ResolvePath("subdir/file.txt", "file:///tmp/pi-paths-cwd", null, "linux"),
                    PlatformPaths.ResolvePath("file:///tmp/pi-paths-cwd/file%20with%20spaces.txt", "/tmp/pi-paths-cwd/base", null, "linux")),
                ["cwdRelative"] = new JsonArray(
                    PlatformPaths.GetCwdRelativePath("/tmp/pi-paths-cwd/..config/AGENTS.md", "/tmp/pi-paths-cwd", "linux"),
                    PlatformPaths.GetCwdRelativePath("/tmp/pi-paths-cwd/../AGENTS.md", "/tmp/pi-paths-cwd", "linux"),
                    PlatformPaths.FormatPathRelativeToCwdOrAbsolute("/tmp/pi-paths-cwd/sub/file.txt", "/tmp/pi-paths-cwd", "linux"),
                    PlatformPaths.FormatPathRelativeToCwdOrAbsolute("/other/file.txt", "/tmp/pi-paths-cwd", "linux")),
                ["local"] = new JsonArray(new[] { "my-package", "./foo", "file:///tmp/foo", "npm:package", "git://repo", "https://example.com", "github:a/b", "builtin:x" }
                    .Select(p => (JsonNode?)new JsonObject { ["input"] = p, ["local"] = PlatformPaths.IsLocalPath(p) }).ToArray()),
                ["linkUrl"] = new JsonArray(
                    PlatformPaths.ResolveLinkUrl("https://pi.dev/", "/repo"),
                    PlatformPaths.ResolveLinkUrl("mailto:a@b.c", "/repo"),
                    PlatformPaths.ResolveLinkUrl("platform_note.md", Directory.GetCurrentDirectory()),
                    PlatformPaths.ResolveLinkUrl("missing.md", Directory.GetCurrentDirectory())),
            };
            outObj["paths"] = pathsObj;
            outObj["misc"] = new JsonObject
            {
                ["sanitize"] = new JsonArray(new[] { "a\u0000b\u0008c\td\ne\rf\u001fg\uFFF9h\uFFFBz", "plain" }
                    .Select(s => (JsonNode?)new JsonObject { ["input"] = s, ["output"] = ShellResolver.SanitizeBinaryOutput(s) }).ToArray()),
            };
            result = outObj;
            break;
        }
        case "terminal-capabilities":
        {
            var envKeys = new[] { "TERM","TERM_PROGRAM","ORCA_IMAGE_PROTOCOL","TERMINAL_EMULATOR","COLORTERM","TMUX","KITTY_WINDOW_ID","GHOSTTY_RESOURCES_DIR","WEZTERM_PANE","ITERM_SESSION_ID","WT_SESSION","ALACRITTY_WINDOW_ID","WARP_SESSION_ID","WARP_TERMINAL_SESSION_UUID","PI_HYPERLINKS","PI_IMAGE_PROTOCOL","PI_TRUE_COLOR","SSH_CONNECTION","SSH_TTY","PI_TUI_ESC_TIMEOUT" };
            T WithEnv<T>(Dictionary<string, string?> overrides, Func<T> fn)
            {
                var saved = new Dictionary<string, string?>();
                foreach (var key in envKeys) { saved[key] = Environment.GetEnvironmentVariable(key); Environment.SetEnvironmentVariable(key, null); }
                try
                {
                    foreach (var (k, v) in overrides) Environment.SetEnvironmentVariable(k, v);
                    return fn();
                }
                finally
                {
                    foreach (var key in envKeys) Environment.SetEnvironmentVariable(key, saved[key]);
                }
            }
            JsonObject CapsJson(TerminalCapabilities c) => new() { ["images"] = c.Images, ["trueColor"] = c.TrueColor, ["hyperlinks"] = c.Hyperlinks };
            var outObj = new JsonObject();
            var envCases = new (string Name, Dictionary<string, string?> Env, bool Tmux)[]
            {
                ("unknown", new(), false),
                ("unknown_colorterm", new() { ["COLORTERM"] = "truecolor" }, false),
                ("unknown_24bit", new() { ["COLORTERM"] = "24bit" }, false),
                ("unknown_direct", new() { ["TERM"] = "xterm-direct" }, false),
                ("overrides", new() { ["TERM_PROGRAM"] = "iterm.app", ["PI_HYPERLINKS"] = "1", ["PI_IMAGE_PROTOCOL"] = "kitty", ["PI_TRUE_COLOR"] = "1" }, false),
                ("overrides_off", new() { ["TERM_PROGRAM"] = "iterm.app", ["PI_HYPERLINKS"] = "0", ["PI_IMAGE_PROTOCOL"] = "none", ["PI_TRUE_COLOR"] = "0" }, false),
                ("auto_env", new() { ["TERM_PROGRAM"] = "ghostty", ["PI_HYPERLINKS"] = "auto", ["PI_IMAGE_PROTOCOL"] = "auto", ["PI_TRUE_COLOR"] = "auto" }, false),
                ("tmux_true", new() { ["TMUX"] = "/tmp/tmux", ["TERM_PROGRAM"] = "ghostty" }, true),
                ("tmux_false", new() { ["TMUX"] = "/tmp/tmux", ["TERM_PROGRAM"] = "ghostty" }, false),
                ("tmux_term", new() { ["TERM"] = "tmux-256color", ["TERM_PROGRAM"] = "iterm.app", ["COLORTERM"] = "truecolor" }, true),
                ("tmux_override", new() { ["TMUX"] = "/tmp/tmux", ["PI_HYPERLINKS"] = "1", ["PI_IMAGE_PROTOCOL"] = "kitty" }, false),
                ("screen", new() { ["TERM"] = "screen-256color", ["COLORTERM"] = "truecolor" }, false),
                ("screen_direct", new() { ["TERM"] = "screen-direct" }, false),
                ("herdr", new() { ["TERM_PROGRAM"] = "herdr", ["TERM"] = "xterm-256color", ["COLORTERM"] = "truecolor", ["KITTY_WINDOW_ID"] = "1" }, false),
                ("rex", new() { ["TERM_PROGRAM"] = "rex" }, false),
                ("orca", new() { ["TERM_PROGRAM"] = "orca", ["ORCA_IMAGE_PROTOCOL"] = "kitty" }, false),
                ("orca_no_proto", new() { ["TERM_PROGRAM"] = "orca" }, false),
                ("kitty_id", new() { ["KITTY_WINDOW_ID"] = "1" }, false),
                ("kitty_program", new() { ["TERM_PROGRAM"] = "Kitty" }, false),
                ("ghostty_term", new() { ["TERM"] = "xterm-ghostty" }, false),
                ("ghostty_res", new() { ["GHOSTTY_RESOURCES_DIR"] = "/x" }, false),
                ("wezterm", new() { ["WEZTERM_PANE"] = "2" }, false),
                ("warp", new() { ["TERM_PROGRAM"] = "WarpTerminal" }, false),
                ("warp_id", new() { ["WARP_SESSION_ID"] = "s" }, false),
                ("iterm", new() { ["ITERM_SESSION_ID"] = "w0" }, false),
                ("iterm_app", new() { ["TERM_PROGRAM"] = "iTerm.app" }, false),
                ("wt", new() { ["WT_SESSION"] = "guid" }, false),
                ("alacritty_term", new() { ["TERM"] = "alacritty" }, false),
                ("alacritty_id", new() { ["ALACRITTY_WINDOW_ID"] = "1" }, false),
                ("vscode", new() { ["TERM_PROGRAM"] = "vscode" }, false),
                ("zed", new() { ["TERM_PROGRAM"] = "zed" }, false),
                ("jediterm", new() { ["TERMINAL_EMULATOR"] = "JetBrains-JediTerm" }, false),
                ("windows_default", new() { ["TERM"] = "xterm-256color" }, false),
                ("image_protocol_iterm2", new() { ["PI_IMAGE_PROTOCOL"] = "iterm2" }, false),
                ("image_protocol_0", new() { ["PI_IMAGE_PROTOCOL"] = "0", ["KITTY_WINDOW_ID"] = "1" }, false),
            };
            var detect = new JsonObject();
            foreach (var (name, env, tmux) in envCases)
            {
                var localEnv = env;
                detect[name] = CapsJson(TerminalImage.DetectCapabilities(() => tmux, localEnv));
            }
            outObj["detect"] = detect;
            outObj["overrides"] = WithEnv(new() { ["PI_HYPERLINKS"] = "1", ["PI_IMAGE_PROTOCOL"] = "kitty", ["PI_TRUE_COLOR"] = "1" }, () =>
            {
                TerminalImage.ResetCapabilitiesCache();
                TerminalImage.SetCapabilityOverrides(new CapabilityOverrides());
                TerminalImage.SetCapabilityOverrides(new CapabilityOverrides { Images = null, ImagesSet = true, TrueColor = false, Hyperlinks = false, HyperlinksSet = true });
                var overridden = TerminalImage.GetCapabilities();
                TerminalImage.SetCapabilityOverrides(new CapabilityOverrides());
                var restored = TerminalImage.GetCapabilities();
                TerminalImage.ResetCapabilitiesCache();
                return new JsonObject { ["overridden"] = CapsJson(overridden), ["restored"] = CapsJson(restored) };
            });
            TerminalImage.ResetCapabilitiesCache();
            TerminalImage.SetCapabilityOverrides(new CapabilityOverrides());
            var parseInputs = new[] { "\x1b[?7u", "\x1b[?0u", "\x1b[?62;4;52c", "\x1b[?u", "\x1b[>7u", "abc", "\x1b[?12u" };
            var parsedArr = new JsonArray();
            foreach (var seqInput in parseInputs)
            {
                var parsed = TerminalHelpers.ParseKeyboardProtocolNegotiationSequence(seqInput);
                parsedArr.Add(new JsonObject
                {
                    ["input"] = seqInput,
                    ["parsed"] = parsed is null ? null : parsed.Type == "kitty-flags"
                        ? new JsonObject { ["type"] = parsed.Type, ["flags"] = parsed.Flags }
                        : new JsonObject { ["type"] = parsed.Type },
                });
            }
            var prefixArr = new JsonArray();
            foreach (var prefixInput in new[] { "\x1b[", "\x1b[?", "\x1b[?7", "\x1b[?12;3", "\x1b[?7u", "a" })
                prefixArr.Add(new JsonObject { ["input"] = prefixInput, ["prefix"] = TerminalHelpers.IsKeyboardProtocolNegotiationSequencePrefix(prefixInput) });
            JsonArray NormArray(Func<string, bool, bool, string> fn)
            {
                var arr = new JsonArray();
                foreach (var (data, b, c) in new[] { ("\r", true, true), ("\x1b\r", true, true), ("\x1b\r", true, false), ("\x1b\r", false, true), ("\r", false, true), ("\r", true, false), ("\x1b[13;2u", true, true), ("a", true, true) })
                    arr.Add(new JsonObject { ["data"] = data, ["detectShift"] = b, ["shift"] = c, ["result"] = fn(data, b, c) });
                return arr;
            }
            var appleArr = new JsonArray();
            foreach (var (data, apple, shift) in new[] { ("\r", true, true), ("\r", true, false), ("\r", false, true), ("\x1b[13;2u", true, true), ("a", true, true) })
                appleArr.Add(new JsonObject { ["data"] = data, ["apple"] = apple, ["shift"] = shift, ["result"] = TerminalHelpers.NormalizeAppleTerminalInput(data, apple, shift) });
            var timeoutArr = new JsonArray();
            foreach (var (name, env) in new (string, Dictionary<string, string?>)[] {
                ("configured", new() { ["PI_TUI_ESC_TIMEOUT"] = "80" }),
                ("configured_ssh", new() { ["PI_TUI_ESC_TIMEOUT"] = "80", ["SSH_TTY"] = "/dev/pts/1" }),
                ("invalid_abc", new() { ["PI_TUI_ESC_TIMEOUT"] = "abc" }),
                ("invalid_zero", new() { ["PI_TUI_ESC_TIMEOUT"] = "0" }),
                ("invalid_neg", new() { ["PI_TUI_ESC_TIMEOUT"] = "-5" }),
                ("empty", new() { ["PI_TUI_ESC_TIMEOUT"] = "" }),
                ("ssh_connection", new() { ["SSH_CONNECTION"] = "10.0.0.1 22" }),
                ("ssh_tty", new() { ["SSH_TTY"] = "/dev/pts/1" }),
                ("default", new()),
            })
                timeoutArr.Add(new JsonObject { ["name"] = name, ["value"] = TerminalHelpers.ResolveEscapeTimeoutMs(env) });
            outObj["keyboard"] = new JsonObject
            {
                ["parse"] = parsedArr,
                ["prefixes"] = prefixArr,
                ["normalize"] = NormArray((d, b, c) => TerminalHelpers.NormalizeNativeShiftEnterInput(d, b, c)),
                ["apple"] = appleArr,
                ["escapeTimeout"] = timeoutArr,
            };
            var longB64 = new string('A', 9000);
            var pngBytes = new byte[] { 0x89, 0x50, 0x4e, 0x47, 13,10,26,10, 0,0,0,13, 0,0,0,0, 0,0,0,20, 0,0,0,10 };
            var png = Convert.ToBase64String(pngBytes);
            var gifBytes = Encoding.ASCII.GetBytes("GIF89a").Concat(new byte[] { 40,1,60,2 }).ToArray();
            var gif = Convert.ToBase64String(gifBytes);
            var jpeg = Convert.ToBase64String(new byte[] { 0xff,0xd8, 0xff,0xc0, 0x00,0x11, 0x08, 0x00,0x20, 0x00,0x30, 0x03, 0x01,0x11,0x00, 0xff,0xd9 });
            var webpVp8 = new byte[30];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(webpVp8, 0);
            Encoding.ASCII.GetBytes("WEBP").CopyTo(webpVp8, 8);
            Encoding.ASCII.GetBytes("VP8 ").CopyTo(webpVp8, 12);
            webpVp8[26] = 128; webpVp8[27] = 0; webpVp8[28] = 64; webpVp8[29] = 0;
            var webpVp8x = new byte[30];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(webpVp8x, 0);
            Encoding.ASCII.GetBytes("WEBP").CopyTo(webpVp8x, 8);
            Encoding.ASCII.GetBytes("VP8X").CopyTo(webpVp8x, 12);
            webpVp8x[24] = 0x39; webpVp8x[25] = 0x05; webpVp8x[26] = 0; webpVp8x[27] = 0x2c; webpVp8x[28] = 0x01; webpVp8x[29] = 0;
            JsonObject? DimJson(ImageDimensions? d) => d is null ? null : new JsonObject { ["widthPx"] = d.WidthPx, ["heightPx"] = d.HeightPx };
            JsonObject CellJson(ImageCellSize s) => new() { ["columns"] = s.Columns, ["rows"] = s.Rows };
            var r1 = TerminalImage.CalculateImageCellSize(new ImageDimensions(800, 600), 40);
            var r2 = TerminalImage.CalculateImageCellSize(new ImageDimensions(800, 600), 40, 10);
            var r3 = TerminalImage.CalculateImageCellSize(new ImageDimensions(1000, 333), 50, null, null, true);
            var r4 = TerminalImage.CalculateImageCellSize(new ImageDimensions(333, 1000), 50, null, null, true);
            TerminalImage.SetCapabilities(new TerminalCapabilities { Images = "kitty", TrueColor = true, Hyperlinks = true });
            const int kittyId = 7;
            var renderedKitty = TerminalImage.RenderImage("AAAA", new ImageDimensions(800, 600), new ImageRenderOptions { MaxWidthCells = 40, ImageId = kittyId });
            TerminalImage.RegisterKittyImageMetadata(new KittyImageMetadata(kittyId, 3, 2, 120, 80));
            var kittyLine = "\x1b_Ga=T,f=100,q=2,c=3,r=2,i=7;AAAA\x1b\\text";
            var kittyPlacement = TerminalImage.GetKittyImagePlacement(kittyLine);
            var kittyRows = TerminalImage.GetKittyImagePlacementRows(kittyLine);
            var kittyMetaRead = TerminalImage.GetKittyImageMetadata(kittyLine);
            var kittyCrop = TerminalImage.CropKittyImageLine(kittyLine, 1, 1);
            var kittyMaxRows = TerminalImage.GetMaxKittyImageRows();
            var extentKitty = TerminalImage.GetImageLineExtent(kittyLine);
            TerminalImage.SetCapabilities(new TerminalCapabilities { Images = "iterm2", TrueColor = false, Hyperlinks = false });
            var renderedIterm = TerminalImage.RenderImage("AAAA", new ImageDimensions(800, 600), new ImageRenderOptions { MaxWidthCells = 20 });
            var extentIterm = TerminalImage.GetImageLineExtent("\x1b]1337;File=inline=1;width=5:AAAA\x07text");
            var imageLine = new JsonObject
            {
                ["kitty"] = TerminalImage.IsImageLine(kittyLine),
                ["iterm"] = TerminalImage.IsImageLine("\x1b]1337;File=inline=1:AAAA\x07"),
                ["text"] = TerminalImage.IsImageLine("plain"),
            };
            var stripped = TerminalImage.StripImageSequences("before\u001b_Ga=T;AAAA\u001b\\after\u001b]1337;File=inline=1:AAAA\u0007end");
            var hyper = TerminalImage.Hyperlink("link", "https://example.com/a");
            var hyperLong = TerminalImage.Hyperlink("link", new string('h', 9000));
            TerminalImage.SetCapabilities(new TerminalCapabilities { Images = null, TrueColor = false, Hyperlinks = true });
            var fallbackLinked = TerminalImage.ImageFallback("image/png", new ImageDimensions(10, 20), "/tmp/a b.png");
            var fallbackPlain = TerminalImage.ImageFallback("image/jpeg", null, "rel/a.jpg");
            TerminalImage.SetCapabilities(new TerminalCapabilities { Images = null, TrueColor = false, Hyperlinks = false });
            var fallbackNoLink = TerminalImage.ImageFallback("image/gif", new ImageDimensions(1, 2), "/tmp/a.png");
            JsonObject? RenderJson(ImageRenderResult? r)
            {
                if (r is null) return null;
                var o = new JsonObject { ["sequence"] = r.Sequence, ["columns"] = r.Columns, ["rows"] = r.Rows };
                if (r.ImageId is not null) o["imageId"] = r.ImageId.Value;
                return o;
            }
            JsonObject? ExtentJson(ImageLineExtent? e)
            {
                if (e is null) return null;
                return new JsonObject
                {
                    ["firstRow"] = e.FirstRow,
                    ["lastRow"] = e.LastRow,
                    ["startCol"] = e.StartCol,
                    ["endCol"] = double.IsInfinity(e.EndCol) ? null : JsonValue.Create((long)e.EndCol),
                };
            }
            outObj["images"] = new JsonObject
            {
                ["encodings"] = new JsonObject
                {
                    ["kittySmall"] = TerminalImage.EncodeKitty("AAAA"),
                    ["kittyOpts"] = TerminalImage.EncodeKitty("AAAA", 2, 3, 9, false),
                    ["kittyLong"] = TerminalImage.EncodeKitty(longB64),
                    ["deleteImage"] = TerminalImage.DeleteKittyImage(5),
                    ["deleteAll"] = TerminalImage.DeleteAllKittyImages(),
                    ["deletePlacements"] = TerminalImage.DeleteAllKittyPlacements(),
                    ["itermSmall"] = TerminalImage.EncodeITerm2("AAAA"),
                    ["itermOpts"] = TerminalImage.EncodeITerm2("AAAA", "10", "auto", "a b.png", false, false),
                },
                ["cellSizes"] = new JsonObject
                {
                    ["r1"] = CellJson(r1),
                    ["r2"] = CellJson(r2),
                    ["r3"] = CellJson(r3),
                    ["r4"] = CellJson(r4),
                    ["rows"] = TerminalImage.CalculateImageRows(new ImageDimensions(800, 600), 40),
                },
                ["dimensions"] = new JsonObject
                {
                    ["png"] = DimJson(TerminalImage.GetPngDimensions(png)),
                    ["pngBad"] = DimJson(TerminalImage.GetPngDimensions("AAAA")),
                    ["jpeg"] = DimJson(TerminalImage.GetJpegDimensions(jpeg)),
                    ["gif"] = DimJson(TerminalImage.GetGifDimensions(gif)),
                    ["webpVp8"] = DimJson(TerminalImage.GetWebpDimensions(Convert.ToBase64String(webpVp8))),
                    ["webpVp8x"] = DimJson(TerminalImage.GetWebpDimensions(Convert.ToBase64String(webpVp8x))),
                    ["webpBad"] = DimJson(TerminalImage.GetWebpDimensions("AAAA")),
                    ["byMime"] = DimJson(TerminalImage.GetImageDimensions(png, "image/png")),
                    ["unknown"] = DimJson(TerminalImage.GetImageDimensions(png, "image/bmp")),
                },
                ["renderedKitty"] = RenderJson(renderedKitty),
                ["renderedIterm"] = RenderJson(renderedIterm),
                ["kittyMaxRows"] = kittyMaxRows,
                ["kittyMetaRead"] = kittyMetaRead is null ? null : new JsonObject
                {
                    ["imageId"] = kittyMetaRead.ImageId, ["columns"] = kittyMetaRead.Columns, ["rows"] = kittyMetaRead.Rows,
                    ["widthPx"] = kittyMetaRead.WidthPx, ["heightPx"] = kittyMetaRead.HeightPx,
                },
                ["kittyRows"] = kittyRows,
                ["kittyPlacement"] = kittyPlacement is null ? null : new JsonObject
                {
                    ["imageId"] = kittyPlacement.ImageId,
                    ["transmissionGeneration"] = kittyPlacement.TransmissionGeneration,
                    ["transmissionBytes"] = kittyPlacement.TransmissionBytes,
                    ["estimatedDecodedBytes"] = kittyPlacement.EstimatedDecodedBytes,
                    ["rows"] = kittyPlacement.Rows,
                    ["sequence"] = kittyPlacement.Sequence,
                    ["replacementLine"] = kittyPlacement.ReplacementLine,
                },
                ["kittyCrop"] = kittyCrop,
                ["extentKitty"] = ExtentJson(extentKitty),
                ["extentIterm"] = ExtentJson(extentIterm),
                ["imageLine"] = imageLine,
                ["stripped"] = stripped,
                ["hyper"] = hyper,
                ["hyperLong"] = hyperLong,
                ["fallbackLinked"] = fallbackLinked,
                ["fallbackPlain"] = fallbackPlain,
                ["fallbackNoLink"] = fallbackNoLink,
            };
            TerminalImage.ResetCapabilitiesCache();
            TerminalImage.SetCapabilityOverrides(new CapabilityOverrides());
            result = outObj;
            break;
        }
        case "virtual-models":
        {
            static JsonObject ModelJsonForProbe(ModelInfo m)
            {
                var o = new JsonObject
                {
                    ["id"] = m.Id,
                    ["name"] = m.Name,
                    ["api"] = m.Api,
                    ["provider"] = m.Provider,
                    ["baseUrl"] = m.BaseUrl,
                    ["reasoning"] = m.Reasoning,
                    ["input"] = new JsonArray(m.Input.Select(x => (JsonNode?)x).ToArray()),
                    ["contextWindow"] = m.ContextWindow,
                    ["maxTokens"] = m.MaxTokens,
                };
                if (m.ThinkingLevelMap is not null) o["thinkingLevelMap"] = m.ThinkingLevelMap.DeepClone();
                o["cost"] = new JsonObject
                {
                    ["input"] = m.Cost.Input, ["output"] = m.Cost.Output,
                    ["cacheRead"] = m.Cost.CacheRead, ["cacheWrite"] = m.Cost.CacheWrite,
                };
                return o;
            }
            static JsonObject RouteSummary(ModelRouteRequest r)
            {
                var o = new JsonObject
                {
                    ["model"] = new JsonObject { ["provider"] = r.Model.Provider, ["id"] = r.Model.Id },
                    ["thinkingLevel"] = r.ThinkingLevel,
                    ["reason"] = r.Reason,
                    ["previous"] = r.PreviousModel is null ? null : new JsonObject
                    {
                        ["provider"] = r.PreviousModel.Provider,
                        ["id"] = r.PreviousModel.Id,
                        ["thinkingLevel"] = r.PreviousThinkingLevel,
                    },
                    ["failed"] = r.FailedModel is null ? null : new JsonObject
                    {
                        ["provider"] = r.FailedModel.Provider,
                        ["id"] = r.FailedModel.Id,
                        ["thinkingLevel"] = r.FailedThinkingLevel,
                        ["message"] = r.FailedMessage?.DeepClone(),
                    },
                    ["state"] = r.State?.DeepClone(),
                    ["messages"] = new JsonArray(r.Messages.Select(m => (JsonNode?)PiJson.Str(m, "role")).ToArray()),
                    ["hasSignal"] = r.Signal.CanBeCanceled,
                };
                return o;
            }
            static JsonObject Attempt(Action action)
            {
                try { action(); return new JsonObject(); }
                catch (Exception ex) { return new JsonObject { ["error"] = ex.Message }; }
            }
            var probeAgentDir = PiPaths.GetAgentDir();
            var runtime = ModelRuntime.Create(probeAgentDir);
            var requests = new JsonArray();
            async Task<ModelRoute> MakeRoute(string name, ModelRouteRequest request)
            {
                requests.Add(RouteSummary(request));
                if (name == "virtual")
                    return new ModelRoute { Model = request.Model, ThinkingLevel = "off" };
                if (name == "unknown")
                {
                    var unknown = new ModelInfo
                    {
                        Id = "missing", Name = "faux", Api = "openai-completions", Provider = "faux",
                        BaseUrl = "http://x", Reasoning = false, Input = ["text"], ContextWindow = 0, MaxTokens = 0,
                        Cost = new ModelCost(),
                    };
                    return new ModelRoute { Model = unknown, ThinkingLevel = "off" };
                }
                var targetId = request.ThinkingLevel == "high" ? "large" : "small";
                var target = runtime.GetModel("faux", targetId)!;
                JsonNode? state = null;
                if (name == "stateful")
                {
                    var phase = PiJson.Str(request.State as JsonObject, "phase") ?? "plan";
                    var count = PiJson.Long(request.State as JsonObject, "count") ?? 0;
                    state = request.Reason == "direct"
                        ? new JsonObject { ["ignored"] = true }
                        : new JsonObject { ["phase"] = phase == "plan" ? "build" : "plan", ["count"] = count + 1 };
                }
                return await Task.FromResult(new ModelRoute
                {
                    Model = target,
                    ThinkingLevel = request.ThinkingLevel == "high" ? "high" : "low",
                    State = state,
                });
            }
            runtime.RegisterVirtualModel(new VirtualModelDefinition
            {
                Provider = "router", Id = "auto", Name = "Auto", ThinkingLevels = ["low", "high"],
                Route = r => MakeRoute("basic", r),
            });
            var virtualModel = runtime.GetModel("router", "auto")!;
            var modelInfo = ModelJsonForProbe(virtualModel);
            modelInfo["supported"] = new JsonArray(ThinkingLevels.Available(virtualModel).Select(x => (JsonNode?)x).ToArray());
            var large = runtime.GetModel("faux", "large")!;
            var messages = new List<JsonObject>
            {
                new() { ["role"] = "user", ["content"] = "first", ["timestamp"] = 1 },
                new()
                {
                    ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "answer" }),
                    ["api"] = large.Api, ["provider"] = large.Provider, ["model"] = large.Id, ["thinkingLevel"] = "medium",
                    ["usage"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["totalTokens"] = 0,
                        ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0 } },
                    ["stopReason"] = "stop", ["timestamp"] = 2,
                },
                new() { ["role"] = "user", ["content"] = "second", ["timestamp"] = 3 },
            };
            var low = await runtime.ResolveModelAsync(virtualModel, messages, "user", "low");
            var high = await runtime.ResolveModelAsync(virtualModel, messages, "user", "high");
            var failed = new JsonObject
            {
                ["role"] = "assistant", ["content"] = new JsonArray(), ["api"] = large.Api, ["provider"] = large.Provider,
                ["model"] = large.Id, ["thinkingLevel"] = "high",
                ["usage"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["totalTokens"] = 0,
                    ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0 } },
                ["stopReason"] = "error", ["errorMessage"] = "overloaded_error", ["timestamp"] = 10,
            };
            var retry = await runtime.ResolveModelAsync(virtualModel, messages, "retry", "low", failed);
            var failedRoute = new JsonObject
            {
                ["role"] = "assistant", ["content"] = new JsonArray(), ["api"] = virtualModel.Api, ["provider"] = virtualModel.Provider,
                ["model"] = virtualModel.Id,
                ["usage"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["totalTokens"] = 0,
                    ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0 } },
                ["stopReason"] = "error", ["errorMessage"] = "router failed", ["timestamp"] = 11,
            };
            var retryAfterRouteFailure = await runtime.ResolveModelAsync(virtualModel, messages, "retry", "low", failedRoute);
            VirtualModelRoute smallRoute = r => Task.FromResult(new ModelRoute
            {
                Model = runtime.GetModel("faux", "small")!,
                ThinkingLevel = "low",
            });
            runtime.RegisterVirtualModel(new VirtualModelDefinition { Provider = "faux", Id = "auto", Name = "Auto", ThinkingLevels = ["low", "high"], Route = smallRoute });
            runtime.RegisterVirtualModel(new VirtualModelDefinition { Provider = "faux", Id = "fast", Name = "Fast", ThinkingLevels = ["low", "high"], Route = smallRoute });
            runtime.RegisterVirtualModel(new VirtualModelDefinition { Provider = "router", Id = "second", Name = "Second", ThinkingLevels = ["low", "high"], Route = smallRoute });
            var listFaux = new JsonArray(runtime.GetModels("faux").Select(m => (JsonNode?)m.Id).ToArray());
            var listRouter = new JsonArray(runtime.GetModels("router").Select(m => (JsonNode?)m.Id).ToArray());
            var availableFaux = new JsonArray(runtime.GetAvailable().Where(m => m.Provider == "faux").Select(m => (JsonNode?)m.Id).ToArray());
            var availableRouter = new JsonArray(runtime.GetAvailable().Where(m => m.Provider == "router").Select(m => (JsonNode?)m.Id).ToArray());
            var conflict = Attempt(() => runtime.RegisterVirtualModel(new VirtualModelDefinition
            {
                Provider = "faux", Id = "large", Name = "Auto", ThinkingLevels = ["low", "high"], Route = smallRoute,
            }));
            var fastResolution = await runtime.ResolveModelAsync(runtime.GetModel("faux", "fast")!, [], "user", "off");
            runtime.UnregisterVirtualModel("faux", "fast");
            runtime.UnregisterVirtualModel("router", "auto");
            var afterUnregisterFaux = new JsonArray(runtime.GetModels("faux").Select(m => (JsonNode?)m.Id).ToArray());
            var afterUnregisterRouter = new JsonArray(runtime.GetModels("router").Select(m => (JsonNode?)m.Id).ToArray());
            var badTargets = new JsonArray();
            foreach (var target in new[] { virtualModel, new ModelInfo
            {
                Id = "missing", Name = "faux", Api = "openai-completions", Provider = "faux",
                BaseUrl = "http://x", Reasoning = false, Input = ["text"], ContextWindow = 0, MaxTokens = 0, Cost = new ModelCost(),
            } })
            {
                runtime.RegisterVirtualModel(new VirtualModelDefinition
                {
                    Provider = "router", Id = "bad", Name = "Auto", ThinkingLevels = ["low", "high"],
                    Route = _ => Task.FromResult(new ModelRoute { Model = target, ThinkingLevel = "off" }),
                });
                try
                {
                    await runtime.ResolveModelAsync(runtime.GetModel("router", "bad")!, [], "user", "low");
                    badTargets.Add(new JsonObject { ["ok"] = true });
                }
                catch (Exception ex)
                {
                    badTargets.Add(new JsonObject { ["error"] = ex.Message });
                }
            }
            runtime.RegisterVirtualModel(new VirtualModelDefinition
            {
                Provider = "router", Id = "phased", Name = "Phased", ThinkingLevels = ["low", "high"],
                Route = r => MakeRoute("stateful", r),
            });
            var phased = runtime.GetModel("router", "phased")!;
            var beforeState = requests.Count;
            var s1 = await runtime.ResolveModelAsync(phased, [], "user", "low");
            var s2 = await runtime.ResolveModelAsync(phased, [], "continuation", "low", null, s1.State);
            var s3 = await runtime.ResolveModelAsync(phased, [], "direct", "low");
            var stateRequests = new JsonArray(requests.Skip(beforeState).Select(r => r!.DeepClone()).ToArray());
            var lookupLog = new List<string>();
            ModelInfo? GetModelLookup(string provider, string id)
            {
                lookupLog.Add($"{provider}/{id}");
                return runtime.GetModel(provider, id);
            }
            JsonObject MkAssistant(string provider, string id, JsonObject? extra = null)
            {
                var message = new JsonObject
                {
                    ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "ok" }),
                    ["api"] = provider == "router" ? "pi-virtual" : "openai-completions",
                    ["provider"] = provider, ["model"] = id, ["stopReason"] = "stop",
                    ["usage"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["totalTokens"] = 0,
                        ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0 } },
                    ["timestamp"] = 2,
                };
                if (extra is not null) foreach (var (k, v) in extra) message[k] = v?.DeepClone();
                return new JsonObject
                {
                    ["type"] = "message", ["id"] = $"{provider}-{id}", ["parentId"] = null,
                    ["timestamp"] = "2026-01-01T00:00:01.000Z", ["message"] = message,
                };
            }
            JsonObject Mc(string provider, string modelId, string id)
            {
                return new JsonObject
                {
                    ["type"] = "model_change", ["id"] = id, ["parentId"] = null,
                    ["timestamp"] = "2026-01-01T00:00:01.000Z", ["provider"] = provider, ["modelId"] = modelId,
                };
            }
            JsonObject SelJson((string Provider, string ModelId)? sel)
            {
                if (sel is null) return new JsonObject { ["selection"] = null, ["lookups"] = new JsonArray() };
                return new JsonObject
                {
                    ["selection"] = new JsonObject { ["provider"] = sel.Value.Provider, ["modelId"] = sel.Value.ModelId },
                    ["lookups"] = new JsonArray(lookupLog.Select(x => (JsonNode?)x).ToArray()),
                };
            }
            lookupLog.Clear();
            var branchPhysical = new List<JsonObject> { Mc("faux", "small", "m0") };
            for (var i = 0; i < 5; i++) { var a = MkAssistant("faux", "large"); a["id"] = $"a{i}"; branchPhysical.Add(a); }
            var selPhysical = SelJson(VirtualModels.GetBranchSelection(branchPhysical, GetModelLookup));
            lookupLog.Clear();
            var branchRouted = new List<JsonObject> { Mc("faux", "small", "m0"), MkAssistant("faux", "small"), Mc("router", "auto", "m-auto") };
            for (var i = 0; i < 5; i++) { var a = MkAssistant("faux", "large"); a["id"] = $"a{i}"; branchRouted.Add(a); }
            var selRouted = SelJson(VirtualModels.GetBranchSelection(branchRouted, GetModelLookup));
            lookupLog.Clear();
            var branchLast = new List<JsonObject> { Mc("router", "auto", "m0"), MkAssistant("faux", "small"), Mc("faux", "small", "m1") };
            var selLast = SelJson(VirtualModels.GetBranchSelection(branchLast, GetModelLookup));
            lookupLog.Clear();
            var branchLatest = new List<JsonObject>
            {
                MkAssistant("faux", "small"), MkAssistant("faux", "large"),
                MkAssistant("router", "auto", new JsonObject { ["stopReason"] = "error", ["errorMessage"] = "router failed" }),
            };
            var selLatest = SelJson(VirtualModels.GetBranchSelection(branchLatest, GetModelLookup));
            var stateBranch = new List<JsonObject>
            {
                new() { ["type"] = "custom", ["id"] = "c1", ["parentId"] = null, ["timestamp"] = "2026-01-01T00:00:01.000Z", ["customType"] = "pi.virtual-model-state",
                    ["data"] = new JsonObject { ["provider"] = "router", ["modelId"] = "auto", ["state"] = new JsonObject { ["phase"] = "plan" } } },
                new() { ["type"] = "custom", ["id"] = "c2", ["parentId"] = "c1", ["timestamp"] = "2026-01-01T00:00:02.000Z", ["customType"] = "other",
                    ["data"] = new JsonObject { ["provider"] = "router", ["modelId"] = "auto", ["state"] = new JsonObject { ["phase"] = "bad" } } },
                new() { ["type"] = "custom", ["id"] = "c3", ["parentId"] = "c2", ["timestamp"] = "2026-01-01T00:00:03.000Z", ["customType"] = "pi.virtual-model-state",
                    ["data"] = new JsonObject { ["provider"] = "router", ["modelId"] = "auto", ["state"] = new JsonObject { ["phase"] = "build", ["count"] = 2 } } },
                new() { ["type"] = "custom", ["id"] = "c4", ["parentId"] = "c3", ["timestamp"] = "2026-01-01T00:00:04.000Z", ["customType"] = "pi.virtual-model-state",
                    ["data"] = new JsonObject { ["provider"] = "router", ["modelId"] = "other", ["state"] = new JsonObject { ["phase"] = "wrong" } } },
            };
            var latestMsg = VirtualModels.FindLatestResponse(new List<JsonObject>
            {
                new() { ["role"] = "assistant", ["stopReason"] = "stop", ["model"] = "small" },
                new() { ["role"] = "assistant", ["stopReason"] = "error", ["model"] = "large" },
                new() { ["role"] = "assistant", ["stopReason"] = "aborted", ["model"] = "large" },
            });
            result = new JsonObject
            {
                ["scenario"] = new JsonObject
                {
                    ["modelInfo"] = modelInfo,
                    ["low"] = new JsonObject { ["model"] = new JsonObject { ["provider"] = low.Model.Provider, ["id"] = low.Model.Id }, ["thinkingLevel"] = low.ThinkingLevel, ["state"] = low.State?.DeepClone() },
                    ["high"] = new JsonObject { ["model"] = new JsonObject { ["provider"] = high.Model.Provider, ["id"] = high.Model.Id }, ["thinkingLevel"] = high.ThinkingLevel, ["state"] = high.State?.DeepClone() },
                    ["retry"] = new JsonObject { ["model"] = new JsonObject { ["provider"] = retry.Model.Provider, ["id"] = retry.Model.Id }, ["thinkingLevel"] = retry.ThinkingLevel },
                    ["retryAfterRouteFailure"] = new JsonObject { ["model"] = new JsonObject { ["provider"] = retryAfterRouteFailure.Model.Provider, ["id"] = retryAfterRouteFailure.Model.Id }, ["thinkingLevel"] = retryAfterRouteFailure.ThinkingLevel },
                    ["requests"] = requests.DeepClone(),
                    ["listFaux"] = listFaux,
                    ["listRouter"] = listRouter,
                    ["availableFaux"] = availableFaux,
                    ["availableRouter"] = availableRouter,
                    ["conflict"] = conflict,
                    ["fastResolution"] = new JsonObject { ["provider"] = fastResolution.Model.Provider, ["id"] = fastResolution.Model.Id, ["thinkingLevel"] = fastResolution.ThinkingLevel },
                    ["afterUnregisterFaux"] = afterUnregisterFaux,
                    ["afterUnregisterRouter"] = afterUnregisterRouter,
                    ["badTargets"] = badTargets,
                    ["state"] = new JsonObject
                    {
                        ["s1"] = new JsonObject { ["model"] = s1.Model.Id, ["thinkingLevel"] = s1.ThinkingLevel, ["state"] = s1.State?.DeepClone() },
                        ["s2"] = new JsonObject { ["model"] = s2.Model.Id, ["thinkingLevel"] = s2.ThinkingLevel, ["state"] = s2.State?.DeepClone() },
                        ["s3"] = new JsonObject { ["model"] = s3.Model.Id, ["thinkingLevel"] = s3.ThinkingLevel, ["state"] = s3.State?.DeepClone() },
                        ["stateRequests"] = stateRequests,
                    },
                    ["branchSelection"] = new JsonObject
                    {
                        ["physical"] = selPhysical,
                        ["routed"] = selRouted,
                        ["lastChangeNoResponses"] = selLast,
                        ["latestPhysical"] = selLatest,
                    },
                    ["virtualState"] = VirtualModels.GetVirtualModelState(stateBranch, "router", "auto")?.DeepClone(),
                    ["virtualStateMissing"] = VirtualModels.GetVirtualModelState(stateBranch, "router", "missing")?.DeepClone(),
                    ["isVirtual"] = new JsonObject { ["virtual"] = VirtualModels.IsVirtualModel(virtualModel), ["physical"] = VirtualModels.IsVirtualModel(runtime.GetModel("faux", "small")!) },
                    ["latestResponse"] = PiJson.Str(latestMsg, "model"),
                },
            };
            break;
        }
        case "session-cwd":
        {
            static JsonObject CwdIssueJson(SessionCwdIssue issue) => new()
            {
                ["sessionFile"] = issue.SessionFile,
                ["sessionCwd"] = issue.SessionCwd,
                ["fallbackCwd"] = issue.FallbackCwd,
            };
            static JsonObject CwdAttempt(Func<JsonObject> fn)
            {
                try { return fn(); }
                catch (MissingSessionCwdError ex)
                {
                    return new JsonObject
                    {
                        ["errorName"] = ex.ErrorName,
                        ["message"] = ex.Message,
                        ["issue"] = CwdIssueJson(ex.Issue),
                    };
                }
                catch (Exception ex)
                {
                    return new JsonObject { ["errorName"] = ex.GetType().Name, ["message"] = ex.Message };
                }
            }
            var outObj = new JsonObject();
            foreach (var c in (PiJson.Arr(input, "cases") ?? new JsonArray()).OfType<JsonObject>())
            {
                var op = PiJson.Str(c, "op") ?? "";
                JsonObject item;
                if (op is "issue" or "assert")
                {
                    var sessionFile = PiJson.Str(c, "sessionFile");
                    SessionManager sm;
                    if (!string.IsNullOrEmpty(sessionFile))
                    {
                        sm = SessionManager.Open(Path.GetFullPath(sessionFile));
                    }
                    else
                    {
                        var memCwd = Path.GetFullPath(PiJson.Str(c, "memoryCwd") ?? ".");
                        sm = SessionManager.InMemory(memCwd, null, []);
                    }
                    var fallback = Path.GetFullPath(PiJson.Str(c, "fallbackCwd") ?? ".");
                    if (op == "issue")
                    {
                        item = CwdAttempt(() =>
                        {
                            var issue = SessionCwd.GetMissingSessionCwdIssue(sm, fallback);
                            return new JsonObject { ["issue"] = issue is null ? null : CwdIssueJson(issue) };
                        });
                    }
                    else
                    {
                        item = CwdAttempt(() =>
                        {
                            SessionCwd.AssertSessionCwdExists(sm, fallback);
                            return new JsonObject { ["ok"] = true };
                        });
                    }
                }
                else if (op == "formatError")
                {
                    var issueObj = PiJson.Obj(c, "issue") ?? new JsonObject();
                    var issue = new SessionCwdIssue
                    {
                        SessionFile = PiJson.Str(issueObj, "sessionFile"),
                        SessionCwd = PiJson.Str(issueObj, "sessionCwd") ?? "",
                        FallbackCwd = PiJson.Str(issueObj, "fallbackCwd") ?? "",
                    };
                    item = CwdAttempt(() => new JsonObject { ["value"] = SessionCwd.FormatMissingSessionCwdError(issue) });
                }
                else if (op == "formatPrompt")
                {
                    var issueObj = PiJson.Obj(c, "issue") ?? new JsonObject();
                    var issue = new SessionCwdIssue
                    {
                        SessionFile = PiJson.Str(issueObj, "sessionFile"),
                        SessionCwd = PiJson.Str(issueObj, "sessionCwd") ?? "",
                        FallbackCwd = PiJson.Str(issueObj, "fallbackCwd") ?? "",
                    };
                    item = CwdAttempt(() => new JsonObject { ["value"] = SessionCwd.FormatMissingSessionCwdPrompt(issue) });
                }
                else if (op == "options")
                {
                    var issueObj = PiJson.Obj(c, "issue") ?? new JsonObject();
                    var issue = new SessionCwdIssue
                    {
                        SessionFile = PiJson.Str(issueObj, "sessionFile"),
                        SessionCwd = PiJson.Str(issueObj, "sessionCwd") ?? "",
                        FallbackCwd = PiJson.Str(issueObj, "fallbackCwd") ?? "",
                    };
                    item = CwdAttempt(() => new JsonObject
                    {
                        ["value"] = new JsonArray(SessionCwd.GetMissingSessionCwdOptions(issue)
                            .Select(o =>
                            {
                                var opt = new JsonObject { ["label"] = o.Label };
                                if (o.Value is not null) opt["value"] = o.Value;
                                return (JsonNode?)opt;
                            }).ToArray()),
                    });
                }
                else
                {
                    throw new InvalidOperationException($"unknown session-cwd op: {op}");
                }
                outObj[PiJson.Str(c, "name") ?? ""] = item;
            }
            result = outObj;
            break;
        }
        case "branch-summarization":
        {
            static JsonObject BranchAttempt(Func<JsonObject> fn)
            {
                try { return fn(); }
                catch (Exception ex) { return new JsonObject { ["error"] = ex.Message }; }
            }
            static JsonObject MkBranchUsage(JsonObject? u)
            {
                u ??= new JsonObject();
                var cost = PiJson.Obj(u, "cost")?.DeepClone() ?? new JsonObject
                {
                    ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0, ["total"] = 0,
                };
                return new JsonObject
                {
                    ["input"] = PiJson.Long(u, "input") ?? 0,
                    ["output"] = PiJson.Long(u, "output") ?? 0,
                    ["cacheRead"] = PiJson.Long(u, "cacheRead") ?? 0,
                    ["cacheWrite"] = PiJson.Long(u, "cacheWrite") ?? 0,
                    ["totalTokens"] = PiJson.Long(u, "totalTokens") ?? 0,
                    ["cost"] = cost,
                };
            }
            var outObj = new JsonObject();
            foreach (var c in (PiJson.Arr(input, "cases") ?? new JsonArray()).OfType<JsonObject>())
            {
                var op = PiJson.Str(c, "op") ?? "";
                JsonObject? item = null;
                if (op == "collect")
                {
                    var entries = (PiJson.Arr(c, "entries") ?? new JsonArray()).OfType<JsonObject>()
                        .Select(e => (JsonObject)e.DeepClone()).ToList();
                    var sm = SessionManager.InMemory("/tmp/branch-probe-cwd", null, entries);
                    item = BranchAttempt(() =>
                    {
                        var r = BranchSummarization.CollectEntriesForBranchSummary(sm, PiJson.Str(c, "oldLeafId"), PiJson.Str(c, "newLeafId"));
                        return new JsonObject
                        {
                            ["entries"] = new JsonArray(r.Entries.Select(e => (JsonNode?)PiJson.Str(e, "id")).ToArray()),
                            ["commonAncestorId"] = r.CommonAncestorId,
                        };
                    });
                }
                else if (op == "prepare")
                {
                    var entries = (PiJson.Arr(c, "entries") ?? new JsonArray()).OfType<JsonObject>()
                        .Select(e => (JsonObject)e.DeepClone()).ToList();
                    var budget = PiJson.Long(c, "tokenBudget") ?? 0;
                    item = BranchAttempt(() =>
                    {
                        var r = BranchSummarization.PrepareBranchEntries(entries, budget);
                        return new JsonObject
                        {
                            ["messages"] = new JsonArray(r.Messages.Select(m => (JsonNode?)m.DeepClone()).ToArray()),
                            ["totalTokens"] = r.TotalTokens,
                            ["fileOps"] = new JsonObject
                            {
                                ["read"] = new JsonArray(r.FileOps.Read.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)x).ToArray()),
                                ["written"] = new JsonArray(r.FileOps.Written.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)x).ToArray()),
                                ["edited"] = new JsonArray(r.FileOps.Edited.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?)x).ToArray()),
                            },
                        };
                    });
                }
                else if (op == "target")
                {
                    var entryObj = PiJson.Obj(c, "entry") ?? new JsonObject();
                    item = BranchAttempt(() =>
                    {
                        var r = AgentSession.ResolveTreeNavigationTarget(entryObj);
                        return new JsonObject { ["newLeafId"] = r.NewLeafId, ["editorText"] = r.EditorText };
                    });
                }
                else if (op == "generate")
                {
                    var modelObj = PiJson.Obj(c, "model") ?? new JsonObject();
                    var model = new ModelInfo
                    {
                        Id = PiJson.Str(modelObj, "id") ?? "test-model",
                        Name = PiJson.Str(modelObj, "name") ?? "Test Model",
                        Api = PiJson.Str(modelObj, "api") ?? "anthropic-messages",
                        Provider = PiJson.Str(modelObj, "provider") ?? "anthropic",
                        BaseUrl = PiJson.Str(modelObj, "baseUrl") ?? "https://api.anthropic.com",
                        Reasoning = PiJson.Bool(modelObj, "reasoning") ?? false,
                        Input = (PiJson.Arr(modelObj, "input") ?? new JsonArray()).OfType<JsonValue>()
                            .Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>().ToList(),
                        ContextWindow = (int)(PiJson.Long(modelObj, "contextWindow") ?? 200000),
                        MaxTokens = (int)(PiJson.Long(modelObj, "maxTokens") ?? 8192),
                    };
                    var entries = (PiJson.Arr(c, "entries") ?? new JsonArray()).OfType<JsonObject>()
                        .Select(e => (JsonObject)e.DeepClone()).ToList();
                    var spec = PiJson.Obj(c, "response") ?? new JsonObject { ["kind"] = "text", ["text"] = "summary" };
                    JsonObject? capture = null;
                    var streamCalls = 0;
                    async IAsyncEnumerable<ProviderEvent> StreamFn(
                        ModelInfo m, List<JsonObject> context, LlmRequestOptions requestOptions,
                        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
                    {
                        streamCalls++;
                        var sys = context.FirstOrDefault(x => PiJson.Str(x, "role") == "system");
                        var user = context.FirstOrDefault(x => PiJson.Str(x, "role") == "user");
                        var headersObj = new JsonObject();
                        if (requestOptions.Headers is not null)
                            foreach (var (k, v) in requestOptions.Headers) headersObj[k] = v;
                        var envObj = new JsonObject();
                        if (requestOptions.Env is not null)
                            foreach (var (k, v) in requestOptions.Env) envObj[k] = v;
                        var sid = requestOptions.SessionId;
                        var sidUuid = sid is not null && System.Text.RegularExpressions.Regex.IsMatch(
                            sid, "^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$");
                        capture = new JsonObject
                        {
                            ["model"] = new JsonObject { ["id"] = m.Id, ["provider"] = m.Provider, ["api"] = m.Api },
                            ["systemPrompt"] = sys is null ? "" : Transcript.ContentText(sys["content"], ""),
                            ["userPrompt"] = user is null ? "" : Transcript.ContentText(user["content"], ""),
                            ["options"] = new JsonObject
                            {
                                ["apiKey"] = requestOptions.ApiKey,
                                ["headers"] = requestOptions.Headers is null ? null : headersObj,
                                ["env"] = requestOptions.Env is null ? null : envObj,
                                ["cacheRetention"] = requestOptions.CacheRetention,
                                ["reasoning"] = requestOptions.Reasoning,
                                ["sessionIdIsUuid"] = sidUuid,
                                ["hasSignal"] = true,
                            },
                        };
                        var kind = PiJson.Str(spec, "kind") ?? "text";
                        var content = new JsonArray();
                        var stopReason = "stop";
                        string? errorMessage = null;
                        if (kind == "toolCall")
                        {
                            content.Add(new JsonObject
                            {
                                ["type"] = "toolCall", ["id"] = "tool-call-1", ["name"] = "read",
                                ["arguments"] = new JsonObject { ["path"] = "README.md" },
                            });
                            stopReason = "toolUse";
                        }
                        else if (kind == "error")
                        {
                            if (PiJson.Str(spec, "text") is { Length: > 0 } et)
                                content.Add(new JsonObject { ["type"] = "text", ["text"] = et });
                            stopReason = "error";
                            errorMessage = PiJson.Str(spec, "errorMessage") ?? "lost";
                        }
                        else if (kind == "length")
                        {
                            content.Add(new JsonObject { ["type"] = "text", ["text"] = PiJson.Str(spec, "text") ?? "partial" });
                            stopReason = "length";
                        }
                        else if (kind == "aborted")
                        {
                            stopReason = "aborted";
                        }
                        else
                        {
                            content.Add(new JsonObject { ["type"] = "text", ["text"] = PiJson.Str(spec, "text") ?? "summary" });
                        }
                        var message = new JsonObject
                        {
                            ["role"] = "assistant",
                            ["content"] = content,
                            ["api"] = model.Api,
                            ["provider"] = model.Provider,
                            ["model"] = model.Id,
                            ["usage"] = MkBranchUsage(PiJson.Obj(spec, "usage")),
                            ["stopReason"] = stopReason,
                            ["timestamp"] = 0,
                        };
                        if (errorMessage is not null) message["errorMessage"] = errorMessage;
                        yield return new ProviderEvent
                        {
                            Type = stopReason == "error" || kind == "aborted" && stopReason == "aborted" ? "error" : "done",
                            EventData = new JsonObject { ["type"] = stopReason == "error" ? "error" : "done", ["reason"] = stopReason },
                            Partial = (JsonObject)message.DeepClone(),
                            Final = message,
                        };
                        await Task.CompletedTask;
                    }
                    var headers = new Dictionary<string, string>();
                    if (PiJson.Obj(c, "headers") is { } hobj)
                        foreach (var (k, v) in hobj)
                            if (v is JsonValue hv && hv.TryGetValue<string>(out var hs)) headers[k] = hs;
                    var env = new Dictionary<string, string>();
                    if (PiJson.Obj(c, "env") is { } eobj)
                        foreach (var (k, v) in eobj)
                            if (v is JsonValue evv && evv.TryGetValue<string>(out var es)) env[k] = es;
                    try
                    {
                        var res = await BranchSummarization.GenerateBranchSummaryAsync(entries, new GenerateBranchSummaryOptions
                        {
                            Model = model,
                            ApiKey = PiJson.Str(c, "apiKey"),
                            Headers = PiJson.Obj(c, "headers") is null ? null : headers,
                            Env = PiJson.Obj(c, "env") is null ? null : env,
                            ThinkingLevel = PiJson.Str(c, "thinkingLevel"),
                            CustomInstructions = PiJson.Str(c, "customInstructions"),
                            ReplaceInstructions = PiJson.Bool(c, "replaceInstructions") ?? false,
                            ReserveTokens = (int)(PiJson.Long(c, "reserveTokens") ?? 16384),
                            StreamFn = StreamFn,
                        });
                        var genResult = new JsonObject();
                        if (res.Aborted) genResult["aborted"] = true;
                        else if (res.Error is not null) genResult["error"] = res.Error;
                        else
                        {
                            genResult["summary"] = res.Summary;
                            if (res.Usage is not null) genResult["usage"] = res.Usage.DeepClone();
                            if (res.ReadFiles is not null) genResult["readFiles"] = new JsonArray(res.ReadFiles.Select(x => (JsonNode?)x).ToArray());
                            if (res.ModifiedFiles is not null) genResult["modifiedFiles"] = new JsonArray(res.ModifiedFiles.Select(x => (JsonNode?)x).ToArray());
                        }
                        item = new JsonObject
                        {
                            ["result"] = genResult,
                            ["request"] = capture,
                            ["streamCalls"] = streamCalls,
                        };
                    }
                    catch (Exception ex)
                    {
                        item = new JsonObject { ["error"] = ex.Message };
                    }
                }
                else
                {
                    throw new InvalidOperationException($"unknown branch-summarization op: {op}");
                }
                outObj[PiJson.Str(c, "name") ?? ""] = item;
            }
            result = outObj;
            break;
        }
        case "constrained-sampling":
        {
            static JsonObject CaseRun(Func<JsonObject> fn)
            {
                try { return fn(); }
                catch (Exception ex) { return new JsonObject { ["error"] = ex.Message }; }
            }
            var outObj = new JsonObject();
            foreach (var c in (PiJson.Arr(input, "cases") ?? new JsonArray()).OfType<JsonObject>())
            {
                var op = PiJson.Str(c, "op") ?? "";
                JsonObject item;
                if (op == "makeStrict")
                {
                    var unsupportedKeys = (PiJson.Arr(c, "unsupportedKeys") ?? new JsonArray())
                        .OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>().ToHashSet();
                    Func<string, JsonNode?, bool>? pred = c.ContainsKey("unsupportedKeys") ? (k, _) => unsupportedKeys.Contains(k) : null;
                    item = CaseRun(() => new JsonObject { ["schema"] = ConstrainedSampling.MakeStrictSchema(c["schema"], pred) });
                }
                else if (op == "prefers")
                {
                    item = new JsonObject { ["value"] = ConstrainedSampling.PrefersStrict(PiJson.Obj(c, "tool")!) };
                }
                else if (op == "getParams")
                {
                    var strict = c["strict"] is JsonValue sv && sv.TryGetValue<bool>(out var sb) ? (bool?)sb : null;
                    item = CaseRun(() => new JsonObject { ["schema"] = ConstrainedSampling.GetJsonSchemaParameters(PiJson.Obj(c, "tool")!, strict)?.DeepClone() });
                }
                else if (op == "resolveStrict")
                {
                    var unsupportedKeys = (PiJson.Arr(c, "unsupportedKeys") ?? new JsonArray())
                        .OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>().ToHashSet();
                    Func<string, JsonNode?, bool>? pred = c.ContainsKey("unsupportedKeys") ? (k, _) => unsupportedKeys.Contains(k) : null;
                    var supports = c["supports"] is JsonValue bv && bv.TryGetValue<bool>(out var b) && b;
                    item = CaseRun(() =>
                    {
                        var value = ConstrainedSampling.ResolveJsonSchemaStrict(PiJson.Obj(c, "tool")!, supports, pred);
                        return new JsonObject { ["value"] = value is null ? null : JsonValue.Create(value.Value) };
                    });
                }
                else if (op == "resolveGrammar")
                {
                    var supports = c["supports"] is JsonValue bv && bv.TryGetValue<bool>(out var b) && b;
                    item = CaseRun(() =>
                    {
                        var grammar = ConstrainedSampling.ResolveGrammar(PiJson.Obj(c, "tool")!, supports);
                        return new JsonObject
                        {
                            ["value"] = grammar is null ? null : new JsonObject
                            {
                                ["format"] = grammar.Format,
                                ["definition"] = grammar.Definition,
                                ["inputProperty"] = grammar.InputProperty,
                            },
                        };
                    });
                }
                else if (op == "grammarProperties")
                {
                    var supports = c["supports"] is JsonValue bv && bv.TryGetValue<bool>(out var b) && b;
                    var tools = (PiJson.Arr(c, "tools") ?? new JsonArray()).OfType<JsonObject>().ToList();
                    item = CaseRun(() =>
                    {
                        var map = new JsonObject();
                        foreach (var (k, v) in ConstrainedSampling.GrammarInputProperties(tools, supports)) map[k] = v;
                        return new JsonObject { ["value"] = map };
                    });
                }
                else if (op == "grammarInput")
                {
                    item = CaseRun(() =>
                    {
                        var value = ConstrainedSampling.GetGrammarToolInput(
                            PiJson.Str(c, "toolName") ?? "",
                            PiJson.Obj(c, "arguments") ?? new JsonObject(),
                            PiJson.Str(c, "prop") ?? "");
                        return new JsonObject { ["value"] = value };
                    });
                }
                else if (op == "responsesTools")
                {
                    var options = PiJson.Obj(c, "options") ?? new JsonObject();
                    bool? defaultStrict = options["strict"] is JsonValue sv2 && sv2.TryGetValue<bool>(out var sb2) ? sb2 : null;
                    var supportsStrict = PiJson.Bool(options, "supportsStrictMode") ?? true;
                    var supportsGrammar = PiJson.Bool(options, "supportsOpenAIGrammarTools") ?? false;
                    var toolSearchResult = PiJson.Bool(options, "toolSearchResult") ?? false;
                    var tools = (PiJson.Arr(c, "tools") ?? new JsonArray()).OfType<JsonObject>().ToList();
                    item = CaseRun(() => new JsonObject
                    {
                        ["value"] = OpenAiResponsesClient.ConvertTools(tools, supportsStrict, supportsGrammar, defaultStrict, toolSearchResult),
                    });
                }
                else if (op == "responsesMessages")
                {
                    var modelObj = PiJson.Obj(c, "model") ?? new JsonObject();
                    var model = new ModelInfo
                    {
                        Id = PiJson.Str(modelObj, "id") ?? "gpt-test",
                        Name = PiJson.Str(modelObj, "name") ?? "GPT Test",
                        Api = PiJson.Str(modelObj, "api") ?? "openai-responses",
                        Provider = PiJson.Str(modelObj, "provider") ?? "openai",
                        BaseUrl = PiJson.Str(modelObj, "baseUrl") ?? "https://api.openai.com/v1",
                        Reasoning = PiJson.Bool(modelObj, "reasoning") ?? false,
                        Input = (PiJson.Arr(modelObj, "input") ?? new JsonArray()).OfType<JsonValue>()
                            .Select(v => v.TryGetValue<string>(out var s) ? s : null).Where(s => s is not null).Cast<string>().ToList(),
                    };
                    var messages = (PiJson.Arr(c, "messages") ?? new JsonArray()).OfType<JsonObject>()
                        .Select(m => (JsonObject)m.DeepClone()).ToList();
                    var compat = new ResponsesCompat
                    {
                        SupportsDeveloperRole = true,
                        SupportsMidConvoSystemMessages = PiJson.Bool(c, "supportsMidConvoSystemMessages") ?? false,
                    };
                    var grammarMap = new Dictionary<string, string>();
                    if (PiJson.Obj(c, "grammarToolInputProperties") is { } gm)
                        foreach (var (k, v) in gm)
                            if (v is JsonValue vv && vv.TryGetValue<string>(out var vs)) grammarMap[k] = vs;
                    item = CaseRun(() => new JsonObject
                    {
                        ["value"] = OpenAiResponsesClient.ConvertInput(model, messages, new LlmRequestOptions(), compat, grammarMap),
                    });
                }
                else if (op == "grammarStream")
                {
                    var buffer = new GrammarToolInputJsonBuffer();
                    var prop = PiJson.Str(c, "prop") ?? "";
                    var results = new JsonArray();
                    foreach (var step in (PiJson.Arr(c, "steps") ?? new JsonArray()).OfType<JsonObject>())
                    {
                        var stepOp = PiJson.Str(step, "op") ?? "";
                        JsonObject r;
                        try
                        {
                            if (stepOp == "append")
                            {
                                var value = ConstrainedSampling.AppendGrammarInputDelta(buffer, prop, PiJson.Str(step, "delta") ?? "");
                                r = new JsonObject { ["value"] = value };
                            }
                            else
                            {
                                var hasFinal = step.ContainsKey("final");
                                var final = hasFinal && step["final"] is JsonValue fv && fv.TryGetValue<string>(out var fs) ? fs : null;
                                var value = ConstrainedSampling.CloseGrammarInputJson(buffer, prop, hasFinal ? final : null);
                                r = new JsonObject { ["value"] = value };
                            }
                        }
                        catch (Exception ex)
                        {
                            r = new JsonObject { ["error"] = ex.Message };
                        }
                        results.Add(r);
                    }
                    item = new JsonObject
                    {
                        ["results"] = results,
                        ["state"] = new JsonObject
                        {
                            ["input"] = buffer.Input,
                            ["started"] = buffer.Started,
                            ["closed"] = buffer.Closed,
                        },
                    };
                }
                else
                {
                    throw new InvalidOperationException($"unknown constrained-sampling op: {op}");
                }
                outObj[PiJson.Str(c, "name") ?? ""] = item;
            }
            result = outObj;
            break;
        }
        case "themes":
        {
            var changeCount = 0;
            InteractiveThemeController? controller = null;
            ProbeThemeUi? fakeUi = null;
            SettingsManager? controllerSettings = null;
            var agentDirPath = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR") ?? PiPaths.GetAgentDir();
            static double Round9(double n, int digits = 9)
            {
                if (double.IsNaN(n) || double.IsInfinity(n)) return n;
                var m = Math.Pow(10, digits);
                return Math.Floor(n * m + 0.5) / m;
            }
            static JsonObject ColorJson(Color c)
            {
                if (c.Kind == ColorKind.Indexed)
                    return new JsonObject { ["kind"] = "indexed", ["index"] = c.Index };
                if (c.Kind == ColorKind.Rgb)
                    return new JsonObject { ["kind"] = "rgb", ["r"] = Round9(c.R), ["g"] = Round9(c.G), ["b"] = Round9(c.B) };
                return new JsonObject { ["kind"] = "oklch", ["l"] = Round9(c.L), ["c"] = Round9(c.C), ["h"] = Round9(c.H) };
            }
            static Color ParseColorNode(JsonNode? node)
            {
                if (node is JsonValue v)
                {
                    if (v.TryGetValue<string>(out var s)) return ThemeColors.ParseColor(s);
                    if (v.TryGetValue<double>(out var d)) return ThemeColors.ParseColor(d);
                    if (v.TryGetValue<long>(out var l)) return ThemeColors.ParseColor(l);
                }
                throw new InvalidOperationException("Invalid color value");
            }
            static RgbColor HexToRgb(string hex) => ThemeColors.ColorToRgb(ThemeColors.ParseColor(hex));
            static RgbColor? ReadRgbNode(JsonNode? node)
            {
                if (node is null) return null;
                if (node is JsonValue v && v.TryGetValue<string>(out var s)) return HexToRgb(s);
                if (node is JsonObject o)
                    return new RgbColor(
                        PiJson.Double(o, "r") ?? 0,
                        PiJson.Double(o, "g") ?? 0,
                        PiJson.Double(o, "b") ?? 0);
                return null;
            }
            TerminalColors ReadTerminalColors(JsonNode? node)
            {
                var colors = new TerminalColors();
                if (node is not JsonObject o) return colors;
                if (o.TryGetPropertyValue("foreground", out var fg) && fg is not null) colors.Foreground = ReadRgbNode(fg);
                if (o.TryGetPropertyValue("background", out var bg) && bg is not null) colors.Background = ReadRgbNode(bg);
                if (o.TryGetPropertyValue("palette", out var pal) && pal is JsonArray pa)
                    colors.Palette = pa.Select(ReadRgbNode).Where(x => x is not null).Select(x => x!.Value).ToArray();
                return colors;
            }
            static JsonObject? ExportColorsJson(ThemeExportColors r)
            {
                var o = new JsonObject();
                if (r.PageBg is not null) o["pageBg"] = r.PageBg;
                if (r.CardBg is not null) o["cardBg"] = r.CardBg;
                if (r.InfoBg is not null) o["infoBg"] = r.InfoBg;
                return o;
            }
            static JsonObject ThemeSummary(Theme t)
            {
                var colors = new JsonObject();
                var fgAnsi = new JsonObject();
                var bgAnsi = new JsonObject();
                foreach (var descriptor in ThemeTokens.All)
                {
                    colors[descriptor.Name] = ThemeColors.ColorToHex(t.Colors[descriptor.Name]);
                    if (descriptor.Slot == "foreground") fgAnsi[descriptor.Name] = t.GetFgAnsi(descriptor.Name);
                    else bgAnsi[descriptor.Name] = t.GetBgAnsi(descriptor.Name);
                }
                return new JsonObject
                {
                    ["name"] = t.Name,
                    ["sourcePath"] = t.SourcePath,
                    ["appearance"] = t.Appearance,
                    ["colorMode"] = t.GetColorMode(),
                    ["colors"] = colors,
                    ["fgAnsi"] = fgAnsi,
                    ["bgAnsi"] = bgAnsi,
                };
            }
            static JsonObject? AttemptValue(Func<JsonNode?> fn)
            {
                try { return new JsonObject { ["value"] = fn() }; }
                catch (Exception ex) { return new JsonObject { ["error"] = ex.Message }; }
            }
            async Task<JsonObject?> AttemptAsync(Func<Task<JsonNode?>> fn)
            {
                try { return new JsonObject { ["value"] = await fn() }; }
                catch (Exception ex) { return new JsonObject { ["error"] = ex.Message }; }
            }
            JsonNode? RunLifecycleCommand(JsonObject cmd)
            {
                var name = PiJson.Str(cmd, "cmd") ?? "";
                switch (name)
                {
                    case "setValidator":
                        ThemeLibrary.SetThemeJsonValidator(PiJson.Bool(cmd, "enabled") == false ? null : (label, json) => ThemeSchema.Validate(label, json));
                        return null;
                    case "setCapabilities":
                        TerminalImage.SetCapabilities(new TerminalCapabilities { Images = null, TrueColor = PiJson.Bool(cmd, "trueColor") == true, Hyperlinks = false });
                        return null;
                    case "resetCapabilities":
                        TerminalImage.ResetCapabilitiesCache();
                        return null;
                    case "setTerminalColors":
                        ThemeLibrary.SetTerminalColors(ReadTerminalColors(cmd["colors"]));
                        return null;
                    case "setTerminalColorScheme":
                        ThemeLibrary.SetTerminalColorScheme(PiJson.Str(cmd, "scheme"));
                        return null;
                    case "markPending":
                        ThemeLibrary.MarkTerminalColorsPending();
                        return null;
                    case "setRegisteredThemes":
                    {
                        var themes = new List<Theme>();
                        foreach (var pNode in PiJson.Arr(cmd, "paths") ?? new JsonArray())
                        {
                            var rel = pNode is JsonValue v && v.TryGetValue<string>(out var ps) ? ps : "";
                            themes.Add(ThemeLibrary.LoadThemeFromPath(Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), rel))));
                        }
                        ThemeLibrary.SetRegisteredThemes(themes);
                        return null;
                    }
                    case "onThemeChange":
                        ThemeLibrary.OnThemeChange(() => changeCount++);
                        return null;
                    case "initTheme":
                        ThemeLibrary.InitTheme(PiJson.Str(cmd, "name"), false);
                        return null;
                    case "setTheme":
                    {
                        var r = ThemeLibrary.SetTheme(PiJson.Str(cmd, "name") ?? "", false);
                        var o = new JsonObject { ["success"] = r.Success };
                        if (r.Error is not null) o["error"] = r.Error;
                        return o;
                    }
                    case "setThemeInstance":
                    {
                        var rel = PiJson.Str(cmd, "path") ?? "";
                        var t = ThemeLibrary.LoadThemeFromPath(Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), rel)));
                        ThemeLibrary.SetThemeInstance(t);
                        return null;
                    }
                    case "stopThemeWatcher":
                        ThemeLibrary.StopThemeWatcher();
                        return null;
                    case "getThemeByName":
                    {
                        var t = ThemeLibrary.GetThemeByName(PiJson.Str(cmd, "name") ?? "");
                        return t is null ? null : ThemeSummary(t);
                    }
                    case "loadThemeFromPath":
                    {
                        var rel = PiJson.Str(cmd, "path") ?? "";
                        var t = ThemeLibrary.LoadThemeFromPath(Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), rel)), PiJson.Str(cmd, "mode"));
                        return ThemeSummary(t);
                    }
                    case "getResolvedThemeColors":
                    {
                        var o = new JsonObject();
                        foreach (var (k, v) in ThemeLibrary.GetResolvedThemeColors(PiJson.Str(cmd, "name")))
                            o[k] = v;
                        return o;
                    }
                    case "isLightTheme":
                        return ThemeLibrary.IsLightTheme(PiJson.Str(cmd, "name"));
                    case "getThemeExportColors":
                        return ExportColorsJson(ThemeLibrary.GetThemeExportColors(PiJson.Str(cmd, "name")));
                    case "availableThemes":
                    {
                        var themes = new JsonArray(ThemeLibrary.GetAvailableThemes().Select(t => (JsonNode?)JsonValue.Create(t)).ToArray());
                        var withPaths = new JsonArray(ThemeLibrary.GetAvailableThemesWithPaths()
                            .Select(t => (JsonNode?)new JsonObject { ["name"] = t.Name, ["path"] = t.Path }).ToArray());
                        return new JsonObject { ["themes"] = themes, ["withPaths"] = withPaths };
                    }
                    case "currentTheme":
                    {
                        var t = ThemeLibrary.RequireTheme();
                        return new JsonObject
                        {
                            ["initialized"] = true,
                            ["name"] = t.Name,
                            ["appearance"] = t.Appearance,
                            ["colorMode"] = t.GetColorMode(),
                            ["errorFg"] = t.GetFgAnsi("error"),
                            ["style"] = t.Style("x", new ThemeStyle { Fg = "muted" }),
                        };
                    }
                    case "currentThemeUninitialized":
                    {
                        try
                        {
                            var t = ThemeLibrary.RequireTheme();
                            return new JsonObject { ["initialized"] = true, ["name"] = t.Name };
                        }
                        catch (Exception ex)
                        {
                            return new JsonObject { ["initialized"] = false, ["error"] = ex.Message };
                        }
                    }
                    case "getTerminalTheme":
                        return ThemeLibrary.GetTerminalTheme();
                    case "changeCount":
                        return changeCount;
                    default:
                        throw new InvalidOperationException($"unknown theme lifecycle command: {name}");
                }
            }
            async Task<JsonNode?> RunControllerCommand(JsonObject cmd)
            {
                var name = PiJson.Str(cmd, "cmd") ?? "";
                switch (name)
                {
                    case "create":
                    {
                        controllerSettings = SettingsManager.Create(Directory.GetCurrentDirectory(), agentDirPath, projectTrusted: true);
                        fakeUi = new ProbeThemeUi();
                        var ui = fakeUi;
                        controller = new InteractiveThemeController(
                            ui,
                            () => controllerSettings,
                            message => ui.Errors.Add(message),
                            () => ui.ChangedCount++,
                            PiJson.Str(cmd, "initialThemeSetting"));
                        return null;
                    }
                    case "setQueryMode":
                        fakeUi!.QueryMode = PiJson.Str(cmd, "mode") ?? "resolve";
                        fakeUi.QueryColors = ReadTerminalColors(cmd["colors"]);
                        return null;
                    case "resolveQuery":
                        fakeUi!.ResolveQuery(ReadTerminalColors(cmd["colors"]));
                        return null;
                    case "rejectQuery":
                        fakeUi!.RejectQuery();
                        return null;
                    case "flush":
                        await Task.Delay(5);
                        return null;
                    case "lateReply":
                        fakeUi!.LateReply?.Invoke(ReadTerminalColors(cmd["colors"]));
                        return null;
                    case "applyFromSettings":
                        controller!.ApplyFromSettings();
                        return null;
                    case "waitForTerminalColors":
                        await controller!.WaitForTerminalColors();
                        return null;
                    case "setThemeName":
                    {
                        var r = controller!.SetThemeName(PiJson.Str(cmd, "name") ?? "", PiJson.Bool(cmd, "showError") == true);
                        var o = new JsonObject { ["success"] = r.Success };
                        if (r.Error is not null) o["error"] = r.Error;
                        return o;
                    }
                    case "setThemeSetting":
                        controller!.SetThemeSetting(PiJson.Str(cmd, "setting") ?? "");
                        return null;
                    case "setThemeInstance":
                    {
                        var rel = PiJson.Str(cmd, "path") ?? "";
                        var t = ThemeLibrary.LoadThemeFromPath(Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), rel)));
                        var r = controller!.SetThemeInstance(t);
                        return new JsonObject { ["success"] = r.Success };
                    }
                    case "preview":
                        controller!.Preview(PiJson.Str(cmd, "name") ?? "");
                        return null;
                    case "disableAutoSync":
                        controller!.DisableAutoSync();
                        return null;
                    case "dispose":
                        controller!.Dispose();
                        return null;
                    case "rebindTui":
                        controller!.RebindTui();
                        return null;
                    case "emitScheme":
                        foreach (var listener in fakeUi!.Listeners.ToArray()) listener(PiJson.Str(cmd, "scheme") ?? "dark");
                        return null;
                    case "snapshot":
                    {
                        var t = ThemeLibrary.RequireTheme();
                        var kind = t.Colors["error"].Kind switch
                        {
                            ColorKind.Indexed => "indexed",
                            ColorKind.Rgb => "rgb",
                            _ => "oklch",
                        };
                        return new JsonObject
                        {
                            ["themeName"] = t.Name,
                            ["appearance"] = t.Appearance,
                            ["colorMode"] = t.GetColorMode(),
                            ["errorFg"] = t.GetFgAnsi("error"),
                            ["errorColorKind"] = kind,
                            ["selection"] = controller!.GetThemeSelection(),
                            ["terminalTheme"] = controller.GetTerminalTheme(),
                            ["notifications"] = new JsonArray(fakeUi!.Notifications.Select(b => (JsonNode?)JsonValue.Create(b)).ToArray()),
                            ["unsubscribeCount"] = fakeUi.UnsubscribeCount,
                            ["invalidateCount"] = fakeUi.InvalidateCount,
                            ["renderCount"] = fakeUi.RenderCount,
                            ["queryCount"] = fakeUi.QueryCount,
                            ["changedCount"] = fakeUi.ChangedCount,
                            ["errors"] = new JsonArray(fakeUi.Errors.Select(e => (JsonNode?)JsonValue.Create(e)).ToArray()),
                        };
                    }
                    default:
                        throw new InvalidOperationException($"unknown theme controller command: {name}");
                }
            }
            JsonNode? RunOp(JsonObject op)
            {
                var kind = PiJson.Str(op, "op") ?? "";
                switch (kind)
                {
                    case "parseColor":
                        return ColorJson(ParseColorNode(op["value"]));
                    case "colorInfo":
                    {
                        var c = ParseColorNode(op["value"]);
                        var rgb = ThemeColors.ColorToRgb(c);
                        var oklch = ThemeColors.ColorToOklch(c);
                        var okhsl = ThemeColors.ColorToOkhsl(c);
                        return new JsonObject
                        {
                            ["color"] = ColorJson(c),
                            ["rgb"] = new JsonObject { ["r"] = Round9(rgb.R), ["g"] = Round9(rgb.G), ["b"] = Round9(rgb.B) },
                            ["hex"] = ThemeColors.ColorToHex(c),
                            ["oklch"] = new JsonObject { ["l"] = Round9(oklch.L), ["c"] = Round9(oklch.C), ["h"] = Round9(oklch.H) },
                            ["okhsl"] = new JsonObject { ["h"] = Round9(okhsl.H), ["s"] = Round9(okhsl.S), ["l"] = Round9(okhsl.L) },
                        };
                    }
                    case "ansi":
                    {
                        var c = ParseColorNode(op["value"]);
                        var mode = PiJson.Str(op, "mode") ?? "truecolor";
                        return new JsonObject { ["fg"] = ThemeColors.ForegroundAnsi(c, mode), ["bg"] = ThemeColors.BackgroundAnsi(c, mode) };
                    }
                    case "mix":
                    {
                        var a = ParseColorNode(op["first"]);
                        var b = ParseColorNode(op["second"]);
                        var amount = PiJson.Double(op, "amount") ?? 0;
                        var space = PiJson.Str(op, "space") ?? "oklch";
                        var c = ThemeColors.MixColors(a, b, amount, srgb: space == "srgb");
                        return new JsonObject { ["color"] = ColorJson(c), ["hex"] = ThemeColors.ColorToHex(c) };
                    }
                    case "style":
                    {
                        Color? fg = op.TryGetPropertyValue("fg", out var fgNode) && fgNode is not null ? ParseColorNode(fgNode) : null;
                        Color? bg = op.TryGetPropertyValue("bg", out var bgNode) && bgNode is not null ? ParseColorNode(bgNode) : null;
                        var options = PiJson.Obj(op, "options");
                        var attrs = new TextAttributes
                        {
                            Bold = PiJson.Bool(options, "bold") == true,
                            Dim = PiJson.Bool(options, "dim") == true,
                            Italic = PiJson.Bool(options, "italic") == true,
                            Underline = PiJson.Bool(options, "underline") == true,
                            Inverse = PiJson.Bool(options, "inverse") == true,
                            Strikethrough = PiJson.Bool(options, "strikethrough") == true,
                        };
                        return ThemeColors.StyleText(PiJson.Str(op, "text") ?? "", fg, bg, attrs, PiJson.Str(op, "mode") ?? "truecolor");
                    }
                    case "system":
                    {
                        var inp = PiJson.Obj(op, "input") ?? new JsonObject();
                        var fgNode = inp["foreground"];
                        var bgNode = inp["background"];
                        var paletteNode = inp["palette"] as JsonArray;
                        var result = ThemeSystem.GenerateSystemThemeColors(new SystemThemeInput
                        {
                            Foreground = fgNode is JsonValue fv && fv.TryGetValue<string>(out var fgs) ? HexToRgb(fgs) : null,
                            Background = bgNode is JsonValue bv && bv.TryGetValue<string>(out var bgs) ? HexToRgb(bgs) : null,
                            Palette = paletteNode?.OfType<JsonValue>().Select(v => HexToRgb(v.GetValue<string>())).ToArray(),
                            Saturation = PiJson.Double(inp, "saturation"),
                            AppearanceHint = PiJson.Str(inp, "appearanceHint"),
                        });
                        var colorsOut = new JsonObject();
                        foreach (var (token, value) in result.Colors)
                            colorsOut[token] = value.IsNumber ? JsonValue.Create(value.NumberValue!.Value) : JsonValue.Create(value.StringValue ?? "");
                        var outObj = new JsonObject
                        {
                            ["colors"] = colorsOut,
                            ["dim"] = new JsonArray(result.Dim.Select(d => (JsonNode?)JsonValue.Create(d)).ToArray()),
                        };
                        if (result.Appearance is not null) outObj["appearance"] = result.Appearance;
                        return outObj;
                    }
                    case "wcag":
                    {
                        var a = HexToRgb(PiJson.Str(op, "a") ?? "#000");
                        var b = HexToRgb(PiJson.Str(op, "b") ?? "#000");
                        return new JsonObject
                        {
                            ["luminance"] = Round9(ThemeSystem.RelativeLuminance(a), 12),
                            ["contrast"] = Round9(ThemeSystem.WcagContrast(a, b), 12),
                        };
                    }
                    case "terminalAppearance":
                    {
                        var bg = HexToRgb(PiJson.Str(op, "background") ?? "#000");
                        var fg = PiJson.Str(op, "foreground") is { } fgs ? HexToRgb(fgs) : (RgbColor?)null;
                        return ThemeSystem.TerminalAppearance(bg, fg);
                    }
                    case "detectTheme":
                    {
                        var colorsObj = PiJson.Obj(op, "colors");
                        var colors = new TerminalColors();
                        if (colorsObj?["foreground"] is JsonValue fgv && fgv.TryGetValue<string>(out var fgs)) colors.Foreground = HexToRgb(fgs);
                        if (colorsObj?["background"] is JsonValue bgv && bgv.TryGetValue<string>(out var bgs)) colors.Background = HexToRgb(bgs);
                        var envObj = PiJson.Obj(op, "env");
                        Dictionary<string, string?>? env = null;
                        if (envObj is not null)
                        {
                            env = new Dictionary<string, string?>();
                            foreach (var (k, v) in envObj)
                                env[k] = v is JsonValue vv && vv.TryGetValue<string>(out var vs) ? vs : null;
                        }
                        return new JsonObject
                        {
                            ["detectColorFgBg"] = ThemeLibrary.DetectColorFgBgTheme(env),
                            ["detectTerminal"] = ThemeLibrary.DetectTerminalTheme(colors, PiJson.Str(op, "reportedScheme"), env),
                        };
                    }
                    case "autoTheme":
                    {
                        var setting = PiJson.Str(op, "setting");
                        var auto = ThemeLibrary.ParseAutoThemeSetting(setting);
                        var resolved = ThemeLibrary.ResolveThemeSetting(setting, PiJson.Str(op, "terminalTheme") ?? "dark");
                        return new JsonObject
                        {
                            ["auto"] = auto is null ? null : new JsonObject { ["lightTheme"] = auto.LightTheme, ["darkTheme"] = auto.DarkTheme },
                            ["resolved"] = resolved,
                        };
                    }
                    case "schema":
                    {
                        var validated = ThemeSchema.Validate(PiJson.Str(op, "label") ?? "theme", op["json"]);
                        var name = validated is JsonObject vo && vo["name"] is JsonValue nv && nv.TryGetValue<string>(out var ns) ? ns : null;
                        return new JsonObject { ["name"] = name };
                    }
                    case "parseOsc":
                    {
                        var r = TerminalColorResponses.ParseOscColorResponse(PiJson.Str(op, "data") ?? "");
                        if (r is null) return null;
                        return new JsonObject
                        {
                            ["target"] = r.Target switch
                            {
                                string s => JsonValue.Create(s),
                                int i => JsonValue.Create(i),
                                _ => null,
                            },
                            ["rgb"] = r.Rgb is { } rgb
                                ? new JsonObject { ["r"] = rgb.R, ["g"] = rgb.G, ["b"] = rgb.B }
                                : null,
                        };
                    }
                    case "parseScheme":
                        return TerminalColorResponses.ParseTerminalColorSchemeReport(PiJson.Str(op, "data") ?? "");
                    case "themeLifecycle":
                    {
                        var results = new JsonArray();
                        foreach (var cmd in (PiJson.Arr(op, "commands") ?? new JsonArray()).OfType<JsonObject>())
                            results.Add(AttemptValue(() => RunLifecycleCommand(cmd)));
                        return new JsonObject { ["results"] = results };
                    }
                    case "resourceLoader":
                    {
                        var projectTrusted = PiJson.Bool(op, "projectTrusted") != false;
                        var envObj = PiJson.Obj(op, "env");
                        var oldEnv = new Dictionary<string, string?>();
                        if (envObj is not null)
                        {
                            foreach (var (k, v) in envObj)
                            {
                                oldEnv[k] = Environment.GetEnvironmentVariable(k);
                                Environment.SetEnvironmentVariable(k, v is JsonValue vv && vv.TryGetValue<string>(out var vs) ? vs : v?.ToJsonString().Trim('"'));
                            }
                        }
                        try
                        {
                            var settingsManager = SettingsManager.Create(Directory.GetCurrentDirectory(), agentDirPath, projectTrusted);
                            var additional = (PiJson.Arr(op, "additionalThemePaths") ?? new JsonArray())
                                .OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null)
                                .Where(s => s is not null).Cast<string>().ToList();
                            var loader = new ResourceLoader(new ResourceLoaderOptions
                            {
                                Cwd = Directory.GetCurrentDirectory(),
                                AgentDir = agentDirPath,
                                ProjectTrusted = projectTrusted,
                                NoContextFiles = true,
                                NoSkills = true,
                                NoPromptTemplates = true,
                                NoThemes = PiJson.Bool(op, "noThemes") == true,
                                AdditionalThemePaths = additional,
                                SettingsManager = settingsManager,
                            });
                            var themesArr = new JsonArray(loader.Themes.Select(t => (JsonNode?)new JsonObject
                            {
                                ["name"] = t.Name,
                                ["path"] = t.SourcePath,
                                ["colorMode"] = t.GetColorMode(),
                                ["appearance"] = t.Appearance,
                            }).ToArray());
                            var diagArr = new JsonArray(loader.ThemeDiagnostics.Select(d => (JsonNode?)d.ToJson()).ToArray());
                            var settingsOut = new JsonObject
                            {
                                ["themeSetting"] = settingsManager.GetThemeSetting(),
                                ["theme"] = settingsManager.GetTheme(),
                                ["themePaths"] = new JsonArray(settingsManager.GetThemePaths().Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
                            };
                            return new JsonObject
                            {
                                ["themes"] = themesArr,
                                ["diagnostics"] = diagArr,
                                ["settings"] = settingsOut,
                            };
                        }
                        finally
                        {
                            foreach (var (k, v) in oldEnv) Environment.SetEnvironmentVariable(k, v);
                        }
                    }
                    case "controller":
                    {
                        var results = new JsonArray();
                        foreach (var cmd in (PiJson.Arr(op, "commands") ?? new JsonArray()).OfType<JsonObject>())
                        {
                            // Preserve completion order; controller commands script async query resolution.
                            var attemptTask = AttemptAsync(async () => await RunControllerCommand(cmd));
                            results.Add(attemptTask.GetAwaiter().GetResult());
                        }
                        return new JsonObject { ["results"] = results };
                    }
                    case "setValidator":
                        ThemeLibrary.SetThemeJsonValidator(PiJson.Bool(op, "enabled") == false ? null : (label, json) => ThemeSchema.Validate(label, json));
                        return null;
                    default:
                        throw new InvalidOperationException($"unknown themes op: {kind}");
                }
            }
            var results = new JsonArray();
            foreach (var op in (PiJson.Arr(input, "ops") ?? new JsonArray()).OfType<JsonObject>())
            {
                var opName = PiJson.Str(op, "name") ?? "";
                try
                {
                    var value = RunOp(op);
                    results.Add(new JsonObject { ["name"] = opName, ["ok"] = true, ["value"] = value });
                }
                catch (Exception ex)
                {
                    results.Add(new JsonObject { ["name"] = opName, ["ok"] = false, ["error"] = ex.Message });
                }
            }
            result = new JsonObject { ["results"] = results };
            break;
        }
        case "agent-hooks":
        {
            var agentDirPath = PiPaths.GetAgentDir();
            var modelRuntime = ModelRuntime.Create(agentDirPath);
            modelRuntime.SetRuntimeApiKey("scripted", "sk-test");
            var mockModel = modelRuntime.GetModel("scripted", "mock") ?? new ModelInfo
            {
                Id = "mock", Name = "mock", Api = "probe-scripted", Provider = "scripted",
                BaseUrl = "https://example.invalid", Reasoning = false, Input = ["text"],
                Cost = new ModelCost(), ContextWindow = 8192, MaxTokens = 2048,
            };
            var cwdPath = Directory.GetCurrentDirectory();
            static string TextOf(JsonNode? content)
            {
                if (content is JsonValue v && v.TryGetValue<string>(out var s)) return s;
                if (content is not JsonArray arr) return "";
                return string.Concat(arr.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") == "text").Select(b => PiJson.Str(b, "text") ?? ""));
            }
            static JsonArray SimplifiedContent(JsonNode? content)
            {
                var result = new JsonArray();
                if (content is JsonValue sv && sv.TryGetValue<string>(out var s))
                {
                    result.Add(new JsonObject { ["type"] = "text", ["text"] = s });
                    return result;
                }
                if (content is not JsonArray arr) return result;
                foreach (var node in arr.OfType<JsonObject>())
                {
                    var type = PiJson.Str(node, "type");
                    if (type == "text") result.Add(new JsonObject { ["type"] = "text", ["text"] = PiJson.Str(node, "text") ?? "" });
                    else if (type == "toolCall") result.Add(new JsonObject { ["type"] = "toolCall", ["id"] = PiJson.Str(node, "id"), ["name"] = PiJson.Str(node, "name"), ["arguments"] = node["arguments"]?.DeepClone() ?? new JsonObject() });
                    else if (type == "thinking") result.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = PiJson.Str(node, "thinking") ?? "" });
                }
                return result;
            }
            static JsonObject SimplifyMessage(JsonObject m)
            {
                var role = PiJson.Str(m, "role");
                if (role == "user")
                {
                    var blocks = SimplifiedContent(m["content"]);
                    var nonText = new JsonArray(blocks.OfType<JsonObject>().Where(b => PiJson.Str(b, "type") != "text").Select(b => (JsonNode?)b.DeepClone()).ToArray());
                    return new JsonObject { ["role"] = "user", ["text"] = TextOf(m["content"]), ["blocks"] = nonText };
                }
                if (role == "assistant")
                {
                    return new JsonObject
                    {
                        ["role"] = "assistant",
                        ["text"] = TextOf(m["content"]),
                        ["content"] = SimplifiedContent(m["content"]),
                    };
                }
                if (role == "toolResult")
                {
                    return new JsonObject
                    {
                        ["role"] = "toolResult",
                        ["toolCallId"] = PiJson.Str(m, "toolCallId"),
                        ["toolName"] = PiJson.Str(m, "toolName"),
                        ["isError"] = PiJson.Bool(m, "isError") == true,
                        ["text"] = TextOf(m["content"]),
                    };
                }
                return new JsonObject { ["role"] = role, ["text"] = TextOf(m["content"]) };
            }
            static JsonArray SimplifyMessages(IEnumerable<JsonObject> messages)
            {
                var arr = new JsonArray();
                foreach (var m in messages)
                {
                    if (PiJson.Str(m, "role") == "system") continue;
                    arr.Add(SimplifyMessage(m));
                }
                return arr;
            }
            static JsonObject BuildInitialMessage(JsonObject spec, ModelInfo model)
            {
                var role = PiJson.Str(spec, "role") ?? "user";
                if (role == "system")
                    return new JsonObject { ["role"] = "system", ["content"] = PiJson.Str(spec, "text") ?? "", ["timestamp"] = 1 };
                if (role == "user")
                {
                    var msg = Transcript.CreateUserMessage(PiJson.Str(spec, "text") ?? "");
                    msg["timestamp"] = 100;
                    return msg;
                }
                if (role == "toolResult")
                {
                    return new JsonObject
                    {
                        ["role"] = "toolResult",
                        ["toolCallId"] = PiJson.Str(spec, "toolCallId"),
                        ["toolName"] = PiJson.Str(spec, "toolName"),
                        ["content"] = Transcript.TextContent(PiJson.Str(spec, "text") ?? ""),
                        ["isError"] = PiJson.Bool(spec, "isError") == true,
                        ["timestamp"] = 102,
                    };
                }
                var stopReason = PiJson.Str(spec, "stopReason") ?? "stop";
                var assistant = Transcript.CreateAssistantMessage(model, stopReason);
                var content = new JsonArray();
                if (PiJson.Str(spec, "text") is { } text)
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = text });
                foreach (var tc in (PiJson.Arr(spec, "toolCalls") ?? new JsonArray()).OfType<JsonObject>())
                    content.Add(new JsonObject
                    {
                        ["type"] = "toolCall",
                        ["id"] = PiJson.Str(tc, "id") ?? "",
                        ["name"] = PiJson.Str(tc, "name") ?? "",
                        ["arguments"] = tc["arguments"]?.DeepClone() ?? new JsonObject(),
                    });
                assistant["content"] = content;
                assistant["timestamp"] = 101;
                if (PiJson.Str(spec, "errorMessage") is { } err) assistant["errorMessage"] = err;
                return assistant;
            }
            static JsonObject BuildResponseMessage(JsonObject spec, ModelInfo model, bool forcePending = false)
            {
                var kind = PiJson.Str(spec, "kind") ?? "message";
                var toolCalls = PiJson.Arr(spec, "toolCalls");
                var stopReason = forcePending ? "pending" : PiJson.Str(spec, "stopReason") ??
                    (kind == "error" ? "error" : kind == "aborted" ? "aborted" : (toolCalls is { Count: > 0 } ? "toolUse" : "stop"));
                var msg = Transcript.CreateAssistantMessage(model, stopReason);
                var content = new JsonArray();
                if (PiJson.Str(spec, "text") is { } text)
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = text });
                if (toolCalls is not null)
                    foreach (var tc in toolCalls.OfType<JsonObject>())
                        content.Add(new JsonObject
                        {
                            ["type"] = "toolCall",
                            ["id"] = PiJson.Str(tc, "id") ?? "",
                            ["name"] = PiJson.Str(tc, "name") ?? "",
                            ["arguments"] = tc["arguments"]?.DeepClone() ?? new JsonObject(),
                        });
                msg["content"] = content;
                if (kind is "error" or "aborted")
                    msg["errorMessage"] = PiJson.Str(spec, "errorMessage") ?? (kind == "aborted" ? "aborted" : "error");
                return msg;
            }
            ProbeScriptedTool BuildTool(string name, bool terminate)
            {
                JsonObject parameters = name == "echo"
                    ? new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject { ["value"] = new JsonObject { ["type"] = "string" } },
                        ["required"] = new JsonArray("value"),
                        ["additionalProperties"] = false,
                    }
                    : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject(), ["additionalProperties"] = false };
                return new ProbeScriptedTool
                {
                    Name = name,
                    Declaration = new JsonObject { ["name"] = name, ["description"] = $"{name} tool", ["parameters"] = parameters },
                    Execute = (id, args, ctx, onUpdate, ct) =>
                    {
                        var text = name == "echo" ? PiJson.Str(args, "value") ?? "" : "done";
                        var result = new ToolResult
                        {
                            Content = Transcript.TextContent(text),
                            Details = name == "echo" ? new JsonObject { ["value"] = args["value"]?.DeepClone() ?? "" } : new JsonObject(),
                            Terminate = terminate,
                        };
                        return Task.FromResult(result);
                    },
                };
            }

            var output = new JsonObject();
            foreach (var c in (PiJson.Arr(input, "cases") ?? new JsonArray()).OfType<JsonObject>())
            {
                var caseName = PiJson.Str(c, "name") ?? "";
                var timeline = new JsonArray();
                var hookLogs = new JsonArray();
                var requests = new JsonArray();
                var delivered = new JsonArray();
                var responses = (PiJson.Arr(c, "responses") ?? new JsonArray()).OfType<JsonObject>().Select(o => (JsonObject)o.DeepClone()).ToList();
                var tools = new List<ITool>();
                var toolTerminate = PiJson.Bool(c, "toolTerminate") == true;
                foreach (var nameNode in PiJson.Arr(c, "tools") ?? new JsonArray())
                    if (nameNode is JsonValue v && v.TryGetValue<string>(out var toolName))
                        tools.Add(BuildTool(toolName, toolTerminate));
                var sm = SessionManager.InMemory(cwdPath);
                foreach (var msgSpec in (PiJson.Arr(c, "initialMessages") ?? new JsonArray()).OfType<JsonObject>())
                    sm.AppendMessage(BuildInitialMessage(msgSpec, mockModel));
                SessionManager? activeSm = sm;
                // AgentSession appends thinking/model metadata to existing sessions; pre-create transcript records are kept.
                AgentSession? sessionRef = null;
                var steeringMode = PiJson.Str(c, "steeringMode") ?? "one-at-a-time";
                var followUpMode = PiJson.Str(c, "followUpMode") ?? "one-at-a-time";
                var session = new AgentSession(new AgentSessionOptions
                {
                    Cwd = cwdPath,
                    AgentDir = agentDirPath,
                    ModelRuntime = modelRuntime,
                    SessionManager = sm,
                    ResourceLoader = new ResourceLoader(new ResourceLoaderOptions
                    {
                        Cwd = cwdPath, AgentDir = agentDirPath, NoContextFiles = true, NoSkills = true,
                        NoPromptTemplates = true, NoThemes = true,
                    }),
                    Model = mockModel,
                    ThinkingLevel = "off",
                    Tools = tools,
                    Settings = new JsonObject(),
                    AutoCompactionEnabled = false,
                    AutoRetryEnabled = false,
                    SteeringMode = steeringMode,
                    FollowUpMode = followUpMode,
                });
                sessionRef = session;
                var scripted = new ProbeHooksLlmClient
                {
                    Responses = responses,
                    OnRequest = (model, agentMessages, options) =>
                    {
                        var reqModel = new JsonObject { ["id"] = model.Id, ["name"] = model.Name };
                        var logMessages = SimplifyMessages(agentMessages.OfType<JsonObject>());
                        requests.Add(new JsonObject
                        {
                            ["model"] = reqModel,
                            ["reasoning"] = options.Reasoning is null or "off" ? null : options.Reasoning,
                            ["messages"] = logMessages,
                        });
                    },
                    BuildMessage = (model, spec) => BuildResponseMessage(spec, model),
                    BuildPending = (model, spec) => BuildResponseMessage(new JsonObject { ["kind"] = "message" }, model, forcePending: true),
                };
                LlmClients.Register("probe-scripted", scripted);
                var queuedDuringAssistant = false;
                session.Subscribe(ev =>
                {
                    var type = PiJson.Str(ev, "type") ?? "";
                    if (type is "message_start" or "message_end")
                    {
                        if (ev["message"] is not JsonObject message) return;
                        var role = PiJson.Str(message, "role");
                        if (role == "system") return;
                        timeline.Add($"{type}:{role}");
                        if (type == "message_end") delivered.Add(SimplifyMessage(message));
                        if (!queuedDuringAssistant && type == "message_end" && role == "assistant" && PiJson.Obj(c, "queueDuringAssistant") is { } qda)
                        {
                            queuedDuringAssistant = true;
                            foreach (var t in PiJson.Arr(qda, "steering") ?? new JsonArray())
                                if (t is JsonValue tv && tv.TryGetValue<string>(out var ts)) _ = session.SteerAsync(ts);
                            foreach (var t in PiJson.Arr(qda, "followUp") ?? new JsonArray())
                                if (t is JsonValue tv && tv.TryGetValue<string>(out var ts)) _ = session.FollowUpAsync(ts);
                        }
                    }
                    else if (type == "tool_execution_start")
                        timeline.Add($"tool_start:{PiJson.Str(ev, "toolName")}");
                    else if (type == "tool_execution_end")
                        timeline.Add($"tool_end:{PiJson.Str(ev, "toolName")}:{(PiJson.Bool(ev, "isError") == true ? "true" : "false")}");
                    else if (type is "agent_start" or "turn_start" or "turn_end" or "agent_end")
                        timeline.Add(type);
                });
                var hooks = PiJson.Obj(c, "hooks");
                if (PiJson.Obj(hooks, "finishTurn") is { } finishConfig)
                {
                    var decisions = PiJson.Arr(finishConfig, "decisions");
                    var decisionIndex = 0;
                    session.FinishTurnHook = (turn, ct) =>
                    {
                        timeline.Add("finishTurn");
                        var message = PiJson.Obj(turn, "message") ?? new JsonObject();
                        var trIds = new JsonArray((PiJson.Arr(turn, "toolResults") ?? new JsonArray()).OfType<JsonObject>()
                            .Select(r => (JsonNode?)JsonValue.Create(PiJson.Str(r, "toolCallId"))).ToArray());
                        var contextMsgs = (turn["context"] as JsonObject)?["messages"] as JsonArray ?? new JsonArray();
                        hookLogs.Add(new JsonObject
                        {
                            ["hook"] = "finishTurn",
                            ["stopReason"] = PiJson.Str(message, "stopReason"),
                            ["toolResultIds"] = trIds,
                            ["context"] = SimplifyMessages(contextMsgs.OfType<JsonObject>()),
                            ["newMessages"] = SimplifyMessages((PiJson.Arr(turn, "newMessages") ?? new JsonArray()).OfType<JsonObject>()),
                            ["hasSignal"] = ct.CanBeCanceled,
                        });
                        JsonNode? decision = null;
                        if (decisions is not null && decisions.Count > 0)
                        {
                            var idx = Math.Min(decisionIndex, decisions.Count - 1);
                            decision = decisions[idx];
                        }
                        decisionIndex++;
                        if (decision is JsonValue dv && dv.TryGetValue<string>(out var ds) && ds is "end" or "continue")
                            return Task.FromResult<JsonObject?>(new JsonObject { ["action"] = ds });
                        return Task.FromResult<JsonObject?>(null);
                    };
                }
                var prOption = PiJson.Str(hooks, "prepareRequest");
                if (prOption is not null)
                {
                    var prepareRequestCount = 0;
                    session.PrepareRequestHook = async (request, ct) =>
                    {
                        timeline.Add("prepareRequest");
                        prepareRequestCount++;
                        var reqModel = PiJson.Obj(request, "model") ?? new JsonObject();
                        var reqContext = PiJson.Obj(request, "context");
                        hookLogs.Add(new JsonObject
                        {
                            ["hook"] = "prepareRequest",
                            ["model"] = PiJson.Str(reqModel, "id"),
                            ["thinkingLevel"] = PiJson.Str(request, "thinkingLevel"),
                            ["messages"] = SimplifyMessages((PiJson.Arr(reqContext, "messages") ?? new JsonArray()).OfType<JsonObject>()),
                            ["hasSignal"] = ct.CanBeCanceled,
                        });
                        if (prOption == "replace")
                        {
                            var replacement = (JsonObject)reqModel.DeepClone();
                            replacement["id"] = "replacement";
                            replacement["name"] = "replacement";
                            var ctx = (JsonObject)(reqContext?.DeepClone() ?? new JsonObject());
                            ctx["messages"] = new JsonArray(Transcript.CreateUserMessage("canonical projection"));
                            return new JsonObject
                            {
                                ["context"] = ctx,
                                ["model"] = replacement,
                                ["thinkingLevel"] = "high",
                            };
                        }
                        if (prOption == "queueLateSteeringOnce" && prepareRequestCount == 1)
                            await sessionRef!.SteerAsync("late steering");
                        return null;
                    };
                }
                if (PiJson.Obj(hooks, "prepareNextTurn") is { } pnConfig)
                {
                    var kind = PiJson.Str(pnConfig, "kind");
                    if (kind == "signal")
                    {
                        session.PrepareNextTurnSignalHook = ct =>
                        {
                            timeline.Add("prepareNextTurnSignal");
                            hookLogs.Add(new JsonObject { ["hook"] = "prepareNextTurnSignal", ["hasSignal"] = ct.CanBeCanceled });
                            return Task.FromResult<JsonObject?>(null);
                        };
                    }
                    else
                    {
                        var actions = (PiJson.Arr(pnConfig, "actions") ?? new JsonArray()).OfType<JsonObject>().Select(o => (JsonObject)o.DeepClone()).ToList();
                        var prepareNextTurnCount = 0;
                        session.PrepareNextTurnHook = (turn, ct) =>
                        {
                            timeline.Add("prepareNextTurn");
                            prepareNextTurnCount++;
                            var turnContext = PiJson.Obj(turn, "context") ?? new JsonObject();
                            hookLogs.Add(new JsonObject
                            {
                                ["hook"] = "prepareNextTurn",
                                ["context"] = SimplifyMessages((PiJson.Arr(turnContext, "messages") ?? new JsonArray()).OfType<JsonObject>()),
                                ["toolResultIds"] = new JsonArray((PiJson.Arr(turn, "toolResults") ?? new JsonArray()).OfType<JsonObject>()
                                    .Select(r => (JsonNode?)JsonValue.Create(PiJson.Str(r, "toolCallId"))).ToArray()),
                                ["hasSignal"] = ct.CanBeCanceled,
                            });
                            if (actions.Count == 0)
                                return Task.FromResult<JsonObject?>(null);
                            var action = actions[Math.Min(prepareNextTurnCount - 1, actions.Count - 1)];
                            var actionName = PiJson.Str(action, "action");
                            if (actionName == "replace")
                            {
                                var ctx = (JsonObject)(turnContext.DeepClone());
                                var prepared = new JsonArray();
                                foreach (var mSpec in (PiJson.Arr(action, "messages") ?? new JsonArray()).OfType<JsonObject>())
                                {
                                    if (PiJson.Str(mSpec, "role") == "user")
                                        prepared.Add(Transcript.CreateUserMessage(PiJson.Str(mSpec, "text") ?? ""));
                                    else
                                        prepared.Add(new JsonObject { ["role"] = PiJson.Str(mSpec, "role"), ["content"] = PiJson.Str(mSpec, "text") ?? "", ["timestamp"] = 1 });
                                }
                                var update = new JsonObject { ["context"] = ctx, ["messages"] = prepared };
                                if (PiJson.Str(action, "thinkingLevel") is { } tl) update["thinkingLevel"] = tl;
                                if (PiJson.Obj(action, "model") is { } modelOverride)
                                {
                                    var merged = mockModel.ToJson();
                                    foreach (var (k, v) in modelOverride) if (v is not null) merged[k] = v.DeepClone();
                                    update["model"] = merged;
                                }
                                return Task.FromResult<JsonObject?>(update);
                            }
                            if (actionName == "queueSteering" && sessionRef is not null)
                                return sessionRef.SteerAsync(PiJson.Str(action, "text") ?? "steering").ContinueWith(_ => (JsonObject?)null);
                            return Task.FromResult<JsonObject?>(null);
                        };
                    }
                }
                foreach (var textNode in PiJson.Arr(PiJson.Obj(c, "preQueue"), "steering") ?? new JsonArray())
                    if (textNode is JsonValue v && v.TryGetValue<string>(out var text)) _ = session.SteerAsync(text);
                foreach (var textNode in PiJson.Arr(PiJson.Obj(c, "preQueue"), "followUp") ?? new JsonArray())
                    if (textNode is JsonValue v && v.TryGetValue<string>(out var text)) _ = session.FollowUpAsync(text);
                string? runError = null;
                string? continueError = null;
                bool? wasStreaming = null;
                bool? afterStreaming = null;
                var actionKind = PiJson.Str(c, "action") ?? "prompt";
                if (actionKind == "prompt")
                {
                    try { await session.PromptAsync(PiJson.Str(c, "prompt") ?? "run"); }
                    catch (Exception ex) { runError = ex.Message; }
                }
                else if (actionKind == "continue")
                {
                    try { await session.ContinueAsync(); }
                    catch (Exception ex) { runError = ex.Message; }
                }
                else if (actionKind == "continueWhileStreaming")
                {
                    var promptTask = session.PromptAsync(PiJson.Str(c, "prompt") ?? "First message");
                    await Task.Delay(20);
                    wasStreaming = session.IsStreaming;
                    try { await session.ContinueAsync(); }
                    catch (Exception ex) { continueError = ex.Message; }
                    await session.AbortAsync();
                    try { await promptTask; } catch { }
                    afterStreaming = session.IsStreaming;
                }
                output[caseName] = new JsonObject
                {
                    ["timeline"] = timeline,
                    ["hookLogs"] = hookLogs,
                    ["requests"] = requests,
                    ["delivered"] = delivered,
                    ["error"] = runError,
                    ["continueError"] = continueError,
                    ["wasStreaming"] = wasStreaming,
                    ["afterStreaming"] = afterStreaming,
                    ["queues"] = new JsonObject
                    {
                        ["steering"] = new JsonArray(session.GetSteeringMessages().Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
                        ["followUp"] = new JsonArray(session.GetFollowUpMessages().Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
                    },
                };
            }
            result = output;
            break;
        }
        case "models-extra":
        {
            result = await ProbeModelsExtra.RunAsync(input, agentDir);
            break;
        }
        case "compaction-hooks":
        {
            result = await ProbeCompactionHooks.RunAsync(input, agentDir, Directory.GetCurrentDirectory());
            break;
        }
        case "schema":
        {
            result = ProbeSchema.Run(input);
            break;
        }
        case "rpc-extension-ui":
        {
            result = await ProbeRpcExtensionUi.RunAsync(input);
            break;
        }
        case "tool-search":
        {
            result = ProbeToolSearch.Run(input);
            break;
        }
        case "tui":
        {
            result = ProbeTui.Run(input);
            break;
        }
        case "tool-renderers":
        {
            result = ProbeToolRenderers.Run(input);
            break;
        }
        case "interactive":
        {
            result = ProbeInteractive.Run(input);
            break;
        }
        case "evals":
        {
            result = ProbeEvals.Run(input);
            break;
        }
        case "env":
        {
            result = ProbeEnv.Run(input);
            break;
        }
        case "durable":
        {
            result = ProbeDurable.Run(input);
            break;
        }
        case "oauth":
        {
            result = await ProbeOAuth.RunAsync(input);
            break;
        }
        case "chord":
        {
            result = ProbeChord.Run(input);
            break;
        }
        case "apps":
        {
            result = ProbeApps.Run(input);
            break;
        }
        case "cache-warming":
        {
            result = ProbeCacheWarming.Run(input);
            break;
        }
        default:
            throw new InvalidOperationException($"unknown probe: {probe}");
    }
    WriteOutput(outputPath, result);
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}


sealed class NoopTelemetryContextProbe : TelemetryContext
{
    public TelemetryMetrics? Metrics => null;
    public TelemetryPropagation? Propagation => null;
    public Task<T> StartSpanAsync<T>(SpanOptions options, Func<TelemetrySpan, Task<T>> callback) => Task.FromResult(default(T)!);
}

sealed class ProbeScriptedTool : ITool
{
    public required string Name { get; init; }
    public required JsonObject Declaration { get; init; }
    public string? PromptSnippet => null;
    public IReadOnlyList<string> PromptGuidelines => [];
    public Func<string, JsonObject, ToolContext, Func<JsonObject, Task>?, CancellationToken, Task<ToolResult>> Execute { get; init; } = null!;
    public Task<ToolResult> ExecuteAsync(string toolCallId, JsonObject args, ToolContext ctx, Func<JsonObject, Task>? onUpdate, CancellationToken ct) =>
        Execute(toolCallId, args, ctx, onUpdate, ct);
}


sealed class ProbeThemeUi : IThemeControllerUi
{
    public int InvalidateCount;
    public int RenderCount;
    public List<bool> Notifications { get; } = new();
    public int UnsubscribeCount;
    public int QueryCount;
    public string QueryMode = "resolve";
    public PiSharp.Core.Themes.TerminalColors QueryColors { get; set; } = new();
    public TaskCompletionSource<PiSharp.Core.Themes.TerminalColors>? Pending;
    public Action<PiSharp.Core.Themes.TerminalColors>? LateReply;
    public List<Action<string>> Listeners { get; } = new();
    public int ChangedCount;
    public List<string> Errors { get; } = new();

    public void Invalidate() => InvalidateCount++;
    public void RequestRender() => RenderCount++;
    public void SetTerminalColorSchemeNotifications(bool enabled) => Notifications.Add(enabled);
    public Action OnTerminalColorSchemeChange(Action<string> listener)
    {
        Listeners.Add(listener);
        return () =>
        {
            UnsubscribeCount++;
            Listeners.Remove(listener);
        };
    }
    public Task<PiSharp.Core.Themes.TerminalColors> QueryTerminalColorsAsync(int timeoutMs, Action<PiSharp.Core.Themes.TerminalColors>? onLateReply)
    {
        QueryCount++;
        LateReply = onLateReply;
        if (QueryMode == "deferred")
        {
            Pending = new TaskCompletionSource<PiSharp.Core.Themes.TerminalColors>();
            return Pending.Task;
        }
        if (QueryMode == "reject") return Task.FromException<PiSharp.Core.Themes.TerminalColors>(new InvalidOperationException("query failed"));
        return Task.FromResult(QueryColors);
    }
    public void ResolveQuery(PiSharp.Core.Themes.TerminalColors colors)
    {
        var p = Pending;
        Pending = null;
        p?.TrySetResult(colors);
    }
    public void RejectQuery()
    {
        var p = Pending;
        Pending = null;
        p?.TrySetException(new InvalidOperationException("query failed"));
    }
}

sealed class ProbeHooksLlmClient : ILlmClient
{
    public required List<JsonObject> Responses { get; init; }
    public required Action<ModelInfo, List<JsonObject>, LlmRequestOptions> OnRequest { get; init; }
    public required Func<ModelInfo, JsonObject, JsonObject> BuildMessage { get; init; }
    public required Func<ModelInfo, JsonObject, JsonObject> BuildPending { get; init; }
    private int _index;

    public async IAsyncEnumerable<ProviderEvent> StreamAsync(ModelInfo model, List<JsonObject> agentMessages, LlmRequestOptions options, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        OnRequest(model, agentMessages, options);
        var spec = _index < Responses.Count ? Responses[_index++] : null;
        if (spec is null)
        {
            var err = BuildMessage(model, new JsonObject { ["kind"] = "error", ["errorMessage"] = "no scripted response" });
            yield return new ProviderEvent
            {
                Type = "error",
                EventData = new JsonObject { ["type"] = "error", ["reason"] = "error" },
                Partial = (JsonObject)err.DeepClone(),
                Final = err,
            };
            yield break;
        }
        var kind = PiJson.Str(spec, "kind") ?? "message";
        if (kind == "hold")
        {
            var partial = BuildPending(model, spec);
            yield return new ProviderEvent
            {
                Type = "start",
                EventData = new JsonObject { ["type"] = "start" },
                Partial = partial,
            };
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            var aborted = BuildMessage(model, new JsonObject { ["kind"] = "aborted", ["errorMessage"] = "Aborted" });
            yield return new ProviderEvent
            {
                Type = "error",
                EventData = new JsonObject { ["type"] = "error", ["reason"] = "aborted" },
                Partial = (JsonObject)aborted.DeepClone(),
                Final = aborted,
            };
            yield break;
        }
        var message = BuildMessage(model, spec);
        if (kind is "error" or "aborted")
        {
            yield return new ProviderEvent
            {
                Type = "error",
                EventData = new JsonObject { ["type"] = "error", ["reason"] = PiJson.Str(spec, "reason") ?? kind },
                Partial = (JsonObject)message.DeepClone(),
                Final = message,
            };
            yield break;
        }
        yield return new ProviderEvent
        {
            Type = "done",
            EventData = new JsonObject { ["type"] = "done", ["reason"] = PiJson.Str(message, "stopReason") },
            Partial = (JsonObject)message.DeepClone(),
            Final = message,
        };
    }
}