# ADR 0002: JavaScript extension host architecture

- Status: Accepted (user approved 2026-12-15)
- Date: 2026-12-15
- Related matrix rows: `EXT-001..EXT-006` (Open)

## Context

Pi extensions are TypeScript/JavaScript modules loaded without a prebuild. They import Pi's host
packages (`@earendil-works/pi-coding-agent`, `/pi-agent-core`, `/pi-ai`, `/pi-tui`, `typebox`, and
legacy aliases), use Node built-ins and npm dependencies, register tools/commands/shortcuts/
flags/providers, subscribe to lifecycle/agent/tool/session/model/input events, and interact with
the user through `ExtensionContext`/`ui`. Extensions must run **unchanged**. The C# core owns the
agent loop, sessions, tools, providers, compaction, MCP and codemode contracts; the host exists
only to execute existing extension code against the same API semantics.

Options considered:

1. **Embedded JS engine in-process (Jint/ClearScript or similar).**
   Node built-ins, dynamic imports, npm resolution, TypeScript transpilation and shared module
   identities do not match Pi's runtime. Rejected for contract fidelity and npm compatibility.
2. **MAF middleware/hooks directly for extension events.** Pi's `ExtensionAPI` surface, event
   payloads, handler composition/merging, flags, commands, custom renderers and hot reload do not
   map onto MAF middleware; rejected as a substitute for the extension contract.
3. **Dedicated Node.js extension-host sidecar (recommended).** A separate long-running Node
   process loads/transpiles extensions with a Pi-compatible loader and bridges `ExtensionAPI`,
   events, context services, tool execution and UI calls to/from the C# core over a versioned
   JSON-RPC channel (stdin/stdout or Unix-domain socket). Host-provided import specifiers map to
   shim modules supplied by the host, not to the port's C# implementation or an oracle checkout.
   Custom UI components stay inside the JS extension host and are exposed to the C# TUI as opaque
   render/input components (ADR 0003); the host never implements built-in agent/TUI behavior.
4. **Whole-extension host as a forked reference Pi process.** Rejected: it would delegate core
   functionality to the reference and violate the port boundary.

## Decision (approved)

Adopt option 3 with the following required semantics:

- Add a separate host executable project (not referenced by `PiSharp.Core`) that runs on the
  pinned Node runtime only for existing JS/TS extension code. It contains only the module loader,
  host-package shims, extension registry, event dispatch/composition, and RPC bridge; all Pi
  behavior remains in C#.
- Define a versioned host protocol covering: load/unload/reload module; register/dispose tools,
  commands, shortcuts, flags, providers, renderers; emit/respond to lifecycle/agent/session/tool/
  input events with the Braid/merge rules; context service calls (`ui`, `cwd`, session/model
  queries, session replacement); tool execution callbacks with cancellation/updates; and UI
  component render/input callbacks for TUI mode.
- Tool calls, model calls, file I/O and session mutations always execute in C# core; the host
  receives serialized arguments/results, validates schema at the core boundary, and forwards
  cancellation/abort signals. Extension handlers run with the same event ordering hooks as
  `spec/extensions.md`; errors are isolated and reported as `extension_error`/diagnostics.
- Mode behavior follows `spec/rpc.md#extension-ui` and `spec/tui.md`: RPC extension UI dialogs
  use the existing `RpcExtensionUiContext` subprotocol; print/JSON modes degrade as specified;
  TUI dialogs/widgets/components bridge to the C# TUI renderer.
- Loading uses a deterministic loader contract compatible with Pi extension resolution:
  one-level extension discovery, manifest packages, TypeScript transpilation without prebuild,
  shared host-module identities, dependency resolution relative to the extension, and cache
  invalidation on reload. Package installation (`PKG-001/002`) remains a prerequisite for full
  npm/git extension loading; local extensions and explicit `-e` paths can be implemented earlier.
- Security/isolation: extensions run with the user's OS permissions (matching Pi's documented
  trust model), only after project trust for project resources; host startup failures or
  protocol crashes are contained and reported without corrupting session state. The extension
  host process is terminated with the CLI and on shutdown/reload as specified.
- Required extension semantics (explicit user approval conditions): preserve synchronous
  `ExtensionAPI`/handler/tool execution semantics (blocking callbacks and ordered synchronous
  context access must behave like Pi, bridging where necessary without changing observable
  ordering), re-entrant callbacks (tool execution, UI dialogs, event handlers and session
  replacement that re-enter the host/API), extension-defined tool execution (including updates,
  validation/coercion, cancellation and hooks), Node.js API compatibility (built-ins, module
  resolution, TypeScript loading, host shim identities) and deterministic lifecycle behaviour
  (load/factory order, event dispatch, reload/shutdown disposers, process teardown). C# remains
  authoritative for all core runtime contracts and state; the Node host executes only existing
  extension code and UI callbacks.

## Consequences and dependency order

- Requires Node runtime bundled/selected alongside the CLI; extensions remain Node-compatible
  rather than rewritten in C#.
- Enables `EXT-001..006`, then unblocks MCP extension exposure/lifecycle details that rely on
  extension APIs, codemode tool registration/exposure, and TUI extension UI integration.
- Verification: new oracle-generated extension fixtures (loading, events, API, context, custom
  tools, errors/modes/reload) must cover both the host protocol and end-to-end behavior before
  any `EXT-*` row moves from Open.

## Approval record

Approved by the user on 2026-12-15 together with ADR 0001, ADR 0003, the
verification-integrity checkpoint, Phase 0/1 deliverables and Phase 2
continuation. Implementation order approved: extension host -> MCP ->
codemode -> TUI. The approval explicitly requires the extension semantics
listed above and keeps C# authoritative for core runtime contracts.
