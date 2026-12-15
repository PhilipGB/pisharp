# Prompt templates

Matrix: CFG-007. Fixtures: `config_prompt_args`, `config_trust_store`, `config_resources`,
`config_flags`.

Prompt templates are Markdown files in `<agent-dir>/prompts`, project `.pi/prompts` (trusted only),
and explicit `--prompt-template` paths/directories. Unless `--no-prompt-templates`. Only direct
`.md` children of default directories are loaded; nested files only via explicit paths/packages.
A file's base name without `.md` is its command name. Frontmatter `description` is used if a
string, otherwise the first non-empty body line truncated to 60 UTF-16 code units plus `...` when
longer. `argument-hint` is optional. Body is frontmatter-stripped and trimmed. Name collisions keep
the first loaded template. Missing explicit path is ignored/diagnosed, not fatal.

On a user prompt starting with `/`: `/name argsString` where argsString is the rest after the
first whitespace. If a template matches the first token, parse args shell-like and substitute on
the template body only:
- `$1`, `$2`, ... positional (missing => empty);
- `$@` / `$ARGUMENTS` => all args joined with single spaces;
- `${N:-default}` => positional if non-empty else default;
- `${@:-default}` / `${ARGUMENTS:-default}` => all args if non-empty else default;
- `${@:N}` => args from 1-indexed N (0 treated as 1) joined by spaces;
- `${@:N:L}` => L args from 1-indexed N joined by spaces.
Argument parsing: whitespace splits; a quote (`"` or `'`) only opens at the start of an argument;
a backslash before the same quote inside quotes inserts the quote and keeps other backslashes;
unclosed quotes re-read from the quote character as literal input; quoted empty strings are kept.
Expansion happens after skill expansion and before prompt message creation. `config_prompt_args`
covers defaults, slicing, quotes; `config_flags` covers disabling templates.
