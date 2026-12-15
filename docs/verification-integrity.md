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

Normalisation in `conformance/harness.py` is limited to genuinely nondeterministic values:
temporary paths, ephemeral localhost ports, clock fields (`timestamp`, `timestampMs`,
`labelTimestamp`, numeric `durationMs`/`wall_time_seconds`), generated UUID session ids in
known session-id fields, random 8-hex session entry ids in recognised entry/reference fields,
random bash log names, generated faux provider ids, telemetry generated times/UUIDs, runtime
stack traces, and intermediate `tool_execution_update` chunk snapshots (first/last update and
final tool result remain compared exactly), (Node `Error.stack` frames only; deterministic `stack` data is preserved).
Runtime transport/SDK-injected headers from Node fetch/undici/vendor SDKs are listed
explicitly; all other headers (including `host` with normalized port, `content-length`,
full `content-type`, authorization, custom headers), request bodies, outputs, files, exit
codes and session data are compared exactly. Session header UUIDs are normalized, but fixed
user-supplied session ids remain deterministic and compared. Regression tests in
`conformance/tests/test_normalization.py` prove deterministic differences remain detectable
for every rule. Request `content-length` is validated against the raw body and then
canonicalized from the path/timestamp/duration-normalized parsed body so temporary path length and
clock digit timing cannot create false diffs while wrong lengths remain detectable.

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

## 4. Specification completeness and status hygiene

All matrix-linked spec files exist and are indexed in `spec/README.md`. Missing contracts
(`json.md`, `providers-anthropic.md`, `codemode.md`, `tui.md`, `durable.md`, `env.md`,
`chord.md`, `evals.md`, `apps.md`) were added with faithful target contracts and explicit
definitions for verified/open parts; stale statuses (Azure/Vertex/JSONL export/AI-023/APP-001)
were corrected. Open matrix rows remain Open in both matrix and specs.

## 5. Deterministic test isolation

`scripts/isolated-run.py` wraps deterministic tests in a bubblewrap filesystem + network
namespace: the real home directory is hidden behind a tmpfs (only pinned Node/.dotnet/.nuget
toolchains and the repository are mounted read-only), `/tmp` is a fresh writable tmpfs,
inherited real credential environment variables are dropped, and external networking is
denied by a new network namespace with loopback brought up for localhost stub servers.
`scripts/check-isolation.py` proves live (in `./verify`) that external connections fail,
loopback works, synthetic HOME/TMPDIR writes work, real home content is hidden and the
repository is read-only. Tests do not rely on `PI_OFFLINE` or temporary directories alone.

## 6. Cold-read audit requirements

`scripts/check-audit.py` requires `docs/audits/cold-read.json` with status `resolved`,
independent auditor identity, `independent: true`, ISO date, pinned reference commit,
scope including `spec/` and `conformance/`, inputs limited to `spec/` + `conformance/`,
non-empty findings with unique ids/descriptions/resolution and evidence entries that
exist inside the repository, are non-empty, and optionally verify SHA-256, substring,
line number, referenced test file and Verified matrix row spec.

## 7. Full parity vs approved partial delivery

`./verify --final` enforces **full behavioural parity**: every matrix row must be Verified;
N/A/Blocked are rejected with an explicit message that approved partial delivery is not
full behavioural parity. `./verify --final --approved-partial` is the separate delivery
check that accepts only recorded approvals with evidence and prints
`PASS (final, approved partial delivery — NOT full behavioural parity)`.

## 8. APP-001 and MAF capability map

- APP-001 was reviewed: the monorepo apps (p2, p4, p2-mac, p4-mac, p4-windows) are in scope
  and tracked as Open; the former "out-of-scope appendix" wording was removed and no scope
  reduction/exemption was approved (`spec/apps.md`).
- `docs/maf-capability-map.md` now labels every capability Implemented, Experimentally
  evaluated, Rejected or Planned, with stale "ported" claims corrected to Planned where the
  matrix row is Open.

## 9. Pending approvals and architectural decisions

No approvals are recorded in `compat/approvals.yaml` (`approvals: []`). The checkpoint
request and proposed ADR 0002 (Node.js extension-host sidecar) and ADR 0003 (native C# TUI
library + interactive mode) are presented for explicit user approval before further slices.
