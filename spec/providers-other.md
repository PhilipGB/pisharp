# Other provider APIs

Matrix: AI-012..AI-016. Fixtures: `google_basic`, `google_thinking`, `google_tools`,
`google_error` (Google Generative AI); `pi_messages_basic`, `pi_messages_tools`,
`pi_messages_error`; `mistral_basic`, `mistral_tools`, `mistral_error`.
Google Vertex/Interactions, Bedrock and Codex/Azure transports remain pending.

## Google Generative AI (`AI-012`)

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
body (or raw body). (`AI-012` covers Google Generative AI; Vertex pending.)

## Pi Messages (`AI-016`)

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

## Mistral Conversations (`AI-015`)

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

## Google Interactions, Vertex, Bedrock (`AI-012`, `AI-013`, `AI-014`)

Pending implementation.
