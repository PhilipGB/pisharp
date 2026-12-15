# Platform, process and terminal contracts

Matrix: PLAT-001..PLAT-011. Fixtures: `cli_help`, `cli_version`, `basic_print`,
`cli_non_tty_fallback`, `platform_process_markers`, `tool_bash_cases`, `tool_bash_edges`.

## Linux process startup {#linux}

The CLI entrypoint sets `AI_AGENT=pi` and `PI_CODING_AGENT=true` before dispatch, uses exit code
1 for thrown errors and argument/configuration failures, and reserves stdout for protocol output
(print text, JSONL records or RPC JSON lines) with diagnostics on stderr. `--help` and `--version`
print to stdout and exit 0; unknown/malformed arguments, missing `@file` inputs, invalid modes and
provider/HTTP errors exit 1 with `Error: ...` on stderr and no protocol corruption. Non-TTY runs
fall back to print mode. Fixtures `cli_help`, `cli_version`, `cli_args_errors`, `cli_bad_mode`,
`cli_unknown_short`, `platform_process_markers`, `basic_print`, `cli_non_tty_fallback`,
`provider_http_error_print`. (`PLAT-001`)

## Process markers {#process-markers}

Both CLI and RPC entrypoints export `AI_AGENT=pi` and `PI_CODING_AGENT=true` to the process
environment, so child processes (including bash tools) observe those values even when the parent
environment had stale values. Fixture `platform_process_markers`. (`PLAT-008`)

## Bash shell resolution {#bash-shell}

Unix bash resolves `/bin/bash` when present, otherwise `bash` on PATH, otherwise `/bin/sh`.
Commands run as `<shell> -c <command>` with stdin closed/ignored (null). Output and exit status use
the shared shell tool contract in `spec/tools.md#bash`. On timeout or abort the entire process tree
is killed. (`PLAT-005`)

## Windows resolution and WSL {#windows} (`PLAT-003`)

Path comparison keys resolve against the platform path API (Windows drive letters/UNC paths
case-folded; POSIX paths case-sensitive), compare whole path segments, and shorten leading home
paths (`~`, `~\...` on Windows). `normalizeWindowsShellPath` converts `/c/...`, `/cygdrive/d/...`,
and `/mnt/e/...` drive paths to `C:\...`, `D:\...`, `E:\...`, leaving UNC, backslash-containing,
relative, and non-drive paths unchanged. `normalizePath` trims when requested, expands only exact
`~` and leading `~/` (or `~\` on Windows), converts `file://` URLs to local paths (invalid URLs
throw), and treats literal percent sequences in POSIX paths literally. `resolvePath` resolves
relative paths against a base directory (including `file://` base URLs), `getCwdRelativePath`
returns `undefined` for parent traversals while keeping dot-prefixed names such as `..config`,
`formatPathRelativeToCwdOrAbsolute` returns slash-separated cwd-relative paths or absolute paths,
`resolveLinkUrl` keeps http/https/mailto/file URLs and resolves existing file paths (dropping
`:line`/`#Lline` suffixes) to `file://` URLs, and `isLocalPath` rejects npm/git/github/http/https/
ssh/builtin prefixes.

Bash shell resolution (`getShellConfig`): an explicit `shellPath` must pass an access-F_OK style
existence check or fails `Custom shell path not found: <path>`. On Windows: each `ProgramFiles` /
`ProgramFiles(x86)` `\Git\bin\bash.exe` is checked first; otherwise Git for Windows is located
through `where git.exe` followed by `git var GIT_SHELL_PATH` (requiring a `\usr\bin\sh.exe`
suffix and an existing `<root>\bin\bash.exe`); otherwise `where bash.exe`; otherwise error
`No bash shell found. Options:` listing the searched Git Bash paths and the Git-on-PATH option.
On Unix: `/bin/bash` if it exists, then `which bash`, then `sh`. Shell command transport is
`stdin` (`["-s"]`) for legacy WSL launchers (`System32`/`Sysnative\bash.exe` under an absolute
`SystemRoot`, or conventional `C:\Windows\...` when SystemRoot is unset/non-absolute), `env`
(`["-c", <runner>]` with `PI_BASH_COMMAND` carrying the command) for Windows Git Bash/MSYS/Cygwin
bash paths not under WindowsApps, and default argv (`["-c"]`) otherwise; dash.exe/pwsh.exe and
WindowsApps launchers keep default argv. PowerShell resolution prefers `where pwsh.exe`, then
`<ProgramFiles>\PowerShell\7\pwsh.exe`, then `where powershell.exe`, then
`<SystemRoot>\System32\WindowsPowerShell\v1.0\powershell.exe`, and otherwise fails
`No PowerShell executable found. Install PowerShell or add powershell.exe/pwsh.exe to PATH.`;
non-Windows calls fail `The powershell tool is only available on Windows.`. PowerShell args are
`-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command`.

`isWSL(platform, env)` is false on non-Linux; true on Linux when `WSL_DISTRO_NAME`,
`WSL_INTEROP`, or `WSLENV` is set without reading `/proc/version`; otherwise it reads
`/proc/version` and matches `microsoft|wsl` case-insensitively, returning false on read errors.
`sanitizeBinaryOutput` removes C0 controls except tab/newline/CR plus U+FFF9..U+FFFB.

Probe fixture `platform_utils_contracts` covers path comparison/shortening/conversion/resolution/
link URLs/local-path detection, Windows custom shell transports, Git Bash discovery order and
fallbacks, PowerShell discovery order and errors, Unix shell lookup, and WSL environment/kernel/
platform cases.

## macOS {#macos} (`PLAT-002`)

Clipboard reads on macOS use the native clipboard when available, otherwise return null; copy
uses native `setText` when available, otherwise `pbcopy` (5s timeout, 50 MiB output cap), detaches
clipboard processes, runs them from `/`, and falls back to OSC 52 (`\x1b]52;c;<base64>\x07`,
rejected over 100,000 encoded characters) for remote sessions (`SSH_CONNECTION`, `SSH_CLIENT`,
`MOSH_CONNECTION`, or `PI_CLIPBOARD_OSC52=1`) or when native/command copy fails. A rejected native
write falls back to the command path. Apple Terminal Shift+Enter normalization (`\r`/`\x1b\r` ->
`\x1b[13;2u` only in an Apple Terminal session with Shift pressed) is covered by
`terminal_capabilities_contracts`; Terminal.app behavior otherwise follows the shared terminal
capability/keyboard helpers.

Probe fixture `clipboard_contracts` covers macOS pbcopy copy with input, failed/remote command
fallback to OSC 52, oversized OSC 52 rejection, and `PI_CLIPBOARD_OSC52=1` notification alongside
successful copies; `terminal_capabilities_contracts` covers Terminal input normalization.

## Android/Termux {#termux} (`PLAT-004`)

Termux reports platform `android` (not `linux`) and sets `TERMUX_VERSION`. On Android/read:
`termux-clipboard-get` is tried first (empty output is a successful null result and stops
fallback); on Linux `wl-paste` runs when `WAYLAND_DISPLAY` is set and `xclip`/`xsel` run when
`DISPLAY` is set; native clipboard text is consulted only after command failures. On
Android/copy: `termux-clipboard-set` receives the text (5s timeout); if it fails with no remote
session or display, copy fails with
`Clipboard unavailable: install the Termux:API app and `termux-api` package`. Terminal capability
detection and keyboard protocol helpers are shared with other platforms (see
`spec/terminal.md#capabilities`).

Probe fixture `clipboard_contracts` covers Termux clipboard read (present/missing) and write
(success/failure) branches.
