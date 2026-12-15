# ADR 0003: TUI and terminal rendering architecture

- Status: Proposed (pending user approval at the verification-integrity checkpoint)
- Date: 2026-12-15
- Related matrix rows: `PLAT-010`, `TUI-001`, `TUI-002`, `CLI-015`, `TOOL-013` (Open);
  `PLAT-009` terminal capability helpers are Implemented.

## Context

Pi's terminal UI is a substantial external contract: two renderers (main screen with scrollback
and alternate-screen fixed viewport with application-owned scrolling), differential rendering,
synchronized output, width/ANSI-aware layout, keyboard/mouse protocol support, components
(Text/Editor/Markdown/Images/SelectList/SettingsList/ScrollView/etc.), interactive session loop,
themes/keybindings, tool renderers and extension-provided UI components/overlays. The core runtime
must remain a standalone library with no CLI/TUI dependency, and MAF provides no terminal
renderer.

Options considered:

1. **Reuse MAF/host UI abstractions.** None exist for terminal rendering; not applicable.
2. **Run all TUI behavior in Node using the reference `pi-tui` package.** Rejected: it would
   delegate a core contract to the reference implementation instead of porting it; Node is only
   allowed to execute existing extensions unchanged.
3. **Run extension custom components directly in-proc with Node.** Rejected for same reasons;
   Node sidecar is limited to extension code/UI callbacks (ADR 0002).
4. **Native C# port of the terminal framework and interactive mode (recommended).** Create a
   separate `PiSharp.Tui` library (depending on `PiSharp.Core` domain types but not referenced by
   Core) containing terminal abstraction, capabilities, renderers, diff engine, input/parser,
   focus/overlay manager, keybindings/theme integration and built-in components. `PiSharp.Cli`
   hosts the interactive loop and owns terminal lifecycle. Extension custom components are
   opaque components rendered/input-handled by the extension-host sidecar via the ADR 0002 bridge.

## Proposed decision (for review)

Adopt option 4 with these boundaries:

- **Projects**: `PiSharp.Core` keeps terminal capability/detection, image encoders, keyboard
  protocol helpers, themes, keybindings and session/agent contracts (already verified subset).
  New `PiSharp.Tui` contains only rendering/component/terminal-loop code and references Core.
  `PiSharp.Cli` references Core + Tui; architecture tests assert Core does not reference Tui/Cli.
- **Renderer model**: shared `TUI` interface with `TuiMainScreen` and `TuiAltScreen`; differential
  frame output, CSI 2026 synchronized output, per-line style/hyperlink reset, Unicode width and
  grapheme-safe truncation/wrapping/slicing, scrollback/alternate buffer ownership, mouse/wheel
  handling in fullscreen, bracketed paste and Kitty/xmodify keyboard negotiation using the
  already-implemented capability helpers. Rendering is snapshot-testable without a real TTY by
  injecting a fake terminal (bytes-in/bytes-out fixtures).
- **Components**: port the full built-in component set from `spec/tui.md#components` with
  deterministic render lines and input-state machine; implement `Focusable`, cursor marker/IME
  positioning, overlays, SelectList/SettingsList/ScrollView/Editor/Input/Markdown/Image/Loader/
  Box/Container/layouts. Component snapshots and interaction sequences become oracle fixtures.
- **Interactive mode**: `PiSharp.Cli` owns the session loop, slash commands, prompt/skill/template
  expansion, queue/abort/editor behavior, footer/header/status/widgets, transcript and tool
  renderers, `/settings` flows and theming/keybindings. Replace the temporary stub in
  `InteractiveMode.cs`; print/JSON/RPC modes remain independent.
- **Extension UI**: extension custom components run in the Node extension host and render through
  a synchronous frame/input bridge to the C# TUI (opaque line arrays + input callbacks, with
  timeout/cancellation and fallback rendering); built-in dialogs/notifications/status/widgets use
  the core `ExtensionUiContext` interfaces (TUI implementation, RPC subprotocol, headless
  degradation). No extension JS runs in the C# process.
- **Testing**: deterministic fake-terminal driver + snapshot fixtures for renderers/components/
  tool renderers/interactive flows/keybindings/themes; capability helpers already covered by
  `terminal_capabilities_contracts`. Platform-specific terminal behavior (Windows/macOS terminfo/
  clipboard) uses isolated probes/fixtures rather than real user terminals.

## Consequences and dependency order

- TUI core (renderer/components/fake-terminal test harness) can be built in parallel with the
  extension host, but extension UI integration depends on ADR 0002's host protocol.
- Recommended implementation order after approval: (1) JavaScript extension host (ADR 0002),
  (2) MCP full integration/exposure/OAuth, (3) codemode sandbox/tool, (4) TUI framework/components
  and interactive mode/tool renderers; MCP and codemode consume extension/host exposure APIs and
  TUI consumes extension UI APIs.
- Matrix resolution: implement `PLAT-010`/`TUI-001`/`TUI-002`/`TOOL-013`/`CLI-015` with
  oracle-generated fixtures before marking Verified; no rows are N/A/Blocked without user approval.

## Review questions

1. Approve the separate C# `PiSharp.Tui` library + CLI-hosted interactive mode (option 4)?
2. Approve keeping extension custom components in the Node sidecar with a frame/input bridge,
   while all built-in TUI rendering stays native C#?
3. Approve the implementation dependency order (extension host → MCP → codemode → TUI)?
