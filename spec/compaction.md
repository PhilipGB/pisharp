# Compaction and branch summaries

Matrix: COMP-001..COMP-006. Fixtures: `rpc_compact`, `compaction_iterative`, `compaction_threshold`,
`compaction_pre_prompt`, `compaction_overflow` (manual/iterative split-turn compaction, entry
format, usage, rebuilt context, automatic threshold/overflow). Branch-summary fixtures are pending.

## Settings

Defaults from `settings.json` `compaction`: `enabled=true`, `reserveTokens=16384`,
`keepRecentTokens=20000`. `shouldCompact(tokens, window, settings)` is true only when enabled and
`tokens > window - reserveTokens` (`COMP-001`).

## Token estimation {#cut-points}

`estimateTokens(message)` uses `ceil(chars/4)`:
- system: content text/image chars + sum of section string lengths + `JSON.stringify(toolsAdded).length`;
- user/custom/toolResult: text chars plus 4800 chars per image block;
- assistant: text length + thinking length + `name.length + JSON.stringify(arguments).length` per toolCall;
- bashExecution: 0 when `excludeFromContext`, else `ceil((command.length + output.length)/4)`;
- branchSummary/compactionSummary: `ceil(summary.length/4)`.

`estimateContextTokens(messages)` finds the last assistant with a non-error/non-aborted
`stopReason` and usage total > 0 (`totalTokens || input+output+cacheRead+cacheWrite`), takes that
usage total plus estimated tokens of trailing messages; if none, sums estimates for all messages.
`estimateProjectedContextTokens(projection, branchEntries)` uses that estimate only when the
assistant entry that provided it appears after the latest `context_edit` or `compaction` on the
branch; otherwise it estimates the current system message plus all non-system projected messages.

## Cut point selection (`COMP-001`)

`prepareCompaction(branchEntries, settings)` returns undefined if the last branch entry is a
`compaction` ("Already compacted") or if there are no messages to summarize ("Nothing to compact
(session too small)").

The canonical projection is built over the branch (latest compaction contributes its
`systemMessage` and summary; retained entries begin at `firstKeptEntryId`; context edits omit or
replace targets). Walking backwards from the newest projected entry in the range after the
previous compaction, accumulate token estimates ignoring zero-token entries until reaching
`keepRecentTokens`. The cut is the nearest valid cut point at or after that entry (user,
assistant, bashExecution, custom, branch/compaction summary; never toolResult). A closed recovery
suffix containing an omitted assistant attempt advances the cut by one entry; metadata-only
entries before the cut are included. If the cut entry is not a turn-start entry, it is a split
turn: `turnStartIndex` is the nearest preceding turn-start entry.

`firstKeptEntryId` is the source entry id at the cut. Messages summarized are projected entries
from the start of the retained range through `turnStartIndex` (split turn) or the cut; turn prefix
messages are the entries from `turnStartIndex` to the cut. System messages are excluded.
File operations from assistant read/write/edit tool calls, tool-result `nestedCalls`, and the
previous pi-generated compaction details (`fromHook` false) are tracked; read files not modified
are sorted into `readFiles`, written/edited into `modifiedFiles`.

## Summarization {#summary} (`COMP-002`)

Summarization uses a standalone request with system prompt
`SUMMARIZATION_SYSTEM_PROMPT` (reference `compaction/utils.ts`), `cacheRetention:"none"`, fresh
session routing id, model reasoning level when supported and not `off`.

- Initial prompt wraps `serializeConversation(convertToLlm(messages))` in
  `<conversation>\n...\n</conversation>\n\n` followed by `SUMMARIZATION_PROMPT`.
- With a previous summary, append `<previous-summary>\n...\n</previous-summary>\n\n` and use the
  update instructions prompt.
- Custom instructions append `\n\nAdditional focus: <instructions>`.
- Split-turn turn prefix prompt is `# Conversation\n<serialized>\n\n# Instructions\n<TURN_PREFIX_SUMMARIZATION_PROMPT>`.
- Serialized messages: `[User]: ...`, `[Assistant]: ...`, `[Assistant tool calls]: name(k=json, ...)`
  joined with `; `, `[Tool result]: ...` truncated to 2000 chars with
  `\n\n[... N more characters truncated]`; parts joined by blank lines; thinking omitted.
- A summarization error response fails with `Summarization failed: <errorMessage or Unknown error>`;
  `stopReason == "length"` fails with `Summarization failed: generation hit the token cap and the
  summary is incomplete`; tool calls fail with `Summarization attempted to call a tool`
  (turn prefix labels use `Turn prefix summarization`).
- Split turn merges summary as `<historyText>\n\n---\n\n**Turn Context (split turn):**\n\n<turnPrefixText>`
  where `historyText = previousSummary ?? "No prior history."` if no history messages are
  summarized. Usage is the provider usage of the summary call(s), combined field-wise for split
  turns (cost `totalFromProvider` true only if both sides are true).
- Append file lists: `\n\n<read-files>\n...\n</read-files>` and
  `\n\n<modified-files>\n...\n</modified-files>` when non-empty.
- Fixture `compaction_iterative`: previous pi-generated compaction details carry forward file
  operations, previous summary selects update instructions, split-turn runs both summary calls
  and combined usage/file lists. (`COMP-002`)

## Manual compaction (`COMP-003`)

`compact(customInstructions)` aborts any active run first, emits `compaction_start {reason:"manual"}`,
prepares, summarizes, appends a `compaction` entry with:

```
{ type:"compaction", id, parentId, timestamp, summary, firstKeptEntryId, tokensBefore,
  details:{readFiles,modifiedFiles}, usage, fromHook:false,
  systemMessage:{...current system message, timestamp:<entry timestamp ms>} }
```

Then rebuilds the context, computes `estimatedTokensAfter = sum estimateTokens(projected messages)`,
emits `compaction_end {reason:"manual", result:{summary,firstKeptEntryId,tokensBefore,
estimatedTokensAfter,usage,details}, aborted:false, willRetry:false}` and returns the same result
for the RPC `compact` response. Failures emit `compaction_end` with no `result`,
`errorMessage:"Compaction failed: <message>"` (omitted when aborted) and rethrow; RPC returns
`success:false, error:<message>`. A second consecutive compact yields `Already compacted`.

`get_session_stats.contextUsage` is omitted without a model/context window; after compaction, if
no projected assistant with valid usage exists after the latest compaction entry, `tokens` and
`percent` are `null`. Compaction `usage` contributes to session token/cost totals.

## Auto-compaction and recovery (`COMP-004`)

Auto-compaction is checked (a) before a prompt against the last assistant on the branch/persisted
transcript with `skipAbortedCheck=false`, and (b) after each run once the final assistant message
is persisted and `agent_end` is emitted, before `agent_settled`. Events for post-run auto-compaction
therefore follow `agent_end`: `compaction_start`, optional summary request, `compaction_end`, then
`agent_settled`; pre-prompt compaction events precede `agent_start`. Fixtures:
`compaction_threshold`, `compaction_pre_prompt`, `compaction_overflow`.

Checks are skipped when compaction is disabled. A message older than or equal to the latest
compaction entry timestamp, or produced by another model, skips overflow checks. Overflow is
detected from provider error text patterns (reference `ai/src/utils/overflow.ts`, excluding
throttling/rate-limit patterns), silent `stop` overflow when
`input + cacheRead > contextWindow`, and length-stop overflow when `output == 0` and
`input + cacheRead >= 0.99 * contextWindow`. Recoverable length is `stopReason=="length"` with
`model.maxTokens > 0` and `usage.output < model.maxTokens`.

Overflow (`reason:"overflow"`):
- A successful `stop` response that overflowed compacts without retrying.
- An error/length response sets `_overflowRecoveryAttempted`, appends a `context_edit` with
  `replacement:null` targeting the failed assistant entry and emits `entry_appended`, then runs
  overflow compaction with `willRetry:true`. A second overflow emits `compaction_end` with
  `willRetry:false` and the message `Context overflow recovery failed after one compact-and-retry
  attempt. Try reducing context or switching to a larger-context model.` (or the truncated-response
  equivalent).
- Successful recovery emits `compaction_end {reason:"overflow", result, aborted:false,
  willRetry:false}` and continues the run: new `agent_start`, `turn_start`, request built from the
  rebuilt projection (compaction system message + summary), assistant response, `turn_end`,
  `agent_end` whose `messages` contains only messages generated by the continuation run.

Threshold (`reason:"threshold"`): context tokens are direct assistant usage when there are no
context edits and usage is non-zero; otherwise the projected estimate, with the stale pre-compaction
usage check. If `contextTokens > contextWindow - reserveTokens` auto compaction runs; on success it
returns whether queued messages exist (causing a continuation run when true). Auto-compaction
failures emit `compaction_end` with `errorMessage` `Auto-compaction failed: <message>` or
`Context overflow recovery failed: <message>` and do not throw.

## Branch summarization {#branch-summary} (`COMP-005`, `COMP-006`)

Tree navigation targets resolve as follows: a selected user `message` or `custom_message` moves the
leaf to its parent and returns the message text for the editor (string content as-is, arrays joining
text blocks with newlines); any other entry becomes the leaf with no editor text. Navigating from
`oldLeafId` to `newLeafId` (null = root) collects entries on the old path strictly below the deepest
common ancestor with the new path, in chronological order. Finding the common ancestor walks the
new path from leaf to root; null old leaf yields no entries and no common ancestor. The navigation
no-op only when the selected entry is the leaf and remains the leaf; a user/custom message at the
leaf still moves to its parent. Errors: streaming
`Wait for the current response to finish before navigating the session tree.`, compacting
`Wait for the current compaction or tree navigation to finish before navigating the session tree.`,
unknown entry `Entry <id> not found`, and summarizing without a model
`No model available for summarization`.

`prepareBranchEntries(entries, tokenBudget = 0)` first accumulates file operations from all
`branch_summary` entries with `fromHook !== true` and `details.readFiles` / `details.modifiedFiles`
(modified files go into the edited set), even outside the token budget. Context edits apply the
latest edit per target (`replacement: null` removes the message; replacement content replaces
message content, converting string replacement to one text block for assistant/toolResult only).
Walking newest to oldest: `message` entries with role toolResult are skipped; other messages keep
their content (edited when targeted); `custom_message` becomes a custom message
(`role:"custom"`, `customType`, `content`, `display`, `details`, timestamp ms); `branch_summary`
becomes a branchSummary message (`summary`, `fromId`, timestamp ms); `compaction` becomes a
compactionSummary message (`summary`, `tokensBefore`, timestamp ms, without `systemMessage`);
metadata entries (`thinking_level_change`, `model_change`, `custom`, `label`, `session_info`,
`context_edit`) produce no message. Assistant tool calls read/write/edit update file operations
(including nested calls recorded on toolResult messages when those messages are supplied to the
extractor). Token budget walks newest to oldest; when adding a message would exceed the budget, a
compaction/branch_summary entry is still included if current total tokens are under 90% of the
budget, then scanning stops. Tokens use the shared estimateTokens rule.

`generateBranchSummary(entries, options)` computes the token budget as
`(model.contextWindow || 128000) - reserveTokens` (default reserveTokens 16384), prepares the
branch, and returns `{summary:"No content to summarize"}` without making a request when no messages
remain. Otherwise it serializes `convertToLlm(messages)` with the shared conversation serializer
and prompts with system `SUMMARIZATION_SYSTEM_PROMPT` and one user text message
`<conversation>\n<conversationText>\n</conversation>\n\n<instructions>`. Instructions are the
branch summary prompt, with `\n\nAdditional focus: <customInstructions>` appended unless
`replaceInstructions` is true, in which case custom instructions replace the prompt entirely.
The branch summary prompt is:
`Create a structured summary of this conversation branch for context when returning later.` with
sections Goal, Constraints & Preferences, Progress (Done/In Progress/Blocked), Key Decisions, Next
Steps, ending `Keep each section concise. Preserve exact file paths, function names, and error messages.`
The request uses `cacheRetention:"none"`, a fresh UUIDv7 session id, caller API key/headers/env, and
`reasoning` only when the model is reasoning-capable and the thinking level is present and not
`off`. A successful response prepends:
`The user explored a different conversation branch before returning here.\nSummary of that exploration:\n\n`
to `contentText(response.content)`, appends file-list XML tags for non-modified read files and
modified files (computed from cumulative file operations), and returns `usage`, `readFiles`,
`modifiedFiles`. Stop reasons: `aborted` returns `{aborted:true}`; `error` returns
`{error:"Branch summarization failed: <errorMessage or Unknown error>"}`; `length` returns
`{error:"Branch summarization failed: generation hit the token cap and the summary is incomplete"}`;
a response containing a toolCall returns `{error:"Branch summarization attempted to call a tool"}`.
Retries use the configured prompter policy and emit `summarization_retry_scheduled`,
`summarization_retry_attempt_start {source:"branchSummary"}`, and
`summarization_retry_finished`.

On success navigation attaches a `branch_summary` entry at the target position with
`parentId: newLeafId`, `fromId: oldLeafId ?? "root"`, summary, details `{readFiles, modifiedFiles}`,
usage, and `fromHook:false`; `branchWithSummary(null, ...)` attaches at root. Without a summary,
navigation to root resets the leaf, otherwise selects the target leaf. A non-empty label is appended
to the summary entry when summarizing, otherwise to the selected target entry. Navigation refreshes
the finalized context from the canonical session projection. Extension hook events
(`session_before_compact`, `session_compact`, `session_compact_failed`, `session_before_tree`,
`session_tree`) are tracked by `COMP-006`.

Probe fixture `branch_summarization_contracts` covers ancestor collection (diverge, ancestor, root,
same leaf, unknown ids), entry conversion/context edits/cumulative file tracking and budget rules,
navigation target resolution, prompt/option propagation, custom/replace instructions, tool call and
error/length/abort results, empty branches, budget exclusion and compaction summaries.
