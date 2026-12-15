using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Config;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;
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
