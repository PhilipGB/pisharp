using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Messages;
using PiSharp.Core.Models;
using PiSharp.Core.Paths;
using PiSharp.Core.Providers;
using PiSharp.Core.Session;
using PiSharp.Core.Telemetry;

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
