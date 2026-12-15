// Host shim for @earendil-works/pi-tui imports from extensions.
// Custom components render through the TUI bridge; base classes implement the
// minimal Component/Focusable protocol so extensions can construct components.

export const CURSOR_MARKER = "\u001b_pi_cursor\u001b\\";

export function visibleWidth(text) {
  const clean = String(text).replace(/\x1b\[[0-9;?]*[ -/]*[@-~]/g, "").replace(/\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)/g, "");
  let width = 0;
  for (const ch of clean) {
    const cp = ch.codePointAt(0);
    if (cp === 0) continue;
    const wide = (cp >= 0x1100 && cp <= 0x115f) || (cp >= 0x2e80 && cp <= 0xa4cf) || (cp >= 0xac00 && cp <= 0xd7a3) || (cp >= 0xf900 && cp <= 0xfaff) || (cp >= 0xfe30 && cp <= 0xfe4f) || (cp >= 0xff00 && cp <= 0xff60) || (cp >= 0xffe0 && cp <= 0xffe6) || (cp >= 0x1f300 && cp <= 0x1faff);
    width += wide ? 2 : 1;
  }
  return width;
}
export function truncateToWidth(text, width, ellipsis = "…") {
  const clean = String(text);
  if (visibleWidth(clean) <= width) return clean;
  const target = Math.max(0, width - visibleWidth(ellipsis));
  let out = "";
  let w = 0;
  for (const ch of clean) {
    const cw = visibleWidth(ch);
    if (w + cw > target) break;
    out += ch;
    w += cw;
  }
  return out + ellipsis;
}
export function sliceByColumn(text, start, end) { return [...String(text)].slice(start, end).join(""); }
export function wrapTextWithAnsi(text, width) {
  const lines = [];
  for (const raw of String(text).split("\n")) {
    if (visibleWidth(raw) <= width) { lines.push(raw); continue; }
    let line = "";
    for (const ch of raw) {
      if (visibleWidth(line + ch) > width) { lines.push(line); line = ch; } else line += ch;
    }
    lines.push(line);
  }
  return lines;
}
export function replaceControlCharacters(text) { return String(text).replace(/[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]/g, ""); }
export function styleText() { return ""; }
export function getCapabilities() { return { trueColor: false, images: null, hyperlinks: false }; }
export function detectCapabilities() { return getCapabilities(); }
export function setCapabilities() {}
export function setCapabilityOverrides() {}
export function resetCapabilitiesCache() {}
export function getTerminalColorMode() { return "truecolor"; }
export function hyperlink(text, url) { return `\x1b]8;;${url}\x07${text}\x1b]8;;\x07`; }
export function matchesKey(data, key) { return data === key; }
export function parseKey(data) { return { name: String(data), ctrl: false, alt: false, shift: false, meta: false }; }
export function decodeKittyPrintable(data) { return data; }
export function decodePrintableKey(data) { return data; }
export function isKeyRelease() { return false; }
export function isKeyRepeat() { return false; }
export function isKittyProtocolActive() { return false; }
export function setKittyProtocolActive() {}
export const Key = {};
export function getKeybindings() { return new KeybindingsManager(); }
export function setKeybindings() {}
export class KeybindingsManager {
  constructor(config = {}) { this.config = config; }
  matches(data, keybinding) { return this.getKeys(keybinding).includes(data); }
  getKeys(keybinding) { const v = this.config[keybinding]; return Array.isArray(v) ? v : v ? [v] : []; }
  getKeybindings() { return this.config; }
}
export class Text {
  constructor(text = "", paddingX = 0, paddingY = 0) { this.text = String(text); this.paddingX = paddingX; this.paddingY = paddingY; }
  setText(text) { this.text = String(text); }
  invalidate() {}
  render(width) { return wrapTextWithAnsi(this.text, Math.max(1, width - this.paddingX * 2)); }
}
export class TruncatedText extends Text {}
export class Spacer { constructor(lines = 1) { this.lines = lines; } invalidate() {} render() { return Array(Math.max(0, this.lines)).fill(""); } }
export class Box {
  constructor(paddingX = 1, paddingY = 1, backgroundFn = null) { this.paddingX = paddingX; this.paddingY = paddingY; this.backgroundFn = backgroundFn; this.children = []; }
  addChild(child) { this.children.push(child); }
  removeChild(child) { const i = this.children.indexOf(child); if (i >= 0) this.children.splice(i, 1); }
  clear() { this.children = []; }
  invalidate() { for (const c of this.children) c?.invalidate?.(); }
  render(width) {
    const lines = [];
    for (const c of this.children) lines.push(...(c.render?.(Math.max(1, width - this.paddingX * 2)) ?? []));
    const pad = " ".repeat(Math.max(0, this.paddingX));
    return ["", ...lines.map((l) => pad + l), ""];
  }
}
export class Container extends Box {
  constructor() { super(0, 0); }
}
export class VStack extends Container {
  constructor(children = [], options = {}) { super(); this.children = [...children]; this.options = options; }
}
export class HStack extends Container {
  constructor(children = [], options = {}) { super(); this.children = [...children]; this.options = options; }
}
export class ScrollView extends Container {
  constructor(options = {}) { super(); this.options = options; this.scrollOffset = 0; }
  scrollBy(delta) { this.scrollOffset = Math.max(0, this.scrollOffset + delta); }
  scrollTo(offset) { this.scrollOffset = Math.max(0, offset); }
  render(width) { const lines = super.render(width); const height = this.options.height ?? lines.length; return lines.slice(this.scrollOffset, this.scrollOffset + height); }
}
export class Input {
  constructor() { this.value = ""; this.focused = false; }
  setValue(value) { this.value = String(value); }
  getValue() { return this.value; }
  setText(text) { this.value = String(text); }
  getText() { return this.value; }
  handleInput(data) { if (typeof data === "string" && data.length === 1 && data >= " ") this.value += data; }
  invalidate() {}
  render(width) { return [truncateToWidth(this.value || "> ", width)]; }
}
export class Editor extends Input {
  constructor(tui, theme, keybindings, options = {}) { super(); this.tui = tui; this.theme = theme; this.keybindings = keybindings; this.options = options; }
  addToHistory() {}
}
export class SelectList {
  constructor(items = [], maxVisible = 10, theme = null, layout = null) { this.items = [...items]; this.maxVisible = maxVisible; this.theme = theme; this.layout = layout; this.selectedIndex = 0; this.filter = ""; }
  setFilter(filter) { this.filter = String(filter ?? ""); this.selectedIndex = 0; }
  getSelectedItem() { return this.items[this.selectedIndex]; }
  setSelectedIndex(index) { this.selectedIndex = Math.max(0, Math.min(this.items.length - 1, index)); }
  invalidate() {}
  render(width) {
    return this.items.slice(0, this.maxVisible).map((item, i) => {
      const label = typeof item === "string" ? item : item?.label ?? item?.value ?? "";
      return truncateToWidth((i === this.selectedIndex ? "> " : "  ") + label, width);
    });
  }
}
export class SettingsList {
  constructor(items = [], maxVisible = 10, theme = null, onChange = null) { this.items = [...items]; this.maxVisible = maxVisible; this.theme = theme; this.onChange = onChange; this.selectedIndex = 0; }
  getSelectedItem() { return this.items[this.selectedIndex]; }
  invalidate() {}
  render(width) { return this.items.slice(0, this.maxVisible).map((item, i) => truncateToWidth((i === this.selectedIndex ? "> " : "  ") + (item.label ?? ""), width)); }
}
export class Markdown extends Container {
  constructor(text = "", paddingX = 0, paddingY = 0, theme = null, options = {}) { super(); this.text = String(text); this.paddingX = paddingX; this.paddingY = paddingY; this.theme = theme; this.options = options; }
  setText(text) { this.text = String(text); }
  render(width) { return String(this.text).split("\n").map((line) => truncateToWidth(line, width)); }
}
export class Loader {
  constructor(ui, spinnerColorFn, messageColorFn, message = "") { this.ui = ui; this.message = message; this.frames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"]; }
  setMessage(message) { this.message = message; }
  start() {}
  stop() {}
  invalidate() {}
  render() { return [`⠋ ${this.message}`]; }
}
export class CancellableLoader extends Loader {
  constructor(ui, spinnerColorFn, messageColorFn, message = "") { super(ui, spinnerColorFn, messageColorFn, message); this.abort = () => {}; }
  handleInput() {}
}
export class Image { constructor(data, mimeType, options = {}) { this.data = data; this.mimeType = mimeType; this.options = options; } invalidate() {} render() { return [`[image ${this.mimeType}]`]; } }
export class MouseRegion { constructor(child, handler) { this.child = child; this.handler = handler; } invalidate() {} render(width) { return this.child?.render?.(width) ?? []; } }
export class TuiMainScreen {
  constructor(terminal, options = {}) { this.terminal = terminal; this.options = options; this.children = []; }
  addChild(child) { this.children.push(child); }
  removeChild(child) { const i = this.children.indexOf(child); if (i >= 0) this.children.splice(i, 1); }
  requestRender() {}
  start() {}
  stop() {}
  setFocus() {}
}
export class TuiAltScreen extends TuiMainScreen {}
export class ProcessTerminal {}
export function getOsc8LinkAtColumn() { return null; }
export function compositeTuiLine() { return ""; }
export function renderFakeCursor() { return ""; }
export function isFocusable(component) { return Boolean(component && typeof component.focused === "boolean"); }
export function isViewportTUI(tui) { return Boolean(tui && tui.mode === "fullscreen"); }
export class CombinedAutocompleteProvider { constructor(providers = []) { this.providers = providers; } async getSuggestions() { return null; } applyCompletion(line) { return line; } }
export function fuzzyMatch(pattern, text) {
  const p = String(pattern ?? "").toLowerCase();
  const t = String(text ?? "").toLowerCase();
  let pi = 0;
  for (let i = 0; i < t.length && pi < p.length; i++) if (t[i] === p[pi]) pi++;
  return pi === p.length;
}
export function fuzzyFilter(items, query, selector) {
  return items.filter((item) => fuzzyMatch(query, selector ? selector(item) : item));
}
export function renderLatex(text) { return String(text); }
export function formatProgramStatus() { return ""; }
export function formatProgramResume() { return ""; }
export function formatProgramResumeClear() { return ""; }
export function getGifDimensions() { return null; }
export function getImageDimensions() { return null; }
export function getJpegDimensions() { return null; }
export function getPngDimensions() { return null; }
export function getWebpDimensions() { return null; }
export function calculateImageRows() { return 0; }
export function imageFallback() { return ""; }
export function renderImage() { return []; }
export function encodeITerm2() { return ""; }
export function encodeKitty() { return ""; }
export function deleteKittyImage() {}
export function deleteAllKittyImages() {}
export function allocateImageId() { return 0; }
export function setCellDimensions() {}
export function setImageTranscoder() {}
export class Marked { parse(text) { return [{ type: "paragraph", text: String(text) }]; } }
export function parseColor(value) { return value; }
export function mixColors(a, b) { return a ?? b; }
export function styleTextWithAnsi() { return ""; }

export const CompositeTuiLine = compositeTuiLine;
