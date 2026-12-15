# Telemetry

Matrix: `TELEM-001`. Fixture: `telemetry_contracts`.

pi-telemetry provides vendor-neutral context/span contracts, a no-op implementation, an in-memory
recorder/probability store, metrics instruments, typed schema helpers and trace rendering. C# port
API lives in `PiSharp.Core.Telemetry`; fixture `telemetry_contracts` exercises the same operations
against the pinned reference `@earendil-works/pi-telemetry` package via the conformance probe.

## Contracts

- `TelemetryCarrier` is an opaque string map. `TelemetryPropagation.inject(context)` returns a
  detached copy of the carrier for a known span/context or `undefined`/null; `extract(carrier)`
  returns the root context for missing, non-string, or unknown fields, otherwise a child-capability
  context that starts spans with the carrier's trace/parent identity.
- `SpanOptions` has `name`, optional attributes (undefined values dropped; arrays copied) and
  optional links `{context, attributes?}` whose context must be a known span/context (unknown links
  are ignored).
- `TelemetrySpan` provides `addLink`, `addEvent(name, attributes?)`, `setAttributes` (merge into
  existing attributes) and `setStatus(status)`. Methods after settlement are ignored. Spans record
  a `startedMs`, `endedMs`, status (`ok` or `error` with optional `{name,message}`), events with
  time relative to span start, links, and numeric local `parentId` (`null` for roots or external
  parents). A callback exception sets status error from the exception name/message unless status was
  explicitly set, then rethrows. A settled parent starts an inert no-op child; nested inert spans
  still invoke callbacks and return values without recording. Observation order is span-start order;
  stored traces sort settled spans by `startedMs` then id.
- `InMemoryTelemetryContext` implements context, propagation, metrics and store. Each instance has a
  private random scope; carriers contain `pi-memory-scope`, `pi-memory-span`, `pi-memory-trace`
  (`<scope>:<rootId>`). Cross-recorder links keep their owning context's carrier; inject/extract
  operate on process-wide known contexts. `getSpans()` returns detached snapshots including
  `context`, `parentContext`, links, events, status, settled and endSequence; `getMetrics()` returns
  detached measurements in recording order.
- `findTraces(query)` groups settled spans by traceId, filtering on earliest-span `name`, inclusive
  `startMin`/`startMax`, `errors: true` (any error span), and `attributes` (every equality must
  match one span); sorts newest first then traceId ascending; returns `limit` (default 20) traces
  and a cursor `[startedMs, traceId]` when more remain. `getTrace(traceId)` returns the trace's
  spans or undefined. `findMetrics(query)` filters recordings by name, inclusive interval bounds
  (`intervalMs = floor(now/10000)*10000`) and attribute equalities, returning count-1 rows with
  sum/min/max equal to the value.
- Safer component: `TelemetryStatus.ok`/`error`; `TelemetryException` carries explicit error name.

## Metrics and typed schemas

`TelemetryMetrics` has `counter(name, {description?,unit?})`, `upDownCounter(...)`, and
`histogram(name, {description?,unit?,boundaries?})`; counters/upDown expose `add(value,
attributes?)`, histograms expose `record(value, attributes?, context?)`. No-op instruments freeze
and discard metadata and measurements.

`defineTelemetrySchema` returns its schema unchanged (schema values are used for type inference
only; no runtime schema validation is performed). `createTypedSpanStarter(context, schemas)` binds
an explicit parent and returns a function `(name, attributes, callback(span, startChildSpan))`
whose child starter recursively binds the child context. `createTypedMetrics(metrics, schemas)`
merges metric definitions across schemas by name and delegates instrument creation with the
definition's description/unit/boundaries metadata.

`NOOP_TELEMETRY_CONTEXT` (a `TelemetrySpan`), `NOOP_TELEMETRY_METRICS` and
`NOOP_TELEMETRY_PROPAGATION` form the shared no-op implementation: callbacks run, nested
`startSpan` calls run, no events/measurements/contexts are retained, `inject` returns undefined,
and `extract` returns the no-op context itself.

## Rendering

`renderTrace(spans)` renders a chronological forest (missing parents treated as roots). Each span
line is `<indent><name><attributes> (<duration>ms)[ error <errorName>: <errorMessage>]` where
indent is two spaces per depth, attributes are ` key=<JSON value>` pairs in object order,
durations are rounded to microseconds, and control characters C0/C1/DEL in ids, names, attribute
keys, and error text are escaped as lowercase `\uXXXX` (attribute values are JSON). Event lines
follow as `  · <name><attributes> (+<time>ms)`; link lines as
`  → link trace <traceId> span <spanId><attributes>`. Child spans are depth-first in start order.

Fixture `telemetry_contracts` covers nested spans, attributes, links across recorders, events,
explicit/exception errors, settled inert children, propagation extract/inject (own, cross-recorder,
malformed), trace and metric queries/pagination, typed metrics/spans, no-op behavior and
`renderTrace` control escaping (`TELEM-001`).
