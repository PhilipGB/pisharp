# PiSharp Port State

## Reference (pinned, read-only)

- Source: `reference/pi`
- Commit SHA: `c5f7ea7d68395fff23c0504e9d4d39eda5f26a6e`
- Version: `1.10.0` (git describe `v1.10.0-1186-gc5f7ea7d6`)
- Commit date: `2026-12-14T23:33:21+01:00`
- License: MIT (Copyright (c) 2026 Earendil Inc.)
- Rule: never upgrade the reference mid-port. Oracle is built only from a clean copy of this
  checkout; `scripts/oracle-build.sh` enforces this SHA, clean worktree and version 1.10.0.
- Oracle reproducibility: source extracted with `git archive HEAD`; source/artifact SHA-256
  manifests are stored in `.oracle/pi/.oracle-source.json` and `.oracle/pi/.oracle-artifacts.json`
  and checked on every run. Hydrated provider data snapshot is vendored in
  `tools/oracle-model-data/` (no live network hydration). `scripts/oracle-build.sh
  --verify-reproducible` clean-builds a second copy and required byte-identical dist files;
  checkpoint artifact manifest SHA-256:
  `6089cacdd968a8960f2d29e44eb6a4fc5bcc34c40a42c042aa99a6424584476c`.

## Toolchain

- .NET SDK: `10.0.405` (target `net10.0`)
- MAF: `Microsoft.Agents.AI` `1.28.0`, `Microsoft.Agents.AI.Abstractions` `1.28.0`,
  `Microsoft.Extensions.AI` `10.11.0` (pinned in `Directory.Packages.props`)
- Oracle runtime: Node `v24.21.0`, built from `.oracle/pi`
- Vendored fixture tool: `tools/bin/fd` 10.2.0 (prepended to conformance PATH for find parity)
- Deterministic test isolation: `scripts/isolated-run.py` (bubblewrap mount+network namespace,
  hidden real HOME, read-only repo, synthetic writable /tmp, loopback-only; external network
  denied). `scripts/check-isolation.py` self-test runs in `./verify`.

## Phase

- Current phase: **2 — Vertical slices** (Phase 0 inventory and Phase 1 specification skeleton
  now complete; verification-integrity checkpoint prepared for approval).
- Approval status: **no explicit approval recorded**. `compat/approvals.yaml` has `approvals: []`
  and lists pending requests for the checkpoint, phase gates, ADR 0002 and ADR 0003. No N/A,
  Blocked acceptance or scope reduction is approved.
- Phase 0/1 deliverable present: strict `compat/matrix.yaml` (130 rows, duplicate keys rejected,
  explicit spec anchors/evidence checks), complete `spec/` (38 files, all links valid and
  self-contained, missing contracts created), oracle build script, conformance harness with
  restricted normalization + regression tests, 207 oracle-generated fixtures, isolation-enforced
  `./verify` and strict `./verify --final` vs `./verify --final --approved-partial`.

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
  resolution/defaults, RPC bash/abort/retry abort/concurrent dispatch, CLI/RPC HTML session export, live stream abort, queue modes/steering/follow-up, tool validation/edit overlap, abort during tool/queued runs, Azure Responses/completions config and missing-key guidance, Google Vertex and Interactions provider parity, grep/find/path/truncation/mutation-queue tool edges, message extension roles/system sections, agent-dir/env/settings/skills/config fixtures, CLI argument edge/separator/non-tty fallback, process markers, session discovery/prefix/fork/missing-cwd/labels-tree, credential precedence/authHeader, provider identity headers (OpenRouter/NVIDIA/OpenCode), usage tiers/1h cache writes, cross-provider message replay, auth CLI coverage, iterative/file-tracking compaction, compaction summarization retry events and terminal quota classification, MCP config validation/CLI/direct tools/resources, package CLI local install/remove/list/update/trust, package manifest/filter resources, idle cache warming with usage entries and off-mode gating, strict tool schema conversion and constrained sampling declarations across OpenAI/Responses/Anthropic/Google/Mistral, startup migrations for auth/sessions/tools/commands/keybindings, provider headers timeout and provider-level HTTP retry policy, connection error normalization across adapters, cache retention markers across providers and env long opt-in semantics, keybindings defaults/platform/validation probes, JSONL branch export, telemetry contracts/in-memory adapter/metrics/typed schemas/renderTrace, faux provider and deferred response parity, strict/grammar constrained sampling utility/conversion parity and Responses grammar replay/stream fixes, branch summarization entry collection/preparation/generation and tree navigation target parity, session-cwd issue/error/prompt/options contract, Linux CLI startup/exit-code coverage, virtual model catalog/routing/state/branch-selection parity, terminal capability detection/inline image encoders/keyboard protocol helper parity, Windows shell/PowerShell resolution, Git Bash discovery, WSL detection and path normalization parity, clipboard/OSC52/remote/Termux/macOS and cross-platform copy/read parity, PowerShell tool invocation wrapper/telemetry/schema parity, agent tool runner validation/hooks/termination parity, themes color model/system theme/schema validation/loading/discovery/selection/controller parity, turn hooks (prepareRequest/finishTurn/prepareNextTurn) and explicit continue/queue semantics parity, image/classifier model typed catalogs and APIs parity, compaction/branch-summary extension hooks, cancellation/failure events and tree hook overrides parity, JSON Schema drafts 2020-12/7 validation (all 4213 vendored suite tests), error reporting, builders, formats/IDNA, coercion passes, copy-on-write identity, TypeBox bigint/undefined extensions and equality parity, RPC extension UI request/response subprotocol, dialog timeouts/cancellation and method limitations parity, tool_search deferred tool loading, BM25 ranking/tokenization, schema-reference search text and catalog scoping parity.
- Verification-integrity checkpoint (2026-12-15): pinned SHA/clean-worktree/reproducible oracle
  build with vendored model snapshot; normalization policy audit with restricted field-scoped
  rules + regression tests (`test_normalization.py`) and fixture regeneration; strict YAML
  duplicate-key rejection; strengthened matrix evidence/anchor checks (`check-matrix-final.py`,
  `test_verification.py`); complete spec set with broken links/source-dependent references/stale
  statuses fixed (`check-specs.py`); enforced filesystem/network isolation for deterministic tests
  (`isolated-run.py`, `check-isolation.py`); independently verifiable cold-read audit checker
  (`check-audit.py`); full-parity vs approved-partial final verification modes; APP-001
  reviewed and restored to in-scope (no scope reduction); MAF capability map statuses
  corrected; ADR 0002 (extension host) and ADR 0003 (TUI) proposed for review; verification
  controls documented in `docs/verification-integrity.md`.
- Matrix: 101/130 rows Verified with fixture evidence; 29 Open (all other rows including
  MCP/package/caching/tool-schema partial fixtures remain Open pending full contracts).

## Outstanding work

- Remaining matrix rows (29): terminal rendering/TUI framework and interactive mode (PLAT-010,
  CLI-015, TUI-001, TUI-002, TOOL-013); extension host, hooks and custom tools
  (EXT-001..006); MCP protocol/OAuth/exposure extensions
  (MCP-001..003, CLI-013 interactive login); packages full sources/config TUI (CLI-014, PKG-001,
  PKG-002); codemode QuickJS/worker/catalog helpers (CODE-001..002); providers
  Codex/Bedrock, OAuth login/refresh (AI-009, AI-014, AI-021); separate
  packages durable/env/chord/evals (DURABLE-001, ENV-001, CHORD-001..002, EVALS-001) and in-scope
  monorepo apps (APP-001, no scope reduction).
- All missing spec files are now present; open contracts are documented as target contracts with
  Open status (no false Verified claims).
- Cold-read audit by fresh independent agent from `spec/` + `conformance/` only; record in
  `docs/audits/cold-read.json` (schema in `docs/audits/README.md`).
- Replace remaining stub marker in `src/PiSharp.Cli/InteractiveMode.cs` when implementing the TUI.

## Pending decisions (require user approval at gates)

- **Checkpoint approval** (`compat/approvals.yaml` pending `CHECKPOINT-2026-12-15`):
  verification-integrity checkpoint and continuation order.
- **Phase gate approvals** (`PHASE-GATES-0-1-2`): Phase 0/1 deliverables and Phase 2 checkpoint;
  none previously recorded.
- **ADR 0002 — extension host** (`docs/decisions/0002-extension-host.md`, Proposed): Node.js
  sidecar host for unchanged JS/TS extensions, core owns all state/contracts.
- **ADR 0003 — TUI architecture** (`docs/decisions/0003-tui-architecture.md`, Proposed):
  separate native C# `PiSharp.Tui` library + CLI interactive mode; extension custom components
  bridged from the extension host.
- **Scope reduction**: none requested or granted; all 29 Open rows remain Open.
- **APP-001**: confirmed in scope (p2, p4, p2-mac, p4-mac, p4-windows); prior "out-of-scope
  appendix" wording removed and NOT treated as approved scope reduction.

## Blockers

- None technical. Full DONE requires implementing the remaining 29 contract rows, resolving the
  cold-read audit (`docs/audits/cold-read.json`), replacing the TUI stub marker, and passing
  `./verify --final`. Approved Blocked/N/A delivery would require explicit user approval in
  `compat/approvals.yaml` and would only pass `./verify --final --approved-partial` as approved
  partial delivery, not full behavioural parity.

## Last verification

- Checkpoint `./verify`: **PASS** (exit 0, 4m19s): pinned oracle check
  (`scripts/oracle-build.sh`), `scripts/oracle-build.sh --verify-reproducible` independently
  passed with matching artifact hash
  `6089cacdd968a8960f2d29e44eb6a4fc5bcc34c40a42c042aa99a6424584476c`; warnings-as-errors .NET
  build; isolation self-test; .NET unit/architecture tests pass (12 + 5); isolated Python
  unittest discovery **47 tests OK** covering all 207 oracle-generated conformance fixtures via
  category tests, normalization/verification regression tests and discovery/no-skip checks;
  spec links/self-containment check **38 files OK**.
- `./verify --final` remains failing by design (not DONE): matrix has 29 Open rows, the
  `src/PiSharp.Cli/InteractiveMode.cs` TUI stub marker remains, and
  `docs/audits/cold-read.json` is not yet produced. `--final --approved-partial` also fails while
  Open rows remain and must never be used to claim parity.

## Next action

- Await user approval of the verification-integrity checkpoint and ADR 0002/0003. After approval,
  prioritise implementation in dependency order: JavaScript extension host, MCP integration,
  codemode, then TUI, each with oracle fixtures, spec updates, matrix evidence and tests.
