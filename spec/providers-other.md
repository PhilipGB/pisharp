# Other provider APIs

Matrix: AI-012..AI-016. Fixtures: `google_basic`, `google_thinking`, `google_tools`,
`google_error` (Google Generative AI); `google_vertex_basic`, `google_vertex_tools`,
`google_vertex_error`, `google_vertex_baseurl` (Google Vertex); `google_interactions_basic`,
`google_interactions_tools`, `google_interactions_error` (Google Interactions);
`pi_messages_basic`, `pi_messages_tools`, `pi_messages_error`; `mistral_basic`,
`mistral_tools`, `mistral_error`; Amazon Bedrock (`AI-014`: `bedrock_basic`, `bedrock_bearer`,
`bedrock_error`) is Verified.

## Google Generative AI {#google} (`AI-012`)

`api: "google-generative-ai"` posts JSON to
`<baseUrl>/models/<modelId>:streamGenerateContent?alt=sse` with headers: user-agent identity,
`x-goog-api-client: google-genai-sdk/3.6.1 gl-<runtime>/<version>` (runtime normalized in
conformance), `x-goog-api-key: <apiKey>`, `content-type: application/json`, `accept: */*`,
model/option headers. Request body:
- `contents`: after collapsing system messages and dropping the leading system message, replay
  transformed messages: user text/image `parts` (`{text}` / `{inlineData:{mimeType,data}}`);
  assistant (`role:"model"`) text/thinking/functionCall parts preserving valid same-model
  `thoughtSignature` (base64 length multiple of 4) and thought blocks; tool results become
  `functionResponse` parts (`{name, response:{output}|{error}, id?}`) merged into consecutive user
  function-response turns; images for Gemini <3 become a separate user message
  `"Tool result image:"`; tool call IDs normalized and required for Claude/gpt-oss/Gemini >=3.
- `systemInstruction: {role:"user", parts:[{text: getSystemMessageText(leadingSystem)}]}` when
  non-empty.
- `generationConfig`: temperature, `maxOutputTokens`, and `thinkingConfig` when the model
  supports reasoning: enabled -> `{includeThoughts:true, thinkingBudget}` (budgets: 2.5-pro
  128/2048/8192/32768, 2.5-flash-lite 512/2048/8192/24576, 2.5-flash 128/2048/8192/24576,
  other -1; xhigh uses high) or `{includeThoughts:true, thinkingLevel}` for Gemini 3/4,
  flash-latest, Gemma 4; disabled -> `{thinkingBudget:0}` or mapped denied level.
- `tools: [{functionDeclarations:[{name,description,parametersJsonSchema}]}]` (strict schema
  conversion when supported; `const` string/number rewritten to single-value `enum`), plus
  `toolConfig.functionCallingConfig.mode` (`NONE`, `ANY`, `VALIDATED` when any prefer-strict tool
  and strict supported, else `AUTO` for toolChoice).

Streaming: each SSE data chunk is a GenerateContentResponse; `promptFeedback.blockReason`
formats prompt block errors; first `responseId` retained. Candidate parts: `text` accumulates
into text/thinking blocks (switching type emits end/start; `thought:true` = thinking;
`thoughtSignature` retained as block signature), deltas emitted; `functionCall` closes current
block and appends toolCall block (provided id or `<name>_<now>_<counter>` for missing/duplicate)
emitting toolcall_start, toolcall_delta with JSON args, toolcall_end. FinishReason mapping:
STOP->stop, MAX_TOKENS/CONTINUATION->length, other->error; if any toolCall and stop -> toolUse.
UsageMetadata maps input=prompt-cached, output=candidates+thoughts, cacheRead=cached,
reasoning=thoughts, totalTokens; local cost calculated. Usage updates apply before events of that
chunk (event partial snapshots reflect the chunk's usage). Missing finish reason throws
`Google stream ended without a finish reason after receiving N chunk(s)` or prompt block error;
provider error finish throws `Provider stopped with: <reason>`; HTTP error message is compact JSON
body (or raw body). (`AI-012` covers Google Generative AI and Google Vertex.)

## Pi Messages {#pi-messages} (`AI-016`)

`api: "pi-messages"` posts JSON to `<baseUrl>/messages` with headers user-agent identity,
`authorization: Bearer <key>`, `accept: text/event-stream`, `content-type: application/json`
(model/option headers not added). Body: `{model, context:{messages: <agent transcript>},
options:{temperature?,maxTokens?,reasoning?,cacheRetention?,sessionId?,toolChoice?}}` where
undefined option fields are omitted; cacheRetention maps unset to only the legacy
`PI_CACHE_RETENTION=long` opt-in. SSE data lines (ignoring empty and `[DONE]`) are pi-messages
events passed to the converter: `start`; `text_start/delta/end`; `thinking_start/delta/end`
(contentSignature, redacted); `toolcall_start/delta/end` (arguments streamed, invalid
contentIndex rejects with `Invalid contentIndex <json> in pi-messages <type> event`);
`done {reason,usage,responseId?,responseModel?,providerThinkingLevel?,rewrite?}`;
`error {reason,usage,errorMessage?,...}`. Partial assistant blocks update by contentIndex and emit
corresponding message updates; done/error finalize stopReason/usage/metadata and diagnostics
(rewrite diagnostic). Stream without done/error fails with
`<provider> stream ended without a terminal event`. HTTP errors format
`<status> <statusText>: <message or raw body>[ (<code>)]` and attach a
`pi_messages_response_failure` diagnostic with details (`version:1`, provider, model, url, status,
statusText, parsed error or truncated raw body, timestampMs) and error name
`PiMessagesResponseError`. Fixtures cover text, thinking/tool roundtrip and diagnostics.

## Mistral Conversations {#mistral} (`AI-015`)

`api: "mistral-conversations"` posts wire payload to
`<baseUrl pathname trimmed>/v1/chat/completions` (e.g. baseUrl `.../v1` -> `/v1/v1/chat/completions`)
with headers user-agent identity, `accept: text/event-stream`, `authorization: Bearer <key>`,
`content-type: application/json`, model/option header overrides, and `x-affinity: <sessionId>`
when cache retention is not `none`, sessionId exists and no explicit x-affinity header override.

Wire payload remaps camelCase keys to snake_case (`max_tokens`, `tool_choice`, `prompt_mode`,
`reasoning_effort`, `prompt_cache_key`, messages `tool_calls`/`tool_call_id`, image chunks
`image_url`). Messages: system (full prompt first, rendered updates later), user string or chunk
array (text + image_url), assistant `{role:"assistant",prefix:false,content?,tool_calls?}` with
non-empty text/thinking content parts and tool calls (id, type function, function name/arguments
JSON, index 0), tool messages with `tool_call_id`, `name`, content `[text, image_url...]` where
tool text prefixes `[tool error] ` and image/no-output fallbacks apply. Tools are
`{type:"function",function:{name,description,parameters,strict}}` with `strict` from compat
supportsStrictMode (default false); maxTokens clamped to context; reasoning fields
(`reasoning_effort` from thinkingLevelMap or `prompt_mode:"reasoning"` when map absent).
Tool call IDs normalize to 9 alphanumeric characters via shortHash with collision suffixes.

SSE chunks: `[DONE]` or JSON `{id?,usage?,choices:[{finish_reason?,delta:{content?,tool_calls?}}]}`;
invalid event throws `Invalid Mistral streaming event`. responseId retained from first id; usage
maps prompt/completion/cached tokens (`prompt_tokens_details`/camel variants/num_cached_tokens),
local cost; content string or chunks (`text`, `thinking` array) switch/append text/thinking blocks
with start/delta events (empty deltas skipped); tool_calls open blocks by index/callId with
toolcall_start/delta and close at stream end with parsed arguments (`toolcall_end`). Finish reason
map: stop->stop, length/model_length->length, tool_calls->toolUse, other->error
`Provider stopped with: <reason>`. Missing finish reason throws
`Mistral stream ended without a finish reason`. HTTP errors format
`Mistral API error (<status>): <trimmed body truncated to 4000 chars>` or statusText when body
empty. Fixtures cover text, tools and HTTP error.

## Google Vertex (`AI-012`)

`api: "google-vertex"` shares the Google message/tool/thinking conversion and
GenerateContentResponse SSE parsing with Google Generative AI. Request body keys match
`contents`, `systemInstruction`, `generationConfig`, `tools`, `toolConfig`. API key resolution
treats empty, `gcp-vertex-credentials`, `ambient` or `<...>` placeholders as no API key and then
requires `GOOGLE_CLOUD_PROJECT`/`GCLOUD_PROJECT` (error
`Vertex AI requires a project ID. Set GOOGLE_CLOUD_PROJECT/GCLOUD_PROJECT or pass project in options.`)
and `GOOGLE_CLOUD_LOCATION` (error
`Vertex AI requires a location. Set GOOGLE_CLOUD_LOCATION or pass location in options.`).

URL resolution: a custom `baseUrl` not containing `{location}` keeps its path; when any path segment
matches `v<digits>[beta<digits>]` the model endpoint is
`<baseUrl>/publishers/google/models/<id>:streamGenerateContent?alt=sse`, otherwise `/v1` is inserted
before `publishers/...`. Default `https://{location}-aiplatform.googleapis.com` resolves to
`https://<location>-aiplatform.googleapis.com/v1/projects/<project>/locations/<location>/publishers/google/models/<id>:streamGenerateContent?alt=sse`.
Headers include user-agent, `x-goog-api-client: google-genai-sdk/3.6.1 ...`, `content-type: application/json`,
`x-goog-api-key: <key>` when using an API key, and `accept: */*`. Differences from Google
Generative AI: prompt-block errors use `Google Vertex prompt blocked: ...`, missing-finish errors
use `Google Vertex stream ended without a finish reason after receiving N chunk(s)`. Fixtures cover
basic thinking streaming, tool roundtrip, HTTP error, and base URL path (`google_vertex_*`).

## Google Interactions {#google-interactions} (`AI-013`)

`api: "google-interactions"` requires an `Authorization` header in resolved request headers (else
`No credentials for provider: <provider>`), then posts the built request JSON to
`<baseUrl>/interactions:createPerUserQuota` with headers identity user-agent, `accept:
text/event-stream`, `content-type: application/json`, model headers and resolved auth headers.

Request: `model`, `store:false`, `stream:true`, optional `system_instruction` (collapsed leading
system prompt, sanitized), `tools` as `{type:"function",name,description,parameters}` when current
tools exist, optional `generation_config` with `thinking_level` + `thinking_summaries:"auto"` when
reasoning is enabled and clamped level is not off, `max_output_tokens` (maxTokens), and
`tool_choice` when tools exist and tool choice is set. `input` is a step list after
transformMessages without the initial system message:
- user content -> `{type:"user_input",content:[{type:"text",text}|{type:"image",mime_type,data}]}`
  (omitted when empty);
- assistant -> thinking blocks become `thought` steps (signature retained; non-empty trimmed
  thinking becomes `summary:[{type:"text",text}]`), empty text skipped, consecutive text blocks
  merge into one `model_output` step; toolCall blocks insert
  `{type:"thought",signature:"skip_thought_signature_validator"}` if no signed thinking preceded
  them in the message, then `{type:"function_call",id,name,arguments}`;
- toolResult -> `{type:"function_result",call_id,name,result,is_error?}` where result is sanitized
  text or an array of text/image parts when images exist.

SSE events are JSON data records (`[DONE]` ignored): `step.start` opens thinking/model_output/
function_call blocks keyed by index and emits start events; `step.delta` handles `text` (text_delta),
`thought_summary.content.text` (thinking_delta, empty ignored), `thought_signature` (append
thinkingSignature), and `arguments_delta` (append raw args, emit toolcall_delta with parsed partial
arguments object); `step.stop` emits text_end/thinking_end/toolcall_end (toolcall_end parses final
arguments and sets `argumentsError` when malformed); `interaction.completed` sets responseId and
usage `{input: total_input_tokens-cached, output: total_output_tokens+thought,
cacheRead: total_cached_tokens, reasoning: total_thought_tokens, totalTokens: total_tokens}` and
records status mapping `completed->stop`, `requires_action->toolUse`, `incomplete->length`, other
statuses fail with `Interaction ended with status <status>`; `error` throws its error message
(default `Google stream error`). Stream EOF before completion fails with
`Google stream ended before interaction.completed`.

HTTP error classification combines `<status> <Google message> [hint]`: 401 and 403 insufficient
scope hint `Run /login to sign in again.`; 400 unsupported-per-user-quota or 429 zero-limit/upgrade
without retry time is final with `<model> is not available on the Google AI Ultra plan. Choose
another model.`; 429 allowance (monthly text, explicit quota violations, sanitized rate-limit text,
or retry-after >= 300s) is final with reset-duration hint (`Xd Yh`/`Xh Ym`/`Xm`) or
`Monthly Google AI Ultra allowance reached... Use a Gemini API key until then. Learn more: https://ai.dev/connect`;
other 429 is retryable; 402/403 hint upgrade at `https://ai.dev/ultra`; 403 service disabled/unauthorized
client hint plan unavailable. Fixtures cover basic thinking/text streaming, tool roundtrip, and 401
error (`google_interactions_*`).

## Amazon Bedrock {#bedrock} (`AI-014`)

`api: "bedrock-converse-stream"` posts Converse Stream JSON to
`<baseUrl>/model/<url-encoded-model-id>/converse-stream` with `content-type: application/json`.
Region resolution prefers an inference-profile ARN embedded region, then
`AWS_REGION`/`AWS_DEFAULT_REGION` or explicit stored env, then a standard bedrock-runtime hostname's
region, then `us-east-1`; non-standard custom endpoints are used as given. Authentication uses HTTP
bearer (`Authorization: Bearer <token>`) when a Bedrock bearer token/API key is available and
`AWS_BEDROCK_SKIP_AUTH != 1`; otherwise SigV4 (`AWS4-HMAC-SHA256`, region/bedrock service,
`x-amz-date`, `x-amz-content-sha256`, `x-amz-user-agent`, optional session token) with
`AWS_ACCESS_KEY_ID`/`AWS_SECRET_ACCESS_KEY` or dummy credentials when `AWS_BEDROCK_SKIP_AUTH=1`.
AWS SDK middleware headers (`amz-sdk-request: attempt=1; max=3`, invocation id) are present.

The request converts collapsed transcripts into `system`/`messages`/`toolConfig`/`inferenceConfig`/
`additionalModelRequestFields`: system text plus cache point for prompt-cache-capable Claude models;
user text/image blocks, assistant text/thinking/toolUse blocks, merged toolResult user turns
(Claude error-result images split after results), and last-user cache point; tools with strict
schema conversion when `compat.supportsStrictMode`; maxTokens/temperature; and reasoning fields
(Claude adaptive/enabled thinking budgets/display/interleaved beta, GPT reasoning effort, GPT-OSS
effort, flat reasoning_effort for other families). Responses are AWS eventstream frames
(length-prefixed, prelude/message CRC32 validated, headers `:message-type`, `:event-type`,
`:exception-type`): messageStart, contentBlockStart (toolUse), contentBlockDelta (text, toolUse
partial JSON, reasoning text/signature/redacted base64), contentBlockStop emitting text/thinking/
toolcall end, messageStop mapping (end_turn/stop_sequence->stop, max_tokens/
model_context_window_exceeded->length, tool_use->toolUse, other->error with
`Provider stopped with: <reason>`), and metadata usage/cache accounting including 1h cache details
and local cost calculation. Streaming exceptions and HTTP `/x-amzn-errortype` errors format with
human prefixes (Internal server error, Model stream error, Validation error, Throttling error,
Service unavailable), data-retention docs hint when relevant, and `bedrock_response_failure`
diagnostics with status/errorCode/requestId when available. Fixtures `bedrock_basic`,
`bedrock_bearer`, `bedrock_error` cover body conversion, SigV4/bearer headers, eventstream parsing,
usage accounting and error diagnostics.
