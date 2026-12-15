# Extensions

Matrix: `EXT-001..EXT-006`, `CODE-003` (all **Verified**). Fixtures: `ext_*` extension-host
fixtures and `tool_search_contracts` (`CODE-003`). The extension host runs unchanged extension
modules in the Node sidecar (ADR 0002) while core contracts stay in C#; this document records the
verified extension-host contract and the `tool_search` discovery/ranking behavior shared with
codemode.

## Extension loading {#loading} (`EXT-001`)

- Extensions are TypeScript/JavaScript modules discovered one level deep from trusted
  `<agent-dir>/extensions/*.ts|js`, `<agent-dir>/extensions/*/index.ts|js`, subdirectories with a
  `package.json` `pi.extensions` manifest, and trusted `<cwd>/.pi/extensions` equivalents; plus
  explicit `-e/--extension` paths/directories and package-provided extensions. Nested resources
  follow package manifests/filters (`spec/packages.md`).
- A module exports a default factory function (`export default function(pi: ExtensionAPI)`) that
  may be synchronous or asynchronous. The factory is awaited before startup events
  (`session_start`, `resources_discover`) and before provider registrations flush. An invalid or
  missing factory reports `Extension does not export a valid factory function: <path>`.
  TypeScript is loaded without requiring a prebuild; host package imports
  (`@earendil-works/pi-coding-agent`, `@earendil-works/pi-agent-core`, `@earendil-works/pi-ai`,
  `/models`, `/oauth`, `/providers/all`, `@earendil-works/pi-tui`, `typebox`, and legacy aliases)
  resolve to the port's shared module instances; relative and package dependencies resolve from
  the extension directory. Module loading is cached and cleared for reload.
- Extension locations/config are trusted-only project resources; extension errors are isolated
  to the extension and reported without crashing the host.

## Extension events {#events} (`EXT-002`)

- `pi.on(event, handler)` registers handlers; handlers compose in registration order with
  per-event result-merging rules. Event families: startup/lifecycle (`session_start`,
  `resources_discover`, `session_shutdown`), session events (`session_before_switch/fork/compact`,
  `session_compact`, `session_compact_failed`, `session_before_tree`, `session_tree`), input events
  (`input` can transform/handle), agent/turn events (`before_agent_start`, `agent_start`,
  `agent_end`, `turn_start`, `turn_end`, `message_*`, `prepare_request`, `finish_turn`,
  `prepare_next_turn`), model events (`model_select`, `thinking_level_select`), tool events
  (`tool_call` with block/modify result, `tool_result`, `tool_execution_*`), and user-bash events
  (`user_bash`). Cancellation returns a disposer; handler exceptions emit `extension_error` and
  follow mode-specific error rules.
- Hook results merge per contract (for example last non-empty block/cancel reason, mutations in
  order, compaction cancellation/failure events as in `spec/compaction.md#hooks`).

## ExtensionAPI methods {#api} (`EXT-003`)

- `registerTool(definition)`, `registerCommand(name, {description, handler})`,
  `registerShortcut(key, handler)`, `registerFlag(name, {description, type, default})`,
  `getFlag(name)`, `registerProvider(provider)`, `registerEntryRenderer(type, renderer)`,
  `registerMessageRenderer`, `registerMarkdownTransformer`, `on`, `sendMessage`, `appendEntry`,
  `appendUsage`, `setSessionName`, `getSessionName`, `setActiveTools`, `getActiveTools`,
  `shutdown`, and event-bus helpers. Registrations made during or after load apply to the live
  session; async provider registrations queue until session activation.
- Extension flags appear as CLI flags and unknown `--flag` options are accepted when registered
  (see `spec/cli.md#arguments`).

## ExtensionContext {#context} (`EXT-004`)

- Handler and tool `ctx` carries `ui`, `mode` (`tui`/`rpc`/`print`/`json`), `hasUI`, `cwd`,
  `sessionManager`, active `model`, `thinkingLevel`, `getSystemPrompt`, `waitForIdle`,
  `newSession`, `switchSession`, `fork`, `reload`, and command-context helpers (dialogs,
  notifications/status/widgets, custom components, theme/keybindings access). UI calls follow the
  mode contract: terminal dialogs/components in TUI mode, RPC request/response subprotocol
  (`spec/rpc.md#extension-ui`), and documented no-op/fallback degradation in headless modes.
  Session replacement APIs honour trust, persistence and cancellation rules from
  `spec/session.md`.

## Custom tools and exposure {#tools} (`EXT-005`)

- `registerTool` definitions include `name`, `label`, `description`, JSON Schema `parameters`,
  optional `promptSnippet`/`promptGuidelines`, `exposure` (`direct` default, `codemode`,
  `deferred`, `model-only`, `hidden`), `defaultActive`, `reachesTools`, `constrainedSampling`,
  and `execute(toolCallId, params, signal, onUpdate, ctx)`. Arguments are coerced/validated with
  pi-schema before execution; errors format per `spec/tools.md`; result shape `{content, details?,
  structuredContent?, isError?, terminate?}`.
- Exposure modes determine model declaration/codemode/tool_search visibility: `direct` tools are
  declared, `model-only` tools are declared when active but not callable from codemode,
  `codemode`/`deferred` tools are reachable via codemode or `tool_search`, and `hidden` tools are
  not exposed. Dynamic activation uses the shared active-tool set and session tool-change
  recording. MCP server registrations and tool naming follow `spec/mcp.md#extension`.

## Errors, modes and reload {#errors} (`EXT-006`)

- Extension discovery/factory/handler/tool errors are reported as diagnostics/`extension_error`
  records (RPC event shape per `spec/json.md`) and do not corrupt session state; print/JSON modes
  have no interactive UI degradation beyond documented context behavior. A failed extension load
  skips that extension while continuing startup. Hot reload clears module caches and re-runs
  factories, disposing old subscriptions/registrations and reapplying new ones; shutdown runs
  disposers in reverse order. Extension output/logging never contaminates protocol stdout.

## Tool discovery and ranking (`CODE-003`) {#tool-search}

Fixture `tool_search_contracts`. `tool_search` searches tools that are not yet declared to the
model (`exposure` `"codemode"` or `"deferred"`) and activates the matches so the next model call
declares them. Activation goes through the active tool set, preserving existing order and appending
loaded names; activation is recorded by the session like any tool change.

### Tool definition (`CODE-003`)

The extension registers one tool, inactive by default (`defaultActive: false`):

- `name`: `"tool_search"`
- `label`: `"tool_search"`
- `description` (also the model-facing description, no server-specific text):
  ```
  # Tool discovery

  Searches over deferred tool metadata with BM25 and exposes matching tools for the next model call.

  Some of the tools, such as tools of MCP servers, may not have been provided to you upfront, and you should use this tool (`tool_search`) to search for the required tools. For MCP tool discovery, always use `tool_search`.
  ```
- `promptSnippet`: `"Search for tools that are not loaded yet and load the matches"`
- `exposure`: `"model-only"` (declared when active, not callable from codemode scripts)
- `reachesTools`: `"all"` (a query may reach any not-yet-declared tool)
- `parameters` (JSON Schema): object with required property `query` (string,
  description `"Search query for deferred tools."`) and optional property `limit` (number,
  description `"Maximum number of tools to return. Defaults to 8."`). No additional-properties
  restriction is added by the schema.

### Execution (`CODE-003`)

`execute({query, limit})`:

1. If `query.trim()` is empty, throw `query must not be empty`. The default limit is 8. A supplied
   `limit` must be a JSON integer greater than zero; otherwise throw
   `limit must be a positive integer` (`limit: null` uses the default). Non-number values,
   fractions, zero, and negatives fail.
2. With no tool environment, the loaded list is empty. Otherwise let `active` be the current
   active tool names (order preserved) and `all` the registered tool infos. Candidate tools are
   those satisfying all of:
   - `exposure` is `"codemode"` or `"deferred"` (`direct`, `model-only`, and `hidden` tools are
     never searchable);
   - the tool name is not already in `active`;
   - its parameter schema is declarable to model providers: every property name anywhere in the
     schema, including inside arrays and nested objects, matches
     `^[a-zA-Z0-9_.-]{1,64}$`; values under `const`, `enum`, `default`, and `examples` are not
     inspected (arrays recurse, non-object values are declarable).
3. Build a search catalog from the candidates: each tool contributes `{name, description,
   inputSchema: parameters, namespace: namespace?.name}`; each candidate with a namespace
   contributes its namespace object (name, description, instructions, aliases, pending).
4. Rank with `searchCatalog(catalog, query, limit)` (BM25 below), take matched tool names in rank
   order, append them to the active list via `setActiveTools([...active, ...matches])` when any
   matched, and map each to `{name, description: candidate.description ?? ""}`.
5. Return text content:
   - no matches: `"No matching tools found."`
   - otherwise `Loaded <N> tool(s). They are available from your next call:\n` followed by one
     line per tool: `- <name>: <first line>` where `<first line>` is the trimmed description up to
     its first `\r?\n`. `tool` is singular only for N = 1.
   Details are `{loaded:<matched names in rank order>}`.

Example: with active `["tool_search"]` and a deferred tool `mcp__docs__search` described
`"Search the docs."`, query `"search the docs"`, limit 1 activates
`["tool_search", "mcp__docs__search"]` and returns
`Loaded 1 tool. They are available from your next call:\n- mcp__docs__search: Search the docs.`
(`tool_search_contracts.execute_loads_one_deferred`). Already-active tools, non-declarable
schemas, hidden/direct tools, and missing matches return `"No matching tools found."`
(`execute_*` cases).

### Tokenization (`CODE-003`)

`tokenize(text)` (shared with codemode ranking) is deterministic:

1. Normalize Unicode NFC (`cafe\u0301` -> `café`).
2. Split camel-case boundaries in ASCII identifiers:
   `([a-z0-9])([A-Z])` -> `$1 $2`, then `([A-Z]+)([A-Z][a-z])` -> `$1 $2`.
3. Lowercase. Replace every run of characters that are not Unicode Letter (`L`), Mark (`M`), or
   Number (`N`) with a single space.
4. Word-segment the normalized text with Unicode word boundaries (ICU-compatible segmentation as
   in `Intl.Segmenter` with granularity `"word"`): ASCII-only text splits on spaces; non-ASCII
   text preserves words such as `搜索`, `仓库`, `问题`, `文書`, `を`, `検索`, `ค้นหา`, `เอกสาร`,
   `résumé`, `cafés`, and separates script boundaries in mixed identifiers
   (`搜索GitHub_repoIssues` -> `搜索 git hub repo issue`).
5. Drop empty tokens and English stop words: `a an and are as at be by for from in is it of on or
   that the this to with`.
6. For tokens matching `^[a-z0-9]+$`, apply a light singular stem: length > 4 ending `ies` becomes
   `y`-suffix (`queries` -> `query`); length > 4 ending `ches|shes|sses|xes|zes` drops two
   characters; length > 3 ending in `s` (but not `ss`) drops the final `s`. Other tokens are kept
   unchanged.

All tokenizer cases are fixture-locked in `tool_search_contracts.tokenize_*`.

### BM25 ranking (`CODE-003`)

`rankDocuments(query, documents, limit)` returns names, best first; each document has `name`,
`text` (description plus schema text), and optional `namespaceText`. Empty query, no documents, no
query terms, or `limit <= 0` returns `[]`.

For each document:
- `nameTerms` = set of `tokenize(name)`.
- `localNameTerms` = set of `tokenize(last segment of name split by "__")`.
- `textCounts` = term frequencies of `tokenize(text)`; `textLength` = sum of counts.
- `namespaceTerms` = set of `tokenize(namespaceText ?? "")`.

Constants: `k1 = 1.2`, `b = 0.75`, name weight `3`, namespace weight `0.5`. Query terms are the
distinct tokens of `tokenize(query)`, in first-seen order. For each query term, document frequency
is the number of documents containing the term in any field; inverse document frequency is
`ln(1 + (N - df + 0.5) / (df + 0.5))`. Average text length is the mean of `textLength` (or 1 when
zero). For each document:

```
norm = k1 * (1 - b + b * textLength / averageLength)
weight(term) = (term in nameTerms ? 3 : 0)
             + (term in namespaceTerms ? 0.5 : 0)
             + (count(term) * (k1 + 1)) / (count(term) + norm)
score = sum(idf(term) * weight(term))
covered = number of query terms with weight > 0
```

Drop documents with `score == 0`. If every local name term appears in the query (and there is at
least one), add the sum of all query-term IDFs to the score (`fullNameBonus`). A document is an
**exact name match** when the normalized query equals the normalized full name or the name ends
with `"__" + normalizedQuery`, where normalization trims, lowercases, and replaces every character
outside `[a-z0-9_$]` with `_`. Sort by exact match first, then descending `covered`, then
descending score; ties preserve document order. Return at most `limit` names.
Cases from `tool_search_contracts.rank_*` include Unicode queries, exact names, name matches
outranking description mentions, namespace text, whole-name bonuses, and coverage ordering
(`screenshot window` selects the tool covering both terms).

### Tool search text and schema references (`CODE-003`)

`toolSearchText({description, inputSchema})` collects searchable text, joined by single spaces
after dropping whitespace-only parts:
- start with `description ?? ""`;
- recursively walk schema objects in this order: follow local `$ref` targets first, then append
  `description` if a string, then for each `properties` entry append the property name and walk its
  schema, then walk `items`, then walk each variant of `anyOf`, `oneOf`, and `allOf`;
- local references are only `#` or `#/...`; pointer segments are URI-decoded (`decodeURIComponent`
  errors yield no target) and JSON-Pointer-unescaped (`~1` -> `/`, `~0` -> `~`), traversing objects
  only. Boolean targets are returned but contribute no text/further walk.
- a `seen` set starts with the root schema object; a referenced object is walked at most once, so
  shared and recursive definitions contribute once and unreferenced `$defs` are never visited;
  remote references and unresolved/malformed references contribute nothing. The property name in
  the parent is still emitted for a dangling reference.

Fixture cases `tool_search_contracts.search_text_*` cover referenced properties, escaped pointer
segments, recursive/shared definitions, unresolved/malformed/remote references, and array/variant
schemas.

### Catalog search and namespace scope (`CODE-003`)

`searchCatalog(catalog, query, limit, within?)` builds one document per tool in the pool:
`name = tool.name`, `text = toolSearchText(tool)`, and, when no `within` namespace list is given
and the tool has a namespace found in `catalog.namespaces`, `namespaceText` is
`"<name> <description ?? \"\"> <instructions ?? \"\">"`. When `within` is supplied, only tools whose
namespace is in `within` are pooled and namespace text is omitted because every candidate shares
it. Rank with `rankDocuments` and map ranked names back to tools (first matching pool tool). Cases
`tool_search_contracts.catalog_*` verify namespace-scoped searches exclude shared namespace words,
unscoped searches include them, and limits apply after ranking.

### Port API (`CODE-003`)

The C# core exposes `ToolSearchRanking` (`Tokenize`, `RankDocuments`, `ToolSearchText`,
`SearchCatalog`, `ResolveSchemaRef`), catalog/document/namespace types,
`IToolSearchEnvironment`/`InMemoryToolSearchEnvironment`, and `ToolSearchTool : ITool`
(`Name`, `Label`, `Declaration`, `PromptSnippet`, `Exposure = "model-only"`,
`DefaultActive = false`, `ReachesTools = "all"`, and `ExecuteAsync`). `McpInputSchema.IsDeclarable`
implements the provider property-name check. Fixture `tool_search_contracts` replays 74 oracle
cases covering metadata, tokenization, BM25 ranking, schema-reference search text, catalog scoping,
deferred activation, declarability filtering, defaults, and validation errors.
