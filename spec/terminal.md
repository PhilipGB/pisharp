# Terminal capabilities, images and input

Matrix: `PLAT-009`, `PLAT-010`. Fixture: `terminal_capabilities_contracts`.

## Capability detection {#capabilities} (`PLAT-009`)

Capabilities are `{images: "kitty" | "iterm2" | null, trueColor: boolean, hyperlinks: boolean}`.
Detection reads environment variables (case-insensitive terminal names are lowercased):

- `PI_HYPERLINKS=1|0` overrides hyperlink detection and bypasses the tmux probe; other values are
  automatic. `PI_IMAGE_PROTOCOL` accepts `kitty`, `iterm2`, `none`/`0` (other values automatic).
  `PI_TRUE_COLOR=1|0` overrides true color; other values automatic.
- When `TMUX` is set or `TERM` starts with `tmux`: images null, true color from `COLORTERM`
  (`truecolor`/`24bit`) or `TERM` ending `-direct`, hyperlinks from the tmux client feature probe
  (`tmux display-message -p '#{client_termfeatures}'` containing `hyperlinks`, false on error).
- `TERM` starts with `screen`: images null, hyperlinks false, true color only when `TERM` ends
  `-direct` (an inherited `COLORTERM=truecolor` is ignored).
- `TERM_PROGRAM=herdr`: kitty images, true color from hint, hyperlinks true.
- `TERM_PROGRAM=rex`: kitty, true color, hyperlinks.
- `TERM_PROGRAM=orca` with `ORCA_IMAGE_PROTOCOL=kitty`: kitty, true color, hyperlinks.
- `KITTY_WINDOW_ID` or `TERM_PROGRAM=kitty`: kitty, true color, hyperlinks.
- `TERM_PROGRAM=ghostty`, `TERM` containing `ghostty`, or `GHOSTTY_RESOURCES_DIR`: kitty, true
  color, hyperlinks.
- `WEZTERM_PANE` or `TERM_PROGRAM=wezterm`: kitty, true color, hyperlinks.
- `TERM_PROGRAM=warpterminal`, `WARP_SESSION_ID`, or `WARP_TERMINAL_SESSION_UUID`: kitty, true
  color, hyperlinks.
- `ITERM_SESSION_ID` or `TERM_PROGRAM=iterm.app`: iterm2, true color, hyperlinks.
- `WT_SESSION`: images null, true color, hyperlinks.
- `TERM_PROGRAM=alacritty`, `TERM` starting `alacritty`, or `ALACRITTY_WINDOW_ID`; or
  `TERM_PROGRAM=vscode`/`zed`: images null, true color, hyperlinks.
- `TERMINAL_EMULATOR=jetbrains-jediterm`: images null, true color, hyperlinks false.
- Native Windows console: images null, true color true, hyperlinks false.
- Otherwise: images null, true color from `COLORTERM`/`-direct`, hyperlinks false.

`getCapabilities()` caches the first detection; `resetCapabilitiesCache()` clears the cache;
`setCapabilityOverrides({images?, trueColor?, hyperlinks?})` resets the cache when changed and
applies only present fields (including an explicit `images: null`); `setCapabilities()` seeds the
cache directly. `getTerminalColorMode` returns `truecolor` when true color is enabled, otherwise
`256color`.

### Inline images

`isImageLine` detects Kitty `\x1b_G` or iTerm2 `\x1b]1337;File=` sequences anywhere in a line.
`stripImageSequences` removes complete Kitty sequences (`\x1b_G...\x1b\\`) and iTerm2 sequences
(`\x1b]1337;File=...\x07`) including an optional cursor-up prefix. `encodeKitty` emits
`a=T,f=100,q=2` (plus `C=1` when `moveCursor:false`, `c=`, `r=`, `i=`), chunks payloads over 4096
characters with `m=1`/`m=0` continuation controls; delete commands are
`\x1b_Ga=d,d=I,i=<id>,q=2\x1b\\`, `d=A` (all images), and `d=a` (all placements).
`encodeITerm2` emits `inline`, `size` (decoded bytes), optional `width`, `height`, base64 `name`,
and `preserveAspectRatio=0` only when false. Kitty image metadata registration keeps at most 1000
entries (oldest evicted), tracks the transmission generation and tallest registered rows, and
supports lookup by line controls, explicit `r=` rows, placement-only command generation preserving
placement controls, and line cropping to `y/h/r` controls. Image cell sizing takes pixel
dimensions, max width/height cells, cell dimensions (default 9x18 px), and optional aspect-ratio
optimization that removes one cell when that lowers distortion; `calculateImageRows` returns the
unbounded-height row count. PNG/JPEG/GIF/WebP (VP8, VP8L, VP8X) header dimensions are parsed from
base64 payloads; unsupported MIME types return null. `renderImage` returns null without image
capability; Kitty renders encoded kitty payload with computed cells and optional image ID (registering
metadata), iTerm2 renders width cells and `height=auto`. `hyperlink` wraps text in
`\x1b]8;;<url>\x1b\\<text>\x1b]8;;\x1b\\` unless the URL exceeds 8192 characters (then plain text).
`imageFallback` formats `[Image: <filename|-> [<mimeType>] [<w>x<h>]]`; absolute filenames under
the home directory shorten to `~/...` and link with a `file://` OSC 8 hyperlink only when hyperlinks
are enabled.

### Keyboard protocol helpers

`parseKeyboardProtocolNegotiationSequence` parses `\x1b[?<digits>u` as
`{type:"kitty-flags", flags:<n>}` and `\x1b[?<digits/;>c` as `{type:"device-attributes"}`,
returning null otherwise. Negotiation prefixes are `\x1b[` or `\x1b[?` followed by digits/`;`
only. `resolveEscapeTimeoutMs` uses a positive finite `PI_TUI_ESC_TIMEOUT`, otherwise 100 ms when
`SSH_CONNECTION` or `SSH_TTY` is set, otherwise 10 ms. `normalizeNativeShiftEnterInput` rewrites
`\r` or `\x1b\r` to `\x1b[13;2u` when native shift detection is enabled and Shift is pressed;
`normalizeAppleTerminalInput` applies the same rule for Apple Terminal. The Kitty query is
`\x1b[>7u\x1b[?u` followed by program-status/device-attribute queries; ProcessTerminal enables
Kitty flags for a non-zero flags reply and otherwise falls back to xmodifyOtherKeys
`\x1b[>4;2m` (disabled with `\x1b[>4;0m`).

Fixture `terminal_capabilities_contracts` covers detection across all environment branches,
overrides/cache behavior, keyboard parsing/normalization/timeouts, image encodings/dimensions/cell
sizing/render/placement/crop/strip/hyperlink/fallback.

## Rendering modes {#rendering} (`PLAT-010`)

Main/alternate screen differential rendering, synchronized output, overlays, focus, cursor
restoration, wheel scrolling and resize are specified in `spec/tui.md#framework` and fixture-locked
by `tui_framework_contracts` (`main-screen`/`alt-screen` cases). Keyboard negotiation and escape
fallbacks are fixture-locked by `terminal_capabilities_contracts`; bracketed-paste markers are
normalized by the TUI input parser and covered by the framework/component input snapshots.
Interactive TTY process setup is exercised as a terminal integration surface, with non-TTY
fallback covered by `cli_non_tty_fallback`.
