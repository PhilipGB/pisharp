# RPC protocol

Matrix: CLI-009..CLI-011. Fixtures: `rpc_basic`, `rpc_compact`, `rpc_session_ops`,
`rpc_bash_cases`, `rpc_bash_abort`, `rpc_retry_abort`. Extension UI subprotocol (CLI-011) remains
pending. `export_html` command remains pending.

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

## Extension UI (`CLI-011`)

Pending implementation with the extension host: `extension_ui_request` records and
`extension_ui_response` input handling for select/confirm/input/editor/notify/setStatus/setWidget
and RPC limitations.
