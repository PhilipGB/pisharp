# Model registry, resolution and provider configuration

Matrix: AI-001..AI-004, AI-017..AI-026. Fixtures: `cli_list_models`, `cli_list_models_search`,
`config_models_extended`, `config_models_command_auth`, `cli_model_resolution`,
`cli_model_defaults`, provider fixtures (request/response/usage/cost/errors), `config_resources`.

## Registry and catalog {#models-registry} (`AI-001`)

The embedded catalog ships provider/model definitions generated from the pinned reference
(`src/PiSharp.Core/Resources/models.json`, 43 providers / 1888 models). `models.json` overlays
providers/models by `(provider, id)`, replacing built-in definitions and applying
`modelOverrides` per model. `getAvailable()` lists models whose provider has configured
credentials (runtime key, auth.json, models.json key/env/command, provider env variable, documented
cloud ambient vars). Providers and model lists are ordered deterministically; `--list-models`
output columns and sorting are specified in `spec/cli.md`.

## CLI model resolution (`AI-002`)

Patterns support `provider/model`, `model:<thinking>`, exact id/name (case-insensitive), and fuzzy
substring matches with rank/alias preference (alias = id without `-YYYYMMDD` suffix, preferring
`-latest`; highest id wins ties; unique provider resolves; ties across providers use authenticated
providers when available, otherwise ambiguity error). `--provider <p> --model <m>` restricts to
that provider. If an explicit provider is given and the model is unknown, Pi builds a custom model
from the provider's first model (`id = pattern`, `name = id`) and warns
`Model "<model>" not found for provider "<provider>". Using custom model id.`; when a thinking
suffix or `--thinking` is present and not `off`, the fallback model has `reasoning: true`.
Ambiguous pattern error:
`Model "<pattern>" is ambiguous across providers: <sorted provider/id list>. <hint> Use --provider or provider/model.`
with hint `--api-key does not choose a provider.` when `--api-key` supplied,
`No matching provider is authenticated.` when none authenticated, else
`More than one matching provider is authenticated.` Unknown explicit provider:
`Unknown provider "<provider>". Use --list-models to see available providers/models.`

Thinking suffix parsing: a trailing `:<valid-level>` sets the thinking level unless `--thinking`
overrides it (then suffix stays part of custom model id); an invalid suffix on a matching model
retains the model with warning `Invalid thinking level "<suffix>" in pattern "<pattern>". Using
default instead.`. Settings `defaultProvider`/`defaultModel`/`defaultThinkingLevel` are used when
no CLI model or existing session model is selected; default thinking is clamped to the model's
supported levels (non-reasoning => `off`). Fixtures `cli_model_resolution`, `cli_model_defaults`.

## models.json (`AI-003`)

`<agent-dir>/models.json` accepts comments (`//`, `/* */`) and BOM; root requires `providers`
object. Each provider supports `baseUrl`, `api`, `apiKey` (literal, `$VAR`/`${VAR}` interpolation,
or `!command` resolved at use; command failure leaves provider unconfigured), `headers` (values
interpolated; missing env omitted), `oauth`, `authHeader`, `compat`, `models`, `modelOverrides`.
Invalid schema/parse errors surface as startup error `Invalid models.json schema: ...` /
`Failed to parse models.json: ...` with file path. Model fields: `id` (required), `name`,
`reasoning`, `input` (text/image filter), `contextWindow` (default 128000), `maxTokens` (default
16384), `cost` (`input`,`output`,`cacheRead`,`cacheWrite`,`imageOutput`,`tiers`), `thinkingLevelMap`,
`inputLimits`, `promptCache`, `samplingParams`, `samplingParamsByThinkingLevel`, `headers`,
`compat`, `rank`, `label`. `modelOverrides[modelId]` deep/field overrides name/cost/reasoning/
context/token limits/input/thinking map/sampling params/compat.

Fixture `config_models_extended`: env-interpolated apiKey and header, compat overrides
(`supportsStore:false`, `maxTokensField:"max_tokens"`, developer role, reasoning effort, usage
streaming), model sampling `top_p:0.9`, `thinkingLevelMap`, model name/cost overrides, reasoning
effort high, request usage/cost calculation (input 800 output 500 cacheRead 200, input cost rate 3,
output 2, cacheRead 0.5, total 0.0035). Fixture `config_models_command_auth`: `apiKey` beginning
with `!` resolves trimmed stdout.

## Message transformation {#transform-messages} (`AI-017`)

Provider adapters transform messages through shared `Transcript.TransformMessages`: images are
replaced by placeholders when the model lacks image input; thinking blocks from other
models/providers are dropped unless signed/redacted; same-model text/tool calls replay with
signatures; foreign tool call ids normalize per provider (OpenAI <=40 chars/`|` mapping, Responses
`fc_` item ids, Mistral 9-char hash, Google normalized ids for ID-requiring models); orphaned tool
calls receive synthetic error results; errored/aborted assistant messages are dropped from replay;
system messages mid-tool-call are held until results. Cross-provider replay fixture `provider_cross_replay`: foreign thinking and thought signatures are
dropped, foreign text/tool calls replay without signatures, `|` tool-call ids normalize to
OpenAI-safe ids across both assistant calls and tool results, images for non-vision models become
`(image omitted: model does not support images)` / `(tool image omitted: model does not support images)`,
errored assistant turns are omitted, orphaned tool calls receive `No result provided` error
results, and mid-conversation system messages are held until pending tool results are closed.
(`AI-017`)

## Tool schemas {#tools} (`AI-025`)

Tool schemas convert to provider-specific function declarations honoring `constrainedSampling`
(`json_schema` with `strict: "prefer" | "require"`, or `grammar` with `variants.openai_lark` /
`variants.openai_regex`) and tool choice. Strict schema conversion clones the schema, rejects
unsupported keywords (`$ref`, `$defs`, `definitions`, `allOf`, `oneOf`, `patternProperties`,
`dependentSchemas`, `dependencies`, `unevaluatedProperties`, `propertyNames`, `contains`,
`prefixItems`, `not`, `if`/`then`/`else`; Anthropic additionally rejects numeric/array/object bounds
except `minItems` 0/1 and string format outside the supported set), rejects nodes without `type`
(unless bare `enum` or `anyOf`), rejects structured `anyOf` branches/tuple `items`, recursively
requires every property, wraps optional properties not already allowing null in
`anyOf: [schema, {type:"null"}]`, and sets `additionalProperties: false`. A `"prefer"` tool that
cannot be made strict falls back to non-strict; `"require"` fails with
`Tool "<name>" requires JSON-schema constrained sampling, but <reason>.` (or `... strict tools are
unsupported.`).

Grammar tools are declared as OpenAI `custom` tools with format
`{type:"grammar", grammar:{syntax, definition}}` on Chat Completions and
`{type:"grammar",syntax,definition}` on Responses when compat `supportsOpenAIGrammarTools` is true;
the grammar tool schema must be an object with exactly one required string property, whose value is
the grammar input. Streaming grammar input deltas map to JSON argument deltas for that property
(`{"<property>":"..."}`), and grammar calls replay as `custom` tool calls with the property value.
A grammar tool with no supported variant fails with
`Tool "<name>" cannot use grammar constrained sampling: no supported grammar variant was provided.`.

Provider application:
- OpenAI Chat Completions applies strict resolution when compat `supportsStrictMode` is true (else
  omits `strict`), emits `strict: true|false` and transformed parameters, and converts grammar tools
  to `custom`.
- OpenAI Responses defaults `supportsStrictMode` to false (Azure defaults true); when enabled it
  emits `strict` with resolved value and transformed parameters, and supports grammar custom tools
  when `supportsOpenAIGrammarTools` is enabled.
- Anthropic defaults `supportsStrictTools` to false; when enabled it resolves strict with
  Anthropic's unsupported-keyword filter, emits `strict: true`, and builds `input_schema` from
  `{type:"object", properties, required, additionalProperties?, $schema?, $defs?, definitions?}`
  merged with the strict schema.
- Google Generative AI / Vertex enables strict for Gemini major version >= 3 (or
  `compat.supportsStrictMode` override), emits `parametersJsonSchema` with strict conversion and
  `const` rewritten to single-value `enum`, and sets `toolConfig.functionCallingConfig.mode` to
  `VALIDATED` when any tool resolves strict (explicit `none`/`any` choices win).
- Mistral applies strict resolution from `compat.supportsStrictMode`, emits transformed parameters
  and `strict: strict ?? false`.

Strict schema conversion preserves input schemas untouched (clones only for strict output),
accepts bare `enum` nodes, rejects bare `const` nodes as untyped, detects nullable properties via
`type` string/array, `const:null`, `enum` containing null, or recursive `anyOf`, and checks custom
provider keyword predicates after the built-in unsupported list (error
`<keyword>: <JSON value> is unsupported`). Grammar resolution prefers a non-blank `openai_lark`
definition over `openai_regex`, treats whitespace-only variants as absent, requires an object
parameter schema with exactly one required string property, wraps schema errors as
`Tool "<name>" cannot use grammar constrained sampling: <detail>.`, and reports
`Tool "<name>" cannot use grammar constrained sampling: no supported grammar variant was provided.`
when no variant is available; a grammar tool with a missing `variants` object throws the native
property-read error before that validation. Grammar streaming buffers start with no JSON text until
a non-empty delta arrives or the buffer is closed; `appendGrammarInputJsonDelta` emits the opening
`{"<property>":"` once and JSON-escaped content chunks, `closeGrammarToolInputJson` emits the
remaining escaped suffix plus `"}`, returns null for a repeated close with no final input or the same
final input, rejects a changed final input after close, and rejects a final input that does not
extend the streamed prefix. OpenAI Responses tool conversion defaults `supportsStrictMode` to true
and `supportsOpenAIGrammarTools` to false; `strict` defaults false, `defer_loading` is set only for
tool-search results, function tools omit `strict` when strict mode is unsupported, and grammar
support converts tools to `custom` with format `{type:"grammar",syntax,definition}`. Responses
message conversion replays grammar tool calls as `custom_tool_call` items (with `ctc_`-prefixed ids
only when the item id matches and the message is from the same model; foreign/different-model calls
drop the id), reads the grammar input from the tool's single string property (error
`Grammar tool call "<name>" requires argument "<property>" to be a string.`), emits
`custom_tool_call_output` for grammar tool results, and emits `function_call` /
`function_call_output` for non-grammar tools with `fc_` ids. Streaming custom tool input events
update `arguments` to the accumulated `{<property>: input}` object, coalesce the initial item input
with the first delta, close on `response.custom_tool_call_input.done` / `output_item.done`, and emit
`toolcall_delta` only for non-null JSON pieces.

Fixtures `openai_strict_tools`, `anthropic_strict_tools`, `openai_responses_strict_tools`,
`google_strict_tools`, `mistral_strict_tools`, `constrained_sampling_contracts` (all strict/
grammar resolution, streaming buffer and Responses conversion/replay edge cases),
`azure_responses_basic`, `openai_responses_tool_roundtrip`, `google_tools`,
`google_vertex_tools`, `mistral_tools`, `anthropic_tool_use`. (`AI-025`)

## Usage and cost {#usage-cost} (`AI-018`)

Usage objects carry `input`, `output`, `cacheRead`, `cacheWrite`, optional `cacheWrite1h`,
`reasoning`, `imageOutput`, `totalTokens`, and `cost` (`input`,`output`,`cacheRead`,`cacheWrite`,
`total`, `totalFromProvider`). Local cost uses IEEE double per-million rates with optional cost
tiers matched by `inputTokensAbove` against `input + cacheRead + cacheWrite`; cache write 1h bills
`inputRate * 2`; image output tokens use `imageOutput` rate; `total` is the sum of components and
`totalFromProvider` is false for locally computed costs. Fixtures `provider_usage_tiers`
(tiers, cache read/write, ephemeral 1h cache write 2x input), `provider_reasoning_usage`,
`config_models_extended`, `anthropic_*`. (`AI-018`)

## Identity headers {#identity} (`AI-024`)

Every provider request sends `User-Agent: pi/<version> (<platform>; <runtime>; <arch>)` (Node
reports `node/<version>` and .NET `dotnet/<version>`, normalized by conformance). Provider
attribution follows the target provider id or host: OpenRouter (`openrouter` or `openrouter.ai`
host) adds `HTTP-Referer: https://pi.dev`, `X-OpenRouter-Title: pi`,
`X-OpenRouter-Categories: cli-agent`; NVIDIA (`nvidia` or `integrate.api.nvidia.com` host) adds
`X-BILLING-INVOKE-ORIGIN: Pi`; OpenCode (`opencode`, `opencode-go`, or `opencode.ai` host) adds
`x-opencode-client: pi` and, when a session id is present, `x-opencode-session: <sessionId>`
(unless overridden by configured headers). Fixtures `provider_identity_openrouter`,
`provider_identity_nvidia`, `provider_identity_opencode`, plus all provider fixtures for
user-agent. (`AI-024`)

## Deferred responses {#deferred} (`AI-022`)

A provider stream requested with `deferred: true` (or `{window?}`) can complete with
`stopReason: "deferred"`, empty content, and a `deferred` handle
`{provider, modelId, api, id, pollAfterMs?}`. Fetching a handle:
- validates the handle against a stored submission (`provider`, `modelId`, `api`, `id`); unknown or
  mismatched handles fail with `Unknown faux deferred response: <id>`;
- while the configured `pendingFetches` remain, decrements the count and returns a deferred message
  that repeats the same handle with `stopReason:"deferred"` and empty content;
- when ready, resolves the original step once (caching the final message for subsequent fetches)
  with the original submission options minus `deferred`, cancellation and response callbacks,
  applying usage estimation, and streams that final message;
- a cancelled handle fails with `Faux deferred response was cancelled: <id>`. Cancellation records a
  clone of the handle in provider state and marks the stored entry cancelled; cancellation callback
  runs even when the handle is unknown. Resolution failures are returned in-band as an error
  assistant message with the failure text. Fetching with options forwards the signal and response
  callback; real adapters without `fetchDeferred`/`cancelDeferred` report
  `Provider <provider> does not support deferred responses`.

Fixture `faux_provider_contracts` covers submit/poll/fetch, pollAfterMs in the handle, cached final
message and usage, deferred fetch/cancel counters, failed resolution in-band, cancellation state
and cancelled fetch error.

## Faux test provider {#faux} (`AI-026`)

The faux provider is a deterministic test provider (`api` default random `faux:<ms>:<random>`,
`provider` default `faux`, model `faux-1` named `Faux Model`, base URL `http://localhost:0`,
text+image input, 128000 context, 16384 max tokens, zero costs). Options customize api, provider,
models (`id`, optional name/reasoning/input/inputLimits/cost/contextWindow/maxTokens/rank/label),
deferred settings, `tokensPerSecond`, and `tokenSize` (`min`/`max`, default 3/5, clamped min>=1 and
max>=min; each chunk is `max(1, tokenSize*4)` characters).

Helpers produce plain assistant messages: `fauxText`, `fauxThinking`, `fauxToolCall(name,
arguments, {id?})` (id defaults random `tool:<ms>:<random>`), and `fauxAssistantMessage(content,
{stopReason="stop", deferred?, errorMessage?, responseId?, timestamp?})` with default usage/cost
zeroes. Returned messages rewrite `api`, `provider`, and `model` to the registration/request and
default missing timestamp/usage. Queued responses (`setResponses` replaces, `appendResponses`
adds, `getPendingResponseCount`) are consumed in order; an empty queue yields an error assistant
message `No more faux responses queued`. Response steps are a prebuilt message or (async) factory
`(context, options, state, model)`; factory throws become error events/messages `boom` with no
start event. `state` exposes `callCount` (incremented per stream attempt) and
`deferredFetchCount`.

Usage estimation: serialized prompt messages are joined with blank lines as
`<role>:<text>` where content blocks join with `
` (`image` → `[image:<mimeType>:<data.length>]`,
assistant tool calls → `<name>:<json arguments>`, tool result starts with its toolName, system
message includes current text plus `tool-:<json>` / `tool+:<json>` deltas); `input =
ceil(length/4)`, `output = ceil(assistantContentToText(content).length/4)`. With a `sessionId` and
cache retention other than `none`, prompt caching is simulated per session: previous prompt text
is compared message-by-message then character-by-character to the first difference; `cacheRead =
ceil(commonPrefixChars/4)`, `cacheWrite = promptTokens - cacheRead`, `input = 0`, and the new prompt
replaces the cached prompt. Without sessionId or with retention `none`, input is the full prompt
and cache counters are zero.

Streaming emits `start` with pending partial, then per block: thinking (`thinking_start`,
`thinking_delta` chunks, `thinking_end`), text (`text_start`, deltas, `text_end`), tool call
(`toolcall_start`, `toolcall_delta` chunks of `JSON.stringify(arguments)` with progressively parsed
partial arguments, `toolcall_end` with authoritative block). `done` carries the final message;
terminal `stopReason` `error`/`aborted` emits `error` with the message; `stopReason:"pending"`
throws and becomes error `Faux response ended without a stop reason`. Cancellation before start
emits only an `error` reason `aborted`; cancellation mid-stream stops at the next chunk boundary
with error reason `aborted` and no block end event. Terminal messages carry `durationMs` when their
timestamp does not predate the stream.

Fixture `faux_provider_contracts` covers helpers, model defaults/options, api/provider/model
rewriting, queue order/replacement/append/exhaustion, async/throw factories, pending/error/aborted
stops, usage estimation with system prompt/tools/images/prior assistant/tool result, per-session
prefix caching and retention none, fixed-size event ordering, abort before/mid stream, and the
deferred responses above.

## Other pending provider areas

Provider error normalization, retry classification and timeout/abort handling are specified along
with fixtures in `spec/retries.md`. Cache retention markers, warming policy and usage entries are
specified in `spec/caching.md`. Image/classifier models (`AI-023`) remain tracked by their open
matrix row.
