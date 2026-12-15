# Applications platform evidence

The pinned monorepo applications (`p2`, `p4`, `p2-mac`, `p4-mac`, `p4-windows`) are in scope for the port.

Deterministic Linux coverage is provided by the `apps_contracts` fixture and its probe, which exercise:

- `p4` path and directory layout contracts (`piDirsOn`, `pisDirsOn`, `inOneDirectory`, `serverLog`, Pi name validation);
- `p4` full-path parsing/joining for POSIX drives and UNC shares, segment escaping and `file:` URLs;
- `p4` Windows named-pipe channel naming and holder-key proof (HMAC-SHA256 and constant-time comparison);
- `p2` host directories, session-id validation, server-name normalization, JSON comment stripping and location parsing;
- `p2` owner origins/links, local-owner HMAC proof, terminal output frame filtering and CSP/request origin/principal rules;
- `p2`/`p4` environment model selection and owner-link token validation.

Native platform plists, SwiftUI/AppKit shells, WinUI 3/WebView2 packaging, DMG/appcast generation and platform-specific
signing/notarization hooks remain source-derived platform contracts verified by their documented build/package scripts
and platform requirements on the target operating systems (macOS 14+ for p2-mac, macOS 26.2+/Apple Silicon for p4-mac,
Windows 11 x64/ARM64 for p4-windows). Linux CI verifies shared CLI, bridge, path, auth and page-protocol behaviour above.
