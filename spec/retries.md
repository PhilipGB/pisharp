# Retries and provider errors

Matrix: AGENT-008, AI-019. Fixtures: `provider_retry_success`, `provider_retry_nonretryable`, `rpc_retry_abort`, `compaction_retry`,
`provider_http_error_print`, `provider_http_error_json`, `anthropic_http_error`,
`openai_responses_error`, `google_error`, `mistral_error`, `pi_messages_error`.

## Retry classification and backoff

Settings `retry`: `{enabled=true, maxRetries=3, baseDelayMs=2000}`. A retryable provider error
message classification includes overload/rate-limit/5xx classes from reference
`isRetryableAssistantError` (529/429/5xx and transient messages). When an assistant message ends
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
The retryable classifier uses the reference patterns: non-retryable limit patterns (usage/quota/
billing exclusions, Z.ai code 1308, Google AI Ultra allowance) are checked first, then transient
HTTP/status, overload, rate-limit, network, stream-interruption and explicit-retry patterns with
digit/word boundaries. Summarization calls use the same retry budget/backoff: retryable errors
emit `summarization_retry_scheduled {attempt,maxAttempts,delayMs,errorMessage}`, sleep, emit
`summarization_retry_attempt_start {source:"compaction",reason}`, retry, and emit
`summarization_retry_finished` once when the loop ends; abort during sleep returns an aborted
response and also emits `summarization_retry_finished`. Fixture `compaction_retry`. Retry policy
customization via `retry.provider` / AgentError taxonomy and extension error hooks remain pending.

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
  available. Network connection error detail normalization across runtimes remains a future
  parity refinement.
