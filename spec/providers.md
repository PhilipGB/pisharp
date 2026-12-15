# Model registry, resolution and provider configuration

Matrix: AI-001..AI-004, AI-017..AI-026. Fixtures: `cli_list_models`, `cli_list_models_search`,
`config_models_extended`, `config_models_command_auth`, `cli_model_resolution`,
`cli_model_defaults`, provider fixtures (request/response/usage/cost/errors), `config_resources`.

## Registry and catalog (`AI-001`)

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

## Message transformation (`AI-017`) and tools (`AI-025`)

Provider adapters transform messages through shared `Transcript.TransformMessages`: images are
replaced by placeholders when the model lacks image input; thinking blocks from other
models/providers are dropped unless signed/redacted; same-model text/tool calls replay with
signatures; foreign tool call ids normalize per provider (OpenAI <=40 chars/`|` mapping, Responses
`fc_` item ids, Mistral 9-char hash, Google normalized ids for ID-requiring models); orphaned tool
calls receive synthetic error results; errored/aborted assistant messages are dropped from replay;
system messages mid-tool-call are held until results. Tool schemas convert to provider-specific
function declarations honoring `constrainedSampling` strict/grammar support.

## Usage and cost (`AI-018`)

Usage objects carry `input`, `output`, `cacheRead`, `cacheWrite`, optional `cacheWrite1h`,
`reasoning`, `imageOutput`, `totalTokens`, and `cost` (`input`,`output`,`cacheRead`,`cacheWrite`,
`total`, `totalFromProvider`). Local cost uses IEEE double per-million rates with optional cost
tiers matched by `inputTokensAbove` against `input + cacheRead + cacheWrite`; cache write 1h bills
`inputRate * 2`; image output tokens use `imageOutput` rate; `total` is the sum of components and
`totalFromProvider` is false for locally computed costs. Fixtures `provider_reasoning_usage`,
`config_models_extended`, `anthropic_*`.

## Errors, retries, deferred, faux, identity, caching

Provider error normalization, retry classification and timeout/abort handling are specified along
with fixtures in `spec/retries.md`; identity headers in provider docs. Deferred responses
(`AI-022`), faux provider (`AI-026`), image/classifier models (`AI-023`), and cache warming
(`AI-020`) remain pending implementation.
