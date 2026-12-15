# Agent loop

Matrix: AGENT-001..AGENT-009. Fixtures: `basic_json_stream`, `provider_multi_tools`,
`rpc_queue_steer`, `rpc_queue_followup`, `rpc_queue_modes`, `rpc_abort_stream`,
`rpc_bash_abort`, `provider_unknown_tool`, `provider_length_tool_calls`,
`provider_retry_success`, `provider_multi_tools`, `session_migration`.
Fixture `agent_hooks_contracts` covers turn hooks and explicit `continue()` entry points together
with `agent_tool_runner_contracts` for tool hooks; see also `spec/extensions.md` for extension
surfaces.

## Prompt lifecycle {#prompt} (`AGENT-001`)

A prompt run emits, in order: `agent_start`, `turn_start`, pending system/user/tool messages via
`message_start`/`message_end` (persisted when finalized), assistant streaming `message_start`/
`message_update`/`message_end`, tool lifecycle events and persisted toolResult messages,
`turn_end {message, toolResults}`, additional turns while tool calls/queues require model
requests, `agent_end {messages, willRetry}`, and finally `agent_settled {aborted}`.
`agent_end.messages` contains messages generated in the current agent run (reset across retry or
overflow-compaction continuation runs). The system prompt/tool loadout is captured as a system
message at the start of a run when absent/changed (sections/toolsAdded/toolsRemoved patch format;
see `spec/messages.md`).

## Tool execution {#tools} (`AGENT-002`)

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

## Queues {#queues} (`AGENT-003`)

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

## Abort {#abort} (`AGENT-004`)

`abort` cancels an in-flight model stream/tool run, waits for idle, and returns after
`agent_settled`. Provider clients stream events live (not buffered until request completion) so
partial streaming updates are observable and cancellation interrupts the stream. On abort the
partial assistant content is finalized with `stopReason:"aborted"`,
`errorMessage:"Request was aborted"`, no raw stop reason/usage updates, and block end event(s) are
emitted; `turn_end` and `agent_end {willRetry:false}` follow, `agent_settled` has `aborted:true`.
`abort_bash` cancels session-level RPC bash and returns cancelled output as described in
`spec/rpc.md`; `abort_retry` cancels retry backoff before the event loop continues. Abort during
tool execution (`rpc_abort_tool`), stream (`rpc_abort_stream`), queued messages
(`rpc_abort_queue`), bash (`rpc_bash_abort`) and retry (`rpc_retry_abort`) use the same run
cancellation token; extension hook callbacks receive that token (`agent_hooks_contracts`,
`ext_tool_hooks`).

## Tool hooks / validation {#tool-hooks} (`AGENT-005`)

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

## Turn hooks / continuation {#hooks} (`AGENT-006`, `AGENT-007`)

Fixture `agent_hooks_contracts` exercises these contracts. All hook callbacks receive the active
run signal (abort token/`AbortSignal`).

### Turn hooks (`AGENT-006`)

Non-system messages are described below; the agent transcript also carries the session's system
prompt message, which is not part of the hook ordering observations in the fixture.

- `prepareRequest({context, model, thinkingLevel}, signal)` runs immediately before every
  conversational provider request, including the first, after pending/prepared messages have been
  emitted and appended to context. It may return `{context?, model?, thinkingLevel?}`. Replacement
  `context.messages` is used for that provider request; replacement `model`/`thinkingLevel` apply
  to that request and persist in loop configuration for later turns (`"off"` disables thinking;
  otherwise the level string is forwarded). A returned model object is accepted as a replacement
  model without catalog lookup. `prepareRequest` does not poll queues: steering queued during it
  is not delivered until the normal post-turn steering poll. Throwing/failed provider requests
  still follow the error path below.
- `finishTurn({message, toolResults, context, newMessages}, signal)` runs after the assistant
  message and all tool-result messages are finalized (`message_end` emitted and persisted) and
  before `turn_end`. `toolResults` lists finalized tool result messages in source order;
  `context.messages` is the context after tool results; `newMessages` are messages generated in
  the current run (including the starting prompt/initial messages). It runs for normal, `error`,
  and `aborted` responses and its return value is `undefined`/null, `{action:"end"}`, or
  `{action:"continue"}`.
  - `undefined` preserves normal scheduling: tool results, queued steering, queued follow-up,
    explicit continuation, or no further request as applicable.
  - `{action:"end"}` emits `turn_end` then `agent_end` immediately and returns from the run
    before polling steering/follow-up, calling `prepareNextTurn`, or starting another request;
    queued messages remain queued.
  - On `error`/`aborted` responses, `finishTurn` is awaited before `turn_end`, then the run hard
    exits (`turn_end`, `agent_end`) regardless of a `"continue"` decision; steering/follow-up
    polling does not run and queues are preserved. Tool execution is skipped for error/aborted
    responses.
  - On a normal response, `{action:"continue"}` marks an explicit continuation. If a natural next
    request already exists (unfinished tool calls / non-terminating results, steering, or
    follow-up messages), that request satisfies the decision and no extra request is made.
    Otherwise the loop makes exactly one context-only request (same messages plus the assistant
    response), calling `prepareNextTurn` and `finishTurn` for it as usual; an unconditional
    `"continue"` can therefore loop.
- `prepareNextTurn(context, signal)` / legacy signal-only `prepareNextTurn(signal)` runs at the
  start of every inner-loop turn after the first (triggered by tool results, steering, follow-up,
  explicit continuation, or compaction-driven continuation), before `turn_start` and before the
  next request. The context-aware form receives the last completed turn snapshot
  (`message`, `toolResults`, `context`, `newMessages`) and may return `{context?, messages?,
  model?, thinkingLevel?}`. Legacy signal-only form receives only the signal and may return the
  same update. Returned `messages` are emitted via `message_start`/`message_end` (and persisted)
  after `turn_start` and before `prepareRequest`; returned `context.messages` replaces the
  context for subsequent emission/requests; `model`/`thinkingLevel` update loop configuration.
  After `prepareNextTurn`, if no queued messages are pending the loop polls steering again, so
  steering queued during `prepareNextTurn` is delivered before the next request. If queued
  messages were already pending, no extra steering poll occurs. `prepareNextTurn` is not called
  when `finishTurn` ends the run.

Fixture cases: `finish_after_tools` (tool result ordering before finishTurn/turn_end),
`finish_error`/`finish_aborted` (hook before hard exit), `finish_end` (queues preserved,
prepareNextTurn skipped), `finish_continue_context_only` (one extra request),
`finish_continue_tools` (natural tool request satisfies continue),
`finish_continue_steering`/`finish_continue_followup` (natural queue request satisfies continue),
`prepare_request_replace` (context/model/thinking replacement),
`prepare_request_no_steering_poll` (late steering waits for next poll),
`prepare_next_turn_replace` (context and prepared messages),
`prepare_next_turn_steering` (steering queued during prepareNextTurn) and
`prepare_next_turn_signal_legacy` (signal-only hook). (`AGENT-006`)

### Explicit continuation {#continue} (`AGENT-007`)

`continue()` (C# `ContinueAsync()`) resumes the current transcript:

- Calling while streaming rejects with
  `Agent is already processing. Wait for completion before continuing.` without affecting the
  active run; aborting the active run settles it and leaves streaming false.
- An empty transcript or a transcript containing only system messages rejects with
  `No messages to continue from` before draining either queue.
- When the last message role is `assistant`: drain the steering queue according to
  `steeringMode` (one message for `one-at-a-time`, all for `all`). If non-empty, run those
  messages as the starting messages of a prompt-style run with the startup steering poll
  skipped, so remaining steering stays queued until after the first response. Otherwise drain the
  follow-up queue according to `followUpMode` and run that batch as starting messages with normal
  startup polling. If both queues are empty, reject with
  `Cannot continue from message role: assistant`. Starting messages are emitted and persisted as
  user messages (`agent_start`, `turn_start`, then message events) before the first request; the
  provider sees the existing transcript plus those messages.
- When the last message role is `user` or `toolResult`: emit `agent_start`/`turn_start` with no
  new starting message and run the shared loop from the existing transcript. Queued steering is
  drained at startup according to `steeringMode` and emitted before the first request; queued
  follow-up messages are deferred until the response naturally stops, then delivered as a new
  turn (with `turn_start` and message events) and a second request. The provider sees the existing
  transcript in the first request.
- Continue runs use the normal turn hooks, event ordering, error/aborted hard-exit queue
  preservation, and finish with the same event stream serialization (`agent_end` messages contain
  only messages generated during the continuation run when applicable; C# mirrors run message
  accumulation).

Fixture cases: `continue_empty` and `continue_system_only` (validation, queues untouched),
`continue_assistant_followup`, `continue_assistant_steering_one`,
`continue_assistant_steering_all`, `continue_user_tail_followup_deferred`,
`continue_tool_result_tail_followup_deferred` (deferred follow-up and first-request context),
`continue_while_streaming` (streaming rejection), and `finish_error_queues` (queues preserved on
error even when finishTurn requests continuation). (`AGENT-007`)

## Automatic retries (`AGENT-008`)

See `spec/retries.md`.

## Streaming updates {#streaming} (`AGENT-009`)

Provider events are converted to `message_update` with cumulative partial message in-process;
JSON/RPC wire transforms strip `partial` and expose only `usage` + `assistantMessageEvent`.
`text_start/delta/end`, `thinking_start/delta/end`, `toolcall_start/delta/end` carry contentIndex
and expected payload fields; `toolcall_start` wire adds `id`/`toolName`; every tool-call argument
delta emits `toolcall_delta` even when the delta is empty. Usage updates are cumulative per
provider event.
