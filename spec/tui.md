# Terminal UI (`pi-tui` and interactive mode)

Matrix: `PLAT-010`, `CLI-015`, `TUI-001`, `TUI-002`, `TOOL-013` (all **Verified**). Fixtures:
`tui_framework_contracts`, `tui_components_contracts`, `interactive_components_contracts`,
`tool_renderers_contracts`; related verified row `PLAT-009` (`spec/terminal.md#capabilities`).

## Rendering framework {#framework} (`TUI-001`, `PLAT-010`)

- `TUI` is the shared interface for component tree management, focus, overlays, input listeners,
  lifecycle, terminal queries, and rendering. Two concrete renderers exist:
  - `TuiMainScreen`: renders into the main terminal buffer and preserves scrollback; regular
    terminal mouse behavior is left to the terminal, and the terminal owns scrolling.
  - `TuiAltScreen`: renders a fixed-height viewport in the alternate screen buffer with
    application-owned scrolling; on stop it restores the main buffer and prints the complete
    final document.
- Differential rendering updates only changed lines/viewport rows. Render requests are coalesced
  into one atomic frame using synchronized output (`CSI ?2026h` / `CSI ?2026l`), and style/
  hyperlink resets are emitted at the end of every line so styling cannot leak.
- Components implement `render(width): string[]`; lines must fit the visible width measured with
  Unicode grapheme/wide-character/ANSI-aware width helpers (`visibleWidth`, `truncateToWidth`,
  `sliceByColumn`, `wrapTextWithAnsi`). Components may cache lines by width and must invalidate
  and call `requestRender` when state/theme changes. Container components propagate focus to
  focused children and place `CURSOR_MARKER` before visual cursors so IME candidate windows
  position correctly.
- Input parsing covers Kitty keyboard protocol flags, device attributes, xmodifyOtherKeys
  fallback, escape timeout resolution (localhost 10 ms, SSH 100 ms or `PI_TUI_ESC_TIMEOUT`),
  native Shift+Enter and Apple Terminal normalization, bracketed paste markers (including the
  >10 line paste marker), and mouse/wheel/click handling for fullscreen mode.
- Focus and overlays: overlays render above content with anchors/offsets/margins/responsive
  visibility; overlay handles can change focus or hide/show while remaining active; focused
  overlays retain input ownership across renders. `matchesKey()`/keybindings resolve terminal key
  ids against `spec/keybindings.md` definitions.
- Lifecycle: `start()`/`stop()` own raw mode, alternate buffer, queries and restoration; stop is
  idempotent and restores cursor/terminal state. Uncaught component/input errors must not leave
  the terminal corrupted.

## Components {#components} (`TUI-002`)

Built-in components and their contracts:

- Content/layout: `Text`, `TruncatedText`, `Markdown` (GFM tables/task lists, strict
  strikethrough, HTML shown verbatim, sanitized link/image URLs, syntax highlighting), `Image`
  (Kitty/iTerm2 inline render with capabilities and fallback), `Spacer`, `Box`, `Container`,
  `VStack`, `HStack`, `ScrollView` (bounded viewport, scrollbars, wheel/key scrolling).
- Input: `Input` (single-line editing, cursor, selection, kill/yank, history, autocomplete),
  `Editor` (multi-line editing, word movement, undo/redo, external editor, paste/image paste,
  submit/newline keybindings, history, slash-command and @file autocomplete), `CustomEditor`
  extension point preserving application shortcuts/agent controls.
- Selection/status: `SelectList` (searchable filtered list, keyboard and optional mouse),
  `SettingsList` (grouped boolean/choice settings with scope indication), `Loader` and
  `CancellableLoader` (animation frames, cancellation), `MouseRegion`.
- Every component renders deterministic lines for a given width/theme/state; visual snapshots and
  interaction sequences are contract-tested against oracle fixtures. `tui_framework_contracts`
  covers width/ANSI utilities, key parsing, main/alternate screen differential rendering, focus,
  overlays, cursor handling, wheel input, resize and cleanup; `tui_components_contracts` snapshots
  the built-in component set.

## Interactive mode (`CLI-015`)

- Interactive terminal startup requires TTY stdin/stdout; non-TTY falls back to print mode per
  `spec/cli.md#modes`. The session loop displays transcript, editor, footer/status, startup
  header (loaded resources/instructions), model/thinking/context usage/cost, notifications,
  widgets, dialogs, and extension UI.
- Slash commands dispatch built-ins (`/model`, `/thinking`, `/login`, `/logout`, `/settings`,
  `/new`, `/resume`, `/name`, `/session`, `/tree`, `/fork`, `/clone`, `/compact`, `/copy`,
  `/export`, `/share`, `/mcp`, `/reload`, `/hotkeys`, `/debug`, etc.), prompt templates,
  skills (`/skill:<name>`), and extension commands. `!command` executes a shell command and
  records output as a `bashExecution` message; `!!` excludes it from context.
- Keybindings follow `spec/keybindings.md`; regular vs fullscreen mode is selected by
  `--tui-mode`/settings. Aborting returns queued messages to the editor; queued/follow-up
  behavior mirrors `spec/agent-loop.md#queues`.
- Mode behaviors: extension UI dialogs are terminal dialogs; print/JSON/RPC/headless modes
  degrade terminal-only UI as specified in `spec/rpc.md#extension-ui`. Plugin/custom UI
  components render through the same TUI/theme/keybinding services as built-ins.
- Tool and message rendering: transcript entries render tool calls/results with the same
  semantic content and key information as tool results; expand/collapse tool output and thinking
  blocks with keyboard/click; diffs highlight additions/removals/context; bash output streams
  progressively; errors and truncation notices match tool result data. Extension
  `EntryRenderer`/tool renderers can override presentation without mutating stored messages.

## Tool rendering {#tool-rendering} (`TOOL-013`)

Tool renderers convert tool call arguments and results into terminal lines for each built-in
tool while preserving exact result data in the session:

- `read`: path/range header with line numbers when appropriate, truncation/offset notices, image
  blocks rendered inline or as image fallback.
- `bash`: command display, streaming output updates using sanitized output, exit code/cancel/
  timeout status, truncation notice with full-output path.
- `edit`: per-edit path and unified diff view (added/removed/context lines, line numbers),
  multi-edit grouping, error rendering without diff.
- `write`: path and created/updated summary, line/byte count.
- `grep`/`find`/`ls`: query/path header, matching path/line groups, counts and truncation
  notices; results remain clickable/expandable where applicable.
- `powershell`: same presentation contract as `bash` with shell-specific labels.
- Custom tool renderers register per tool name and receive tool call/result/theme/render context;
  missing renderers fall back to generic text/JSON rendering.

Fixture coverage: `tui_framework_contracts` and `tui_components_contracts` (`TUI-001`/`TUI-002`),
`interactive_components_contracts` (message/footer/compaction rendering, slash-command metadata and
key hints), `tool_renderers_contracts` (`TOOL-013`), `terminal_capabilities_contracts`
(capability/image/keyboard/escape-timeout helpers), `cli_non_tty_fallback` (non-TTY mode fallback),
and `tui_framework_contracts` alternate-screen wheel/resize steps (`PLAT-010`). TTY-only interaction
(such as real raw-mode terminal setup and interactive login prompts) is an integration surface rather
than an oracle fixture.
