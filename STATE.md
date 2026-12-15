# PiSharp Port State

## Reference (pinned, read-only)

- Source: `reference/pi`
- Commit SHA: `c5f7ea7d68395fff23c0504e9d4d39eda5f26a6e`
- Version: `1.10.0` (git describe `v1.10.0-1186-gc5f7ea7d6`)
- Commit date: `2026-12-14T23:33:21+01:00`
- License: MIT (Copyright (c) 2026 Earendil Inc.)
- Rule: never upgrade the reference mid-port. Oracle is built only from a copy of this checkout.

## Toolchain

- .NET SDK: `10.0.405` (target `net10.0`)
- MAF: `Microsoft.Agents.AI` `1.28.0`, `Microsoft.Agents.AI.Abstractions` `1.28.0`,
  `Microsoft.Extensions.AI` `10.11.0` (pinned in `Directory.Packages.props`)
- Oracle runtime: Node `v24.21.0`, built from `.oracle/pi` (copy of pinned reference)
- Vendored fixture tool: `tools/bin/fd` 10.2.0 (prepended to conformance PATH for find parity)

## Phase

- Current phase: **2 — Vertical slices** (Phase 0/1 artifacts exist; Phase 0 inventory has 29 Open rows and Phase 1 spec skeleton is incomplete).
- Approval status: no explicit gate approval recorded. No N/A or scope-reduction rows approved.
- Phase 1 deliverable present: oracle build script, conformance harness with isolated
  HOME/agent/workspace + localhost stub server, 207 oracle-generated fixtures, `./verify` and
  `./verify --final` checks (`scripts/check-matrix-final.py`, `scripts/check-audit.py`).

## Completed slices

- Core walking skeleton: CLI args/modes/help/version/list-models/stdin/@files, models.json catalog
  and resolution, OpenAI-compatible Chat Completions + Anthropic Messages clients, agent loop with
  Pi events/session persistence/retries/parallel tools, built-in read/write/edit/bash/grep/find/ls
  tools, JSONL session tree/migration/lifecycle, JSON/print/RPC basic modes, MAF `AIAgent` and
  `IChatClient` adapters, architecture tests.
- Verified conformance fixtures (207): basic/print/json modes, CLI/help/version/list-models/stdin/
  @files/errors, OpenAI streaming/reasoning/usage/errors/retries/multi-tools/unknown-tool/length,
  Anthropic basic/tool-use/thinking/cache/errors, read/edit/fuzzy/errors/bash/grep/find/ls tools,
  session persistence/migration/lifecycle, RPC basic command set plus manual compaction and
  clone/new_session/switch_session ops, threshold/pre-prompt/overflow auto-compaction, config
  resources/trust/prompts/skills, auth CLI check/print/logout/errors, OpenAI Responses basic/tools/reasoning/errors, Google Generative AI basic/thinking/tools/errors,
  Pi Messages basic/tools/errors, Mistral basic/tools/errors, session CLI flows/conflicts/dir, tool read/search/bash-edit edge cases, models.json extended/command auth and model
  resolution/defaults, RPC bash/abort/retry abort/concurrent dispatch, CLI/RPC HTML session export, live stream abort, queue modes/steering/follow-up, tool validation/edit overlap, abort during tool/queued runs, Azure Responses/completions config and missing-key guidance, Google Vertex and Interactions provider parity, grep/find/path/truncation/mutation-queue tool edges, message extension roles/system sections, agent-dir/env/settings/skills/config fixtures, CLI argument edge/separator/non-tty fallback, process markers, session discovery/prefix/fork/missing-cwd/labels-tree, credential precedence/authHeader, provider identity headers (OpenRouter/NVIDIA/OpenCode), usage tiers/1h cache writes, cross-provider message replay, auth CLI coverage, iterative/file-tracking compaction, compaction summarization retry events and terminal quota classification, MCP config validation/CLI/direct tools/resources, package CLI local install/remove/list/update/trust, package manifest/filter resources, idle cache warming with usage entries and off-mode gating, strict tool schema conversion and constrained sampling declarations across OpenAI/Responses/Anthropic/Google/Mistral, startup migrations for auth/sessions/tools/commands/keybindings, provider headers timeout and provider-level HTTP retry policy, connection error normalization across adapters, cache retention markers across providers and env long opt-in semantics, keybindings defaults/platform/validation probes, JSONL branch export, telemetry contracts/in-memory adapter/metrics/typed schemas/renderTrace, faux provider and deferred response parity, strict/grammar constrained sampling utility/conversion parity and Responses grammar replay/stream fixes, branch summarization entry collection/preparation/generation and tree navigation target parity, session-cwd issue/error/prompt/options contract, Linux CLI startup/exit-code coverage, virtual model catalog/routing/state/branch-selection parity, terminal capability detection/inline image encoders/keyboard protocol helper parity, Windows shell/PowerShell resolution, Git Bash discovery, WSL detection and path normalization parity, clipboard/OSC52/remote/Termux/macOS and cross-platform copy/read parity, PowerShell tool invocation wrapper/telemetry/schema parity, agent tool runner validation/hooks/termination parity, themes color model/system theme/schema validation/loading/discovery/selection/controller parity, turn hooks (prepareRequest/finishTurn/prepareNextTurn) and explicit continue/queue semantics parity, image/classifier model typed catalogs and APIs parity (image/classifier discriminants, availability filters, OpenRouter/Pi image APIs, TypeSafe/OpenRouter/Cloudflare System One, OpenAI Decisions, Pi Decision, llama.cpp classifier, provider routing, cost/usage/retry/timeout/header/image handling), compaction/branch-summary extension hooks, cancellation/failure events and tree hook overrides parity, JSON Schema drafts 2020-12/7 validation (all 4213 vendored suite tests), error reporting, builders, formats/IDNA, coercion passes, copy-on-write identity, TypeBox bigint/undefined extensions and equality parity, RPC extension UI request/response subprotocol, dialog timeouts/cancellation and method limitations parity, tool_search deferred tool loading, BM25 ranking/tokenization, schema-reference search text and catalog scoping parity.
- Matrix: 101/130 rows Verified with fixture evidence; 29 Open (MCP/package/caching/tool-schema rows have partial fixture evidence and remain Open pending interactive OAuth/TUI hooks, codemode/deferred activation, full npm/git/config flows, extension warming overrides, and grammar-tool extension fixtures).

## Outstanding work

- Remaining matrix rows (29): terminal rendering/TUI framework and interactive mode (PLAT-010,
  CLI-015, TUI-001, TUI-002, TOOL-013); extension host, hooks and custom tools
  (EXT-001..006); MCP protocol/OAuth/exposure extensions
  (MCP-001..003, CLI-013 interactive login); packages full sources/config TUI (CLI-014, PKG-001,
  PKG-002); codemode QuickJS/worker/catalog helpers (CODE-001..002); providers
  Codex/Bedrock, OAuth login/refresh (AI-009, AI-014, AI-021); separate
  packages durable/env/chord/evals (DURABLE-001, ENV-001, CHORD-001..002, EVALS-001) and apps
  appendix (APP-001).
- Complete specs for every open/verified matrix link (spec skeleton still missing open sections).
- Cold-read audit by fresh agent from `spec/` + `conformance/` only; record in
  `docs/audits/cold-read.json`.
- Replace remaining stub marker in `src/PiSharp.Cli/InteractiveMode.cs` when implementing the TUI.

## Pending decisions (require user approval at gates)

- Scope reduction approval has **not** been requested or granted. All unverified rows remain `Open`.
- Phase gate approvals (Phase 0, Phase 1, each phase boundary) not recorded.

## Blockers

- None technical. Full DONE requires implementing the remaining 29 contract rows or an
  explicit user-approved scope reduction/Blocked acceptance.

## Last verification

- `./verify` passes: build warnings-as-errors, dotnet tests, 207/207 conformance fixtures, fixture
  discovery (including `models_extra_catalog`, `models_extra_images`, `models_extra_classifiers`,
  `compaction_hooks_contracts`, `schema_contracts`, `schema_suite`, `rpc_extension_ui_contracts`, `tool_search_contracts`). `./verify --final` fails by design
  (remaining Open rows, stub marker, no audit).

## Next action

- Continue with the next feasible open slice (e.g., MCP extension exposure/OAuth, packages full
  CLI flows, or remaining TUI/terminal rendering); update specs and matrix in the same commits.
