# MCP

Matrix: `CLI-013`, `MCP-001`, `MCP-002`, `MCP-003` (all **Verified**). Fixtures: `mcp_*`
including `mcp_cli_commands`, `mcp_cli_add_options`, `mcp_cli_logout`, `mcp_config_validation`,
`mcp_direct_tool`, `mcp_http_protocol`, `mcp_http_auth_static`, `mcp_http_error_login`,
`mcp_http_needs_auth`, `mcp_oauth_login_refresh`, `mcp_oauth_refresh`, `mcp_resource_tools`, and
`mcp_stdio_protocol_errors`.

Pi's MCP support has three layers: the standalone MCP client (`MCP-001`, `MCP-002`), the
coding-agent MCP extension (`MCP-003`), and the `pi mcp` CLI (`CLI-013`). Stored-refresh-token
login, refresh, static auth, logout and error paths are covered by conformance fixtures
(`mcp_oauth_login_refresh`, `mcp_oauth_refresh`, `mcp_http_auth_static`, `mcp_http_needs_auth`,
`mcp_http_error_login`, `mcp_cli_logout`). Interactive browser authorization uses the same
discovery/DCR/PKCE/token/refresh logic behind a terminal/browser callback and is an interactive
integration surface rather than an oracle fixture.

## Client {#client}

Server configuration is read from `<agentDir>/mcp.json` and, when the project is trusted, from
`<cwd>/.pi/mcp.json`. Each file is a JSON object with an optional `mcpServers` object and optional
boolean `autoEnableCodemode`. Invalid JSON, a non-object roots, non-object `mcpServers`, or
non-boolean `autoEnableCodemode` produce a configuration error naming the file path. Fixture
`mcp_config_validation`.

Server names match `^[A-Za-z0-9_-]+$`. A server entry must be either stdio (`command`) or Streamable
HTTP (`url`):
- `type: "sse"` is rejected with `server "<name>": legacy SSE transport is not supported; use the
  streamable HTTP URL`.
- Stdio `args` must be an array of strings, `env` must map strings to strings, `cwd` must be a
  string. HTTP `url` must be an absolute http/https URL, `headers` must map strings to strings.
- `enabled` is a boolean, `timeout` a positive number of seconds (default 60), `description` a
  string, `protocol` is `"auto"` or `"2026-07-28"`.
- `exposure` and each `toolExposure` value are one of `codemode`, `deferred`, `direct`, `hidden`;
  legacy alias `codemode-deferred` is normalized to `codemode`.
- HTTP `auth.provider` names a provider; it is only allowed in the global file and requires an
  https URL or loopback http. OAuth settings validate `clientId`, `clientSecret`, `callbackPort`,
  loopback `callbackUrl` without query/fragment, `scope`, `clientName`, `clientRegistration`
  (`auto`/`dcr`/`cimd`), and https/loopback `authServerMetadataUrl`.
- A project entry that contains neither `command`, `url`, nor `type` is an override and may only
  set `enabled`, `exposure`, `toolExposure` on a global server of the same name.
Configuration errors are accumulated in file order; invalid servers are skipped and reported by
`pi mcp list` (fixture `mcp_config_validation`).

### stdio transport

The process is spawned with the configured command (leading `~`/`~/` expanded to the home
directory), args, environment overrides, and cwd (relative paths resolved against the session cwd;
`~` expanded). JSON-RPC messages are newline-delimited JSON on stdin/stdout; stderr is captured as a
bounded tail for connection errors. A missing executable reports `spawn <command> ENOENT`. Client
requests carry sequential numeric ids; server requests are answered for `ping` (`{}`) and
`roots/list` (`{roots:[{uri:"file://.../",name:"<dir name>"}]}`); any other server request receives
JSON-RPC error `-32601` (`not found`). Notifications are ignored.

### Streamable HTTP transport

Each JSON-RPC message is POSTed to the configured URL with `Accept: application/json,
text/event-stream`, `Content-Type: application/json`, the configured headers (values resolve
`${VAR}`, `$VAR`, or `!command`), `MCP-Protocol-Version` after initialization, and `Mcp-Session-Id`
once the server returns one. A `401` marks the connection `needs-auth`; a `404` with an active
session reports `MCP session expired`; other non-2xx statuses report
`MCP HTTP request failed with status <status>: <body snippet up to 500 chars>`. JSON responses may be
a single response or a batch array; `text/event-stream` responses are decoded as SSE until the
response matching the request id arrives. Notifications expect no response body.

### Initialize and discovery

The client sends `initialize` with `protocolVersion: "2025-11-25"`, capabilities `{roots:{}}`, and
`clientInfo: {name:"pi", version:<pi version>}`. The server result must contain `protocolVersion`,
`capabilities`, and `serverInfo` (`name` and `version` strings). Accepted protocol versions are
`2025-11-25`, `2025-06-18`, `2025-03-26`, and `2024-11-05`; an unsupported version (including the
stateless `2026-07-28` revision) fails initialization. `instructions` is retained on the connection.
After initialization the client sends `notifications/initialized`. When capabilities include
`tools`, it paginates `tools/list` until `nextCursor` is absent, rejecting malformed tool entries
and duplicate cursors. Each tool requires string `name` and object `inputSchema`. When capabilities
include `resources`, the server is marked as offering resources; resources are listed lazily.
Fixture `mcp_direct_tool`.

## Protocol {#protocol}

Requests have a per-connection timeout (configured `timeout` seconds, default 60); expiration
reports `MCP request timed out after <ms>ms`, cancellation reports request aborted. A closed
connection fails pending requests with `MCP connection closed`. JSON-RPC error responses reject
with the server's error message and code; `-32601` on `resources/templates/list` is treated as an
empty template list. Tools paginate with `tools/list`; resources with `resources/list`
(`resources` array, optional `nextCursor`); templates with `resources/templates/list`
(`resourceTemplates` array, optional `nextCursor`); reads call `resources/read` with `{uri}` and
require a `contents` array. Tool calls send `{name, arguments}` and return `content`,
optional `structuredContent`, and `isError`.

MCP result conversion:
- `text` blocks become text blocks; `image` blocks become image blocks with `data` and `mimeType`;
  `audio` becomes `[audio <mimeType> omitted]`.
- `resource_link` becomes `[Resource <uri> "<title or name>" (<mime>, <size>)<: description>]` and,
  when the server offers resources, appends `. Read it with read_mcp_resource (server "<server>")`.
- Embedded `resource` text becomes text. An image blob becomes an image block. A text MIME blob is
  decoded as UTF-8 text. Other blobs are saved to a mode-0600 temp file
  `<tmpdir>/pi-mcp-<16 hex><ext>` and reported as
  `[Binary resource <uri> (<mime>, <size>) saved to <path>]`.
- An empty content list with `structuredContent` is rendered as compact JSON text.
- Error results with no text content gain `MCP tool <server>/<tool> returned an error`, keeping
  `isError: true`.
- Model-facing text over 20 KiB is truncated in the middle with
  `<head>…<N> chars truncated…<tail>` and wrapped in
  `Warning: truncated output (original token count: <ceil(bytes/4)>)\nTotal output lines: <lines>\n\n...`
  followed by `[Full output: <path> (read it with offset/limit)]`; the full text is saved to a
  mode-0600 temp file and images follow the text block. Tool details are `{server, tool}` plus
  `fullOutputPath` when saved. Fixture `mcp_direct_tool`.

## Extension {#extension}

MCP servers connect concurrently at session startup when MCP is enabled (`--no-mcp` and
`--no-extensions` disable it). The CLI waits at most 10 seconds for startup direct tools; disabled
servers remain `disabled`. Connected servers can be `connected`, `disabled`, `needs-auth`, or
`failed` with an error message. Only connections whose state is `connected` expose tools.

Tool naming: a server namespace is `mcp__<server>` with `-` replaced by `_`. A tool's model-facing
name is `mcp__<server>__<tool>` with characters outside `[A-Za-z0-9_]` replaced by `_`. Names longer
than 64 characters, or colliding with another server's tool, are truncated and suffixed with `_`
plus the first 8 hex characters of `sha256("<server>\0<tool>")`. Tool descriptions default to the
tool description, else the title, else `MCP tool <tool> from server <server>`. Input schemas
normalize a missing `type` to `object` and missing `properties` to `{}`.

Exposure defaults to `codemode`; `toolExposure` matches exact tool names first, then glob patterns
containing `*`. Only `direct` tools are declared to the model by the core runtime (`codemode`,
`deferred`, and `hidden` tools are registered but not declared; direct tools with property names
outside `^[a-zA-Z0-9_.-]{1,64}$` at any depth are demoted to `codemode`). Fixture
`mcp_direct_tool`.

When at least one connected server offers resources, three read-only resource tools are
registered: `list_mcp_resources`, `list_mcp_resource_templates`, and `read_mcp_resource`. Their
exposure is the widest of the resource servers' exposures in the order `direct`, `codemode`,
`deferred`; `hidden` when no server has resources. List tools accept optional `server` and
`cursor`; without `server`, `cursor` is rejected with
`cursor can only be used when a server is specified`, servers are sorted by name, every page of
every server is collected, and per-server failures are reported in an `errors` array. Items omit
`_meta` and `icons` and are tagged with `server`. `ui://` resources and MCP App MIME types
(`; profile=mcp-app`) are filtered out. With `server`, one page is returned as
`{server, resources|resourceTemplates, nextCursor?}`. `read_mcp_resource` requires non-empty
`server` and `uri` arguments; an unknown server fails with
`MCP server "<name>" has no resources. Servers with resources: <comma list>`. Multiple contents
are preceded by `<uri>:`. A read with no contents returns `Resource <uri> is empty.`. List outputs
are compact JSON text with details `{server, tool}` (`server` empty when omitted); read outputs use
the converted content and details `{server:"<server>", tool:"read_mcp_resource"}`. Fixture
`mcp_resource_tools`.

## CLI {#cli}

`pi mcp` is dispatched before normal argument parsing and reads the global and (when trusted)
project configuration. `pi mcp`, `pi mcp help`, or `--help`/`-h` prints the MCP help text and exits
0. Unknown commands fail with `Unknown mcp command "<name>".` followed by
`Use "pi mcp --help" for usage.`. Fixture `mcp_cli_commands`.

- `pi mcp add <server> [options] (--url <url> | -- <command> [args...])`: `-l`/`--local` selects
  `.pi/mcp.json` instead of the global `mcp.json`; `--env KEY=VALUE` and `--header KEY=VALUE` are
  repeatable; `--bearer-token-env-var NAME` sets `Authorization: Bearer ${NAME}`; stdio options
  `--env`/`--cwd` and HTTP options `--header`, bearer, and `--oauth-*` are rejected on the other
  transport with `--<option> only applies to ...`; `--oauth-callback-port` must parse as a number
  (stored as JSON null otherwise); `--exposure` and `--description` are stored. Writes preserve
  existing indentation and add a trailing newline. Output is
  `Added|Replaced <global|project> MCP server "<name>" in <path>.` followed by a trust note when a
  project file is added to an untrusted project, then `Check it with: pi mcp list` plus
  `. If it requires sign-in: pi mcp login <name>` for HTTP servers without an Authorization header.
- `pi mcp remove <server> [-l]`: `Removed <global|project> MCP server "<name>" from <path>.`; if
  absent, fails with `No <scope> MCP server named "<name>" in <path>.` and, when defined in the
  other scope, ` It is defined in <path>; use --local` or `; omit --local`.
- `pi mcp list [--json]`: exits 1 when configuration errors exist or any enabled server fails to
  connect; exits 1 for enabled `needs-auth` servers. JSON output has `servers`, `errors`, and
  optional `note` (untrusted project config exists). Each server report has, in order, `name`,
  `scope`, `source`, optional `override`, `enabled`, `exposure`, `transport`, optional
  `authProvider`, `state`, `tools`, optional non-default `toolExposure`, optional `resources`, and
  optional `error`. Text output prints `<name>: <state text> (<exposure>, <scope>)`, indented
  transport, project override line, sign-in hint, comma-separated tools (with `[exposure]` when
  overridden), `offers resources`, and indented error lines. Disabled servers are not connected.
  Fixtures `mcp_cli_commands`, `mcp_config_validation`.
- `pi mcp logout <server> [-l]`: only OAuth HTTP servers without an Authorization header (or
  configured `auth.provider`) are eligible; provider-backed servers direct the user to
  `pi auth logout <provider>`, and other servers report
  `MCP server "<name>" does not use OAuth. Only HTTP servers without an Authorization header do.`.
  Stored state in `<agentDir>/mcp-auth.json` is keyed `<mcp namespace>|<normalized url>` with legacy
  URL-only keys accepted; removal prints `Signed out of MCP server "<name>".` or
  `No stored credentials for MCP server "<name>".`. Unknown servers suggest a configured name
  within edit distance 2, include the untrusted-project note when applicable, and end with
  `Configured: <names or none>.`. `--local` on a global server fails with
  `MCP server "<name>" is defined in <source>, not in the project; omit --local.`. Fixtures
  `mcp_cli_logout`, `mcp_cli_commands`.
- `pi mcp login <server> [-l] [--timeout <seconds>]`: validates server name, scope, auth provider,
  OAuth eligibility, and a positive finite timeout (`--timeout must be a positive number of
  seconds.`). Interactive OAuth sign-in performs discovery, dynamic client registration, PKCE
  authorization code flow with a loopback callback, token exchange and refresh, storing state in
  `mcp-auth.json` and rejecting untrusted authorization endpoints; stored-refresh-token login and
  refresh are fixture-locked by `mcp_oauth_login_refresh` and `mcp_oauth_refresh`.
