# Session and agent event stream

Matrix: MSG-004, CLI-006. Fixtures: `basic_json_stream`, `tool_read_then_answer`,
`tool_write_edit_bash`, `session_persist_multi`.

Events are JSON objects with `type`; ordering is normative.

## Agent/turn lifecycle

A run (`prompt`) emits:

1. `{"type":"agent_start"}`
2. `{"type":"turn_start"}`
3. If the system prompt/tools changed (first prompt of a session always does), a system message:
   `message_start`, `message_end` with the system message (sections/tools). The system message is
   persisted as a `message` session entry before the user message.
4. User prompt: `message_start`, `message_end` (content is an array of blocks), persisted.
5. Assistant response: `message_start` with a pending assistant message (`content:[]`,
   `stopReason:"pending"`, zero usage), `message_update` records for content blocks, then
   `message_end` with the authoritative completed message (persisted).
6. If the assistant has tool calls and `stopReason != "length"`: for each call in assistant
   source order:
   `tool_execution_start` -> zero or more `tool_execution_update` -> `tool_execution_end`
   -> `message_start`/`message_end` for the `toolResult` message (persisted).
   For `stopReason == "length"`, every tool call is failed with an error result without execution.
7. `turn_end` `{message: assistant, toolResults: [...]}`.
8. If tool calls (unless all results terminate), steering messages, or follow-ups require another
   model request: `turn_start` and repeat from step 5/4.
9. `agent_end` `{messages: <messages generated in this run>, willRetry: bool}`.
10. `agent_settled` `{aborted: bool}` — no automatic work remains.

A run with error/aborted assistant emits `turn_end` then `agent_end`; retries, if any, emit
`auto_retry_start`/`auto_retry_end` between runs.

## Streaming message updates

`message_update` has `message` (cumulative snapshot, in-process only) and
`assistantMessageEvent`. Provider block events:
`start`, `text_start{contentIndex}`, `text_delta{contentIndex,delta}`,
`text_end{contentIndex,content}`, `thinking_start/delta/end`, `toolcall_start` (wire adds
`id` and `toolName` at content index), `toolcall_delta{contentIndex,delta}` (emitted even when
`delta` is empty for a tool-call delta), `toolcall_end{contentIndex,toolCall}`, `done`, `error`.

JSON/RPC wire transform (`JsonEvent`):
- For `message_update`, emit `{type:"message_update", usage: message.usage,
  assistantMessageEvent: <event without partial>}`. For `toolcall_start` add `id`/`toolName`.
- All other events are emitted as-is (with derived `willRetry` on `agent_end`).

## Tool events

- `tool_execution_start`: `{toolCallId, toolName, args}` (`args` as sent by model).
- `tool_execution_update`: `{toolCallId, toolName, args, partialResult}`; `partialResult` is
  `{content: [...], details?: ...}` exactly as produced by the tool (bash first emits
  `{content:[]}` before spawning, then a final update with text and `{}`/truncation details).
- `tool_execution_end`: `{toolCallId, toolName, result:{content, details?, usage?, structuredContent?},
  isError, durationMs}`. `durationMs` is rounded elapsed monotonic ms and is absent if no tool ran.
- The persisted `toolResult` message includes `content`, `isError`, `details` only when defined,
  `timestamp`, and `durationMs`. Error results from validation/hooks/unknown tool carry
  `details: {}`.

## Queue/state events

- `queue_update`: `{steering: string[], followUp: string[]}` complete current queues; emitted when
  queues change and when a queued user message is delivered.
- `entry_appended` for extension-appended entries; `session_info_changed {name?}`;
  `thinking_level_changed {level}`.

## Compaction/retry events

- `compaction_start {reason: manual|threshold|overflow}`.
- `compaction_end {reason, result?, aborted, willRetry, errorMessage?}` where result is
  `{summary, firstKeptEntryId, tokensBefore, estimatedTokensAfter, usage?, details?}`.
- `auto_retry_start {attempt, maxAttempts, delayMs, errorMessage}`;
  `auto_retry_end {success, attempt, finalError?}`.
- Summarization retry: `summarization_retry_scheduled {attempt,maxAttempts,delayMs,errorMessage}`,
  `summarization_retry_attempt_start {source,reason?}`, `summarization_retry_finished`.
