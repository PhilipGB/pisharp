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

Windows native resolution, PowerShell discovery/UTF-8 wrapper (`PLAT-003`, `PLAT-006`), macOS
Terminal.app/clipboard fallbacks (`PLAT-002`), Termux clipboard (`PLAT-004`) and terminal
capability/mode handling (`PLAT-009`, `PLAT-010`) follow the reference platform modules; they are
not exercised on the Linux conformance host and remain pending platform-specific fixtures.
