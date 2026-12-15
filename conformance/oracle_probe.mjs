import { readFileSync, writeFileSync, mkdirSync } from "node:fs";
import { execFileSync } from "node:child_process";
import { dirname, resolve, relative, sep } from "node:path";
import { pathToFileURL } from "node:url";

const root = resolve(import.meta.dirname, "..");
const dist = resolve(root, ".oracle/pi/packages/coding-agent/dist");
const load = (rel) => import(pathToFileURL(resolve(dist, rel)).href);

const [probe, inputPath, outputPath] = process.argv.slice(2);
if (!probe || !inputPath || !outputPath) {
  console.error("usage: oracle_probe.mjs <probe> <input.json> <output.json>");
  process.exit(2);
}
const input = JSON.parse(readFileSync(inputPath, "utf8"));
let result;
try {
  if (probe === "keybindings") {
    const { KeybindingsManager, useWindowsKeybindings } = await load("core/keybindings.js");
    const op = input.op ?? "load";
    if (op === "platform-defaults") {
      const cases = [];
      const script = `const platform = process.argv[1]; Object.defineProperty(process, "platform", { value: platform }); const keys = JSON.parse(process.argv[2]); const { KEYBINDINGS } = await import(process.argv[3]); const out = {}; for (const k of keys) out[k] = KEYBINDINGS[k] ? (Array.isArray(KEYBINDINGS[k].defaultKeys) ? KEYBINDINGS[k].defaultKeys : [KEYBINDINGS[k].defaultKeys]) : null; console.log(JSON.stringify(out));`;
      const moduleUrl = pathToFileURL(resolve(dist, "core/keybindings.js")).href + "?platform-probe=" + Date.now();
      for (const item of input.cases ?? []) {
        const env = { ...process.env };
        delete env.WSL_DISTRO_NAME; delete env.WSL_INTEROP; delete env.WSLENV; delete env.WT_SESSION;
        for (const [k, v] of Object.entries(item.env ?? {})) env[k] = v;
        const stdout = execFileSync(process.execPath, ["--input-type=module", "-e", script, item.platform, JSON.stringify(item.keys ?? []), moduleUrl], { env, encoding: "utf8" });
        cases.push(JSON.parse(stdout.trim()));
      }
      result = { cases };
    } else if (op === "windows-check") {
      const results = [];
      for (const item of input.cases ?? []) {
        results.push(useWindowsKeybindings(item.platform, item.env ?? {}));
      }
      result = { results };
    } else {
      const agentDir = process.env.PI_CODING_AGENT_DIR;
      const cases = [];
      for (const c of input.cases ?? []) {
        const path = resolve(agentDir, "keybindings.json");
        if (c.content !== undefined && c.content !== null) {
          mkdirSync(agentDir, { recursive: true });
          writeFileSync(path, c.content, "utf8");
        }
        const manager = KeybindingsManager.create(agentDir);
        const keys = {};
        for (const keyName of c.getKeys ?? []) keys[keyName] = manager.getKeys(keyName);
        cases.push({
          name: c.name ?? "",
          loadError: manager.getLoadError() ?? null,
          userBindings: manager.getUserBindings(),
          keys,
          resolved: manager.getEffectiveConfig(),
        });
      }
      result = { cases };
    }
  } else if (probe === "telemetry") {
    const telemetry = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/telemetry/dist/index.js")).href);
    const { renderTrace } = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/telemetry/dist/render.js")).href);
    const { InMemoryTelemetryContext, NOOP_TELEMETRY_CONTEXT, NOOP_TELEMETRY_PROPAGATION, createTypedMetrics, createTypedSpanStarter } = telemetry;
    const attrs = (a) => JSON.parse(JSON.stringify(a ?? {}));
    const carrier = (c) => (c === undefined || c === null ? null : { ...c });
    const status = (s) => ({ status: s.status, ...(s.error === undefined ? {} : { error: { name: s.error.name, message: s.error.message } }) });
    const storedSpanJson = (sp) => ({
      id: sp.id, traceId: sp.traceId, parentId: sp.parentId ?? null, name: sp.name,
      startedMs: sp.startedMs, endedMs: sp.endedMs, attributes: attrs(sp.attributes),
      events: sp.events.map((e) => ({ name: e.name, timeMs: e.timeMs, attributes: attrs(e.attributes) })),
      links: sp.links.map((l) => ({ traceId: l.traceId, spanId: l.spanId, attributes: attrs(l.attributes) })),
      status: status(sp.status),
    });
    const storedTraceJson = (t) => ({ traceId: t.traceId, spans: t.spans.map(storedSpanJson) });
    const recordedSpanJson = (sp) => ({
      id: sp.id, parentId: sp.parentId ?? null, context: carrier(sp.context), parentContext: carrier(sp.parentContext),
      links: sp.links.map((l) => ({ context: carrier(l.context), attributes: attrs(l.attributes) })),
      name: sp.name, attributes: attrs(sp.attributes),
      events: sp.events.map((e) => ({ name: e.name, attributes: attrs(e.attributes) })),
      status: status(sp.status), settled: sp.settled, endSequence: sp.endSequence ?? null,
    });
    const measurementJson = (m) => ({
      kind: m.kind, name: m.name, value: m.value, attributes: attrs(m.attributes), context: carrier(m.context),
      ...(m.description === undefined ? {} : { description: m.description }),
      ...(m.unit === undefined ? {} : { unit: m.unit }),
      ...(m.boundaries === undefined ? {} : { boundaries: [...m.boundaries] }),
    });
    const ctx = new InMemoryTelemetryContext();
    let rootSpan; let childSpan;
    const ctx2 = new InMemoryTelemetryContext();
    let otherSpan;
    await ctx2.startSpan({ name: "other", attributes: { remote: true } }, (span) => { otherSpan = span; return 0; });
    const otherContext = otherSpan;
    await ctx.startSpan({
      name: "root",
      attributes: { env: "test", number: 42, tags: ["a", "b"] },
      links: [{ context: otherContext, attributes: { kind: "external" } }],
    }, async (span) => {
      rootSpan = span;
      span.addEvent("start", { phase: 1 });
      span.setAttributes({ extra: "merged" });
      await span.startSpan({ name: "child", attributes: { n: 2 } }, (child) => {
        childSpan = child;
        child.addLink({ context: otherContext, attributes: { from: "child" } });
        child.addEvent("child_event", { ok: true });
        return 7;
      });
      return 1;
    });
    await ctx.startSpan({ name: "explicit-error" }, (span) => {
      span.setStatus({ status: "error", error: { name: "Custom", message: "explicit" } });
      throw new Error("ignored");
    }).catch(() => {});
    await ctx.startSpan({ name: "throws" }, () => { throw new Error("boom"); }).catch(() => {});
    const lateResult = await childSpan.startSpan({ name: "late" }, () => 99);
    const carrierResult = ctx.inject(rootSpan);
    const extracted = ctx.extract(carrierResult);
    await extracted.startSpan({ name: "extracted-child" }, () => 0);
    await ctx.extract({ "pi-memory-scope": "x" }).startSpan({ name: "fallback-child" }, () => 0);
    const unknownInject = ctx.inject(otherContext) !== undefined;
    const malformedInject = ctx.inject({ metrics: null, propagation: null, startSpan: async () => null }) !== undefined;
    ctx.counter("requests", { description: "Request count", unit: "1" }).add(2, { route: "/a" });
    ctx.counter("requests", { description: "Request count", unit: "1" }).add(1, { route: "/b" });
    ctx.upDownCounter("inflight").add(-1);
    ctx.histogram("latency", { description: "Latency", unit: "ms", boundaries: [1, 5, 10] }).record(3, { route: "/a" }, childSpan);
    const metrics = ctx.getMetrics();
    const requestMetrics = await ctx.findMetrics({ name: "requests" });
    const requestA = await ctx.findMetrics({ name: "requests", attributes: { route: "/a" } });
    const interval = requestMetrics.length > 0 ? requestMetrics[0].intervalMs : 0;
    const boundedIn = await ctx.findMetrics({ name: "requests", startMin: interval, startMax: interval });
    const boundedOut = await ctx.findMetrics({ name: "requests", startMin: interval + 10000 });
    const traceId = carrierResult["pi-memory-trace"];
    const trace = await ctx.getTrace(traceId);
    const byName = await ctx.findTraces({ name: "root" });
    const byAttr = await ctx.findTraces({ attributes: { env: "test" } });
    const errors = await ctx.findTraces({ errors: true });
    const page1 = await ctx.findTraces({ limit: 1 });
    const page2 = page1.cursor === undefined ? { traces: [], cursor: undefined } : await ctx.findTraces({ limit: 1, cursor: page1.cursor });
    const typedCtx = new InMemoryTelemetryContext();
    const schema = {
      version: 1,
      metrics: {
        typed_counter: { description: "Typed", unit: "ms", kind: "counter", attributes: {} },
        typed_hist: { description: "Hist", unit: "ms", kind: "histogram", boundaries: [1, 5], attributes: {} },
      },
      spans: {},
    };
    const typedMetrics = createTypedMetrics(typedCtx, [schema]);
    typedMetrics.counter("typed_counter").add(4, { x: true });
    typedMetrics.histogram("typed_hist").record(2, undefined, typedCtx);
    const typedStarter = createTypedSpanStarter(typedCtx, [schema]);
    await typedStarter("outer", { a: 1 }, async (outer, startChild) => {
      await startChild("inner", { b: 2 }, () => 1);
      return 0;
    });
    const noopValue = await NOOP_TELEMETRY_CONTEXT.startSpan({ name: "noop" }, async (span) => {
      span.addEvent("x", { y: 1 });
      span.setStatus({ status: "error" });
      await span.startSpan({ name: "noop-child" }, () => 1);
      return 123;
    });
    const noopInject = NOOP_TELEMETRY_PROPAGATION.inject(NOOP_TELEMETRY_CONTEXT) === undefined;
    const noopExtractIsRoot = NOOP_TELEMETRY_PROPAGATION.extract({ a: "b" }) === NOOP_TELEMETRY_CONTEXT;
    const synthetic = [
      { id: "s1", traceId: "t1", name: "root\nname", startedMs: 1000.123, endedMs: 1001.5, attributes: { k: "v", "bad\u0001key": [1, 2] }, events: [{ name: "ev\tent", timeMs: 0.25, attributes: { ok: true } }], links: [{ traceId: "t\u0000x", spanId: "s9", attributes: { l: 1 } }], status: { status: "ok" } },
      { id: "s2", traceId: "t1", parentId: "s1", name: "child", startedMs: 1000.2, endedMs: 1000.7, attributes: {}, events: [], links: [], status: { status: "error", error: { name: "Err", message: "bad\nmsg" } } },
      { id: "s3", traceId: "t2", parentId: "missing", name: "orphan", startedMs: 1000.3, endedMs: 1000.4, attributes: {}, events: [], links: [], status: { status: "error" } },
    ];
    result = {
      spans: ctx.getSpans().map(recordedSpanJson),
      metrics: metrics.map(measurementJson),
      typedMetrics: typedCtx.getMetrics().map(measurementJson),
      typedSpans: typedCtx.getSpans().map(recordedSpanJson),
      trace: trace === undefined ? null : storedTraceJson(trace),
      byName: { count: byName.traces.length, names: byName.traces.map((t) => t.spans[0].name) },
      byAttr: { count: byAttr.traces.length },
      errors: { count: errors.traces.length, names: errors.traces.flatMap((t) => t.spans).filter((sp) => sp.status.status === "error").map((sp) => sp.name) },
      page1: { hasCursor: page1.cursor !== undefined, names: page1.traces.map((t) => t.spans[0].name) },
      page2: { hasCursor: page2.cursor !== undefined, names: page2.traces.map((t) => t.spans[0].name) },
      findMetrics: {
        requests: requestMetrics.map((m) => ({ name: m.name, kind: m.kind, unit: m.unit ?? null, attributes: attrs(m.attributes), count: m.count, sum: m.sum, min: m.min, max: m.max })),
        requestACount: requestA.length,
        boundedIn: boundedIn.length,
        boundedOut: boundedOut.length,
      },
      inject: { own: ctx.inject(rootSpan) !== undefined, other: unknownInject, foreignUnknown: unknownInject, noopCtx: malformedInject },
      carrier: carrier(carrierResult),
      lateResult,
      noop: { value: noopValue, inject: noopInject, extractIsRoot: noopExtractIsRoot },
      render: renderTrace(synthetic),
    };
  } else if (probe === "session-export-jsonl") {
    const { SessionManager } = await load("core/session-manager.js");
    const { exportSessionToJsonl } = await load("core/session-export.js");
    const cwd = process.cwd();
    const sessionFile = resolve(cwd, input.file ?? "session.jsonl");
    const manager = SessionManager.open(sessionFile);
    const output = input.output;
    const trailing = input.trailing === true;
    const createTrailingEntries = trailing
      ? (parentId, timestamp) => [
          {
            type: "custom",
            customType: "pi.share",
            id: "abcd1234",
            parentId,
            timestamp,
            data: { note: "trailing" },
          },
        ]
      : undefined;
    const exported = exportSessionToJsonl(manager, output, createTrailingEntries);
    const text = readFileSync(exported, "utf8");
    const records = text.split("\n").filter((line) => line.length > 0).map((line) => JSON.parse(line));
    const relativePath = relative(cwd, exported).split(sep).join("/");
    result = { path: relativePath, records, endsWithNewline: text.endsWith("\n") };
  } else {
    throw new Error(`unknown probe: ${probe}`);
  }
  mkdirSync(dirname(resolve(outputPath)), { recursive: true });
  writeFileSync(outputPath, JSON.stringify(result, null, 2), "utf8");
} catch (error) {
  console.error(error instanceof Error ? error.message : String(error));
  process.exit(1);
}
