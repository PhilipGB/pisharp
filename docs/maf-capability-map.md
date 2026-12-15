# MAF capability map

Pinned packages (`Directory.Packages.props`): `Microsoft.Agents.AI` 1.28.0,
`Microsoft.Agents.AI.Abstractions` 1.28.0, `Microsoft.Extensions.AI` 10.11.0, .NET 10 (`net10.0`).
The reference contract is pinned Pi 1.10.0 (commit `c5f7ea7d68395fff23c0504e9d4d39eda5f26a6e`).

Rule: Pi's wire, session, message, event and tool contracts take precedence over framework
convenience. MAF is used where it matches the contract without changing observable behaviour;
custom code is isolated behind Pi domain types and documented below.

## Status legend

- **Implemented** — native code exists in PiSharp and is covered by verified matrix evidence.
- **Experimentally evaluated** — an option was evaluated with a concrete prototype/package; the
  outcome (adopted or rejected) is recorded with the reason.
- **Rejected** — option rejected for the Pi contract path; reason recorded.
- **Planned** — required Pi capability is not yet implemented/verified (matrix row Open); no
  scope reduction is approved.

## Capability decisions

| Pi capability | Status | MAF option evaluated | Approach in PiSharp | Evidence / justification |
|---|---|---|---|---|
| Agent boundary (`AIAgent` run/stream/session) | Implemented | `AIAgent`, `AgentSession`, `AgentResponse`, `AgentResponseUpdate`, session serialization | `PiSharp.Core.Maf.PiAgent : AIAgent` adapts Pi `AgentSession`; exposes `RunAsync`, `RunStreamingAsync`, session serialize/deserialize | Architecture tests require `PiAgent : AIAgent` and prohibit CLI/TUI assembly references from Core. Pi session/event state remains authoritative; MAF does not own Pi session files. |
| Provider inference (`IChatClient`) | Implemented | `IChatClient`, `ChatMessage`, `ChatResponseUpdate`, `ChatOptions`, `FunctionCallContent` | Pi provider clients (`ILlmClient`) emit Pi `ProviderEvent`s with Pi wire semantics; `PiChatClient` bridges to `IChatClient` for MAF callers | Provider wire contracts/cache markers/identity/usage/error strings need dedicated clients; `PiChatClient` is the MAF seam and architecture-tested. |
| OpenAI-compatible Chat Completions | Implemented | OpenAI-compatible connector / `OpenAIClient` (experimentally evaluated, rejected) | `OpenAiCompletionsClient` over `HttpClient`, honoring `models.json` `api`, `baseUrl`, `compat`, headers, reasoning, streaming | Wire differences (`compat` flags, tool id normalization, reasoning fields, usage cost, retry/error strings) are fixture-locked (`provider_*`, `openai_*`). |
| Anthropic Messages | Implemented | Anthropic provider connector (experimentally evaluated, rejected) | `AnthropicMessagesClient` over `HttpClient` | Exact `?beta=true`, `anthropic-beta`, cache_control placement, thinking blocks/signatures, tool_use streaming and error JSON shape are fixtures `anthropic_*`. |
| OpenAI Responses / Azure Responses | Implemented | OpenAI Responses connector (experimentally evaluated, rejected) | `OpenAiResponsesClient` + Azure config | Pi replay IDs, reasoning/encrypted content, strict/grammar tools, cache/session headers and error wording are fixtures `openai_responses_*`, `azure_*`. |
| Google Generative AI / Vertex / Interactions | Implemented | Google provider connectors (experimentally evaluated, rejected) | Native `GoogleGenerativeAiClient`, `GoogleInteractionsClient` | Exact request/stream/error/retry/quota behavior is fixture-locked (`google_*`). |
| Mistral / Pi Messages | Implemented | Provider connectors / custom clients evaluated | Native `MistralConversationsClient`, `PiMessagesClient` | Wire remapping, id hashing, streaming and diagnostic contracts are fixtures `mistral_*`, `pi_messages_*`. |
| Faux provider + deferred responses | Implemented | none in MAF | `PiSharp.Core.Providers.Faux*` implementation | Deterministic test provider and deferred-response handles are contract-tested (`faux_provider_contracts`). |
| Codex Responses transport (`AI-009`) | Planned | Provider-specific connector evaluated (not adopted) | Native transport planned (SSE/WebSocket/cached, auth headers) | Matrix row Open; no implementation claim. |
| Amazon Bedrock Converse Stream (`AI-014`) | Planned | AWS/MAF connectors evaluated (not adopted) | Native eventstream/SigV4/Converse adapter planned; work not yet verified | Matrix row Open; no conformance fixture yet. |
| Agent loop, tools, queues, hooks, retries, compaction | Implemented | `AIAgent` middleware / `ChatClientAgent` function invocation / MAF compaction/context providers (Rejected) | Custom Pi `AgentSession` loop emitting Pi events; MAF adapters only at boundary | Pi requires exact event interleaving, tool lifecycle, queue/retry/compaction ordering and session persistence; trigger middleware cannot reproduce this (`agent_*`, `compaction_*`, `tool_*` fixtures). |
| Session store and JSONL tree | Implemented | MAF `AgentSession` stores/context providers/chat history storage (Rejected) | Custom `SessionManager` with Pi v1/v2/v3 JSONL, entry tree, labels, context edits, migrations | JSONL schema, parentId tree, id formats, migrations and cwd behavior are external contracts (`session_*` fixtures). |
| Built-in tools (`read/write/edit/bash/powershell/grep/find/ls`) | Implemented | `AIFunction`, `AIFunctionFactory`, MAF file tools/HarnessAgent file access (Rejected for contract path) | Pi `ITool` implementations in Core with Pi schemas, validation, truncation and result details; exposed to MAF via adapters | Tool schemas, descriptions, error wording, fuzzy edit diff, truncation footers, streaming bash updates and temp output files are fixture-locked (`tool_*`, `powershell_tool_contracts`). |
| Messages/content blocks/events | Implemented | `ChatMessage`, `ChatResponseUpdate`, `AgentResponseUpdate` (adapter boundary only) | Custom Pi message/event JSON nodes with `JsonEvent` wire transform | Pi content block shapes, coding-agent roles, usage/cost and delta-only JSON updates differ from MAF serialization (`basic_json_stream`, `messages_*`). |
| MCP client / protocol / extension | Planned (partial C# scaffolding only) | MAF MCP tools (`McpClient`, tool adapters) (Rejected for contract path) | Pi MCP client/protocol plus extension config/CLI; existing partial scaffolding remains unverified | Matrix rows `MCP-001..003`, `CLI-013` Open; Pi config/naming/exposure/lifecycle/OAuth are contract (`mcp_*` fixtures exist but rows remain Open pending full protocol/OAuth/exposure). |
| Codemode sandbox | Planned | MAF CodeAct / Hyperlight CodeAct (Rejected for script API) | Pi QuickJS-compatible sandbox contract (`tools`, `ALL_TOOLS`, `text`, `image`, `exit`, `store/load`, `api`, `models`) | Matrix `CODE-001..002` Open; Pi sandbox API/limits/result format are external contract (`spec/codemode.md`). |
| Extensions (JavaScript host API) | Planned | MAF middleware/hooks (Rejected) | Dedicated Node.js extension-host sidecar executing existing extensions unchanged against `ExtensionAPI`; architecture in ADR 0002 (proposed) | Extensions are TypeScript/JS modules using Pi's event/API contract; matrix `EXT-001..006` Open. Core remains C#; JS host only runs extensions. |
| Skills and prompt templates | Implemented | MAF skills / context providers (experimentally evaluated, rejected) | Pi resource loader and command expansion | Discovery paths, frontmatter, ignore rules, prompt formatting and expansion are fixture-locked (`config_*`). |
| TUI / terminal | Planned | none in MAF | C# terminal/component implementation (`spec/tui.md`); architecture in ADR 0003 (proposed) | MAF has no terminal renderer; matrix `PLAT-010`, `TUI-001..002`, `CLI-015`, `TOOL-013` Open. Terminal capability helpers are already Implemented (`terminal_capabilities_contracts`). |
| Themes, color math, system theme | Implemented | none in MAF | `PiSharp.Core.Themes` (color model, OKHSL/OKLCH, system theme, schema, controller) | Presentation algorithms/schema/error text and selection semantics are fixture-locked (`themes_*`). |
| Telemetry | Implemented | OpenTelemetry .NET packages (experimentally evaluated, rejected for typed Pi contract) | `PiSharp.Core.Telemetry` contracts + in-memory adapter + renderTrace | Typed schemas/span/metrics/filter/rendering contracts are fixture-locked (`telemetry_contracts`). |
| Tool discovery (`tool_search`) | Implemented | none in MAF | `PiSharp.Core.Tools.ToolSearchRanking` BM25/tokenization/catalog search + `ToolSearchTool` | Tokenization, BM25 ordering, schema-reference text, scoping and deferred activation fixture-locked (`tool_search_contracts`). |
| RPC extension UI subprotocol | Implemented | none in MAF | `PiSharp.Core.Extensions.RpcExtensionUiContext` + CLI RPC routing | Dialog/fire-and-forget shapes, timeouts/cancellation/limitations fixture-locked (`rpc_extension_ui_contracts`). |
| JSON Schema validation/coercion (`pi-schema`) | Implemented | `JsonSchema.Net` (experimentally evaluated, rejected) | `PiSharp.Core.Schema` drafts 2020-12/7, resolver, errors, formats/IDNA, builders, coercion, extensions | Exact error messages/order, annotations, ECMAScript regex, formats, coercion and copy-on-write identity are fixture-locked (`schema_contracts`, 4213-case `schema_suite`). |
| Model catalog / `models.json` / auth | Implemented | MAF provider configuration (experimentally evaluated, rejected) | Embedded catalog, `ModelConfig`, credential resolver with env/command/auth.json precedence | Catalog data, resolution patterns, virtual models and credential precedence fixture-locked (`models_*`, `auth_*`, `cli_model_*`). |
| OAuth login/refresh (`AI-021`) | Planned | none in MAF | Non-interactive auth paths implemented; interactive browser/device login/refresh pending | Matrix `AI-021` Open. |
| Image and classifier model APIs | Implemented | none in MAF | `PiSharp.Core.Models` typed catalog/runtime + JSON provider clients | Wire protocols/routing/cost/usage/errors fixture-locked (`models_extra_*`). |
| Durable / Chord / Env / Evals / Apps | Planned | not covered by MAF core | Native ports pending according to their specs and matrix rows | Matrix `DURABLE-001`, `ENV-001`, `CHORD-001..002`, `EVALS-001`, `APP-001` all Open; no scope reduction approved. |
| Packages (`PI` packages sources/filters/builtins) | Planned (partial local CLI/resources scaffolding unverified) | none in MAF | Full package manager sources/config TUI still Open (`PKG-001..002`, `CLI-014`); existing local fixtures remain Open | Package resource/source/config contracts are in `spec/packages.md`; no parity claim. |

## Evaluation notes

- **Adopted**: MAF `AIAgent` and `Microsoft.Extensions.AI.IChatClient` are used only as
  host/embedding adapters (`PiAgent`, `PiChatClient`); Pi domain state, events and persistence stay
  authoritative. This is enforced by the architecture test project.
- **Experimentally evaluated and rejected**: provider connectors/serializers, MAF middleware/loop
  replacement, MAF session stores, `AIFunction` built-in tool replacement, `JsonSchema.Net`,
  OpenTelemetry .NET telemetry adapters, MAF provider configuration/auth and MCP/CodeAct adapters
  could not preserve the fixture-locked Pi contracts listed above.
- **Planned with proposed architecture**: JavaScript extension host (ADR 0002) and TUI (ADR 0003),
  plus MCP full protocol/OAuth, codemode, packages, Codex/Bedrock/OAuth providers, durable/chord/
  env/evals and monorepo apps. None of these rows may be declared verified until their matrix rows
  have passing fixtures and, where applicable, user approval (none recorded yet).
