# Retries and provider errors

Matrix: AGENT-008, AI-019. Fixtures: `provider_retry_success`, `provider_retry_nonretryable`, `rpc_retry_abort`, `compaction_retry`,
`provider_http_error_print`, `provider_http_error_json`, `anthropic_http_error`,
`openai_responses_error`, `google_error`, `mistral_error`, `pi_messages_error`.

## Retry classification and backoff

Settings `retry`: `{enabled=true, maxRetries=3, baseDelayMs=2000}`. A retryable provider error
message classification includes overloaded/rate-limit/5xx/transient-network/stream-interruption
classes (HTTP 429/529/5xx and matching text) while non-retryable quota/billing/limit errors are
excluded. When an assistant message ends
with `stopReason:"error"` and auto-retry is enabled, the run emits
`agent_end {willRetry:true}`, `auto_retry_start {attempt,maxAttempts,delayMs,errorMessage}`, omits
the failed attempt persistently via a `context_edit {targetId:<failed assistant entry>,
replacement:null}` and emits `entry_appended`, waits
`delayMs = baseDelayMs * 2^(attempt-1)`, rebuilds canonical context (the omitted attempt is not
replayed), emits a fresh `agent_start`/`turn_start`, and retries. Success emits
`auto_retry_end {success:true,attempt}` before `turn_end`/`agent_end`; exhausted retries emit
`auto_retry_end {success:false,attempt,finalError}` with no delay and finish the run.
`abort_retry` cancels the backoff wait, emits
`auto_retry_end {success:false,attempt,finalError:"Retry cancelled"}` before its response and
before `agent_settled`, and ends with `agent_end willRetry:true`.
`rpc_retry_abort` fixture covers delay 5000ms cancellation after attempt 1; `provider_retry_success`
covers 529 then success with baseDelayMs 1. `provider_retry_nonretryable` covers 429
`insufficient_quota`/billing errors classified as terminal (one request, error result, no retry).
The retryable classifier checks non-retryable limit patterns (usage/quota/
billing exclusions, provider code 1308, monthly allowance) first, then transient HTTP/status,
overload, rate-limit, network, stream-interruption and explicit-retry patterns with digit/word
boundaries. Exact accepted/rejected messages are fixture-locked (`provider_retry_*`,
`compaction_retry`, `rpc_retry_abort`). Summarization calls use the same retry budget/backoff: retryable errors
emit `summarization_retry_scheduled {attempt,maxAttempts,delayMs,errorMessage}`, sleep, emit
`summarization_retry_attempt_start {source:"compaction",reason}`, retry, and emit
`summarization_retry_finished` once when the loop ends; abort during sleep returns an aborted
response and also emits `summarization_retry_finished`. Fixture `compaction_retry`. Retry policy customization via `retry.provider` is specified below; provider timeout and
internal retry behavior are specified in the next section.

## Provider error formatting

- OpenAI-compatible Chat Completions HTTP errors: status/body normalized and surfaced as
  `<status>: <compact error JSON>` (e.g. `500: {"message":"server exploded"}`), and retryable
  classification uses that message.
- Anthropic HTTP errors: `<status> <compact body>` per anthropic client fixtures.
- OpenAI Responses: `<Provider> API error (<status>): <error body>` (`OpenAI` for provider
  `openai`, otherwise provider id).
- Google Generative AI: compact parsed JSON body for HTTP errors; stream errors use provider or
  stream error text (`Provider stopped with: <reason>`; stream without finish reason message).
- Mistral: `Mistral API error (<status>): <trimmed body truncated to 4000 chars>` or statusText
  when body empty.
- Pi Messages: `<status> <statusText>: <error message or body>[ (<code>)]` with diagnostic
  metadata on response failure.
- Aborted requests finalize assistant messages with `stopReason:"aborted"` and
  `errorMessage:"Request was aborted"`; timeouts/cancellation preserve partial output where
  available. Connection failures normalize the Node/undici cause wording per adapter:
  OpenAI Chat Completions, OpenAI Responses and Anthropic report
  `Connection error.: connect ECONNREFUSED <ip>:<port>` (or `getaddrinfo ENOTFOUND` for DNS);
  Google Generative AI reports `fetch failed: <cause>`; Mistral reports `fetch failed`.
  Fixtures `provider_connection_error_openai`, `provider_connection_error_responses`,
  `provider_connection_error_anthropic`, `provider_connection_error_google`,
  `provider_connection_error_mistral`.

## Provider request timeout and retry (`AI-019`)

Request options built for a session request carry:
- `timeoutMs = retry.provider.timeoutMs ?? (httpIdleTimeoutMs == 0 ? 2147483647 :
  httpIdleTimeoutMs)`, where `httpIdleTimeoutMs` accepts a non-negative number or `"disabled"` and
  defaults to 300000 ms (invalid values throw `Invalid httpIdleTimeoutMs setting: <value>`).
- `maxRetries = retry.provider.maxRetries` (undefined means no provider retries; the outer agent
  retry loop is separate).
- `maxRetryDelayMs = retry.provider.maxRetryDelayMs ?? 60000` (0 disables the cap).

The timeout applies to waiting for HTTP response headers on each attempt; after headers arrive the
stream body is governed by cancellation (not by the timeout). A headers timeout produces an error
assistant message with `stopReason:"error"`: OpenAI Chat Completions and Responses use
`Request timed out.: This operation was aborted (20)`; Anthropic uses
`Request timed out.`; Mistral uses `Mistral response headers timed out after <ms>ms`;
Google Interactions uses `Google response headers timed out after <ms>ms`. Google Generative AI
and Pi Messages do not apply a header timeout. Fixtures `provider_timeout_openai`,
`provider_timeout_anthropic`, `provider_timeout_mistral`,
`provider_timeout_google_interactions`.

Provider-level retries wrap each HTTP attempt in `retryProviderRequest`: a failure is retried when
status is 408, 409, 429, or >=500 (or `x-should-retry: true` overrides; `x-should-retry: false`
disables), while remaining attempts > 0. Backoff delay uses `retry-after-ms`, then `retry-after`
(seconds or HTTP date), else exponential `min(0.5 * 2^retryIndex, 8) * 1000` with 0-25% jitter.
A server-requested delay greater than `maxRetryDelayMs` fails immediately with
`Server requested <ceil(delay/1000)>s retry delay (max: <ceil(max/1000)>s). <provider error>`.
Retries are invisible to session events; only the final success or error is emitted. This policy
applies to OpenAI Chat Completions, OpenAI Responses, Anthropic, Google Interactions and Google
Generative AI (the Google GenAI SDK error exposes no headers, so header hints are absent and
backoff is the exponential default). Fixtures `provider_retry_internal`,
`provider_retry_google`, `provider_retry_google_interactions` (429 with `retry-after-ms: 0` then
success, outer retries disabled).
