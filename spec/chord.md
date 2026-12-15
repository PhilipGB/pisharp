# Chord distributed object runtime

Matrix: `CHORD-001`, `CHORD-002` (**Verified**; fixtures `chord_contracts` and `chord_surfaces_contracts`, test `conformance/tests/test_chord.py`).

Chord builds applications from **objects** that live in one or more processes (server, workers,
browser tabs) and keep running while plugins are reloaded. The full contract is large; the
language-independent surface summarized here is the implementation target.

### Deterministic conformance coverage (`CHORD-001`, `CHORD-002`)

`conformance/fixtures/chord_contracts` (`conformance/tests/test_chord.py`) locks the schema
snapshot/fingerprint rules, local/remote contract declarations and member ordering/fingerprints,
structured error/failure serialization, and immutable delta application/validation cases.
`conformance/fixtures/chord_surfaces_contracts` locks delta wire codec and pending-op folding,
output sanitization/UTF-8 limits/bounded buffers and skip accounting, explicit context/cancellation
values, and shared locale/theme/formatting helpers. The host/object/link/store/derive/job/plugin
and HTTP/worker/browser/sqlite/sync runtime surfaces above are specified as integration contracts
over these deterministic value/serialization layers; the conformance oracle fixtures do not claim
to exercise live multi-process deployment.

## Object runtime (`CHORD-001`)

- **Contracts and objects**: an object type is a runtime value with a name, params selecting the
  instance, host, members (state and methods) and version, described with pi-schema builders.
  `local`/`remote`/`method`/`obj`/`str`/etc. construct contracts. Members declare typed state
  and methods; calls validate params/results.
- **Facets and hosts**: a facet is a plugin's declarations for one host: the types it serves and
  contributions to registries. A factory only declares; `createHost` activates. References are
  live and hydrated once `get` resolves, work the same locally and across links, and keep their
  object alive. Hosts manage object identity by `(type, params, principal)`.
- **Principals and links**: every call carries a principal; links stamp it, app types it, and
  objects are kept per principal key. Links come in pairs (`memoryLinkPair`) or transports (IPC,
  WebSocket) and preserve ordering/backpressure/lifecycle. `ChordError`/`isChordError` carry
  structured remote error codes and messages.
- **Documents and store**: objects own named JSON documents written in transactions and
  persisted in Chord's store. `openStore`, `defineTable`, queries, export/import, schema
  migrations and optimistic transaction conflict handling follow the store contract. Store
  costs are bounded with `BOUND_LIMIT` where supported.
- **Derives and natives**: `constant`, `mapShared`, derives compute values from watchables and
  fan out to watchers; `Watch`/`NativeWatch` deliver coherent ordered snapshots and operation
  batches.
- **Routines, jobs and cancellation**: `defineJob` declares owned work that outlives the call
  that started it, with status/outcome/cancellation/retry; explicit `Context` carries
  cancellation, telemetry and typed values. `traceIn`/`withCancel`/`withAbortSignal`/
  `withContextValue` derive contexts preserving values/results/rejection identity; no ambient
  current span.
- **Plugins and reload**: plugins discover/build/bundle facets, roll out host by host, and
  replace code inside a running app while data, connections and running work survive where
  possible; failed rollouts leave the previous version active.

## Surfaces and feature packages (`CHORD-002`) {#surfaces}

- **HTTP**: `createHttp` builds a Web-standard fetch handler from routes, wraps and sockets
  contributed to the `Http` registry; includes authenticators, response descriptions, security
  baseline, Node listener/request helpers and links endpoint.
- **Workers**: `createWorkers` forks a worker per address of a host kind on demand, stops idle
  workers, provides `workerMain`/`processLock`, and optional compression (`nodeCompression`)
  deflates large JSON parts.
- **Plugins**: discovery, esbuild builds (`buildFacet`, `esbuildBuild`), evaluation, watcher,
  rollouts, `installPlugin`, `testPlugin`, runtime loading (`createPluginRuntime`).
- **App kit**: `startServer`/`startWorker`, start-data objects, sessions and owner sign-in,
  device pairing, files, per-address export/import, optional users/invites/login plugins.
- **Surfaces**: server-side `webSurface` (base bundle, plugin scripts, page) and `tuiSurface`;
  browser-side `startPage`/theme/language following; optional React bindings (`HostProvider`,
  `useHold`, `useWatch`, `useRefState`, `useLive`, `useRegistry`, `usePageState`,
  `useMessages`, `watchStore`); TUI runtime (`startTerminalRuntime`, `BridgeTerminal`,
  `TerminalTheme`, `TuiScope`) and launcher (`startTerminal`, `requireSandboxNode`).
- **Context/telemetry**: explicit Context with cancellation, telemetry span and typed values;
  `withTelemetry`/`traceIn` derive child spans/types without mutating parents.
- **Delta/watch/output**: transactional JSON tracker with immutable apply and wire encoder/
  decoder for operation batches; `Watchable`/`Watch` contracts; bounded output streams
  (`OutputBuffer`, `OutputLimits`, `OutputSkip`, `boundOutput`, `sanitizeOutput`,
  `utf8ByteLength`) and paced `Progress` commits.
- **SQLite and sync**: portable `SqliteDatabase`/`SqliteExecutor`/`SqliteValue`, atomic
  migrations (`applySqliteMigrations`, `validateSqliteSchemaPrefix`), Node/Cloudflare adapters;
  SQLite telemetry adapter with retention/queue limits and query API; experimental sync
  outbox/upload/pull/fold sessions and directory-backed `SyncFileSystem`.
- **Themes/messages/formatting**: shared client design tokens, themes and locale choices,
  localized message catalogs, `formatTime`/`formatNumber` and language choice.
