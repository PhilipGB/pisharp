# OpenAI-compatible providers

Matrix: AI-005..AI-009. Fixtures: provider_* (completions), `openai_responses_basic`,
`openai_responses_tool_roundtrip`, `openai_responses_reasoning`, `openai_responses_error`.
Azure OpenAI (AI-008) and Codex transport (AI-009) remain pending.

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

## Azure OpenAI and Codex {#azure}

Pending implementation: Azure Responses/Completions URL/deployment/API-version configuration and
Codex Responses transport (SSE/WebSocket/cached, auth headers). (`AI-008`, `AI-009`)
