// Node.js extension host sidecar.  It only executes unchanged extension code and
// forwards all core actions/state to PiSharp over a newline-delimited JSON-RPC channel.
import fs from "node:fs";
import path from "node:path";
import { pathToFileURL } from "node:url";
import { register } from "node:module";
import { AsyncLocalStorage } from "node:async_hooks";
import { fileURLToPath } from "node:url";
import { dirname } from "node:path";

const here = dirname(fileURLToPath(import.meta.url));
register(pathToFileURL(path.join(here, "loader-hooks.mjs")).href);

// Protect protocol stdout: extension logging goes to stderr.
const writeProtocol = (text) => {
  const buf = Buffer.from(text, "utf8");
  let offset = 0;
  while (offset < buf.length) {
    try {
      const written = fs.writeSync(1, buf, offset, buf.length - offset);
      if (written <= 0) continue;
      offset += written;
    } catch (error) {
      if (error && (error.code === "EAGAIN" || error.code === "EWOULDBLOCK")) {
        Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 1);
        continue;
      }
      throw error;
    }
  }
};
for (const method of ["log", "info", "warn", "error", "debug", "trace"]) {
  console[method] = (...args) => {
    try { process.stderr.write(args.map((a) => typeof a === "string" ? a : JSON.stringify(a)).join(" ") + "\n"); } catch { /* ignore */ }
  };
}
process.stdout.write = (chunk, encoding, callback) => {
  if (typeof encoding === "function") encoding(undefined, chunk);
  else if (typeof callback === "function") callback();
  return true;
};

let nextHostId = 1;
let nextHostRequestId = 1;
const pendingHostRequests = new Map();
const extensions = [];
const runtime = {
  flagValues: new Map(),
  pendingProviderRegistrations: [],
  pendingNativeProviderRegistrations: [],
  pendingVirtualModelRegistrations: [],
  mcpServers: new Map(),
  pendingNamespaces: new Map(),
  loaded: false,
  generation: 0,
  cwd: "",
  agentDir: "",
  mode: "print",
  eventBus: new Map(),
  eventBusSubscriptions: new Set(),
  initialEntries: [],
};

const actionContext = new AsyncLocalStorage();
function createActionStore() {
  return { pendingActions: new Set(), pendingCallbacks: new Set(), tail: Promise.resolve() };
}
const rootActionStore = createActionStore();
function actionStore() { return actionContext.getStore() ?? rootActionStore; }

function enqueueActionPayload(payload) {
  const store = actionStore();
  const promise = store.tail.then(() => requestCore("action", payload));
  store.tail = promise.then(() => undefined, () => undefined);
  return promise;
}

function trackAction(promise) {
  const store = actionStore();
  store.pendingActions.add(promise);
  promise.finally(() => store.pendingActions.delete(promise));
  return promise;
}

function trackPromise(promise) {
  const store = actionStore();
  store.pendingCallbacks.add(promise);
  promise.finally(() => store.pendingCallbacks.delete(promise));
  return promise;
}

function sendObject(obj) {
  writeProtocol(JSON.stringify(obj) + "\n");
}

function sendResponse(id, result) {
  sendObject({ jsonrpc: "2.0", id, result });
}

function sendError(id, code, message, data) {
  sendObject({ jsonrpc: "2.0", id, error: { code, message, ...(data !== undefined ? { data } : {}) } });
}

function sendNotification(method, params) {
  sendObject({ jsonrpc: "2.0", method, params });
}

function requestCore(method, params) {
  return new Promise((resolve, reject) => {
    const id = `h${nextHostId++}`;
    pendingHostRequests.set(id, { resolve, reject });
    sendObject({ jsonrpc: "2.0", id, method, params });
  });
}

function queueAction(name, args, options = {}) {
  const payload = { name, args, extensionPath: options.extensionPath };
  if (options.context !== undefined) payload.context = options.context;
  const promise = trackAction(enqueueActionPayload(payload));
  if (options.onResult) {
    trackPromise(promise.then((result) => options.onResult(result)).catch(() => {}));
  }
  return promise;
}

async function flushActions() {
  const store = actionStore();
  while (store.pendingActions.size > 0 || store.pendingCallbacks.size > 0) {
    const actions = [...store.pendingActions];
    const callbacks = [...store.pendingCallbacks];
    const tasks = [...actions, ...callbacks];
    if (tasks.length === 0) break;
    await Promise.allSettled(tasks);
  }
}

function reportError(extensionPath, event, error) {
  const message = error instanceof Error ? error.message : String(error);
  const stack = error instanceof Error ? error.stack : undefined;
  sendNotification("extensionError", { extensionPath, event, error: message, ...(stack ? { stack } : {}) });
}

function cloneJson(value) {
  if (value === undefined) return undefined;
  return JSON.parse(JSON.stringify(value));
}

function createSessionManager(snapshot) {
  const data = snapshot ?? {};
  const entries = Array.isArray(data.entries) ? data.entries : [];
  const getEntry = (id) => entries.find((e) => e?.id === id);
  const getBranch = () => {
    const leafId = data.leafId ?? null;
    if (!leafId) return [];
    const branch = [];
    const seen = new Set();
    let current = getEntry(leafId);
    while (current && !seen.has(current.id)) {
      seen.add(current.id);
      branch.push(current);
      current = current.parentId ? getEntry(current.parentId) : undefined;
    }
    return branch.reverse();
  };
  return {
    getCwd: () => data.cwd ?? runtime.cwd,
    getSessionId: () => data.sessionId ?? "",
    getSessionFile: () => data.sessionFile ?? undefined,
    getSessionDir: () => data.sessionDir ?? "",
    getSessionName: () => data.sessionName ?? undefined,
    getHeader: () => data.header ?? undefined,
    getEntries: () => cloneJson(entries) ?? [],
    getEntry: (id) => cloneJson(getEntry(id)),
    getBranch: () => cloneJson(getBranch()) ?? [],
    getTree: () => cloneJson(data.tree ?? []),
    getLeafId: () => data.leafId ?? null,
    getLabel: (id) => data.labels?.[id] ?? undefined,
    getLabelTimestamp: (id) => data.labelTimestamps?.[id] ?? undefined,
    buildSessionContext: () => cloneJson(data.sessionContext ?? { messages: data.messages ?? [], model: null, thinkingLevel: data.thinkingLevel ?? "off" }),
  };
}

function createModelRegistry(snapshot) {
  const models = Array.isArray(snapshot?.models) ? snapshot.models : [];
  const credentials = snapshot?.credentials ?? {};
  return {
    find: (provider, modelId) => models.find((m) => m.provider === provider && m.id === modelId),
    get: (provider, modelId) => models.find((m) => m.provider === provider && m.id === modelId),
    getAll: () => cloneJson(models) ?? [],
    getAvailable: () => cloneJson(models) ?? [],
    hasConfiguredAuth: (provider) => Boolean(credentials[provider]),
    getProviderAuthStatus: (provider) => ({ configured: Boolean(credentials[provider]) }),
    getApiKey: (modelOrProvider) => {
      const provider = typeof modelOrProvider === "string" ? modelOrProvider : modelOrProvider?.provider;
      return credentials[provider]?.apiKey;
    },
    isUsingOAuth: (provider) => Boolean(credentials[provider]?.oauth),
    getModels: (provider) => models.filter((m) => m.provider === provider),
  };
}

function createUiContext(contextState) {
  const dialog = (method, args) => enqueueActionPayload({ name: `ui.${method}`, args, context: contextState });
  const fire = (method, args, onResult) => {
    const promise = trackAction(enqueueActionPayload({ name: `ui.${method}`, args, context: contextState }));
    if (onResult) trackPromise(promise.then(onResult).catch(() => {}));
    return promise.catch((error) => { reportError("<ui>", `ui.${method}`, error); });
  };
  const ui = {
    select: (title, options, opts = {}) => dialog("select", { title, options, timeout: opts?.timeout, blockedKind: opts?.blockedKind }, opts).then((r) => r === null ? undefined : r),
    confirm: (title, message, opts = {}) => dialog("confirm", { title, message, timeout: opts?.timeout, blockedKind: opts?.blockedKind }, opts).then((r) => Boolean(r)),
    input: (title, placeholder, opts = {}) => dialog("input", { title, placeholder, timeout: opts?.timeout, blockedKind: opts?.blockedKind }, opts).then((r) => r === null ? undefined : r),
    editor: (title, prefill) => dialog("editor", { title, prefill }).then((r) => r === null ? undefined : r),
    custom: () => Promise.resolve(undefined),
    notify: (message, type) => fire("notify", { message, type }),
    onTerminalInput: (handler) => {
      const listener = (data) => { try { return handler(data); } catch (error) { reportError("<runtime>", "terminal_input", error); } };
      contextState.terminalInputHandlers = contextState.terminalInputHandlers ?? new Set();
      contextState.terminalInputHandlers.add(listener);
      return () => contextState.terminalInputHandlers?.delete(listener);
    },
    setStatus: (key, text) => fire("setStatus", { key, text }),
    setWorkingMessage: (message) => fire("setWorkingMessage", { message }),
    setWorkingVisible: (visible) => fire("setWorkingVisible", { visible }),
    setWorkingIndicator: (options) => fire("setWorkingIndicator", { options }),
    setHiddenThinkingLabel: (label) => fire("setHiddenThinkingLabel", { label }),
    setWidget: (key, content, options) => {
      let value = content;
      if (typeof content === "function" || typeof content === "object" && content && typeof content.render === "function") {
        value = { render: true };
      }
      return fire("setWidget", { key, content: cloneJson(value), placement: options?.placement });
    },
    setFooter: () => fire("setFooter", {}),
    setHeader: () => fire("setHeader", {}),
    setTitle: (title) => fire("setTitle", { title }),
    pasteToEditor: (text) => fire("pasteToEditor", { text }),
    setEditorText: (text) => fire("setEditorText", { text }),
    getEditorText: () => contextState.editorText ?? "",
    addAutocompleteProvider: () => fire("addAutocompleteProvider", {}),
    setEditorComponent: () => fire("setEditorComponent", {}),
    getEditorComponent: () => undefined,
    getAllThemes: () => contextState.themes ?? [],
    getTheme: () => contextState.theme,
    setTheme: () => {
      const mode = contextState.mode ?? runtime.mode;
      return { success: false, error: mode === "rpc" ? "Theme switching not supported in RPC mode" : "UI not available" };
    },
    getToolsExpanded: () => Boolean(contextState.toolsExpanded),
    setToolsExpanded: (expanded) => {
      if ((contextState.mode ?? runtime.mode) === "tui") contextState.toolsExpanded = Boolean(expanded);
      fire("setToolsExpanded", { expanded });
    },
  };
  return ui;
}

function assertActiveContext(ctx) {
  if (ctx.__stale) throw new Error(ctx.__stale);
  if (ctx.__generation !== runtime.generation) {
    throw new Error("This extension ctx is stale after session replacement or reload. Do not use a captured pi or command ctx after ctx.newSession(), ctx.fork(), ctx.switchSession(), or ctx.reload().");
  }
}

function createContext(snapshot = {}, kind = "extension") {
  const state = { ...snapshot };
  state.terminalInputHandlers ??= new Set();
  const ctx = {};
  const generation = runtime.generation;
  const guard = () => { assertActiveContext(ctx); };
  Object.defineProperties(ctx, {
    ui: { get() { guard(); if (!ctx.__ui) ctx.__ui = createUiContext(state); return ctx.__ui; }, enumerable: true },
    mode: { get() { guard(); return state.mode ?? runtime.mode; }, enumerable: true },
    hasUI: { get() { guard(); return Boolean(state.hasUI); }, enumerable: true },
    cwd: { get() { guard(); return state.cwd ?? runtime.cwd; }, enumerable: true },
    sessionManager: { get() { guard(); if (!ctx.__sessionManager) ctx.__sessionManager = createSessionManager(state); return ctx.__sessionManager; }, enumerable: true },
    modelRegistry: { get() { guard(); if (!ctx.__modelRegistry) ctx.__modelRegistry = createModelRegistry(state); return ctx.__modelRegistry; }, enumerable: true },
    model: { get() { guard(); return state.model; }, enumerable: true },
    scopedModels: { get() { guard(); return state.scopedModels ?? []; }, enumerable: true },
    thinkingLevel: { get() { guard(); return state.thinkingLevel; }, enumerable: true },
    signal: { get() { guard(); if (!state.signalActive) return undefined; if (!ctx.__abortController) { ctx.__abortController = new AbortController(); if (state.signalAborted) ctx.__abortController.abort(); } return ctx.__abortController.signal; }, enumerable: true },
  });
  ctx.__generation = generation;
  ctx.__state = state;
  ctx.isIdle = () => { guard(); return state.isIdle !== false; };
  ctx.isProjectTrusted = () => { guard(); return state.isProjectTrusted !== false; };
  ctx.abort = () => { guard(); queueAction("abort", {}, { extensionPath: "<runtime>" }); };
  ctx.hasPendingMessages = () => { guard(); return (state.pendingMessageCount ?? 0) > 0; };
  ctx.shutdown = () => { guard(); queueAction("shutdown", {}, { extensionPath: "<runtime>" }); };
  ctx.getContextUsage = () => { guard(); return state.contextUsage; };
  ctx.getSystemPrompt = () => { guard(); return state.systemPrompt ?? ""; };
  ctx.compact = (options) => {
    guard();
    const promise = trackAction(enqueueActionPayload({ name: "compact", args: { customInstructions: options?.customInstructions }, context: state }));
    trackPromise(promise.then((result) => {
      if (result?.error) options?.onError?.(new Error(result.error));
      else options?.onComplete?.(result?.result ?? result);
    }).catch((error) => { options?.onError?.(error); }));
  };
  if (kind === "command" || kind === "replaced") {
    ctx.getSystemPromptOptions = () => ({ cwd: state.cwd ?? runtime.cwd, ...(state.systemPromptOptions ?? {}) });
    ctx.waitForIdle = () => { guard(); return enqueueActionPayload({ name: "waitForIdle", args: {}, context: state }); };
    const sessionAction = async (name, args, options) => {
      guard();
      const result = await enqueueActionPayload({ name, args: args ?? {}, context: state });
      await flushActions();
      if (result?.invalidateOld) {
        runtime.generation++;
        if (result?.context) {
          currentContextSnapshot = result.context;
          for (const ext of extensions) ext.lastContext = result.context;
        }
      }
      const nextCtx = result?.context ? createContext(result.context, "replaced") : undefined;
      if (options && typeof options.withSession === "function" && nextCtx) {
        await options.withSession(nextCtx);
      }
      return { cancelled: Boolean(result?.cancelled), ...(result?.result ?? {}) };
    };
    ctx.newSession = (options) => sessionAction("newSession", { parentSession: options?.parentSession }, options);
    ctx.fork = (entryId, options) => sessionAction("fork", { entryId, position: options?.position }, options);
    ctx.switchSession = (sessionPath, options) => sessionAction("switchSession", { sessionPath }, options);
    ctx.navigateTree = (targetId, options) => sessionAction("navigateTree", {
      targetId,
      summarize: options?.summarize,
      customInstructions: options?.customInstructions,
      replaceInstructions: options?.replaceInstructions,
      label: options?.label,
    }, options);
    ctx.reload = async () => {
      guard();
      const result = await enqueueActionPayload({ name: "reload", args: {}, context: state });
      await flushActions();
      runtime.generation++;
      if (result?.context) currentContextSnapshot = result.context;
    };
    if (kind === "replaced") {
      ctx.sendMessage = async (message, options = {}) => {
        guard();
        await enqueueActionPayload({ name: "sendMessage", args: { message: cloneJson(message), options: cloneJson(options) }, context: state });
        await flushActions();
      };
      ctx.sendUserMessage = async (content, options = {}) => {
        guard();
        await enqueueActionPayload({ name: "sendUserMessage", args: { content: cloneJson(content), options: cloneJson(options) }, context: state });
        await flushActions();
      };
    }
  }
  if (kind === "tool") {
    ctx.tools = Array.isArray(state.tools) ? state.tools.map((tool) => ({
      ...tool,
      execute: async (toolCallId, params, signal, onUpdate) => {
        const result = await ctx.executeTool(tool.name, params, { signal, onUpdate });
        if (result?.isError) throw new Error(result?.result?.content?.[0]?.text ?? "Nested tool call failed");
        return result?.result;
      },
    })) : [];
    ctx.executeTool = async (name, args, options = {}) => {
      guard();
      return await enqueueActionPayload({
        name: "executeTool",
        args: { callerId: state.callerToolCallId, name, args, parentToolCallId: state.callerToolCallId },
        context: state,
      });
    };
  }
  return ctx;
}

function createEventBus() {
  const getChannel = (channel) => {
    if (!runtime.eventBus.has(channel)) runtime.eventBus.set(channel, new Set());
    return runtime.eventBus.get(channel);
  };
  return {
    emit(channel, data) {
      for (const handler of [...(runtime.eventBus.get(channel) ?? [])]) {
        Promise.resolve().then(() => handler(data)).catch(() => {});
      }
    },
    on(channel, handler) {
      const set = getChannel(channel);
      set.add(handler);
      const unsubscribe = () => { set.delete(handler); runtime.eventBusSubscriptions.delete(unsubscribe); };
      runtime.eventBusSubscriptions.add(unsubscribe);
      return unsubscribe;
    },
  };
}

function extensionSourceInfo(extensionPath) {
  return { path: extensionPath, source: extensionPath.startsWith("<") ? "local" : "local", scope: "user", origin: "top-level" };
}

function createExtension(extensionPath, resolvedPath) {
  return {
    path: extensionPath,
    resolvedPath,
    sourceInfo: extensionSourceInfo(extensionPath),
    handlers: new Map(),
    tools: new Map(),
    commands: new Map(),
    flags: new Map(),
    shortcuts: new Map(),
    messageRenderers: new Map(),
    entryRenderers: new Map(),
    markdownTransformer: undefined,
    toolRenderers: [],
    state: "loading",
    loadingUnsubscribers: [],
    pendingFlagValues: new Map(),
    pendingRuntimeChanges: [],
  };
}

function assertExtensionApiActive(extension) {
  if (extension.state === "failed") {
    throw new Error(`Extension "${extension.path}" failed to load and its API is no longer active.`);
  }
}

function createExtensionApi(extension) {
  const guard = () => assertExtensionApiActive(extension);
  const applyRuntimeChange = (fn) => {
    if (extension.state === "loading") extension.pendingRuntimeChanges.push(fn);
    else fn();
  };
  const api = {
    on(event, handler) {
      guard();
      if (typeof handler !== "function") throw new Error(`Handler for "${event}" must be a function`);
      const list = extension.handlers.get(event) ?? [];
      list.push(handler);
      extension.handlers.set(event, list);
      const unsubscribe = () => {
        const current = extension.handlers.get(event);
        if (!current) return;
        const idx = current.indexOf(handler);
        if (idx >= 0) current.splice(idx, 1);
        if (current.length === 0) extension.handlers.delete(event);
      };
      if (extension.state === "loading") extension.loadingUnsubscribers.push(unsubscribe);
      return unsubscribe;
    },
    registerTool(tool) {
      guard();
      if (!tool || typeof tool !== "object" || typeof tool.parameters !== "object" || tool.parameters === null || Array.isArray(tool.parameters)) {
        throw new Error(`Tool "${tool?.name}" registered by extension "${extension.path}" must define an object parameter schema.`);
      }
      extension.tools.set(tool.name, tool);
      if (extension.state === "active") {
        queueAction("registerTool", { tool: serializeTool(extension, tool) }, { extensionPath: extension.path });
      }
    },
    registerCommand(name, options) {
      guard();
      if (typeof name !== "string" || name.length === 0) {
        throw new Error(`Command registered by extension "${extension.path}" must have a non-empty string name. Use pi.registerCommand("name", { description, handler }).`);
      }
      if (typeof options?.handler !== "function") {
        throw new Error(`Command "/${name}" registered by extension "${extension.path}" must define handler().`);
      }
      extension.commands.set(name, { ...options, name });
      if (extension.state === "active") {
        queueAction("registerCommand", { name, description: options.description, argumentHint: options.argumentHint }, { extensionPath: extension.path });
      }
    },
    registerShortcut(shortcut, options) {
      guard();
      extension.shortcuts.set(shortcut, { ...options, shortcut });
      if (extension.state === "active") {
        queueAction("registerShortcut", { shortcut, description: options?.description }, { extensionPath: extension.path });
      }
    },
    registerFlag(name, options) {
      guard();
      if (!options || (options.type !== "boolean" && options.type !== "string")) throw new Error(`Invalid flag type for "${name}"`);
      if (options.default !== undefined && typeof options.default !== options.type) {
        throw new Error(`Invalid default for flag "${name}": expected ${options.type}, got ${typeof options.default}`);
      }
      const flag = { name, description: options.description, type: options.type, default: options.default, extensionPath: extension.path };
      extension.flags.set(name, flag);
      if (options.default !== undefined && !runtime.flagValues.has(name)) {
        if (extension.state === "loading") {
          if (!extension.pendingFlagValues.has(name)) extension.pendingFlagValues.set(name, options.default);
        } else {
          runtime.flagValues.set(name, options.default);
        }
      }
      if (extension.state === "active") {
        queueAction("registerFlag", { flag }, { extensionPath: extension.path });
      }
    },
    getFlag(name) {
      guard();
      if (!extension.flags.has(name)) return undefined;
      if (runtime.flagValues.has(name)) return runtime.flagValues.get(name);
      return extension.pendingFlagValues.get(name);
    },
    registerMessageRenderer(customType, renderer) {
      guard();
      extension.messageRenderers.set(customType, renderer);
      if (extension.state === "active") queueAction("registerRenderer", { kind: "message", customType }, { extensionPath: extension.path });
    },
    registerMarkdownTransformer(transformer, options) {
      guard();
      extension.markdownTransformer = { transformer, messageTypes: options?.messageTypes ?? ["user", "assistant", "assistant-thinking"] };
    },
    registerEntryRenderer(customType, renderer) {
      guard();
      extension.entryRenderers.set(customType, renderer);
      if (extension.state === "active") queueAction("registerRenderer", { kind: "entry", customType }, { extensionPath: extension.path });
    },
    registerToolRenderer(resolver) {
      guard();
      extension.toolRenderers.push(resolver);
    },
    sendMessage(message, options) {
      guard();
      queueAction("sendMessage", { message: cloneJson(message), options: cloneJson(options) }, { extensionPath: extension.path });
    },
    sendUserMessage(content, options) {
      guard();
      queueAction("sendUserMessage", { content: cloneJson(content), options: cloneJson(options) }, { extensionPath: extension.path });
    },
    appendEntry(customType, data) {
      guard();
      queueAction("appendEntry", { customType, data: cloneJson(data) }, { extensionPath: extension.path });
    },
    appendUsage(record) {
      guard();
      queueAction("appendUsage", { record: cloneJson(record) }, { extensionPath: extension.path });
    },
    setSessionName(name) {
      guard();
      const sanitized = String(name ?? "").replace(/[\r\n]+/g, " ").trim();
      if (currentContextSnapshot) {
        if (sanitized) currentContextSnapshot.sessionName = sanitized;
        else delete currentContextSnapshot.sessionName;
      }
      for (const ext of extensions) {
        if (ext.lastContext) {
          if (sanitized) ext.lastContext.sessionName = sanitized;
          else delete ext.lastContext.sessionName;
        }
      }
      queueAction("setSessionName", { name }, { extensionPath: extension.path });
      const eventSnapshot = currentContextSnapshot ?? extension.lastContext ?? {};
      const dispatch = runLocalHandlers("session_info_changed", { type: "session_info_changed", name: sanitized || undefined }, eventSnapshot);
      trackPromise(dispatch);
    },
    getSessionName() {
      guard();
      return currentContextSnapshot?.sessionName ?? extension.lastContext?.sessionName;
    },
    setLabel(entryId, label) {
      guard();
      queueAction("setLabel", { entryId, label }, { extensionPath: extension.path });
    },
    exec(command, args, options = {}) {
      guard();
      return enqueueActionPayload({ name: "exec", args: { command, args, options: { cwd: options.cwd ?? runtime.cwd, timeout: options.timeout, maxBuffer: options.maxBuffer } }, extensionPath: extension.path });
    },
    getActiveTools() {
      guard();
      return [...(currentContextSnapshot?.activeTools ?? [])];
    },
    getAllTools() {
      guard();
      const tools = new Map();
      for (const tool of currentContextSnapshot?.allTools ?? []) if (tool?.name) tools.set(tool.name, tool);
      for (const [name, tool] of extension.tools) {
        tools.set(name, {
          name,
          description: tool.description,
          parameters: tool.parameters,
          outputSchema: tool.outputSchema,
          promptGuidelines: tool.promptGuidelines,
          exposure: tool.exposure ?? "direct",
          namespace: tool.namespace,
          annotations: tool.annotations,
          sourceInfo: extension.sourceInfo,
        });
      }
      return [...tools.values()].map((t) => cloneJson(t));
    },
    registerPendingNamespace(namespace, ready) {
      guard();
      const entry = { namespace, ready: Promise.resolve(ready).then(() => undefined) };
      runtime.pendingNamespaces.set(namespace.name, entry);
      entry.ready.finally(() => { if (runtime.pendingNamespaces.get(namespace.name) === entry) runtime.pendingNamespaces.delete(namespace.name); });
    },
    getPendingNamespaces() { guard(); return [...runtime.pendingNamespaces.values()]; },
    getSettings() { guard(); return cloneJson(currentContextSnapshot?.settings ?? {}); },
    setActiveTools(toolNames) {
      guard();
      if (!Array.isArray(toolNames)) return;
      queueAction("setActiveTools", { toolNames: [...toolNames] }, {
        extensionPath: extension.path,
        onResult: (result) => { if (Array.isArray(result?.activeTools) && currentContextSnapshot) currentContextSnapshot.activeTools = result.activeTools; },
      });
      if (currentContextSnapshot) {
        const known = new Map((currentContextSnapshot.allTools ?? []).map((t) => [t.name, t]));
        currentContextSnapshot.activeTools = toolNames.filter((name) => {
          const info = known.get(name);
          if (info && (info.exposure === "hidden")) return false;
          return true;
        });
      }
    },
    getCommands() {
      guard();
      const commands = [];
      const seen = new Set();
      for (const c of currentContextSnapshot?.commands ?? []) { commands.push(c); seen.add(c.name); }
      for (const [name, c] of extension.commands) {
        if (!seen.has(name)) commands.push({ name, description: c.description, source: "extension", sourceInfo: extension.sourceInfo });
      }
      return cloneJson(commands);
    },
    setModel(model) {
      guard();
      return enqueueActionPayload({ name: "setModel", args: { model: cloneJson(model) }, extensionPath: extension.path });
    },
    getThinkingLevel() { guard(); return currentContextSnapshot?.thinkingLevel ?? "off"; },
    setThinkingLevel(level) {
      guard();
      queueAction("setThinkingLevel", { level }, { extensionPath: extension.path });
      if (currentContextSnapshot) currentContextSnapshot.thinkingLevel = level;
    },
    registerProvider(providerOrName, config) {
      guard();
      if (typeof providerOrName === "string") {
        if (!config) throw new Error("Provider config is required when registering by name");
        const clean = cloneJson(config) ?? {};
        const entry = { name: providerOrName, config: clean, extensionPath: extension.path };
        applyRuntimeChange(() => {
          runtime.pendingProviderRegistrations.push(entry);
          queueAction("registerProvider", { provider: entry }, { extensionPath: extension.path });
        });
        return;
      }
      const clean = cloneJson(providerOrName) ?? {};
      applyRuntimeChange(() => {
        runtime.pendingNativeProviderRegistrations.push({ provider: clean, extensionPath: extension.path });
        queueAction("registerNativeProvider", { provider: clean }, { extensionPath: extension.path });
      });
    },
    unregisterProvider(name) {
      guard();
      applyRuntimeChange(() => {
        runtime.pendingProviderRegistrations = runtime.pendingProviderRegistrations.filter((r) => r.name !== name);
        runtime.pendingNativeProviderRegistrations = runtime.pendingNativeProviderRegistrations.filter((r) => r.provider?.id !== name && r.provider?.name !== name);
        queueAction("unregisterProvider", { name }, { extensionPath: extension.path });
      });
    },
    registerMcpServer(name, config) {
      guard();
      const owner = runtime.mcpServers.get(name)?.extensionPath;
      if (owner !== undefined && owner !== extension.path) throw new Error(`MCP server "${name}" is already registered by extension "${owner}"`);
      const normalized = String(name).replace(/-/g, "_");
      for (const existing of runtime.mcpServers.values()) {
        if (existing.name !== name && String(existing.name).replace(/-/g, "_") === normalized && existing.extensionPath !== extension.path) {
          throw new Error(`MCP server "${name}" conflicts with registered server "${existing.name}"`);
        }
      }
      runtime.mcpServers.set(name, { name, config: cloneJson(config) ?? {}, extensionPath: extension.path });
      if (extension.state === "active") queueAction("mcpServersChanged", { servers: api.getMcpServers() }, { extensionPath: extension.path });
    },
    unregisterMcpServer(name) {
      guard();
      if (runtime.mcpServers.get(name)?.extensionPath === extension.path) runtime.mcpServers.delete(name);
      if (extension.state === "active") queueAction("mcpServersChanged", { servers: api.getMcpServers() }, { extensionPath: extension.path });
    },
    getMcpServers() {
      guard();
      return [...runtime.mcpServers.values()].map((s) => cloneJson(s));
    },
    registerVirtualModel(model) {
      guard();
      const clean = cloneJson(model) ?? {};
      applyRuntimeChange(() => queueAction("registerVirtualModel", { definition: clean }, { extensionPath: extension.path }));
    },
    unregisterVirtualModel(provider, id) {
      guard();
      applyRuntimeChange(() => queueAction("unregisterVirtualModel", { provider, id }, { extensionPath: extension.path }));
    },
    events: createEventBus(),
  };
  return api;
}

function serializeTool(extension, tool) {
  return {
    extensionPath: extension.path,
    name: tool.name,
    label: tool.label ?? tool.name,
    description: tool.description ?? "",
    promptSnippet: tool.promptSnippet,
    promptGuidelines: tool.promptGuidelines,
    parameters: cloneJson(tool.parameters) ?? { type: "object", properties: {} },
    outputSchema: cloneJson(tool.outputSchema),
    exposure: tool.exposure ?? "direct",
    defaultActive: tool.defaultActive,
    constrainedSampling: cloneJson(tool.constrainedSampling),
    namespace: cloneJson(tool.namespace),
    annotations: cloneJson(tool.annotations),
    executionMode: tool.executionMode,
    renderShell: tool.renderShell,
    hasPrepareArguments: typeof tool.prepareArguments === "function",
  };
}

function metadataSnapshot() {
  const tools = [];
  const commands = [];
  const shortcuts = [];
  const flags = [];
  const messages = [];
  const entries = [];
  for (const extension of extensions) {
    for (const tool of extension.tools.values()) tools.push(serializeTool(extension, tool));
    for (const command of extension.commands.values()) commands.push({
      name: command.name,
      description: command.description,
      argumentHint: command.argumentHint,
      extensionPath: extension.path,
    });
    for (const shortcut of extension.shortcuts.values()) shortcuts.push({
      shortcut: shortcut.shortcut,
      description: shortcut.description,
      extensionPath: extension.path,
    });
    for (const flag of extension.flags.values()) flags.push(flag);
    for (const type of extension.messageRenderers.keys()) messages.push({ customType: type, extensionPath: extension.path });
    for (const type of extension.entryRenderers.keys()) entries.push({ customType: type, extensionPath: extension.path });
  }
  return {
    extensions: extensions.map((e) => ({ path: e.path, resolvedPath: e.resolvedPath, sourceInfo: e.sourceInfo })),
    tools, commands, shortcuts, flags,
    messageRenderers: messages,
    entryRenderers: entries,
    providers: runtime.pendingProviderRegistrations,
    nativeProviders: runtime.pendingNativeProviderRegistrations,
    virtualModels: runtime.pendingVirtualModelRegistrations,
    mcpServers: [...runtime.mcpServers.values()],
  };
}

async function loadExtensions(params, cacheBust = false) {
  runtime.cwd = params.cwd ?? runtime.cwd;
  runtime.agentDir = params.agentDir ?? runtime.agentDir;
  runtime.mode = params.mode ?? runtime.mode;
  if (!cacheBust) runtime.initialEntries = cloneJson(params.extensions ?? []) ?? [];
  for (const [key, value] of Object.entries(params.flagValues ?? {})) {
    if (typeof value === "boolean" || typeof value === "string") runtime.flagValues.set(key, value);
  }
  const errors = [];
  const warnings = [];
  for (const entry of params.extensions ?? []) {
    const originalPath = typeof entry === "string" ? entry : entry.path;
    const resolvedPath = typeof entry === "string" ? path.resolve(runtime.cwd, entry) : entry.resolvedPath;
    try {
      const baseUrl = pathToFileURL(resolvedPath).href;
      const module = await import(cacheBust ? `${baseUrl}?pi_reload=${runtime.generation}` : baseUrl);
      const factory = module.default;
      if (typeof factory !== "function") {
        errors.push({ path: originalPath, error: `Extension does not export a valid factory function: ${originalPath}` });
        continue;
      }
      const extension = createExtension(originalPath, resolvedPath);
      if (entry && typeof entry === "object" && entry.sourceInfo) extension.sourceInfo = entry.sourceInfo;
      const api = createExtensionApi(extension);
      extension.api = api;
      try {
        await factory(api);
        for (const [name, value] of extension.pendingFlagValues) {
          if (!runtime.flagValues.has(name)) runtime.flagValues.set(name, value);
        }
        for (const apply of extension.pendingRuntimeChanges) apply();
        extension.state = "active";
        extension.loadingUnsubscribers = [];
        extension.pendingFlagValues.clear();
        extension.pendingRuntimeChanges = [];
        extensions.push(extension);
      } catch (error) {
        extension.state = "failed";
        for (const unsubscribe of extension.loadingUnsubscribers) {
          try { unsubscribe(); } catch { /* ignore */ }
        }
        extension.loadingUnsubscribers = [];
        const message = error instanceof Error ? error.message : String(error);
        errors.push({ path: originalPath, error: `Failed to load extension: ${message}` });
      }
    } catch (error) {
      const message = error instanceof Error ? error.message : String(error);
      errors.push({ path: originalPath, error: `Failed to load extension: ${message}` });
    }
  }
  runtime.loaded = true;
  await flushActions();
  return { ...metadataSnapshot(), errors, warnings };
}

async function runGenericEvent(event, ctx) {
  for (const extension of extensions) {
    const handlers = extension.handlers.get(event.type)?.slice() ?? [];
    for (const handler of handlers) {
      try {
        await handler(event, ctx);
      } catch (error) {
        reportError(extension.path, event.type, error);
      }
    }
  }
  return undefined;
}

async function runLocalHandlers(eventType, event, snapshot) {
  currentContextSnapshot = snapshot;
  const ctx = createContext(snapshot, "extension");
  for (const extension of extensions) {
    const handlers = extension.handlers.get(eventType)?.slice() ?? [];
    for (const handler of handlers) {
      try {
        await handler(event, ctx);
      } catch (error) {
        reportError(extension.path, eventType, error);
      }
    }
  }
}

async function emitEvent(params) {
  const event = params.event ?? {};
  const snapshot = params.context ?? {};
  currentContextSnapshot = snapshot;
  const ctx = createContext(snapshot, "extension");
  for (const extension of extensions) extension.lastContext = snapshot;
  const type = event.type;
  if (type === "tool_call") {
    let result;
    for (const extension of extensions) {
      for (const handler of extension.handlers.get("tool_call")?.slice() ?? []) {
        let handlerResult;
        try {
          handlerResult = await handler(event, ctx);
        } catch (error) {
          await flushActions();
          throw error;
        }
        if (handlerResult) {
          result = handlerResult;
          if (result.block) {
            await flushActions();
            return { result, input: event.input };
          }
        }
      }
    }
    await flushActions();
    return { result, input: event.input };
  }
  if (type === "tool_result") {
    const current = { ...event };
    let modified = false;
    for (const extension of extensions) {
      for (const handler of extension.handlers.get("tool_result")?.slice() ?? []) {
        try {
          const handlerResult = await handler(current, ctx);
          if (!handlerResult) continue;
          if (handlerResult.content !== undefined) {
            current.content = handlerResult.content;
            if (handlerResult.structuredContent === undefined) delete current.structuredContent;
            modified = true;
          }
          if (handlerResult.details !== undefined) { current.details = handlerResult.details; modified = true; }
          if (handlerResult.structuredContent !== undefined) { current.structuredContent = handlerResult.structuredContent; modified = true; }
          if (handlerResult.isError !== undefined) { current.isError = handlerResult.isError; modified = true; }
          if (handlerResult.usage !== undefined) { current.usage = handlerResult.usage; modified = true; }
        } catch (error) {
          reportError(extension.path, "tool_result", error);
        }
      }
    }
    await flushActions();
    if (!modified) return undefined;
    return {
      content: current.content,
      ...(current.details !== undefined ? { details: current.details } : {}),
      ...(current.structuredContent !== undefined ? { structuredContent: current.structuredContent } : {}),
      isError: current.isError,
      ...(current.usage !== undefined ? { usage: current.usage } : {}),
    };
  }
  if (type === "message_end") {
    let currentMessage = event.message;
    let modified = false;
    for (const extension of extensions) {
      for (const handler of extension.handlers.get("message_end")?.slice() ?? []) {
        try {
          const currentEvent = { ...event, message: currentMessage };
          const handlerResult = await handler(currentEvent, ctx);
          if (!handlerResult?.message) continue;
          if (handlerResult.message.role !== currentMessage.role) {
            reportError(extension.path, "message_end", new Error("message_end handlers must return a message with the same role"));
            continue;
          }
          currentMessage = handlerResult.message;
          modified = true;
        } catch (error) {
          reportError(extension.path, "message_end", error);
        }
      }
    }
    await flushActions();
    return modified ? { message: currentMessage } : undefined;
  }
  if (type === "input") {
    let currentText = event.text;
    let currentImages = event.images;
    for (const extension of extensions) {
      for (const handler of extension.handlers.get("input")?.slice() ?? []) {
        try {
          const currentEvent = { ...event, text: currentText, images: currentImages };
          const result = await handler(currentEvent, ctx);
          if (result?.action === "handled") { await flushActions(); return result; }
          if (result?.action === "transform") {
            currentText = result.text;
            currentImages = result.images ?? currentImages;
          }
        } catch (error) {
          reportError(extension.path, "input", error);
        }
      }
    }
    await flushActions();
    if (currentText !== event.text || currentImages !== event.images) {
      return { action: "transform", text: currentText, ...(currentImages !== undefined ? { images: currentImages } : {}) };
    }
    return { action: "continue" };
  }
  if (type === "before_agent_start") {
    const messages = [];
    let systemPrompt = event.systemPrompt;
    for (const extension of extensions) {
      for (const handler of extension.handlers.get("before_agent_start")?.slice() ?? []) {
        try {
          const currentEvent = { ...event, get systemPrompt() { return systemPrompt; } };
          const result = await handler(currentEvent, ctx);
          if (result?.message) messages.push(result.message);
          if (result?.systemPrompt !== undefined) systemPrompt = result.systemPrompt;
        } catch (error) {
          reportError(extension.path, "before_agent_start", error);
        }
      }
    }
    await flushActions();
    return { messages, systemPrompt: systemPrompt !== event.systemPrompt ? systemPrompt : undefined };
  }
  if (type === "before_provider_request") {
    let payload = event.payload;
    for (const extension of extensions) {
      for (const handler of extension.handlers.get("before_provider_request")?.slice() ?? []) {
        try {
          const result = await handler({ ...event, payload }, ctx);
          if (result !== undefined) payload = result;
        } catch (error) {
          reportError(extension.path, "before_provider_request", error);
        }
      }
    }
    await flushActions();
    return { payload };
  }
  if (type === "before_provider_headers") {
    const headers = event.headers ?? {};
    for (const extension of extensions) {
      for (const handler of extension.handlers.get("before_provider_headers")?.slice() ?? []) {
        try {
          await handler({ ...event, headers }, ctx);
        } catch (error) {
          reportError(extension.path, "before_provider_headers", error);
        }
      }
    }
    await flushActions();
    return { headers };
  }
  if (type === "resources_discover") {
    const skillPaths = [];
    const promptPaths = [];
    const themePaths = [];
    for (const extension of extensions) {
      for (const handler of extension.handlers.get("resources_discover")?.slice() ?? []) {
        try {
          const result = await handler(event, ctx);
          for (const p of result?.skillPaths ?? []) skillPaths.push({ path: p, extensionPath: extension.path });
          for (const p of result?.promptPaths ?? []) promptPaths.push({ path: p, extensionPath: extension.path });
          for (const p of result?.themePaths ?? []) themePaths.push({ path: p, extensionPath: extension.path });
        } catch (error) {
          reportError(extension.path, "resources_discover", error);
        }
      }
    }
    await flushActions();
    return { skillPaths, promptPaths, themePaths };
  }
  if (type === "user_bash") {
    for (const extension of extensions) {
      for (const handler of extension.handlers.get("user_bash")?.slice() ?? []) {
        try {
          const result = await handler(event, ctx);
          if (result !== undefined) { await flushActions(); return result; }
        } catch (error) {
          reportError(extension.path, "user_bash", error);
          await flushActions();
          throw error;
        }
      }
    }
    await flushActions();
    return undefined;
  }
  if (type === "turn_end" || type === "agent_before_settle") {
    let entries = Array.isArray(event.entries) ? event.entries : [];
    let continueRun = Boolean(event.continue);
    for (const extension of extensions) {
      for (const handler of extension.handlers.get(type)?.slice() ?? []) {
        try {
          const currentEvent = { ...event, entries, continue: continueRun };
          const result = await handler(currentEvent, ctx);
          if (result?.entries !== undefined) entries = result.entries;
          if (result?.continue !== undefined) continueRun = result.continue;
        } catch (error) {
          reportError(extension.path, type, error);
        }
      }
    }
    await flushActions();
    return { entries, continue: continueRun };
  }
  if (type.startsWith("session_before_")) {
    let result;
    for (const extension of extensions) {
      for (const handler of extension.handlers.get(type)?.slice() ?? []) {
        try {
          const handlerResult = await handler(event, ctx);
          if (handlerResult) {
            result = handlerResult;
            if (result.cancel) { await flushActions(); return result; }
          }
        } catch (error) {
          reportError(extension.path, type, error);
        }
      }
    }
    await flushActions();
    return result;
  }
  const result = await runGenericEvent(event, ctx);
  await flushActions();
  return result;
}

let currentContextSnapshot = null;
const activeExecutions = new Map();

async function executeTool(params) {
  const toolName = params.toolName;
  let found;
  for (const extension of extensions) {
    if (extension.tools.has(toolName)) { found = { extension, tool: extension.tools.get(toolName) }; break; }
  }
  if (!found) return { error: `Tool ${toolName} not found` };
  const snapshot = params.context ?? {};
  currentContextSnapshot = snapshot;
  const toolState = { ...snapshot, callerToolCallId: params.toolCallId };
  const ctx = createContext(toolState, "tool");
  const controller = new AbortController();
  const executionId = params.executionId ?? params.toolCallId;
  activeExecutions.set(executionId, controller);
  if (params.signal?.aborted) controller.abort();
  const pendingUpdates = [];
  let acceptingUpdates = true;
  const onUpdate = (partial) => {
    if (!acceptingUpdates) return;
    const payload = cloneJson(partial);
    const updateEvent = {
      type: "tool_execution_update",
      toolCallId: params.toolCallId,
      toolName,
      args: cloneJson(params.args ?? {}),
      partialResult: payload,
    };
    const task = (async () => {
      try {
        await runLocalHandlers("tool_execution_update", updateEvent, snapshot);
      } catch (error) {
        reportError(found.extension.path, "tool_execution_update", error);
      }
      try {
        await flushActions();
        await requestCore("toolUpdate", { executionId, partial: payload });
      } catch (error) {
        reportError(found.extension.path, "tool_execution_update", error);
      }
    })();
    pendingUpdates.push(task);
  };
  let response;
  try {
    if (typeof found.tool.execute !== "function") return { error: `Tool "${toolName}" has no execute function` };
    const result = await found.tool.execute(params.toolCallId, params.args ?? {}, controller.signal, onUpdate, ctx);
    acceptingUpdates = false;
    await flushActions();
    await Promise.all(pendingUpdates);
    response = { result: cloneJson(result) ?? { content: [], details: undefined } };
  } catch (error) {
    acceptingUpdates = false;
    await flushActions();
    await Promise.all(pendingUpdates);
    response = { error: error instanceof Error ? error.message : String(error), ...(error instanceof Error && error.stack ? { stack: error.stack } : {}) };
  } finally {
    activeExecutions.delete(executionId);
  }
  return response;
}

async function runCommand(params) {
  const name = params.name;
  let found;
  for (const extension of extensions) {
    if (extension.commands.has(name)) { found = { extension, command: extension.commands.get(name) }; break; }
  }
  if (!found) return { error: `Command not found: ${name}` };
  const snapshot = params.context ?? {};
  currentContextSnapshot = snapshot;
  const ctx = createContext(snapshot, "command");
  try {
    await found.command.handler(params.args ?? "", ctx);
    await flushActions();
    return { handled: true };
  } catch (error) {
    await flushActions();
    const message = error instanceof Error ? error.message : String(error);
    reportError(`command:${name}`, "command", error);
    return { handled: true, error: message };
  }
}

async function runShortcut(params) {
  const shortcut = params.shortcut;
  let found;
  for (const extension of extensions) {
    if (extension.shortcuts.has(shortcut)) { found = { extension, entry: extension.shortcuts.get(shortcut) }; break; }
  }
  if (!found) return { handled: false };
  const ctx = createContext(params.context ?? {}, "extension");
  try {
    await found.entry.handler(ctx);
    await flushActions();
    return { handled: true };
  } catch (error) {
    await flushActions();
    reportError(found.extension.path, "shortcut", error);
    return { handled: true, error: error instanceof Error ? error.message : String(error) };
  }
}

async function reloadExtensions() {
  for (const extension of extensions) {
    extension.state = "failed";
    for (const unsubscribe of extension.loadingUnsubscribers ?? []) {
      try { unsubscribe(); } catch { /* ignore */ }
    }
  }
  for (const unsubscribe of [...runtime.eventBusSubscriptions]) {
    try { unsubscribe(); } catch { /* ignore */ }
  }
  runtime.eventBusSubscriptions.clear();
  runtime.eventBus = new Map();
  extensions.length = 0;
  runtime.pendingProviderRegistrations.length = 0;
  runtime.pendingNativeProviderRegistrations.length = 0;
  runtime.pendingVirtualModelRegistrations.length = 0;
  runtime.mcpServers.clear();
  runtime.pendingNamespaces.clear();
  runtime.generation++;
  return await loadExtensions({
    extensions: runtime.initialEntries,
    cwd: runtime.cwd,
    agentDir: runtime.agentDir,
    mode: runtime.mode,
    flagValues: {},
  }, true);
}

async function handleCoreRequest(method, params, id) {
  try {
    if (method === "load") {
      const result = await loadExtensions(params ?? {});
      sendResponse(id, result);
      return;
    }
    if (method === "reloadExtensions") {
      sendResponse(id, await reloadExtensions());
      return;
    }
    if (method === "emitEvent") {
      const result = await emitEvent(params ?? {});
      sendResponse(id, result ?? null);
      return;
    }
    if (method === "executeTool") {
      const result = await executeTool(params ?? {});
      sendResponse(id, result);
      return;
    }
    if (method === "runCommand") {
      sendResponse(id, await runCommand(params ?? {}));
      return;
    }
    if (method === "runShortcut") {
      sendResponse(id, await runShortcut(params ?? {}));
      return;
    }
    if (method === "prepareToolArguments") {
      const toolName = params?.toolName;
      let found;
      for (const extension of extensions) {
        if (extension.tools.has(toolName)) { found = extension.tools.get(toolName); break; }
      }
      if (!found) throw new Error(`Tool ${toolName} not found`);
      if (typeof found.prepareArguments !== "function") {
        sendResponse(id, cloneJson(params?.args ?? {}));
        return;
      }
      const prepared = found.prepareArguments(cloneJson(params?.args ?? {}));
      sendResponse(id, cloneJson(prepared) ?? {});
      return;
    }
    if (method === "metadata") {
      await flushActions();
      sendResponse(id, metadataSnapshot());
      return;
    }
    if (method === "setFlagValues") {
      for (const [key, value] of Object.entries(params?.flagValues ?? {})) {
        if (typeof value === "boolean" || typeof value === "string") runtime.flagValues.set(key, value);
      }
      sendResponse(id, { ok: true });
      return;
    }
    if (method === "shutdown") {
      await flushActions();
      sendResponse(id, { ok: true });
      setImmediate(() => process.exit(0));
      return;
    }
    sendError(id, -32601, `Unknown host method: ${method}`);
  } catch (error) {
    sendError(id, -32000, error instanceof Error ? error.message : String(error), error instanceof Error && error.stack ? { stack: error.stack } : undefined);
  }
}

function handleHostNotification(method, params) {
  if (method === "abortExecution") {
    const controller = activeExecutions.get(params?.executionId);
    if (controller) controller.abort();
    return;
  }
  if (method === "abortContext") {
    for (const ctx of activeContextControllers.values()) ctx.abort();
    return;
  }
}

const activeContextControllers = new Map();

let buffer = "";
process.stdin.setEncoding("utf8");
process.stdin.on("data", (chunk) => {
  buffer += chunk;
  while (true) {
    const idx = buffer.indexOf("\n");
    if (idx < 0) break;
    let line = buffer.slice(0, idx);
    buffer = buffer.slice(idx + 1);
    if (line.endsWith("\r")) line = line.slice(0, -1);
    if (!line.trim()) continue;
    let message;
    try { message = JSON.parse(line); } catch (error) {
      sendObject({ jsonrpc: "2.0", id: null, error: { code: -32700, message: `Parse error: ${error.message}` } });
      continue;
    }
    if (message.method !== undefined && message.id !== undefined) {
      // Dispatch without blocking so re-entrant core requests are processed concurrently.
      Promise.resolve().then(() => actionContext.run(createActionStore(), () => handleCoreRequest(message.method, message.params, message.id)));
    } else if (message.id !== undefined && pendingHostRequests.has(message.id)) {
      const pending = pendingHostRequests.get(message.id);
      pendingHostRequests.delete(message.id);
      if (message.error) {
        const error = new Error(message.error.message ?? "Host request failed");
        error.code = message.error.code;
        error.data = message.error.data;
        pending.reject(error);
      } else {
        pending.resolve(message.result);
      }
    } else if (message.method !== undefined) {
      handleHostNotification(message.method, message.params);
    }
  }
});
process.stdin.on("end", () => { process.exit(0); });
sendNotification("ready", { protocolVersion: 1 });
