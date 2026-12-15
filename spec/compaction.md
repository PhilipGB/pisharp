# Compaction and branch summaries

Matrix: COMP-001..COMP-006. Fixtures: `rpc_compact` (manual split-turn compaction, entry format,
usage and rebuilt context). Automatic threshold/overflow and branch-summary fixtures are pending.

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

## Summarization (`COMP-002`)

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

Pending implementation: threshold compaction between turns/before prompts, overflow recovery with
context-edit omission, ordering with retries and events.

## Branch summarization (`COMP-005`, `COMP-006`)

Pending implementation: navigation branch summaries with cumulative file tracking and extension
hooks (`session_before_compact`, `session_compact`, `session_compact_failed`,
`session_before_tree`, `session_tree`).
