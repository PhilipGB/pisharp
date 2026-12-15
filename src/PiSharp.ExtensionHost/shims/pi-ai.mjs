// Host shim for @earendil-works/pi-ai imports from extensions.
import { Type } from "./typebox.mjs";
import { randomUUID } from "node:crypto";

export { Type };

export const PI_AI_VERSION = "1.10.0";
export const PI_ATTRIBUTION = "pi";

export function StringEnum(values, options) {
  const schema = { type: "string", enum: [...values] };
  if (options?.description) schema.description = options.description;
  if (options?.default !== undefined) schema.default = options.default;
  return schema;
}

export function uuidv7() {
  // RFC 9562 UUIDv7 layout using millisecond timestamp and random bits.
  const bytes = randomUUID().replace(/-/g, "").match(/.{2}/g).map((b) => parseInt(b, 16));
  const ms = Date.now();
  bytes[0] = (ms / 2 ** 40) & 0xff;
  bytes[1] = (ms / 2 ** 32) & 0xff;
  bytes[2] = (ms / 2 ** 24) & 0xff;
  bytes[3] = (ms / 2 ** 16) & 0xff;
  bytes[4] = (ms / 2 ** 8) & 0xff;
  bytes[5] = ms & 0xff;
  bytes[6] = (bytes[6] & 0x0f) | 0x70;
  bytes[8] = (bytes[8] & 0x3f) | 0x80;
  const hex = bytes.map((b) => b.toString(16).padStart(2, "0")).join("");
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

export function contentText(content, separator = "\n") {
  if (typeof content === "string") return content;
  if (!Array.isArray(content)) return "";
  return content
    .filter((b) => b && b.type === "text" && typeof b.text === "string")
    .map((b) => b.text)
    .join(separator);
}

export function getSystemMessageText(message) {
  if (!message) return "";
  if (typeof message === "string") return message;
  if (typeof message.content === "string") return message.content;
  if (message.content !== undefined && message.content !== "") return contentText(message.content);
  if (message.sections && typeof message.sections === "object") {
    return Object.entries(message.sections)
      .filter(([, v]) => typeof v === "string" && v.length > 0)
      .map(([k, v]) => (k === "preamble" ? v : v))
      .join("\n\n");
  }
  return "";
}

export function renderSystemMessageUpdate() { return ""; }

export function getCurrentSystemMessage(messages) {
  if (!Array.isArray(messages)) return undefined;
  return messages.find((m) => m && m.role === "system");
}

export function getCurrentTools(messages) {
  let tools = [];
  if (!Array.isArray(messages)) return tools;
  for (const message of messages) {
    if (!message || message.role !== "system") continue;
    if (Array.isArray(message.toolsAdded)) tools = message.toolsAdded.slice();
  }
  for (const message of messages) {
    if (!message || message.role !== "system") continue;
    if (Array.isArray(message.toolsRemoved)) {
      const removed = new Set(message.toolsRemoved.map((t) => (typeof t === "string" ? t : t?.name)));
      tools = tools.filter((t) => !removed.has(t?.name));
    }
    if (Array.isArray(message.toolsAdded)) {
      for (const tool of message.toolsAdded) {
        const idx = tools.findIndex((t) => t?.name === tool?.name);
        if (idx >= 0) tools[idx] = tool;
        else tools.push(tool);
      }
    }
  }
  return tools;
}

export function normalizeContext(context) {
  if (!context) return { messages: [] };
  return { messages: Array.isArray(context.messages) ? context.messages : [] };
}

export function estimateTokens(text) { return Math.ceil(String(text ?? "").length / 4); }
export function getRetryDelayMs(attempt, base = 2000) { return base * 2 ** Math.max(0, attempt - 1); }

export function parseJsonStream() { throw new Error("Streaming JSON parsing is not available in the extension host shim"); }
export function validateToolCall(tools, toolCall) { return toolCall?.arguments ?? {}; }

// Common value exports used by extension code; model calls always execute in the C# core.
export function stream() { throw new Error("Model streaming is handled by the PiSharp core"); }
export function complete() { throw new Error("Model completion is handled by the PiSharp core"); }
export function getModel() { return undefined; }
export function getModels() { return []; }
export function getProviders() { return []; }
export function registerApiProvider() {}
export function resetApiProviders() {}
export function getEnvApiKey() { return undefined; }
export function fauxAssistantMessage(content, options = {}) {
  const normalized = typeof content === "string" ? [{ type: "text", text: content }] : content;
  return {
    role: "assistant",
    content: normalized,
    api: options.api ?? "faux",
    provider: options.provider ?? "faux",
    model: options.model ?? "faux-1",
    usage: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, totalTokens: 0, cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0 } },
    stopReason: options.stopReason ?? "stop",
    ...(options.errorMessage !== undefined ? { errorMessage: options.errorMessage } : {}),
    timestamp: options.timestamp ?? Date.now(),
  };
}
export function fauxText(text) { return { type: "text", text }; }
export function fauxThinking(thinking) { return { type: "thinking", thinking }; }
export function fauxToolCall(name, argumentsObject = {}, options = {}) {
  return { type: "toolCall", id: options.id ?? `call_${Date.now()}`, name, arguments: argumentsObject };
}
export function registerFauxProvider() { throw new Error("Faux provider registration is not available in the extension host shim"); }
export const CONFIG_DIR_NAME = ".pi";
