# Built-in tools

Matrix: TOOL-001..TOOL-012, PLAT-005..PLAT-007. Fixtures: `tool_read_then_answer`,
`tool_write_edit_bash`, `tool_read_ranges`, `tool_edit_errors`, `tool_bash_cases`,
`tool_bash_edges`, `tool_grep_edges`, `tool_grep_ls`, `tool_find`, `tool_find_edges`.

Common rules:
- Argument validation coerces JSON loosely (`"10"` -> 10, single value -> array, null optional
  dropped) then JSON-Schema validates. Failure throws:
  `Validation failed for tool "<name>":\n  - <dotted path>: <message>\n\nReceived arguments:\n<indented JSON>`.
  Messages include `missing`, `unknown field`, `expected <type>, got <type>`. (`TOOL-009`)
- Tool descriptions, parameter schemas, prompt snippets and guidelines are exact fixture-locked
  strings (`tool_validation`, `basic_json_stream`, and the tool fixtures). The tools read, bash,
  edit, write also carry `constrainedSampling: {type:"json_schema", strict:"prefer"}`.
- Result shape `{content: (Text|Image)[], details?, isError?}`. Thrown errors become error results
  with a text block of the message and `details: {}`.

## Tool definitions {#definitions} (`TOOL-009`)

Each tool definition carries a stable `name`, `label`, model-facing `description`, parameter
JSON Schema, optional `promptSnippet` and `promptGuidelines`, exposure metadata, and constrained
sampling declaration where supported. Schema descriptions and prompt snippets are exact strings
verified by fixtures; tool results use `{content, details?, isError?}` with text/image blocks.

## Path candidates {#paths}

Tools that open existing paths try candidate spellings in order: the path as written; `(AM|PM)`
with preceding space replaced by U+202F; NFD normalization; ASCII apostrophe replaced by U+2019;
and each of NFD/apostrophe variants; then all of the above after replacing Unicode spaces with
ASCII space. Candidate paths are resolved against cwd with `~` expanded; `file://` URLs are decoded
and varied. Only the given spelling is varied, never cwd/home. Deduplicate by absolute path. First
existing candidate wins; errors name the spelling tried (as written if missing). `file://` URLs
decode percent escapes and reject non-empty hosts other than `localhost` on Linux with
`File URL host must be "localhost" or empty on linux` (other malformed URLs report the lookup
failure). Fixtures `tool_read_edges`, `tool_path_edges`. (`TOOL-012`)

## truncate utilities {#truncation}

Defaults: max 2000 lines, max 50 KiB UTF-8. Line count splits on `\n`, dropping one trailing empty
line when content ends with `\n`. `formatSize`: `<1024` -> `NB`; `<1MiB` -> `X.YKB`; else `X.YMB`
(one decimal, invariant culture). Heads with no line cap use JS `Number.MAX_SAFE_INTEGER` (9007199254740991) in `details.truncation.maxLines`. Fixtures `tool_truncate_edges`, `tool_grep_edges`. `truncateHead` keeps complete leading lines; if the first line
alone exceeds bytes -> empty content, `firstLineExceedsLimit=true`, `truncatedBy:"bytes"`.
`truncateTail` keeps trailing lines and may take the end of an overlong last line at UTF-8
character boundary (`lastLinePartial=true`). `truncateLine` cuts to 500 UTF-16 code units without
splitting surrogate pairs and appends `... [truncated]`. (`TOOL-011`)

## read {#read}

Parameters: `path` (required string), `offset?` (number, 1-indexed), `limit?` (number). Text output
selects lines `[max(0,offset-1), end)` with JavaScript slice semantics for negative/fractional
limit, joins with `\n`, then head-truncates. If start line >= total lines:
`Offset <offset> is beyond end of file (<n> lines total)`. If first selected line alone exceeds
50KB: `[Line <n> is <size>, exceeds 50KB limit. Use bash: sed -n '<n>p' <spelling> | head -c 51200]`.
If truncated: append
`\n\n[Showing lines <start>-<end> of <total>. Use offset=<next> to continue.]` (or with
`(50KB limit)` when byte-truncated), details `{truncation}`. If user limit stopped early:
`\n\n[<remaining> more lines in file. Use offset=<next> to continue.]`. Images by extension/magic
(jpg/jpeg, png, gif, webp, bmp) return `Read image file [<mime>]` plus image block, structured
content `{type:"image",data,mimeType,note}`. Structured content for text is the text string.
(`TOOL-001`)

## bash {#bash}

Parameters: `command` required, `timeout?` seconds (finite >0, <= 2147483647ms; otherwise
`Invalid timeout: ...`). Tool runs `<shell> -c <command>` (Unix: `/bin/bash`, then bash on PATH,
then `sh`; Windows resolution per `platform.md`) in cwd; missing cwd:
`Working directory does not exist: <cwd>\nCannot execute bash commands.`. Environment starts from
process env with `<agent-dir>/bin` prepended to PATH, stale PI_* session vars removed, then set
`PI_SESSION_ID`, `PI_SESSION_FILE` (if persistent), `PI_PROVIDER`, `PI_MODEL`,
`PI_REASONING_LEVEL`. (`PLAT-005`, `PLAT-007`)

Output combines stdout/stderr chunks; retains tail up to 2000 lines / 50KB. Updates: if
onUpdate exists, first emits `{content:[]}`; throttled updates at most every 100ms; final update
before finishing with content text and `details:{}` (or truncation info). Truncated output is saved
to `<tmp>/pi-bash-<16 hex>.log` (mode 0600) and content gets footer
`[Showing lines <start>-<end> of <total>. Full output: <path>]` (or `(50KB limit)` / last-line
partial form / `Could not save the full output: <err>`). Non-zero exit returns `isError:true` with
text `(no output)` or output + `\n\nCommand exited with code <n>`; structuredContent
`{output: full output up to 1MiB head/tail with omission marker, truncated, full_output_path?,
full_output_error?, exit_code, wall_time_seconds}`. Timeout kills process tree and throws
`<output>\n\nCommand timed out after <seconds> seconds`; abort throws
`<output>\n\nCommand aborted`. (`TOOL-002`)

## powershell {#powershell}

Only available on native Windows (`The powershell tool is only available on Windows.` otherwise).
Discovery prefers `where pwsh.exe`, then `<ProgramFiles>\PowerShell\7\pwsh.exe`, then
`where powershell.exe`, then `<SystemRoot>\System32\WindowsPowerShell\v1.0\powershell.exe`, and
fails with
`No PowerShell executable found. Install PowerShell or add powershell.exe/pwsh.exe to PATH.`
when none exists. Args are `-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command`. The
command passed after `-Command` always starts with
`try { [Console]::OutputEncoding=[System.Text.Encoding]::UTF8 } catch {}\n`. When the resolved
shell basename is `powershell.exe` (case-insensitive) and the command does not end in a backtick,
the following exit-code suffix is appended:
`\n;\nif ($?) { exit 0 }\nif (($LASTEXITCODE -eq 0) -and ("$($Error[0].FullyQualifiedErrorId)" -like "NativeCommandError*")) { exit 0 }\nexit 1`
(pwsh and commands ending in a backtick omit the suffix). `POWERSHELL_TELEMETRY_OPTOUT` defaults
to `1` unless the caller/environment already supplies a value. The tool declaration name is
`powershell`, label/tool name `powershell`, description
`Execute a PowerShell command in the current working directory. Returns stdout and stderr. Output is truncated to last {lines} lines or {KB}KB (whichever is hit first). If truncated, full output is saved to a temp file. Optionally provide a timeout in seconds.`,
prompt snippet `Execute PowerShell commands`, guideline
`You can inspect PI_* environment variables for current model and session details.`, schema
`{command: string, timeout?: number}` with `required:["command"]`, strict JSON-schema constrained
sampling `prefer`, and shared shell output/truncation/exit/timeout/abort errors. Fixtures
`powershell_tool_contracts` (`TOOL-003`, `PLAT-006`) and `platform_utils_contracts`.

## Session environment {#session-environment}

Bash starts from the process environment with `<agent-dir>/bin` prepended to PATH. Stale
`PI_SESSION_ID`, `PI_SESSION_FILE`, `PI_PROVIDER`, `PI_MODEL` and `PI_REASONING_LEVEL` values are
always removed before setting the active session's values: `PI_SESSION_ID` and (when the session is
persisted) `PI_SESSION_FILE` from the session manager, `PI_PROVIDER`/`PI_MODEL` from the active
model, and `PI_REASONING_LEVEL` from the current thinking level. Fixture `tool_bash_cases`.

## File mutation queue {#mutation-queue}

`write` and `edit` serialize mutations to the same file (and edits queue all path-candidate
spellings) in tool-call request order using path comparison keys; operations on different files
run in parallel. Parallel tool calls in one assistant turn are started in source order so queue
registration follows request order. Fixture `tool_mutation_queue` (parallel write, write, edit on
one file yields final `three`).

## edit {#edit}

Parameters `path`, `edits` array of `{oldText,newText}`. `prepareArguments` accepts `edits` as a
JSON string, a single edit object, or legacy top-level `oldText`/`newText`. Empty edits:
`Edit tool input is invalid. edits must contain at least one replacement.`. File lookup uses path
candidates and requires read+write access; failure:
`Could not edit file: <shown>. Error code: ENOENT.`. Strip BOM, normalize CRLF/CR to LF; match all
edits against original content, exact first then fuzzy-normalized (NFKC, trimEnd per line, smart
quotes -> ASCII, dashes -> `-`, special spaces -> space). Empty oldText, not found, duplicate
count >1, overlapping ranges, and no-op each have exact messages locked by `tool_edit_errors` and `tool_edit_extra`.
On fuzzy match, widen replacements to touched lines and keep untouched original lines/line endings.
BOM and untouched CRLF are preserved. Details `{diff, patch, firstChangedLine?}` where diff lines
are `+<newLine> text` / `-<oldLine> text` / ` <oldLine> text` with 4 context lines and ` ...`
markers, and patch is jsdiff-style `--- <path>\n+++ <path>\n@@ ... @@` without an `===` banner.
Success text: `Successfully replaced <n> block(s) in <shown>.`. (`TOOL-004`)

## write {#write}

Parameters `path`, `content`. Resolves path, creates parent directories recursively, writes UTF-8.
Success text `Successfully wrote to <path>`. Concurrent mutations to the same file are serialized
in request order. (`TOOL-005`, `TOOL-010`)

## grep {#grep}

Parameters `pattern` required; `path?`, `glob?`, `ignoreCase?`, `literal?`, `context?`, `limit?`
(default 100). Runs `rg --no-config --json --line-number --color=never --hidden` with
`--ignore-case`, `--fixed-strings`, `--glob` (drop leading `./` after optional `!`), `--context`,
`-- <pattern> <path-or-.>` in searchPath for directories. Missing path: `Path not found: <abs>`.
Parses JSON match/context events: path relative to search dir (posix) or basename for file
search; match lines `path:line: text`, context `path-line- text`; line text strips only trailing
line terminator and is truncated at 500 chars + `... [truncated]`. Stops saving past 50KB but
counts all; limit counts matches, allows trailing context, sets limit notice only when another
match exists. Notices appended `\n\n[...]`: `<limit> matches limit reached. Use limit=<2n> for
more, or refine pattern`; `50KB limit reached`; `Some lines truncated to 500 chars. Use read tool
to see full lines`. No matches: `No matches found`. Process-tree kill on abort. Fixtures `tool_grep_ls`,
`tool_search_edges`, `tool_grep_edges`. (`TOOL-006`)

## find {#find}

Parameters `pattern` required, `path?`, `limit?` (default 1000). Resolves search path (missing:
`Path not found: <abs>`). Uses fd (`fd` or `fdfind`) with `--color=never --hidden`, `--no-require-git`
outside a git repo, `--glob --max-results <limit+1>`, `--full-path` for patterns containing `/`,
smart case (all-lowercase => ignore case), relative path patterns anchored under search root with
glob-escaped root. Results relativized posix; empty output `No files found matching pattern`;
notices `[<limit> results limit reached. Use limit=<2n> for more, or refine pattern]` and/or
`[50KB limit reached]`; abort kills fd. Fixtures `tool_find`, `tool_search_edges`,
`tool_find_edges`. (`TOOL-007`)

## ls {#ls}

Parameters `path?`, `limit?` (default 500). Missing path `Path not found: <abs>`; non-directory
`Not a directory: <abs>`. Entries sorted case-insensitively by name, directories suffixed `/`,
includes dotfiles, stat failures skipped. Empty `(empty directory)`. Notices
`[<limit> entries limit reached. Use limit=<2n> for more]` and/or `[50KB limit reached]`.
(`TOOL-008`)

## Verified edge behaviour (additional fixtures)

Fixtures: `tool_read_edges`, `tool_search_edges`, `tool_bash_edges`.

- **read**: a missing path (including the single-candidate case) fails with
  `ENOENT: no such file or directory, access '<absolute spelling>'`. Non-positive/fractional
  offset or negative/fractional limit use JavaScript `Array.prototype.slice` semantics on the full
  `text.split("\n")` line array, with user-limit continuation counts and offsets computed as JS
  numbers (for example `offset: 1.5, limit: 2.5` on a six-element split returns three lines and
  `[3 more lines in file. Use offset=4 to continue.]`; `offset: 0, limit: -1` returns all but the
  last line and reports `[7 more lines in file. Use offset=0 to continue.]`). Extra unknown
  argument fields are ignored by tool schema validation. Reading an image for a model whose input
  lacks `image` keeps the text+image content and sets details `{imageUnsupportedByModel: <model id>}`.
- **ls**: sorting uses case-insensitive `localeCompare` (en-US collation, e.g.
  `ignored_dir` before `ignored.txt`); a missing path reports `Path not found: <abs>`, while an
  existing non-directory reports `Not a directory: <abs>`. Empty directories report
  `(empty directory)`; limit notice is `<n> entries limit reached. Use limit=<2n> for more`.
- **find**: a missing search path is not prechecked; it is passed to `fd`, whose stderr becomes
  the tool error (for example `[fd error]: Search path '<abs>' is not a directory.\n[fd error]:
  No valid search paths given.`). Results preserve `fd` output order; smart-case and path-relative
  glob behavior follow the find contract and fixtures `tool_find`, `tool_find_edges`.
- **grep**: a missing path reports `Path not found: <abs>`; matching is delegated to `rg --json`
  with the documented flags; context lines follow matches and limit notices appear after the
  last allowed match/context window.
- **bash**: `onUpdate` receives the initial `{content: []}` update before timeout/cwd/shell
  validation errors; invalid timeout (`<= 0`, non-finite) reports
  `Invalid timeout: must be a finite number of seconds`; over-limit reports
  `Invalid timeout: maximum is 2147483.647 seconds`; timeout kills the process tree and reports
  `<output>\n\nCommand timed out after <seconds> seconds` as an error result.
- **edit argument preparation**: `edits` may be a JSON string, a single edit object, or legacy
  top-level `oldText`/`newText`. String and single-object forms mutate the model-supplied
  arguments object in place (so later turn/agent events and subsequent replayed context see the
  normalized `edits` array), while legacy top-level fields produce a separate prepared object and
  leave the original tool-call arguments unchanged. Helper/engine token estimates for tool calls
  below can include this normalized object.
