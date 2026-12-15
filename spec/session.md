# Session format and management

Matrix: SESS-001..SESS-009, CLI-006. Reference:
`packages/coding-agent/src/core/session-manager.ts`, `docs/session-format.md`.
Fixtures: `session_persist_multi`, `session_resume`, `session_migration`.

## Files {#files}

Sessions are JSONL. Default path:
`<agent-dir>/sessions/--<cwd-with-leading-separator-removed-and-[/\\:]→->--/<timestamp>_<id>.jsonl`.
`<timestamp>` is the ISO header timestamp with `:` and `.` replaced by `-`. Default session id is a
UUIDv7. `--session-dir` > `PI_CODING_AGENT_SESSION_DIR` > `sessionDir` setting > default.
A new persistent session file is created lazily on the first `user` or `assistant` message; setup
entries (model_change, thinking_level_change, session_info) remain in memory until then.

## Entries {#entries}

Line 1 is the header `{"type":"session","version":3,"id","timestamp":<ISO>,"cwd",
"parentSession"?}`. All other entries have `type,id,parentId,timestamp`. IDs are 8 lowercase hex
chars (fallback full UUID on collision), timestamps ISO 8601. Entry types:
- `message` `{message}` — persisted agent message. First request persists a system message with
  `sections` and `toolsAdded`; later prompt/tool changes persist patch system messages.
- `model_change` `{provider,modelId}` and `thinking_level_change` `{thinkingLevel}`. A new session
  appends the selected model then thinking level before the first message. Existing sessions
  without a thinking entry gain one.
- `usage` `{kind,provider,model,usage,note?}` — usage not in context, counts in session totals.
- `compaction` `{summary,firstKeptEntryId,tokensBefore,usage?,fromHook?,details?,systemMessage?}`.
- `branch_summary` `{fromId,summary,usage?,fromHook?,details?}`.
- `custom` `{customType,data?}` — extension state, not in model context.
- `custom_message` `{customType,content,display,details?}` — enters context as custom message.
- `context_edit` `{targetId,replacement: null | {content}}` — latest on active branch wins;
  `null` omits target from context; replacement changes only content.
- `label` `{targetId,label?}` and `session_info` `{name?}`.

Tree: entries append with parentId = current leaf; the new entry becomes leaf. Multiple roots are
allowed when `parentId` is null. Malformed lines are skipped. A trailing line without LF is
repaired by appending LF on load.

## Migration {#migration}

v1 (no version) -> v2: assign ids/parentIds in file order; compaction `firstKeptEntryIndex`
becomes `firstKeptEntryId`; version = 2. v2 -> v3: message role `hookMessage` becomes `custom`;
version = 3. Migrated files are rewritten.

## Context {#context}

Build path from leaf to root, reverse. Latest compaction on path selects: compaction entry first,
then non-system entries from `firstKeptEntryId` through before the compaction, then all entries
after. Apply context edits: for each selected target take the latest `context_edit` on selected
entries; omit if null; else replace message content (string replacement for assistant/toolResult
becomes one text block). Entry conversion: `message` -> stored message; `custom_message` ->
custom message with timestamp ms; `branch_summary` non-empty -> branchSummary; `compaction` ->
`systemMessage?` then compactionSummary; other types produce no message. Settings replay:
last `thinking_level_change` and `model_change`/assistant message provider+model; defaults
thinking `off`, model null. An older compaction retained inside the newest kept range contributes
no messages.

## Discovery {#discovery}

`findMostRecentSession` sorts `.jsonl` files by mtime desc and returns first whose header cwd
matches when filtering. `--continue` uses default dir for cwd (filtering by cwd only for custom
sessionDir). `list` returns SessionInfo sorted by modified activity time desc (fallback header
created time). `--session` accepts path, exact id, or prefix; an id from another project triggers a
fork confirmation in interactive mode (non-interactive: error). `--fork` copies source entries
into new session file with new id/cwd/parentSession. `--session-id` opens existing local session
with that id or creates it (warning to stderr if newly created).

## Stats {#stats}

Session stats count userMessages, assistantMessages, toolCalls, toolResults, totalMessages;
tokens = input/output/cacheRead/cacheWrite/total including assistant usage, tool usage, compaction
and branch-summary usage; cost USD; contextUsage tokens/contextWindow/percent (tokens/percent
null right after compaction until next assistant usage).
