# Monorepo applications (in scope)

Matrix: `APP-001` (**Verified**; deterministic contracts in fixture `apps_contracts` and test `conformance/tests/test_apps.py`, with documented platform evidence in `docs/apps-platform-evidence.md`).

The pinned monorepo includes these applications, which are in scope for the port (no omission,
simplification or N/A treatment is approved):

- **p2** (`apps/p2`): self-hosted Pi Durable UI built from independent Chord plugins. Exposes a
  server on loopback (default port 8788, `PORT` override), stores data in `P2_DATA_DIR`
  (default `~/.pi/p2`), prints an owner sign-in token at startup, supports `P2_FAKE=1` faux
  provider demos, owner-link/pairing flows, plugin/facet reload, session pages, terminal/web
  surfaces, `@` file completion via the pi-env daemon, code-mode orchestration of one-shot
  agents, and the `p2` CLI/TUI entry points. It is explicitly experimental: its data formats and
  APIs change without notice.
- **p4** (`apps/p4`): "one Pi per person" — server, per-session workers, `p4` command, and API/
  plugin package. The `p4` command starts/stops/restarts the background server, reports status
  (`--json`), applies plugin builds/rollouts, lists Pis, and reports paths
  (`--json`). Supports named Pis (`--pi <name>`, default `default` on port 8799), `--dir` single
  directory mode, platform-specific config/data/state/cache paths, plugins (`--plugin`/plugins
  directory), owner links/sign-in, session workers, Web UI with Navigation API requirement, and
  plugin host bridge.
- **p2-mac** (`apps/p2-mac`): native macOS menu-bar app (AppKit/WKWebView, macOS 14+) that finds
  or launches a local p2 server, adopts an already-running server on a port, signs in as local
  owner without pasting a token, remembers chosen checkout/Pi, and ships nightly DMG builds.
- **p4-mac** (`apps/p4-mac`): native macOS SwiftUI/WebKit app (macOS 26.2+, Apple Silicon) that
  shows a p4 page with owner sign-in, floating window controls and safe-area reporting, multiple
  windows, default Pi discovery/data directory handling, `-PiDataDirectory` override, and
  packaged-app/UITest flows. File menus/rename/move and update flows follow the documented app
  behavior.
- **p4-windows** (`apps/p4-windows`): native Windows WinUI 3/WebView2 unpackaged self-contained
  app (Windows 11 x64/ARM64, Release Native AOT, MSIX packaging with updates). Discovers the
  default Pi or a named/`--dir` Pi via the local named-pipe command channel with holder-key
  verification, shows owner sign-in pages, recovers from page/browser failures, supports
  stand-in pages when no Pi is running, and matches p2/p4 page bridge capabilities.

Behavioral parity for these applications includes their CLIs, server protocols, pages/bridge
messages, native app discovery/sign-in behavior, build/package/update contracts, and platform
integrations. Formal platform-specific native UI parity must be verified on each target OS;
conformance fixtures or documented probes must cover what can be exercised deterministically
on Linux, with platform-specific native build/test evidence recorded for the rest.

### Deterministic conformance coverage (`APP-001`)

`conformance/fixtures/apps_contracts` (`conformance/tests/test_apps.py`) locks 139 deterministic
contract cases from the shared application/path layer and p2/p4 platform-independent helpers:
POSIX/Windows/UNC full-path parsing, joining, segment encoding and `file:` URL decoding; p4 Pi
name validation, config/data/state/cache directory layouts, server log path, named-pipe naming and
HMAC holder-key proof/nonce verification; p2 host/session directories, server-name normalization,
JSON BOM/comment parsing, location parsing/shortening, environment default model selection, owner
origin/link-token/local-owner proof rules, terminal output frame filtering, allowed-host parsing,
request-origin/principal classification and CSP generation. Native macOS/Windows shells, p2/p4
process/socket/page-bridge startup paths and platform packaging are documented source-derived
platform evidence in `docs/apps-platform-evidence.md` and target-OS build/test evidence, not
claimed as Linux oracle fixtures.
