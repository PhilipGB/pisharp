# OpenAI-compatible providers

Matrix: AI-005..AI-009. Fixtures: provider_* (completions), `openai_responses_basic`,
`openai_responses_tool_roundtrip`, `openai_responses_reasoning`, `openai_responses_error`.
Azure OpenAI (`AI-008`) and Codex Responses transport (`AI-009`: `openai_codex_basic`,
`openai_codex_error`) are Verified.

## Chat Completions request {#completions-request}

`api: "openai-completions"` posts JSON to `<baseUrl>/chat/completions` with headers including
`User-Agent: pi/<version> (<platform>; <runtime>; <arch>)`, `Authorization: Bearer <key>` unless
a header already supplies auth, `Content-Type: application/json`, `Accept: application/json`,
`Accept-Language: *`, `Sec-Fetch-Mode: cors`, provider identity headers (OpenRouter
`HTTP-Referer`, `X-OpenRouter-Title`, `X-OpenRouter-Categories`; NVIDIA
`X-BILLING-INVOKE-ORIGIN`; OpenCode `x-opencode-client`), `models.json` provider/model headers
and auth headers. Compat flags from provider/model `compat` override defaults resolved per
provider/base URL (store, developer role, reasoning effort, max token field, tool/result
requirements, thinking format, strict/grammar tools, mid-conversation system/tools, cache control,
session affinity, long cache retention, prompt cache key mode).

Request fields: `model`, `messages` (system/developer prompt, transformed history including
assistant tool calls and `tool` results, images as `image_url` data URLs), `stream:true`,
`stream_options:{include_usage:true}` when supported, `store:false` when supported, max token
field (`max_completion_tokens` or `max_tokens`) clamped to the context window with safety margin,
temperature/tool_choice/sampling params, `tools` converted from current transcript tools, and
reasoning fields for reasoning models (`reasoning_effort`, `thinking`, `enable_thinking`,
`reasoning`, thinking budget fields). `prompt_cache_key`/`prompt_cache_retention`/session affinity
headers follow cache retention (`short` default, `long`, `none`); cacheRetention `none` disables
cache routing headers/keys. (`AI-005`)

## Chat Completions response {#completions-response}

SSE `data:` records (and `[DONE]`) are parsed in order. Events emitted: `start` with pending
assistant message; `thinking_start/delta/end` for reasoning fields (`reasoning_content`,
`reasoning`, `reasoning_text`), `text_start/delta/end` for content deltas, `toolcall_start/delta/end`
for `tool_calls`/custom tool deltas (empty deltas still emit `toolcall_delta`), then `done` with
`reason` and final message. Finish reasons map: stop/end->stop, length->length,
function_call/tool_calls->toolUse, content_filter/network_error/unknown->error with
`Provider finish_reason: <reason>`; missing finish reason fails unless compat allows inference.
Usage parses `prompt_tokens`, `completion_tokens`, cached/cache_write/reasoning details; input is
`prompt - cached - cache_write`; total is sum of components; local cost is calculated (tiers,
cache write 1h, image output; `totalFromProvider:false`). Stream errors and HTTP errors become error
events/final messages with the formatted provider error message. (`AI-006`)

## Responses API {#responses}

`api: "openai-responses"` posts JSON to `<baseUrl>/responses`. Headers: user-agent, optional
identity/model/option headers, `Authorization: Bearer`, `Content-Type: application/json`,
`Accept: application/json`; when cache retention is not `none` and a session id exists, adds
`session-id` and `x-client-request-id` (or `x-session-id` for OpenRouter affinity format).

Body: `model`, `input`, `stream:true`, `store:false`, optional `prompt_cache_key` (clamped to 64
characters, disabled by `promptCacheKeyMode:disabled` or retention `none`), optional
`prompt_cache_retention:"24h"` for long retention, optional `prompt_cache_options`
(explicit cache mode), `max_output_tokens` (`max(maxTokens,16)` when supported and not a ChatGPT
sign-in token), optional temperature/tool_choice/sampling params, `tools` as
`{type:"function",name,description,parameters[,strict]}` (strict only when compat
supportsStrictMode, default false), and reasoning configuration for reasoning models:
`reasoning:{effort,summary:"auto"}` + `include:["reasoning.encrypted_content"]` when enabled;
otherwise `reasoning:{effort: offValue}` unless the model's thinkingLevelMap.off is null;
xAI always includes encrypted reasoning.

Input conversion: leading system message -> `{role: developer|system, content: promptText}`
(developer when reasoning and supportsDeveloperRole), later system messages -> rendered update;
user message -> `{role:"user",content:[input_text...|input_image detail auto]}`; assistant blocks:
thinking with `thinkingSignature` replays the stored response reasoning item, text blocks replay
`{type:"message",role:"assistant",content:[{type:"output_text",text,annotations:[]}],
status:"completed",id}` where id comes from `textSignature` JSON `{v:1,id,phase?}` or fallback
`msg_pi_<msgIndex>[_<textBlockIndex>]`; toolCall replays `function_call` with
`call_id` before `|`, optional `id` from after `|` when same model and starts with `fc_`,
`arguments` JSON string, status completed; toolResult replays `function_call_output` with text
output (`(no tool output)` / `(see attached image)` fallbacks; text+image array for image-capable
models). Tool call ids normalize non-alphanumeric to `_` and cap at 64 chars for foreign providers;
same-provider OpenAI-family ids preserve `callId|itemId` with `fc_` item prefix.
(`AI-007`)

Streaming events: `response.created` sets responseId; `response.output_item.added` creates
thinking/text/toolCall blocks emitting start events; reasoning summary/text deltas append thinking
and emit `thinking_delta` (`reasoning_summary_part.done` adds `\n\n`); `output_text`/`refusal`
deltas emit `text_delta`; function call argument deltas append/parse partial arguments and emit
`toolcall_delta`; `output_item.done` finalizes blocks with thinkingSignature / textSignature /
toolcall_end; completed/incomplete finalizes usage (input minus cached/cache_write, output,
reasoning), cost, rawStopReason `status[.incompleteReason]`, stopReason mapping (completed->stop,
incomplete max_output_tokens->length, other incomplete->error with
`Response incomplete: <reason>` or `Response incomplete without a provider reason`), converts stop
to toolUse when tool calls exist. `response.failed`/`error` events throw provider error text;
stream without terminal event or with unfinished tool call fails; HTTP error status uses
`<Provider> API error (<status>): <body>` (provider "openai" displays "OpenAI"). (`AI-007`)

## Azure OpenAI {#azure} (`AI-008`)

Azure models resolve per request because one resource serves all models. Base URL precedence:
`AZURE_OPENAI_BASE_URL` (trimmed) > `AZURE_OPENAI_RESOURCE_NAME` ->
`https://<resource>.openai.azure.com/openai/v1` > `model.baseUrl`; missing all throws
`Azure OpenAI base URL is required. Set AZURE_OPENAI_BASE_URL or AZURE_OPENAI_RESOURCE_NAME, or pass azureBaseUrl, azureResourceName, or model.baseUrl.`
Hosts ending `.openai.azure.com`, `.cognitiveservices.azure.com` or `.ai.azure.com` with empty or
`/openai` or `/openai/v1/responses` paths normalize to `/openai/v1`; other URLs keep their path.
Deployment name precedence: explicit option > `AZURE_OPENAI_DEPLOYMENT_NAME_MAP` comma-separated
`modelId=deployment` entries (first matching model id) > model id. API version is
`AZURE_OPENAI_API_VERSION` or `v1`.

- `azure-openai-responses`: sends `POST <baseUrl>/responses?api-version=<version>` with header
  `api-key: <key>` (not `Authorization`) and no session-affinity headers; payload `model` is the
  deployment name. Strict tool mode defaults on (`compat.supportsStrictMode` may disable it) and
  strict schemas convert every object property to `required`, set `additionalProperties:false`,
  and wrap non-nullable optional properties in `anyOf:[schema,{type:"null"}]`; `strict` is emitted
  on each function tool (`true` when constrained json_schema sampling or strict conversion).
  Errors use prefix `Azure OpenAI API error (<status>): <body>`; stream-end errors say
  `Azure OpenAI Responses stream ended ...`. Fixtures `azure_responses_basic`,
  `azure_completions_basic`.
- `openai-completions` under provider `azure`: resolves base URL and deployment with the same
  rules, sends the deployment as payload `model` while preserving catalog id in messages, and
  otherwise uses standard Chat Completions headers (`Authorization: Bearer`). Missing API key
  fails before starting a stream with `No API key found for azure.` and login guidance using
  `<packageDir>/docs/providers.md` and `models.md` (`azure_missing_key`).

## Codex Responses {#codex} (`AI-009`)

`api: "openai-codex-responses"` uses the ChatGPT Codex backend. Base URL resolves to `<base>/codex/responses`
(`/codex` suffix appends `/responses`; trailing slashes trimmed; default `https://chatgpt.com/backend-api`).
The bearer access token is a JWT whose `https://api.openai.com/auth.chatgpt_account_id` claim supplies the
`chatgpt-account-id` header; a token without the account claim fails with `Failed to extract accountId from token`.
Headers: `originator: pi`, identity user-agent/attribution headers, model and caller headers, then `Authorization:
Bearer <token>`, `chatgpt-account-id`, `OpenAI-Beta: responses=experimental`, `accept: text/event-stream`,
`content-type: application/json`, and when cache retention is not `none` and a session exists, clamped 64-character
`session-id` and `x-client-request-id`. Request body is compact JSON compressed with zstd level 3 when `libzstd` is
available (`content-encoding: zstd`), otherwise plain JSON: `model`, `store:false`, `stream:true`, Responses `input`,
`text:{verbosity:"low"}`, `include:["reasoning.encrypted_content"]`, `prompt_cache_key`, `tool_choice` (default
`auto`), `parallel_tool_calls:true`, `max_output_tokens` clamped to at least 16, temperature, function/custom tools with
strict schema conversion where supported, and reasoning effort/summary mapped through `thinkingLevelMap` (off mapped to
`none` or the model's off value). Streaming consumes Responses SSE events, treating `response.done` as completed,
normalizing Codex response status, carrying `end_turn` when provided, mapping `error` events to `Codex error: ...` and
`response.failed` to the provider message. HTTP errors parse `{error:{code,message,plan_type,resets_at}}`, including the
ChatGPT usage-limit friendly message for 429/quota codes. Settings `transport` is forwarded to the provider (`sse`
available for deterministic transport tests). `openai_codex_basic` and `openai_codex_error` cover URL path, headers,
zstd body, account extraction and provider errors.
