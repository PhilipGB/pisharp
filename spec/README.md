# PiSharp specifications

These documents are language-agnostic specifications of the behaviour ported from the pinned Pi
reference (`reference/pi` at commit `c5f7ea7d68395fff23c0504e9d4d39eda5f26a6e`, version 1.10.0).
They are written so that a clean-room implementation can be built from `spec/` and
`conformance/` alone.

Normative words: **MUST** is required for behavioural parity, **MUST NOT** is forbidden,
**SHOULD** documents a default that can be configured. Every normative statement is tied to a
matrix row in `compat/matrix.yaml` and to a fixture or test in `conformance/`.

## Index

| Domain | Spec | Matrix rows |
|---|---|---|
| CLI parsing, modes, help, list-models | [cli.md](cli.md) | CLI-001..CLI-008, PLAT-011 |
| Messages, content blocks, system replay | [messages.md](messages.md) | MSG-001..MSG-005 |
| Session JSONL format, tree, migration, context | [session.md](session.md) | SESS-001..SESS-009 |
| Session and agent event stream | [events.md](events.md) | MSG-004, CLI-006 |
| Agent loop, queues, hooks, abort | [agent-loop.md](agent-loop.md) | AGENT-001..AGENT-009 |
| Retries and error classification | [retries.md](retries.md) | AGENT-008, AI-019 |
| Built-in tools | [tools.md](tools.md) | TOOL-001..TOOL-012, PLAT-005..007 |
| Providers and model registry | [providers.md](providers.md) | AI-001..AI-004, AI-017..AI-019, AI-024..AI-026 |
| OpenAI-compatible providers | [providers-openai.md](providers-openai.md) | AI-005..AI-009 |
| Anthropic Messages provider | [providers-anthropic.md](providers-anthropic.md) | AI-010, AI-011 |
| Other providers | [providers-other.md](providers-other.md) | AI-012..AI-016 |
| Configuration, settings, resources | [config.md](config.md) | CFG-001..CFG-011 |
| Skills and prompt templates | [skills.md](skills.md), [prompts.md](prompts.md) | CFG-006, CFG-007 |
| Compaction and branch summaries | [compaction.md](compaction.md) | COMP-001..COMP-006 |
| JSON event stream framing | [json.md](json.md) | CLI-006 |
| RPC protocol | [rpc.md](rpc.md) | CLI-009..CLI-011 |
| Authentication | [auth.md](auth.md) | CLI-012, AI-004, AI-021 |
| Extensions (JavaScript host contract) | [extensions.md](extensions.md) | EXT-001..EXT-006, CODE-003 |
| MCP client and extension | [mcp.md](mcp.md) | MCP-001..MCP-003, CLI-013 |
| Codemode sandbox tool | [codemode.md](codemode.md) | CODE-001, CODE-002 |
| Pi packages | [packages.md](packages.md) | PKG-001, PKG-002, CLI-014 |
| JSON Schema validation/coercion | [schema.md](schema.md) | SCHEMA-001, SCHEMA-002 |
| Terminal UI and capabilities | [terminal.md](terminal.md), [tui.md](tui.md) | PLAT-009, PLAT-010, TUI-001, TUI-002, CLI-015 |
| Platform behaviour | [platform.md](platform.md) | PLAT-001..PLAT-008 |
| Session export | [export.md](export.md) | SESS-009, CLI-008 |
| Caching and cache warming | [caching.md](caching.md) | AI-020 |
| Themes and keybindings | [themes.md](themes.md), [keybindings.md](keybindings.md) | CFG-008, CFG-009 |
| Telemetry, durable, env, chord, evals, apps | [telemetry.md](telemetry.md), [durable.md](durable.md), [env.md](env.md), [chord.md](chord.md), [evals.md](evals.md), [apps.md](apps.md) | TELEM-001, DURABLE-001, ENV-001, CHORD-001/002, EVALS-001, APP-001 |
| Additional models (images/classifiers) | [models-extra.md](models-extra.md) | AI-023 |
