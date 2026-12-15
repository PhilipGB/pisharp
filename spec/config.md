# Configuration, settings, resources and trust

Matrix: CFG-001..CFG-006, CFG-011. Fixtures: `config_resources`, `config_untrusted`,
`config_trust_store`, `config_flags`, `config_prompt_args`, `config_skill_command`,
`config_agent_dir`, `config_env_agent_dir`, `config_settings_merge`, `config_settings_invalid`,
`config_skills_edges`.

## Agent directory {#agent-dir}

Precedence: `--agent-dir <dir>` (stripped from argv before parsing, absolute resolved and exported
as `PI_CODING_AGENT_DIR`) > `PI_CODING_AGENT_DIR` > `~/.pi/agent`. Settings, models, auth, skills,
prompts, trust store and session directories resolve under this directory. (`CFG-001`)

## Settings {#settings}

`settings.json` is JSON with `//` and `/* */` comments and optional BOM. Global settings live at
`<agent-dir>/settings.json`; project settings at `<cwd>/.pi/settings.json` load only when the
project is trusted. Objects deep-merge with project values overriding global; `defaultTools`
arrays with `+name`/`-name` modifiers merge against the base array. Defaults include
`defaultTools ["read","bash","edit","write"]`, `defaultThinkingLevel "medium"`, `steeringMode` and
`followUpMode "one-at-a-time"`, `retry.enabled=true`, `maxRetries=3`, `baseDelayMs=2000`,
`compaction.enabled=true`, `reserveTokens=16384`, `keepRecentTokens=20000`,
`defaultProjectTrust="ask"`, `transport="auto"`. `defaultTools` entries resolve as: plain names
replace defaults, then `+name` adds and `-name` removes in list order. Each loaded file is migrated:
`queueMode` -> `steeringMode`, legacy `websockets` bool -> `transport`, `showCacheMissNotices` ->
`notices` defaults, legacy skills object -> `enableSkillCommands`/`skills` array,
`retry.maxDelayMs` -> `retry.provider.maxRetryDelayMs`. Invalid JSON in a settings file yields a
warning diagnostic `Invalid settings file <abs>: <parse error>` and that file is treated as empty.
Fixtures `config_settings_merge`, `config_settings_invalid`. (`CFG-002`)

## Environment variables {#env}

`PI_CODING_AGENT_DIR` selects the agent directory and is overridden by `--agent-dir`;
`PI_CODING_AGENT_SESSION_DIR` selects the session directory and is overridden by `--session-dir`;
`sessionDir` in settings is the final fallback. `PI_CACHE_RETENTION` (`short` default, `long`,
`none`) controls provider cache retention. `PI_OFFLINE=1|true|yes` (or `--offline`) disables startup
network operations and sets `PI_SKIP_VERSION_CHECK=1`. `PI_PACKAGE_DIR` overrides package asset
lookup. Provider/credential variables and model `apiKey` command interpolation follow
`spec/auth.md`. Fixtures `config_env_agent_dir`, `config_flags`, `anthropic_cache_long`. (`CFG-011`)

## Project trust {#trust}

Project trust gates project `.pi` settings, SYSTEM.md, APPEND_SYSTEM.md, skills, prompts, themes,
extensions, mcp.json, and project `.agents/skills` directories. Trust resolution:
1. `--approve`/`-a` => trusted; `--no-approve`/`-na` => untrusted (override everything).
2. Otherwise read `<agent-dir>/trust.json` (object mapping canonical cwd paths to
   `true`/`false`/`null`); nearest ancestor entry wins.
3. If no trust-requiring project resources exist, default is trusted unless the store says false.
4. If trust-requiring resources exist and the store has no decision: `defaultProjectTrust`
   (`always` => true, `never` => false, `ask` => false without interactive UI; interactive UI asks).
Invalid trust store JSON/values are errors. Untrusted project resources are silently ignored;
context files (AGENTS/CLAUDE) are still loaded. (`CFG-003`)

## Context files {#context-files}

Unless `--no-context-files`: load first existing of `AGENTS.override.md`, `AGENTS.md`,
`AGENTS.MD`, `CLAUDE.md`, `CLAUDE.MD` from the agent directory, then from cwd and its ancestors
(outermost first, cwd nearest last), deduplicated by real path. Files are optional UTF-8 with BOM
stripped; they are rendered into the `project_context` system section as
`<project_instructions path="<abs>">\n<content>\n</project_instructions>` joined by blank lines
under `Project-specific instructions and guidelines:`. (`CFG-004`)

## System prompt {#system-prompt}

System prompt source precedence: explicit `--system-prompt <text-or-file>` > project
`.pi/SYSTEM.md` (trusted only) > `<agent-dir>/SYSTEM.md`. Append sources: repeatable
`--append-system-prompt` > project `.pi/APPEND_SYSTEM.md` (trusted only) > `<agent-dir>/APPEND_SYSTEM.md`.
A source that is an existing file is read (BOM stripped); otherwise it is literal text. Append
text renders in the `addendum` section. Custom system prompt replaces preamble/tools/rules/docs
sections but keeps addendum, project_context, skills, model and cwd sections. (`CFG-005`)
