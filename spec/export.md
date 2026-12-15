# Session export

Matrix: CLI-008, SESS-009, CLI-010 (`export_html`). Fixtures: `cli_export_html`,
`rpc_export_html`. JSONL branch export utility remains pending.

## HTML export generation

Pi exports the standalone viewer HTML from the bundled `template.html`, `template.css`,
`template.js` and vendored `marked.min.js`, `marked-cjk-friendly.min.js`, `highlight.min.js`.
The template assets are embedded in PiSharp Core (copied from the pinned MIT reference). Placeholders
are replaced literally (no regex replacement expansion):
`{{THEME_VARS}}`, `{{BODY_BG}}`, `{{CONTAINER_BG}}`, `{{INFO_BG}}` in CSS, then
`{{CSS}}`, `{{JS}}`, `{{SESSION_DATA}}`, `{{MARKED_JS}}`, `{{MARKED_CJK_FRIENDLY_JS}}`,
`{{HIGHLIGHT_JS}}` in HTML.

Session data JSON is compact `JSON.stringify` with key order:
`header`, `entries`, `leafId`, then optional `systemPrompt` and `tools` (present for RPC/Live
session export; omitted for CLI `--export` file export). `entries` includes all session entries
(headers excluded) in file order; `leafId` is the current leaf or null. The JSON is UTF-8 base64
encoded and inserted in `<script id="session-data" type="application/json">`. This provides
safety escaping for arbitrary content (HTML/script characters in messages remain inside the
base64 JSON payload). Conformance normalization decodes this payload and replaces isolated temp
paths before comparing (the embedded cwd is environment-dependent); all other bytes are compared
exactly.

Default theme: CLI export runs before theme initialization, so the resolved theme is the `system`
theme with no terminal colors reported — ANSI palette index colors for family tokens
(`accent` etc. indices 5/4/2/1/3/13), neutral foreground `#e5e5e7`, background `#000000`,
dimmed neutral tokens mixed toward background (`#727273`), and export backgrounds derived from
`userMessageBg` (`#000000`): page/card `rgb(0, 0, 0)`, info `rgb(20, 15, 0)`. CSS custom
property order and placeholders match the reference output byte-for-byte.

## CLI `--export <file> [output]` (`CLI-008`)

- `--export` appears before initial-message processing; remaining positionals: first non-flag
  message is output path (if any); otherwise output defaults to
  `pi-session-<input basename without .jsonl>.html` in cwd.
- Input path is resolved against cwd; missing file error `Error: File not found: <abs>` exit 1.
- Existing session is opened (loading/migration rules as session open), exported HTML written
  (UTF-8, no BOM), stdout `Exported to: <outputPath>` (path as normalized without resolving against
  cwd), exit 0. Export failures print `Error: <message>` and exit 1.

## RPC `export_html` (`CLI-010`)

`export_html {outputPath?}` requires a persisted session that exists on disk; errors
`Cannot export in-memory session to HTML` (no session file) or
`Nothing to export yet - start a conversation first` (file not yet created). Output default is
`pi-session-<session file basename>.html`; explicit `outputPath` is normalized (tilde expanded)
without resolving against cwd. Live export `sessionData` includes `systemPrompt` (reference
AgentSession state system prompt, empty string for loaded sessions) and `tools` entries
`{name, description, parameters}` in active tool order. Response data `{path}` matches written
path. Fixture `rpc_export_html` covers explicit output paths and exact HTML bytes (modulo base64
embedded temp cwd normalization).

## JSONL export (`SESS-009`)

`serializeSessionBranch(sessionManager, createTrailingEntries?)` writes the current branch as
newline-delimited compact JSON ending with a trailing newline:
1. A fresh session header `{type:"session", version:3, id:<session id>, timestamp:<now ISO>,
   cwd:<session cwd>}` (key order preserved as listed).
2. Each entry on the current branch from root to leaf in tree order, with `parentId` rewritten to
   the previous serialized entry's id (`null` for the first); entry contents are otherwise copied
   (including labels, custom entries, branch summaries, compaction and context edits).
3. Optional trailing entries produced by `createTrailingEntries(parentId, timestamp)`, where
   `parentId` is the last branch entry id (or `null`).
`exportSessionToJsonl(sessionManager, outputPath?, createTrailingEntries?)` resolves `outputPath`
against the current working directory (default `session-<ISO timestamp with : and . replaced by
->.jsonl`), creates parent directories, writes UTF-8 bytes and returns the resolved absolute path.
Fixture `session_export_jsonl_branch` exports a branched session with labels/custom entries and a
`pi.share` trailing custom entry to a nested output path, comparing the resolved relative path,
newline termination and every serialized record (`SESS-009`).
