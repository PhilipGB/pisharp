# CLI contract

Matrix: CLI-001..CLI-008, PLAT-011. Fixtures: `basic_json_stream`, `basic_print`,
`cli_help`, `cli_version`, `cli_stdin`, `cli_at_files`.

## Arguments {#arguments}

`pi [options] [--] [@files...] [messages...]`

1. Before any other parsing, `--agent-dir <dir>` is removed from argv wherever it appears before
   `--` (last wins) and the resolved absolute path is placed in `PI_CODING_AGENT_DIR`. A missing
   value is an error: `Error: --agent-dir requires a directory` (exit 1). The `--` separator and
   everything after it are passed through unchanged. (`CLI-002`)
2. `--mode` accepts exactly `text`, `json`, `rpc`. Missing/flag-like value:
   `Error: --mode requires text, json, or rpc`. Other value:
   `Error: Invalid mode "<v>". Valid values: text, json, rpc`. Errors exit 1 before any run. (`CLI-001`)
3. Supported options and aliases are exactly those in `Args.parseArgs` (reference
   `packages/coding-agent/src/cli/args.ts`): `-p/--print` (consumes one following message unless it
   starts with `-` or `@`, except `---`), `--mode`, `-c/--continue`, `-r/--resume`,
   `--provider/--model/--api-key`, `--system-prompt`, repeatable `--append-system-prompt`, `--name/-n`
   (missing value is an error), `--no-session`, `--session`, `--session-id`, `--fork`,
   `--session-dir`, `--agent-dir`, `--models` (comma list), `-nt/--no-tools`,
   `-nbt/--no-builtin-tools`, `-t/--tools`, `-xt/--exclude-tools`, `--thinking`, `-e/--extension`,
   `-ne/--no-extensions`, `--no-mcp`, `--skill`, `-ns/--no-skills`, `--prompt-template`,
   `-np/--no-prompt-templates`, `--theme`, `--use-theme`, `--no-themes`, `-nc/--no-context-files`,
   `--list-models [search]`, `--offline`, `--tui-mode regular|fullscreen`, `--verbose`,
   `-a/--approve`, `-na/--no-approve`, `-h/--help`, `-v/--version`.
4. Unknown long options are recorded as extension flags: `--flag=value` stores string value;
   `--flag value` consumes a following non-flag, non-`@` token; otherwise stores boolean true.
   After resource/extension loading, any unknown extension flag is an error diagnostic
   `Unknown option[ s]: --a, --b` (exit 1) unless a loaded extension registers it; unknown short
   options are parse errors: `Error: Unknown option: -x` (exit 1). The `--` separator treats all
   remaining arguments as messages (unless prefixed `@`, then file arguments). Fixtures
   `cli_args_errors`, `cli_args_separator`. (`CLI-001`)
5. `--thinking` values: `off, minimal, low, medium, high, xhigh, max`. Invalid value is a warning
   (`Warning: Invalid thinking level "<v>". Valid values: ...`), not an error. (`CLI-001`)
6. `--tools` validates the list: plain names and `+name`/`-name` entries cannot be mixed; modifiers
   cannot contain `*`. Error form: `Error: --tools: <detail>` (exit 1). Empty comma pieces are
   discarded. (`CLI-001`)
7. `--name` is trimmed; empty/whitespace-only name is an error: `Error: --name requires a non-empty
   value` (exit 1). (`CLI-006`)
8. `--fork` cannot combine with `--session`, `--continue`, `--resume`, or `--no-session`:
   `Error: --fork cannot be combined with <flags>` (exit 1). `--session-id` cannot combine with
   `--session`, `--continue`, `--resume`: `Error: --session-id cannot be combined with <flags>`
   (exit 1). Session IDs MUST match
   `^[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?$`; otherwise error and exit 1. (`SESS-006`)
9. RPC mode rejects `@file` arguments: `Error: @file arguments are not supported in RPC mode`
   (exit 1). (`CLI-009`)
10. `--provider` without `--model` is an error diagnostic:
    `Error: --provider requires --model (for example: --provider <p> --model <pattern>)`. `--api-key`
    without a selected model is an error: `Error: --api-key requires a model to be specified via
    --model, --provider/--model, or --models`. Diagnostics are written to stderr before running;
    any error prevents the run and exits 1. (`CLI-001`, `AI-002`)

## Modes {#modes}

- `--mode rpc` selects RPC regardless of TTY.
- `--mode json` selects JSON regardless of TTY.
- Otherwise if `--print` is set, or stdin is not a TTY, or stdout is not a TTY, print mode is used.
- Otherwise interactive TUI mode is used. Piped stdin in interactive mode switches to print mode.
- A successful JSON mode run exits 0 even if the assistant response has `stopReason` error/aborted;
  only thrown invocation errors exit non-zero. Non-TTY stdin/stdout without `--print`/`--mode`
  falls back to print mode and emits only final assistant text on stdout. Fixture
  `cli_non_tty_fallback`. (`PLAT-011`, `CLI-006`)
- Print mode prints final assistant text only: each `text` content block followed by LF. If final
  assistant `stopReason` is `error`/`aborted`, its `errorMessage` (or `Request <stopReason>`) goes
  to stderr and exit code is 1. `stopReason == "length"` prints partial text, writes
  `Response was truncated: the model reached its output token limit.` to stderr, exits 1. (`CLI-005`)
- Stdout is reserved for protocol output in print/json/rpc; diagnostics go to stderr.

## Help {#help}

`--help`/`-h` prints the reference help text (without ANSI colour when stdout is not a TTY) and
exits 0. `--version`/`-v` prints `1.10.0` followed by LF and exits 0. Both work without models or
credentials. (`CLI-003`)

## List models {#list-models}

`--list-models [search]` lists models whose provider has configured credentials, sorted by
`provider`, then rank, then model id. Columns separated by two spaces:
`provider`, `model`, `context`, `max-out`, `thinking`, `images`. Token counts abbreviate with
`K`/`M` (integer values have no decimal). With a search string, fuzzy match over
`"<provider> <id> <label>"`; when none match print `No models matching "<search>"`. When no
model is available print `No models available. <login help>`. (`CLI-004`)

## Initial message {#initial-message}

1. Piped stdin (when not a TTY) is read fully and trimmed with whitespace-only treated as absent.
   (`CLI-007`)
2. Each `@path` is resolved against cwd using read candidates (Unicode spaces, NFD, curly
   apostrophes). Missing file: stderr `Error: File not found: <abs>` and exit 1. Empty files are
   skipped. Text files append `<file name="<abs>">\n<content>\n</file>\n` after stripping BOM.
   Images append `<file name="<abs>"></file>\n` and an image content block (base64 data, mime).
   (`CLI-007`, `TOOL-012`)
3. The initial prompt is the concatenation (no separator) of: stdin content, file text, and the
   first positional message. Remaining messages are sent sequentially as additional prompts.
   (`CLI-007`)

## Agent directory {#agent-dir}

Precedence: `--agent-dir` > `PI_CODING_AGENT_DIR` > `~/.pi/agent`. `--agent-dir` is stripped
before every subcommand (`auth`, `mcp`, package commands, normal CLI) and may appear anywhere
before `--`; when repeated, the last value wins. After `--` it is treated as a message. A missing
flag value prints `Error: --agent-dir requires a directory` and exits 1. Fixtures
`cli_agent_dir_precedence`, `cli_agent_dir_edges`, `config_agent_dir`, `config_env_agent_dir`.
(`CLI-002`, `CFG-001`)
