# Messages and content

Matrix: MSG-001..MSG-005. Reference: `packages/ai/src/types.ts`,
`packages/coding-agent/src/core/messages.ts`, `packages/ai/src/utils/text.ts`,
`packages/ai/src/utils/transcript.ts`. Fixtures: `basic_json_stream`, `messages_extension_roles`, `messages_system_sections`.

## Content blocks {#content-blocks}

- `TextContent`: `{"type":"text","text":string}` optional opaque `textSignature`.
- `ImageContent`: `{"type":"image","data":<base64>,"mimeType":string}`.
- `ThinkingContent`: `{"type":"thinking","thinking":string}` optional opaque
  `thinkingSignature`, optional `redacted: true`.
- `ToolCall`: `{"type":"toolCall","id":string,"name":string,"arguments":object}` optional
  `thoughtSignature`, `namespace`, and `argumentsError` when arguments text was not a JSON object
  (`arguments` is then `{}`).

## Usage {#usage}

`usage = {input, output, cacheRead, cacheWrite, cacheWrite1h?, reasoning?, totalTokens, cost}` where
`cost = {input, output, cacheRead, cacheWrite, total, totalFromProvider?}`. `reasoning` and
`imageOutput` are subsets of `output`. Costs are USD; rates are per million tokens. Local cost
calculation MUST set `totalFromProvider: false`; 1h cache writes are charged at 2x input rate for
the `cacheWrite1h` subset. Tiers: the tier with highest `inputTokensAbove` strictly less than
`input+cacheRead+cacheWrite` applies to the whole request.

## Messages {#messages}

- System: `{role:"system", content: string | TextContent[], sections?: object, toolsAdded?: Tool[],
  toolsRemoved?: {name}[], timestamp}`. Content is `""` for structured prompts.
- User: `{role:"user", content: string | (TextContent|ImageContent)[], timestamp}`.
- Assistant: `{role:"assistant", content: (Text|Thinking|ToolCall)[], api, provider, model,
  responseModel?, responseId?, providerThinkingLevel?, thinkingLevel?, diagnostics?, usage,
  stopReason, deferred?, errorMessage?, rawStopReason?, endTurn?, timestamp, durationMs?}`.
  `stopReason` is one of `pending, stop, length, toolUse, error, aborted, deferred`; `pending`
  exists only during streaming and MUST NOT be persisted.
- ToolResult: `{role:"toolResult", toolCallId, toolName, content: (Text|Image)[], details?,
  usage?, nestedCalls?, isError, timestamp, durationMs?}`.

## Coding-agent roles {#coding-agent-messages}

- `bashExecution`: `{role, command, output, exitCode, cancelled, truncated, fullOutputPath?,
  fullOutputError?, excludeFromContext?, timestamp}`. Converted to a user text message for model
  context unless excluded, using:
  ``Ran `<command>`\n```` output fence or `(no output)`, plus `\n\n(command cancelled)` or
  `\n\nCommand exited with code N`, plus `\n\n[Output truncated...]` note.
- `custom`: `{role, customType, content, display, details?, timestamp}` -> user message.
- `branchSummary`: summary wrapped in
  `The following is a summary of a branch that this conversation came back from:\n\n<summary>\n...` + `</summary>` (no newline before the closing tag).
- `compactionSummary`: summary wrapped in
  `The conversation history before this point was compacted into the following summary:\n\n<summary>\n...\n</summary>`.

## System messages {#system-messages}

`getSystemMessageText` concatenates non-empty `content` text then non-null `sections` values with
`\n\n`. Replaying all system messages in order: later non-empty `content` is appended; `sections`
patch by name (`null` removes); `toolsRemoved` deletes then `toolsAdded` inserts by name. The
system prompt builder creates ordered sections keyed by name: `preamble` is untagged text; every
other section is wrapped `<name>\n<content>\n</name>`. Default sections in order: preamble, tools,
rules, docs, addendum (if any), project_context (if any), skills (if any), model (if any), cwd,
then custom sections. `cwd` replaces `\` with `/`.

Tool declaration persisted in `toolsAdded`: `{name, description, parameters, constrainedSampling?}`.
On session resume with default tool selection (no plain `--tools` allowlist), the active tool
loadout is restored from all system messages on the branch: `toolsRemoved` deletes names,
`toolsAdded` inserts or replaces by name, preserving order, then `+name`/`-name` CLI modifiers are
applied; restored names not registered as built-ins are ignored. Existing session turns replay
previous system messages through the provider's system-collapse rules (a changed prompt produces
a new full-content system message, while unchanged sections/tools omit redundant declarations).
Fixtures `messages_system_sections`, `messages_extension_roles`. (`MSG-005`)

## Message conversion {#convert-to-llm}

`convertToLlm` maps coding-agent roles as above and drops unknown roles. Provider transforms:
thinking blocks from a different model are dropped; errored/aborted assistant messages are not
replayed; tool call ids are normalized per provider; unresolved tool calls get synthetic error
tool results (`No result provided`) before the next user turn/assistant/end so tool history stays
paired.
