# Pi Packages

Matrix: `CLI-014`, `PKG-001`, `PKG-002` (all **Verified**). Fixtures: `packages_cli_local`,
`packages_cli_help_errors`, `packages_filters`, `packages_project_trust`, `packages_resources_local`,
and built-in extension fixtures `packages_builtin_*`.

Pi packages bundle extensions, skills, prompt templates, and themes. A package is a directory or
file resolved from a source string: `npm:<spec>` (npm package, optional version/range), git source
(`git:host/path[@ref]`, `https://...`, `ssh://...`), or a local path (`./`, `../`, `/`, `~`, or a
bare path). Local packages are loaded from their resolved path without copying.

## Source parsing and identity (`PKG-001`)

- Local paths resolve against the current working directory for command input and against the
  settings file's base directory when read from settings: global/user base is `<agentDir>`,
  project base is `<cwd>/.pi`. `~` expands to the home directory.
- Identity: local packages compare canonicalized resolved paths; npm packages compare package name;
  git packages compare repository host/path without the ref.
- A project entry replaces the global entry with the same identity. A project entry object with
  `autoload: false` is instead a filtering delta applied over the global package of the same
  identity, while the global package supplies the files.
- Settings declarations are either strings or objects `{source, autoload?, extensions?, skills?,
  prompts?, themes?}`. When adding a local source to settings, the stored string is the path
  relative to that scope's base directory (`.` when identical). Existing entries preserve their
  location and object form when only the source string is updated.

## Package resource discovery (`PKG-001`)

For a local directory package:
- Read `<root>/package.json`; the optional `pi` object may declare `extensions`, `skills`,
  `prompts`, `themes`, `image`, `video`, `changelogPath`. When any of the four resource fields is
  present, those fields (not conventional directories) select resources for every type; a missing
  field type loads nothing.
- Manifest entries are relative to the package root. Plain entries name a file or directory;
  entries with `*`/`?` expand as globs against files under the root (skipping `.git` and
  `node_modules`). Override patterns (`!pattern`, `-pattern`, `+path`) filter the selected files:
  exclusions disable matches, `+path` enables an exact path, and plain/glob patterns enable matches.
- Without manifest resource fields, conventional directories `<root>/extensions`, `<root>/skills`,
  `<root>/prompts`, and `<root>/themes` are collected recursively (skills are discovered from
  `SKILL.md` subdirectories; prompts are `*.md`; extensions are JS/TS files; themes are JSON).
- A package object filter narrows each resource type after manifest discovery. An omitted field
  loads the default; `[]` disables the type; `!pattern`/`-pattern` exclude; `+path` enables an
  exact path. The object is reported as `(filtered)` by `pi list`.
- Missing local package paths are skipped at runtime resource load. A local file path is loaded as
  an extension.
- Package skills and prompt templates join the normal resource lists before auto-discovered
  resources in the order project packages, user packages. Package prompt templates participate in
  `/name` expansion like user prompts. Fixtures `packages_resources_local` (manifest skills and
  prompts), `packages_filters` (filter object hides prompt and keeps one skill),
  `packages_project_trust` (project package requires trust).

## Settings persistence

Settings are `<agentDir>/settings.json` (global) and `<cwd>/.pi/settings.json` (project). When a
package command writes settings, the parsed JSON object is written as two-space indented JSON with
no trailing newline; unrelated keys and comments-stripped formatting are preserved structurally.
`packages` is written as an array in declaration order. Removing the only package leaves
`"packages": []`.

## CLI {#cli}

Package commands are dispatched after `--agent-dir` preprocessing and before normal argument
parsing, after `pi auth` and before `pi mcp`. Commands: `install`, `remove` (alias `uninstall`),
`update`, `list`, and `config` (with `/config` TUI tracked separately). Fixture
`packages_cli_local`, `packages_cli_help_errors`.

Argument parsing (`CLI-014`):
- `-h`/`--help` prints the command-specific help text and exits 0.
- `-l`/`--local` selects `.pi/settings.json` for install/remove; on other commands it is an
  unknown option.
- `-a`/`--approve` and `-na`/`--no-approve` set the project trust override for the command.
- Update flags: `--self`, `--extensions`, `--models`, `--all`, `--extension <source>`, `--force`.
  `--all` conflicts with any other target flag/extension or positional source; `--models` conflicts
  with all other flags/source; `--extension` conflicts with self/extensions/all or a positional
  source; positional `self`/`pi` select self (or all with `--extensions`); another positional
  source selects that package and conflicts with self/extensions/all. With no target, update
  selects self and notes that extensions are skipped.
- Unknown option prints `Unknown option <arg> for "<command>".` then
  `Use "pi --help" or "<usage>".` and exits 1. Missing value prints
  `Missing value for <option>.` then `Usage: <usage>`. Unexpected extra positional prints
  `Unexpected argument <arg>.` then usage. Missing install/remove source prints
  `Missing <command> source.` then usage. Conflicts print the message then usage. All exit 1.
  Usage strings:
  - `pi install <source> [-l] [--approve|--no-approve]`
  - `pi remove <source> [-l] [--approve|--no-approve]`
  - `pi update [source|self|pi] [--self|--extensions|--models|--all] [--extension <source>] [--approve|--no-approve] [--force]`
  - `pi list [--approve|--no-approve]`
  - `pi config [-l] [--approve|--no-approve]`

Project trust is resolved from override, saved trust file, trust-requiring project resources, and
global `defaultProjectTrust`; non-interactive commands without a trust decision treat an
untrusted project as untrusted. Local install/remove on an untrusted project fails with
`Project is not trusted. Use --approve to modify local package config.` (exit 1).

`pi install <source>` prints `Installing <source>...` before the operation. Local install verifies
that the resolved path exists, else `Error: Path does not exist: <resolved>` (exit 1). On success
it prints `Installed <source>` and persists the source. Installing an already-configured identical
source is idempotent and still prints the same lines; the settings file content stays unchanged.

`pi remove <source>` prints `Removing <source>...`; local removal has no filesystem effect. If no
configured package matches, it prints `No matching package found for <source>` to stderr and exits
1; otherwise it prints `Removed <source>`. `pi list` prints `No packages installed.` when none are
configured (after project trust filtering), else `User packages:` / `Project packages:` sections
with two-space-indented stored source (plus ` (filtered)` for object entries) and a four-space
indented resolved installed path when it exists on disk; a blank line separates user and project
sections. Project entries are hidden when the project is untrusted. Fixtures
`packages_cli_local`, `packages_project_trust`.

`pi update --extensions` / `pi update <source>` in offline mode prints
`Skipped package updates (offline mode)`. An unknown positional source fails with
`Error: No matching package found for <source>` (with suggestion when a configured source differs
only by npm/git shorthand). Fixture `packages_cli_help_errors`.

## Built-in extensions {#builtins}

Built-in extensions (`mcp`, `llama.cpp`, `codemode`, `tool-search`) are resolved as
`builtin:<name>` entries, enabled by default and overridable with `extensions` settings entries
(`-builtin:<name>`, `+builtin:<name>`). Built-in resolution and replacement rules are verified by `packages_builtin_*` fixtures; live extension
loading is covered by `EXT-*` and configuration UI by `CFG-*`.
