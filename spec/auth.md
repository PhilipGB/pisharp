# Authentication

Matrix: CLI-012, AI-004, AI-021. Fixtures: `cli_auth_help`, `cli_auth_check_ready`,
`cli_auth_check_missing`, `cli_auth_check_credentials`, `cli_auth_print_api_key`,
`cli_auth_print_bearer_token`, `cli_auth_print_bearer_error`, `cli_auth_logout`, `cli_auth_errors`.
OAuth provider metadata, credential-to-auth derivation, refresh, resolution, logout synchronization
and CLI refresh flags (AI-021) are fixture-locked; non-interactive `pi auth login` reports the
interactive terminal requirement (`cli_auth_errors`). Interactive browser/device sign-in operates
through the CLI terminal prompt/transport integration reading credentials into `auth.json`.

## Credential precedence (`AI-004`)

For a provider, resolved credentials come from: runtime `--api-key` > stored `auth.json` >
`models.json` provider `apiKey` (literal, env interpolation `$VAR`/`${VAR}`, or `!command`) >
provider environment variable (`OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, `OPENROUTER_API_KEY`, etc.) >
documented ambient cloud credentials. A stored `auth.json` entry owns the provider: if it cannot
produce a key/headers, ambient/env fallback is not consulted. Anthropic also accepts
`ANTHROPIC_OAUTH_TOKEN` and `ANTHROPIC_AUTH_TOKEN`. Provider `headers` values resolve
`$VAR`/`!command`; missing env values omit headers; command values trim stdout and require exit 0
with non-empty output. Provider `authHeader: true` requires a resolved API key and injects
`Authorization: Bearer <key>` (overriding any existing header); model-level headers merge after
provider headers and can override them. Fixtures `auth_precedence_authjson`,
`auth_precedence_runtime`, `auth_precedence_env`, `auth_header_models_json`,
`config_models_command_auth`. (`AI-004`)

When no credential resolves for a selected model at prompt preflight, the CLI fails with
`No API key found for <provider>.` followed by a blank line and login guidance:
`Use /login to log into a provider via OAuth or API key. See:` then `<packageDir>/docs/providers.md`
and `<packageDir>/docs/models.md` (package dir from `PI_PACKAGE_DIR` or the installed package).
Fixtures `azure_missing_key`.

`auth.json` maps provider IDs to credentials:
- `{"type":"api_key","key":"...","env":{...}?}` (`key` may be a `!command` reference resolved at use)
- `{"type":"oauth","access":"...","refresh":"...","expires":<ms>}`.
Invalid JSON, non-object file, non-object credential, invalid env map, or oauth missing
access/refresh/finite expires is an invalid auth state. File writes are JSON with two-space
indentation, mode 0600, no trailing newline.

## Auth CLI {#cli}

Matrix: `CLI-012`.

`pi auth` dispatch happens before normal argument parsing, after `--agent-dir` and `--offline`
preprocessing.
- `pi auth`, `pi auth help`, or any auth command with `--help`/`-h` prints the auth help text
  and exits 0.
- Unknown auth command: stderr
  `Error: Unknown auth command "<name>". Use "pi auth login", "pi auth logout", "pi auth print-api-key", "pi auth print-bearer-token", or "pi auth check".`, exit 1.
- `pi auth check --provider <p>|--model <m> [--json] [--credentials] [--no-refresh]`:
  resolves missing flags with `Auth checks require --provider <provider> or --model <model>`
  (error exit 2); `--model` resolves provider through normal CLI model resolution.
  Result JSON fields in order: `status`, `provider`, optional `reason`/`authType`, optional
  `credentials`. Text output is `credential` with `--credentials` when ready, otherwise
  `status`. Statuses:
  - `ready` + `authType` (`api_key` or `oauth`), exit 0;
  - `not_ready` with reason `provider_not_found` or `credentials_not_configured` (or
    `credential_not_available` when requested credential cannot be extracted), exit 1;
  - `invalid` with reason `invalid_state` for invalid models/auth state, exit 2.
- `pi auth print-api-key --provider <p> [--model <m>]` and
  `pi auth print-bearer-token ... [--min-expiry <duration>]`: validate provider/model presence
  (`Credential printing requires --provider <provider> or --model <model>`), provider existence
  (`Unknown provider "<p>". Use --list-models to see available providers.`), credential type
  (`Provider "<id>" is configured with OAuth, not an API key` /
  `Provider "<id>" is not configured with an OAuth bearer token`), and ambiguity
  (`Multiple configured providers matched (<ids>). Specify --provider.`). Prints the credential
  followed by LF, exit 0; otherwise `Error: <message>` exit 1. `--min-expiry` accepts
  `<int>(ms|s|m|h)` and is only valid for print-bearer-token (`--min-expiry is only supported by print-bearer-token`).
- Unknown options in auth command args: stderr `Unknown option --<name> for "<command>".` then
  `Use "pi --help" or "<usage>".`, exit 1. Other argument diagnostics are joined as
  `Error: <messages>` (exit 2 for check, 1 otherwise).
- `pi auth logout <provider>`: usage error is `Usage: pi auth logout <provider>` exit 1. Reads
  stored credentials; `Unknown provider "<ref>".` + `Stored credentials: <ids or none>` if neither
  provider nor stored credential matches (exit 1); `No stored credentials for <name>. Environment
  variables and models.json config are unchanged.` if provider exists but nothing stored (exit 0);
  removes the credential and writes auth.json, printing
  `Removed stored API key for <name>. Environment variables and models.json config are unchanged.`
  or `Logged out of <name>.` for oauth.
- `pi auth login <provider> [--api-key] [--no-browser]`: argument/provider errors and the
  non-interactive error
  `"pi auth login <provider> [--api-key] [--no-browser]" requires an interactive terminal`
  (exit 1). Interactive login accepts `--api-key` to save a key, or runs the provider's OAuth
  sign-in flow (browser/device prompt or pasted code/URL) and stores the resulting credential in
  `auth.json`.

## OAuth {#oauth} (`AI-021`)

Implementation status: **Verified** (`AI-021`; fixtures `oauth_contracts`, `cli_auth_oauth_refresh`,
`cli_auth_oauth_refresh_token`, `cli_auth_oauth_no_refresh`, `cli_auth_oauth_min_expiry`, test
`conformance/tests/test_auth.py`).

Provider OAuth definitions (`anthropic`, `openai-codex`, `openai`, `github-copilot`, `google-ai-ultra`,
`kimi-coding`, `meta`, `openrouter`, `xai`, `radius`) expose names/subscription metadata and credential-to-auth
derivation. Google AI Ultra login and refresh are disabled by default in PiSharp because upstream Pi's
Google OAuth client is approved for Pi only; they require a PiSharp Google Desktop OAuth client supplied via
`PISHARP_GOOGLE_AI_ULTRA_CLIENT_ID` and `PISHARP_GOOGLE_AI_ULTRA_CLIENT_SECRET`. OAuth access tokens become API keys, GitHub Copilot also resolves its token-specific proxy base URL
(`proxy-ep` host rewrite or Enterprise `copilot-api.<domain>`), Kimi Code and Google AI Ultra derive an
`Authorization: Bearer` header, Radius validates the credential issuer origin, and OpenRouter refresh is a no-op.

Refresh requests and response validation follow each provider: Anthropic JSON refresh with 5-minute expiry margin;
OpenAI Codex form refresh with JWT account-id extraction; OpenAI ChatGPT form refresh with clientId validation,
required `chatgpt.tokens.use.direct` scope, `scopes` array and 3-minute margin; GitHub Copilot token fetch plus account
`/models` catalog filtering (`availableModelIds`, `availableClassifierModelIds`, enterprise URL); Kimi Code form
refresh with host env override (`KIMI_CODE_OAUTH_HOST`/`KIMI_OAUTH_HOST`), retry/backoff and unauthorized handling;
Meta identity-token key mint with 24h expiry; xAI form refresh with optional refresh-token retention and default
3600s lifetime/5-minute margin; Radius gateway token refresh with issuer origin recording; and Google AI Ultra DPoP
ES256 refresh with nonce/clock-skew retry and dpopKey validation.

Stored OAuth credentials resolve through a provider-serialized credential store: tokens within five minutes of expiry
are refreshed under the store lock with double-checked re-read, rotated credentials are persisted atomically to
`auth.json` (two-space JSON, 0600) while preserving other provider entries, refresh failures surface as
`OAuth refresh failed for <provider>` and leave the stored credential intact, explicit minimum validity (such as
`pi auth print-bearer-token --min-expiry` or its 30m default) rejects still-short tokens with
`OAuth refresh returned a token that expires too soon for <provider>`, and logout removes credentials so resolution
never falls back to env/config for a stored provider. CLI `auth check` refreshes unless `--no-refresh` (which reads
stored credentials directly), and `auth print-bearer-token` resolves/refreshes through the same path.
