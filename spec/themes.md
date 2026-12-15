# Themes

Matrix row: **CFG-008**. Fixtures: `themes_contracts`, `themes_lifecycle`, `themes_settings`.
Source: `packages/coding-agent/src/modes/interactive/theme/`, `packages/tui/src/colors.ts`,
`packages/tui/src/oklab.ts`, `packages/tui/src/terminal-colors.ts`,
`docs/themes.md`.

## Color model {#colors}

A concrete color is one of three tagged values:

- `{kind: "indexed", index}` — an ANSI 256-color index `0..255`.
- `{kind: "rgb", r, g, b}` — sRGB channels, finite numbers `0..255` (fractional channels
  are preserved).
- `{kind: "oklch", l, c, h}` — perceptual lightness `0..1`, chroma `>= 0`, hue degrees
  normalized to `[0, 360)`.

Constructors reject non-finite inputs and out-of-range components with these messages:
`ANSI color index must be an integer from 0 to 255: <value>`, `<channel> must be finite`,
`<channel> must be between 0 and 255: <value>`, `l must be between 0 and 1: <value>`,
`c must not be negative: <value>`, `s must be between 0 and 1: <value>`.

`parseColor(value)` accepts a number (integer index) or string:

- `#RGB` or `#RRGGBB` (case-insensitive), expanded to RGB.
- `oklch(L C H[deg])` with optional whitespace and `%` on `L` (`100%` = 1); pattern is
  case-insensitive and must match the entire string.
- `okhsl(H[deg] S[%] L[%])` with optional `%` on saturation and lightness; converts via
  OKHSL to RGB, yielding an RGB color.
- Anything else throws `Invalid color value: <value>`. Empty strings are not colors (they
  represent the terminal default in themes).

Numbers use `[+-]?(digits[.digits]|.digits)(e[+-]digits)?`; rejected examples include
trailing text or a trailing newline. Indexed numbers must be integral.

### Conversions

OKLab/OKHSL use Björn Ottosson's matrices and constants:

```
linear sRGB -> LMS:
  [0.4122214694707629, 0.5363325372617349, 0.0514459932675022]
  [0.2119034958178251, 0.6806995506452344, 0.1073969535369405]
  [0.0883024591900564, 0.2817188391361215, 0.6299787016738222]
LMS -> OKLab:
  [0.210454268309314, 0.793617774702305, -0.0040720430116193]
  [1.9779985324311684, -2.42859224204858, 0.450593709617411]
  [0.0259040424655478, 0.7827717124575296, -0.8086757549230774]
OKLab -> LMS:
  [1, 0.3963377773761749, 0.2158037573099136]
  [1, -0.1055613458156586, -0.0638541728258133]
  [1, -0.0894841775298119, -1.2914855480194092]
LMS -> linear sRGB:
  [4.0767416360759583, -3.3077115392580629, 0.2309699031821043]
  [-1.2684379732850315, 2.6097573492876882, -0.341319376002657]
  [-0.0041960761386756, -0.7034186179359362, 1.7076146940746117]
```

sRGB transfer: encoded->linear `c <= 0.04045 ? c/12.92 : ((c+0.055)/1.055)^2.4`;
linear->encoded `c > 0.0031308 ? 1.055*c^(1/2.4)-0.055 : 12.92*c`. RGB conversion rounds
and clips channels to `0..255`.

OKHSL lightness conversion uses `K1=0.206`, `K2=0.03`, `K3=(1+K1)/(1+K2)`:
`oklabToOkhslLightness(x) = 0.5*(K3*x-K1 + sqrt((K3*x-K1)^2 + 4*K2*K3*x))`,
`okhslToOklabLightness(x) = (x*x + K1*x)/(K3*(x+K2))`.
OKHSL->sRGB uses the cusp/max-chroma/max-saturation approximation and chroma stop
interpolation from `oklab.ts` (saturation `< 0.8` and `>= 0.8` branches); sRGB->OKHSL
returns hue `0` and saturation `0` when chroma `< 1e-9` or lightness is 0/1.
`saturation` clamps to `0..1`; hue is normalized modulo 360.

OKLCH->sRGB reduces chroma by bisection (20 iterations, tolerance `1e-7`) when the
converted linear sRGB is outside gamut; the achromatic color is the fallback. For example
`oklch(1 0.3 150)` -> white, `oklch(0 0.3 150)` -> black, and
`oklch(62.7955% 0.257683 29.2339)` -> red.

Indexed conversion: 0..15 use the standard 16-color table (0/128/192/255 values), 16..231
the 6x6x6 cube with `[0,95,135,175,215,255]`, 232..255 grays `8 + (index-232)*10`.

`colorToHex` formats rounded RGB as lowercase `#rrggbb`. `colorToOklch` computes OKLCH
from RGB (or returns the OKLCH value unchanged); `colorToOkhsl` converts via RGB.

`mixColors(first, second, amount, space)`: amount must be finite in `0..1`. In `oklch`
space interpolate L and C linearly and hue via shortest arc; achromatic endpoints
(chroma `< 1e-7`) take the other endpoint's hue. In `srgb` space interpolate RGB channels
linearly.

### ANSI styling

`foregroundAnsi(color, mode)` / `backgroundAnsi` emit `38`/`48`:

- indexed colors always emit `\x1b[38;5;<index>m` or `\x1b[48;5;<index>m` in both modes.
- in `truecolor`, RGB/OKLCH emit `\x1b[38;2;r;g;bm` / `48`.
- in `256color`, RGB/OKLCH map to the nearest ANSI 256 index: closest cube channel
  values, compare with the closest gray `8+10*i`; if channel spread `<10` and weighted
  gray distance (`0.299r²+0.587g²+0.114b²`) beats the cube color, use `232+i`, else use
  `16+36r+6g+b`.

`styleTextWithAnsi(text, fgAnsi, bgAnsi, attrs)` builds opening sequences in order
fg, bg, bold(`1`), dim(`2`), italic(`3`), underline(`4`), inverse(`7`),
strikethrough(`9`) and prepends matching closing sequences in reverse order
(`39`, `49`, `22`, `23`, `24`, `27`, `29`). Fixture `themes_contracts` covers parsing,
conversions, mixing, ANSI mapping and reset ordering. (`CFG-008`)

### Terminal color replies {#terminal-colors}

`parseOscColorResponse(data)` matches a complete OSC 10/11/4 reply:
`ESC ] (10|11) ; value (BEL | ST)` or `ESC ] 4 ; index ; value (BEL | ST)`, target is
`foreground`, `background`, or the numeric palette index `0..999`. Value forms: `#rrggbb`,
`#rrrrggggbbbb` (16-bit channels rounded to 0..255), or `rgb:`/`rgba:` followed by three
`/`-separated hex channels of arbitrary equal-or-not width normalized by
`value/(16^digits-1)*255` and rounded. Unparseable colors return the target with
`rgb: null`; non-matching input returns `null`.

`parseTerminalColorSchemeReport(data)` matches one or more concatenated
`ESC [ ?997;1n` / `ESC [ ?997;2n` reports and returns `dark` for the last report `1` and
`light` for `2`; otherwise `null`. Both parsers are exercised by `themes_contracts`.
(`CFG-008`)

## System theme generation {#system}

`generateSystemThemeColors(input)` creates the `system` theme from optional terminal
`foreground`, `background`, ANSI `palette[16]`, `saturation` (default 1, clamped 0..1),
and `appearanceHint`.

Three tiers:

1. No `background`: return indexed colors. For each token family entry: panel tokens
   (`userMessageBg`, `toolPendingBg`, `toolSuccessBg`, `toolErrorBg`, `selectedBg`,
   `searchMatchBg`, `customMessageBg`) map to `""`; non-neutral tokens map to their
   palette slot (or token slot) when `saturation > 0`, otherwise `""`; neutral tokens map
   to `""`. Every neutral token except `text`, `userMessageText`, `toolTitle` is listed in
   `dim` (rendered SGR 2). `appearance` is `appearanceHint` (undefined when absent).
2. `background` without a full 16-color palette: families provide their own hue; color
   at an OKLab lightness uses OKHSL saturation
   `(satMin + (satMax-satMin)*bellWeight(okhslLightness))*saturation`, where
   `bellWeight(l) = (exp(-(l-0.5)^2/(2*0.25^2)) - exp(-0.5^2/(2*0.25^2))) / (1 - exp(-0.5^2/(2*0.25^2)))`.
3. `background` with 16-color palette: sample each palette color's OKHSL hue/saturation
   and OKLCH chroma; move it to the target lightness while falling off along the family's
   saturation curve from its own lightness and capping OKLCH chroma at the source chroma
   times the same falloff (`anchored`).

Appearance is `terminalAppearance(background, foreground)`: if foreground is present and
its OKLab lightness differs from background by `> 0.05`, choose dark when foreground is
lighter and light otherwise, provided white/black text respectively reaches WCAG 4.5:1 on
the background; otherwise choose dark when white has at least as much contrast as black.
WCAG relative luminance uses sRGB linearization with threshold `0.04045` and
`0.2126R+0.7152G+0.0722B`; contrast is `(max+0.05)/(min+0.05)`.

Color families (`hue`, saturation `min..max`, ANSI `slot`):

| Family | Hue | Min | Max | Slot |
|---|---|---|---|---|
| neutral | 231.49 | 0.02 | 0.08 | 8 |
| blue | 231.49 | 0.10 | 0.68 | 4 |
| green | 158.68 | 0.10 | 0.76 | 2 |
| red | 20 | 0.10 | 0.92 | 1 |
| yellow | 82.36 | 0.50 | 1.00 | 3 |
| orange | 52 | 0.12 | 0.85 | 3 |
| violet | 295 | 0.20 | 0.60 | 5 |
| calamine | 202.43 | 0.10 | 0.74 | 6 |
| thinkingSlate | 231.49 | 0.08 | 0.20 | 4 |
| thinkingBlue | 231.49 | 0.20 | 0.45 | 4 |
| thinkingPeriwinkle | 263.25 | 0.30 | 0.60 | 6 |
| thinkingViolet | 295 | 0.40 | 0.75 | 5 |
| thinkingMagenta | 337.5 | 0.50 | 0.85 | 13 |
| thinkingRed | 20 | 0.95 | 1.00 | 1 |

Token families: panels `selectedBg,userMessageBg -> blue`, `searchMatchBg -> orange`,
`customMessageBg -> violet`, `toolPendingBg -> neutral`, `toolSuccessBg -> green`,
`toolErrorBg -> red`; neutral tokens `text,userMessageText,customMessageText,toolTitle,
syntaxOperator,syntaxPunctuation,muted,dim,thinkingText,toolOutput,mdLinkUrl,mdQuote,
mdQuoteBorder,mdHr,mdCodeBlockBorder,toolDiffContext,syntaxComment,scrollbarTrack,
scrollbarThumb,searchMatchText,borderMuted`; violet tokens `accent,borderAccent,
customMessageLabel,mdCode,mdListBullet,syntaxType`; blue `border,mdLink,syntaxKeyword`;
calamine `syntaxVariable`; green `success,mdCodeBlock,toolDiffAdded,bashMode,
syntaxNumber`; red `error,toolDiffRemoved`; yellow `warning,mdHeading,syntaxFunction`;
orange `syntaxString`; thinking tokens `thinkingOff -> neutral`, `thinkingMinimal ->
thinkingSlate`, `thinkingLow -> thinkingBlue`, `thinkingMedium -> thinkingPeriwinkle`,
`thinkingHigh -> thinkingViolet`, `thinkingXhigh -> thinkingMagenta`, `thinkingMax ->
thinkingRed`. Token slot overrides: `syntaxString=2`, `syntaxNumber=5`,
`searchMatchBg=3`.

Contrast levels are polynomials in surface OKLab lightness (`sum c_i * L^i`) with a
reachable surface interval; beyond it the target is undefined and relaxed:

| Level | Dark coefficients | Dark reachable | Light coefficients | Light reachable |
|---|---|---|---|---|
| panel | 0.29131,-0.39746,2.33185,-0.85524,-1.2076,0.86276 | 0..0.979 | -3.74073,27.94549,-78.44258,112.6798,-79.60015,22.11277 | 0.348..1 |
| track | 0.39028,-0.23015,0.83573,2.43829,-4.38292,2.01582 | 0..0.946 | -5.24921,38.37322,-107.28833,152.10005,-106.17127,29.18061 | 0.368..1 |
| thinking0 | 0.52988,-0.05809,-0.30924,4.63567,-6.52933,2.89108 | 0..0.873 | -28.27749,182.85284,-469.62416,603.15916,-384.59976,97.35147 | 0.51..1 |
| thinking1 | 0.55278,-0.03667,-0.45659,4.95347,-6.90265,3.0706 | 0..0.858 | -37.10484,235.86282,-596.62344,754.3633,-474.00763,118.3551 | 0.535..1 |
| thinking2 | 0.57486,-0.01765,-0.58987,5.25227,-7.27175,3.25532 | 0..0.842 | -59.89653,377.05024,-945.07843,1182.03145,-734.96375,181.68658 | 0.556..1 |
| thinking3 | 0.59621,-0.00062,-0.71148,5.53588,-7.6392,3.44606 | 0..0.827 | -72.07122,445.84082,-1099.57352,1353.88793,-829.53392,202.26164 | 0.58..1 |
| thinking4 | 0.61691,0.01462,-0.82288,5.80651,-8.00641,3.64333 | 0..0.811 | -110.14338,674.21488,-1645.75941,2004.32367,-1215.15899,293.3183 | 0.6..1 |
| thinking5 | 0.63702,0.02826,-0.92498,6.06465,-8.37246,3.84651 | 0..0.795 | -175.47701,1063.54495,-2570.70594,3098.80776,-1860.15527,444.76392 | 0.62..1 |
| thinking6 | 0.65658,0.04044,-1.01835,6.30989,-8.73529,4.05439 | 0..0.779 | -183.81712,1094.70055,-2602.68539,3088.71276,-1826.91131,430.75931 | 0.643..1 |
| subtle | 0.56762,-0.02475,-0.5383,5.12628,-7.10931,3.17324 | 0..0.848 | -232.85459,1376.54473,-3249.11801,3827.91186,-2248.29472,526.55751 | 0.657..1 |
| thumb | 0.60323,0.00278,-0.73328,5.57157,-7.68067,3.46933 | 0..0.823 | -82.89897,511.01355,-1255.98095,1540.76821,-940.68087,228.58523 | 0.586..1 |
| readable | 0.66937,0.04704,-1.06871,6.43941,-8.9332,4.17229 | 0..0.77 | -1554.52576,8733.56817,-19604.93507,21977.72696,-12300.99599,2749.81288 | 0.751..1 |
| emphasis | 0.7303,0.07695,-1.31626,7.1681,-10.14436,4.92846 | 0..0.712 | -4948.31942,26870.91986,-58334.48399,63280.17197,-34298.01053,7430.30146 | 0.811..1 |
| textOnPanel | 0.86713,0.05232,-0.89428,4.79014,-5.5432,1.75023 | 0..0.542 | -8570.89457,43954.60805,-90084.00702,92220.6791,-47152.15802,9632.27113 | 0.867..1 |
| text | 0.89242,0.02311,-0.44862,2.34417,-0.06084,-2.63844 | 0..0.5 | -2004.67048,6664.47299,-6060.70202,-1792.61209,5133.82359,-1939.85583 | 0.894..1 |

Rules (token on surfaces at level; `BG` means `background`, `TP` = tool panels
`toolPendingBg,toolSuccessBg,toolErrorBg`, `MP` = message panels `userMessageBg,
customMessageBg`):

- panels on `BG` at `panel`.
- `text` on `BG` at `text`, on `selectedBg` at `textOnPanel`.
- `userMessageText` on `userMessageBg` at `textOnPanel`; `toolTitle` on `TP` at `textOnPanel`.
- `accent,success,error,warning` on `BG,selectedBg,TP` at `readable`.
- `muted` on `BG,selectedBg,customMessageBg,TP` at `readable`; `dim` same surfaces at `subtle`.
- `thinkingText` on `BG` at `readable`; `customMessageText` on `customMessageBg,TP` at
  `readable`; `customMessageLabel` on `BG,customMessageBg,selectedBg,TP` at `readable`.
- `toolOutput` on `BG,TP` at `readable`.
- `mdHeading,mdLink,mdLinkUrl,mdCode,mdQuote,mdCodeBlockBorder,mdListBullet` on `BG,MP` at
  `readable`; `mdCodeBlock` on `BG,MP,TP` at `readable`.
- `toolDiffAdded,toolDiffRemoved,toolDiffContext` on `BG,TP` at `readable`.
- all `syntax*` tokens on `BG,MP,TP` at `readable`.
- `searchMatchText` on `searchMatchBg` at `readable`.
- `bashMode,border,borderAccent` on `BG` at `readable`; `borderMuted` on `BG` at `subtle`.
- `mdQuoteBorder,mdHr` on `BG,MP,TP` at `readable`.
- `scrollbarTrack` on `BG` at `track`; `scrollbarThumb` on `scrollbarTrack` at `thumb`.
- thinking tokens on `BG` at `thinking0..thinking6` respectively.

Solve order is dependency order: surfaces before tokens drawn on them. Relaxation `t`
compresses levels stronger than the readable floor (`readable` for dark, `subtle` for
light) toward that floor for `0..1`, then moves all levels toward the surface for `1..2`
(`target = surfaceL + compressed*(1-max(0,t-1))`). Each token takes max target (dark) or
min target (light) over its rules; out-of-range targets (`undefined` or `<0` or `>1`) make
that solve attempt fail. If `t=0` fails, bisect `t` in `[0,2]` for 20 iterations to find
the smallest relaxing `t`; full relaxation always succeeds. Panels are limited by
bisecting toward the background over 20 iterations until white (dark) or black (light)
text reaches 4.5:1 on the panel. Body text (`text,userMessageText,toolTitle`) uses the
terminal foreground (`""`) when its OKLab lightness already meets the `emphasis` target;
otherwise uses the foreground hue anchored to the neutral family at the needed lightness.
Finally text colors are moved toward white/black (OKHSL lightness bisection, 20 rounds) to
ensure 4.5:1 on every surface they are drawn on. Fixture `themes_contracts` validates all
tiers and representative outputs (`dracula`, `solarized_light`, `background_only`,
`mid_gray`, `frappe`, saturation 0, indexed fallback). (`CFG-008`)

## Theme file schema {#schema}

Theme JSON is strictly validated. Top-level properties: optional `$schema` (string),
required `name` (string matching `^[^/]+$`), optional `appearance` (`"dark"` or `"light"`),
optional `vars` (object mapping strings to color values), required `colors` (object), and
optional `export` (`pageBg`, `cardBg`, `infoBg` color values). Unknown properties anywhere
are rejected with `schema is false` for the key followed by `must not have additional
properties` at the containing object.

Color values are `string | integer(0..255)`. Required color tokens are all tokens without
a fallback; five optional tokens inherit: `scrollbarTrack <- muted`, `scrollbarThumb <-
text`, `searchMatchBg <- selectedBg`, `searchMatchText <- text`, `thinkingMax <-
thinkingXhigh`. Missing required token names are sorted and reported in a dedicated
"Missing required color tokens" section; all other validation errors are formatted
`  - <path>: <message>` under `Other errors:`. Validation mimics TypeBox error order
(required, additionalProperties, then properties in schema declaration order; `colors`
properties follow token declaration order), caps collected errors at 8 (including the
single missing-colors required error), and special-cases a string `name` containing `/`
with `Invalid theme name "<name>": theme names cannot contain "/" because it is reserved
for automatic light/dark theme settings.`. Union errors (`appearance`, color values) list
each failed branch's errors followed by `must match a schema in anyOf`. Fixture
`themes_contracts` includes valid/invalid themes, union errors, error-cap ordering,
missing root/color properties and optional-token omission. (`CFG-008`)

## Theme loading, rendering and colors {#loading}

Built-in themes `dark` and `light` are embedded/shared from the package theme directory
(`<package>/dist/modes/interactive/theme/*.json`; source lookup may use `src` when present).
Custom themes live under `<agent-dir>/themes/<name>.json`; `GetThemesDir()` returns the
package theme directory and `GetCustomThemesDir()` returns `<agent-dir>/themes`.

`loadThemeFromPath(path, mode?)` reads UTF-8 (stripping a leading BOM), parses JSON
(failures throw `Failed to parse theme <path>: SyntaxError: <message>`), validates when a
validator is installed (otherwise only requires an object with a `colors` property),
resolves `vars` references recursively (missing var -> `Variable reference not found:
<name>`; cycle -> `Circular variable reference detected: <name>`; numbers, empty strings,
`#...`, and `oklch(`/`okhsl(` values are literals), applies fallbacks, then constructs the
theme. `createTheme` splits tokens into foreground/background slots by token descriptor.
`getThemeByName(name)` returns `undefined`/null on any failure. The name `system` is
reserved and takes precedence over custom/registered themes of that name. Registered
themes set via `setRegisteredThemes` are returned directly; names containing `/` are
rejected with the same invalid-theme-name message. `loadThemeJson` used by HTML export
throws `Theme "<name>" does not have a source path for export` for registered themes
without a path and `Theme not found: <name>` for unknown custom themes.

`Theme` precomputes ANSI escapes per token in the requested mode (`truecolor` when
terminal capabilities report truecolor, otherwise `256color`; an explicit mode argument
overrides). Tokens set to `""` are terminal defaults (`\x1b[39m` / `\x1b[49m`). Theme
`appearance` is the declared appearance, else detected from average OKLCH lightness of
concrete foreground vs background colors (ignoring indexed colors 0..15; background
lighter than foreground => dark), else `getTerminalTheme()`. `theme.colors` resolves
terminal-default tokens from the terminal's reported colors or guessed defaults based on
appearance (`dark`: fg `#e5e5e7`, bg `#000000`; `light`: fg `#000000`, bg `#ffffff`),
then mixes `dim` tokens toward the background by 0.4. `style(text, {fg,bg,bold,dim,italic,
underline,inverse,strikethrough})` accepts token names (own slot only; unknown/wrong-slot
token throws `Unknown theme color: <token>`) or concrete colors; foreground tokens in the
`dim` set imply `dim`. `fg`/`bg` emit token ANSI with reset (`39`/`49`), dim foreground
tokens include SGR 2 and reset as `\x1b[22;39m`; `getFgAnsi` adds SGR 2 without closing.
`bold/italic/underline/inverse/strikethrough` wrap text with `1/22`, `3/23`, `4/24`,
`7/27`, `9/29`. `getThinkingBorderColor(level)` maps off/minimal/low/medium/high/xhigh/max
to the matching `thinking*` token (default off); `getBashModeBorderColor` uses `bashMode`.
Fixture `themes_lifecycle` exercises built-ins, custom vars/OKHSL/export/empty tokens,
appearance detection, 256/truecolor ANSI, style/fallback errors and BOM loading.
(`CFG-008`)

## Selection, lifecycle and discovery {#selection}

- `parseAutoThemeSetting(value)` splits `light/dark` on a single `/`, trims both sides,
  rejects missing/empty/extra slashes. `resolveThemeSetting(setting, terminalTheme)` picks
  light theme when `terminalTheme == "light"`, else dark theme for auto pairs; returns
  undefined for malformed slash settings, otherwise the setting string (including empty).
- `detectColorFgBgTheme(env)`: last `;`-separated `COLORFGBG` field trimmed; must match
  `^[0-9]{1,2}$` and be `<= 15`; indices `0..6` and `8` are dark, `7` and `9..15` light.
- `detectTerminalTheme(colors, reportedScheme, env)`: reported background decides with
  `terminalAppearance`; else reported scheme; else `COLORFGBG`; else `dark`.
- `initTheme(name?, watcher?)`: loads name or `system`; on failure silently installs
  `system` and sets current name to `system`. `setTheme(name, watcher?)` returns
  `{success}` or `{success:false,error}`; on failure also falls back to `system` and does
  not fire change callbacks. On success with watcher enabled, watches
  `<agent-dir>/themes/<name>.json` (only custom themes) and debounces 100 ms reloads,
  ignoring invalid/intermediate files and stale reloads; `stopThemeWatcher` cancels.
  `setThemeInstance(theme)` sets current name to `<in-memory>`, stops watcher, fires change
  callback. `onThemeChange` registers one callback. Accessing the global theme before
  initialization throws `Theme not initialized. Call initTheme() first.`.
- `getThemeExportColors(name?)`: for `system` returns no colors; reads theme JSON
  `export`, resolves vars (recursive aliases), converts indexed values to hex and OKHSL
  values to hex; empty/missing values are omitted; errors produce empty result.
  `getResolvedThemeColors(name?)` returns all token concrete hex colors;
  `isLightTheme(name?)` reports appearance `light`. These default to the initialized theme
  name, else `system`.
- `getAvailableThemesWithPaths()` order: `system` first, then built-ins (`dark`, `light`),
  then custom themes discovered from `<agent-dir>/themes` using their content `name`
  (invalid files ignored; filenames need not match), then registered themes; duplicates
  by name are ignored (first wins). Remaining entries sort with `localeCompare` (en-US
  collation). `getAvailableThemes()` maps to names.
- Resource discovery (`DefaultResourceLoader.reload`): when `noThemes` is false, theme
  files come from settings local paths (project settings relative to `<cwd>/.pi`,
  global settings relative to `<agent-dir>`), auto-discovered `.json` files under
  `<cwd>/.pi/themes` (only when project trusted) and `<agent-dir>/themes` (filtered by
  `!glob`, `+exact`, `-exact` overrides from respective settings; hidden/node_modules/
  ignore rules skipped), local package themes, then `additionalThemePaths` resolved
  relative to cwd; duplicates by resolved path are removed preserving first occurrence.
  Precedence order is project local, project auto, user local, user auto, package,
  additional. With `noThemes` only additional paths load (none => empty themes and no
  diagnostics). Each loaded theme uses color mode from capability detection
  (`detectCapabilities` overridden by settings `terminal.trueColor` etc; env
  `PI_TRUE_COLOR=1/0` overrides detection). Unknown additional paths warn `theme path does
  not exist` with path (and do not add the extra missing-path error); a non-JSON file
  warns `theme path is not a json file`; loading/validation errors warn with the error
  message and file path. Duplicate theme names emit a `collision` diagnostic with
  `resourceType:"theme"`, name, winner/loser paths and keep the first (project overrides
  user). SettingsManager exposes `getThemeSetting` (merged string or undefined),
  `getTheme` (undefined when setting contains `/`), `getThemePaths`, and terminal
  capability overrides from `terminal.images/trueColor/hyperlinks`.
- InteractiveThemeController: constructs with optional initial setting (else settings
  theme), resolves initial theme name (malformed/absent => system), marks terminal colors
  pending (system renders grayscale/indexed), initializes global theme, subscribes to
  terminal color-scheme changes. `applyFromSettings` resolves setting, enables color-scheme
  auto-sync when auto pair or system, applies theme (showing error message
  `Failed to load theme "<name>": <error>\nFell back to the system theme.` when the
  setting came from settings and failed), and starts a color query. Queries call
  `ui.queryTerminalColors({timeoutMs:100,onLateReply})`; failures apply empty colors;
  when colors arrive, they merge with previous known colors (missing fields keep prior),
  are skipped if unchanged, otherwise applied globally, causing system/pair theme
  re-application when appearance changes, then UI invalidate/render. `waitForTerminalColors`
  awaits the latest query. Late replies still apply. Color-scheme notifications enable/
  disable with auto-sync; scheme changes re-query colors and re-apply when terminal theme
  changes. `setThemeName` updates the explicit setting only on success; `setThemeSetting`
  sets and applies; `setThemeInstance` disables auto-sync and selects `<in-memory>`;
  `preview` applies theme with watcher without changing selection; `dispose` disables
  auto-sync and unsubscribes; `rebindTui` re-subscribes and forwards auto-sync state.
  Fixtures `themes_lifecycle` and `themes_settings` cover lifecycle, registered themes,
  discovery/diagnostics/trust/noThemes/additional paths, env/truecolor overrides,
  controller async query/timeout/late reply/auto-sync/scheme/system/pair/failure flows and
  settings slash behavior. (`CFG-008`)
