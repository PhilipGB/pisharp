# PiSharp Port State

## Reference (pinned, read-only)

- Source: `reference/pi`
- Commit SHA: `c5f7ea7d68395fff23c0504e9d4d39eda5f26a6e`
- Version: `1.10.0` (git describe `v1.10.0-1186-gc5f7ea7d6`)
- Commit date: `2026-12-14T23:33:21+01:00`
- License: MIT (Copyright (c) 2026 Earendil Inc.)
- Rule: never upgrade the reference mid-port. The oracle is built only from a clean copy of this
  checkout; `scripts/oracle-build.sh` enforces this SHA, clean worktree and version 1.10.0.
- Oracle reproducibility: source is extracted with `git archive HEAD`; source/artifact SHA-256
  manifests are stored in `.oracle/pi/.oracle-source.json` and `.oracle/pi/.oracle-artifacts.json`
  and checked on every run. Hydrated provider data snapshot is vendored in
  `tools/oracle-model-data/` (no live network hydration). `scripts/oracle-build.sh
  --verify-reproducible` clean-builds a second copy and requires byte-identical dist files.

## Toolchain

- .NET SDK: `10.0.405` (target `net10.0`)
- MAF: `Microsoft.Agents.AI` `1.28.0`, `Microsoft.Agents.AI.Abstractions` `1.28.0`,
  `Microsoft.Extensions.AI` `10.11.0` (pinned in `Directory.Packages.props`)
- Oracle runtime: Node `v24.21.0`, built from `.oracle/pi`
- Vendored fixture tool: `tools/bin/fd` 10.2.0 (prepended to conformance PATH for find parity)
- Deterministic test isolation: `scripts/isolated-run.py` (bubblewrap mount+network namespace,
  hidden real HOME, read-only repo, synthetic writable /tmp, loopback-only; external network
  denied). `scripts/check-isolation.py` self-test runs in `./verify`.

## Status

- Matrix: **130/130 Verified, 0 Open, 0 N/A, 0 Blocked** (`compat/matrix.yaml`, protected by
  `compat/inventory.lock.json`).
- Specs: 38 files, links and self-containment validated by `scripts/check-specs.py`.
- Conformance: 264 oracle-generated fixture directories plus Python category/regression tests;
  coverage spans CLI/modes, sessions/export/RPC, providers (OpenAI-compatible, Anthropic,
  Responses/Azure/Codex, Google/Vertex/Interactions, Mistral/Pi Messages, Bedrock), auth/OAuth,
  MCP, extensions/codemode, packages, tools/tool_search, themes/keybindings/terminal/TUI,
  compaction/hooks/caching/telemetry, models/virtual models/images/classifiers, schema,
  durable/env/chord/evals/apps contract probes.
- Cold-read audit: `docs/audits/cold-read.json` has 11 resolved findings with verified evidence.
- Verification: `./verify --final` passes all 9 steps, including oracle build/check,
  warnings-as-errors build, isolation self-test, isolated .NET tests, isolated conformance
  suite, specs, marker scan, matrix status, cold-read audit and current-run evidence.
- Approval record: `compat/approvals.yaml` contains user approvals for the checkpoint, phase
  gates, ADR 0001/0002/0003, APP-001 in-scope and implementation order; `pending: []`. No
  N/A/Blocked rows or scope reductions are recorded.

## Architecture

- `src/PiSharp.Core`: standalone domain/runtime library (agent loop, sessions, tools, providers,
  config, extensions/MCP/codemode contracts, MAF adapter); architecture tests prohibit CLI/Tui
  references and any read of `reference/pi` or `.oracle`.
- `src/PiSharp.Cli`: `pi` executable and CLI mode/argument/auth/interactive wiring.
- `src/PiSharp.Tui`: native C# terminal renderers/components.
- `src/PiSharp.ExtensionHost`: Node.js sidecar for unchanged JS/TS extensions (JSON-RPC bridge,
  shims/loader hooks); C# core remains authoritative for Pi state and contracts.
- `tests/PiSharp.Probe`: port-side probe executable for conformance probe branches.
- `tests/PiSharp.Core.Tests` / `tests/PiSharp.Architecture.Tests`: xUnit unit and boundary tests.
- `conformance/`: oracle probe, harness, fixtures and Python unittest category tests.
- `spec/`: standalone language-agnostic contracts; `docs/decisions/` holds ADRs.

## Verification commands

- Focused fixture: `python3 conformance/run.py <fixture>...`
- Regenerate from oracle: `python3 conformance/run.py --generate <fixture>`
- Full gate: `./verify --final` (logs in `.verify/verify-logs/`; current-run evidence in
  `.verify/verification-evidence.json`).
- Verification integrity controls are documented in `docs/verification-integrity.md`; agent
  guidance is in `AGENTS.md`.
