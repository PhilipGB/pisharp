# Agent loop

Matrix: AGENT-001..AGENT-009. Fixtures: `basic_json_stream`, `provider_multi_tools`,
`rpc_queue_steer`, `rpc_queue_followup`, `rpc_queue_modes`, `rpc_abort_stream`,
`rpc_bash_abort`, `provider_unknown_tool`, `provider_length_tool_calls`,
`provider_retry_success`, `provider_multi_tools`, `session_migration`.
Hook-specific APIs (`beforeToolCall`/`afterToolCall`/`transformContext` configured through public
SDK/extensions) and explicit `continue()` entry points remain pending surface implementation.

## Prompt lifecycle (`AGENT-001`)

A prompt run emits, in order: `agent_start`, `turn_start`, pending system/user/tool messages via
`message_start`/`message_end` (persisted when finalized), assistant streaming `message_start`/
`message_update`/`message_end`, tool lifecycle events and persisted toolResult messages,
`turn_end {message, toolResults}`, additional turns while tool calls/queues require model
requests, `agent_end {messages, willRetry}`, and finally `agent_settled {aborted}`.
`agent_end.messages` contains messages generated in the current agent run (reset across retry or
overflow-compaction continuation runs). The system prompt/tool loadout is captured as a system
message at the start of a run when absent/changed (sections/toolsAdded/toolsRemoved patch format;
see `spec/messages.md`).

## Tool execution (`AGENT-002`)

- Assistant tool calls execute in parallel (unless a tool specifies sequential execution) with
  preflight validation/hooks in source order; `tool_execution_start` is emitted in source order,
  completed results are committed in source order, while `tool_execution_end` events are emitted
  as each task completes. Immediate failures (unknown tool, validation error, blocked by hook,
  aborted before start) emit `tool_execution_end` without `durationMs` and with
  `details:{}`; executed tools include rounded `durationMs`.
- Tool arguments are prepared (for edit: JSON-string/single-object/legacy oldText/newText forms as
  in `spec/tools.md`) before validation; streamed/prepared argument mutations update the in-memory
  assistant message used for later turns (while the session file line persisted at `message_end`
  reflects the pre-mutation arguments).
- `stopReason == "length"` fails every tool call with
  `Tool call "<name>" was not executed: the response hit the output token limit, so its arguments may be truncated. Re-issue the tool call with complete arguments.`
  without executing them.
- Unknown tool error: `Tool <name> not found`.
- A batch terminates when all finalized results have `terminate:true`; then no further tool turn
  is requested. Tool results with `terminate:true` include `terminate:true` in the execution result
  JSON.

## Queues (`AGENT-003`)

Steering messages (`steer`) and follow-up messages (`follow_up`) are queued while streaming and
emit `queue_update {steering:[text],followUp:[text]}` on every enqueue/dequeue/clear. On delivery,
the message is removed from its queue and `queue_update` is emitted before the user message's
`message_start`/`message_end`. `steeringMode` / `followUpMode` control delivery:
- `one-at-a-time`: one queued message is delivered per subsequent model turn.
- `all`: all currently queued messages are delivered (each preceded by a `queue_update` showing
  the remaining queue) in the same turn.
Steering deliveries happen before follow-ups; follow-ups are considered when the model turn ends
without further tool calls. `clear_queue` returns and clears both queues (`{steering,followUp}`)
and emits `queue_update`. Fixtures cover steering default one-at-a-time, follow-up `all`,
steering `all` + follow-up one-at-a-time, and queue clearing.

## Abort (`AGENT-004`)

`abort` cancels an in-flight model stream/tool run, waits for idle, and returns after
`agent_settled`. Provider clients stream events live (not buffered until request completion) so
partial streaming updates are observable and cancellation interrupts the stream. On abort the
partial assistant content is finalized with `stopReason:"aborted"`,
`errorMessage:"Request was aborted"`, no raw stop reason/usage updates, and block end event(s) are
emitted; `turn_end` and `agent_end {willRetry:false}` follow, `agent_settled` has `aborted:true`.
`abort_bash` cancels session-level RPC bash and returns cancelled output as described in
`spec/rpc.md`; `abort_retry` cancels retry backoff before the event loop continues. Abort during
tool execution, queued messages, and retry are covered by the same cancellation token; dedicated
oracle fixtures for hook-triggered aborts remain pending.

## Tool hooks / validation (`AGENT-005`)

Tool arguments pass through prepareArguments (edit conversion as in `spec/tools.md#edit`),
then pi-schema coercion/validation. `argumentsError` fails immediately with
`Invalid arguments for tool "<name>": <error>`; schema failures format as
`Validation failed for tool "<name>":\n  - <path>: <message>\n\nReceived arguments:\n<pretty JSON>`
with JSON-pointer paths converted to dotted paths (`/edits/0/oldText` -> `edits.0.oldText`,
empty -> `root`). Each tool call is a standalone `runToolCall(toolCall, options)`:

- An already-aborted signal returns an error result `Operation aborted` before any hook or tool.
- Unknown tool returns `Tool <name> not found`; validation failures and unknown tools never invoke
  hooks and are reported as error outcomes with `details:{}`.
- `beforeToolCall({assistantMessage, toolCall, args, context})` receives the validated/coerced args.
  The args object is mutable: mutations apply to the executed arguments without revalidation
  (while the returned `toolCall` keeps the prepared call arguments). Returning `{block:true}`
  skips execution and `afterToolCall`, producing an error result whose content text is
  `reason` or `Tool execution was blocked`; `terminate:true` marks that result as terminating.
  Abort after the hook returns `Operation aborted`; a thrown hook error becomes an error result
  with the error message.
- Tool `execute` receives `(toolCallId, args, signal, onUpdate)` and may stream partial results to
  `onUpdate`; thrown errors become error results with the error message and `details:{}`.
- `afterToolCall({assistantMessage, toolCall, args, result, isError, context})` runs only for
  executed tools (including tools that throw), before termination checks. Overrides merge
  field-by-field: `content` replaces the full content array, `details`/`usage`/`structuredContent`
  replace when provided, `isError` and `terminate` override when provided; when `content` is
  replaced without `structuredContent`, structured content is dropped (empty content arrays still
  count as provided); otherwise omitted fields keep their executed values. A thrown after-hook
  error replaces the result with an error result carrying the hook error message.
- A batch terminates only when every finalized tool result sets `terminate:true`; a mixed batch
  continues to the next model turn. Blocked results count as finalized results for this rule.
  Tool results with `terminate:true` include `terminate:true` in `tool_execution_end` JSON.
- A response with `stopReason == "length"` fails all tool calls before hooks/execution with
  `Tool call "<name>" was not executed: the response hit the output token limit, so its arguments
  may be truncated. Re-issue the tool call with complete arguments.`

Probe fixture `agent_tool_runner_contracts` covers validation/coercion failure formatting, hook
ordering and args mutation, blocked/default/terminate outcomes, unknown/throwing/failing tools,
pre-aborted signals, update streaming, after-hook replacement semantics (content drop, structured
content, both, details, unfail, terminate, throwing after-hook) and batch termination rule.
Fixtures `tool_validation`, `provider_length_tool_calls`, `provider_multi_tools` cover schema
validation through the CLI, truncated length tool calls and parallel tool batching.

## Turn hooks / continuation (`AGENT-006`, `AGENT-007`)

Pending extension/SDK hook surfaces (`prepareRequest`, `finishTurn`, `prepareNextTurn`, explicit
`continue()` validation from non-assistant tails).

## Automatic retries (`AGENT-008`)

See `spec/retries.md`.

## Streaming updates (`AGENT-009`)

Provider events are converted to `message_update` with cumulative partial message in-process;
JSON/RPC wire transforms strip `partial` and expose only `usage` + `assistantMessageEvent`.
`text_start/delta/end`, `thinking_start/delta/end`, `toolcall_start/delta/end` carry contentIndex
and expected payload fields; `toolcall_start` wire adds `id`/`toolName`; every tool-call argument
delta emits `toolcall_delta` even when the delta is empty. Usage updates are cumulative per
provider event.
