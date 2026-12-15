# Codemode sandbox tool

Matrix: `CODE-001`, `CODE-002` (both **Open** — not yet verified by conformance fixtures; no
scope reduction is approved). Fixtures planned: codemode contract probes and CLI fixtures.

Codemode lets the model write a JavaScript script that calls the session's tools and non-chat
models without exposing intermediate calls to the LLM context; only the script output and return
value enter the tool result. This document defines the target language-independent contract.

## Sandbox script API {#sandbox} (`CODE-001`)

- The tool input is raw JavaScript source (not JSON, not a fenced block) executed as the body of
  an async function in a QuickJS-compatible sandbox. Top-level `await` and `return` are valid.
- The sandbox has no filesystem, network, timers, modules, `process`, `require`, or
  `WebAssembly`. `eval`/`Function` only create code inside the same VM. Scripts reach the outside
  world only through injected tools/globals and the model catalog.
- A first-line options comment controls execution:
  `// @options: {"max_output_tokens": 2000, "timeout_ms": 60000}`. An options line anywhere
  other than the first line fails before execution. `max_output_tokens` defaults to 10000 and
  keeps the start and end of excess text while writing the full text to a temp file whose path
  appears in the result. A script fails when output exceeds 16,777,216 characters of text and
  base64 image data or 100,000 `text()`/`image()`/`console` calls. `timeout_ms` is a hard deadline
  for the whole script including worker wait and is unset by default.
- Globals:
  - `tools.<name>(args)` returns a promise for a JSON round-tripped tool result; tool names map
    to identifiers by replacing characters invalid in JS identifiers with `_` (the original name
    remains available with bracket indexing). Case/punctuation-insensitive names that differ from
    exactly one tool map to that tool. A rejected/failed/blocked call rejects with an `Error`
    carrying the tool's error text. Unawaited calls are cancelled when the script ends; tool
    calls already made are not undone.
  - `ALL_TOOLS` lists `{name, description}` for every callable tool, with identifier names.
  - `text(value)` appends a text output item (strings unchanged, other values JSON-serialized).
    `console.log/info/warn/error/debug(...args)` append items to a separate console output block.
  - `image(urlOrItem)` appends an image item from a base64 data URL, `{image_url}`, or image block
    `{type:"image", data, mimeType}`. Remote URLs are rejected. PNG/JPEG/GIF/WebP are accepted.
  - `exit()` ends the script successfully immediately, keeping output and committed store
    writes. `return value` adds a text item like `text()`.
  - `store(key, value)` / `load(key)` read/write JSON values synchronously. `undefined` deletes
    the key. Stored updates commit only when the script succeeds and append a `codemode-store`
    custom session entry; each branch sees only updates on its path. Per-value JSON length limit
    is 262,144 characters and total store limit is 1,048,576.
  - `api(...args)` returns compact TypeScript API docs for a namespace, tool name, search
    `{query, namespace?, limit?}`, or `{namespace}` (default search limit 6; namespaces show
    signatures or tool names when over ~6,000 characters). Parameter/signature formatting is
    deterministic and truncates descriptions/notes at the defined limits.
  - `searchTools(query, {limit?, namespace?})` ranks callable tools with the shared BM25
    tokenizer/ranker (default limit 8) and resolves to `{name, description}[]`.
  - `describeTool(name)` resolves to tool description + TypeScript declaration or `undefined`.
  - `describeNamespace(name)` resolves to `{name, description?, instructions?, tools}` or
    `undefined`; lookup/describe of a connecting MCP namespace waits at most about a minute.
  - `models` exposes typed model catalog and non-chat model execution (below).
- Result format: text starts with `Script completed` or `Script failed` plus wall time and
  output. Text/image items appear in order on separate lines; when more than one text item is
  emitted, each starts with `==> text N/M <==`. Console calls follow in a
  `<console_output>` block, one line per call. Failures keep partial output followed by
  `Script error:` and the error message. Each image is saved to a temp file and the path is
  named before the image.
- Tool-call result shapes: tools with an output schema return structured values (`bash` returns
  `{output, truncated, full_output_path?, full_output_error?, exit_code, wall_time_seconds}`
  with output up to 1 MiB preserving first/last 512 KiB around an omission marker; read returns
  file text or an image block; edit/write return text; MCP tools return their full
  `CallToolResult` including `isError` and `structuredContent`). Other tools return text output.

## Worker, limits and catalog {#tool} (`CODE-002`)

- Node/Bun execution uses a worker thread per execution; scripts share one API, environment and
  result format with remote/inline sandboxes. Worker admission bounds concurrency, and nested
  tool calls are serialized/forwarded to the host with cancellation when the script ends.
- Memory limit is enforced in the VM; allocations beyond it fail with
  `InternalError: out of memory`. A script waiting on a promise that no pending tool can settle
  fails immediately rather than hanging. Timeouts and aborts terminate the worker/script and
  preserve the defined error result.
- `models` catalog helpers: `getModelsOfType(type, provider?)`, `getAvailableOfType(...)`,
  `getModelOfType(type, provider, id)`, `classify(model, context)`,
  `generateImages(model, context, options?)`. `type` is `chat`, `image`, or `classifier`. Chat
  models are listed but cannot be executed from scripts. `classify`/`generateImages` look up
  credentials from the provider catalog, run at most four model calls concurrently per script,
  return provider/model/usage/responseId/stopReason/errorMessage and typed answers/images, and add
  nested model usage and cost to the codemode tool result. Provider errors are returned in
  `stopReason`/`errorMessage`, not thrown; aborts propagate cancellation.
- The `codemode` tool description and system prompt section describe available tools/namespaces
  (including `connecting` MCP namespaces), with `codemode.mode` `on` (declared tools stay
  declared) or `only` (hide tools from model declarations and list them in the codemode
  section), and `codemode.inlineBudget` controlling inline declarations (estimated tokens,
  default 0). Tool exposure modes direct/codemode/deferred/hidden are defined in
  `spec/mcp.md` and `spec/extensions.md`.
