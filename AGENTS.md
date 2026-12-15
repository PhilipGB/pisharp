# PiSharp agent guidance

Clean-room C# port of Pi 1.10.0 to .NET/MAF with verified behavioural parity. The pinned oracle is `reference/pi` at commit `c5f7ea7d68395fff23c0504e9d4d39eda5f26a6e`; never edit it, upgrade it, or make production code read it or `.oracle/`.

## Source of truth

- `spec/` is the language-agnostic contract; `conformance/fixtures/` holds oracle-generated `scenario.json` + `expected.json`; `conformance/oracle_probe.mjs` and `tests/PiSharp.Probe/` implement oracle/port probe branches.
- `compat/matrix.yaml` is the contract inventory; `compat/inventory.lock.json` locks row identities/count (130 rows). Do not delete, rewrite, or weaken rows to make checks pass.
- `compat/approvals.yaml` records explicit user approvals. No N/A/Blocked rows or scope reductions are approved.
- `STATE.md`, ADR notes, and older prose can lag behind implementation; verify status with `compat/matrix.yaml` and `./verify --final`.
- Verification rules are in `docs/verification-integrity.md`; architecture decisions are in `docs/decisions/`; audit record schema is in `docs/audits/README.md`.

## Architecture boundaries

- `src/PiSharp.Core` is standalone: domain, agent loop, sessions, tools, providers, config, extensions/MCP/codemode contracts, MAF adapter. It must not reference CLI/Tui/host projects; architecture tests also reject Core references to `reference/pi` or `.oracle`.
- `src/PiSharp.Cli` is the `pi` executable and mode/argument/auth/interactive wiring; references Core + Tui.
- `src/PiSharp.Tui` is the native C# terminal renderer/component library; references Core only.
- `src/PiSharp.ExtensionHost` is a Node sidecar for unchanged JS/TS extensions. Its files are copied into CLI/Probe output by csproj `Content`; after editing anything there, rebuild before running probes/conformance so stale copied files are not used.
- `tests/PiSharp.Probe` is the port-side probe executable used by conformance probes; `tests/PiSharp.Conformance.Tests` is not where Python conformance fixtures live.

## Commands

```bash
# Focused conformance fixture(s): compare port vs stored oracle output
python3 conformance/run.py <fixture-name> [<fixture-name>...]

# Regenerate fixture expected.json from the pinned oracle (never hand-edit expected output)
python3 conformance/run.py --generate <fixture-name>
python3 conformance/run.py --oracle-check <fixture-name>

# Build (warnings are errors; verify the build tail actually succeeded)
dotnet build PiSharp.slnx -v q --nologo -warnaserror

# Isolated .NET tests / Python conformance suite
python3 scripts/isolated-run.py -- dotnet test PiSharp.slnx --no-build --nologo -v q
python3 scripts/isolated-run.py -- python3 scripts/run_conformance_tests.py --json-out /tmp/conf.json

# Fast checks
python3 scripts/check-specs.py
python3 scripts/check-stub-markers.py
python3 scripts/check-matrix-final.py --full
python3 scripts/check-audit.py

# Full gates (final takes several minutes; logs in .verify/verify-logs/)
./verify
./verify --final
```

- Deterministic tests must run under `scripts/isolated-run.py` (bubblewrap mount/network isolation; fails loudly if unavailable). Do not replace isolation with temp dirs or `PI_OFFLINE`.
- `scripts/oracle-build.sh` enforces the pinned reference commit/clean tree/version and reproducible oracle artifacts; `./verify --final` runs it before tests.

## Conformance and fixture rules

- Never weaken, skip, delete, or alter tests to match the port. Expected output must come from the oracle via `--generate`; do not hand-edit `expected.json`.
- Every fixture category needs `conformance/tests/test_<category>.py`; discovery tests enforce this and that every known category has fixtures.
- `conformance/harness.py` normalization must stay structural and narrow (runtime clocks/ports/IDs/envelopes only). Do not add generic regex rewriting of payloads; `conformance/tests/test_normalization.py` enforces the policy. Ripgrep ordering is pinned by the harness shim because filesystem traversal order is nondeterministic.
- Probe fixtures must have matching oracle and port branches (`conformance/oracle_probe.mjs` and `tests/PiSharp.Probe/Program.cs` + `Probe*.cs`) and be generated with `--generate`.
- `./verify --final` also requires: all matrix rows Verified, no stub markers in source/spec/conformance/scripts, valid spec links/anchors, a resolved independent cold-read record in `docs/audits/cold-read.json` with existing evidence, and current-run evidence bound to the working tree.
- If changing `spec/`, `conformance/`, or matrix evidence after an audit, update the cold-read findings/evidence as needed and rerun `python3 scripts/check-audit.py` plus `./verify --final`.
