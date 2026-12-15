# RPC protocol

Matrix: CLI-009..CLI-011. Fixtures: `rpc_basic`, `rpc_compact`, `rpc_session_ops`,
`rpc_bash_cases`, `rpc_bash_abort`, `rpc_retry_abort`, `rpc_extension_ui_contracts` (`CLI-011`).

## Framing and lifecycle (`CLI-009`)

- Input is strict LF-framed JSONL on stdin. Lines ending in `\r` strip that one `\r`; indefinite
  streaming handles partial lines and multi-byte UTF-8; only `\n` splits records. Blank lines parse
  as errors. EOF waits for in-flight command handlers, active runs/queues, and then exits 0.
- Each input line is dispatched independently (not serialized): a running `prompt` or `bash`
  does not block `abort`, `abort_bash`, `abort_retry`, `steer`, queue/state/query commands.
- Output is LF-only JSONL on stdout (diagnostics go to stderr). Request IDs are echoed in responses.
- Malformed JSON: `{"id":?,"type":"response","command":"parse","success":false,
  "error":"Failed to parse command: <Node-style JSON syntax message>"}`, where truncated string
  errors use `Unterminated string in JSON at position <N> (line L column C)` and truncated
  objects/arrays/values use `Unexpected end of JSON input`.
- Command response shape: optional `id`, `type:"response"`, `command:<type>`, `success:true`, and
  `data` when defined; errors omit `data` and set `success:false, error:<message>`. Unknown
  command: `Unknown command: <type>`.
- Session events are streamed as `JsonEvent.ToJson(event)` records: `message_update` transformed
  to `{type:"message_update", usage, assistantMessageEvent}` (without `partial`; `toolcall_start`
  adds `id`/`toolName`); all other events as emitted including `agent_start/turn_start/message_*`/
  `tool_execution_*`/`turn_end`/`agent_end`/`agent_settled`, `compaction_*`, `auto_retry_*`,
  `queue_update`, `session_info_changed`, `thinking_level_changed`, `entry_appended`.
- `agent_settled` with `aborted` indicates the session is idle. `prompt` responds as soon as
  preflight succeeds (`data:{disposition:"started"|"queued"}`) or errors before starting; run
  continues asynchronously.

## Commands (`CLI-010`)

- Prompt/queues: `prompt {message, images?, streamingBehavior?}`, `steer {message,images?}`,
  `follow_up {message,images?}` (response `disposition`), `abort`, `clear_queue` (data
  `{steering:[text],followUp:[text]}`). `steer`/`follow_up` queue and emit `queue_update`.
- Model/thinking: `set_model {provider,modelId}` returns model JSON or error
  `Model not found: <provider>/<modelId>`; `cycle_model` returns `{model,thinkingLevel,isScoped}`
  or null; `get_available_models` returns `{models}`; `set_thinking_level {level}` appends
  `thinking_level_change` only when changed and emits `thinking_level_changed`;
  `cycle_thinking_level` returns `{level}` or null; `get_available_thinking_levels` returns
  `{levels}`.
- Modes/settings: `set_steering_mode`/`set_follow_up_mode` (`all|one-at-a-time`),
  `set_auto_compaction {enabled}`, `set_auto_retry {enabled}`, `abort_retry` (cancels an in-progress
  retry delay; emits `auto_retry_end {success:false, attempt, finalError:"Retry cancelled"}`
  before the response and before `agent_settled`), `abort_bash` (cancels running user bash;
  returns immediately, original `bash` response later has `cancelled:true` and omits `exitCode`).
- `compact {customInstructions?}`: manual compaction as in `spec/compaction.md`; response data is
  the compaction result. Second consecutive compact returns error `Already compacted`. Errors
  emit `compaction_end {reason:"manual", errorMessage:"Compaction failed: <msg>", aborted:false,
  willRetry:false}` before the error response.
- `bash {command, excludeFromContext?, id?}`: executes via shell (`shellPath`/shellCommandPrefix`
  settings, session env) in session cwd; streams sanitized output chunks as
  `bash_execution_update {type, id?, delta}` (one event per decoded/sanitized chunk; ANSI
  sequences stripped, binary control chars removed, CR removed); retries? no. Response data
  `{output, exitCode?, cancelled, truncated, fullOutputPath?, fullOutputError?}` (output is
  tail-truncated to 2000 lines/50KB, full output saved to temp file when truncated; cancelled
  omits exit code). Stores a `bashExecution` session message unless agent is streaming (deferred
  until `agent_end`) and refreshes context so `get_messages` includes it and next prompt replays
  it as user text (`Ran \`cmd\`\n\`\`\`\noutput\n\`\`\`` unless `excludeFromContext:true`).
- `get_state`: `{model,thinkingLevel,isStreaming,isCompacting,steeringMode,followUpMode,
  sessionFile?,sessionId,sessionName?,autoCompactionEnabled,messageCount,pendingMessageCount}`.
- `get_session_stats`: totals across all session message/usage/compaction/branch_summary entries
  and `contextUsage` (null tokens/percent after compaction until new post-compaction usage;
  omitted if no model/window).
- Session: `new_session {parentSession?}` creates a fresh persistent/in-memory session preserving
  cwd, session directory and current runtime options (model/thinking are appended for new
  sessions; response `{cancelled:false}`); `switch_session {sessionPath}` opens a session file
  (missing file error `Session file not found: <abs>`, missing cwd error `Session working
  directory does not exist: <cwd>`); `fork {entryId}` requires a user message entry on the active
  branch (`Invalid entry ID for forking`), branches before that entry into a new session (or fresh
  session with parentSession when parentId null), returns `{text, cancelled:false}`; `clone`
  branches at current leaf (`Cannot clone session: no current entry selected` when no leaf),
  returns `{cancelled:false}`. Persisted sessions require an existing file for fork/clone
  (`This session has not been saved yet. Send a message before cloning or forking it.`). New
  sessions from clone/fork reuse the previous session directory and record `parentSession` in the
  new header. All replacements re-subscribe event output to the new session.
- Query: `get_fork_messages` returns `{messages:[{entryId,text}]}` for user messages on branch;
  `get_entries {since?}` returns `{entries, leafId}` (entries strictly after `since`; unknown
  since error `Entry not found: <id>`); `get_tree` returns `{tree, leafId}`; `get_messages`
  returns finalized agent-state messages (including coding-agent roles such as `bashExecution`);
  `get_last_assistant_text` returns `{text}` (null if none); `set_session_name {name}` trims and
  rejects empty names (`Session name cannot be empty`), appends `session_info` and emits
  `session_info_changed {name}`.
- `get_commands` returns slash commands: built-in extension commands (`llama`, `mcp` unless
  `--no-mcp`/`--no-extensions`), prompt templates (`source:"prompt"`), skills
  (`name:"skill:<n>", source:"skill"`), each with `sourceInfo {path,source,scope,origin}`.

## Session replacement behaviour (`rpc_session_ops`)

Cloning and new sessions create fresh session files only once a conversation message is
persisted; before that `sessionFile` is present for the newly selected persistent session. Session
files are enumerated under the configured session directory; `switch_session` to a pre-existing
file exposes its header id and messages. `fork` with an unknown entry returns error
`Invalid entry ID for forking`. Event stream continues on the replacement session.

## Extension UI {#extension-ui} (`CLI-011`)

Fixture `rpc_extension_ui_contracts`. In RPC mode extension UI calls become a request/response
subprotocol alongside RPC commands and session events. `ctx.mode` is `"rpc"` and `ctx.hasUI` is
`true`; the dialog and fire-and-forget methods below are functional through the protocol. Requests
are stdout JSONL records with `type:"extension_ui_request"`, a unique `id` (opaque to the client;
the fixtures normalize IDs in order as `req-1`, `req-2`, ...), and `method`. JSON fields whose value
is undefined (absent optional text, placement, lines) are omitted from the serialized record; an
explicit empty string or empty array is preserved.

### Dialog methods

`select(title, options, opts?)`, `confirm(title, message, opts?)`, `input(title, placeholder?,
opts?)`, and `editor(title, prefill?)` emit a request and return a task that completes only when a
matching `extension_ui_response` input record arrives, the dialog's timeout expires, its abort
signal is cancelled, or the input stream shuts down. The request is emitted synchronously before
the call waits; the request fields are:

- `select`: `id`, `method:"select"`, `title`, `options` (string array), and optional `timeout` in
  milliseconds (`timeout` is included whenever the dialog options carry a timeout value, even zero).
- `confirm`: `id`, `method:"confirm"`, `title`, `message`, optional `timeout`.
- `input`: `id`, `method:"input"`, `title`, optional `placeholder`, optional `timeout`.
- `editor`: `id`, `method:"editor"`, `title`, optional `prefill` (no timeout option).

A matching response is an input JSONL record `{type:"extension_ui_response", id, ...}`. It is
consumed silently (no response record is written) and resolves the pending dialog; unknown ids are
ignored. Field rules:

- `select`/`input`/`editor`: `value` (string) resolves the chosen/entered text; `cancelled:true`
  resolves `undefined`/null. A cancelled flag wins over any `value`; a response missing both fields
  or missing `value` resolves null/undefined.
- `confirm`: `confirmed` boolean resolves to that boolean; `cancelled:true` resolves false; a
  missing `confirmed` resolves false. `cancelled:false` with `confirmed` uses `confirmed`.
- If dialog options include an abort signal that is already cancelled before the call, the method
  resolves to its default (`undefined` for select/input/editor, `false` for confirm) without
  emitting a request. If the signal is cancelled while waiting, the pending request's task resolves
  to the default immediately and the request entry is removed; a late response is ignored.
- A dialog with a timeout value auto-resolves to its default when the timeout elapses; the
  client does not send a timeout response. The timer and cancellation registration are cleaned up
  on every resolution path.

### Fire-and-forget methods

These emit `extension_ui_request` records without waiting for a response:

- `notify(message, type?)`: `method:"notify"`, `message`, optional `notifyType` (`"info"`,
  `"warning"`, or `"error"`; omitted when no type was supplied).
- `setStatus(key, text)`: `method:"setStatus"`, `statusKey`, optional `statusText` (omitted when
  text is undefined to clear the entry; an empty string is sent).
- `setWidget(key, content, options?)`: `method:"setWidget"`, `widgetKey`, optional `widgetLines`
  string array (omitted when content is undefined to clear; empty array clears to no lines), and
  optional `widgetPlacement` (`"aboveEditor"` or `"belowEditor"`; omitted when unset). A component
  factory (non-array, non-undefined content) is ignored and emits no record.
- `setTitle(title)`: `method:"setTitle"`, `title`.
- `set_editor_text` (`setEditorText(text)`): `method:"set_editor_text"`, `text`.
- `pasteToEditor(text)` delegates to `setEditorText` without terminal paste handling, emitting
  `set_editor_text`.

### Limitations

Terminal-only UI methods are degraded as follows in RPC mode (no request records):

- `custom()` returns `undefined`/null.
- `onTerminalInput(handler)` returns a no-op unsubscribe function.
- `setWorkingMessage()`, `setWorkingVisible()`, `setWorkingIndicator()`,
  `setHiddenThinkingLabel()`, `setFooter()`, `setHeader()`, `addAutocompleteProvider()`,
  `setEditorComponent()`, and `setToolsExpanded()` are no-ops.
- `getEditorText()` returns `""`; `getEditorComponent()` returns `undefined`/null; even after
  `setEditorComponent(factory)` it still returns undefined.
- `getToolsExpanded()` returns `false`.
- `getAllThemes()` returns `[]`; `getTheme(name)` returns `undefined`/null.
- `setTheme(nameOrTheme)` returns `{success:false, error:"Theme switching not supported in RPC
  mode"}`.

The RPC server's extension UI context is `RpcExtensionUiContext` in the core library: it owns
pending dialog completions and writes request records through the same stdout lock as command
responses and session events. Input lines with `type:"extension_ui_response"` are routed to
`HandleResponse` before command dispatch and are not counted as active commands. Fixture
`rpc_extension_ui_contracts` verifies every request shape, response/fallback/cancel/timeout/abort
behavior, fire-and-forget omission rules, and all limitations against an oracle child process
running the reference RPC mode with a scripted session.
