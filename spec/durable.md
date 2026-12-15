# Durable agent runtime (`pi-durable`)

Matrix: `DURABLE-001` (**Verified**; fixture `durable_contracts`, test `conformance/tests/test_durable.py`).

`pi-durable` is a durable agent harness. Conversations, model turns, tool calls and application
state are committed to storage before being shown. Reopening storage resumes unfinished work: a
model request interrupted by a process death counts as a failed attempt and is retried; repeated
crash loops are bounded by recorded failed attempts.

### Deterministic conformance coverage (`DURABLE-001`)

`conformance/fixtures/durable_contracts` (`conformance/tests/test_durable.py`) locks the durable
storage contract with 66 ordered operations: id minting, transaction commit/rollback/refusal and
subscriber callbacks, conversation/entry/task/submission/document reads, scan filters/cursors,
latest head-marker resolution, document revision/address lookup and close-state rejection
behavior. The persistent SQLite/JSONL adapters, harness resume/crash recovery, agent/task loop,
signals/sleeps, hooks/extensions, compaction, subagents and host integration described above are
runtime surfaces layered over this storage contract and are not simulated by a single-process
oracle fixture.

## Core contracts

- **Storage**: pluggable `Storage` implementations including in-memory and persistent
  SQLite/JSONL stores. Every visible mutation is committed in a transaction with explicit
  ordering guarantees. `Harness.open(storage, options, context)` opens or resumes a harness;
  `resume()` recovers work left by a lost process and due sleeps.
- **Conversations and entries**: a conversation is a tree/stream of typed entries (messages,
  tool calls/results, custom state, compaction summaries, usage). Inputs are submitted with
  `{type:"input", content, requestId}`; multiple conversations and forks share storage with
  isolated branch views. Background/system context is explicit (`BACKGROUND_CONTEXT`).
- **Agent loop**: model turns use `pi-ai` model calls; assistant text/thinking/tool-call stream
  events are persisted/committed at defined checkpoints; tool execution calls, retries and
  cancellations are durable tasks; errors are recorded in-band with stop reasons.
- **Tasks, signals and sleeps**: durable tasks have typed input/state/phases/outcome. A phase
  ends by committing a checkpoint; `sleepUntil(time, checkpoint)` stores a sleeping task and
  holds no invocation while waiting until the harness clock reaches the deadline.
  `runtime.commit()` atomically commits state and can return `{status:"sleeping", until,
  checkpoint}` (optionally with wake signals). Retry backoffs and deferred-response polls use
  the same mechanism. `defineSignal` creates typed external signals (webhook answers, user
  replies) that wake tasks without a live invocation.
- **Hooks and extensions**: conversation/turn/tool/compaction hooks mirror the coding-agent
  extension contract; custom tools and code mode use the shared tool protocol. Extensions can
  register tasks and signals.
- **Compaction and context**: durable compaction produces the same structured summary format as
  `spec/compaction.md` and commits compaction entries; context projection is deterministic and
  branch-aware.
- **Per-conversation agents, children and subagents**: conversations can have their own model/
  tool configuration; child tasks and a task graph record dependencies, statuses, cancellation
  and outputs. A busy conversation rejects/queues conflicting work per the documented policy.
- **Reset/handoff, environment and reload**: reset/handoff creates new conversation state from a
  summary; reload replaces extension code without losing persisted conversation/task state;
  environment access is mediated by the execution environment contract (`spec/env.md`).
- **Watching, usage and errors**: `Watchable`/`WatchHandle` deliver coherent ordered snapshots
  with diff operations; watching a conversation exposes messages and tasks. Usage/cost totals
  accumulate per conversation/task with the shared cost rules. Traffic/agent errors are typed
  (`pi-durable` error classes) and persisted where recovery requires it.
- **Hosts**: Node hosts use timers/clock injection; host integration SDK (`Harness`, `Session`,
  `DurableObject`) wires `onWake`/`wake()` for evictable hosts, arming alarms before commits.
- **Storage layout**: SQLite migrations are versioned, atomic and validated; JSONL storage
  preserves line-oriented records and resumability. All mutation APIs are safe across restarts
  and do not expose uncommitted state.
