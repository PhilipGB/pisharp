# Prompt caching and cache warming

Matrix: `AI-020`. Fixtures: `anthropic_cache_long`, `cache_markers_anthropic_none`,
`cache_markers_anthropic_long`, `cache_markers_openai_long`, `cache_markers_openai_none`,
`cache_markers_responses_long`, `cache_markers_responses_explicit`, `cache_markers_mistral`,
`cache_markers_pi_messages`, `cache_warming_idle`, `cache_warming_off`, `cache_warming_policy`.

## Retention and cache control markers (`AI-020`)

Cache retention is selected per request: an explicit `cacheRetention` option, else `long` when
`PI_CACHE_RETENTION=long` in the request/provider environment, else `short`. Only the value `long`
opts in from the environment; other environment values (including `none`) are ignored and yield
`short`. An explicit `cacheRetention: "none"` disables caching behavior for the request. Fixtures
`cache_markers_anthropic_none` (env `none` is ignored: markers remain),
`cache_markers_anthropic_long`, `cache_markers_openai_long`, `cache_markers_openai_none`
(env `none` is ignored; local baseUrl with short retention emits no prompt cache key/retention), `cache_markers_responses_long`, `cache_markers_responses_explicit`,
`cache_markers_mistral`, `cache_markers_pi_messages`.

- OpenAI Chat Completions and Responses APIs send `prompt_cache_key` derived from the session id
  when retention is not `none` and the model compatibility allows it; long retention on compatible
  models sends `prompt_cache_retention: "24h"` (Responses: `prompt_cache_options` or
  `prompt_cache_retention` depending on compatibility). Session affinity headers are selected by
  provider compatibility and omitted for `none`.
- Anthropic Messages attaches `cache_control` breakpoints to the last cacheable message content
  and tool definitions; long retention on compatible models uses `{"type":"ephemeral","ttl":"1h"}`
  otherwise ephemeral 5-minute markers. `cacheRetention:none` omits them. Fixture
  `anthropic_cache_long`.
- Pi Messages forwards the resolved retention in `options.cacheRetention`; Mistral sends
  `promptCacheKey` from the session id when retention is not `none`.

Usage parsing maps provider cache tokens to `cacheRead`, `cacheWrite`, `cacheWrite1h`, and applies
local cost calculation (tiers, cache read/write rates, 1h writes billed at 2x input rate); usage
tier fixtures cover the accounting rules.

## Cache warming policy

A model declares `promptCache: {short?: seconds, long?: seconds}` in the catalog/models.json.
The prompt cache lifetime for a request is the lifetime of the requested retention tier (`long`
when `PI_CACHE_RETENTION=long`, otherwise `short`); `none` or a missing tier has no known lifetime.

- `getCacheWarmingDelayMs(ttlMs)` returns `undefined` when `ttlMs <= 10000`; otherwise
  `max(1, floor(min(ttlMs * 0.9, ttlMs - 10000)))` milliseconds.
- A request is replayable for warming unless it has reasoning enabled on an Anthropic Messages
  model that does not use adaptive thinking (`compat.forceAdaptiveThinking !== true`).
- Warm economics evaluate the most recent assistant message on the session branch: prompt tokens
  are `usage.input + usage.cacheRead + usage.cacheWrite`. With model prices per million tokens:
  `cacheHitCost = cacheRead * promptTokens`, `cacheMissCost = cacheWrite * promptTokens` when
  `cost.cacheWrite > 0` else `input * promptTokens`, `warmCost = cacheHitCost + 1 * output`,
  `missCost = max(0, cacheMissCost - cacheHitCost)`, and continuation probability `1` while the
  agent is running (`streaming` phase) or `0.15` while idle (`idle` phase).
  `economicsAvailable` requires positive prompt tokens and positive cache hit or miss cost;
  `expectedSavings = probability * missCost - warmCost`; the action is `warm` when
  `expectedSavings >= 0.05`, else `stop`.
- Modes: `off` disables warming; `streaming` warms only while the agent run is active; `idle` also
  warms between runs. The default mode is `idle`. The mode is read from global settings
  (`cacheWarming`) and invalid values fall back to `idle`.

## Cache warming lifecycle and usage

A session request starts a warming run if the mode is not `off`, the request is replayable, a
positive TTL exists, and the delay is defined. Starting a new request replaces any previous run.
The first refresh is scheduled at `now + delayMs`; its latest safe time is
`nextWarmAt + floor((ttlMs - delayMs) / 2)`. A refresh after that deadline stops with
`cache refresh deadline missed`. Safety limits stop warming at 60 minutes after the request start
(streaming phase; `one-hour safety limit reached`) or 30 minutes after settling (idle phase;
`30-minute idle safety limit reached`). Settling in `streaming` mode stops with
`agent run settled`. A run also stops when the current model or conversation prefix no longer
matches the request (`conversation context changed`).

The refresh replays the exact request model, context messages, and request options with
`maxTokens: 1`, `disableContinuation: true`, and `maxRetries: 0`, using an abortable internal
cancellation token. If the response stops normally, a session `usage` entry is appended:
`{type:"usage", kind:"cache_warm", provider, model: responseModel ?? model, usage}` with
`note:"extension override"` when an extension forced the action, and the session emits
`entry_appended {entry}`. Warm failures are ignored and do not affect the agent run. After a
completed refresh the run reschedules for the next interval until stopped or replaced.

Fixture `cache_warming_idle`: a model with `promptCache.short = 11` and profitable prices; an RPC
prompt produces one normal request, settles, and ~1 second later sends one warm request with
`max_tokens: 1` and appends the `cache_warm` usage entry plus `entry_appended` event. Fixture
`cache_warming_off`: with `cacheWarming: "off"`, no warm request or usage entry is produced.
Fixture `cache_warming_policy` locks the shared policy helpers: constants, delay thresholds, TTL
selection (short/long/none and env retention), replayability (including Anthropic adaptive vs
budget-based thinking), and warm/miss/economics decisions in streaming and idle phases.
`cache_warming_idle` and `cache_warming_off` lock the host timer/off lifecycle. Extension
`cache_warming_decision` override events follow the extension callback contract
(`spec/extensions.md#events`); the deterministic conformance fixtures above lock the policy
inputs/outputs and idle/off scheduler behavior.
