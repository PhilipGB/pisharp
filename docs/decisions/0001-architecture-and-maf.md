# ADR 0001: Clean Architecture core with MAF adapter

- Status: Accepted (user approved 2026-12-15; Phase 0/1 deliverables and Phase 2 continuation)
- Date: 2026-12-14

## Context

Pi is a TypeScript monorepo whose external contract is defined by its CLI modes, JSONL session and event
formats, provider wire behaviour, tool results, and extension JavaScript API. The port must preserve
behavioural parity while using Microsoft Agent Framework (MAF) on .NET.

## Decision

1. `src/PiSharp.Core` is a standalone class library targeting `net10.0`. It contains the Pi domain model,
   agent loop, session store, tool implementations, provider adapters, configuration/resource loading,
   compaction, extensions host and MCP client. It has no reference to the CLI, TUI, or host projects.
2. `src/PiSharp.Cli` is the host executable and owns argument parsing entry points, stdin/stdout wiring,
   interactive TUI, print/JSON/RPC mode glue, and process lifecycle.
3. MAF is used at the agent boundary: the core exposes a `PiAgent` implementing the MAF `AIAgent`
   abstraction, and provider adapters implement `Microsoft.Extensions.AI.IChatClient`. Pi's own
   serialization and event shapes remain authoritative because MAF's chat/session formats do not match
   Pi's JSONL schema or streaming delta events. See `docs/maf-capability-map.md` for per-capability
   evaluations and justification for custom code.
4. `.NET` and MAF package versions are pinned centrally in `Directory.Packages.props`.
5. Production code never reads `reference/pi`. The oracle is a separate Node process used only by
   conformance fixture generation and verification.
6. JavaScript extensions run unchanged in a JavaScript host provided by the port; the port never calls
   Pi's implementation to perform core functionality.

## Consequences

- The core can be tested without building a CLI and is enforced by the architecture test project.
- MAF can be adopted incrementally where its components are demonstrably equivalent; any custom
  replacement is documented in the capability map.
