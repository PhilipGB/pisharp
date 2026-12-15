# Session format and management

Matrix: SESS-001..SESS-009, CLI-006. Fixtures: `session_persist_multi`, `session_lifecycle`, `session_open_partial`, `session_open_prefix`, `session_migration`.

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

## CLI session options {#cli} (`SESS-006`)

`--continue`/`-c`, `--resume`/`-r`, `--session <path-or-id>`, `--session-id <id>`,
`--fork <id-or-path>`, `--session-dir <dir>`, `--no-session` and `--name`/`-n` follow the CLI
argument rules in `spec/cli.md#arguments`. Conflicting options fail with exit 1 before running;
`--name` requires a non-empty normalized name and saves the session info entry. Non-interactive
fork confirmation is an error; `--fork` copies source entries up to the target and records
`parentSession` on the new header. Missing `--session` files report the missing path unless the
value names a discoverable id/prefix. Fixtures `session_lifecycle`, `session_cli_conflicts`,
`session_cli_flow`.

## Missing session cwd handling {#missing-cwd} (`SESS-007`)

A persisted session (`sessionFile` present) whose stored `cwd` is non-empty and does not exist on
disk produces a missing-cwd issue `{sessionFile, sessionCwd, fallbackCwd}`; in-memory sessions
without a file, empty stored cwd, and existing cwd paths (files included) produce no issue. The
error text is
`Stored session working directory does not exist: <sessionCwd>\nSession file: <sessionFile>\nCurrent working directory: <fallbackCwd>`
(the `Session file:` line is omitted when the session has no file); the prompt text is
`Session cwd does not exist: <sessionCwd>`. Interactive startup options are, in order:
`Continue in <fallbackCwd> (asks again next time)` -> `continue`,
`Fork into <fallbackCwd> (new session ID, original kept)` -> `fork`,
`Cancel` -> no choice (cancels). Non-interactive startup fails with exit code 1 and the error text
on stderr. Asserting the cwd throws `MissingSessionCwdError` carrying the issue.

Fixture `session_cwd_contracts` covers issue detection for missing/existing/empty/file cwd and
in-memory sessions, assertion success/error, error/prompt formatting and option labels/values.
Session naming (`--name` trims and rejects empty values with
`Error: --name requires a non-empty value`, RPC `set_session_name` trims and rejects empty names
with `Session name cannot be empty`) and migrations are covered by the fixtures listed in
`spec/session.md#lifecycle-migrations` and `session_lifecycle`.

## Stats {#stats}

Session stats count userMessages, assistantMessages, toolCalls, toolResults, totalMessages;
tokens = input/output/cacheRead/cacheWrite/total including assistant usage, tool usage, compaction
and branch-summary usage; cost USD; contextUsage tokens/contextWindow/percent (tokens/percent
null right after compaction until next assistant usage).


## Startup migrations {#lifecycle-migrations}

On startup (after argument parsing, version/export handling, and fork/session-id validation, and
only for normal CLI runs — not for `auth`, `mcp`, or package subcommands), Pi runs one-time
migrations in this order. Migration informational messages go to stdout in interactive mode and to
stderr in print/json/rpc modes (stdout is reserved for protocol output).

1. **Legacy auth migration** (`migrateAuthToAuthJson`): if `<agentDir>/auth.json` does not exist,
   migrate `<agentDir>/oauth.json` entries into `auth.json` as `{type:"oauth", ...cred}` and rename
   the old file to `oauth.json.migrated`; then migrate string values of `settings.json` `apiKeys`
   into `{type:"api_key", key}` in `auth.json` (skipping providers already migrated), remove
   `apiKeys` from `settings.json`, and rewrite it as two-space JSON (no trailing newline). If any
   credentials were migrated, write `auth.json` as two-space JSON with no trailing newline and mode
   0600. When `auth.json` already exists no auth migration runs. Invalid source files are skipped.
2. **Legacy session migration**: `.jsonl` files directly in `<agentDir>` whose first line is a
   `session` header with a `cwd` are moved to
   `<agentDir>/sessions/--<cwd without leading slash; / \ : replaced by ->--/<file>`; an existing
   destination file is left untouched; malformed files are skipped.
3. **Managed tools migration**: files `fd`, `rg`, `fd.exe`, `rg.exe` in `<agentDir>/tools` are moved
   to `<agentDir>/bin` (or deleted when the destination already exists); if anything moved, log
   `Migrated managed binaries tools/ → bin/`.
4. **Keybindings migration**: `<agentDir>/keybindings.json` object entries using legacy names are
   renamed to namespaced ids, the existing namespaced entry wins when both exist, entries are
   reordered to the canonical KEYBINDINGS order with unknown entries (`$schema` etc.) sorted after,
   and the file is rewritten as two-space JSON with trailing newline only when a rename occurred.
5. **Extension directory migration**: `<agentDir>/commands` and `<cwd>/.pi/commands` are renamed to
   `prompts` when `prompts` does not already exist, logging
   `Migrated Global commands/ → prompts/` / `Migrated Project commands/ → prompts/` (or a warning
   on failure). Deprecated `hooks/` and non-binary `tools/` directories are reported as deprecation
   warnings in interactive mode.

Fixtures `migrations_auth_sessions` (auth.json/oauth.json/settings apiKeys and legacy session
migration; migrated API key used for a request and migrated OAuth token printable) and
`migrations_commands_tools_keybindings` (keybindings rewrite, tools → bin migration with existing
target cleanup, global and project commands → prompts with prompt template expansion).
(`SESS-007`, `CFG-009`)
