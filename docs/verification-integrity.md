# Verification integrity controls

This document records the verification controls enforced by `./verify` and
`./verify --final`, including the rules audited at the 2026-12-15 checkpoint.

## 1. Pinned oracle and reproducible builds

`scripts/oracle-build.sh` enforces:

- `reference/pi` HEAD equals the pinned commit
  `c5f7ea7d68395fff23c0504e9d4d39eda5f26a6e` and the reference worktree is clean;
  coding-agent version equals `1.10.0`.
- The oracle source is extracted from `git archive HEAD`; a source manifest hash
  (`sourceSha256`) and artifact manifest (all `packages/*/dist` files with SHA-256)
  are recorded in `.oracle/pi/.oracle-source.json` and `.oracle/pi/.oracle-artifacts.json`
  and re-verified on every run. A stale/tampered oracle is denied (`--check`) or rebuilt.
- Model catalog snapshot data (the ignored hydrated provider data files plus manifest) is
  vendored in `tools/oracle-model-data/` and copied into the build instead of using live
  network hydration. This keeps builds offline/reproducible and pinned to the catalog
  snapshot used by the port's embedded `models.json`.
- `scripts/oracle-build.sh --verify-reproducible` extracts a second clean copy from
  `git archive HEAD`, installs offline (`npm ci --offline`), builds it, and requires every
  dist file hash to match the primary oracle byte-for-byte. The checkpoint run produced
  matching artifact hash `6089cacdd968a8960f2d29e44eb6a4fc5bcc34c40a42c042aa99a6424584476c`.

## 2. Conformance normalisation audit

Normalisation in `conformance/harness.py` is structurally context-aware: only
known runtime envelope positions are normalised, and deterministic values
inside user/model/tool payloads are preserved byte-for-byte.

- Structural envelope positions: session headers/entries (envelope timestamp,
  generated session UUID, entry/reference hex ids, label timestamp), Pi message
  objects (`timestamp`, `durationMs`, branch-summary `fromId`, diagnostics,
  toolResult error message), known JSON event records (`timestamp`/`durationMs`,
  `compaction_end.result.firstKeptEntryId`, bash-only
  `result.structuredContent.wall_time_seconds`), RPC `response.data` runtime
  state (`sessionId`, model baseUrl, messages/entries/tree/leaf refs), and
  request protocol envelopes (`headers.host`, session/auth prohibition headers,
  provider `user-agent`/`x-goog-api-client`, body `options.sessionId`,
  `prompt_cache_key`, and `context.messages[].timestamp`/`durationMs`).
- Runtime clocks are gated by the actual execution window captured around the
  child process (plus tolerance); timestamps/durations in payloads and fixed
  timestamps (for example fixture times or faux-provider FUTURE sentinels) are
  preserved even when a payload field itself equals a runtime clock value.
  Runtime port canonicalisation applies only to `host`, model `baseUrl`,
  diagnostics `details.url` and runtime `errorMessage`, using the exact
  ephemeral stub port for that run. Localhost ports in user/model/tool payloads
  and custom headers are compared exactly.
- Generated session UUIDs are normalised only when the UUID was not explicitly
  supplied (`--session-id`/`--session`, env or scenario session fixture ids);
  explicitly supplied UUID session ids remain literal everywhere including
  session headers, request options/headers/prompt cache keys and payload text.
- Random bash/powershell/output log names and generated session filenames are
  canonicalised only when they are actual files observed for that run; lookalike
  deterministic payload strings are preserved. Temporary paths are replaced
  using the scenario's actual runtime temp/project/agent roots.
- Payload containers (`content`, `details`, `arguments`/`args`, `input`,
  `result`/`partialResult`, structured tool content, custom/session data,
  attributes and arbitrary request/response payloads) are never searched with
  generic key/regex rules for timestamp, duration, UUID, port, stack or id
  rewriting. Session/event `tool_execution_update` chunks still collapse only
  intermediate pipe-timing chunks while keeping first/last updates and final
  results exact.
- Probe normalisers are structural too: faux handles/times only in faux API
  objects and runtime-window message fields; telemetry only in span/context
  instrumentation fields while telemetry attributes remain payload; other
  probes use the same runtime-envelope traversal.
- The repository-local harness package directory (`PI_PACKAGE_DIR` under `.verify/pi-package`)
  is canonicalised to `<PACKAGE>` in outputs because it contains the checkout path; other paths
  and lookalike strings are preserved.
- Runtime transport/SDK-injected headers from Node fetch/undici/vendor SDKs are
  listed explicitly; all other headers (including `content-length`,
  `content-type`, authorization and custom headers), request bodies, outputs,
  files, exit codes and session data are compared exactly. Request
  `content-length` is validated against the raw body and then canonicalised
  from the structurally-normalised parsed body so temporary path length and
  clock digit timing cannot create false diffs while wrong lengths remain
  detectable.
- Regression tests in `conformance/tests/test_normalization.py` cover payload
  preservation (including timestamps/durations/UUIDs/localhost ports inside
  content/details/args/results), explicit UUID session ids, runtime-clock
  gating, bash-only wall time, structural id mapping, exact runtime log/session
  filename replacement, request headers/content-length and telemetry/faux probe
  narrowness.

## 3. Strict YAML, matrix evidence and spec anchors

- `scripts/verification_common.py` loads YAML with duplicate-key rejection; matrix and
  approvals use this loader.
- `scripts/check-matrix-final.py` requires the pinned reference commit/version, unique row
  ids, existing spec files, explicit `{#anchor}` heading anchors, existing in-repo
  tests/evidence, and real test evidence for every Verified row: fixture directories need
  `scenario.json` + `expected.json` plus a matching category test that executes the
  category; Python test files must be discovered `unittest` tests without skips; C# test
  files must contain xUnit tests without skips.
- N/A/Blocked rows require a recorded approval with approver/date/reason/rows and evidence.
- `scripts/check-specs.py` verifies every relative spec link, spec index completeness and
  rejects source-dependent references (`reference/pi`, `packages/.../src/...`, source `.ts`
  filenames) so specs are implementable from `spec/` + `conformance/` alone.
- `compat/inventory.lock.json` records the immutable identity (id, title, package,
  source) of all 130 matrix rows. The matrix checker rejects silent row deletion,
  duplicate baseline ids, identity rewrites without an explicit lock update, or a
  row-count regression; unit tests in `test_verification.py` cover deletion and
  rewrite rejection.

## 4. Specification completeness and status hygiene

All matrix-linked spec files exist and are indexed in `spec/README.md`. Missing contracts
(`json.md`, `providers-anthropic.md`, `codemode.md`, `tui.md`, `durable.md`, `env.md`,
`chord.md`, `evals.md`, `apps.md`) were added with faithful target contracts and explicit
definitions for verified/open parts; stale statuses (Azure/Vertex/JSONL export/AI-023/APP-001)
were corrected. Open matrix rows remain Open in both matrix and specs.

## 5. Deterministic test isolation

`scripts/isolated-run.py` wraps deterministic tests in a bubblewrap filesystem +
network namespace using an explicit mount allowlist rather than binding the host
root:

- The sandbox root is an empty tmpfs; only `/usr` (with host sub-mounts masked),
  allowlisted `/etc` entries (`ssl`, CA certificates, ld.so cache/config,
  passwd/group/nsswitch, hosts/hostname/resolv.conf, locale/timezone, protocols,
  services, mime.types, dotnet, gitconfig), synthetic `/dev` and `/proc`, the
  pinned read-only toolchains under the real home path (`.dotnet`, `.nuget`,
  `.config/nvm`), the repository read-only plus writable `.verify`, and a fresh
  writable `/tmp` tmpfs are mounted. Host `/run`, `/var/run`, `/root`, `/opt`,
  `/mnt`, `/media`, `/srv`, `/boot`, `/sys`, other home content and host
  service sockets (D-Bus/systemd/docker/pcscd/ssh/etc.) are absent.
- External networking is denied by a new network namespace with loopback brought
  up inside it for localhost stub servers. Real credential environment variables
  are dropped and only minimal synthetic environment values are passed.
- `scripts/check-isolation.py` proves live (in `./verify`) that synthetic
  HOME/TMPDIR writes work, real home content is hidden, the repository is
  read-only, root and home entries match the mount allowlist, host service
  socket paths are absent, mountinfo contains only allowlisted mount points,
  loopback works and external connections fail. The wrapper fails loudly if
  bubblewrap/user namespaces are unavailable rather than falling back to temp
  directories or `PI_OFFLINE`.

## 6. Cold-read audit requirements

`scripts/check-audit.py` requires `docs/audits/cold-read.json` with status `resolved`,
independent auditor identity, `independent: true`, ISO date, pinned reference commit,
scope including `spec/` and `conformance/`, inputs limited to `spec/` + `conformance/`,
non-empty findings with unique ids/descriptions/resolution and evidence entries that
exist inside the repository, are non-empty, and optionally verify SHA-256, substring,
line number, referenced test file and Verified matrix row spec.

## 7. Full parity vs approved partial delivery and current-run evidence

`./verify --final` enforces **full behavioural parity**: every matrix row must be Verified;
N/A/Blocked are rejected with an explicit message that approved partial delivery is not
full behavioural parity. `./verify --final --approved-partial` is the separate delivery
check that accepts only recorded approvals with evidence and prints
`PASS (final, approved partial delivery — NOT full behavioural parity)`.

`./verify` writes machine-readable evidence for the current run to
`.verify/verification-evidence.json` (`scripts/verify_evidence.py`): a fresh
run id, mode, start/completion timestamps, workspace input digest, matrix and
inventory digests, and every executed step with its exit code, log path/SHA-256
and parsed summary (dotnet test project/passed/failed/skipped totals, Python
conformance test counts, matrix counts, audit findings). Stale evidence is
deleted at the start of each verify invocation. Before delivery, the evidence
check requires a passing current-run record bound to the current workspace and
matrix/inventory hashes with zero failed/skipped tests; `--final` additionally
requires same-run `final-markers`, `final-matrix` and `final-audit` steps with
non-zero resolved audit findings. Evidence/log checks and inventory lock checks
are covered by `conformance/tests/test_verification.py`.

## 8. APP-001 and MAF capability map

- APP-001 was reviewed: the monorepo apps (p2, p4, p2-mac, p4-mac, p4-windows) are in scope;
  the former "out-of-scope appendix" wording was removed, no scope reduction/exemption was
  approved (`spec/apps.md`), and the row is Verified with deterministic contract fixtures and
  documented platform evidence.
- `docs/maf-capability-map.md` now labels every capability Implemented, Experimentally
  evaluated, Rejected or Planned, with stale "ported" claims corrected to Planned where the
  matrix row is Open.

## 9. Approval record and architectural decisions

On 2026-12-15 the user approved (recorded in `compat/approvals.yaml`): the
verification-integrity checkpoint and commit `297fa21`, Phase 0 and Phase 1
deliverables, the Phase 2 checkpoint and continuation (not Phase 2 completion),
ADR 0001, ADR 0002 (accepted Node.js extension-host sidecar with required
synchronous/re-entrant/tool/Node-compat/deterministic-lifecycle semantics and
C# authoritative core contracts), ADR 0003 (accepted native C# TUI library and
CLI interactive mode with extension custom components bridged from the host),
APP-001 remaining fully in scope, and implementation order extension host ->
MCP -> codemode -> TUI. `pending` is empty; no N/A/Blocked acceptance, scope
reduction or full-parity declaration is approved.
