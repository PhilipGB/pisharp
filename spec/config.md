# Configuration, settings, resources and trust

Matrix: CFG-001..CFG-006, CFG-010, CFG-011. Fixtures: `config_resources`, `config_untrusted`,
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

## Virtual models {#virtual-models} (`CFG-010`)

Virtual models are catalog entries with `api:"pi-virtual"` that route each request to a physical
catalog model. A definition specifies `provider`, `id`, `name`, optional `thinkingLevels`
(default `["off"]`), `contextWindow`/`maxTokens` (default 0), `input` (default `["text","image"]`)
and an async/sync `route(request)`. Registration rejects empty provider/id with
`Virtual model provider and id must not be empty.` and conflicts with a physical model of the same
provider/id with `Virtual model <provider>/<id> conflicts with a physical model.`; re-registering
the same provider/id replaces the virtual entry. Virtual models are listed after a provider's
physical models (hiding any physical model with the same id), a virtual-only provider needs no
credentials and is always available, while virtual models under a physical provider follow that
provider's auth. Catalog entry fields: `id`, `name`, `api:"pi-virtual"`, `provider`, `baseUrl:""`,
`reasoning` true when any offered level is not `off`, `thinkingLevelMap` mapping each of
`off/minimal/low/medium/high/xhigh/max` to itself when offered or null otherwise, zero cost,
declared input (default text+image), context window and max tokens. Supported levels are the
offered list intersected with the extended order; `off` only for non-reasoning entries.

Routing request fields: selected `model`, selected `thinkingLevel`, `reason` (`user` for the first
request after a user message, `continuation` for tool-followup/other loop requests, `retry` for an
automatic retry including overflow recovery with `failed`, `direct` for requests outside the
agent loop), `previous` (physical model and `thinkingLevel` of the latest successful assistant
response in `messages`, skipping error/aborted responses), `failed` (for retries, the failed
physical request's model/thinkingLevel/message; omitted when the failed message names the virtual
model), `state` (last router state on the branch), `messages` and `signal`. The router result's
model must be a physical catalog model with configured credentials; otherwise resolution fails
with `Virtual model <provider>/<id> routed to <p>/<m>, which is not a physical model.` or
`... which has no credentials.`. The returned thinking level is clamped to the target model using
the nearest supported level (search upward then downward in the extended order). Unregistered
virtual model resolution fails with `Virtual model <provider>/<id> is not registered.`.

Branch selection (`getBranchSelection`) walks the branch from the end: `model_change` selects that
pair immediately; a physical assistant response selects that provider/model unless the latest
`model_change` before it names a registered virtual model, in which case that virtual change holds;
failed routing messages naming `api:"pi-virtual"` are skipped. Only the latest `model_change` is
looked up. Router state is stored on the branch as `custom` entries with
`customType:"pi.virtual-model-state"` and `data:{provider, modelId, state}`; `getVirtualModelState`
returns the latest matching `state` or null. During an agent session, a request with a virtual
selection resolves its route, stores a new state entry (emitting `entry_appended`) when the route
returns a state that differs from the current state, dispatches to the physical model/thinking
level while keeping the selection virtual, and records the physical model on the assistant message.
Direct/non-agent calls ignore returned state. `findLatestResponse` returns the last assistant
message whose stop reason is neither `error` nor `aborted`.

Probe fixture `virtual_models_contracts` covers catalog entry creation, supported levels, route
request/reason/previous/failed/state propagation, clamping, listing/availability/conflicts/
unregistering, invalid route targets, stateful router state, direct-request state rejection,
branch selection/lookup counts, state branch lookup, latest-response filtering and virtual API
predicate.
