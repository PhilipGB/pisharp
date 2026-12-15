# PiSharp

PiSharp is a clean-room C#/.NET 10 port of [Pi](https://github.com/earendil-works/pi) 1.10.0, built on Microsoft Agent Framework (MAF) at the agent boundary and verified for behavioural parity against the pinned upstream implementation.

The port covers the Pi CLI and RPC modes, agent loop and queues, JSONL sessions and exports, built-in tools, provider adapters, compaction, configuration/resources, auth/OAuth, MCP, extensions, codemode, packages, telemetry, themes/keybindings, the terminal UI, and the durable/env/chord/evals/apps contract layers.

## Highlights

- **Pi-compatible runtime contracts** — Pi's message, event, session, tool-result and provider wire formats remain authoritative; MAF is used through `PiAgent : AIAgent` and `PiChatClient : IChatClient` adapters.
- **Native C# TUI** — main/alternate screen rendering, components, Markdown, editor/input, themes, keybindings and tool renderers in `PiSharp.Tui`.
- **Node.js extension host sidecar** — runs existing JavaScript/TypeScript Pi extensions unchanged while C# owns sessions, tools, providers and state.
- **Provider coverage** — OpenAI-compatible (including Responses/Azure/Codex), Anthropic Messages, Google Generative AI/Vertex/Interactions, Mistral, Pi Messages, Bedrock Converse Stream, faux provider, and typed image/classifier APIs.
- **Oracle-verified conformance** — 264 fixture directories generated from the pinned Pi oracle, mapped to all 130 behavioural matrix rows.

## Requirements

- **.NET SDK 10.0.x** (the project targets `net10.0`; package versions are pinned in `Directory.Packages.props`).
- **Python 3** for the conformance harness and verification scripts.
- **Node.js 24** and a clean `reference/pi` checkout at commit `c5f7ea7d68395fff23c0504e9d4d39eda5f26a6e` (Pi 1.10.0) to build/check the oracle and run `./verify`. The reference checkout is read-only and is never read by production code.
- **Linux with bubblewrap/user namespaces** for the isolated deterministic test runner (`scripts/isolated-run.py`).

## Build and run

```bash
dotnet build PiSharp.slnx -v q --nologo -warnaserror

# Run the CLI (the built assembly is pi.dll; the apphost is pi on Linux)
dotnet src/PiSharp.Cli/bin/Debug/net10.0/pi.dll --help
dotnet run --project src/PiSharp.Cli -- --list-models

# Interactive TUI (requires a TTY)
dotnet src/PiSharp.Cli/bin/Debug/net10.0/pi.dll
```

Provider configuration, credentials, settings and sessions live under the Pi-compatible agent directory (`~/.pi/agent` by default, overridable with `--agent-dir` / `PI_CODING_AGENT_DIR`). Use `--mode text|json|rpc`, `--print`, and the commands shown by `--help` for non-interactive use. See `spec/config.md`, `spec/cli.md`, `spec/session.md` and `spec/providers*.md` for the contracts.

### OAuth account sign-in note

PiSharp does not bundle upstream Pi's Google OAuth client credentials. **Google AI Ultra** login and refresh are disabled by default; to enable them with your own Google Desktop OAuth client, set `PISHARP_GOOGLE_AI_ULTRA_CLIENT_ID` and `PISHARP_GOOGLE_AI_ULTRA_CLIENT_SECRET`.

Other subscription/OAuth provider flows use upstream-compatible client identifiers for parity. Review each provider's terms and application-registration requirements before using those account-login flows; API-key and ambient-credential provider usage is unaffected.

## Verify

```bash
# Full parity gate: oracle build/check, warnings-as-errors build, isolation,
# .NET tests, conformance/verification suite, specs, markers, matrix, audit.
./verify --final

# Focused conformance fixture(s): compare port against stored oracle output
python3 conformance/run.py <fixture-name> [<fixture-name>...]

# Regenerate expected output from the pinned oracle (never hand-edit expected.json)
python3 conformance/run.py --generate <fixture-name>

# Isolated test runs
python3 scripts/isolated-run.py -- dotnet test PiSharp.slnx --no-build --nologo -v q
python3 scripts/isolated-run.py -- python3 scripts/run_conformance_tests.py --json-out /tmp/conf.json
```

`./verify` writes machine-readable current-run evidence to `.verify/verification-evidence.json` and logs to `.verify/verify-logs/`. See [`docs/verification-integrity.md`](docs/verification-integrity.md) and [`AGENTS.md`](AGENTS.md) for the full verification and contribution rules.

## Repository layout

| Path | Purpose |
|---|---|
| `src/PiSharp.Core` | Standalone domain/runtime library: agent loop, sessions, tools, providers, config, extensions/MCP/codemode contracts, MAF adapter |
| `src/PiSharp.Cli` | `pi` executable: CLI parsing, modes, auth, MCP CLI, RPC and interactive mode wiring |
| `src/PiSharp.Tui` | Native C# terminal framework, components, themes and tool renderers |
| `src/PiSharp.ExtensionHost` | Node.js sidecar and Pi-compatible shims for JS/TS extensions |
| `tests/PiSharp.Probe` | Port-side probe executable used by conformance probe scenarios |
| `tests/PiSharp.Core.Tests`, `tests/PiSharp.Architecture.Tests` | xUnit unit and architecture/boundary tests |
| `spec/` | Language-agnostic normative contracts, indexed by `spec/README.md` |
| `conformance/` | Pinned-oracle harness, probe branches, fixtures and Python unittest suites |
| `compat/` | 130-row behavioural contract matrix, inventory lock and approval registry |
| `docs/` | ADRs, MAF capability map, verification integrity controls and cold-read audit record |

## Conformance model

- `spec/` defines the observable Pi contracts.
- `compat/matrix.yaml` maps every contract row to spec anchors, oracle fixtures/tests and evidence; every row is `Verified`.
- `conformance/fixtures/<name>/scenario.json` plus `expected.json` are generated from the pinned Pi oracle. Expected output is never derived from the port or hand-edited.
- `conformance/harness.py` normalizes only structurally nondeterministic runtime envelopes (clocks, ephemeral ports, generated IDs/paths); payloads remain byte-for-byte comparable.
- The Node.js extension host and conformance oracle are verification/extension surfaces only; production code never invokes the reference implementation for core behaviour.

## License and upstream attribution

This port targets Pi 1.10.0 at commit `c5f7ea7d68395fff23c0504e9d4d39eda5f26a6e`, which is MIT licensed (Copyright (c) 2026 Earendil Inc.). The pinned reference checkout is kept outside the published source tree; see `STATE.md` and `docs/decisions/` for provenance and architecture decisions.
