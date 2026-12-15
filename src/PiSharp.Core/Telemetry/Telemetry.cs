using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiSharp.Core.Json;

namespace PiSharp.Core.Telemetry;

public sealed class TelemetryCarrier : Dictionary<string, string>
{
    public TelemetryCarrier() : base(StringComparer.Ordinal) { }
    public TelemetryCarrier(IDictionary<string, string> other) : base(other, StringComparer.Ordinal) { }
}

public interface TelemetryPropagation
{
    TelemetryCarrier? Inject(TelemetryContext context);
    TelemetryContext Extract(TelemetryCarrier? carrier);
}

public sealed class TelemetryErrorInfo
{
    public required string Name { get; init; }
    public required string Message { get; init; }
}

public sealed class TelemetryStatus
{
    public required string Status { get; init; }
    public TelemetryErrorInfo? Error { get; init; }
    public static TelemetryStatus Ok() => new() { Status = "ok" };
    public static TelemetryStatus ErrorStatus(string? name = null, string? message = null, bool hasError = false) =>
        hasError ? new() { Status = "error", Error = new TelemetryErrorInfo { Name = name ?? "", Message = message ?? "" } } : new() { Status = "error" };
}

public sealed class SpanAttributes
{
    private readonly JsonObject _values = new();
    public SpanAttributes() { }
    public SpanAttributes(JsonObject? source)
    {
        if (source is not null)
            foreach (var (key, value) in source) _values[key] = value?.DeepClone();
    }
    public void Set(string key, JsonNode? value) => _values[key] = value?.DeepClone();
    public bool TryGet(string key, out JsonNode? value) => _values.TryGetPropertyValue(key, out value);
    public IEnumerable<KeyValuePair<string, JsonNode?>> Entries => _values;
    public JsonObject ToJson() => (JsonObject)_values.DeepClone();
    public SpanAttributes Clone() => new(_values);
}

public sealed class SpanLink
{
    public required TelemetryContext Context { get; init; }
    public JsonObject? Attributes { get; init; }
}

public sealed class SpanOptions
{
    public required string Name { get; init; }
    public JsonObject? Attributes { get; init; }
    public IReadOnlyList<SpanLink>? Links { get; init; }
}

public sealed class StoredSpanEvent
{
    public required string Name { get; init; }
    public required double TimeMs { get; init; }
    public required JsonObject Attributes { get; init; }
}

public sealed class StoredSpanLink
{
    public required string TraceId { get; init; }
    public required string SpanId { get; init; }
    public JsonObject? Attributes { get; init; }
}

public sealed class StoredSpan
{
    public required string Id { get; init; }
    public required string TraceId { get; init; }
    public string? ParentId { get; init; }
    public required string Name { get; init; }
    public required double StartedMs { get; init; }
    public required double EndedMs { get; init; }
    public required JsonObject Attributes { get; init; }
    public required List<StoredSpanEvent> Events { get; init; }
    public required List<StoredSpanLink> Links { get; init; }
    public required TelemetryStatus Status { get; init; }
}

public sealed class StoredTrace
{
    public required string TraceId { get; init; }
    public required List<StoredSpan> Spans { get; init; }
}

public sealed class TraceQuery
{
    public string? Name { get; init; }
    public JsonObject? Attributes { get; init; }
    public bool? Errors { get; init; }
    public double? StartMin { get; init; }
    public double? StartMax { get; init; }
    public int? Limit { get; init; }
    public string? Cursor { get; init; }
}

public sealed class MetricQuery
{
    public required string Name { get; init; }
    public double? StartMin { get; init; }
    public double? StartMax { get; init; }
    public JsonObject? Attributes { get; init; }
}

public sealed class StoredMetric
{
    public required double IntervalMs { get; init; }
    public required string Name { get; init; }
    public required string Kind { get; init; }
    public string? Unit { get; init; }
    public required JsonObject Attributes { get; init; }
    public required double Count { get; init; }
    public required double Sum { get; init; }
    public required double Min { get; init; }
    public required double Max { get; init; }
}

public interface TelemetryStore
{
    Task<(List<StoredTrace> Traces, string? Cursor)> FindTraces(TraceQuery? query = null);
    Task<StoredTrace?> GetTrace(string traceId);
    Task<List<StoredMetric>> FindMetrics(MetricQuery query);
}

public interface TelemetryContext
{
    TelemetryMetrics? Metrics { get; }
    TelemetryPropagation? Propagation { get; }
    Task<T> StartSpanAsync<T>(SpanOptions options, Func<TelemetrySpan, Task<T>> callback);
}

public interface TelemetrySpan : TelemetryContext
{
    void AddLink(SpanLink link);
    void AddEvent(string name, JsonObject? attributes = null);
    void SetAttributes(JsonObject attributes);
    void SetStatus(TelemetryStatus status);
}

public class InstrumentOptions
{
    public string? Description { get; init; }
    public string? Unit { get; init; }
}

public sealed class HistogramOptions : InstrumentOptions
{
    public IReadOnlyList<double>? Boundaries { get; init; }
}

public interface ITelemetryCounter { void Add(double value, SpanAttributes? attributes = null); }
public interface ITelemetryUpDownCounter { void Add(double value, SpanAttributes? attributes = null); }
public interface ITelemetryHistogram { void Record(double value, SpanAttributes? attributes = null, TelemetryContext? context = null); }

public interface TelemetryMetrics
{
    ITelemetryCounter Counter(string name, InstrumentOptions? options = null);
    ITelemetryUpDownCounter UpDownCounter(string name, InstrumentOptions? options = null);
    ITelemetryHistogram Histogram(string name, HistogramOptions? options = null);
}

public sealed class RecordedTelemetryEvent
{
    public required string Name { get; init; }
    public required JsonObject Attributes { get; init; }
}

public sealed class RecordedTelemetryLink
{
    public required Dictionary<string, string> Context { get; init; }
    public required JsonObject Attributes { get; init; }
}

public sealed class RecordedTelemetrySpan
{
    public required int Id { get; init; }
    public required int? ParentId { get; init; }
    public required Dictionary<string, string> Context { get; init; }
    public Dictionary<string, string>? ParentContext { get; init; }
    public required List<RecordedTelemetryLink> Links { get; init; }
    public required string Name { get; init; }
    public required JsonObject Attributes { get; init; }
    public required List<RecordedTelemetryEvent> Events { get; init; }
    public required TelemetryStatus Status { get; init; }
    public required bool Settled { get; init; }
    public int? EndSequence { get; init; }
}

public sealed class RecordedTelemetryMeasurement
{
    public required string Kind { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string? Unit { get; init; }
    public List<double>? Boundaries { get; init; }
    public required double Value { get; init; }
    public required JsonObject Attributes { get; init; }
    public Dictionary<string, string>? Context { get; init; }
}

public static class TelemetryClock
{
    private const double ToleranceMs = 10;
    private static readonly double TimeOrigin = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static readonly object Lock = new();
    private static double _anchor = TimeOrigin;

    public static double MonotonicNowMs()
    {
        var timestamp = Stopwatch.GetTimestamp();
        var frequency = Stopwatch.Frequency;
        return timestamp * 1000.0 / frequency;
    }

    public static double TelemetryNow()
    {
        var clock = MonotonicNowMs();
        var wall = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (Lock)
        {
            if (Math.Abs(_anchor + clock - wall) > ToleranceMs) _anchor = wall - clock;
            return Microseconds(_anchor + clock);
        }
    }

    public static double Microseconds(double ms) => Math.Round(ms * 1000.0, MidpointRounding.AwayFromZero) / 1000.0;
}

public sealed class InMemoryTelemetryContext : TelemetryContext, TelemetryPropagation, TelemetryMetrics, TelemetryStore
{
    private sealed class MutableEvent
    {
        public double TimeMs { get; set; }
        public required string Name { get; init; }
        public required JsonObject Attributes { get; set; }
    }
    private sealed class MutableSpan
    {
        public double StartedMs { get; set; }
        public double Clock { get; set; }
        public double? EndedMs { get; set; }
        public int Id { get; set; }
        public int? ParentId { get; set; }
        public required Dictionary<string, string> Context { get; set; }
        public Dictionary<string, string>? ParentContext { get; set; }
        public List<RecordedTelemetryLink> Links { get; init; } = new();
        public required string Name { get; init; }
        public required JsonObject Attributes { get; set; }
        public List<MutableEvent> Events { get; } = new();
        public TelemetryStatus Status { get; set; } = TelemetryStatus.Ok();
        public bool ExplicitStatus { get; set; }
        public bool Settled { get; set; }
        public int? EndSequence { get; set; }
    }
    private sealed class MeasurementRow
    {
        public required double IntervalMs { get; init; }
        public required RecordedTelemetryMeasurement Measurement { get; init; }
    }
    private sealed class InMemoryParent
    {
        public required Dictionary<string, string> Context { get; init; }
        public int? LocalId { get; init; }
        public MutableSpan? Span { get; init; }
    }

    private static readonly Dictionary<TelemetryContext, TelemetryCarrier> _carriers = new(ReferenceEqualityComparer.Instance);
    private readonly string _scope = Guid.NewGuid().ToString();
    private readonly List<MutableSpan> _spans = new();
    private readonly List<MeasurementRow> _measurements = new();
    private int _nextSpanId = 1;
    private int _nextEndSequence = 1;

    public TelemetryMetrics? Metrics => this;
    public TelemetryPropagation? Propagation => this;

    private static JsonObject CopyAttributes(JsonObject? attributes)
    {
        var result = new JsonObject();
        if (attributes is null) return result;
        foreach (var (name, value) in attributes)
        {
            if (value is null && !attributes.ContainsKey(name)) continue;
            result[name] = value?.DeepClone();
        }
        return result;
    }

    private static string CarrierId(IReadOnlyDictionary<string, string> carrier) =>
        $"{carrier.GetValueOrDefault("pi-memory-scope")}:{carrier.GetValueOrDefault("pi-memory-span")}";

    private static TelemetryStatus CopyStatus(TelemetryStatus status) =>
        status.Status == "ok" ? TelemetryStatus.Ok() : new TelemetryStatus
        {
            Status = "error",
            Error = status.Error is null ? null : new TelemetryErrorInfo { Name = status.Error.Name, Message = status.Error.Message },
        };

    private RecordedTelemetryLink? CopyLink(SpanLink link)
    {
        if (!_carriers.TryGetValue(link.Context, out var context)) return null;
        return new RecordedTelemetryLink { Context = new Dictionary<string, string>(context), Attributes = CopyAttributes(link.Attributes) };
    }

    private MutableSpan CreateSpan(InMemoryParent? parent, SpanOptions options)
    {
        var attributes = CopyAttributes(options.Attributes);
        var links = new List<RecordedTelemetryLink>();
        foreach (var link in options.Links ?? Array.Empty<SpanLink>())
        {
            var copy = CopyLink(link);
            if (copy is not null) links.Add(copy);
        }
        var id = _nextSpanId++;
        var trace = parent is not null && parent.Context.TryGetValue("pi-memory-trace", out var pt) ? pt : $"{_scope}:{id}";
        return new MutableSpan
        {
            StartedMs = TelemetryClock.TelemetryNow(),
            Clock = TelemetryClock.MonotonicNowMs(),
            Id = id,
            ParentId = parent?.LocalId,
            Context = new Dictionary<string, string>
            {
                ["pi-memory-scope"] = _scope,
                ["pi-memory-span"] = id.ToString(CultureInfo.InvariantCulture),
                ["pi-memory-trace"] = trace,
            },
            ParentContext = parent is null ? null : new Dictionary<string, string>(parent.Context),
            Name = options.Name,
            Attributes = attributes,
            Links = links,
        };
    }

    private async Task<T> StartInertSpanAsync<T>(SpanOptions options, Func<TelemetrySpan, Task<T>> callback)
    {
        return await NoopTelemetry.Context.StartSpanAsync(options, async noop =>
        {
            var span = new InertSpanAdapter(this, noop);
            return await callback(span);
        });
    }

    private sealed class InertSpanAdapter : TelemetrySpan
    {
        private readonly InMemoryTelemetryContext _owner;
        private readonly TelemetrySpan _noop;
        public InertSpanAdapter(InMemoryTelemetryContext owner, TelemetrySpan noop) { _owner = owner; _noop = noop; }
        public TelemetryMetrics? Metrics => _owner;
        public TelemetryPropagation? Propagation => _owner;
        public Task<T> StartSpanAsync<T>(SpanOptions options, Func<TelemetrySpan, Task<T>> callback) => _owner.StartInertSpanAsync(options, callback);
        public void AddLink(SpanLink link) { }
        public void AddEvent(string name, JsonObject? attributes = null) { }
        public void SetAttributes(JsonObject attributes) { }
        public void SetStatus(TelemetryStatus status) { }
    }

    private async Task<T> StartInMemorySpanAsync<T>(InMemoryParent? parent, SpanOptions options, Func<TelemetrySpan, Task<T>> callback)
    {
        if (parent?.Span?.Settled == true) return await StartInertSpanAsync(options, callback);
        var recorded = CreateSpan(parent, options);
        _spans.Add(recorded);
        var span = new LiveSpan(this, recorded);
        _carriers[span] = new TelemetryCarrier
        {
            ["pi-memory-scope"] = recorded.Context["pi-memory-scope"],
            ["pi-memory-span"] = recorded.Context["pi-memory-span"],
            ["pi-memory-trace"] = recorded.Context["pi-memory-trace"],
        };
        try
        {
            return await callback(span);
        }
        catch (Exception ex)
        {
            if (!recorded.ExplicitStatus)
            {
                var name = ex is TelemetryException te ? te.TelemetryName : ex.GetType() == typeof(Exception) ? "Error" : ex.GetType().Name;
                recorded.Status = new TelemetryStatus { Status = "error", Error = new TelemetryErrorInfo { Name = name, Message = ex.Message } };
            }
            throw;
        }
        finally
        {
            recorded.Settled = true;
            recorded.EndedMs = TelemetryClock.Microseconds(recorded.StartedMs + TelemetryClock.MonotonicNowMs() - recorded.Clock);
            recorded.EndSequence = _nextEndSequence++;
        }
    }

    private sealed class LiveSpan : TelemetrySpan
    {
        private readonly InMemoryTelemetryContext _owner;
        private readonly MutableSpan _span;
        public LiveSpan(InMemoryTelemetryContext owner, MutableSpan span) { _owner = owner; _span = span; }
        public TelemetryMetrics? Metrics => _owner;
        public TelemetryPropagation? Propagation => _owner;
        public Task<T> StartSpanAsync<T>(SpanOptions options, Func<TelemetrySpan, Task<T>> callback) =>
            _owner.StartInMemorySpanAsync(new InMemoryParent { Context = _span.Context, LocalId = _span.Id, Span = _span }, options, callback);
        public void AddLink(SpanLink link)
        {
            if (_span.Settled) return;
            var copy = _owner.CopyLink(link);
            if (copy is not null) _span.Links.Add(copy);
        }
        public void AddEvent(string name, JsonObject? attributes = null)
        {
            if (_span.Settled) return;
            _span.Events.Add(new MutableEvent
            {
                Name = name,
                TimeMs = TelemetryClock.Microseconds(TelemetryClock.MonotonicNowMs() - _span.Clock),
                Attributes = CopyAttributes(attributes),
            });
        }
        public void SetAttributes(JsonObject attributes)
        {
            if (_span.Settled) return;
            var merged = (JsonObject)_span.Attributes.DeepClone();
            foreach (var (k, v) in CopyAttributes(attributes)) merged[k] = v?.DeepClone();
            _span.Attributes = merged;
        }
        public void SetStatus(TelemetryStatus status)
        {
            if (_span.Settled) return;
            _span.Status = CopyStatus(status);
            _span.ExplicitStatus = true;
        }
    }

    public Task<T> StartSpanAsync<T>(SpanOptions options, Func<TelemetrySpan, Task<T>> callback) =>
        StartInMemorySpanAsync(null, options, callback);

    public TelemetryCarrier? Inject(TelemetryContext context) =>
        _carriers.TryGetValue(context, out var carrier) ? new TelemetryCarrier(carrier) : null;

    public TelemetryContext Extract(TelemetryCarrier? carrier)
    {
        if (carrier is null ||
            !carrier.TryGetValue("pi-memory-scope", out var scope) ||
            !carrier.TryGetValue("pi-memory-span", out var span) ||
            !carrier.TryGetValue("pi-memory-trace", out var trace))
            return this;
        var context = new TelemetryCarrier { ["pi-memory-scope"] = scope, ["pi-memory-span"] = span, ["pi-memory-trace"] = trace };
        int? localId = null;
        if (scope == _scope && int.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) localId = parsed;
        var parent = new ExtractedContext(this, context, localId);
        _carriers[parent] = new TelemetryCarrier(context);
        return parent;
    }

    private sealed class ExtractedContext : TelemetryContext
    {
        private readonly InMemoryTelemetryContext _owner;
        private readonly Dictionary<string, string> _carrier;
        private readonly int? _localId;
        public ExtractedContext(InMemoryTelemetryContext owner, Dictionary<string, string> carrier, int? localId)
        { _owner = owner; _carrier = carrier; _localId = localId; }
        public TelemetryMetrics? Metrics => _owner;
        public TelemetryPropagation? Propagation => _owner;
        public Task<T> StartSpanAsync<T>(SpanOptions options, Func<TelemetrySpan, Task<T>> callback) =>
            _owner.StartInMemorySpanAsync(new InMemoryParent { Context = _carrier, LocalId = _localId }, options, callback);
    }

    private sealed class CounterImpl : ITelemetryCounter
    {
        private readonly InMemoryTelemetryContext _owner; private readonly string _name; private readonly InstrumentOptions? _options;
        public CounterImpl(InMemoryTelemetryContext owner, string name, InstrumentOptions? options) { _owner = owner; _name = name; _options = options; }
        public void Add(double value, SpanAttributes? attributes = null) => _owner.RecordMeasurement("counter", _name, _options, null, value, attributes, null);
    }
    private sealed class UpDownCounterImpl : ITelemetryUpDownCounter
    {
        private readonly InMemoryTelemetryContext _owner; private readonly string _name; private readonly InstrumentOptions? _options;
        public UpDownCounterImpl(InMemoryTelemetryContext owner, string name, InstrumentOptions? options) { _owner = owner; _name = name; _options = options; }
        public void Add(double value, SpanAttributes? attributes = null) => _owner.RecordMeasurement("upDownCounter", _name, _options, null, value, attributes, null);
    }
    private sealed class HistogramImpl : ITelemetryHistogram
    {
        private readonly InMemoryTelemetryContext _owner; private readonly string _name; private readonly HistogramOptions? _options;
        public HistogramImpl(InMemoryTelemetryContext owner, string name, HistogramOptions? options) { _owner = owner; _name = name; _options = options; }
        public void Record(double value, SpanAttributes? attributes = null, TelemetryContext? context = null) =>
            _owner.RecordMeasurement("histogram", _name, _options, _options?.Boundaries, value, attributes, context);
    }

    public ITelemetryCounter Counter(string name, InstrumentOptions? options = null) => new CounterImpl(this, name, options);
    public ITelemetryUpDownCounter UpDownCounter(string name, InstrumentOptions? options = null) => new UpDownCounterImpl(this, name, options);
    public ITelemetryHistogram Histogram(string name, HistogramOptions? options = null) => new HistogramImpl(this, name, options);

    private void RecordMeasurement(string kind, string name, InstrumentOptions? options, IReadOnlyList<double>? boundaries, double value, SpanAttributes? attributes, TelemetryContext? context)
    {
        Dictionary<string, string>? carrier = null;
        if (context is not null && _carriers.TryGetValue(context, out var c)) carrier = new Dictionary<string, string>(c);
        _measurements.Add(new MeasurementRow
        {
            IntervalMs = Math.Floor(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 10000.0) * 10000.0,
            Measurement = new RecordedTelemetryMeasurement
            {
                Kind = kind,
                Name = name,
                Description = options?.Description,
                Unit = options?.Unit,
                Boundaries = boundaries is null ? null : boundaries.ToList(),
                Value = value,
                Attributes = CopyAttributes(attributes?.ToJson()),
                Context = carrier,
            },
        });
    }

    private List<StoredSpan> StoredSpans()
    {
        var list = new List<StoredSpan>();
        foreach (var span in _spans.Where(s => s.Settled))
        {
            list.Add(new StoredSpan
            {
                Id = CarrierId(span.Context),
                TraceId = span.Context["pi-memory-trace"],
                ParentId = span.ParentContext is null ? null : CarrierId(span.ParentContext),
                Name = span.Name,
                StartedMs = span.StartedMs,
                EndedMs = span.EndedMs!.Value,
                Attributes = CopyAttributes(span.Attributes),
                Events = span.Events.Select(e => new StoredSpanEvent { Name = e.Name, TimeMs = e.TimeMs, Attributes = CopyAttributes(e.Attributes) }).ToList(),
                Links = span.Links.Select(l => new StoredSpanLink
                {
                    TraceId = l.Context["pi-memory-trace"],
                    SpanId = CarrierId(l.Context),
                    Attributes = CopyAttributes(l.Attributes),
                }).ToList(),
                Status = CopyStatus(span.Status),
            });
        }
        return list.OrderBy(s => s.StartedMs).ThenBy(s => s.Id, StringComparer.Ordinal).ToList();
    }

    public Task<StoredTrace?> GetTrace(string traceId)
    {
        var spans = StoredSpans().Where(s => s.TraceId == traceId).ToList();
        return Task.FromResult<StoredTrace?>(spans.Count > 0 ? new StoredTrace { TraceId = traceId, Spans = spans } : null);
    }

    public Task<(List<StoredTrace> Traces, string? Cursor)> FindTraces(TraceQuery? query = null)
    {
        query ??= new TraceQuery();
        var limit = query.Limit ?? 20;
        double? afterMs = null; string? afterId = null;
        if (query.Cursor is not null)
        {
            var cursor = PiJson.Parse(query.Cursor) as JsonArray;
            if (cursor is not null && cursor.Count >= 2)
            {
                afterMs = PiJson.ToDouble(cursor[0]);
                afterId = cursor[1]?.GetValue<string>();
            }
        }
        var grouped = new List<(string TraceId, List<StoredSpan> Spans)>();
        foreach (var span in StoredSpans())
        {
            var idx = grouped.FindIndex(g => g.TraceId == span.TraceId);
            if (idx < 0) grouped.Add((span.TraceId, new List<StoredSpan> { span }));
            else grouped[idx].Spans.Add(span);
        }
        var matches = grouped.Where(trace =>
        {
            var first = trace.Spans[0];
            if (query.Name is not null && first.Name != query.Name) return false;
            if (query.StartMin is not null && first.StartedMs < query.StartMin.Value) return false;
            if (query.StartMax is not null && first.StartedMs > query.StartMax.Value) return false;
            if (afterMs is not null && afterId is not null &&
                !(first.StartedMs < afterMs.Value || (first.StartedMs == afterMs.Value && string.CompareOrdinal(trace.TraceId, afterId) > 0)))
                return false;
            if (query.Errors == true && !trace.Spans.Any(s => s.Status.Status == "error")) return false;
            if (query.Attributes is not null)
            {
                var matchesAttributes = trace.Spans.Any(span =>
                    query.Attributes.All(kv => AttributesEqual(span.Attributes, kv.Key, kv.Value)));
                if (!matchesAttributes) return false;
            }
            return true;
        })
        .OrderByDescending(t => t.Spans[0].StartedMs)
        .ThenBy(t => t.TraceId, StringComparer.Ordinal)
        .ToList();
        var traces = matches.Take(limit).Select(t => new StoredTrace { TraceId = t.TraceId, Spans = t.Spans }).ToList();
        string? nextCursor = null;
        if (matches.Count > limit)
        {
            var last = traces[^1];
            nextCursor = PiJson.Stringify(new JsonArray(last.Spans[0].StartedMs, last.TraceId));
        }
        return Task.FromResult((traces, nextCursor));
    }

    private static bool AttributesEqual(JsonObject attributes, string key, JsonNode? expected)
    {
        if (!attributes.TryGetPropertyValue(key, out var actual)) return false;
        return PiJson.Stringify(actual) == PiJson.Stringify(expected);
    }

    public Task<List<StoredMetric>> FindMetrics(MetricQuery query)
    {
        var list = new List<StoredMetric>();
        foreach (var row in _measurements)
        {
            var m = row.Measurement;
            if (m.Name != query.Name) continue;
            if (query.StartMin is not null && row.IntervalMs < query.StartMin.Value) continue;
            if (query.StartMax is not null && row.IntervalMs > query.StartMax.Value) continue;
            if (query.Attributes is not null && !query.Attributes.All(kv => AttributesEqual(m.Attributes, kv.Key, kv.Value))) continue;
            list.Add(new StoredMetric
            {
                IntervalMs = row.IntervalMs,
                Name = m.Name,
                Kind = m.Kind,
                Unit = m.Unit,
                Attributes = CopyAttributes(m.Attributes),
                Count = 1,
                Sum = m.Value,
                Min = m.Value,
                Max = m.Value,
            });
        }
        return Task.FromResult(list);
    }

    public List<RecordedTelemetryMeasurement> GetMetrics() => _measurements.Select(r => new RecordedTelemetryMeasurement
    {
        Kind = r.Measurement.Kind,
        Name = r.Measurement.Name,
        Description = r.Measurement.Description,
        Unit = r.Measurement.Unit,
        Boundaries = r.Measurement.Boundaries?.ToList(),
        Value = r.Measurement.Value,
        Attributes = CopyAttributes(r.Measurement.Attributes),
        Context = r.Measurement.Context is null ? null : new Dictionary<string, string>(r.Measurement.Context),
    }).ToList();

    public List<RecordedTelemetrySpan> GetSpans() => _spans.Select(span => new RecordedTelemetrySpan
    {
        Id = span.Id,
        ParentId = span.ParentId,
        Context = new Dictionary<string, string>(span.Context),
        ParentContext = span.ParentContext is null ? null : new Dictionary<string, string>(span.ParentContext),
        Links = span.Links.Select(l => new RecordedTelemetryLink { Context = new Dictionary<string, string>(l.Context), Attributes = CopyAttributes(l.Attributes) }).ToList(),
        Name = span.Name,
        Attributes = CopyAttributes(span.Attributes),
        Events = span.Events.Select(e => new RecordedTelemetryEvent { Name = e.Name, Attributes = CopyAttributes(e.Attributes) }).ToList(),
        Status = CopyStatus(span.Status),
        Settled = span.Settled,
        EndSequence = span.EndSequence,
    }).ToList();
}

public sealed class TelemetryException : Exception
{
    public string TelemetryName { get; }
    public TelemetryException(string name, string message) : base(message) { TelemetryName = name; }
}

public static class NoopTelemetry
{
    private sealed class NoopCounter : ITelemetryCounter { public void Add(double value, SpanAttributes? attributes = null) { } }
    private sealed class NoopUpDownCounter : ITelemetryUpDownCounter { public void Add(double value, SpanAttributes? attributes = null) { } }
    private sealed class NoopHistogram : ITelemetryHistogram { public void Record(double value, SpanAttributes? attributes = null, TelemetryContext? context = null) { } }
    private sealed class NoopMetrics : TelemetryMetrics
    {
        public ITelemetryCounter Counter(string name, InstrumentOptions? options = null) => new NoopCounter();
        public ITelemetryUpDownCounter UpDownCounter(string name, InstrumentOptions? options = null) => new NoopUpDownCounter();
        public ITelemetryHistogram Histogram(string name, HistogramOptions? options = null) => new NoopHistogram();
    }
    private sealed class NoopPropagation : TelemetryPropagation
    {
        public TelemetryCarrier? Inject(TelemetryContext context) => null;
        public TelemetryContext Extract(TelemetryCarrier? carrier) => Context;
    }
    private sealed class NoopSpan : TelemetrySpan
    {
        public TelemetryMetrics? Metrics => MetricsInstance;
        public TelemetryPropagation? Propagation => PropagationInstance;
        public Task<T> StartSpanAsync<T>(SpanOptions options, Func<TelemetrySpan, Task<T>> callback) => callback(this);
        public void AddLink(SpanLink link) { }
        public void AddEvent(string name, JsonObject? attributes = null) { }
        public void SetAttributes(JsonObject attributes) { }
        public void SetStatus(TelemetryStatus status) { }
    }
    public static readonly TelemetryMetrics MetricsInstance = new NoopMetrics();
    public static readonly TelemetryPropagation PropagationInstance = new NoopPropagation();
    public static readonly TelemetrySpan Context = new NoopSpan();
    public static TelemetryMetrics Metrics => MetricsInstance;
    public static TelemetryPropagation Propagation => PropagationInstance;
}

public sealed class TypedTelemetryMetrics
{
    private readonly TelemetryMetrics _metrics;
    private readonly Dictionary<string, JsonObject> _definitions;
    public TypedTelemetryMetrics(TelemetryMetrics metrics, Dictionary<string, JsonObject> definitions)
    { _metrics = metrics; _definitions = definitions; }
    public ITelemetryCounter Counter(string name)
    {
        _definitions.TryGetValue(name, out var def);
        return _metrics.Counter(name, def is null ? null : new InstrumentOptions { Description = PiJson.Str(def, "description"), Unit = PiJson.Str(def, "unit") });
    }
    public ITelemetryUpDownCounter UpDownCounter(string name)
    {
        _definitions.TryGetValue(name, out var def);
        return _metrics.UpDownCounter(name, def is null ? null : new InstrumentOptions { Description = PiJson.Str(def, "description"), Unit = PiJson.Str(def, "unit") });
    }
    public ITelemetryHistogram Histogram(string name)
    {
        _definitions.TryGetValue(name, out var def);
        return _metrics.Histogram(name, def is null ? null : new HistogramOptions
        {
            Description = PiJson.Str(def, "description"),
            Unit = PiJson.Str(def, "unit"),
            Boundaries = PiJson.Arr(def, "boundaries")?.Select(x => x is JsonValue v && v.TryGetValue<double>(out var d) ? d : x is JsonValue iv && iv.TryGetValue<int>(out var i) ? i : 0).ToList(),
        });
    }
}

public sealed class TypedSpanStarter
{
    private readonly TelemetryContext _context;
    public TypedSpanStarter(TelemetryContext context) { _context = context; }
    public Task<T> StartSpanAsync<T>(string name, JsonObject? attributes, Func<TelemetrySpan, TypedSpanStarter, Task<T>> callback) =>
        _context.StartSpanAsync(new SpanOptions { Name = name, Attributes = attributes }, span => callback(span, new TypedSpanStarter(span)));
}

public static class TelemetryHelpers
{
    public static JsonObject DefineSchema(JsonObject schema) => schema;

    public static TypedTelemetryMetrics CreateTypedMetrics(TelemetryMetrics metrics, IEnumerable<JsonObject> schemas)
    {
        var definitions = new Dictionary<string, JsonObject>();
        foreach (var schema in schemas)
            if (PiJson.Obj(schema, "metrics") is { } m)
                foreach (var (name, def) in m)
                    if (def is JsonObject d) definitions[name] = d;
        return new TypedTelemetryMetrics(metrics, definitions);
    }

    public static TypedSpanStarter CreateTypedSpanStarter(TelemetryContext context, IEnumerable<JsonObject> schemas) => new(context);

    private static readonly Regex Control = new("[\\u0000-\\u001f\\u007f-\\u009f]", RegexOptions.Compiled);
    private static string Escaped(string text) => Control.Replace(text, m => "\\u" + ((int)m.Value[0]).ToString("x4"));

    private static double Microseconds(double ms) => Math.Round(ms * 1000.0, MidpointRounding.AwayFromZero) / 1000.0;

    private static string FormatAttributes(JsonObject? attributes)
    {
        if (attributes is null) return "";
        var sb = new System.Text.StringBuilder();
        foreach (var (key, value) in attributes)
            sb.Append(' ').Append(Escaped(key)).Append('=').Append(PiJson.Stringify(value));
        return sb.ToString();
    }

    public static string RenderTrace(IEnumerable<StoredSpan> spans)
    {
        var list = spans.ToList();
        var byId = new Dictionary<string, StoredSpan>();
        foreach (var span in list) byId[span.Id] = span;
        var roots = new List<StoredSpan>();
        var children = new Dictionary<string, List<StoredSpan>>();
        foreach (var span in byId.Values.OrderBy(s => s.StartedMs))
        {
            if (span.ParentId is null || !byId.ContainsKey(span.ParentId)) roots.Add(span);
            else
            {
                if (!children.TryGetValue(span.ParentId, out var siblings)) children[span.ParentId] = siblings = new();
                siblings.Add(span);
            }
        }
        var lines = new List<string>();
        var pending = new Stack<(StoredSpan Span, int Depth)>();
        roots.Reverse();
        foreach (var root in roots) pending.Push((root, 0));
        while (pending.Count > 0)
        {
            var (span, depth) = pending.Pop();
            var indent = new string(' ', depth * 2);
            var error = "";
            if (span.Status.Status == "error")
            {
                error = " error";
                if (span.Status.Error is not null)
                    error += $" {Escaped(span.Status.Error.Name)}: {Escaped(span.Status.Error.Message)}";
            }
            lines.Add($"{indent}{Escaped(span.Name)}{FormatAttributes(span.Attributes)} ({Microseconds(span.EndedMs - span.StartedMs).ToString(CultureInfo.InvariantCulture)}ms){error}");
            foreach (var ev in span.Events)
                lines.Add($"{indent}  · {Escaped(ev.Name)}{FormatAttributes(ev.Attributes)} (+{Microseconds(ev.TimeMs).ToString(CultureInfo.InvariantCulture)}ms)");
            foreach (var link in span.Links)
                lines.Add($"{indent}  → link trace {Escaped(link.TraceId)} span {Escaped(link.SpanId)}{FormatAttributes(link.Attributes)}");
            if (children.TryGetValue(span.Id, out var descendants))
                for (var i = descendants.Count - 1; i >= 0; i--) pending.Push((descendants[i], depth + 1));
        }
        return string.Join("\n", lines);
    }
}
