# Anthropic Messages provider

Matrix: `AI-010`, `AI-011`. Fixtures: `anthropic_basic`, `anthropic_tool_use`,
`anthropic_thinking`, `anthropic_cache_long`, `anthropic_http_error`, `anthropic_strict_tools`.

`api: "anthropic-messages"` sends requests to `<baseUrl>/v1/messages?beta=true` with SSE response
streaming. The contract below covers request construction and streaming/response parsing.

## Request {#request} (`AI-010`)

### Authentication and headers

- Resolve the API key from request options, `auth.json`, `models.json`, or environment according
  to `spec/auth.md`. A request fails with `No API key for provider: <provider>` when neither an
  API key nor an auth header (`authorization`, `x-api-key`, `cf-aig-authorization`) is present.
- A key containing `sk-ant-oat` is treated as an OAuth token: send
  `Authorization: Bearer <token>`, `anthropic-dangerous-direct-browser-access: true`,
  `user-agent: claude-cli/2.1.322`, `x-app: cli`, `accept: application/json`; do not send
  `x-api-key`. Tool names are round-tripped through the Claude Code tool-name table for OAuth
  requests.
- API-key requests send identity headers for the target provider plus
  `accept: application/json`, `anthropic-dangerous-direct-browser-access: true`,
  `anthropic-version: 2023-06-01` (unless overridden), `x-api-key: <key>` unless an auth header is
  already present, `content-type: application/json`, and custom provider/model/option headers.
  OpenRouter affinity adds `x-session-id: <sessionId>` (or `x-session-affinity`) when cache
  retention is not `none` and compat asks for session affinity.
- `anthropic-beta` joins required beta feature flags in the provider's defined order (`interleaved-thinking-2025-05-14`
  for relevant thinking/models, plus any feature gates for tool use, fine-grained streaming,
  context management, message threads, or strict tools).

### System prompt and cache control

- Collapse system messages into the leading system prompt according to `spec/messages.md`, then
  wrap non-empty text in Anthropic text blocks. For OAuth, the first system block is
  `You are Claude Code, Anthropic's official CLI for Claude.`
- Cache retention resolves `none` / `short` / `long` (explicit option or env `long` opt-in). For
  retention other than `none`, attach `cache_control: {type:"ephemeral"}` to the system prompt
  text block and to the final cacheable tool definition / message content block; `long` adds
  `ttl:"1h"` when the model compat allows long retention. `none` omits all cache markers.
- `cache_control` placement for tools is controlled by compat
  `supportsCacheControlOnTools`; message breakpoints are attached to the last cacheable content
  according to the shared caching rules in `spec/caching.md`.

### Messages and tools

- Convert coding-agent messages to LLM messages first (custom/branch/compaction/system roles per
  `spec/messages.md`), then apply shared message transformation (`spec/providers.md`): drop
  foreign thinking, normalize tool-call ids, omit errored/aborted assistant turns, synthesize
  error results for orphaned tool calls. Mid-conversation system messages are collapsed unless
  compat `supportsMidConvoSystemMessages` is true.
- `messages` contains user/assistant turns with content blocks: user text/image blocks (base64
  image sources with media type), assistant text, thinking (`thinking` + `signature`; redacted
  blocks replay as `redacted_thinking` with stored signature data), and `tool_use` blocks with
  id/name/input. Tool results become `tool_result` blocks with `tool_use_id`, content text/image
  blocks, and `is_error:true` when the result is an error; consecutive tool results for the same
  user turn are grouped into one user message. Assistant messages from another model drop
  unsigned thinking; same-model thinking preserves signatures (`allowEmptySignature` compat may
  permit an empty signature).
- Tools are converted to `{name, description, input_schema}`. Strict mode is enabled only when
  compat `supportsStrictTools` is true; `constrainedSampling` resolution and Anthropic strict
  schema conversion follow `spec/providers.md#tools`, emitting `strict:true` where supported.
- Request fields: `model`, `messages`, `max_tokens` (clamped to context window minus estimated
  input tokens; minimum 1), `stream:true`, optional `system` block array, `temperature` (only
  when thinking is disabled and compat `supportsTemperature` allows), `tools`, `tool_choice`,
  `metadata` (`user_id` passthrough), `fallbacks` when compat `allowedFallbackModels` is set, and
  thinking configuration:
  - reasoning disabled: no thinking field;
  - standard thinking: `thinking:{type:"enabled", budget_tokens:<budget>, display:"summarized"}`
    with budgets `minimal=1024`, `low=2048`, `medium=8192`, `high=16384` (default 8192); `xhigh`
    and `max` map to high; explicit thinking budgets override; `max_tokens` is adjusted to fit
    budget plus 1024 reserve and clamped to the model context;
  - adaptive compat (`forceAdaptiveThinking` or `supportsMidConvoEffort`):
    `thinking:{type:"adaptive", display:..., [block_binding when mid-convo effort]}` plus
    `output_config:{effort:<mapped level>}`; mid-convo effort forces effort `low` and supports
    block-binding prefix mismatch behavior `drop_block`.

### Model-specific compat defaults

- By default: eager tool input streaming, long cache retention, cache control on tools,
  temperature, mid-convo system/tool/effort disabled, message threads enabled only for
  `api.anthropic.com` base URLs, strict tools disabled, OpenRouter session affinity only for
  OpenRouter hosts. All keys are overridable through provider/model `compat` (`supports*`,
  `sendSessionAffinityHeaders`, `sessionAffinityFormat`, `allowEmptySignature`,
  `forceAdaptiveThinking`, `allowedFallbackModels`).
- Fixtures `anthropic_basic`, `anthropic_tool_use`, `anthropic_thinking`,
  `anthropic_cache_long`, `anthropic_strict_tools` assert exact outbound JSON and headers.

## Response {#response} (`AI-011`)

Responses are SSE `data:` records parsed in order; malformed JSON events are ignored, while an
SSE `error` event throws its `error.message` (or JSON text).

- `message_start`: retain `responseId` (`message.id`), `responseModel` when it differs from the
  requested model, and usage from `message.usage`: `input=input_tokens`,
  `output=output_tokens`, `cacheRead=cache_read_input_tokens`,
  `cacheWrite=cache_creation_input_tokens`, `cacheWrite1h=cache_creation.ephemeral_1h_input_tokens`
  (default 0). Local cost is calculated; `totalTokens = input + output + cacheRead + cacheWrite`.
- `content_block_start` at `index`: open one content block by type and emit its start event with
  the new `contentIndex`:
  - `text` -> text block and `text_start`;
  - `thinking` -> thinking block (`thinking`, `thinkingSignature` from `signature`) and
    `thinking_start`;
  - `redacted_thinking` -> thinking block `{thinking:"[Reasoning redacted]",
    thinkingSignature:data, redacted:true}` and `thinking_start`;
  - `tool_use` -> toolCall block (`id`, `name` mapped back from OAuth Claude Code names, initial
    `arguments` from `input`) and `toolcall_start` including `id`/`toolName` on the wire event.
- `content_block_delta` at `index`:
  - `text_delta` appends `text`, emits `text_delta` with delta;
  - `thinking_delta` appends `thinking`, emits `thinking_delta`;
  - `input_json_delta` appends raw `partial_json`, updates partial arguments by tolerant JSON
    parsing, emits `toolcall_delta` (including empty deltas) with raw delta;
  - `signature_delta` appends `signature` to `thinkingSignature`.
- `content_block_stop` emits `text_end`/`thinking_end` with authoritative content, or
  `toolcall_end` with parsed final tool call arguments (`argumentsError` when the accumulated
  arguments text is not a JSON object).
- `message_delta`: maps `delta.stop_reason`: `end_turn`/`stop_sequence`/`pause_turn` -> `stop`,
  `max_tokens`/`model_context_window_exceeded` -> `length`, `tool_use` -> `toolUse`,
  `refusal`/`error`/unknown -> `error` with provider error text; stores `rawStopReason`; updates
  usage fields when present (`thinking_tokens` -> `reasoning`) and recalculates cost.
- Stream completion requires a stop reason; otherwise fail with
  `Anthropic stream ended without a stop reason`. A final `aborted`/`error` stop reason throws
  its `errorMessage` (or `An unknown error occurred`). On success emit `done` with final message.
- HTTP errors format the body as `<status> <compact JSON>` when JSON, `<status> <trimmed body>`
  when non-JSON, or `<status> status code (no body)` when empty; the error message is surfaced in
  the error event/final message. Connection errors and aborts use the shared provider error
  normalization (`Request was aborted` on cancellation). Fixtures `anthropic_http_error`,
  `anthropic_thinking`, `anthropic_tool_use`.
