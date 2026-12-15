// Host shim for @earendil-works/pi-coding-agent imports from extensions.
import * as piAi from "./pi-ai.mjs";
import * as tui from "./tui.mjs";
import { Type } from "./typebox.mjs";

export { Type, StringEnum } from "./pi-ai.mjs";
export { defineTool } from "./helpers.mjs";
export {
  Box, Container, VStack, HStack, ScrollView, Input, Editor, SelectList,
  SettingsList, Markdown, Loader, CancellableLoader, Image, Spacer, Text,
  TruncatedText, MouseRegion, CombinedAutocompleteProvider, Key,
  matchesKey, parseKey, visibleWidth, truncateToWidth, sliceByColumn,
  wrapTextWithAnsi, styleText, styleTextWithAnsi, hyperlink, getCapabilities,
  detectCapabilities, setCapabilities, setCapabilityOverrides,
  resetCapabilitiesCache, getKeybindings, setKeybindings, KeybindingsManager,
  CURSOR_MARKER, fuzzyFilter, fuzzyMatch, renderLatex, getOsc8LinkAtColumn,
  replaceControlCharacters, isFocusable, isViewportTUI, TuiMainScreen,
  TuiAltScreen, ProcessTerminal, CompositeTuiLine
} from "./tui.mjs";

export const VERSION = "1.10.0";
export const APP_NAME = "pi";
export const CONFIG_DIR_NAME = ".pi";
export const CURRENT_SESSION_VERSION = 3;
export const VIRTUAL_MODEL_STATE_ENTRY = "pi.virtual-model-state";
export const DEFAULT_COMPACTION_SETTINGS = { enabled: true, reserveTokens: 16384, keepRecentTokens: 20000 };
export const DEFAULT_MAX_BYTES = 50 * 1024;
export const DEFAULT_MAX_LINES = 2000;

export function isToolCallEventType(toolName, event) { return event?.toolName === toolName; }
export function isBashToolResult(e) { return e?.toolName === "bash"; }
export function isPowerShellToolResult(e) { return e?.toolName === "powershell"; }
export function isReadToolResult(e) { return e?.toolName === "read"; }
export function isEditToolResult(e) { return e?.toolName === "edit"; }
export function isWriteToolResult(e) { return e?.toolName === "write"; }
export function isGrepToolResult(e) { return e?.toolName === "grep"; }
export function isFindToolResult(e) { return e?.toolName === "find"; }
export function isLsToolResult(e) { return e?.toolName === "ls"; }

export function keyText(keybinding) {
  if (Array.isArray(keybinding)) return keybinding.join("/");
  return String(keybinding ?? "");
}
export function keyHint(keybinding, description) {
  const k = keyText(keybinding);
  return k ? `${k} to ${description}` : description;
}
export function rawKeyHint(keybinding, description) { return keyHint(keybinding, description); }

export function wrapToolDefinition(definition, ctxFactory) {
  return {
    ...definition,
    execute: (toolCallId, params, signal, onUpdate, ctx) =>
      definition.execute(toolCallId, params, signal, onUpdate, ctx ?? ctxFactory?.(toolCallId, signal)),
  };
}
export function wrapToolDefinitions(definitions, ctxFactory) {
  return definitions.map((d) => wrapToolDefinition(d, ctxFactory));
}
export function wrapRegisteredTool(registered, runner) {
  return wrapToolDefinition(registered.definition, (id, signal) => runner?.createToolContext?.(id, signal));
}
export function wrapRegisteredTools(registeredTools, runner) {
  return registeredTools.map((r) => wrapRegisteredTool(r, runner));
}
export function createToolDefinitionFromAgentTool(tool) {
  return { ...tool, execute: async (toolCallId, params, signal, onUpdate) => tool.execute(toolCallId, params, signal, onUpdate) };
}

export function createSyntheticSourceInfo(path, options = {}) { return { path, ...options }; }
export function formatSize(bytes) {
  if (bytes < 1024) return `${bytes}B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)}KB`;
  return `${(bytes / (1024 * 1024)).toFixed(1)}MB`;
}
export function estimateTokens(text) { return Math.ceil(String(text ?? "").length / 4); }
export function truncateLine(line) { return String(line); }
export function truncateHead(text) { const s = String(text); return { content: s, truncated: false, totalLines: s.split("\n").length }; }
export function truncateTail(text) { const s = String(text); return { content: s, truncated: false, totalLines: s.split("\n").length }; }
export function truncateToVisualLines(text) { const s = String(text); return { content: s, truncated: false }; }
export function getLanguageFromPath(path) { const ext = String(path).split(".").pop(); return ext === path ? "" : ext.toLowerCase(); }
export function highlightCode(code) { return String(code); }
export function renderDiff(diff) { return String(diff ?? ""); }
export function generateDiffString(before, after) { return { diff: String(after), additions: 0, removals: 0 }; }
export function formatReadLineRange(start, end) { return `${start}-${end}`; }

export function parseFrontmatter(content) {
  const text = String(content ?? "");
  if (!text.startsWith("---\n") && !text.startsWith("---\r\n")) return { frontmatter: {}, body: text };
  const lines = text.split(/\r?\n/);
  const frontmatter = {};
  let i = 1;
  for (; i < lines.length && lines[i] !== "---"; i++) {
    const idx = lines[i].indexOf(":");
    if (idx > 0) frontmatter[lines[i].slice(0, idx).trim()] = lines[i].slice(idx + 1).trim();
  }
  return { frontmatter, body: lines.slice(i + 1).join("\n") };
}
export function stripFrontmatter(content) { return parseFrontmatter(content).body; }
export function parseSkillBlock(content) { return { frontmatter: {}, body: String(content ?? "") }; }
export function parseSessionEntries(text) { return String(text ?? "").split("\n").filter(Boolean).map((line) => JSON.parse(line)); }
export function contentText(...args) { return piAi.contentText(...args); }
export function formatSkillsForPrompt() { return ""; }
export function applyToolModifiers(tools, modifiers) {
  let out = [...tools];
  for (const modifier of modifiers ?? []) {
    if (typeof modifier !== "string") continue;
    if (modifier.startsWith("+")) {
      const name = modifier.slice(1);
      if (!out.includes(name)) out.push(name);
    } else if (modifier.startsWith("-")) {
      out = out.filter((t) => t !== modifier.slice(1));
    }
  }
  return out;
}

export class Theme {
  constructor(name = "dark") { this.name = name; }
  fg(_color, text) { return text; }
  bg(_color, text) { return text; }
  bold(text) { return text; }
  italic(text) { return text; }
  underline(text) { return text; }
  inverse(text) { return text; }
  dim(text) { return text; }
}
export const theme = new Theme("dark");
export function initTheme() {}
export function getMarkdownTheme() { return {}; }
export function getSelectListTheme() { return {}; }
export function getSettingsListTheme() { return {}; }
export function getEditorTheme() { return {}; }
export class CustomEditor extends tui.Editor {}
export class ExtensionSelectorComponent {
  constructor(title, options = []) { this.title = title; this.options = options; }
  render() { return [String(this.title ?? ""), ...(this.options ?? []).map(String)]; }
  handleInput() {}
  invalidate() {}
}
export class ExtensionInputComponent {
  constructor(title = "") { this.title = title; this.value = ""; }
  render() { return [String(this.title ?? "")]; }
  handleInput() {}
  invalidate() {}
}
export class ExtensionEditorComponent {
  constructor(title = "") { this.title = title; this.value = ""; }
  render() { return [String(this.title ?? "")]; }
  handleInput() {}
  invalidate() {}
}
export class DynamicBorder { invalidate() {} render(width) { return ["─".repeat(Math.max(0, width ?? 0))]; } }

export function getAgentDir() { return process.env.PI_CODING_AGENT_DIR ?? ""; }
export function getPackageDir() { return process.env.PI_PACKAGE_DIR ?? ""; }
export function getReadmePath() { return `${getPackageDir()}/README.md`; }
export function getDocsPath() { return `${getPackageDir()}/docs`; }
export function getExamplesPath() { return `${getPackageDir()}/examples`; }

function coreOnly(name) {
  return function () { throw new Error(`${name} is not available in the extension host; core runtime behavior runs in PiSharp`); };
}
export const createReadTool = coreOnly("createReadTool");
export const createReadToolDefinition = coreOnly("createReadToolDefinition");
export const createWriteTool = coreOnly("createWriteTool");
export const createWriteToolDefinition = coreOnly("createWriteToolDefinition");
export const createEditTool = coreOnly("createEditTool");
export const createEditToolDefinition = coreOnly("createEditToolDefinition");
export const createBashTool = coreOnly("createBashTool");
export const createBashToolDefinition = coreOnly("createBashToolDefinition");
export const createGrepTool = coreOnly("createGrepTool");
export const createGrepToolDefinition = coreOnly("createGrepToolDefinition");
export const createFindTool = coreOnly("createFindTool");
export const createFindToolDefinition = coreOnly("createFindToolDefinition");
export const createLsTool = coreOnly("createLsTool");
export const createLsToolDefinition = coreOnly("createLsToolDefinition");
export const createPowerShellTool = coreOnly("createPowerShellTool");
export const createPowerShellToolDefinition = coreOnly("createPowerShellToolDefinition");
export const createCodingTools = coreOnly("createCodingTools");
export const createReadOnlyTools = coreOnly("createReadOnlyTools");
export const discoverAndLoadExtensions = coreOnly("discoverAndLoadExtensions");
export const createExtensionRuntime = coreOnly("createExtensionRuntime");
export const loadSkills = coreOnly("loadSkills");
export const loadSkillsFromDir = coreOnly("loadSkillsFromDir");
export const serializeConversation = coreOnly("serializeConversation");
export const buildSessionContext = coreOnly("buildSessionContext");
export const buildSessionProjection = coreOnly("buildSessionProjection");
export const buildContextEntries = coreOnly("buildContextEntries");
export const sessionEntryToContextMessages = coreOnly("sessionEntryToContextMessages");
export const migrateSessionEntries = coreOnly("migrateSessionEntries");
export const collectEntriesForBranchSummary = coreOnly("collectEntriesForBranchSummary");
export const prepareBranchEntries = coreOnly("prepareBranchEntries");
export const generateSummary = coreOnly("generateSummary");
export const generateSummaryWithUsage = coreOnly("generateSummaryWithUsage");
export const generateBranchSummary = coreOnly("generateBranchSummary");
export const compact = coreOnly("compact");
export const shouldCompact = coreOnly("shouldCompact");
export const calculateContextTokens = coreOnly("calculateContextTokens");
export const getLastAssistantUsage = coreOnly("getLastAssistantUsage");
export const getLatestCompactionEntry = coreOnly("getLatestCompactionEntry");
export const findCutPoint = coreOnly("findCutPoint");
export const findTurnStartIndex = coreOnly("findTurnStartIndex");
export const runPrintMode = coreOnly("runPrintMode");
export const runRpcMode = coreOnly("runRpcMode");
export const createAgentSession = coreOnly("createAgentSession");
export const createAgentSessionServices = coreOnly("createAgentSessionServices");
export const createAgentSessionRuntime = coreOnly("createAgentSessionRuntime");
export const createAgentSessionFromServices = coreOnly("createAgentSessionFromServices");
export const majorModel = coreOnly("majorModel");
export const withFileMutationQueue = coreOnly("withFileMutationQueue");
export const resolveCliModel = coreOnly("resolveCliModel");
export const resolveModelScopeWithDiagnostics = coreOnly("resolveModelScopeWithDiagnostics");
export const copyToClipboard = coreOnly("copyToClipboard");
export const convertToPng = coreOnly("convertToPng");
export const resizeImage = coreOnly("resizeImage");
export const formatDimensionNote = coreOnly("formatDimensionNote");
export const detectSupportedImageMimeTypeFromFile = coreOnly("detectSupportedImageMimeTypeFromFile");
export const getShellConfig = coreOnly("getShellConfig");
export const getPowerShellConfig = coreOnly("getPowerShellConfig");

export class AgentSession {}
export class AgentSessionRuntime {}
export class ModelRuntime {}
export class ModelRegistry {}
export class SettingsManager {}
export class SessionManager {}
export class PackageManager {}
export class DefaultPackageManager extends PackageManager {}
export class DefaultResourceLoader {}
export class RpcClient {}
export class ExtensionRunner {}
export class InteractiveMode {}
export class ProjectTrustStore {}
export class FileCredentialStore {}
export class OAuthStorage {}
export class CredentialStore {}
export class LoginDialogComponent {}
export class ModelSelectorComponent {}
export class ThinkingSelectorComponent {}
export class SessionSelectorComponent {}
export class SettingsSelectorComponent {}
export class ThemeSelectorComponent {}
export class TreeSelectorComponent {}
export class UserMessageComponent {}
export class AssistantMessageComponent {}
export class ToolExecutionComponent {}
export class BashExecutionComponent {}
export class CustomMessageComponent {}
export class BranchSummaryMessageComponent {}
export class CompactionSummaryMessageComponent {}
export class SkillInvocationMessageComponent {}
export class FooterComponent {}
export class UserMessageSelectorComponent {}
export class ShowImagesSelectorComponent {}
export class OAuthSelectorComponent {}
export class ArminComponent {}
export class ExtensionEditorComponent2 {}
export class ExtensionInputComponent2 {}
