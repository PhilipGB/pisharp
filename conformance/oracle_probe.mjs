import { readFileSync, writeFileSync, mkdirSync } from "node:fs";
import { execFileSync } from "node:child_process";
import { dirname, resolve, relative, sep } from "node:path";
import { pathToFileURL } from "node:url";

const root = resolve(import.meta.dirname, "..");
const dist = resolve(root, ".oracle/pi/packages/coding-agent/dist");
const load = (rel) => import(pathToFileURL(resolve(dist, rel)).href);

const [probe, inputPath, outputPath] = process.argv.slice(2);
if (!probe || !inputPath || !outputPath) {
  console.error("usage: oracle_probe.mjs <probe> <input.json> <output.json>");
  process.exit(2);
}
const input = JSON.parse(readFileSync(inputPath, "utf8"));
let result;
try {
  if (probe === "keybindings") {
    const { KeybindingsManager, useWindowsKeybindings } = await load("core/keybindings.js");
    const op = input.op ?? "load";
    if (op === "platform-defaults") {
      const cases = [];
      const script = `const platform = process.argv[1]; Object.defineProperty(process, "platform", { value: platform }); const keys = JSON.parse(process.argv[2]); const { KEYBINDINGS } = await import(process.argv[3]); const out = {}; for (const k of keys) out[k] = KEYBINDINGS[k] ? (Array.isArray(KEYBINDINGS[k].defaultKeys) ? KEYBINDINGS[k].defaultKeys : [KEYBINDINGS[k].defaultKeys]) : null; console.log(JSON.stringify(out));`;
      const moduleUrl = pathToFileURL(resolve(dist, "core/keybindings.js")).href + "?platform-probe=" + Date.now();
      for (const item of input.cases ?? []) {
        const env = { ...process.env };
        delete env.WSL_DISTRO_NAME; delete env.WSL_INTEROP; delete env.WSLENV; delete env.WT_SESSION;
        for (const [k, v] of Object.entries(item.env ?? {})) env[k] = v;
        const stdout = execFileSync(process.execPath, ["--input-type=module", "-e", script, item.platform, JSON.stringify(item.keys ?? []), moduleUrl], { env, encoding: "utf8" });
        cases.push(JSON.parse(stdout.trim()));
      }
      result = { cases };
    } else if (op === "windows-check") {
      const results = [];
      for (const item of input.cases ?? []) {
        results.push(useWindowsKeybindings(item.platform, item.env ?? {}));
      }
      result = { results };
    } else {
      const agentDir = process.env.PI_CODING_AGENT_DIR;
      const cases = [];
      for (const c of input.cases ?? []) {
        const path = resolve(agentDir, "keybindings.json");
        if (c.content !== undefined && c.content !== null) {
          mkdirSync(agentDir, { recursive: true });
          writeFileSync(path, c.content, "utf8");
        }
        const manager = KeybindingsManager.create(agentDir);
        const keys = {};
        for (const keyName of c.getKeys ?? []) keys[keyName] = manager.getKeys(keyName);
        cases.push({
          name: c.name ?? "",
          loadError: manager.getLoadError() ?? null,
          userBindings: manager.getUserBindings(),
          keys,
          resolved: manager.getEffectiveConfig(),
        });
      }
      result = { cases };
    }
  } else if (probe === "agent-tool-runner") {
    const agent = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/agent/dist/agent-loop.js")).href);
    const usage = { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, totalTokens: 0, cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0 } };
    const assistantMessage = { role: "assistant", content: [], api: "openai-responses", provider: "openai", model: "mock", usage, stopReason: "stop", timestamp: 1 };
    const echoSchema = { type: "object", properties: { value: { type: "string" } }, required: ["value"], additionalProperties: false };
    const hookCalls = [];
    const executed = [];
    const updates = [];
    const echo = {
      name: "echo", label: "Echo", description: "Echo tool", parameters: echoSchema,
      async execute(_toolCallId, params, _signal, onUpdate) {
        executed.push(String(params.value));
        onUpdate?.({ content: [{ type: "text", text: "partial" }], details: {} });
        return { content: [{ type: "text", text: params.value }], details: {}, structuredContent: { value: params.value } };
      },
    };
    const failing = {
      name: "failing", label: "Failing", description: "Returns an error result", parameters: { type: "object", properties: {} },
      async execute() { executed.push("failing"); return { content: [{ type: "text", text: "bad" }], details: { partial: true }, isError: true }; },
    };
    const throwing = {
      name: "throwing", label: "Throwing", description: "Throws", parameters: { type: "object", properties: {} },
      async execute() { executed.push("throwing"); throw new Error("boom"); },
    };
    const terminating = {
      name: "terminating", label: "Terminating", description: "Terminates", parameters: { type: "object", properties: {} },
      async execute() { executed.push("terminating"); return { content: [{ type: "text", text: "done" }], details: {}, terminate: true }; },
    };
    const tools = [echo, failing, throwing, terminating];
    const context = { messages: [], tools: [] };
    const beforeToolCall = async ({ toolCall, args }) => {
      hookCalls.push(`before ${toolCall.id}`);
      const value = args.value;
      if (value === "blocked") return { block: true, reason: "nope" };
      if (value === "blocked-default") return { block: true };
      if (value === "blocked-terminate") return { block: true, reason: "stop", terminate: true };
      if (value === "mutate") args.value = 123;
      if (value === "throw-before") throw new Error("before boom");
      return undefined;
    };
    const afterToolCall = async ({ toolCall, result, isError }) => {
      hookCalls.push(`after ${toolCall.id}:${isError}`);
      const id = toolCall.id;
      if (id === "redact") return { content: [{ type: "text", text: "redacted" }] };
      if (id === "structured-replace") return { structuredContent: { value: "replaced" } };
      if (id === "both") return { content: [{ type: "text", text: "redacted" }], structuredContent: { value: "both" } };
      if (id === "details-note") return { details: { note: "kept" } };
      if (id === "throw-after") throw new Error("after boom");
      if (id === "terminate-after") return { terminate: true };
      if (id === "unfail") return { isError: false };
      return undefined;
    };
    const call = (id, name, args, extra = {}) => ({ type: "toolCall", id, name, arguments: args, ...extra });
    const calls = [
      call("normal", "echo", { value: "a" }),
      call("invalid", "echo", { value: { nested: true } }),
      call("blocked", "echo", { value: "blocked" }),
      call("missing", "missing", {}),
      call("fail", "failing", {}),
      call("throw", "throwing", {}),
      call("blocked-default", "echo", { value: "blocked-default" }),
      call("blocked-terminate", "echo", { value: "blocked-terminate" }),
      call("mutate", "echo", { value: "mutate" }),
      call("redact", "echo", { value: "x" }),
      call("structured-replace", "echo", { value: "x" }),
      call("both", "echo", { value: "x" }),
      call("details-note", "echo", { value: "x" }),
      call("throw-before", "echo", { value: "throw-before" }),
      call("terminate-after", "echo", { value: "x" }),
      call("unfail", "failing", {}),
      call("throw-after", "throwing", {}),
      call("terminating", "terminating", {}),
      call("aborted", "echo", { value: "a" }, { aborted: true }),
    ];
    const cases = [];
    for (const rawCall of calls) {
      const aborted = rawCall.aborted === true;
      const c = { ...rawCall };
      delete c.aborted;
      const ac = new AbortController();
      if (aborted) ac.abort();
      const outcome = await agent.runToolCall(c, {
        tools, assistantMessage, context, beforeToolCall, afterToolCall,
        onUpdate: (partial) => updates.push(partial), signal: ac.signal,
      });
      const result = outcome.result ?? {};
      const resultOut = { content: result.content ?? [] };
      if (result.details !== undefined) resultOut.details = result.details;
      if (result.structuredContent !== undefined) resultOut.structuredContent = result.structuredContent;
      if (result.usage !== undefined) resultOut.usage = result.usage;
      if (result.terminate !== undefined) resultOut.terminate = result.terminate;
      cases.push({
        id: c.id,
        toolCall: outcome.toolCall,
        isError: outcome.isError,
        result: resultOut,
      });
    }
    const batchRule = [false, true].map((terminate) => {
      const results = terminate ? [{ content: [], details: {}, terminate: true }, { content: [], details: {}, terminate: true }] : [{ content: [], details: {}, terminate: true }, { content: [], details: {} }];
      return results.length > 0 && results.every((r) => r.terminate === true);
    });
    result = { cases, hookCalls, executed, updates, batchRule };
  } else if (probe === "powershell-tool") {
    const { createRequire, syncBuiltinESMExports } = await import("node:module");
    const { EventEmitter } = await import("node:events");
    const { PassThrough } = await import("node:stream");
    const require = createRequire(import.meta.url);
    const fsMod = require("node:fs");
    const cpMod = require("node:child_process");
    const origAccess = fsMod.accessSync, origSpawnSync = cpMod.spawnSync, origSpawn = cpMod.spawn;
    const origPlatform = Object.getOwnPropertyDescriptor(process, "platform");
    const psMod = await load("core/tools/powershell.js");
    let installed = new Set();
    let whereMap = {};
    let spawnCalls = [];
    fsMod.accessSync = (p) => { if (!installed.has(p)) throw Object.assign(new Error("ENOENT"), { code: "ENOENT" }); };
    cpMod.spawnSync = (command, args = []) => {
      if (command === "where") {
        const found = whereMap[args[0]];
        return found ? { status: 0, stdout: `${found}\r\n` } : { status: 1, stdout: "" };
      }
      return { status: 1, stdout: "" };
    };
    cpMod.spawn = (file, args = [], options = {}) => {
      spawnCalls.push({ file, args: [...args], options });
      const child = new EventEmitter();
      child.pid = 12345;
      child.stdout = new PassThrough();
      child.stderr = new PassThrough();
      child.stdin = new PassThrough();
      child.stdin.on("error", () => {});
      child.signalCode = null;
      child.kill = () => {};
      setImmediate(() => {
        child.stdout.end();
        child.stderr.end();
        child.emit("exit", 0, null);
        child.emit("close", 0, null);
      });
      return child;
    };
    syncBuiltinESMExports();
    Object.defineProperty(process, "platform", { configurable: true, value: "win32" });
    const envKeys = ["ProgramFiles", "SystemRoot", "POWERSHELL_TELEMETRY_OPTOUT"];
    const savedEnv = {};
    for (const k of envKeys) { savedEnv[k] = process.env[k]; delete process.env[k]; }
    process.env.ProgramFiles = "C:\\Program Files";
    process.env.SystemRoot = "C:\\Windows";
    const pwsh = "C:\\Program Files\\PowerShell\\7\\pwsh.exe";
    const winps = "C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe";
    const cwd = process.cwd();
    const runInvocation = async (name, shellPath, command, envOverride) => {
      installed = new Set([shellPath]);
      whereMap = shellPath.toLowerCase().endsWith("pwsh.exe") ? { "pwsh.exe": shellPath } : { "powershell.exe": shellPath };
      spawnCalls = [];
      const operations = psMod.createLocalPowerShellOperations();
      const options = { onData: () => {} };
      if (envOverride) options.env = { ...process.env, ...envOverride };
      await operations.exec(command, cwd, options).catch(() => {});
      const call = spawnCalls[0];
      return {
        name,
        file: call?.file ?? null,
        args: call?.args ?? null,
        telemetryOptout: call?.options?.env?.POWERSHELL_TELEMETRY_OPTOUT ?? null,
        stdio0: call?.options?.stdio?.[0] ?? null,
        windowsHide: call?.options?.windowsHide ?? null,
      };
    };
    const invocation = [];
    invocation.push(await runInvocation("powershell_utf8_suffix", winps, "Write-Output hi"));
    invocation.push(await runInvocation("pwsh_no_suffix", pwsh, "Write-Output hi"));
    invocation.push(await runInvocation("powershell_trailing_backtick", winps, "Write-Output hi `"));
    invocation.push(await runInvocation("telemetry_env_preserved", pwsh, "Write-Output hi", { POWERSHELL_TELEMETRY_OPTOUT: "0" }));
    const definition = psMod.createPowerShellToolDefinition(cwd);
    const toolDef = {
      name: definition.name,
      label: definition.label,
      description: definition.description,
      promptSnippet: definition.promptSnippet,
      promptGuidelines: definition.promptGuidelines,
      parameters: definition.parameters,
      constrainedSampling: definition.constrainedSampling,
    };
    cpMod.spawn = origSpawn;
    cpMod.spawnSync = origSpawnSync;
    fsMod.accessSync = origAccess;
    Object.defineProperty(process, "platform", origPlatform);
    for (const k of envKeys) { if (savedEnv[k] === undefined) delete process.env[k]; else process.env[k] = savedEnv[k]; }
    syncBuiltinESMExports();
    result = { invocation, toolDef };
  } else if (probe === "clipboard") {
    const { createRequire, syncBuiltinESMExports } = await import("node:module");
    const require = createRequire(import.meta.url);
    const fsMod = require("node:fs");
    const osMod = require("node:os");
    const { shell: _sh } = { shell: null };
    const origPlatform = osMod.platform;
    let currentPlatform = "linux";
    osMod.platform = () => currentPlatform;
    syncBuiltinESMExports();
    const clip = await load("utils/clipboard.js");
    const os = await import("node:os");
    const path = await import("node:path");
    const binDir = path.resolve(process.cwd(), "clipbin");
    fsMod.mkdirSync(binDir, { recursive: true });
    const logFile = path.resolve(process.cwd(), "clip.log");
    const oldPath = process.env.PATH ?? "";
    process.env.PATH = `${binDir}:${oldPath}`;
    process.env.CLIP_LOG = logFile;
    const origWrite = process.stdout.write;
    let oscWrites = [];
    process.stdout.write = ((chunk, ...rest) => {
      const text = typeof chunk === "string" ? chunk : Buffer.from(chunk).toString("utf8");
      if (text.startsWith("\x1b]52;c;")) { oscWrites.push(text); return true; }
      return origWrite.call(process.stdout, chunk, ...rest);
    });
    const envKeys = ["SSH_CONNECTION", "SSH_CLIENT", "MOSH_CONNECTION", "WAYLAND_DISPLAY", "DISPLAY", "TERMUX_VERSION", "WT_SESSION", "WSL_DISTRO_NAME", "WSL_INTEROP", "WSLENV", "PI_CLIPBOARD_OSC52"];
    const withEnv = async (overrides, fn) => {
      const saved = {};
      for (const key of envKeys) { saved[key] = process.env[key]; delete process.env[key]; }
      try {
        for (const [k, v] of Object.entries(overrides ?? {})) {
          if (v === undefined || v === null) delete process.env[k]; else process.env[k] = v;
        }
        return await fn();
      } finally {
        for (const key of envKeys) { if (saved[key] === undefined) delete process.env[key]; else process.env[key] = saved[key]; }
      }
    };
    const setupCommands = (commands) => {
      for (const entry of fsMod.readdirSync(binDir)) fsMod.unlinkSync(path.join(binDir, entry));
      if (fsMod.existsSync(logFile)) fsMod.unlinkSync(logFile);
      for (const [name, spec] of Object.entries(commands ?? {})) {
        const script = spec.script ?? `#!/bin/sh\nin=$(cat)\nprintf '%s %s|%s\\n' '${name}' "$*" "$in" >> "$CLIP_LOG"\n${spec.output ? `printf '%s' '${String(spec.output).replaceAll("'", "'\\''")}'\n` : ""}exit ${spec.exit ?? 0}\n`;
        const file = path.join(binDir, name);
        fsMod.writeFileSync(file, script, { mode: 0o755 });
        fsMod.chmodSync(file, 0o755);
      }
    };
    const readCalls = () => fsMod.existsSync(logFile) ? fsMod.readFileSync(logFile, "utf8").split("\n").filter((l) => l.length > 0) : [];
    const runCase = async (name, platform, env, commands, op, text) => {
      currentPlatform = platform;
      oscWrites = [];
      return await withEnv(env, async () => {
        setupCommands(commands);
        try {
          const output = op === "read" ? await clip.readClipboardText() : (await clip.copyToClipboard(text), "ok");
          return { name, result: output, osc52: oscWrites, calls: readCalls() };
        } catch (error) {
          return { name, result: { error: error instanceof Error ? error.message : String(error) }, osc52: oscWrites, calls: readCalls() };
        }
      });
    };
    const out = [];
    out.push(await runCase("read_wayland", "linux", { WAYLAND_DISPLAY: "wayland-0", DISPLAY: ":0" }, { "wl-paste": { output: "wayland text" } }, "read"));
    out.push(await runCase("read_wayland_empty", "linux", { WAYLAND_DISPLAY: "wayland-0", DISPLAY: ":0" }, { "wl-paste": { output: "" }, "xclip": { output: "stale" } }, "read"));
    out.push(await runCase("read_x11_fallback", "linux", { DISPLAY: ":0" }, { "xclip": { exit: 1 }, "xsel": { output: "X11 text" } }, "read"));
    out.push(await runCase("read_missing", "linux", {}, {}, "read"));
    out.push(await runCase("read_termux", "android", { TERMUX_VERSION: "0.119" }, { "termux-clipboard-get": { output: "term" } }, "read"));
    out.push(await runCase("read_termux_missing", "android", { TERMUX_VERSION: "0.119" }, {}, "read"));
    out.push(await runCase("copy_darwin_pbcopy", "darwin", {}, { "pbcopy": {} }, "copy", "hello"));
    out.push(await runCase("copy_win_clip", "win32", {}, { "clip": {} }, "copy", "hello"));
    out.push(await runCase("copy_linux_xclip", "linux", { DISPLAY: ":0" }, { "xclip": {} }, "copy", "hello"));
    out.push(await runCase("copy_linux_wl_fallback", "linux", { WAYLAND_DISPLAY: "wayland-0", DISPLAY: ":0" }, { "wl-copy": { exit: 1 }, "xclip": { exit: 1 }, "xsel": {} }, "copy", "hello"));
    out.push(await runCase("copy_termux", "android", { TERMUX_VERSION: "0.119" }, { "termux-clipboard-set": {} }, "copy", "hello"));
    out.push(await runCase("copy_termux_fail", "android", { TERMUX_VERSION: "0.119" }, {}, "copy", "hello"));
    out.push(await runCase("copy_wayland_fail", "linux", { WAYLAND_DISPLAY: "wayland-0", DISPLAY: ":0" }, { "wl-copy": { exit: 1 }, "xclip": { exit: 1 }, "xsel": { exit: 1 } }, "copy", "hello"));
    out.push(await runCase("copy_x11_fail", "linux", { DISPLAY: ":0" }, { "xclip": { exit: 1 }, "xsel": { exit: 1 } }, "copy", "hello"));
    out.push(await runCase("copy_headless_osc52", "linux", {}, {}, "copy", "hello"));
    out.push(await runCase("copy_remote_osc52", "darwin", { SSH_CONNECTION: "client server" }, { "pbcopy": {} }, "copy", "hello"));
    out.push(await runCase("copy_pi_osc52", "linux", { DISPLAY: ":0", PI_CLIPBOARD_OSC52: "1" }, { "xclip": {} }, "copy", "hello"));
    out.push(await runCase("copy_oversized_remote", "darwin", { SSH_CONNECTION: "client server" }, {}, "copy", "x".repeat(80_000)));
    out.push(await runCase("copy_wsl_wt_osc52", "linux", { WSL_DISTRO_NAME: "Ubuntu", WT_SESSION: "session" }, {}, "copy", "hello"));
    const wslWslpathNormal = `#!/bin/sh\ncontent=$(cat "$2")\nprintf 'wslpath|%s\\n' "$content" >> "$CLIP_LOG"\nprintf '%s\\n' '\\\\wsl.localhost\\Ubuntu\\tmp\\clip.txt'\n`;
    const wslPowershellNormal = `#!/bin/sh\nprintf 'powershell.exe|%s\\n' "$3" >> "$CLIP_LOG"\n`;
    out.push(await runCase("copy_wsl_powershell", "linux", { WSL_DISTRO_NAME: "Ubuntu" }, { "wslpath": { script: wslWslpathNormal }, "powershell.exe": { script: wslPowershellNormal } }, "copy", "héllo"));
    const wslWslpathSize = `#!/bin/sh\nsize=$(wc -c < "$2")\nprintf 'wslpath|%s\\n' "$size" >> "$CLIP_LOG"\nprintf '%s\\n' '\\\\wsl.localhost\\Ubuntu\\tmp\\clip.txt'\n`;
    const wslPowershellSize = `#!/bin/sh\nprintf 'powershell.exe|%s\\n' "$3" >> "$CLIP_LOG"\n`;
    out.push(await runCase("copy_wsl_wt_oversized", "linux", { WSL_DISTRO_NAME: "Ubuntu", WT_SESSION: "session" }, { "wslpath": { script: wslWslpathSize }, "powershell.exe": { script: wslPowershellSize } }, "copy", "x".repeat(80_000)));
    out.push(await runCase("copy_wsl_interop_fail", "linux", { WSL_DISTRO_NAME: "Ubuntu" }, {}, "copy", "hello"));
    out.push(await runCase("copy_wsl_wayland", "linux", { WSL_DISTRO_NAME: "Ubuntu", WAYLAND_DISPLAY: "wayland-0" }, { "wl-copy": {} }, "copy", "hello"));
    process.stdout.write = origWrite;
    osMod.platform = origPlatform;
    syncBuiltinESMExports();
    process.env.PATH = oldPath;
    delete process.env.CLIP_LOG;
    result = { cases: out };
  } else if (probe === "platform-utils") {
    const { createRequire, syncBuiltinESMExports } = await import("node:module");
    const require = createRequire(import.meta.url);
    const fsMod = require("node:fs");
    const cpMod = require("node:child_process");
    const { shell } = { shell: await load("utils/shell.js") };
    const wslMod = await load("utils/wsl.js");
    const pathsMod = await load("utils/paths.js");
    const origAccess = fsMod.accessSync, origSpawn = cpMod.spawnSync, origRead = fsMod.readFileSync;
    const origPlatform = Object.getOwnPropertyDescriptor(process, "platform");
    let currentInstalled = new Set();
    let currentWhere = {};
    let currentWhich = {};
    let currentGit = null;
    let currentGitShellPath = undefined;
    let currentSpawnError = false;
    let spawnCalls = [];
    let procVersion = null;
    let procVersionError = false;
    let procReads = 0;
    fsMod.accessSync = (p) => {
      if (!currentInstalled.has(p)) throw Object.assign(new Error("not found"), { code: "ENOENT" });
    };
    fsMod.readFileSync = (p, ...rest) => {
      if (p === "/proc/version") {
        procReads++;
        if (procVersionError) throw Object.assign(new Error("ENOENT"), { code: "ENOENT" });
        return procVersion;
      }
      return origRead(p, ...rest);
    };
    cpMod.spawnSync = (command, args = []) => {
      spawnCalls.push([command, ...args]);
      if (currentSpawnError) return { status: null, stdout: null, error: new Error("spawn where ENOENT") };
      if (command === "where") {
        const found = currentWhere[args[0]];
        return found ? { status: 0, stdout: `${found}\r\n` } : { status: 1, stdout: "" };
      }
      if (command === "which") {
        const found = currentWhich[args[0]];
        return found ? { status: 0, stdout: `${found}\n` } : { status: 1, stdout: "" };
      }
      if (command === currentGit && args.join(" ") === "var GIT_SHELL_PATH") {
        return currentGitShellPath === null ? { status: 1, stdout: "" } : { status: 0, stdout: `${currentGitShellPath}\n` };
      }
      throw new Error(`unexpected spawn: ${command} ${args.join(" ")}`);
    };
    syncBuiltinESMExports();
    const attempt = (fn) => {
      try { return fn(); }
      catch (error) { return { error: error instanceof Error ? error.message : String(error) }; }
    };
    const withPlatform = (platform, fn) => {
      Object.defineProperty(process, "platform", { configurable: true, value: platform });
      try { return fn(); } finally { Object.defineProperty(process, "platform", origPlatform); }
    };
    const envKeys = ["ProgramFiles", "ProgramFiles(x86)", "SystemRoot", "WSL_DISTRO_NAME", "WSL_INTEROP", "WSLENV"];
    const withEnv = (overrides, fn) => {
      const saved = {};
      for (const key of envKeys) { saved[key] = process.env[key]; delete process.env[key]; }
      try {
        for (const [k, v] of Object.entries(overrides ?? {})) {
          if (v === undefined || v === null) delete process.env[k]; else process.env[k] = v;
        }
        return fn();
      } finally {
        for (const key of envKeys) { if (saved[key] === undefined) delete process.env[key]; else process.env[key] = saved[key]; }
      }
    };
    const cfgJson = (c) => ({ shell: c.shell, args: c.args, ...(c.commandTransport !== undefined ? { commandTransport: c.commandTransport } : {}) });
    const out = {};
    const customCases = [
      ["D:\\WinNT\\", "d:/WINNT/System32/BASH.EXE", true],
      ["D:\\WinNT", "D:\\WinNT\\Sysnative\\bash.exe", true],
      [null, "E:\\Windows\\System32\\bash.exe", true],
      ["D:\\WinNT", "D:\\Git\\bin\\bash.exe", false],
      ["D:\\WinNT", "E:\\Windows\\System32\\bash.exe", false],
      ["WinNT", "C:\\Windows\\System32\\bash.exe", false],
      [null, "C:\\Program Files\\Git\\bin\\bash.exe", false],
      [null, "C:\\msys64\\usr\\bin\\bash", false],
      [null, "C:\\Users\\me\\AppData\\Local\\Microsoft\\WindowsApps\\bash.exe", false],
      [null, "C:\\Users\\me\\AppData\\Local\\Microsoft\\WindowsApps\\CanonicalGroupLimited.Ubuntu_79rhkp1fndgsc\\bash.exe", false],
      [null, "C:\\Program Files\\Git\\usr\\bin\\dash.exe", false],
      [null, "C:\\Program Files\\PowerShell\\7\\pwsh.exe", false],
    ];
    out.customShell = customCases.map(([systemRoot, shellPath, legacy]) => withPlatform("win32", () => withEnv({ SystemRoot: systemRoot }, () => {
      currentInstalled = new Set([shellPath]);
      spawnCalls = [];
      const res = attempt(() => cfgJson(shell.getShellConfig(shellPath)));
      return { systemRoot: systemRoot ?? null, shell: shellPath, result: res, spawnCalls: spawnCalls.length };
    })));
    const git = "G:\\Programmi Aggiuntivi\\Git\\cmd\\git.exe";
    const gitBash = "G:\\Programmi Aggiuntivi\\Git\\bin\\bash.exe";
    const wslBash = "C:\\Windows\\System32\\bash.exe";
    const programFilesBash = "C:\\Program Files\\Git\\bin\\bash.exe";
    const winEnv = { ProgramFiles: "C:\\Program Files", "ProgramFiles(x86)": "C:\\Program Files (x86)", SystemRoot: "C:\\Windows" };
    const gitCase = (name, installed, gitShellPath, where) => withPlatform("win32", () => withEnv(winEnv, () => {
      currentInstalled = new Set(installed);
      currentWhere = where ?? { "git.exe": git, "bash.exe": wslBash };
      currentGit = git;
      currentGitShellPath = gitShellPath;
      spawnCalls = [];
      const res = attempt(() => cfgJson(shell.getShellConfig()));
      return { name, result: res, spawnCalls };
    }));
    out.gitShell = [
      gitCase("git_on_path", [git, gitBash, wslBash], "G:/Programmi Aggiuntivi/Git/usr/bin/sh.exe"),
      gitCase("programfiles_first", [programFilesBash, git, gitBash], "G:/Programmi Aggiuntivi/Git/usr/bin/sh.exe"),
      gitCase("no_shell_path", [git, gitBash, wslBash], null),
      gitCase("outside_layout", [git, gitBash, wslBash], "G:/Tools/sh.exe"),
      gitCase("missing_launcher", [git, "G:\\Programmi Aggiuntivi\\Other\\usr\\bin\\sh.exe", wslBash], "G:/Programmi Aggiuntivi/Other/usr/bin/sh.exe"),
      gitCase("no_bash", [], null, {}),
    ];
    const psEnv = { ProgramFiles: "D:\\Applications", SystemRoot: "E:\\WinNT" };
    const pwsh7 = "D:\\Applications\\PowerShell\\7\\pwsh.exe";
    const windowsPowerShell = "E:\\WinNT\\System32\\WindowsPowerShell\\v1.0\\powershell.exe";
    const psCase = (name, platform, installed, where, spawnError=false) => withPlatform(platform, () => withEnv(psEnv, () => {
      currentInstalled = new Set(installed);
      currentWhere = where ?? {};
      currentSpawnError = spawnError;
      spawnCalls = [];
      const res = attempt(() => cfgJson(shell.getPowerShellConfig()));
      return { name, result: res, spawnCalls };
    }));
    out.powerShell = [
      psCase("pwsh_on_path", "win32", ["E:\\Tools\\pwsh.exe"], { "pwsh.exe": "E:\\Tools\\pwsh.exe" }),
      psCase("programfiles_pwsh7", "win32", [pwsh7, windowsPowerShell], { "powershell.exe": windowsPowerShell }),
      psCase("winps_on_path", "win32", ["E:\\Tools\\powershell.exe", windowsPowerShell], { "powershell.exe": "E:\\Tools\\powershell.exe" }),
      psCase("systemroot_fallback", "win32", [windowsPowerShell], {}, true),
      psCase("missing", "win32", [], {}, false),
      psCase("non_windows", "linux", [], {}, false),
    ];
    const unixCase = (name, installed, which, custom) => withPlatform("linux", () => withEnv({}, () => {
      currentInstalled = new Set(installed);
      currentWhich = which ?? {};
      spawnCalls = [];
      const res = attempt(() => cfgJson(shell.getShellConfig(custom)));
      return { name, result: res, spawnCalls };
    }));
    out.unixShell = [
      unixCase("bin_bash", ["/bin/bash"], {}),
      unixCase("bash_on_path", [], { bash: "/usr/local/bin/bash" }),
      unixCase("fallback_sh", [], {}),
      unixCase("custom_missing", [], {}, "/missing/bash"),
    ];
    cpMod.spawnSync = origSpawn;
    syncBuiltinESMExports();
    const wslCase = (name, platform, env, version, error=false) => withEnv(env, () => {
      procVersion = version; procVersionError = error; procReads = 0;
      const res = attempt(() => ({ value: wslMod.isWSL(platform, { ...env }) }));
      return { name, ...res, procReads };
    });
    out.wsl = [
      wslCase("distro", "linux", { WSL_DISTRO_NAME: "Ubuntu" }, "plain"),
      wslCase("interop", "linux", { WSL_INTEROP: "/run/WSL/1_interop" }, "plain"),
      wslCase("wsl_env", "linux", { WSLENV: "WT_SESSION/u" }, "plain"),
      wslCase("kernel", "linux", {}, "Linux version 6.6.87.2-microsoft-standard-WSL2 (root@...)"),
      wslCase("plain", "linux", {}, "Linux version 6.8.0-45-generic"),
      wslCase("read_error", "linux", {}, null, true),
      wslCase("win32", "win32", { WSLENV: "WT_SESSION/u" }, "microsoft"),
      wslCase("darwin", "darwin", { WSL_DISTRO_NAME: "Ubuntu" }, "microsoft"),
    ];
    fsMod.accessSync = origAccess;
    fsMod.readFileSync = origRead;
    syncBuiltinESMExports();
    out.paths = {
      comparison: {
        winKeys: withPlatform("win32", () => [pathsMod.getPathComparisonKey("c:\\Users\\me\\.agents\\skills"), pathsMod.getPathComparisonKey("C:\\Users\\Me\\.agents\\skills")]),
        winEqual: withPlatform("win32", () => pathsMod.pathsEqual("c:\\Users\\me", "C:/Users/Me/")),
        winDiffer: withPlatform("win32", () => pathsMod.pathsEqual("C:\\Users\\me", "D:\\Users\\me")),
        winWithin: withPlatform("win32", () => [pathsMod.isPathWithin("C:\\Users\\Me", "c:\\users\\me\\project"), pathsMod.isPathWithin("C:\\Users\\Me", "C:\\Users\\Me2"), pathsMod.isPathWithin("C:\\", "c:\\Users"), pathsMod.isPathWithin("\\\\server\\share", "\\\\SERVER\\Share\\folder")]),
        linuxEqual: withPlatform("linux", () => pathsMod.pathsEqual("/home/me", "/home/Me")),
        linuxWithin: withPlatform("linux", () => [pathsMod.isPathWithin("/home/me", "/home/me"), pathsMod.isPathWithin("/home/me", "/home/me/project"), pathsMod.isPathWithin("/home/me/", "/home/me/project"), pathsMod.isPathWithin("/home/me", "/home/me2"), pathsMod.isPathWithin("/", "/home")]),
      },
      shorten: withPlatform("linux", () => [
        pathsMod.shortenHomePath("/home/me", "/home/me"),
        pathsMod.shortenHomePath("/home/me/project", "/home/me"),
        pathsMod.shortenHomePath("/home/me2/project", "/home/me"),
        pathsMod.shortenHomePath("/home/Me/project", "/home/me"),
        pathsMod.shortenHomePath("/etc/passwd", "/"),
        pathsMod.shortenHomePath("home/me/project", "/home/me"),
        pathsMod.shortenHomePath("/home/me/project", ""),
      ]).concat(withPlatform("win32", () => [
        pathsMod.shortenHomePath("c:\\users\\me\\project", "C:\\Users\\Me"),
        pathsMod.shortenHomePath("\\\\server\\share\\folder", "\\\\server\\share"),
      ])),
      windowsShellPaths: ["/c/Users/example/project", "/cygdrive/d/work", "/mnt/e/source", "/c", "C:/Users/example", "C:\\Users\\example", "//server/share/file", "/c/Users\\example", "relative/file", "/tmp/file"].map((p) => ({ input: p, output: pathsMod.normalizeWindowsShellPath(p) })),
      normalize: withPlatform("linux", () => [
        pathsMod.normalizePath("~", { homeDir: "/home/me" }),
        pathsMod.normalizePath("~/file.txt", { homeDir: "/home/me" }),
        pathsMod.normalizePath("~draft.md", { homeDir: "/home/me" }),
        pathsMod.normalizePath("  padded  ", { trim: true, homeDir: "/home/me" }),
      ]),
      resolve: withPlatform("linux", () => [
        pathsMod.resolvePath("~draft.md", "/tmp/pi-paths-cwd"),
        pathsMod.resolvePath("subdir/file.txt", "/tmp/pi-paths-cwd"),
        pathsMod.resolvePath("subdir/file.txt", "file:///tmp/pi-paths-cwd"),
        pathsMod.resolvePath("file:///tmp/pi-paths-cwd/file%20with%20spaces.txt", "/tmp/pi-paths-cwd/base"),
      ]),
      cwdRelative: withPlatform("linux", () => [
        pathsMod.getCwdRelativePath("/tmp/pi-paths-cwd/..config/AGENTS.md", "/tmp/pi-paths-cwd") ?? null,
        pathsMod.getCwdRelativePath("/tmp/pi-paths-cwd/../AGENTS.md", "/tmp/pi-paths-cwd") ?? null,
        pathsMod.formatPathRelativeToCwdOrAbsolute("/tmp/pi-paths-cwd/sub/file.txt", "/tmp/pi-paths-cwd"),
        pathsMod.formatPathRelativeToCwdOrAbsolute("/other/file.txt", "/tmp/pi-paths-cwd"),
      ]),
      local: ["my-package", "./foo", "file:///tmp/foo", "npm:package", "git://repo", "https://example.com", "github:a/b", "builtin:x"].map((p) => ({ input: p, local: pathsMod.isLocalPath(p) })),
      linkUrl: [
        pathsMod.resolveLinkUrl("https://pi.dev/", "/repo") ?? null,
        pathsMod.resolveLinkUrl("mailto:a@b.c", "/repo") ?? null,
        pathsMod.resolveLinkUrl("platform_note.md", process.cwd()) ?? null,
        pathsMod.resolveLinkUrl("missing.md", process.cwd()) ?? null,
      ],
    };
    out.misc = {
      sanitize: ["a\x00b\x08c\td\ne\rf\x1fg\uFFF9h\uFFFBz", "plain"].map((s) => ({ input: s, output: shell.sanitizeBinaryOutput(s) })),
    };
    result = out;
  } else if (probe === "terminal-capabilities") {
    const img = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/tui/dist/terminal-image.js")).href);
    const term = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/tui/dist/terminal.js")).href);
    const ENV_KEYS = ["TERM","TERM_PROGRAM","ORCA_IMAGE_PROTOCOL","TERMINAL_EMULATOR","COLORTERM","TMUX","KITTY_WINDOW_ID","GHOSTTY_RESOURCES_DIR","WEZTERM_PANE","ITERM_SESSION_ID","WT_SESSION","ALACRITTY_WINDOW_ID","WARP_SESSION_ID","WARP_TERMINAL_SESSION_UUID","PI_HYPERLINKS","PI_IMAGE_PROTOCOL","PI_TRUE_COLOR","SSH_CONNECTION","SSH_TTY","PI_TUI_ESC_TIMEOUT"];
    const withEnv = (overrides, fn) => {
      const saved = {};
      for (const key of ENV_KEYS) { saved[key] = process.env[key]; delete process.env[key]; }
      try {
        for (const [k, v] of Object.entries(overrides ?? {})) {
          if (v === undefined || v === null) delete process.env[k]; else process.env[k] = v;
        }
        return fn();
      } finally {
        for (const key of ENV_KEYS) {
          if (saved[key] === undefined) delete process.env[key]; else process.env[key] = saved[key];
        }
      }
    };
    const out = {};
    const envCases = [
      ["unknown", {}, false],
      ["unknown_colorterm", { COLORTERM: "truecolor" }, false],
      ["unknown_24bit", { COLORTERM: "24bit" }, false],
      ["unknown_direct", { TERM: "xterm-direct" }, false],
      ["overrides", { TERM_PROGRAM: "iterm.app", PI_HYPERLINKS: "1", PI_IMAGE_PROTOCOL: "kitty", PI_TRUE_COLOR: "1" }, false],
      ["overrides_off", { TERM_PROGRAM: "iterm.app", PI_HYPERLINKS: "0", PI_IMAGE_PROTOCOL: "none", PI_TRUE_COLOR: "0" }, false],
      ["auto_env", { TERM_PROGRAM: "ghostty", PI_HYPERLINKS: "auto", PI_IMAGE_PROTOCOL: "auto", PI_TRUE_COLOR: "auto" }, false],
      ["tmux_true", { TMUX: "/tmp/tmux", TERM_PROGRAM: "ghostty" }, true],
      ["tmux_false", { TMUX: "/tmp/tmux", TERM_PROGRAM: "ghostty" }, false],
      ["tmux_term", { TERM: "tmux-256color", TERM_PROGRAM: "iterm.app", COLORTERM: "truecolor" }, true],
      ["tmux_override", { TMUX: "/tmp/tmux", PI_HYPERLINKS: "1", PI_IMAGE_PROTOCOL: "kitty" }, false],
      ["screen", { TERM: "screen-256color", COLORTERM: "truecolor" }, false],
      ["screen_direct", { TERM: "screen-direct" }, false],
      ["herdr", { TERM_PROGRAM: "herdr", TERM: "xterm-256color", COLORTERM: "truecolor", KITTY_WINDOW_ID: "1" }, false],
      ["rex", { TERM_PROGRAM: "rex" }, false],
      ["orca", { TERM_PROGRAM: "orca", ORCA_IMAGE_PROTOCOL: "kitty" }, false],
      ["orca_no_proto", { TERM_PROGRAM: "orca" }, false],
      ["kitty_id", { KITTY_WINDOW_ID: "1" }, false],
      ["kitty_program", { TERM_PROGRAM: "Kitty" }, false],
      ["ghostty_term", { TERM: "xterm-ghostty" }, false],
      ["ghostty_res", { GHOSTTY_RESOURCES_DIR: "/x" }, false],
      ["wezterm", { WEZTERM_PANE: "2" }, false],
      ["warp", { TERM_PROGRAM: "WarpTerminal" }, false],
      ["warp_id", { WARP_SESSION_ID: "s" }, false],
      ["iterm", { ITERM_SESSION_ID: "w0" }, false],
      ["iterm_app", { TERM_PROGRAM: "iTerm.app" }, false],
      ["wt", { WT_SESSION: "guid" }, false],
      ["alacritty_term", { TERM: "alacritty" }, false],
      ["alacritty_id", { ALACRITTY_WINDOW_ID: "1" }, false],
      ["vscode", { TERM_PROGRAM: "vscode" }, false],
      ["zed", { TERM_PROGRAM: "zed" }, false],
      ["jediterm", { TERMINAL_EMULATOR: "JetBrains-JediTerm" }, false],
      ["windows_default", { TERM: "xterm-256color" }, true],
      ["image_protocol_iterm2", { PI_IMAGE_PROTOCOL: "iterm2" }, false],
      ["image_protocol_0", { PI_IMAGE_PROTOCOL: "0", KITTY_WINDOW_ID: "1" }, false],
    ];
    const detect = {};
    for (const [name, env, tmux] of envCases) {
      detect[name] = withEnv(env, () => img.detectCapabilities(() => tmux));
    }
    out.detect = detect;
    // overrides and cache
    out.overrides = withEnv({ PI_HYPERLINKS: "1", PI_IMAGE_PROTOCOL: "kitty", PI_TRUE_COLOR: "1" }, () => {
      img.resetCapabilitiesCache();
      img.setCapabilityOverrides({});
      img.setCapabilityOverrides({ images: null, trueColor: false, hyperlinks: false });
      const overridden = img.getCapabilities();
      img.setCapabilityOverrides({});
      const restored = img.getCapabilities();
      img.resetCapabilitiesCache();
      return { overridden, restored };
    });
    img.resetCapabilitiesCache();
    img.setCapabilityOverrides({});
    // keyboard protocol helpers
    out.keyboard = {
      parse: ["\x1b[?7u", "\x1b[?0u", "\x1b[?62;4;52c", "\x1b[?u", "\x1b[>7u", "abc", "\x1b[?12u"].map((s) => ({ input: s, parsed: term.parseKeyboardProtocolNegotiationSequence(s) ?? null })),
      prefixes: ["\x1b[", "\x1b[?", "\x1b[?7", "\x1b[?12;3", "\x1b[?7u", "a"].map((s) => ({ input: s, prefix: /^\x1b\[(?:\?[\d;]*)?$/.test(s) })),
      normalize: [["\r", true, true], ["\x1b\r", true, true], ["\x1b\r", true, false], ["\x1b\r", false, true], ["\r", false, true], ["\r", true, false], ["\x1b[13;2u", true, true], ["a", true, true]].map(([data, detectShift, shift]) => ({ data, detectShift, shift, result: term.normalizeNativeShiftEnterInput(data, detectShift, shift) })),
      apple: [["\r", true, true], ["\r", true, false], ["\r", false, true], ["\x1b[13;2u", true, true], ["a", true, true]].map(([data, apple, shift]) => ({ data, apple, shift, result: term.normalizeAppleTerminalInput(data, apple, shift) })),
      escapeTimeout: [
        ["configured", { PI_TUI_ESC_TIMEOUT: "80" }],
        ["configured_ssh", { PI_TUI_ESC_TIMEOUT: "80", SSH_TTY: "/dev/pts/1" }],
        ["invalid_abc", { PI_TUI_ESC_TIMEOUT: "abc" }],
        ["invalid_zero", { PI_TUI_ESC_TIMEOUT: "0" }],
        ["invalid_neg", { PI_TUI_ESC_TIMEOUT: "-5" }],
        ["empty", { PI_TUI_ESC_TIMEOUT: "" }],
        ["ssh_connection", { SSH_CONNECTION: "10.0.0.1 22" }],
        ["ssh_tty", { SSH_TTY: "/dev/pts/1" }],
        ["default", {}],
      ].map(([name, env]) => ({ name, value: term.resolveEscapeTimeoutMs(env) })),
    };
    // image helpers
    const longB64 = "A".repeat(9000);
    const png = Buffer.from([0x89, 0x50, 0x4e, 0x47, 13,10,26,10, 0,0,0,13, 0,0,0,0, 0,0,0,20, 0,0,0,10]).toString("base64");
    const gif = Buffer.concat([Buffer.from("GIF89a"), Buffer.from([40,1,60,2])]).toString("base64");
    const jpeg = Buffer.from([0xff,0xd8, 0xff,0xc0, 0x00,0x11, 0x08, 0x00,0x20, 0x00,0x30, 0x03, 0x01,0x11,0x00, 0xff,0xd9]).toString("base64");
    const webpVp8 = Buffer.alloc(30); webpVp8.write("RIFF",0); webpVp8.write("WEBP",8); webpVp8.write("VP8 ",12); webpVp8.writeUInt16LE(128,26); webpVp8.writeUInt16LE(64,28);
    const webpVp8x = Buffer.alloc(30); webpVp8x.write("RIFF",0); webpVp8x.write("WEBP",8); webpVp8x.write("VP8X",12); webpVp8x[24]=0x39; webpVp8x[25]=0x05; webpVp8x[26]=0; webpVp8x[27]=0x2c; webpVp8x[28]=0x01; webpVp8x[29]=0;
    const r1 = img.calculateImageCellSize({ widthPx: 800, heightPx: 600 }, 40);
    const r2 = img.calculateImageCellSize({ widthPx: 800, heightPx: 600 }, 40, 10);
    const r3 = img.calculateImageCellSize({ widthPx: 1000, heightPx: 333 }, 50, undefined, undefined, true);
    const r4 = img.calculateImageCellSize({ widthPx: 333, heightPx: 1000 }, 50, undefined, undefined, true);
    img.setCapabilities({ images: "kitty", trueColor: true, hyperlinks: true });
    const kittyId = 7;
    const renderedKitty = img.renderImage("AAAA", { widthPx: 800, heightPx: 600 }, { maxWidthCells: 40, imageId: kittyId });
    const kittyMeta = img.registerKittyImageMetadata({ imageId: kittyId, columns: 3, rows: 2, widthPx: 120, heightPx: 80 });
    const kittyLine = "\x1b_Ga=T,f=100,q=2,c=3,r=2,i=7;AAAA\x1b\\text";
    const kittyPlacement = img.getKittyImagePlacement(kittyLine);
    const kittyRows = img.getKittyImagePlacementRows(kittyLine);
    const kittyMetaRead = img.getKittyImageMetadata(kittyLine);
    const kittyCrop = img.cropKittyImageLine(kittyLine, 1, 1);
    const kittyMaxRows = img.getMaxKittyImageRows();
    const extentKitty = img.getImageLineExtent(kittyLine);
    img.setCapabilities({ images: "iterm2", trueColor: false, hyperlinks: false });
    const renderedIterm = img.renderImage("AAAA", { widthPx: 800, heightPx: 600 }, { maxWidthCells: 20 });
    const extentIterm = img.getImageLineExtent("\x1b]1337;File=inline=1;width=5:AAAA\x07text");
    const imageLine = { kitty: img.isImageLine(kittyLine), iterm: img.isImageLine("\x1b]1337;File=inline=1:AAAA\x07"), text: img.isImageLine("plain") };
    const stripped = img.stripImageSequences("before\x1b_Ga=T;AAAA\x1b\\after\x1b]1337;File=inline=1:AAAA\x07end");
    const hyper = img.hyperlink("link", "https://example.com/a");
    const hyperLong = img.hyperlink("link", "h".repeat(9000));
    img.setCapabilities({ images: null, trueColor: false, hyperlinks: true });
    const fallbackLinked = img.imageFallback("image/png", { widthPx: 10, heightPx: 20 }, "/tmp/a b.png");
    const fallbackPlain = img.imageFallback("image/jpeg", undefined, "rel/a.jpg");
    img.setCapabilities({ images: null, trueColor: false, hyperlinks: false });
    const fallbackNoLink = img.imageFallback("image/gif", { widthPx: 1, heightPx: 2 }, "/tmp/a.png");
    out.images = {
      encodings: {
        kittySmall: img.encodeKitty("AAAA"),
        kittyOpts: img.encodeKitty("AAAA", { columns: 2, rows: 3, imageId: 9, moveCursor: false }),
        kittyLong: img.encodeKitty(longB64),
        deleteImage: img.deleteKittyImage(5),
        deleteAll: img.deleteAllKittyImages(),
        deletePlacements: img.deleteAllKittyPlacements(),
        itermSmall: img.encodeITerm2("AAAA"),
        itermOpts: img.encodeITerm2("AAAA", { width: 10, height: "auto", name: "a b.png", preserveAspectRatio: false, inline: false }),
      },
      cellSizes: { r1, r2, r3, r4, rows: img.calculateImageRows({ widthPx: 800, heightPx: 600 }, 40) },
      dimensions: {
        png: img.getPngDimensions(png), pngBad: img.getPngDimensions("AAAA"),
        jpeg: img.getJpegDimensions(jpeg), gif: img.getGifDimensions(gif),
        webpVp8: img.getWebpDimensions(webpVp8), webpVp8x: img.getWebpDimensions(webpVp8x), webpBad: img.getWebpDimensions("AAAA"),
        byMime: img.getImageDimensions(png, "image/png"), unknown: img.getImageDimensions(png, "image/bmp"),
      },
      renderedKitty, renderedIterm, kittyMaxRows,
      kittyMetaRead, kittyRows, kittyPlacement,
      kittyCrop,
      extentKitty: { ...extentKitty, endCol: extentKitty.endCol === Infinity ? null : extentKitty.endCol },
      extentIterm: { ...extentIterm, endCol: extentIterm.endCol === Infinity ? null : extentIterm.endCol },
      imageLine, stripped, hyper, hyperLong, fallbackLinked, fallbackPlain, fallbackNoLink,
    };
    img.resetCapabilitiesCache();
    img.setCapabilityOverrides({});
    result = out;
  } else if (probe === "virtual-models") {
    const { ModelRuntime } = await load("core/model-runtime.js");
    const { AuthStorage } = await load("core/auth-storage.js");
    const { InMemoryModelsStore } = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/models-store.js")).href);
    const { getSupportedThinkingLevels } = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/models.js")).href);
    const vm = await load("core/virtual-models.js");
    const { SessionManager } = await load("core/session-manager.js");
    const agentDir = process.env.PI_CODING_AGENT_DIR;
    const attempt = (fn) => {
      try { return fn(); }
      catch (error) { return { error: error instanceof Error ? error.message : String(error) }; }
    };
    const modelJson = (m) => ({
      id: m.id, name: m.name, api: m.api, provider: m.provider, baseUrl: m.baseUrl,
      reasoning: m.reasoning, input: m.input, contextWindow: m.contextWindow, maxTokens: m.maxTokens,
      ...(m.thinkingLevelMap !== undefined ? { thinkingLevelMap: m.thinkingLevelMap } : {}),
      ...(m.cost !== undefined ? { cost: m.cost } : {}),
    });
    const routeSummary = (r) => ({
      model: { provider: r.model.provider, id: r.model.id },
      thinkingLevel: r.thinkingLevel,
      reason: r.reason,
      previous: r.previous ? { provider: r.previous.model.provider, id: r.previous.model.id, thinkingLevel: r.previous.thinkingLevel ?? null } : null,
      failed: r.failed ? { provider: r.failed.model.provider, id: r.failed.model.id, thinkingLevel: r.failed.thinkingLevel ?? null, message: r.failed.message } : null,
      state: r.state ?? null,
      messages: r.messages.map((m) => m.role),
      hasSignal: r.signal !== undefined && r.signal !== null,
    });
    const out = {};
    if (input.op === "suite") {
      const credentials = AuthStorage.inMemory({ faux: { type: "api_key", key: "sk-test" } });
      const runtime = await ModelRuntime.create({
        credentials,
        modelsStore: new InMemoryModelsStore(),
        modelsPath: resolve(agentDir, "models.json"),
        allowModelNetwork: false,
      });
      const requests = [];
      let currentState = null;
      const makeRoute = (name) => async (request) => {
        requests.push(routeSummary(request));
        if (name === "virtual") return { model: request.model, thinkingLevel: "off" };
        if (name === "unknown") return { model: { ...request.model, provider: "faux", id: "missing", api: "openai-completions", baseUrl: "http://x", reasoning: false, input: ["text"], cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0 }, contextWindow: 0, maxTokens: 0 }, thinkingLevel: "off" };
        const id = request.thinkingLevel === "high" ? "large" : "small";
        const model = runtime.getModel("faux", id);
        let state;
        if (name === "stateful") {
          const prev = request.state ?? { phase: "plan" };
          state = request.reason === "direct" ? { ignored: true } : { phase: prev.phase === "plan" ? "build" : "plan", count: (request.state?.count ?? 0) + 1 };
        }
        return { model, thinkingLevel: request.thinkingLevel === "high" ? "high" : "low", ...(state !== undefined ? { state } : {}) };
      };
      const definition = {
        provider: "router", id: "auto", name: "Auto", thinkingLevels: ["low", "high"],
        route: makeRoute("basic"),
      };
      runtime.registerVirtualModel(definition);
      const virtual = runtime.getModel("router", "auto");
      const modelInfo = {
        ...modelJson(virtual),
        supported: getSupportedThinkingLevels(virtual),
      };
      const large = runtime.getModel("faux", "large");
      const small = runtime.getModel("faux", "small");
      const messages = [
        { role: "user", content: "first", timestamp: 1 },
        { role: "assistant", content: [{ type: "text", text: "answer" }], api: large.api, provider: large.provider, model: large.id, thinkingLevel: "medium", usage: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, totalTokens: 0, cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0 } }, stopReason: "stop", timestamp: 2 },
        { role: "user", content: "second", timestamp: 3 },
      ];
      const low = await runtime.resolveModel(virtual, messages, { reason: "user", thinkingLevel: "low" });
      const high = await runtime.resolveModel(virtual, messages, { reason: "user", thinkingLevel: "high" });
      const failed = {
        role: "assistant", content: [], api: large.api, provider: large.provider, model: large.id, thinkingLevel: "high",
        usage: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, totalTokens: 0, cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0 } },
        stopReason: "error", errorMessage: "overloaded_error", timestamp: 10,
      };
      const retry = await runtime.resolveModel(virtual, messages, { reason: "retry", thinkingLevel: "low", failed });
      const failedRoute = {
        role: "assistant", content: [], api: virtual.api, provider: virtual.provider, model: virtual.id,
        usage: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, totalTokens: 0, cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0 } },
        stopReason: "error", errorMessage: "router failed", timestamp: 11,
      };
      const retryAfterRouteFailure = await runtime.resolveModel(virtual, messages, { reason: "retry", thinkingLevel: "low", failed: failedRoute });
      // lists and availability
      const route = () => ({ model: runtime.getModel("faux", "small"), thinkingLevel: "off" });
      runtime.registerVirtualModel({ ...definition, provider: "faux", id: "auto", route });
      runtime.registerVirtualModel({ ...definition, provider: "faux", id: "fast", name: "Fast", route });
      runtime.registerVirtualModel({ ...definition, id: "second", name: "Second", route });
      const listFaux = runtime.getModels("faux").map((m) => m.id);
      const listRouter = runtime.getModels("router").map((m) => m.id);
      const availableFaux = (await runtime.getAvailable()).filter((m) => m.provider === "faux").map((m) => m.id);
      const availableRouter = (await runtime.getAvailable()).filter((m) => m.provider === "router").map((m) => m.id);
      const conflict = attempt(() => runtime.registerVirtualModel({ ...definition, provider: "faux", id: "large" }));
      const fastResolution = await runtime.resolveModel(runtime.getModel("faux", "fast"), [], { reason: "user", thinkingLevel: "off" });
      runtime.unregisterVirtualModel("faux", "fast");
      runtime.unregisterVirtualModel("router", "auto");
      const afterUnregisterFaux = runtime.getModels("faux").map((m) => m.id);
      const afterUnregisterRouter = runtime.getModels("router").map((m) => m.id);
      const missingResolution = attempt; // marker
      const badTargets = [];
      for (const target of [virtual, { ...virtual, provider: "faux", id: "missing" }]) {
        runtime.registerVirtualModel({ ...definition, provider: "router", id: "bad", route: () => ({ model: target, thinkingLevel: "off" }) });
        try {
          await runtime.resolveModel(runtime.getModel("router", "bad"), [], { reason: "user", thinkingLevel: "low" });
          badTargets.push({ ok: true });
        } catch (error) {
          badTargets.push({ error: error instanceof Error ? error.message : String(error) });
        }
      }
      // stateful routing & direct
      runtime.registerVirtualModel({ ...definition, provider: "router", id: "phased", name: "Phased", route: makeRoute("stateful") });
      const phased = runtime.getModel("router", "phased");
      const beforeState = requests.length;
      const s1 = await runtime.resolveModel(phased, [], { reason: "user", thinkingLevel: "low", state: undefined });
      const s2 = await runtime.resolveModel(phased, [], { reason: "continuation", thinkingLevel: "low", state: s1.state });
      const s3 = await runtime.resolveModel(phased, [], { reason: "direct", thinkingLevel: "low", state: undefined });
      const stateRequests = requests.slice(beforeState);
      // branch selection and state helpers
      const lookupLog = [];
      const getModel = (provider, id) => {
        lookupLog.push(`${provider}/${id}`);
        return runtime.getModel(provider, id);
      };
      const mkAssistant = (provider, id, extra = {}) => ({
        type: "message", id: `${provider}-${id}`, parentId: null, timestamp: "2026-01-01T00:00:01.000Z",
        message: {
          role: "assistant", content: [{ type: "text", text: "ok" }], api: provider === "router" ? "pi-virtual" : "openai-completions",
          provider, model: id, stopReason: "stop",
          usage: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, totalTokens: 0, cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0 } },
          timestamp: 2, ...extra,
        },
      });
      const mc = (provider, modelId, extra = {}) => ({ type: "model_change", id: `mc-${provider}-${modelId}`, parentId: null, timestamp: "2026-01-01T00:00:01.000Z", provider, modelId, ...extra });
      const selPhysical = (() => {
        lookupLog.length = 0;
        const branch = [mc("faux", "small", { id: "m0" }), ...Array.from({ length: 5 }, (_, i) => ({ ...mkAssistant("faux", "large"), id: `a${i}` }))];
        return { selection: vm.getBranchSelection(branch, getModel), lookups: [...lookupLog] };
      })();
      const selRouted = (() => {
        lookupLog.length = 0;
        const branch = [mc("faux", "small", { id: "m0" }), mkAssistant("faux", "small"), mc("router", "auto"), ...Array.from({ length: 5 }, (_, i) => ({ ...mkAssistant("faux", "large"), id: `a${i}` }))];
        return { selection: vm.getBranchSelection(branch, getModel), lookups: [...lookupLog] };
      })();
      const selLastChangeNoResponses = (() => {
        lookupLog.length = 0;
        const branch = [mc("router", "auto", { id: "m0" }), mkAssistant("faux", "small"), mc("faux", "small", { id: "m1" })];
        return { selection: vm.getBranchSelection(branch, getModel), lookups: [...lookupLog] };
      })();
      const selLatestPhysical = (() => {
        lookupLog.length = 0;
        const branch = [mkAssistant("faux", "small"), mkAssistant("faux", "large"), mkAssistant("router", "auto", { stopReason: "error", errorMessage: "router failed" })];
        return { selection: vm.getBranchSelection(branch, getModel), lookups: [...lookupLog] };
      })();
      const stateBranch = [
        { type: "custom", id: "c1", parentId: null, timestamp: "2026-01-01T00:00:01.000Z", customType: "pi.virtual-model-state", data: { provider: "router", modelId: "auto", state: { phase: "plan" } } },
        { type: "custom", id: "c2", parentId: "c1", timestamp: "2026-01-01T00:00:02.000Z", customType: "other", data: { provider: "router", modelId: "auto", state: { phase: "bad" } } },
        { type: "custom", id: "c3", parentId: "c2", timestamp: "2026-01-01T00:00:03.000Z", customType: "pi.virtual-model-state", data: { provider: "router", modelId: "auto", state: { phase: "build", count: 2 } } },
        { type: "custom", id: "c4", parentId: "c3", timestamp: "2026-01-01T00:00:04.000Z", customType: "pi.virtual-model-state", data: { provider: "router", modelId: "other", state: { phase: "wrong" } } },
      ];
      out.scenario = {
        modelInfo,
        low: { model: { provider: low.model.provider, id: low.model.id }, thinkingLevel: low.thinkingLevel, state: low.state ?? null },
        high: { model: { provider: high.model.provider, id: high.model.id }, thinkingLevel: high.thinkingLevel, state: high.state ?? null },
        retry: { model: { provider: retry.model.provider, id: retry.model.id }, thinkingLevel: retry.thinkingLevel },
        retryAfterRouteFailure: { model: { provider: retryAfterRouteFailure.model.provider, id: retryAfterRouteFailure.model.id }, thinkingLevel: retryAfterRouteFailure.thinkingLevel },
        requests,
        listFaux, listRouter, availableFaux, availableRouter,
        conflict,
        fastResolution: { provider: fastResolution.model.provider, id: fastResolution.model.id, thinkingLevel: fastResolution.thinkingLevel },
        afterUnregisterFaux, afterUnregisterRouter,
        badTargets,
        state: {
          s1: { model: s1.model.id, thinkingLevel: s1.thinkingLevel, state: s1.state ?? null },
          s2: { model: s2.model.id, thinkingLevel: s2.thinkingLevel, state: s2.state ?? null },
          s3: { model: s3.model.id, thinkingLevel: s3.thinkingLevel, state: s3.state ?? null },
          stateRequests,
        },
        branchSelection: { physical: selPhysical, routed: selRouted, lastChangeNoResponses: selLastChangeNoResponses, latestPhysical: selLatestPhysical },
        virtualState: vm.getVirtualModelState(stateBranch, "router", "auto") ?? null,
        virtualStateMissing: vm.getVirtualModelState(stateBranch, "router", "missing") ?? null,
        isVirtual: { virtual: vm.isVirtualModel(virtual), physical: vm.isVirtualModel(small) },
        latestResponse: vm.findLatestResponse([
          { role: "assistant", stopReason: "stop", model: "small" },
          { role: "assistant", stopReason: "error", model: "large" },
          { role: "assistant", stopReason: "aborted", model: "large" },
        ])?.model ?? null,
      };
    }
    result = out;
  } else if (probe === "session-cwd") {
    const cwdMod = await load("core/session-cwd.js");
    const { SessionManager } = await load("core/session-manager.js");
    const attempt = (fn) => {
      try { return fn(); }
      catch (error) {
        return {
          errorName: error?.name ?? "Error",
          message: error?.message ?? String(error),
          ...(error?.issue ? { issue: error.issue } : {}),
        };
      }
    };
    const out = {};
    for (const c of input.cases ?? []) {
      let item;
      if (c.op === "issue" || c.op === "assert") {
        let sm;
        if (c.sessionFile) {
          sm = SessionManager.open(resolve(process.cwd(), c.sessionFile));
        } else {
          sm = SessionManager.inMemory(resolve(process.cwd(), c.memoryCwd ?? "."), undefined, []);
        }
        const fallback = resolve(process.cwd(), c.fallbackCwd ?? ".");
        if (c.op === "issue") {
          item = attempt(() => {
            const issue = cwdMod.getMissingSessionCwdIssue(sm, fallback);
            return { issue: issue ?? null };
          });
        } else {
          item = attempt(() => {
            cwdMod.assertSessionCwdExists(sm, fallback);
            return { ok: true };
          });
        }
      } else if (c.op === "formatError") {
        item = attempt(() => ({ value: cwdMod.formatMissingSessionCwdError(c.issue) }));
      } else if (c.op === "formatPrompt") {
        item = attempt(() => ({ value: cwdMod.formatMissingSessionCwdPrompt(c.issue) }));
      } else if (c.op === "options") {
        item = attempt(() => ({ value: cwdMod.getMissingSessionCwdOptions(c.issue) }));
      } else {
        throw new Error(`unknown session-cwd op: ${c.op}`);
      }
      out[c.name] = item;
    }
    result = out;
  } else if (probe === "branch-summarization") {
    const bm = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/coding-agent/dist/core/compaction/branch-summarization.js")).href);
    const { SessionManager } = await load("core/session-manager.js");
    const { contentText } = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/utils/text.js")).href);
    const attempt = (fn) => {
      try { return fn(); }
      catch (error) { return { error: error instanceof Error ? error.message : String(error) }; }
    };
    const out = {};
    const mkUsage = (u) => ({
      input: u?.input ?? 0, output: u?.output ?? 0, cacheRead: u?.cacheRead ?? 0, cacheWrite: u?.cacheWrite ?? 0,
      totalTokens: u?.totalTokens ?? 0,
      cost: u?.cost ?? { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0 },
    });
    for (const c of input.cases ?? []) {
      let item;
      if (c.op === "collect") {
        item = await attempt(async () => {
          const sm = SessionManager.inMemory("/tmp/branch-probe-cwd", undefined, c.entries.map((e) => JSON.parse(JSON.stringify(e))));
          const r = bm.collectEntriesForBranchSummary(sm, c.oldLeafId ?? null, c.newLeafId ?? null);
          return { entries: r.entries.map((e) => e.id), commonAncestorId: r.commonAncestorId ?? null };
        });
      } else if (c.op === "prepare") {
        item = attempt(() => {
          const r = bm.prepareBranchEntries(c.entries, c.tokenBudget ?? 0);
          return {
            messages: r.messages,
            totalTokens: r.totalTokens,
            fileOps: { read: [...r.fileOps.read].sort(), written: [...r.fileOps.written].sort(), edited: [...r.fileOps.edited].sort() },
          };
        });
      } else if (c.op === "target") {
        const agentSession = await load("core/agent-session.js");
        item = attempt(() => {
          const r = agentSession.resolveTreeNavigationTarget(c.entry);
          return { newLeafId: r.newLeafId ?? null, editorText: r.editorText ?? null };
        });
      } else if (c.op === "generate") {
        const model = {
          id: c.model?.id ?? "test-model",
          name: c.model?.name ?? "Test Model",
          api: c.model?.api ?? "anthropic-messages",
          provider: c.model?.provider ?? "anthropic",
          baseUrl: c.model?.baseUrl ?? "https://api.anthropic.com",
          reasoning: c.model?.reasoning ?? false,
          input: c.model?.input ?? ["text"],
          cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0 },
          contextWindow: c.model?.contextWindow ?? 200000,
          maxTokens: c.model?.maxTokens ?? 8192,
        };
        let capture = null;
        let streamCalls = 0;
        const streamFn = async (m, context, requestOptions) => {
          streamCalls++;
          const sys = context.messages.find((x) => x.role === "system");
          const user = context.messages.find((x) => x.role === "user");
          capture = {
            model: { id: m.id, provider: m.provider, api: m.api },
            systemPrompt: sys ? contentText(sys.content, "") : "",
            userPrompt: user ? contentText(user.content, "") : "",
            options: {
              apiKey: requestOptions.apiKey ?? null,
              headers: requestOptions.headers ?? null,
              env: requestOptions.env ?? null,
              cacheRetention: requestOptions.cacheRetention ?? null,
              reasoning: requestOptions.reasoning ?? null,
              sessionIdIsUuid: typeof requestOptions.sessionId === "string" && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(requestOptions.sessionId),
              hasSignal: requestOptions.signal !== undefined && requestOptions.signal !== null,
            },
          };
          const spec = c.response ?? { kind: "text", text: "summary" };
          let content;
          let stopReason = "stop";
          let errorMessage;
          if (spec.kind === "toolCall") {
            content = [{ type: "toolCall", id: "tool-call-1", name: "read", arguments: { path: "README.md" } }];
            stopReason = "toolUse";
          } else if (spec.kind === "error") {
            content = spec.text ? [{ type: "text", text: spec.text }] : [];
            stopReason = "error";
            errorMessage = spec.errorMessage ?? "lost";
          } else if (spec.kind === "length") {
            content = [{ type: "text", text: spec.text ?? "partial" }];
            stopReason = "length";
          } else if (spec.kind === "aborted") {
            content = [];
            stopReason = "aborted";
          } else {
            content = [{ type: "text", text: spec.text ?? "summary" }];
          }
          const message = {
            role: "assistant",
            content,
            api: model.api,
            provider: model.provider,
            model: model.id,
            usage: mkUsage(spec.usage),
            stopReason,
            ...(errorMessage !== undefined ? { errorMessage } : {}),
            timestamp: 0,
          };
          return { result: async () => message };
        };
        item = await attempt(async () => {
          const r = await bm.generateBranchSummary(c.entries, {
            model,
            apiKey: c.apiKey,
            headers: c.headers,
            env: c.env,
            signal: new AbortController().signal,
            thinkingLevel: c.thinkingLevel,
            customInstructions: c.customInstructions,
            replaceInstructions: c.replaceInstructions,
            reserveTokens: c.reserveTokens,
            streamFn,
          });
          const result = {};
          if (r.aborted) result.aborted = true;
          else if (r.error !== undefined) result.error = r.error;
          else {
            result.summary = r.summary;
            if (r.usage !== undefined) result.usage = r.usage;
            if (r.readFiles !== undefined) result.readFiles = r.readFiles;
            if (r.modifiedFiles !== undefined) result.modifiedFiles = r.modifiedFiles;
          }
          return { result, request: capture, streamCalls };
        });
      } else {
        throw new Error(`unknown branch-summarization op: ${c.op}`);
      }
      out[c.name] = item;
    }
    result = out;
  } else if (probe === "constrained-sampling") {
    const cs = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/api/constrained-sampling.js")).href);
    const run = (fn) => {
      try {
        return { value: fn() };
      } catch (error) {
        return { error: error instanceof Error ? error.message : String(error) };
      }
    };
    const out = {};
    const attempt = (fn) => {
      try { return fn(); }
      catch (error) { return { error: error instanceof Error ? error.message : String(error) }; }
    };
    for (const c of input.cases ?? []) {
      let item;
      if (c.op === "makeStrict") {
        const pred = c.unsupportedKeys ? (key) => c.unsupportedKeys.includes(key) : undefined;
        item = attempt(() => ({ schema: cs.makeStrictJsonSchema(c.schema, pred) }));
      } else if (c.op === "prefers") {
        item = { value: cs.prefersJsonSchemaStrictSampling(c.tool) };
      } else if (c.op === "getParams") {
        item = attempt(() => ({ schema: cs.getJsonSchemaToolParameters(c.tool, c.strict) }));
      } else if (c.op === "resolveStrict") {
        const pred = c.unsupportedKeys ? (key) => c.unsupportedKeys.includes(key) : undefined;
        item = attempt(() => ({ value: cs.resolveJsonSchemaStrictSampling(c.tool, c.supports, pred) ?? null }));
      } else if (c.op === "resolveGrammar") {
        item = attempt(() => ({ value: cs.resolveGrammarConstrainedSampling(c.tool, c.supports) ?? null }));
      } else if (c.op === "grammarProperties") {
        item = attempt(() => ({ value: Object.fromEntries(cs.createGrammarToolInputProperties(c.tools, c.supports)) }));
      } else if (c.op === "grammarInput") {
        item = attempt(() => ({ value: cs.getGrammarToolInput(c.toolName, c.arguments, c.prop) }));
      } else if (c.op === "responsesTools") {
        const rs = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/api/openai-responses-shared.js")).href);
        item = attempt(() => ({ value: rs.convertResponsesTools(c.tools, c.options) }));
      } else if (c.op === "responsesMessages") {
        const rs = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/api/openai-responses-shared.js")).href);
        const model = c.model;
        const options = {};
        if (c.grammarToolInputProperties) options.grammarToolInputProperties = new Map(Object.entries(c.grammarToolInputProperties));
        if (c.supportsMidConvoSystemMessages !== undefined) options.supportsMidConvoSystemMessages = c.supportsMidConvoSystemMessages;
        if (c.supportsAdditionalTools !== undefined) options.supportsAdditionalTools = c.supportsAdditionalTools;
        if (c.supportsToolSearch !== undefined) options.supportsToolSearch = c.supportsToolSearch;
        const context = { messages: c.messages };
        const allowed = new Set(c.allowedToolCallProviders ?? ["openai"]);
        item = attempt(() => ({ value: rs.convertResponsesMessages(model, context, allowed, options) }));
      } else if (c.op === "grammarStream") {
        const buffer = { input: "", started: false, closed: false };
        const results = [];
        for (const step of c.steps ?? []) {
          if (step.op === "append") {
            results.push(attempt(() => ({ value: cs.appendGrammarToolInputJsonDelta(buffer, c.prop, step.delta) ?? null })));
          } else {
            const hasFinal = Object.prototype.hasOwnProperty.call(step, "final");
            results.push(attempt(() => ({ value: cs.closeGrammarToolInputJson(buffer, c.prop, hasFinal ? step.final : undefined) ?? null })));
          }
        }
        item = { results, state: { input: buffer.input, started: buffer.started, closed: buffer.closed } };
      } else {
        throw new Error(`unknown constrained-sampling op: ${c.op}`);
      }
      out[c.name] = item;
    }
    result = out;
  } else if (probe === "faux") {
    const compat = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/compat.js")).href);
    const { registerFauxProvider, fauxAssistantMessage, fauxText, fauxThinking, fauxToolCall, stream, complete } = compat;
    const FUTURE = 4102444800000;
    const msg = (text) => fauxAssistantMessage(text, { timestamp: FUTURE });
    const collect = async (eventStream) => {
      const events = [];
      for await (const event of eventStream) events.push(event);
      return events;
    };
    const serialize = (events) => events.map((event) => {
      if (event.type === "start") return { type: "start", partial: event.partial };
      if (event.type === "done") return { type: "done", reason: event.reason, message: event.message };
      if (event.type === "error") return { type: "error", reason: event.reason, error: event.error };
      const out = { type: event.type };
      if (event.contentIndex !== undefined) out.contentIndex = event.contentIndex;
      if (event.delta !== undefined) out.delta = event.delta;
      if (event.content !== undefined) out.content = event.content;
      if (event.toolCall !== undefined) out.toolCall = event.toolCall;
      return out;
    });
    const results = {};
    const basic = registerFauxProvider({ api: "faux-basic" });
    basic.setResponses([msg("hello world")]);
    const basicModel = basic.getModel();
    const basicContext = { messages: [{ role: "user", content: "hi there", timestamp: 1 }] };
    const basicResp = await complete(basicModel, basicContext);
    results.basic = {
      message: basicResp,
      callCount: basic.state.callCount,
      model: { id: basicModel.id, name: basicModel.name, reasoning: basicModel.reasoning, input: basicModel.input, contextWindow: basicModel.contextWindow, maxTokens: basicModel.maxTokens, baseUrl: basicModel.baseUrl },
    };
    const basic2 = registerFauxProvider({ api: "faux-helpers" });
    basic2.setResponses([fauxAssistantMessage([fauxThinking("think"), fauxToolCall("echo", { text: "hi" }, { id: "tool-1" }), fauxText("done")], { stopReason: "toolUse", timestamp: FUTURE })]);
    results.helpers = await complete(basic2.getModel(), basicContext);
    const multi = registerFauxProvider({ api: "faux-multi", models: [{ id: "faux-fast", name: "Faux Fast", reasoning: false }, { id: "faux-thinker", name: "Faux Thinker", reasoning: true }] });
    multi.setResponses([
      (_context, _options, _state, model) => fauxAssistantMessage(`${model.id}:${String(model.reasoning)}`),
      (_context, _options, _state, model) => fauxAssistantMessage(`${model.id}:${String(model.reasoning)}`),
    ]);
    const fast = await complete(multi.getModel("faux-fast"), basicContext);
    const thinker = await complete(multi.getModel("faux-thinker"), basicContext);
    results.models = { ids: multi.models.map((m) => m.id), first: multi.getModel().id, fastReasoning: multi.getModel("faux-fast").reasoning, thinkerReasoning: multi.getModel("faux-thinker").reasoning, fast: fast.content, thinker: thinker.content, unknownNull: multi.getModel("nope") === undefined };
    const rewritten = registerFauxProvider({ api: "custom-api", provider: "custom-provider", models: [{ id: "custom-model" }] });
    rewritten.setResponses([msg("hello")]);
    const rewriteResp = await complete(rewritten.getModel(), basicContext);
    results.rewrite = { api: rewriteResp.api, provider: rewriteResp.provider, model: rewriteResp.model };
    const queue = registerFauxProvider({ api: "faux-queue" });
    queue.setResponses([msg("first"), msg("second")]);
    const q1 = await complete(queue.getModel(), basicContext);
    const q2 = await complete(queue.getModel(), basicContext);
    const q3 = await complete(queue.getModel(), basicContext);
    results.queue = { first: q1.content, second: q2.content, exhaustedStop: q3.stopReason, exhaustedError: q3.errorMessage, pending: queue.getPendingResponseCount(), calls: queue.state.callCount };
    const queue2 = registerFauxProvider({ api: "faux-queue2" });
    queue2.setResponses([msg("first")]);
    const qa = await complete(queue2.getModel(), basicContext);
    queue2.setResponses([msg("second")]);
    const pendingAfterSet = queue2.getPendingResponseCount();
    const qb = await complete(queue2.getModel(), basicContext);
    queue2.appendResponses([msg("third"), msg("fourth")]);
    const pendingAfterAppend = queue2.getPendingResponseCount();
    const qc = await complete(queue2.getModel(), basicContext);
    const qd = await complete(queue2.getModel(), basicContext);
    results.replaceAppend = { a: qa.content, pendingAfterSet, b: qb.content, pendingAfterAppend, c: qc.content, d: qd.content, pendingFinal: queue2.getPendingResponseCount() };
    const factory = registerFauxProvider({ api: "faux-factory" });
    factory.setResponses([async (context, _options, state) => fauxAssistantMessage(`${context.messages.length}:${state.callCount}`)]);
    results.factory = (await complete(factory.getModel(), basicContext)).content;
    const throwing = registerFauxProvider({ api: "faux-throw" });
    throwing.setResponses([() => { throw new Error("boom"); }]);
    results.factoryThrow = serialize(await collect(stream(throwing.getModel(), basicContext)));
    const pendingP = registerFauxProvider({ api: "faux-pending" });
    pendingP.setResponses([fauxAssistantMessage("partial", { stopReason: "pending", timestamp: FUTURE })]);
    results.pendingStop = serialize(await collect(stream(pendingP.getModel(), basicContext)));
    const usageP = registerFauxProvider({ api: "faux-usage" });
    usageP.setResponses([msg("done")]);
    const toolDef = { name: "echo", description: "Echo back text", parameters: { type: "object", properties: { text: { type: "string" } } } };
    const usageCtx = {
      systemPrompt: "sys",
      tools: [toolDef],
      messages: [
        { role: "user", content: [{ type: "text", text: "hello" }, { type: "image", mimeType: "image/png", data: "abcd" }], timestamp: 1 },
        fauxAssistantMessage("prior"),
        { role: "toolResult", toolCallId: "tool-1", toolName: "echo", content: [{ type: "text", text: "tool out" }], isError: false, timestamp: 2 },
      ],
    };
    const usageResp = await complete(usageP.getModel(), usageCtx);
    results.usageEstimate = usageResp.usage;
    const cacheP = registerFauxProvider({ api: "faux-cache" });
    cacheP.setResponses([msg("first"), msg("second"), msg("third")]);
    const cacheCtx = { systemPrompt: "Be concise.", messages: [{ role: "user", content: "hello", timestamp: 1 }] };
    const c1 = await complete(cacheP.getModel(), cacheCtx, { sessionId: "session-1", cacheRetention: "short" });
    cacheCtx.messages.push(structuredClone(c1));
    cacheCtx.messages.push({ role: "user", content: "follow up", timestamp: 2 });
    const c2 = await complete(cacheP.getModel(), cacheCtx, { sessionId: "session-1", cacheRetention: "short" });
    results.cache = { first: c1.usage, second: c2.usage };
    const cacheP2 = registerFauxProvider({ api: "faux-cache2" });
    cacheP2.setResponses([msg("a"), msg("b"), msg("c"), msg("d")]);
    const User = (content) => ({ role: "user", content, timestamp: 1 });
    const opt = { sessionId: "session-1", cacheRetention: "short" };
    const p1 = await complete(cacheP2.getModel(), { messages: [User("hello world")] }, opt);
    const p2 = await complete(cacheP2.getModel(), { messages: [User("hello world"), User("next")] }, opt);
    const p3 = await complete(cacheP2.getModel(), { messages: [User("hello wide"), User("next")] }, opt);
    const none1 = await complete(cacheP2.getModel(), { messages: [User("hello world")] }, { sessionId: "s2", cacheRetention: "none" });
    results.cachePrefix = { p1: p1.usage, p2: p2.usage, p3: p3.usage, none: none1.usage };
    const orderP = registerFauxProvider({ api: "faux-order", tokenSize: { min: 1, max: 1 } });
    orderP.setResponses([fauxAssistantMessage([fauxThinking("go"), fauxText("ok"), fauxToolCall("echo", {}, { id: "tool-1" })], { stopReason: "toolUse", timestamp: FUTURE })]);
    results.eventOrder = serialize(await collect(stream(orderP.getModel(), basicContext)));
    const errP = registerFauxProvider({ api: "faux-err", tokenSize: { min: 2, max: 2 } });
    errP.setResponses([{ ...fauxAssistantMessage("partial"), stopReason: "error", errorMessage: "upstream failed", timestamp: FUTURE }]);
    results.explicitError = serialize(await collect(stream(errP.getModel(), basicContext)));
    const abortP = registerFauxProvider({ api: "faux-abortmsg", tokenSize: { min: 2, max: 2 } });
    abortP.setResponses([{ ...fauxAssistantMessage("partial"), stopReason: "aborted", errorMessage: "Request was aborted", timestamp: FUTURE }]);
    results.explicitAborted = serialize(await collect(stream(abortP.getModel(), basicContext)));
    const abortBefore = registerFauxProvider({ api: "faux-abort-before", tokensPerSecond: 50, tokenSize: { min: 3, max: 3 } });
    abortBefore.setResponses([msg("abcdefghijklmnopqrstuvwxyz")]);
    const ctsBefore = new AbortController(); ctsBefore.abort();
    results.abortBefore = serialize(await collect(stream(abortBefore.getModel(), basicContext, { signal: ctsBefore.signal })));
    const abortMid = registerFauxProvider({ api: "faux-abort-mid", tokensPerSecond: 100, tokenSize: { min: 3, max: 3 } });
    abortMid.setResponses([msg("abcdefghijklmnopqrstuvwxyz")]);
    const ctsMid = new AbortController();
    const midEvents = [];
    for await (const event of stream(abortMid.getModel(), basicContext, { signal: ctsMid.signal })) {
      midEvents.push(event);
      if (event.type === "text_delta") ctsMid.abort();
    }
    results.abortMid = serialize(midEvents);
    const { fauxProvider } = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/providers/faux.js")).href);
    const { createModels } = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/models.js")).href);
    const deferredP = fauxProvider({ api: "faux-deferred", deferred: { pendingFetches: 1, pollAfterMs: 25 } });
    const models = createModels();
    models.setProvider(deferredP.provider);
    deferredP.setResponses([fauxAssistantMessage("ready", { timestamp: FUTURE })]);
    const dModel = deferredP.getModel();
    const submissionEvents = await collect(models.streamSimple(dModel, basicContext, { deferred: true }));
    const submission = submissionEvents.at(-1).message;
    const handle = submission.deferred;
    const pendingMsg = await models.fetchDeferred(dModel, handle);
    const readyMsg = await models.fetchDeferred(dModel, handle);
    results.deferred = {
      eventTypes: submissionEvents.map((e) => e.type),
      submit: submission,
      pending: pendingMsg,
      ready: readyMsg,
      state: { callCount: deferredP.state.callCount, deferredFetchCount: deferredP.state.deferredFetchCount },
    };
    const cancelledP = fauxProvider({ api: "faux-deferred2" });
    const models2 = createModels();
    models2.setProvider(cancelledP.provider);
    cancelledP.setResponses([() => Promise.reject(new Error("deferred failed")), fauxAssistantMessage("cancelled", { timestamp: FUTURE })]);
    const cModel = cancelledP.getModel();
    const failedSubmissionEvents = await collect(models2.streamSimple(cModel, basicContext, { deferred: true }));
    const failedHandle = failedSubmissionEvents.at(-1).message.deferred;
    const failed = await models2.fetchDeferred(cModel, failedHandle);
    const cancelledSubmissionEvents = await collect(models2.streamSimple(cModel, basicContext, { deferred: true }));
    const cancelledHandle = cancelledSubmissionEvents.at(-1).message.deferred;
    await models2.cancelDeferred(cModel, cancelledHandle);
    const cancelled = await models2.fetchDeferred(cModel, cancelledHandle);
    results.deferredFailures = {
      failed,
      cancelled,
      cancelledState: cancelledP.state.cancelledDeferred,
    };
    result = results;
  } else if (probe === "telemetry") {
    const telemetry = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/telemetry/dist/index.js")).href);
    const { renderTrace } = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/telemetry/dist/render.js")).href);
    const { InMemoryTelemetryContext, NOOP_TELEMETRY_CONTEXT, NOOP_TELEMETRY_PROPAGATION, createTypedMetrics, createTypedSpanStarter } = telemetry;
    const attrs = (a) => JSON.parse(JSON.stringify(a ?? {}));
    const carrier = (c) => (c === undefined || c === null ? null : { ...c });
    const status = (s) => ({ status: s.status, ...(s.error === undefined ? {} : { error: { name: s.error.name, message: s.error.message } }) });
    const storedSpanJson = (sp) => ({
      id: sp.id, traceId: sp.traceId, parentId: sp.parentId ?? null, name: sp.name,
      startedMs: sp.startedMs, endedMs: sp.endedMs, attributes: attrs(sp.attributes),
      events: sp.events.map((e) => ({ name: e.name, timeMs: e.timeMs, attributes: attrs(e.attributes) })),
      links: sp.links.map((l) => ({ traceId: l.traceId, spanId: l.spanId, attributes: attrs(l.attributes) })),
      status: status(sp.status),
    });
    const storedTraceJson = (t) => ({ traceId: t.traceId, spans: t.spans.map(storedSpanJson) });
    const recordedSpanJson = (sp) => ({
      id: sp.id, parentId: sp.parentId ?? null, context: carrier(sp.context), parentContext: carrier(sp.parentContext),
      links: sp.links.map((l) => ({ context: carrier(l.context), attributes: attrs(l.attributes) })),
      name: sp.name, attributes: attrs(sp.attributes),
      events: sp.events.map((e) => ({ name: e.name, attributes: attrs(e.attributes) })),
      status: status(sp.status), settled: sp.settled, endSequence: sp.endSequence ?? null,
    });
    const measurementJson = (m) => ({
      kind: m.kind, name: m.name, value: m.value, attributes: attrs(m.attributes), context: carrier(m.context),
      ...(m.description === undefined ? {} : { description: m.description }),
      ...(m.unit === undefined ? {} : { unit: m.unit }),
      ...(m.boundaries === undefined ? {} : { boundaries: [...m.boundaries] }),
    });
    const ctx = new InMemoryTelemetryContext();
    let rootSpan; let childSpan;
    const ctx2 = new InMemoryTelemetryContext();
    let otherSpan;
    await ctx2.startSpan({ name: "other", attributes: { remote: true } }, (span) => { otherSpan = span; return 0; });
    const otherContext = otherSpan;
    await ctx.startSpan({
      name: "root",
      attributes: { env: "test", number: 42, tags: ["a", "b"] },
      links: [{ context: otherContext, attributes: { kind: "external" } }],
    }, async (span) => {
      rootSpan = span;
      span.addEvent("start", { phase: 1 });
      span.setAttributes({ extra: "merged" });
      await span.startSpan({ name: "child", attributes: { n: 2 } }, (child) => {
        childSpan = child;
        child.addLink({ context: otherContext, attributes: { from: "child" } });
        child.addEvent("child_event", { ok: true });
        return 7;
      });
      return 1;
    });
    await ctx.startSpan({ name: "explicit-error" }, (span) => {
      span.setStatus({ status: "error", error: { name: "Custom", message: "explicit" } });
      throw new Error("ignored");
    }).catch(() => {});
    await ctx.startSpan({ name: "throws" }, () => { throw new Error("boom"); }).catch(() => {});
    const lateResult = await childSpan.startSpan({ name: "late" }, () => 99);
    const carrierResult = ctx.inject(rootSpan);
    const extracted = ctx.extract(carrierResult);
    await extracted.startSpan({ name: "extracted-child" }, () => 0);
    await ctx.extract({ "pi-memory-scope": "x" }).startSpan({ name: "fallback-child" }, () => 0);
    const unknownInject = ctx.inject(otherContext) !== undefined;
    const malformedInject = ctx.inject({ metrics: null, propagation: null, startSpan: async () => null }) !== undefined;
    ctx.counter("requests", { description: "Request count", unit: "1" }).add(2, { route: "/a" });
    ctx.counter("requests", { description: "Request count", unit: "1" }).add(1, { route: "/b" });
    ctx.upDownCounter("inflight").add(-1);
    ctx.histogram("latency", { description: "Latency", unit: "ms", boundaries: [1, 5, 10] }).record(3, { route: "/a" }, childSpan);
    const metrics = ctx.getMetrics();
    const requestMetrics = await ctx.findMetrics({ name: "requests" });
    const requestA = await ctx.findMetrics({ name: "requests", attributes: { route: "/a" } });
    const interval = requestMetrics.length > 0 ? requestMetrics[0].intervalMs : 0;
    const boundedIn = await ctx.findMetrics({ name: "requests", startMin: interval, startMax: interval });
    const boundedOut = await ctx.findMetrics({ name: "requests", startMin: interval + 10000 });
    const traceId = carrierResult["pi-memory-trace"];
    const trace = await ctx.getTrace(traceId);
    const byName = await ctx.findTraces({ name: "root" });
    const byAttr = await ctx.findTraces({ attributes: { env: "test" } });
    const errors = await ctx.findTraces({ errors: true });
    const page1 = await ctx.findTraces({ limit: 1 });
    const page2 = page1.cursor === undefined ? { traces: [], cursor: undefined } : await ctx.findTraces({ limit: 1, cursor: page1.cursor });
    const typedCtx = new InMemoryTelemetryContext();
    const schema = {
      version: 1,
      metrics: {
        typed_counter: { description: "Typed", unit: "ms", kind: "counter", attributes: {} },
        typed_hist: { description: "Hist", unit: "ms", kind: "histogram", boundaries: [1, 5], attributes: {} },
      },
      spans: {},
    };
    const typedMetrics = createTypedMetrics(typedCtx, [schema]);
    typedMetrics.counter("typed_counter").add(4, { x: true });
    typedMetrics.histogram("typed_hist").record(2, undefined, typedCtx);
    const typedStarter = createTypedSpanStarter(typedCtx, [schema]);
    await typedStarter("outer", { a: 1 }, async (outer, startChild) => {
      await startChild("inner", { b: 2 }, () => 1);
      return 0;
    });
    const noopValue = await NOOP_TELEMETRY_CONTEXT.startSpan({ name: "noop" }, async (span) => {
      span.addEvent("x", { y: 1 });
      span.setStatus({ status: "error" });
      await span.startSpan({ name: "noop-child" }, () => 1);
      return 123;
    });
    const noopInject = NOOP_TELEMETRY_PROPAGATION.inject(NOOP_TELEMETRY_CONTEXT) === undefined;
    const noopExtractIsRoot = NOOP_TELEMETRY_PROPAGATION.extract({ a: "b" }) === NOOP_TELEMETRY_CONTEXT;
    const synthetic = [
      { id: "s1", traceId: "t1", name: "root\nname", startedMs: 1000.123, endedMs: 1001.5, attributes: { k: "v", "bad\u0001key": [1, 2] }, events: [{ name: "ev\tent", timeMs: 0.25, attributes: { ok: true } }], links: [{ traceId: "t\u0000x", spanId: "s9", attributes: { l: 1 } }], status: { status: "ok" } },
      { id: "s2", traceId: "t1", parentId: "s1", name: "child", startedMs: 1000.2, endedMs: 1000.7, attributes: {}, events: [], links: [], status: { status: "error", error: { name: "Err", message: "bad\nmsg" } } },
      { id: "s3", traceId: "t2", parentId: "missing", name: "orphan", startedMs: 1000.3, endedMs: 1000.4, attributes: {}, events: [], links: [], status: { status: "error" } },
    ];
    result = {
      spans: ctx.getSpans().map(recordedSpanJson),
      metrics: metrics.map(measurementJson),
      typedMetrics: typedCtx.getMetrics().map(measurementJson),
      typedSpans: typedCtx.getSpans().map(recordedSpanJson),
      trace: trace === undefined ? null : storedTraceJson(trace),
      byName: { count: byName.traces.length, names: byName.traces.map((t) => t.spans[0].name) },
      byAttr: { count: byAttr.traces.length },
      errors: { count: errors.traces.length, names: errors.traces.flatMap((t) => t.spans).filter((sp) => sp.status.status === "error").map((sp) => sp.name) },
      page1: { hasCursor: page1.cursor !== undefined, names: page1.traces.map((t) => t.spans[0].name) },
      page2: { hasCursor: page2.cursor !== undefined, names: page2.traces.map((t) => t.spans[0].name) },
      findMetrics: {
        requests: requestMetrics.map((m) => ({ name: m.name, kind: m.kind, unit: m.unit ?? null, attributes: attrs(m.attributes), count: m.count, sum: m.sum, min: m.min, max: m.max })),
        requestACount: requestA.length,
        boundedIn: boundedIn.length,
        boundedOut: boundedOut.length,
      },
      inject: { own: ctx.inject(rootSpan) !== undefined, other: unknownInject, foreignUnknown: unknownInject, noopCtx: malformedInject },
      carrier: carrier(carrierResult),
      lateResult,
      noop: { value: noopValue, inject: noopInject, extractIsRoot: noopExtractIsRoot },
      render: renderTrace(synthetic),
    };
  } else if (probe === "session-export-jsonl") {
    const { SessionManager } = await load("core/session-manager.js");
    const { exportSessionToJsonl } = await load("core/session-export.js");
    const cwd = process.cwd();
    const sessionFile = resolve(cwd, input.file ?? "session.jsonl");
    const manager = SessionManager.open(sessionFile);
    const output = input.output;
    const trailing = input.trailing === true;
    const createTrailingEntries = trailing
      ? (parentId, timestamp) => [
          {
            type: "custom",
            customType: "pi.share",
            id: "abcd1234",
            parentId,
            timestamp,
            data: { note: "trailing" },
          },
        ]
      : undefined;
    const exported = exportSessionToJsonl(manager, output, createTrailingEntries);
    const text = readFileSync(exported, "utf8");
    const records = text.split("\n").filter((line) => line.length > 0).map((line) => JSON.parse(line));
    const relativePath = relative(cwd, exported).split(sep).join("/");
    result = { path: relativePath, records, endsWithNewline: text.endsWith("\n") };
  } else if (probe === "themes") {
    const themeMod = await load("modes/interactive/theme/theme.js");
    const schemaMod = await load("modes/interactive/theme/theme-schema.js");
    const systemMod = await load("modes/interactive/theme/system-theme.js");
    const tokensMod = await load("modes/interactive/theme/theme-tokens.js");
    const controllerMod = await load("modes/interactive/theme/theme-controller.js");
    const colorsMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/tui/dist/colors.js")).href);
    const terminalColorsMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/tui/dist/terminal-colors.js")).href);
    const terminalImageMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/tui/dist/terminal-image.js")).href);
    const resourceLoaderMod = await load("core/resource-loader.js");
    const settingsMod = await load("core/settings-manager.js");
    const agentDir = process.env.PI_CODING_AGENT_DIR;
    const round = (n, digits = 9) => {
      if (typeof n !== "number" || !Number.isFinite(n)) return n;
      const m = 10 ** digits;
      return Math.round(n * m) / m;
    };
    const colorJson = (c) => {
      if (c.kind === "indexed") return { kind: "indexed", index: c.index };
      if (c.kind === "rgb") return { kind: "rgb", r: round(c.r), g: round(c.g), b: round(c.b) };
      return { kind: "oklch", l: round(c.l), c: round(c.c), h: round(c.h) };
    };
    const hexToRgb = (hex) => {
      const parsed = colorsMod.parseColor(hex);
      const rgb = colorsMod.colorToRgb(parsed);
      return { r: rgb.r, g: rgb.g, b: rgb.b };
    };
    const rgbToHexRgb = (value) => {
      if (value === null || value === undefined) return undefined;
      if (typeof value === "string") return hexToRgb(value);
      return { r: value.r, g: value.g, b: value.b };
    };
    const terminalColorsFrom = (c) => {
      if (!c) return {};
      const out = {};
      if (c.foreground !== undefined && c.foreground !== null) out.foreground = rgbToHexRgb(c.foreground);
      if (c.background !== undefined && c.background !== null) out.background = rgbToHexRgb(c.background);
      if (c.palette !== undefined && c.palette !== null) out.palette = c.palette.map(rgbToHexRgb);
      return out;
    };
    const exportColorsJson = (r) => {
      const o = {};
      for (const k of ["pageBg", "cardBg", "infoBg"]) if (r && r[k] !== undefined) o[k] = r[k];
      return o;
    };
    const tokenLists = Object.entries(tokensMod.THEME_TOKENS);
    const fgTokens = tokenLists.filter(([, d]) => d.slot === "foreground").map(([k]) => k);
    const bgTokens = tokenLists.filter(([, d]) => d.slot === "background").map(([k]) => k);
    const themeSummary = (t) => {
      const colors = {};
      for (const [token] of tokenLists) colors[token] = colorsMod.colorToHex(t.colors[token]);
      const fgAnsi = {};
      for (const token of fgTokens) fgAnsi[token] = t.getFgAnsi(token);
      const bgAnsi = {};
      for (const token of bgTokens) bgAnsi[token] = t.getBgAnsi(token);
      return {
        name: t.name ?? null,
        sourcePath: t.sourcePath ?? null,
        appearance: t.appearance,
        colorMode: t.getColorMode(),
        colors,
        fgAnsi,
        bgAnsi,
      };
    };
    const setValidator = (on) => themeMod.setThemeJsonValidator(on ? schemaMod.validateThemeJson : undefined);
    const attempt = async (fn) => {
      try { return { value: await fn() }; }
      catch (error) { return { error: error instanceof Error ? error.message : String(error) }; }
    };
    let changeCount = 0;
    let currentController = null;
    let fakeUi = null;
    const makeFakeUi = () => {
      const state = {
        invalidateCount: 0, renderCount: 0, notifications: [], unsubscribeCount: 0,
        listeners: [], queryCount: 0, queryMode: "resolve", queryColors: {},
        pendingResolve: null, pendingReject: null, lateReply: null,
      };
      const ui = {
        invalidate() { state.invalidateCount++; },
        requestRender() { state.renderCount++; },
        setTerminalColorSchemeNotifications(enabled) { state.notifications.push(enabled); },
        onTerminalColorSchemeChange(listener) {
          state.listeners.push(listener);
          return () => { state.unsubscribeCount++; state.listeners = state.listeners.filter((l) => l !== listener); };
        },
        queryTerminalColors(options) {
          state.queryCount++;
          state.lateReply = options.onLateReply ?? null;
          if (state.queryMode === "deferred") {
            return new Promise((resolve, reject) => { state.pendingResolve = resolve; state.pendingReject = reject; });
          }
          if (state.queryMode === "reject") return Promise.reject(new Error("query failed"));
          return Promise.resolve(state.queryColors);
        },
      };
      return { ui, state };
    };
    const runLifecycleCommand = async (cmd) => {
      switch (cmd.cmd) {
        case "setValidator": setValidator(cmd.enabled !== false); return null;
        case "setCapabilities": terminalImageMod.setCapabilities({ images: null, trueColor: !!cmd.trueColor, hyperlinks: false }); return null;
        case "resetCapabilities": terminalImageMod.resetCapabilitiesCache(); return null;
        case "setTerminalColors": themeMod.setTerminalColors(terminalColorsFrom(cmd.colors)); return null;
        case "setTerminalColorScheme": themeMod.setTerminalColorScheme(cmd.scheme ?? undefined); return null;
        case "markPending": themeMod.markTerminalColorsPending(); return null;
        case "setRegisteredThemes": {
          const themes = (cmd.paths ?? []).map((p) => themeMod.loadThemeFromPath(resolve(process.cwd(), p)));
          themeMod.setRegisteredThemes(themes);
          return null;
        }
        case "onThemeChange": themeMod.onThemeChange(() => { changeCount++; }); return null;
        case "initTheme": themeMod.initTheme(cmd.name ?? undefined, false); return null;
        case "setTheme": {
          const r = themeMod.setTheme(cmd.name, false);
          return r.error === undefined ? { success: r.success } : { success: r.success, error: r.error };
        }
        case "setThemeInstance": {
          const t = themeMod.loadThemeFromPath(resolve(process.cwd(), cmd.path));
          themeMod.setThemeInstance(t);
          return null;
        }
        case "stopThemeWatcher": themeMod.stopThemeWatcher(); return null;
        case "getThemeByName": {
          const t = themeMod.getThemeByName(cmd.name);
          return t ? themeSummary(t) : null;
        }
        case "loadThemeFromPath": {
          const t = themeMod.loadThemeFromPath(resolve(process.cwd(), cmd.path), cmd.mode ?? undefined);
          return themeSummary(t);
        }
        case "getResolvedThemeColors": return themeMod.getResolvedThemeColors(cmd.name ?? undefined);
        case "isLightTheme": return themeMod.isLightTheme(cmd.name ?? undefined);
        case "getThemeExportColors": return exportColorsJson(themeMod.getThemeExportColors(cmd.name ?? undefined));
        case "availableThemes": {
          const themes = themeMod.getAvailableThemes();
          const withPaths = themeMod.getAvailableThemesWithPaths().map((t) => ({ name: t.name, path: t.path ?? null }));
          return { themes, withPaths };
        }
        case "currentTheme": {
          const t = themeMod.theme;
          return { initialized: true, name: t.name ?? null, appearance: t.appearance, colorMode: t.getColorMode(), errorFg: t.getFgAnsi("error"), style: t.style("x", { fg: "muted" }) };
        }
        case "currentThemeUninitialized": {
          try { return { initialized: true, name: themeMod.theme.name ?? null }; }
          catch (error) { return { initialized: false, error: error instanceof Error ? error.message : String(error) }; }
        }
        case "getTerminalTheme": return themeMod.getTerminalTheme();
        case "changeCount": return changeCount;
        default: throw new Error(`unknown theme lifecycle command: ${cmd.cmd}`);
      }
    };
    const runControllerCommand = async (cmd) => {
      switch (cmd.cmd) {
        case "create": {
          const settingsManager = settingsMod.SettingsManager.create(process.cwd(), agentDir, { projectTrusted: true });
          fakeUi = makeFakeUi();
          currentController = new controllerMod.InteractiveThemeController(fakeUi.ui, {
            getSettingsManager: () => settingsManager,
            showError: (message) => { fakeUi.state.errors = fakeUi.state.errors ?? []; fakeUi.state.errors.push(message); },
            onChanged: () => { fakeUi.state.changedCount = (fakeUi.state.changedCount ?? 0) + 1; },
            initialThemeSetting: cmd.initialThemeSetting,
          });
          return null;
        }
        case "setQueryMode": fakeUi.state.queryMode = cmd.mode; fakeUi.state.queryColors = terminalColorsFrom(cmd.colors); return null;
        case "resolveQuery": {
          const r = fakeUi.state.pendingResolve;
          fakeUi.state.pendingResolve = null;
          if (r) r(terminalColorsFrom(cmd.colors));
          return null;
        }
        case "rejectQuery": {
          const r = fakeUi.state.pendingReject;
          fakeUi.state.pendingReject = null;
          if (r) r(new Error("query failed"));
          return null;
        }
        case "flush": await new Promise((resolve) => setTimeout(resolve, 0)); return null;
        case "lateReply": if (fakeUi.state.lateReply) fakeUi.state.lateReply(terminalColorsFrom(cmd.colors)); return null;
        case "applyFromSettings": currentController.applyFromSettings(); return null;
        case "waitForTerminalColors": await currentController.waitForTerminalColors(); return null;
        case "setThemeName": {
          const r = currentController.setThemeName(cmd.name, !!cmd.showError);
          return r.error === undefined ? { success: r.success } : { success: r.success, error: r.error };
        }
        case "setThemeSetting": currentController.setThemeSetting(cmd.setting); return null;
        case "setThemeInstance": {
          const t = themeMod.loadThemeFromPath(resolve(process.cwd(), cmd.path));
          const r = currentController.setThemeInstance(t);
          return { success: r.success };
        }
        case "preview": currentController.preview(cmd.name); return null;
        case "disableAutoSync": currentController.disableAutoSync(); return null;
        case "dispose": currentController.dispose(); return null;
        case "rebindTui": currentController.rebindTui(); return null;
        case "emitScheme": for (const l of [...fakeUi.state.listeners]) l(cmd.scheme); return null;
        case "snapshot": {
          const t = themeMod.theme;
          return {
            themeName: t.name ?? null,
            appearance: t.appearance,
            colorMode: t.getColorMode(),
            errorFg: t.getFgAnsi("error"),
            errorColorKind: t.colors.error.kind,
            selection: currentController.getThemeSelection() ?? null,
            terminalTheme: currentController.getTerminalTheme(),
            notifications: [...fakeUi.state.notifications],
            unsubscribeCount: fakeUi.state.unsubscribeCount,
            invalidateCount: fakeUi.state.invalidateCount,
            renderCount: fakeUi.state.renderCount,
            queryCount: fakeUi.state.queryCount,
            changedCount: fakeUi.state.changedCount ?? 0,
            errors: [...(fakeUi.state.errors ?? [])],
          };
        }
        default: throw new Error(`unknown theme controller command: ${cmd.cmd}`);
      }
    };
    const runOp = async (op) => {
      switch (op.op) {
        case "parseColor": return colorJson(colorsMod.parseColor(op.value));
        case "colorInfo": {
          const c = colorsMod.parseColor(op.value);
          const rgb = colorsMod.colorToRgb(c);
          const oklch = colorsMod.colorToOklch(c);
          const okhsl = colorsMod.colorToOkhsl(c);
          return {
            color: colorJson(c), rgb: { r: round(rgb.r), g: round(rgb.g), b: round(rgb.b) },
            hex: colorsMod.colorToHex(c),
            oklch: { l: round(oklch.l), c: round(oklch.c), h: round(oklch.h) },
            okhsl: { h: round(okhsl.h), s: round(okhsl.s), l: round(okhsl.l) },
          };
        }
        case "ansi": {
          const c = colorsMod.parseColor(op.value);
          return { fg: colorsMod.foregroundAnsi(c, op.mode), bg: colorsMod.backgroundAnsi(c, op.mode) };
        }
        case "mix": {
          const a = colorsMod.parseColor(op.first);
          const b = colorsMod.parseColor(op.second);
          const c = colorsMod.mixColors(a, b, op.amount, op.space ?? "oklch");
          return { color: colorJson(c), hex: colorsMod.colorToHex(c) };
        }
        case "style": {
          const fg = op.fg === undefined || op.fg === null ? undefined : colorsMod.parseColor(op.fg);
          const bg = op.bg === undefined || op.bg === null ? undefined : colorsMod.parseColor(op.bg);
          const options = { ...(op.options ?? {}) };
          if (fg !== undefined) options.fg = fg;
          if (bg !== undefined) options.bg = bg;
          return colorsMod.styleText(op.text, options, op.mode);
        }
        case "system": {
          const inp = op.input ?? {};
          const input = {};
          if (inp.foreground !== undefined) input.foreground = hexToRgb(inp.foreground);
          if (inp.background !== undefined) input.background = hexToRgb(inp.background);
          if (inp.palette !== undefined) input.palette = inp.palette.map(hexToRgb);
          if (inp.saturation !== undefined) input.saturation = inp.saturation;
          if (inp.appearanceHint !== undefined) input.appearanceHint = inp.appearanceHint;
          const out = systemMod.generateSystemThemeColors(input);
          const result = { colors: out.colors, dim: out.dim };
          if (out.appearance !== undefined) result.appearance = out.appearance;
          return result;
        }
        case "wcag": {
          const a = hexToRgb(op.a);
          const b = hexToRgb(op.b);
          return { luminance: round(systemMod.relativeLuminance(a), 12), contrast: round(systemMod.wcagContrast(a, b), 12) };
        }
        case "terminalAppearance": {
          const background = hexToRgb(op.background);
          const foreground = op.foreground === undefined ? undefined : hexToRgb(op.foreground);
          return systemMod.terminalAppearance(background, foreground);
        }
        case "detectTheme": {
          const colors = {};
          if (op.colors?.foreground) colors.foreground = hexToRgb(op.colors.foreground);
          if (op.colors?.background) colors.background = hexToRgb(op.colors.background);
          const env = op.env ?? {};
          const out = {};
          out.detectColorFgBg = themeMod.detectColorFgBgTheme(env) ?? null;
          out.detectTerminal = themeMod.detectTerminalTheme(colors, op.reportedScheme ?? undefined, env);
          return out;
        }
        case "autoTheme": {
          const auto = themeMod.parseAutoThemeSetting(op.setting);
          return {
            auto: auto ? { lightTheme: auto.lightTheme, darkTheme: auto.darkTheme } : null,
            resolved: themeMod.resolveThemeSetting(op.setting, op.terminalTheme) ?? null,
          };
        }
        case "schema": return { name: schemaMod.validateThemeJson(op.label, op.json).name ?? null };
        case "parseOsc": {
          const r = terminalColorsMod.parseOscColorResponse(op.data);
          if (!r) return null;
          const out = { target: r.target, rgb: r.rgb ?? null };
          return out;
        }
        case "parseScheme": return terminalColorsMod.parseTerminalColorSchemeReport(op.data) ?? null;
        case "themeLifecycle": {
          const results = [];
          for (const cmd of op.commands ?? []) results.push(await attempt(() => runLifecycleCommand(cmd)));
          return { results };
        }
        case "resourceLoader": {
          const projectTrusted = op.projectTrusted !== false;
          const oldEnv = {};
          const keys = Object.keys(op.env ?? {});
          for (const k of keys) { oldEnv[k] = process.env[k]; process.env[k] = String(op.env[k]); }
          try {
            const settingsManager = settingsMod.SettingsManager.create(process.cwd(), agentDir, { projectTrusted });
            const loader = new resourceLoaderMod.DefaultResourceLoader({
              cwd: process.cwd(), agentDir, settingsManager,
              additionalThemePaths: op.additionalThemePaths ?? [],
              noThemes: !!op.noThemes,
              noExtensions: true, noSkills: true, noPromptTemplates: true, noContextFiles: true,
            });
            await loader.reload();
            const res = loader.getThemes();
            const themes = res.themes.map((t) => ({ name: t.name ?? null, path: t.sourcePath ?? null, colorMode: t.getColorMode(), appearance: t.appearance }));
            const diagnostics = res.diagnostics.map((d) => {
              const o = { type: d.type, message: d.message };
              if (d.path !== undefined) o.path = d.path;
              if (d.collision !== undefined) o.collision = d.collision;
              return o;
            });
            return {
              themes, diagnostics,
              settings: {
                themeSetting: settingsManager.getThemeSetting() ?? null,
                theme: settingsManager.getTheme() ?? null,
                themePaths: settingsManager.getThemePaths(),
              },
            };
          } finally {
            for (const k of keys) { if (oldEnv[k] === undefined) delete process.env[k]; else process.env[k] = oldEnv[k]; }
          }
        }
        case "controller": {
          const results = [];
          for (const cmd of op.commands ?? []) results.push(await attempt(() => runControllerCommand(cmd)));
          return { results };
        }
        case "setValidator": setValidator(op.enabled !== false); return null;
        default: throw new Error(`unknown themes op: ${op.op}`);
      }
    };
    const results = [];
    for (const op of input.ops ?? []) {
      try {
        const value = await runOp(op);
        results.push({ name: op.name ?? "", ok: true, value });
      } catch (error) {
        results.push({ name: op.name ?? "", ok: false, error: error instanceof Error ? error.message : String(error) });
      }
    }
    result = { results };
  } else if (probe === "agent-hooks") {
    const { Agent } = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/agent/dist/index.js")).href);
    const { createAssistantMessageEventStream } = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/utils/event-stream.js")).href);
    const MODEL = {
      id: "mock", name: "mock", api: "probe-scripted", provider: "scripted",
      baseUrl: "https://example.invalid", reasoning: false, input: ["text"],
      cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0 }, contextWindow: 8192, maxTokens: 2048,
    };
    const usage = () => ({ input: 0, output: 0, cacheRead: 0, cacheWrite: 0, totalTokens: 0, cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0 } });
    const textOf = (content) => {
      if (typeof content === "string") return content;
      if (!Array.isArray(content)) return "";
      return content.filter((b) => b && b.type === "text").map((b) => b.text ?? "").join("");
    };
    const simplifiedContent = (content) => {
      if (typeof content === "string") return [{ type: "text", text: content }];
      if (!Array.isArray(content)) return [];
      const out = [];
      for (const b of content) {
        if (!b || typeof b !== "object") continue;
        if (b.type === "text") out.push({ type: "text", text: b.text ?? "" });
        else if (b.type === "toolCall") out.push({ type: "toolCall", id: b.id, name: b.name, arguments: b.arguments ?? {} });
        else if (b.type === "thinking") out.push({ type: "thinking", thinking: b.thinking ?? "" });
      }
      return out;
    };
    const simplifyMessage = (m) => {
      if (!m || typeof m !== "object") return m;
      if (m.role === "user") return { role: "user", text: textOf(m.content), blocks: simplifiedContent(m.content).filter((b) => b.type !== "text") };
      if (m.role === "assistant") return {
        role: "assistant", text: textOf(m.content),
        content: simplifiedContent(m.content),
      };
      if (m.role === "toolResult") return {
        role: "toolResult", toolCallId: m.toolCallId, toolName: m.toolName, isError: m.isError === true,
        text: textOf(m.content),
      };
      return { role: m.role, text: textOf(m.content) };
    };
    const simplifyMessages = (messages) => (messages ?? []).filter((m) => m && m.role !== "system").map(simplifyMessage);
    const userContent = (text) => [{ type: "text", text }];
    const createUser = (text) => ({ role: "user", content: userContent(text), timestamp: 100 });
    const createAssistant = (content, stopReason = "stop", extra = {}) => ({
      role: "assistant", content, api: MODEL.api, provider: MODEL.provider, model: MODEL.id,
      usage: usage(), stopReason, timestamp: 101, ...extra,
    });
    const buildTool = (name, terminate) => {
      const parameters = name === "echo"
        ? { type: "object", properties: { value: { type: "string" } }, required: ["value"], additionalProperties: false }
        : { type: "object", properties: {}, additionalProperties: false };
      return {
        name, label: name, description: `${name} tool`, parameters,
        async execute(_id, args) {
          const text = name === "echo" ? String(args.value) : "done";
          return { content: [{ type: "text", text }], details: name === "echo" ? { value: args.value } : {}, ...(terminate ? { terminate: true } : {}) };
        },
      };
    };
    const buildInitialMessages = (c) => (c.initialMessages ?? []).map((m) => {
      if (m.role === "system") return { role: "system", content: m.text ?? "", timestamp: 1 };
      if (m.role === "user") return createUser(m.text ?? "");
      if (m.role === "toolResult") return {
        role: "toolResult", toolCallId: m.toolCallId, toolName: m.toolName,
        content: [{ type: "text", text: m.text ?? "" }], isError: m.isError === true, timestamp: 102,
      };
      const content = [];
      if (m.text) content.push({ type: "text", text: m.text });
      for (const tc of m.toolCalls ?? []) content.push({ type: "toolCall", id: tc.id, name: tc.name, arguments: tc.arguments ?? {} });
      return createAssistant(content, m.stopReason ?? "stop", m.errorMessage ? { errorMessage: m.errorMessage } : {});
    });
    const responseMessage = (spec, model) => {
      const kind = spec.kind ?? "message";
      const content = [];
      if (spec.text !== undefined) content.push({ type: "text", text: spec.text });
      for (const tc of spec.toolCalls ?? []) content.push({ type: "toolCall", id: tc.id, name: tc.name, arguments: tc.arguments ?? {} });
      const stopReason = spec.stopReason ?? (kind === "error" ? "error" : kind === "aborted" ? "aborted" : (spec.toolCalls?.length ? "toolUse" : "stop"));
      const msg = createAssistant(content, stopReason, { model: model.id });
      if (kind === "error" || kind === "aborted") msg.errorMessage = spec.errorMessage ?? (kind === "aborted" ? "aborted" : "error");
      return msg;
    };
    const runCase = async (c) => {
      const timeline = [];
      const hookLogs = [];
      const requests = [];
      const delivered = [];
      let callIndex = 0;
      let responseHoldStream = null;
      let signalRef = null;
      const streamFn = (model, context, options) => {
        signalRef = options?.signal;
        requests.push({
          model: { id: model.id, name: model.name },
          reasoning: options?.reasoning ?? null,
          messages: simplifyMessages(context.messages),
        });
        const spec = (c.responses ?? [])[callIndex++];
        const stream = createAssistantMessageEventStream();
        if (!spec) {
          const msg = createAssistant([], "error", { errorMessage: "no scripted response" });
          queueMicrotask(() => stream.push({ type: "error", reason: "error", error: msg }));
          return stream;
        }
        if (spec.kind === "hold") {
          const partial = createAssistant([], "pending");
          stream.push({ type: "start", partial });
          const check = () => {
            if (options?.signal?.aborted) {
              const aborted = createAssistant([], "aborted", { errorMessage: "Aborted" });
              stream.push({ type: "error", reason: "aborted", error: aborted });
              return;
            }
            setTimeout(check, 5);
          };
          setTimeout(check, 5);
          responseHoldStream = stream;
          return stream;
        }
        queueMicrotask(() => {
          const msg = responseMessage(spec, model);
          if (spec.kind === "error") stream.push({ type: "error", reason: spec.reason ?? "error", error: msg });
          else if (spec.kind === "aborted") stream.push({ type: "error", reason: spec.reason ?? "aborted", error: msg });
          else stream.push({ type: "done", reason: msg.stopReason, message: msg });
        });
        return stream;
      };
      let decisionIndex = 0;
      const finishDecisions = c.hooks?.finishTurn?.decisions ?? null;
      const finishTurn = c.hooks?.finishTurn ? async (turn, signal) => {
        timeline.push("finishTurn");
        hookLogs.push({
          hook: "finishTurn",
          stopReason: turn.message.stopReason,
          toolResultIds: turn.toolResults.map((r) => r.toolCallId),
          context: simplifyMessages(turn.context.messages),
          newMessages: simplifyMessages(turn.newMessages),
          hasSignal: signal instanceof AbortSignal,
        });
        const decision = finishDecisions ? finishDecisions[Math.min(decisionIndex, finishDecisions.length - 1)] : null;
        decisionIndex++;
        if (decision === "end") return { action: "end" };
        if (decision === "continue") return { action: "continue" };
        return undefined;
      } : undefined;
      const prOption = c.hooks?.prepareRequest;
      let prepareRequestCount = 0;
      const prepareRequest = prOption ? async (request, signal) => {
        timeline.push("prepareRequest");
        prepareRequestCount++;
        hookLogs.push({
          hook: "prepareRequest",
          model: request.model.id,
          thinkingLevel: request.thinkingLevel,
          messages: simplifyMessages(request.context.messages),
          hasSignal: signal instanceof AbortSignal,
        });
        if (prOption === "replace") {
          return {
            context: { ...request.context, messages: [createUser("canonical projection")] },
            model: { ...request.model, id: "replacement", name: "replacement" },
            thinkingLevel: "high",
          };
        }
        if (prOption === "queueLateSteeringOnce" && prepareRequestCount === 1) {
          agentRef.steer(createUser("late steering"));
        }
        return undefined;
      } : undefined;
      const pnOption = c.hooks?.prepareNextTurn;
      let prepareNextTurnCount = 0;
      const buildNextTurnHandler = () => {
        if (!pnOption) return {};
        if (pnOption.kind === "signal") {
          return {
            prepareNextTurn: async (signal) => {
              timeline.push("prepareNextTurnSignal");
              hookLogs.push({ hook: "prepareNextTurnSignal", hasSignal: signal instanceof AbortSignal });
              return undefined;
            },
          };
        }
        return {
          prepareNextTurnWithContext: async (turn, signal) => {
            timeline.push("prepareNextTurn");
            prepareNextTurnCount++;
            hookLogs.push({
              hook: "prepareNextTurn",
              context: simplifyMessages(turn.context.messages),
              toolResultIds: turn.toolResults.map((r) => r.toolCallId),
              hasSignal: signal instanceof AbortSignal,
            });
            const action = (pnOption.actions ?? [])[Math.min(prepareNextTurnCount - 1, (pnOption.actions ?? []).length - 1)];
            if (!action) return undefined;
            if (action.action === "replace") {
              const messages = (action.messages ?? []).map((m) => m.role === "user" ? createUser(m.text ?? "") : { role: m.role, content: m.text ?? "", timestamp: 1 });
              return {
                context: { ...turn.context, messages: [...turn.context.messages] },
                messages,
                ...(action.model ? { model: { ...MODEL, ...action.model } } : {}),
                ...(action.thinkingLevel ? { thinkingLevel: action.thinkingLevel } : {}),
              };
            }
            if (action.action === "queueSteering") {
              agentRef.steer(createUser(action.text ?? "steering"));
            }
            return undefined;
          },
        };
      };
      const tools = (c.tools ?? []).map((name) => buildTool(name, c.toolTerminate === true));
      const initialMessages = buildInitialMessages(c);
      let agentRef;
      const agent = new Agent({
        initialState: { model: MODEL, thinkingLevel: "off", tools, messages: initialMessages, systemPrompt: c.systemPrompt },
        streamFn,
        getApiKey: () => "test-key",
        steeringMode: c.steeringMode ?? "one-at-a-time",
        followUpMode: c.followUpMode ?? "one-at-a-time",
        ...(finishTurn ? { finishTurn } : {}),
        ...(prepareRequest ? { prepareRequest } : {}),
        ...buildNextTurnHandler(),
      });
      agentRef = agent;
      let queuedDuringAssistant = false;
      const subscribeEvent = (event) => {
        if (event.type === "message_start" || event.type === "message_end") {
          const role = event.message?.role;
          if (role === "system") return;
          timeline.push(`${event.type}:${role}`);
          if (event.type === "message_end") delivered.push(simplifyMessage(event.message));
        } else if (event.type === "tool_execution_start") {
          timeline.push(`tool_start:${event.toolName}`);
        } else if (event.type === "tool_execution_end") {
          timeline.push(`tool_end:${event.toolName}:${event.isError === true}`);
        } else if (event.type === "agent_start" || event.type === "agent_start" || event.type === "turn_start" || event.type === "turn_end" || event.type === "agent_end") {
          timeline.push(event.type);
        }
      };
      agent.subscribe((event) => {
        if (!queuedDuringAssistant && event.type === "message_end" && event.message?.role === "assistant" && c.queueDuringAssistant) {
          queuedDuringAssistant = true;
          for (const text of c.queueDuringAssistant.steering ?? []) agent.steer(createUser(text));
          for (const text of c.queueDuringAssistant.followUp ?? []) agent.followUp(createUser(text));
        }
        subscribeEvent(event);
      });
      for (const text of c.preQueue?.steering ?? []) agent.steer(createUser(text));
      for (const text of c.preQueue?.followUp ?? []) agent.followUp(createUser(text));
      let error = null;
      let wasStreaming = null;
      let afterStreaming = null;
      let continueError = null;
      const action = c.action ?? "prompt";
      if (action === "prompt") {
        try { await agent.prompt(c.prompt ?? "run"); }
        catch (e) { error = e instanceof Error ? e.message : String(e); }
      } else if (action === "continue") {
        try { await agent.continue(); }
        catch (e) { error = e instanceof Error ? e.message : String(e); }
      } else if (action === "continueWhileStreaming") {
        const firstPrompt = agent.prompt(c.prompt ?? "First message");
        await new Promise((resolve) => setTimeout(resolve, 20));
        wasStreaming = agent.state.isStreaming;
        try { await agent.continue(); }
        catch (e) { continueError = e instanceof Error ? e.message : String(e); }
        agent.abort();
        await firstPrompt.catch(() => undefined);
        await agent.waitForIdle();
        afterStreaming = agent.state.isStreaming;
      }
      const queueTexts = (queue) => (queue?.messages ?? []).map((m) => textOf(m.content));
      return {
        timeline,
        hookLogs,
        requests,
        delivered,
        error,
        continueError,
        wasStreaming,
        afterStreaming,
        queues: { steering: queueTexts(agent.steeringQueue), followUp: queueTexts(agent.followUpQueue) },
      };
    };
    const results = {};
    for (const c of input.cases ?? []) results[c.name] = await runCase(c);
    result = results;
  } else if (probe === "compaction-hooks") {
    const { mkdtempSync, mkdirSync, writeFileSync, rmSync } = await import("node:fs");
    const { tmpdir } = await import("node:os");
    const ai = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/compat.js")).href);
    const authStorageMod = await load("core/auth-storage.js");
    const modelRuntimeMod = await load("core/model-runtime.js");
    const sessionManagerMod = await load("core/session-manager.js");
    const settingsManagerMod = await load("core/settings-manager.js");
    const sdkMod = await load("core/sdk.js");
    const agentDirEnv = process.env.PI_CODING_AGENT_DIR;
    const cwd = process.cwd();
    const contentText = (content) => {
      if (typeof content === "string") return content;
      if (!Array.isArray(content)) return "";
      return content.filter((b) => b && b.type === "text").map((b) => b.text ?? "").join("\n");
    };
    const briefMessage = (message) => ({
      role: message?.role ?? null,
      text: contentText(message?.content),
    });
    const entryIndex = (sm, id) => {
      if (id === null || id === undefined) return -1;
      return sm.getEntries().findIndex((e) => e.id === id);
    };
    const sortedSetArray = (value) => value instanceof Set ? [...value].sort() : Array.isArray(value) ? [...value].sort() : [];
    const snapshotBeforeCompact = (event, sm) => {
      const prep = event.preparation;
      const firstKeptIndex = event.branchEntries.findIndex((e) => e.id === prep.firstKeptEntryId);
      return {
        hook: "session_before_compact",
        reason: event.reason,
        willRetry: event.willRetry === true,
        customInstructions: event.customInstructions ?? null,
        hasSignal: event.signal instanceof AbortSignal,
        preparation: {
          firstKeptEntryIndex: firstKeptIndex,
          tokensBefore: prep.tokensBefore,
          isSplitTurn: prep.isSplitTurn === true,
          messagesToSummarize: prep.messagesToSummarize.map(briefMessage),
          turnPrefixMessages: prep.turnPrefixMessages.map(briefMessage),
          previousSummary: prep.previousSummary ?? null,
          fileOps: {
            read: sortedSetArray(prep.fileOps?.read),
            written: sortedSetArray(prep.fileOps?.written),
            edited: sortedSetArray(prep.fileOps?.edited),
          },
          settings: {
            enabled: prep.settings?.enabled === true,
            reserveTokens: prep.settings?.reserveTokens ?? 0,
            keepRecentTokens: prep.settings?.keepRecentTokens ?? 0,
          },
        },
        branchEntries: event.branchEntries.map((entry) =>
          `${entry.type}${entry.message?.role ? `:${entry.message.role}` : ""}`),
      };
    };
    const snapshotCompact = (event, sm) => ({
      hook: "session_compact",
      reason: event.reason,
      willRetry: event.willRetry === true,
      fromExtension: event.fromExtension === true,
      compactionEntry: {
        summary: event.compactionEntry?.summary ?? null,
        tokensBefore: event.compactionEntry?.tokensBefore ?? 0,
        firstKeptEntryIndex: entryIndex(sm, event.compactionEntry?.firstKeptEntryId),
        fromHook: event.compactionEntry?.fromHook ?? null,
        details: event.compactionEntry?.details ?? null,
        usage: event.compactionEntry?.usage ?? null,
      },
    });
    const snapshotCompactFailed = (event) => ({
      hook: "session_compact_failed",
      reason: event.reason,
      errorMessage: event.errorMessage ?? null,
      aborted: event.aborted === true,
      willRetry: event.willRetry === true,
      fromExtension: event.fromExtension === true,
    });
    const entryBrief = (entry) => ({
      type: entry.type,
      ...(entry.message ? { role: entry.message.role ?? null, text: contentText(entry.message.content) } : {}),
      ...(entry.summary !== undefined ? { summary: entry.summary } : {}),
    });
    const snapshotBeforeTree = (event, sm) => {
      const prep = event.preparation;
      return {
        hook: "session_before_tree",
        hasSignal: event.signal instanceof AbortSignal,
        preparation: {
          targetIndex: entryIndex(sm, prep.targetId),
          oldLeafIndex: entryIndex(sm, prep.oldLeafId),
          commonAncestorIndex: entryIndex(sm, prep.commonAncestorId),
          entriesToSummarize: prep.entriesToSummarize.map(entryBrief),
          userWantsSummary: prep.userWantsSummary === true,
          customInstructions: prep.customInstructions ?? null,
          replaceInstructions: prep.replaceInstructions === undefined ? null : prep.replaceInstructions,
          label: prep.label ?? null,
        },
      };
    };
    const snapshotTree = (event, sm) => {
      const summary = event.summaryEntry;
      return {
        hook: "session_tree",
        newLeafIndex: entryIndex(sm, event.newLeafId),
        oldLeafIndex: entryIndex(sm, event.oldLeafId),
        summaryEntry: summary ? {
          type: summary.type,
          summary: summary.summary,
          fromHook: summary.fromHook ?? null,
          details: summary.details ?? null,
          usage: summary.usage ?? null,
          parentIndex: entryIndex(sm, summary.parentId),
          fromIdIndex: entryIndex(sm, summary.fromId),
        } : null,
        fromExtension: event.fromExtension === undefined ? null : event.fromExtension,
      };
    };
    const snapshotEvents = (events) => events.flatMap((event) => {
      if (event.type === "compaction_start") return [{ type: "compaction_start", reason: event.reason }];
      if (event.type === "compaction_end") {
        const out = {
          type: "compaction_end",
          reason: event.reason,
          aborted: event.aborted === true,
          willRetry: event.willRetry === true,
        };
        if (event.errorMessage !== undefined) out.errorMessage = event.errorMessage;
        if (event.result) {
          out.result = {
            summary: event.result.summary,
            tokensBefore: event.result.tokensBefore ?? 0,
            estimatedTokensAfter: event.result.estimatedTokensAfter ?? null,
            usage: event.result.usage ?? null,
            details: event.result.details ?? null,
          };
        }
        return [out];
      }
      return [];
    });
    const snapshotEntries = (sm) => sm.getEntries().map((entry) => {
      const out = { type: entry.type };
      if (entry.message) {
        out.role = entry.message.role ?? null;
        out.text = contentText(entry.message.content);
      }
      if (entry.type === "compaction") {
        out.summary = entry.summary ?? null;
        out.tokensBefore = entry.tokensBefore ?? 0;
        out.firstKeptEntryIndex = entryIndex(sm, entry.firstKeptEntryId);
        out.fromHook = entry.fromHook ?? null;
        out.details = entry.details ?? null;
        out.usage = entry.usage ?? null;
      } else if (entry.type === "branch_summary") {
        out.summary = entry.summary ?? null;
        out.fromHook = entry.fromHook ?? null;
        out.details = entry.details ?? null;
        out.usage = entry.usage ?? null;
        out.parentIndex = entryIndex(sm, entry.parentId);
        out.fromIdIndex = entryIndex(sm, entry.fromId);
      } else if (entry.type === "label") {
        out.targetIndex = entryIndex(sm, entry.targetId);
        out.label = entry.label ?? null;
      }
      return out;
    });
    const results = [];
    let caseIndex = 0;
    for (const c of input.cases ?? []) {
      const caseRoot = mkdtempSync(resolve(agentDirEnv, "cp-"));
      const caseAgentDir = resolve(caseRoot, "agent");
      mkdirSync(caseAgentDir, { recursive: true });
      const faux = ai.registerFauxProvider({
        models: [{
          id: "faux-1", name: "Faux 1", reasoning: false, input: ["text"],
          cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0 }, contextWindow: 10000, maxTokens: 1000,
        }],
      });
      writeFileSync(resolve(caseAgentDir, "models.json"), JSON.stringify({
        providers: {
          faux: {
            baseUrl: "http://x", api: faux.api, apiKey: "sk-test",
            models: [{
              id: "faux-1", name: "Faux 1", reasoning: false, input: ["text"], contextWindow: 10000, maxTokens: 1000,
              cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0 },
            }],
          },
        },
      }));
      const summaryRequests = [];
      const responseSpecs = c.responses ?? [];
      let responseIndex = 0;
      faux.setResponses(responseSpecs.map((spec) => (context) => {
        const lastUser = [...(context.messages ?? [])].reverse().find((m) => m.role === "user");
        summaryRequests.push(lastUser ? contentText(lastUser.content) : "");
        const picked = spec ?? { text: "default summary" };
        if (picked.kind === "error") {
          return ai.fauxAssistantMessage("", { stopReason: "error", errorMessage: picked.errorMessage ?? "error" });
        }
        return ai.fauxAssistantMessage(picked.text ?? "default summary");
      }));
      const credentials = authStorageMod.AuthStorage.inMemory();
      const modelRuntime = await modelRuntimeMod.ModelRuntime.create({
        credentials, modelsPath: resolve(caseAgentDir, "models.json"), allowModelNetwork: false,
      });
      const model = modelRuntime.getModel("faux", "faux-1");
      const sm = sessionManagerMod.SessionManager.inMemory(cwd);
      for (const init of c.initial ?? []) {
        if (init.role === "assistant") {
          sm.appendMessage({
            role: "assistant", content: [{ type: "text", text: init.text ?? "" }],
            api: model.api, provider: model.provider, model: model.id,
            usage: init.usage ?? { input: 10, output: 5, cacheRead: 0, cacheWrite: 0, totalTokens: 15,
              cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0 } },
            stopReason: "stop", timestamp: init.timestamp ?? 1001,
          });
        } else {
          sm.appendMessage({ role: "user", content: init.text ?? "", timestamp: init.timestamp ?? 1000 });
        }
      }
      const settingsManager = settingsManagerMod.SettingsManager.inMemory(c.settings ?? {});
      const hookLogs = [];
      const events = [];
      const hooks = c.hooks ?? {};
      let sessionRef;
      const extensionFactory = (pi) => {
        if (hooks.beforeCompact !== undefined) {
          pi.on("session_before_compact", async (event) => {
            hookLogs.push(snapshotBeforeCompact(event, sm));
            const action = hooks.beforeCompact;
            if (action === "throw") throw new Error("before compact boom");
            if (action === "cancel") return { cancel: true };
            if (action === "abort") {
              sessionRef.abortCompaction();
              return undefined;
            }
            if (action === "custom" || action === "abortThenCustom") {
              if (action === "abortThenCustom") sessionRef.abortCompaction();
              const compaction = {
                summary: hooks.customSummary ?? "custom summary",
                firstKeptEntryId: event.preparation.firstKeptEntryId,
                tokensBefore: hooks.customTokensBefore ?? event.preparation.tokensBefore,
              };
              if (Object.hasOwn(hooks, "customDetails")) compaction.details = hooks.customDetails;
              if (Object.hasOwn(hooks, "customUsage")) compaction.usage = hooks.customUsage;
              return { compaction };
            }
            return undefined;
          });
        }
        if (hooks.abortInsideCustom !== undefined) {
          pi.on("session_before_compact", () => {
            sessionRef.abortCompaction();
            return undefined;
          });
        }
        if (hooks.compact !== undefined) {
          pi.on("session_compact", (event) => {
            hookLogs.push(snapshotCompact(event, sm));
            if (hooks.compact === "throw") throw new Error("compact boom");
          });
        }
        if (hooks.compactFailed !== undefined) {
          pi.on("session_compact_failed", (event) => {
            hookLogs.push(snapshotCompactFailed(event));
            if (hooks.compactFailed === "throw") throw new Error("compact failed boom");
          });
        }
        if (hooks.beforeTree !== undefined) {
          pi.on("session_before_tree", async (event) => {
            hookLogs.push(snapshotBeforeTree(event, sm));
            const action = hooks.beforeTree;
            if (action === "throw") throw new Error("before tree boom");
            if (action === "cancel") return { cancel: true };
            if (action === "abort") {
              sessionRef.abortBranchSummary();
              return undefined;
            }
            if (action === "summary") {
              const summary = { summary: hooks.treeSummary ?? "extension branch summary" };
              if (Object.hasOwn(hooks, "treeDetails")) summary.details = hooks.treeDetails;
              if (Object.hasOwn(hooks, "treeUsage")) summary.usage = hooks.treeUsage;
              return { summary };
            }
            if (action === "overrides") {
              const out = {};
              if (Object.hasOwn(hooks, "treeCustomInstructions")) out.customInstructions = hooks.treeCustomInstructions;
              if (Object.hasOwn(hooks, "treeReplaceInstructions")) out.replaceInstructions = hooks.treeReplaceInstructions;
              if (Object.hasOwn(hooks, "treeLabel")) out.label = hooks.treeLabel;
              return out;
            }
            return undefined;
          });
        }
        if (hooks.tree !== undefined) {
          pi.on("session_tree", (event) => {
            hookLogs.push(snapshotTree(event, sm));
            if (hooks.tree === "throw") throw new Error("tree boom");
          });
        }
      };
      const services = await sdkMod.createAgentSessionServices({
        cwd,
        agentDir: caseAgentDir,
        modelRuntime,
        settingsManager,
        resourceLoaderOptions: { extensionFactories: [extensionFactory] },
      });
      const { session } = await sdkMod.createAgentSessionFromServices({
        services,
        sessionManager: sm,
        model,
        thinkingLevel: "off",
        noTools: true,
      });
      sessionRef = session;
      session.subscribe((event) => events.push(event));
      const action = c.action ?? "compact";
      const actionArgs = c.actionArgs ?? {};
      let error = null;
      let actionResult = null;
      try {
        if (action === "compact") {
          const result = await session.compact(actionArgs.customInstructions);
          actionResult = {
            summary: result.summary,
            firstKeptEntryIndex: entryIndex(sm, result.firstKeptEntryId),
            tokensBefore: result.tokensBefore,
            estimatedTokensAfter: result.estimatedTokensAfter ?? null,
            usage: result.usage ?? null,
            details: result.details ?? null,
          };
        } else if (action === "autoCompact") {
          const returned = await session._runAutoCompaction(
            actionArgs.reason ?? "threshold", actionArgs.willRetry === true);
          actionResult = { returned: returned === true };
        } else if (action === "navigate") {
          const entries = sm.getEntries();
          const targetIndex = actionArgs.targetEntryIndex ?? 0;
          const targetId = entries[targetIndex]?.id;
          const navigation = await session.navigateTree(targetId, {
            summarize: actionArgs.summarize === true,
            ...(actionArgs.customInstructions !== undefined ? { customInstructions: actionArgs.customInstructions } : {}),
            ...(actionArgs.replaceInstructions === true ? { replaceInstructions: true } : {}),
            ...(actionArgs.label !== undefined ? { label: actionArgs.label } : {}),
          });
          const summaryEntry = navigation.summaryEntry;
          actionResult = {
            editorText: navigation.editorText ?? null,
            cancelled: navigation.cancelled === true,
            aborted: navigation.aborted === true,
            summaryEntry: summaryEntry ? {
              type: summaryEntry.type,
              summary: summaryEntry.summary,
              fromHook: summaryEntry.fromHook ?? null,
              details: summaryEntry.details ?? null,
              usage: summaryEntry.usage ?? null,
              parentIndex: entryIndex(sm, summaryEntry.parentId),
              fromIdIndex: entryIndex(sm, summaryEntry.fromId),
            } : null,
          };
        } else {
          throw new Error(`unknown action: ${action}`);
        }
      } catch (err) {
        error = err instanceof Error ? err.message : String(err);
      }
      const stats = session.getSessionStats();
      results.push({
        name: c.name ?? "",
        output: {
          hookLogs,
          events: snapshotEvents(events),
          result: actionResult,
          error,
          summaryRequests,
          entries: snapshotEntries(sm),
          stats: { tokens: stats.tokens, cost: stats.cost },
        },
      });
      try { session.dispose(); } catch {}
      try { faux.unregister(); } catch {}
      rmSync(caseRoot, { recursive: true, force: true });
      caseIndex += 1;
    }
    result = { cases: results };
  } else if (probe === "schema") {
    const schemaDist = resolve(root, ".oracle/pi/packages/schema/dist");
    const schemaMod = await import(pathToFileURL(resolve(schemaDist, "index.js")).href);
    const formatsMod = await import(pathToFileURL(resolve(schemaDist, "formats/index.js")).href);
    const { formats } = formatsMod;
    const MARKER = "__piSchemaSpecial";
    const decodeValue = (value) => {
      if (Array.isArray(value)) return value.map(decodeValue);
      if (value !== null && typeof value === "object") {
        const tag = value[MARKER];
        if (typeof tag === "string") {
          if (tag === "undefined") return undefined;
          if (tag === "bigint") return BigInt(value.value);
          if (tag === "bytes") return Uint8Array.from(Buffer.from(value.base64, "base64"));
          if (tag === "number") {
            if (value.value === "NaN") return Number.NaN;
            if (value.value === "Infinity") return Number.POSITIVE_INFINITY;
            if (value.value === "-Infinity") return Number.NEGATIVE_INFINITY;
            if (value.value === "-0") return -0;
            return Number(value.value);
          }
        }
        const out = {};
        for (const [k, v] of Object.entries(value)) Object.defineProperty(out, k, { value: decodeValue(v), enumerable: true, writable: true, configurable: true });
        return out;
      }
      return value;
    };
    const encodeValue = (value) => {
      if (value === undefined) return { [MARKER]: "undefined" };
      if (typeof value === "bigint") return { [MARKER]: "bigint", value: value.toString() };
      if (value instanceof Uint8Array) return { [MARKER]: "bytes", base64: Buffer.from(value).toString("base64") };
      if (typeof value === "number") {
        if (Number.isNaN(value)) return { [MARKER]: "number", value: "NaN" };
        if (value === Number.POSITIVE_INFINITY) return { [MARKER]: "number", value: "Infinity" };
        if (value === Number.NEGATIVE_INFINITY) return { [MARKER]: "number", value: "-Infinity" };
        if (Object.is(value, -0)) return { [MARKER]: "number", value: "-0" };
        return value;
      }
      if (Array.isArray(value)) return value.map(encodeValue);
      if (value !== null && typeof value === "object") {
        const out = {};
        for (const k of Object.keys(value)) Object.defineProperty(out, k, { value: encodeValue(value[k]), enumerable: true, writable: true, configurable: true });
        return out;
      }
      return value;
    };
    const encodeErrors = (errors) => errors.map((e) => ({ path: e.path, keyword: e.keyword, message: e.message }));
    const getPath = (root, path) => {
      let current = root;
      for (const key of path) {
        if (current === null || current === undefined) return undefined;
        current = current[key];
      }
      return current;
    };
    const encodeParseResult = (result) => result.ok
      ? { ok: true, value: encodeValue(result.value) }
      : { ok: false, errors: encodeErrors(result.errors) };
    const readFormats = (options) => {
      if (!options || !Object.hasOwn(options, "formats") || options.formats === undefined) return undefined;
      if (options.formats === true) return formats;
      if (Array.isArray(options.formats)) {
        const selected = {};
        for (const name of options.formats) if (Object.hasOwn(formats, name)) selected[name] = formats[name];
        return selected;
      }
      return undefined;
    };
    const readOptions = (raw, sharedSchemas) => {
      const options = {};
      const draft = raw?.draft ?? "2020-12";
      const unresolvedRefs = raw?.unresolvedRefs ?? "throw";
      options.draft = draft;
      options.unresolvedRefs = unresolvedRefs;
      const selectedFormats = readFormats(raw);
      if (selectedFormats !== undefined) options.formats = selectedFormats;
      if (raw?.coerce === true) options.coerce = true;
      if (raw?.schemas === "$shared" && sharedSchemas) {
        options.schemas = sharedSchemas;
      } else if (raw?.schemas && typeof raw.schemas === "object" && !Array.isArray(raw.schemas)) {
        const schemas = {};
        for (const [k, v] of Object.entries(raw.schemas)) Object.defineProperty(schemas, k, { value: decodeValue(v), enumerable: true, writable: true, configurable: true });
        options.schemas = schemas;
      }
      return options;
    };
    const sharedSchemas = {};
    if (input.sharedSchemas && typeof input.sharedSchemas === "object") {
      for (const [k, v] of Object.entries(input.sharedSchemas)) Object.defineProperty(sharedSchemas, k, { value: decodeValue(v), enumerable: true, writable: true, configurable: true });
    }
    const buildBuilderSuite = () => {
      const B = schemaMod;
      const results = [];
      const add = (name, output) => results.push({ name, output: encodeValue(output) });
      add("str", B.str({ description: "File path", minLength: 1 }));
      add("num", B.num({ minimum: 0, maximum: 10, exclusiveMinimum: -1, exclusiveMaximum: 11, multipleOf: 2 }));
      add("int", B.int({ minimum: 1 }));
      add("bigint", B.bigint({ minimum: 0n }));
      add("bool", B.bool({ title: "b" }));
      add("nul", B.nul());
      add("unknown", B.unknown({ description: "u" }));
      add("lit-number", B.lit(3));
      add("lit-string", B.lit("text"));
      add("oneOf", B.oneOf(["read", "write"]));
      add("union", B.union([B.str(), B.num()], { description: "u" }));
      add("nullable", B.nullable(B.str()));
      add("arr", B.arr(B.str(), { minItems: 1, maxItems: 2, uniqueItems: true }));
      add("tuple", B.tuple([B.str(), B.num()]));
      add("map", B.map(B.num()));
      add("unsafe-empty", B.unsafe());
      add("unsafe-given", B.unsafe({ type: "string", enum: ["a", "b"] }));
      add("bytes", B.bytes({ maxLength: 8 }));
      add("str-annotations", B.str({ title: "T", description: "D", examples: ["a"], deprecated: true, default: "x" }));
      add("bigint-bounds", B.bigint({ minimum: 0n, maximum: 10n, exclusiveMinimum: -1n, exclusiveMaximum: 11n, multipleOf: 5n }));
      add("lit-bool", B.lit(true));
      add("lit-null", B.lit(null));
      add("nullable-options", B.nullable(B.str(), { description: "nullable" }));
      add("obj", B.obj({
        path: B.str({ description: "File path", minLength: 1 }),
        offset: B.opt(B.int({ minimum: 1 })),
        mode: B.oneOf(["read", "write"]),
      }));
      add("obj-open", B.obj({ a: B.str() }, { open: true }));
      add("recursive", B.recursive("Tree", (self) => B.obj({ name: B.str(), children: B.arr(self) })));
      return results;
    };
    const results = [];
    for (const c of input.cases ?? []) {
      const name = c.name ?? "";
      const op = c.op ?? "compile";
      if (op === "builders") {
        results.push({ name, builders: buildBuilderSuite() });
        continue;
      }
      if (op === "equal") {
        const outcomes = [];
        for (const pair of c.pairs ?? []) {
          if (Array.isArray(pair) && pair.length >= 2) outcomes.push(schemaMod.equal(decodeValue(pair[0]), decodeValue(pair[1])));
        }
        results.push({ name, results: outcomes });
        continue;
      }
      const schema = Object.hasOwn(c, "schema") ? decodeValue(c.schema) : undefined;
      const options = readOptions(c.options, sharedSchemas);
      const checkOnly = c.checkOnly === true;
      let validator = null;
      let compileError = null;
      try {
        validator = schemaMod.compile(schema, options);
      } catch (err) {
        compileError = err instanceof Error ? err.message : String(err);
      }
      if (checkOnly) {
        const checks = [];
        if (validator !== null) {
          for (const raw of c.values ?? []) {
            const value = decodeValue(raw);
            const check = validator.check(value);
            const errors = validator.errors(value);
            checks.push({ check, errorsEmpty: errors.length === 0 });
          }
        }
        results.push({ name, compileError, checks });
        continue;
      }
      const values = [];
      if (validator !== null) {
        for (const raw of c.values ?? []) {
          const value = decodeValue(raw);
          const output = {
            check: validator.check(value),
            errors: encodeErrors(validator.errors(value)),
            validate: encodeParseResult(validator.validate(value)),
          };
          if (options.coerce === true) {
            const coerced = validator.coerce(value);
            output.coerce = encodeValue(coerced);
            output.coerceSame = coerced === value;
            output.coerceSamePaths = (c.identityPaths ?? []).map((path) => {
              if (!Array.isArray(path)) return false;
              return getPath(value, path) === getPath(coerced, path);
            });
            output.originalAfter = encodeValue(value);
            output.parse = encodeParseResult(validator.parse(value));
          }
          values.push(output);
        }
      }
      results.push({ name, compileError, values });
    }
    result = { cases: results };
  } else if (probe === "rpc-extension-ui") {
    const { spawn } = await import("node:child_process");
    const childPath = resolve(root, "conformance/rpc_extension_ui_child.mjs");
    const rpcModeUrl = pathToFileURL(resolve(root, ".oracle/pi/packages/coding-agent/dist/modes/rpc/rpc-mode.js")).href;
    const emitsRequest = (step) => {
      if (step.method === "select" || step.method === "confirm" || step.method === "input" || step.method === "editor")
        return !step.abortBefore;
      if (step.method === "setWidget") return !step.factory;
      if (step.method === "pasteToEditor") return true;
      return ["notify", "setStatus", "setTitle", "setEditorText"].includes(step.method);
    };
    const runCase = (c) => new Promise((resolveCase, rejectCase) => {
      const child = spawn(process.execPath, [childPath], {
        env: { ...process.env, RPC_MODE_URL: rpcModeUrl },
        stdio: ["pipe", "pipe", "pipe"],
      });
      let stdoutBuffer = "";
      let stderrBuffer = "";
      let stderr = "";
      const requests = [];
      const steps = c.steps ?? [];
      let requestCount = 0;
      let stepPointer = 0;
      let settled = false;
      const timer = setTimeout(() => {
        if (settled) return;
        settled = true;
        child.kill();
        rejectCase(new Error(`rpc extension UI case timed out: ${c.name}`));
      }, 10000);
      const finish = (value, error) => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        child.kill();
        if (error) rejectCase(error);
        else resolveCase(value);
      };
      child.stderr.on("data", (chunk) => {
        stderrBuffer += chunk.toString("utf8");
        let newlineIndex;
        while ((newlineIndex = stderrBuffer.indexOf("\n")) !== -1) {
          const line = stderrBuffer.slice(0, newlineIndex);
          stderrBuffer = stderrBuffer.slice(newlineIndex + 1);
          if (!line) continue;
          try {
            const parsed = JSON.parse(line);
            if (parsed && parsed.type === "probe_result") {
              finish({ requests, log: parsed.log });
              return;
            }
          } catch {}
          stderr += line + "\n";
        }
      });
      child.on("error", (error) => finish(null, error));
      child.on("exit", (code) => {
        if (!settled) finish(null, new Error(`child exited ${code}: ${stderr}`));
      });
      const matchStep = (method) => {
        while (stepPointer < steps.length) {
          const candidate = steps[stepPointer++];
          if (candidate.method === method && emitsRequest(candidate)) return candidate;
        }
        return null;
      };
      child.stdout.on("data", (chunk) => {
        stdoutBuffer += chunk.toString("utf8");
        let newline;
        while ((newline = stdoutBuffer.indexOf("\n")) !== -1) {
          const line = stdoutBuffer.slice(0, newline);
          stdoutBuffer = stdoutBuffer.slice(newline + 1);
          if (!line) continue;
          let parsed;
          try { parsed = JSON.parse(line); } catch { continue; }
          if (parsed.type === "extension_ui_request") {
            const normalizedId = `req-${++requestCount}`;
            const requestCopy = { ...parsed, id: normalizedId };
            requests.push(requestCopy);
            const step = matchStep(parsed.method);
            if (step && step.response !== undefined) {
              child.stdin.write(JSON.stringify({
                type: "extension_ui_response",
                id: parsed.id,
                ...step.response,
              }) + "\n");
            }
          }
        }
      });
      child.stdin.write(JSON.stringify({
        id: "case",
        type: "prompt",
        message: JSON.stringify({ steps }),
      }) + "\n");
    });
    const cases = [];
    for (const c of input.cases ?? []) {
      const outcome = await runCase(c);
      cases.push({ name: c.name ?? "", requests: outcome.requests, log: outcome.log });
    }
    result = { cases };
  } else if (probe === "tool-search") {
    const codemodeDist = resolve(root, ".oracle/pi/packages/codemode/dist");
    const ranking = await import(pathToFileURL(resolve(codemodeDist, "ranking.js")).href);
    const discovery = await import(pathToFileURL(resolve(codemodeDist, "discovery.js")).href);
    const toolMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/coding-agent/dist/extensions/tool-search/tool.js")).href);
    const extensionMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/coding-agent/dist/extensions/tool-search/index.js")).href);
    const results = [];
    for (const c of input.cases ?? []) {
      const name = c.name ?? "";
      const op = c.op ?? "";
      if (op === "tokenize") {
        results.push({ name, tokens: ranking.tokenize(c.text ?? "") });
      } else if (op === "rank") {
        const docs = (c.documents ?? []).map((d) => ({
          name: d.name,
          text: d.text,
          ...(Object.hasOwn(d, "namespaceText") ? { namespaceText: d.namespaceText } : {}),
        }));
        results.push({ name, names: ranking.rankDocuments(c.query ?? "", docs, c.limit ?? 8) });
      } else if (op === "tool_search_text") {
        const inputSchema = Object.hasOwn(c, "inputSchema") ? structuredClone(c.inputSchema) : undefined;
        results.push({ name, text: ranking.toolSearchText({ description: c.description, inputSchema }) });
      } else if (op === "search_catalog") {
        const rawCatalog = c.catalog ?? {};
        const catalog = {
          tools: (rawCatalog.tools ?? []).map((tool) => ({
            name: tool.name,
            ...(tool.description !== undefined ? { description: tool.description } : {}),
            ...(Object.hasOwn(tool, "inputSchema") ? { inputSchema: structuredClone(tool.inputSchema) } : {}),
            ...(Object.hasOwn(tool, "outputSchema") ? { outputSchema: structuredClone(tool.outputSchema) } : {}),
            ...(tool.namespace !== undefined ? { namespace: tool.namespace } : {}),
          })),
          namespaces: rawCatalog.namespaces ?? [],
        };
        let within;
        if (Array.isArray(c.within)) {
          within = [];
          for (const wanted of c.within) {
            if (typeof wanted !== "string") continue;
            const match = catalog.namespaces.find((namespace) => namespace.name === wanted);
            if (match) within.push(match);
          }
        }
        const found = discovery.searchCatalog(catalog, c.query ?? "", c.limit ?? 8, within);
        results.push({ name, names: found.map((tool) => tool.name) });
      } else if (op === "execute") {
        const withTools = c.withTools !== false;
        const activeInput = (c.active ?? []).filter((entry) => typeof entry === "string");
        let active = [...activeInput];
        let definition;
        if (withTools) {
          const tools = (c.tools ?? []).map((tool) => ({
            ...tool,
            parameters: tool.parameters ?? {},
          }));
          const env = {
            getAllTools: () => tools,
            getActiveTools: () => active,
            setActiveTools: (names) => { active = names; },
          };
          definition = toolMod.createToolSearchToolDefinition({ tools: env });
        } else {
          definition = toolMod.createToolSearchToolDefinition({});
        }
        let result = null;
        let error = null;
        try {
          const executed = await definition.execute("call-1", c.args ?? {});
          result = { content: executed.content, details: executed.details };
        } catch (err) {
          error = err instanceof Error ? err.message : String(err);
        }
        results.push({ name, result, error, active: withTools ? active : activeInput });
      } else if (op === "metadata") {
        const factory = extensionMod.default;
        let registered = null;
        factory({ registerTool: (definition) => { registered = definition; } });
        results.push({
          name,
          metadata: {
            name: registered.name,
            label: registered.label,
            description: registered.description,
            promptSnippet: registered.promptSnippet ?? null,
            parameters: registered.parameters,
            exposure: registered.exposure ?? null,
            defaultActive: registered.defaultActive ?? true,
            reachesTools: typeof registered.reachesTools === "function" ? registered.reachesTools() : null,
          },
        });
      } else {
        throw new Error(`unknown tool-search op: ${op}`);
      }
    }
    result = { cases: results };
  } else if (probe === "cache-warming") {
    const cw = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/cache-warming.js")).href);
    const cases = [];
    for (const c of input.cases ?? []) {
      const kind = c.kind;
      const model = c.model ?? {};
      const options = c.options;
      let value;
      if (kind === "constants") {
        value = {
          maxAgeMs: cw.CACHE_WARMING_MAX_AGE_MS,
          maxIdleAgeMs: cw.CACHE_WARMING_MAX_IDLE_AGE_MS,
          minimumExpectedSavings: cw.CACHE_WARMING_MINIMUM_EXPECTED_SAVINGS,
          idleContinuationProbability: cw.CACHE_WARMING_IDLE_CONTINUATION_PROBABILITY,
        };
      } else if (kind === "delay") {
        value = { delayMs: cw.getCacheWarmingDelayMs(c.ttlMs ?? 0) ?? null };
      } else if (kind === "ttl") {
        value = { ttlMs: cw.getPromptCacheTtlMs(model, options) ?? null };
      } else if (kind === "replayable") {
        value = { replayable: cw.isCacheWarmingReplayable(model, options) };
      } else if (kind === "evaluate") {
        value = cw.evaluateCacheWarming(model, c.promptTokens ?? 0, c.phase ?? "streaming");
      } else {
        value = { error: "unknown kind" };
      }
      cases.push({ name: c.name ?? "", ...value });
    }
    result = { cases };
  } else if (probe === "models-extra") {
    const { AuthStorage } = await load("core/auth-storage.js");
    const allMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/providers/all.js")).href);
    const imageModelsMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/image-models.js")).href);
    const imagesMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/images.js")).href);
    const typesafeMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/api/typesafe-system-one.js")).href);
    const cfMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/api/cloudflare-workers-ai-system-one.js")).href);
    const openaiDecisionsMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/api/openai-decisions.js")).href);
    const piDecisionMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/api/pi-decision.js")).href);
    const piImageMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/api/pi-image.js")).href);
    const orImagesMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/api/openrouter-images.js")).href);
    const orChatImagesMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/api/openrouter-chat-images.js")).href);
    const llamaMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/api/llama-cpp-classify.js")).href);
    const agentDir = process.env.PI_CODING_AGENT_DIR;
    const normalizeResult = (result) => {
      const cloned = JSON.parse(JSON.stringify(result));
      if (cloned && typeof cloned === "object" && Object.hasOwn(cloned, "timestamp")) cloned.timestamp = "<TS>";
      return cloned;
    };
    const makeFetch = (script, requests) => {
      let index = 0;
      return async (input, init) => {
        const url = typeof input === "string" ? input : input instanceof URL ? input.toString() : input.url;
        const headers = {};
        for (const [k, v] of new Headers(init?.headers)) {
          const lower = k.toLowerCase();
          headers[lower] = lower === "user-agent" && v.startsWith("pi/1.10.0 (") ? "<UA>" : v;
        }
        const bodyText = init?.body != null ? String(init.body) : undefined;
        let body = null;
        if (bodyText !== undefined) {
          try { body = JSON.parse(bodyText); } catch { body = bodyText; }
        }
        requests.push({
          url,
          method: init?.method ?? "GET",
          headers,
          body,
          signalAborted: Boolean(init?.signal?.aborted),
        });
        const spec = index < script.length
          ? script[index++]
          : { status: 500, json: { error: { message: "no scripted response" } } };
        if (Object.hasOwn(spec, "throw")) throw new Error(String(spec.throw));
        if (spec.waitForAbort) {
          const signal = init?.signal;
          const keepAlive = setInterval(() => {}, 25);
          await new Promise((_resolve, reject) => {
            const rejectAbort = () => {
              clearInterval(keepAlive);
              reject(new Error("Request aborted"));
            };
            if (signal?.aborted) rejectAbort();
            else signal?.addEventListener("abort", rejectAbort, { once: true });
          });
        }
        const status = spec.status ?? 200;
        const responseHeaders = new Headers();
        for (const [k, v] of Object.entries(spec.headers ?? {})) responseHeaders.set(k, String(v));
        if (!responseHeaders.has("content-type")) responseHeaders.set("content-type", spec.contentType ?? "application/json");
        if (Object.hasOwn(spec, "bodyError")) {
          const stream = new ReadableStream({
            start(controller) { controller.error(new Error(String(spec.bodyError))); },
          });
          return new Response(stream, { status, headers: responseHeaders });
        }
        if (Object.hasOwn(spec, "raw")) return new Response(spec.raw === null ? "null" : String(spec.raw), { status, headers: responseHeaders });
        const payload = spec.json === undefined ? {} : spec.json;
        return new Response(JSON.stringify(payload), { status, headers: responseHeaders });
      };
    };
    const applyCommon = (target, raw, script, requests, responses, payloads) => {
      if (Object.hasOwn(raw, "apiKey")) target.apiKey = raw.apiKey;
      if (Object.hasOwn(raw, "headers")) target.headers = raw.headers;
      if (Object.hasOwn(raw, "env")) target.env = raw.env;
      if (raw.abortAtStart) {
        const controller = new AbortController();
        controller.abort();
        target.signal = controller.signal;
      }
      if (Object.hasOwn(raw, "timeoutMs")) target.timeoutMs = raw.timeoutMs;
      if (Object.hasOwn(raw, "maxRetries")) target.maxRetries = raw.maxRetries;
      if (Object.hasOwn(raw, "maxRetryDelayMs")) target.maxRetryDelayMs = raw.maxRetryDelayMs;
      target.fetch = makeFetch(script, requests);
      target.onResponse = async (response, _model) => {
        const headers = {};
        for (const [k, v] of Object.entries(response.headers ?? {})) headers[k.toLowerCase()] = v;
        responses.push({ status: response.status, headers });
      };
      if (Object.hasOwn(raw, "onPayloadMerge")) {
        target.onPayload = (payload, _model) => {
          payloads.push(JSON.parse(JSON.stringify(payload)));
          return { ...payload, ...raw.onPayloadMerge };
        };
      }
    };
    const buildImageOptions = (raw, script, requests, responses, payloads) => {
      const options = {};
      applyCommon(options, raw, script, requests, responses, payloads);
      for (const key of ["aspectRatio", "size", "sessionId", "metadata"]) {
        if (Object.hasOwn(raw, key)) options[key] = raw[key];
      }
      return options;
    };
    const buildClassifierOptions = (raw, script, requests, responses, payloads) => {
      const options = {};
      applyCommon(options, raw, script, requests, responses, payloads);
      for (const key of ["temperature", "sessionId"]) {
        if (Object.hasOwn(raw, key)) options[key] = raw[key];
      }
      return options;
    };
    const writeAuthFile = (credentials, index) => {
      const path = resolve(agentDir, `probe-auth-${index}.json`);
      if (credentials !== undefined) writeFileSync(path, JSON.stringify(credentials), "utf8");
      return path;
    };
    const credentialStore = (credentials, index) =>
      credentials !== undefined ? AuthStorage.create(writeAuthFile(credentials, index)) : undefined;
    const lookupRuntimeModel = (models, kind, op) => {
      if (op.model) return op.model;
      const type = kind.includes("image") ? "image" : "classifier";
      const base = type === "chat" ? models.getModel(op.provider, op.id) : models.getModelOfType(type, op.provider, op.id);
      if (!base) throw new Error(`missing model ${op.provider}/${op.id}`);
      return op.modelOverrides ? { ...base, ...op.modelOverrides } : base;
    };
    const getBuiltinSample = (sample) => {
      if (sample.kind === "chat") return allMod.getBuiltinModel(sample.provider, sample.id);
      if (sample.kind === "image") return allMod.getBuiltinImageModel(sample.provider, sample.id);
      if (sample.kind === "classifier") return allMod.getBuiltinClassifierModel(sample.provider, sample.id);
      if (sample.kind === "imageLegacy") return imageModelsMod.getImageModel(sample.provider, sample.id);
      return undefined;
    };
    const runCatalog = async (op, opIndex) => {
      const credentials = Object.hasOwn(op, "credentials") ? op.credentials : undefined;
      const store = credentialStore(credentials, opIndex);
      const models = store ? allMod.builtinModels({ credentials: store }) : allMod.builtinModels();
      const providers = op.providers ?? [
        "openrouter", "radius", "typesafe", "openai", "github-copilot", "cloudflare-workers-ai",
        "baseten", "opencode", "opencode-go", "vercel-ai-gateway",
      ];
      const builtinSamples = (op.samples ?? []).map((sample) => ({
        kind: sample.kind,
        provider: sample.provider,
        id: sample.id,
        model: getBuiltinSample(sample) ?? null,
      }));
      const runtimeSamples = (op.samples ?? []).map((sample) => {
        let model;
        if (sample.kind === "chat") model = models.getModel(sample.provider, sample.id);
        else if (sample.kind === "image" || sample.kind === "imageLegacy") model = models.getModelOfType("image", sample.provider, sample.id);
        else if (sample.kind === "classifier") model = models.getModelOfType("classifier", sample.provider, sample.id);
        return { kind: sample.kind, provider: sample.provider, id: sample.id, model: model ?? null };
      });
      const builtinProviderCounts = {};
      const runtimeProviderCounts = {};
      for (const provider of providers) {
        const chat = allMod.getBuiltinModels(provider).length;
        const image = allMod.getBuiltinImageModels(provider).length;
        const classifier = allMod.getBuiltinClassifierModels(provider).length;
        builtinProviderCounts[provider] = { chat, image, classifier, all: chat + image + classifier };
        runtimeProviderCounts[provider] = {
          chat: models.getModelsOfType("chat", provider).length,
          image: models.getModelsOfType("image", provider).length,
          classifier: models.getModelsOfType("classifier", provider).length,
          all: models.getAllModels(provider).length,
        };
      }
      const available = (await models.getAllAvailable()).map((model) => ({
        provider: model.provider, id: model.id, type: model.type ?? "chat", api: model.api,
      }));
      const imageCounts = {};
      for (const provider of imageModelsMod.getImageProviders()) imageCounts[provider] = imageModelsMod.getImageModels(provider).length;
      return {
        builtin: {
          imageProviders: imageModelsMod.getImageProviders(),
          imageCounts,
          providerCounts: builtinProviderCounts,
          samples: builtinSamples,
        },
        runtime: {
          counts: {
            chat: models.getModels().length,
            image: models.getModelsOfType("image").length,
            classifier: models.getModelsOfType("classifier").length,
            all: models.getAllModels().length,
          },
          providerCounts: runtimeProviderCounts,
          samples: runtimeSamples,
          available,
        },
      };
    };
    const runCall = async (op, opIndex) => {
      const kind = op.kind;
      const rawOptions = op.options ?? {};
      const script = rawOptions.fetch ?? [];
      const requests = [];
      const responses = [];
      const payloads = [];
      const context = JSON.parse(JSON.stringify(op.context ?? {}));
      let result;
      if (kind === "direct-image") {
        const options = buildImageOptions(rawOptions, script, requests, responses, payloads);
        const model = op.model;
        const api = op.api ?? model.api;
        if (api === "global") result = await imagesMod.generateImages(model, context, options);
        else if (api === "pi-image") result = await piImageMod.generateImages(model, context, options);
        else if (api === "openrouter-images") result = await orImagesMod.generateImages(model, context, options);
        else if (api === "openrouter-chat-images") result = await orChatImagesMod.generateImages(model, context, options);
        else throw new Error(`unknown direct image api ${api}`);
      } else if (kind === "direct-classify") {
        const options = buildClassifierOptions(rawOptions, script, requests, responses, payloads);
        const model = op.model;
        const api = op.api ?? model.api;
        if (api === "typesafe-system-one") result = await typesafeMod.classify(model, context, options);
        else if (api === "cloudflare-workers-ai-system-one") result = await cfMod.classify(model, context, options);
        else if (api === "openai-decisions") result = await openaiDecisionsMod.classify(model, context, options);
        else if (api === "pi-decision") result = await piDecisionMod.classify(model, context, options);
        else if (api === "llama-cpp-classify") result = await llamaMod.classify(model, context, options);
        else throw new Error(`unknown direct classifier api ${api}`);
      } else if (kind === "models-image" || kind === "models-classify" || kind === "models-raw-image" || kind === "models-raw-classify") {
        const isImage = kind.includes("image");
        const options = isImage
          ? buildImageOptions(rawOptions, script, requests, responses, payloads)
          : buildClassifierOptions(rawOptions, script, requests, responses, payloads);
        const credentials = Object.hasOwn(op, "credentials") ? op.credentials : undefined;
        const store = credentialStore(credentials, opIndex);
        const models = store ? allMod.builtinModels({ credentials: store }) : allMod.builtinModels();
        const model = lookupRuntimeModel(models, kind, op);
        result = isImage
          ? await models.generateImages(model, context, options)
          : await models.classify(model, context, options);
      } else {
        throw new Error(`unknown models-extra call kind: ${kind}`);
      }
      return {
        result: normalizeResult(result),
        requests,
        responses,
        payloads,
      };
    };
    const runLlamaUtils = (op) => {
      const output = {};
      const utils = op.utils ?? {};
      if (utils.serverRoots) output.serverRoots = utils.serverRoots.map((root) => llamaMod.llamaServerRoot(root));
      if (utils.question && utils.questionContext) {
        const rendered = llamaMod.renderQuestion(utils.questionContext, utils.question.id);
        output.question = { content: rendered.content, labels: rendered.labels, keys: rendered.keys };
      }
      if (utils.labelProbabilities) {
        output.labelProbabilities = llamaMod.labelProbabilities(
          utils.labelProbabilities.logprobs, utils.labelProbabilities.temperature);
      }
      if (utils.peakConfidence) output.peakConfidence = llamaMod.peakConfidence(utils.peakConfidence);
      if (utils.answerFromProbabilities && utils.questionObject) {
        output.answerFromProbabilities = llamaMod.answerFromProbabilities(
          utils.questionObject, utils.answerFromProbabilities.keys, utils.answerFromProbabilities.probabilities);
      }
      return output;
    };
    const results = [];
    const ops = input.ops ?? [];
    for (let index = 0; index < ops.length; index++) {
      const op = ops[index];
      let output;
      if (op.op === "catalog") output = await runCatalog(op, index);
      else if (op.op === "call") output = await runCall(op, index);
      else if (op.op === "llama-utils") output = runLlamaUtils(op);
      else throw new Error(`unknown op: ${op.op}`);
      results.push({ name: op.name ?? "", ...output });
    }
    result = { results };
  } else if (probe === "tui") {
    const tuiMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/tui/dist/index.js")).href);
    const keysMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/tui/dist/keys.js")).href);
    tuiMod.setCapabilities({ images: null, trueColor: false, hyperlinks: false });
    class FakeTerminal {
      constructor(columns, rows) { this.columns = columns; this.rows = rows; this.writes = []; this.onInput = undefined; this.onResize = undefined; }
      start(onInput, onResize) { this.onInput = onInput; this.onResize = onResize; this.writes.push({ op: "start" }); }
      stop() { this.writes.push({ op: "stop" }); }
      write(data) { this.writes.push({ op: "write", data }); }
      get kittyProtocolActive() { return false; }
      moveBy(lines) { this.writes.push({ op: "moveBy", lines }); }
      hideCursor() { this.writes.push({ op: "hideCursor" }); }
      showCursor() { this.writes.push({ op: "showCursor" }); }
      clearLine() { this.writes.push({ op: "clearLine" }); }
      clearFromCursor() { this.writes.push({ op: "clearFromCursor" }); }
      clearScreen() { this.writes.push({ op: "clearScreen" }); }
      setTitle(title) { this.writes.push({ op: "setTitle", title }); }
      setProgress(active) { this.writes.push({ op: "setProgress", active }); }
      setProgramStatus(status) { this.writes.push({ op: "setProgramStatus", status }); }
      async drainInput() {}
      resize(c, r) { this.columns = c; this.rows = r; this.onResize?.(); }
      emitInput(data) { this.onInput?.(data); }
    }
    const ops = input.ops ?? [];
    const results = [];
    for (const op of ops) {
      const name = op.name ?? "";
      const kind = op.op;
      if (kind === "utils") {
        const cases = (op.cases ?? []).map((c) => {
          let value;
          if (c.op === "visibleWidth") value = tuiMod.visibleWidth(c.text);
          else if (c.op === "strip") value = tuiMod.stripTerminalSequences(c.text);
          else if (c.op === "replaceControl") value = tuiMod.replaceControlCharacters(c.text);
          else if (c.op === "truncate") value = tuiMod.truncateToWidth(c.text, c.maxWidth, c.ellipsis ?? "...", c.pad === true);
          else if (c.op === "slice") value = tuiMod.sliceByColumn(c.line, c.startCol, c.length, c.strict === true);
          else if (c.op === "wrap") value = tuiMod.wrapTextWithAnsi(c.text, c.width);
          else if (c.op === "composite") value = tuiMod.compositeTuiLine(c.baseLine, c.overlayLine, c.startCol, c.overlayWidth, c.totalWidth);
          else if (c.op === "getOsc8") value = tuiMod.getOsc8LinkAtColumn(c.line, c.column) ?? null;
          else value = null;
          return { name: c.name, value };
        });
        results.push({ name, cases });
      } else if (kind === "keys") {
        const cases = (op.cases ?? []).map((c) => keysMod.matchesKey(c.data, c.keyId));
        results.push({ name, matches: cases });
      } else if (kind === "main-screen") {
        const term = new FakeTerminal(op.columns ?? 40, op.rows ?? 8);
        const tui = new tuiMod.TuiMainScreen(term, op.showHardwareCursor === true);
        const first = new tuiMod.Text(op.initialText ?? "", 0, 0);
        tui.start();
        tui.addChild(first);
        tui.renderNow(true);
        const snapshots = [];
        const snap = (label) => snapshots.push({ label, lines: tui.render(term.columns), fullRedraws: tui.fullRedraws, focusedIsNull: tui.getFocusedComponent() === null });
        snap("initial");
        for (const step of op.steps ?? []) {
          if (step.op === "setText") { first.setText(step.text); tui.renderNow(); }
          else if (step.op === "addText") { tui.addChild(new tuiMod.Text(step.text, 0, 0)); tui.renderNow(); }
          else if (step.op === "addSpacer") { tui.addChild(new tuiMod.Spacer(step.lines ?? 1)); tui.renderNow(); }
          else if (step.op === "removeLast") { tui.removeChild(tui.children[tui.children.length - 1]); tui.renderNow(); }
          else if (step.op === "clearChildren") { tui.clear(); tui.renderNow(); }
          else if (step.op === "resize") { term.columns = step.columns; term.rows = step.rows; tui.renderNow(); }
          else if (step.op === "clearOnShrink") { tui.setClearOnShrink(step.enabled); }
          else if (step.op === "overlay") {
            const overlay = new tuiMod.Text(step.text, 0, 0);
            const handle = tui.showOverlay(overlay, step.options ?? {});
            tui.renderNow();
            snapshots.push({ label: step.label + ":bounds", bounds: handle.getBounds() ?? null });
            if (step.hide) { handle.hide(); tui.renderNow(); }
          } else if (step.op === "focusInput") {
            const input = new tuiMod.Input({ prompt: step.prompt ?? "> " });
            tui.addChild(input);
            tui.setFocus(input);
            tui.renderNow();
            tui.setShowHardwareCursor(step.hardwareCursor === true);
            if (step.hardwareCursor === true) tui.renderNow();
          } else if (step.op === "input") { term.emitInput(step.data); }
          snap(step.label ?? step.op);
        }
        const finalLines = tui.render(term.columns);
        tui.stop({ preserveScreen: op.preserveScreen === true });
        results.push({ name, writes: term.writes, snapshots, finalLines, fullRedraws: tui.fullRedraws });
      } else if (kind === "alt-screen") {
        const term = new FakeTerminal(op.columns ?? 30, op.rows ?? 6);
        const tui = new tuiMod.TuiAltScreen(term, op.showHardwareCursor === true, undefined, op.options ?? {});
        tui.start();
        if (op.initialText) tui.addChild(new tuiMod.Text(op.initialText, 0, 0));
        tui.renderNow(true);
        const snapshots = [];
        const snap = (label) => {
          const layout = tui.render(term.columns).map((l) => l);
          snapshots.push({ label, viewportTop: tui.viewportTop, following: tui.isFollowingOutput, lines: layout, screen: tui.getScreenLines() });
        };
        snap("initial");
        for (const step of op.steps ?? []) {
          if (step.op === "addText") { tui.addChild(new tuiMod.Text(step.text, 0, 0)); tui.renderNow(); }
          else if (step.op === "addLines") {
            const t = new tuiMod.Text(Array.from({ length: step.count }, (_, i) => step.prefix ? `${step.prefix}${i}` : String(i)).join("\n"), 0, 0);
            tui.addChild(t); tui.renderNow();
          } else if (step.op === "input") { term.emitInput(step.data); tui.renderNow(); }
          else if (step.op === "resize") { term.columns = step.columns; term.rows = step.rows; tui.renderNow(); }
          snap(step.label ?? step.op);
        }
        const document = tui.render(term.columns);
        tui.stop({ preserveScreen: op.preserveScreen === true });
        results.push({ name, writes: term.writes, snapshots, document, fullRedraws: tui.fullRedraws });
      } else if (kind === "components") {
        const out = {};
        for (const c of op.cases ?? []) {
          if (c.kind === "text") {
            const t = new tuiMod.Text(c.text, c.paddingX ?? 1, c.paddingY ?? 1, c.bg ? (s) => `[${s}]` : undefined);
            out[c.name] = { lines: [...t.render(c.width)] };
          } else if (c.kind === "truncated") {
            const t = new tuiMod.TruncatedText(c.text, c.paddingX ?? 0, c.paddingY ?? 0);
            out[c.name] = { lines: [...t.render(c.width)] };
          } else if (c.kind === "spacer") {
            out[c.name] = { lines: [...new tuiMod.Spacer(c.lines ?? 1).render(c.width)] };
          } else if (c.kind === "box") {
            const b = new tuiMod.Box(c.paddingX ?? 1, c.paddingY ?? 1, c.bg ? (s) => `[${s}]` : undefined);
            b.addChild(new tuiMod.Text(c.text, 0, 0));
            out[c.name] = { lines: [...b.render(c.width)] };
          } else if (c.kind === "stacks") {
            const t1 = new tuiMod.Text(c.a ?? "A", 0, 0);
            const t2 = new tuiMod.Text(c.b ?? "B", 0, 0);
            const t3 = new tuiMod.Text(c.c ?? "C", 0, 0);
            const v = new tuiMod.VStack([t1, { component: t2, basis: c.basis ?? 1 }, t3], { gap: c.gap ?? 0, align: c.align ?? "stretch" });
            const h = new tuiMod.HStack([new tuiMod.Text(c.ha ?? "AA", 0, 0), new tuiMod.Text(c.hb ?? "BB\nCC", 0, 0)], { gap: c.hgap ?? 1, align: c.halign ?? "start" });
            out[c.name] = { v: [...v.render(c.width)], h: [...h.render(c.hwidth ?? 20)] };
          } else if (c.kind === "input") {
            const input = new tuiMod.Input({ prompt: c.prompt ?? "> ", placeholder: c.placeholder, placeholderStyle: c.placeholder ? (s) => `<${s}>` : undefined });
            const events = [];
            input.onSubmit = (v) => events.push({ submit: v });
            input.onEscape = () => events.push({ escape: true });
            const frames = [];
            const snap = (label) => frames.push({ label, lines: [...input.render(c.width ?? 20)], value: input.getValue() });
            snap("start");
            for (const a of c.actions ?? []) {
              if (a.op === "input") input.handleInput(a.data);
              else if (a.op === "focus") input.focused = a.focused === true;
              else if (a.op === "setValue") input.setValue(a.value);
              snap(a.label ?? a.op);
            }
            out[c.name] = { frames, events };
          } else if (c.kind === "select") {
            const events = [];
            const items = (c.items ?? []).map((i) => ({ value: i.value, label: i.label, description: i.description }));
            const theme = { selectedPrefix: (s) => `<${s}>`, selectedText: (s) => `[${s}]`, description: (s) => `(${s})`, scrollInfo: (s) => `{${s}}`, noMatch: (s) => `!${s}!` };
            const list = new tuiMod.SelectList(items, c.maxVisible ?? 3, theme, c.layout ?? {});
            list.onSelect = (i) => events.push({ select: i.value });
            list.onCancel = () => events.push({ cancel: true });
            list.onSelectionChange = (i) => events.push({ changed: i.value });
            const frames = [];
            const snap = (label) => frames.push({ label, lines: [...list.render(c.width ?? 50)], selected: list.getSelectedItem()?.value ?? null });
            snap("start");
            for (const a of c.actions ?? []) {
              if (a.op === "input") list.handleInput(a.data);
              else if (a.op === "filter") list.setFilter(a.filter);
              else if (a.op === "selectIndex") list.setSelectedIndex(a.index);
              snap(a.label ?? a.op);
            }
            out[c.name] = { frames, events };
          } else if (c.kind === "settings") {
            const events = [];
            const items = (c.items ?? []).map((i) => ({ id: i.id, label: i.label, description: i.description, currentValue: i.currentValue, values: i.values }));
            const theme = { cursor: "> ", label: (s, sel) => sel ? `[${s}]` : s, value: (s, sel) => sel ? `(${s})` : s, description: (s) => `{${s}}`, hint: (s) => `(${s})` };
            const list = new tuiMod.SettingsList(items, c.maxVisible ?? 3, theme, (id, v) => events.push({ change: id, value: v }), () => events.push({ cancel: true }), { enableSearch: c.search === true });
            const frames = [];
            const snap = (label) => frames.push({ label, lines: [...list.render(c.width ?? 50)] });
            snap("start");
            for (const a of c.actions ?? []) {
              if (a.op === "input") list.handleInput(a.data);
              else if (a.op === "select") list.selectItem(a.id);
              else if (a.op === "update") list.updateValue(a.id, a.value);
              snap(a.label ?? a.op);
            }
            out[c.name] = { frames, events };
          } else if (c.kind === "loader") {
            const term = new FakeTerminal(20, 6);
            const ui = { terminal: term, requestRender() {} };
            const loader = new tuiMod.Loader(ui, (s) => `<${s}>`, (s) => `[${s}]`, c.message ?? "Loading", { frames: c.frames ?? ["X"] });
            const frames = [{ label: "start", lines: [...loader.render(c.width ?? 20)] }];
            if (c.setMessage) { loader.setMessage(c.setMessage); frames.push({ label: "message", lines: [...loader.render(c.width ?? 20)] }); }
            loader.stop();
            let aborted = false;
            const canc = new tuiMod.CancellableLoader(ui, (s) => s, (s) => s, "Working", { frames: ["X"] });
            canc.onAbort = () => { aborted = true; };
            canc.handleInput(c.cancelKey ?? "\x1b");
            canc.stop();
            out[c.name] = { frames, aborted: canc.aborted, onAbortCalled: aborted };
          } else if (c.kind === "scroll-view") {
            const text = new tuiMod.Text(Array.from({ length: c.lines ?? 10 }, (_, i) => `L${i}`).join("\n"), 0, 0);
            const sv = new tuiMod.ScrollView(text, { follow: c.follow === "end" ? "end" : "none", scrollbar: c.scrollbar ?? "hidden" });
            const frames = [];
            sv.updateLayout(c.contentHeight ?? 10, c.viewportHeight ?? 4, () => {});
            sv.scrollTo(0); frames.push({ label: "top", top: sv.scrollTop, following: sv.isFollowingEnd });
            const by = sv.scrollBy(c.by ?? 3); frames.push({ label: "by", top: sv.scrollTop, following: sv.isFollowingEnd, returned: by });
            sv.scrollToEnd(); frames.push({ label: "end", top: sv.scrollTop, following: sv.isFollowingEnd });
            sv.scrollToStart(); frames.push({ label: "start", top: sv.scrollTop, following: sv.isFollowingEnd });
            out[c.name] = { frames, render: [...sv.render(c.width ?? 10)] };
          } else if (c.kind === "markdown") {
            const theme = {
              heading: (s) => `[H:${s}]`, link: (s) => `[L:${s}]`, linkUrl: (s) => `[U:${s}]`, code: (s) => `[C:${s}]`,
              codeBlock: (s) => `[CB:${s}]`, codeBlockBorder: (s) => `[CBB:${s}]`, quote: (s) => `[Q:${s}]`, quoteBorder: (s) => `[QB:${s}]`,
              hr: (s) => `[HR:${s}]`, listBullet: (s) => `[LB:${s}]`, bold: (s) => `[B:${s}]`, italic: (s) => `[I:${s}]`,
              strikethrough: (s) => `[S:${s}]`, underline: (s) => `[UL:${s}]`,
            };
            const md = new tuiMod.Markdown(c.text, c.paddingX ?? 0, c.paddingY ?? 0, theme, c.color ? { color: (s) => `[FG:${s}]` } : undefined);
            out[c.name] = { lines: [...md.render(c.width ?? 50)] };
          } else if (c.kind === "editor") {
            const term = new FakeTerminal(80, 24);
            const fakeTui = { terminal: term, requestRender() {} };
            const theme = { borderColor: (s) => `<${s}>`, selectList: { selectedPrefix: (s) => s, selectedText: (s) => s, description: (s) => s, scrollInfo: (s) => s, noMatch: (s) => s } };
            const editor = new tuiMod.Editor(fakeTui, theme, { paddingX: c.paddingX ?? 0 });
            const events = [];
            editor.onSubmit = (v) => events.push({ submit: v });
            editor.onChange = (v) => events.push({ change: v });
            const frames = [];
            const snap = (label) => frames.push({ label, lines: [...editor.render(c.width ?? 30)], text: editor.getText(), cursor: editor.getCursor() });
            snap("start");
            for (const a of c.actions ?? []) {
              if (a.op === "input") editor.handleInput(a.data);
              else if (a.op === "setText") editor.setText(a.text);
              else if (a.op === "focus") editor.focused = a.focused === true;
              else if (a.op === "addHistory") editor.addToHistory(a.text);
              snap(a.label ?? a.op);
            }
            out[c.name] = { frames, events };
          } else if (c.kind === "image") {
            out[c.name] = { lines: [...new tuiMod.Image(c.data ?? "AAAA", c.mimeType ?? "image/png", { fallbackColor: (s) => `[${s}]` }, { filename: c.filename }).render(c.width ?? 40)] };
          }
        }
        results.push({ name, output: out });
      } else {
        throw new Error(`unknown tui op ${kind}`);
      }
    }
    result = { results };
  } else if (probe === "tool-renderers") {
    process.env.FORCE_COLOR = "3";
    const tuiMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/tui/dist/index.js")).href);
    tuiMod.setCapabilities({ images: null, trueColor: true, hyperlinks: false });
    const coreKb = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/coding-agent/dist/core/keybindings.js")).href);
    tuiMod.setKeybindings(new coreKb.KeybindingsManager());
    const themeMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/coding-agent/dist/modes/interactive/theme/theme.js")).href);
    themeMod.initTheme("dark", false);
    const renderersMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/coding-agent/dist/core/tools/renderers/index.js")).href);
    const allRenderers = renderersMod.createAllToolRenderers();
    const cases = [];
    for (const c of input.cases ?? []) {
      const renderers = allRenderers[c.tool] ?? { renderCall: undefined, renderResult: undefined };
      const theme = themeMod.theme;
      const state = {};
      const baseCtx = {
        args: c.args ?? {},
        toolCallId: c.toolCallId ?? "call_1",
        invalidate() {},
        lastComponent: undefined,
        state,
        cwd: c.cwd ?? "/work",
        executionStarted: c.executionStarted ?? false,
        argsComplete: c.argsComplete ?? false,
        isPartial: c.isPartial ?? false,
        expanded: c.expanded ?? false,
        showImages: c.showImages ?? false,
        isError: false,
        durationMs: undefined,
        outputPad: c.outputPad ?? 0,
      };
      let callLines = [];
      let resultLines = [];
      let callComponent;
      let resultComponent;
      if (renderers.renderCall) {
        callComponent = renderers.renderCall(c.args ?? {}, theme, baseCtx);
        callLines = [...callComponent.render(c.width ?? 80)];
      }
      if (c.result !== undefined && renderers.renderResult) {
        const resultCtx = {
          ...baseCtx,
          lastComponent: resultComponent,
          state,
          isError: c.resultIsError ?? false,
          isPartial: c.resultIsPartial ?? c.isPartial ?? false,
          durationMs: c.durationMs,
        };
        const renderedResult = renderers.renderResult(c.result, { expanded: c.expanded ?? false, isPartial: c.resultIsPartial ?? c.isPartial ?? false }, theme, resultCtx);
        resultComponent = renderedResult;
        resultLines = [...renderedResult.render(c.width ?? 80)];
      }
      cases.push({ name: c.name, callLines, resultLines });
    }
    result = { cases };
  } else if (probe === "interactive") {
    process.env.FORCE_COLOR = "3";
    const tuiMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/tui/dist/index.js")).href);
    tuiMod.setCapabilities({ images: null, trueColor: true, hyperlinks: false });
    const coreKb = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/coding-agent/dist/core/keybindings.js")).href);
    tuiMod.setKeybindings(new coreKb.KeybindingsManager());
    const themeMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/coding-agent/dist/modes/interactive/theme/theme.js")).href);
    themeMod.initTheme("dark", false);
    const dist = resolve(root, ".oracle/pi/packages/coding-agent/dist");
    const userMod = await import(pathToFileURL(resolve(dist, "modes/interactive/components/user-message.js")).href);
    const assistantMod = await import(pathToFileURL(resolve(dist, "modes/interactive/components/assistant-message.js")).href);
    const branchMod = await import(pathToFileURL(resolve(dist, "modes/interactive/components/branch-summary-message.js")).href);
    const compactionMod = await import(pathToFileURL(resolve(dist, "modes/interactive/components/compaction-summary-message.js")).href);
    const customMod = await import(pathToFileURL(resolve(dist, "modes/interactive/components/custom-message.js")).href);
    const bashMod = await import(pathToFileURL(resolve(dist, "modes/interactive/components/bash-execution.js")).href);
    const footerMod = await import(pathToFileURL(resolve(dist, "modes/interactive/components/footer.js")).href);
    const hintsMod = await import(pathToFileURL(resolve(dist, "modes/interactive/components/keybinding-hints.js")).href);
    const slashMod = await import(pathToFileURL(resolve(dist, "core/slash-commands.js")).href);
    const cases = [];
    for (const c of input.cases ?? []) {
      let value;
      if (c.kind === "formatTokens") value = c.values.map((v) => footerMod.formatTokens(v));
      else if (c.kind === "formatCwd") value = footerMod.formatCwdForFooter(c.cwd, c.home);
      else if (c.kind === "slashCommands") value = slashMod.BUILTIN_SLASH_COMMANDS.map((x) => ({ name: x.name, description: x.description, ...(x.argumentHint ? { argumentHint: x.argumentHint } : {}) }));
      else if (c.kind === "keyHints") value = c.keys.map((k) => ({ keyText: hintsMod.keyText(k), keyDisplayText: hintsMod.keyDisplayText(k), keyHint: hintsMod.keyHint(k, "to do") }));
      else if (c.kind === "userMessage") {
        const comp = new userMod.UserMessageComponent(c.text, undefined, c.outputPad ?? 1);
        value = [...comp.render(c.width ?? 60)];
      } else if (c.kind === "assistantMessage") {
        const comp = new assistantMod.AssistantMessageComponent(c.message, c.hideThinking ?? false, undefined, c.hiddenThinkingLabel ?? "Thinking...", c.outputPad ?? 1);
        if (c.streaming) comp.updateContent(c.message, true);
        value = [...comp.render(c.width ?? 60)];
      } else if (c.kind === "branchSummary") {
        const comp = new branchMod.BranchSummaryMessageComponent({ role: "branchSummary", summary: c.summary }, undefined, c.outputPad ?? 1);
        if (c.expanded) comp.setExpanded(true);
        value = [...comp.render(c.width ?? 60)];
      } else if (c.kind === "compaction") {
        const comp = new compactionMod.CompactionSummaryMessageComponent({ role: "compactionSummary", summary: c.summary, tokensBefore: c.tokensBefore }, undefined, c.outputPad ?? 1);
        if (c.expanded) comp.setExpanded(true);
        value = [...comp.render(c.width ?? 60)];
      } else if (c.kind === "customMessage") {
        const content = c.contentIsArray ? [{ type: "text", text: c.text }] : c.text;
        const comp = new customMod.CustomMessageComponent({ role: "custom", customType: c.customType, content, display: true }, undefined, undefined, c.outputPad ?? 1);
        value = [...comp.render(c.width ?? 60)];
      } else if (c.kind === "bashExecution") {
        const ui = { terminal: { rows: 24, columns: 80 }, requestRender() {} };
        const comp = new bashMod.BashExecutionComponent(c.command, ui, c.excludeFromContext ?? false, c.outputPad ?? 1);
        if (c.output !== undefined) comp.appendOutput(c.output);
        if (c.complete) comp.setComplete(c.exitCode, c.cancelled ?? false, undefined, c.fullOutputPath, c.fullOutputError);
        if (c.expanded) comp.setExpanded(true);
        value = [...comp.render(c.width ?? 60)];
      } else if (c.kind === "footer") {
        const entries = (c.entries ?? []).map((e) => {
          if (e.type === "usage") return { type: "usage", usage: { ...e.usage, cost: e.usage.cost ?? { total: 0 } } };
          if (e.type === "message" && e.message?.role === "assistant") return { type: "message", message: { ...e.message, usage: { ...e.message.usage, cost: e.message.usage.cost ?? { total: 0 } } } };
          return e;
        });
        const session = {
          state: { model: c.model, thinkingLevel: c.thinkingLevel ?? "off" },
          sessionManager: {
            getEntryCount: () => entries.length,
            getSessionId: () => "session-id",
            getLeafId: () => null,
            getEntries: () => entries,
            getCwd: () => c.cwd ?? "/home/u/proj",
            getSessionName: () => c.sessionName ?? null,
          },
          routedModel: c.routedModel ?? null,
          getContextUsage: () => ({ contextWindow: c.contextWindow ?? 32000, percent: c.contextPercent === undefined ? null : c.contextPercent, tokens: c.contextTokens ?? 0 }),
          modelRuntime: { isUsingSubscription: () => false },
        };
        const statuses = new Map(Object.entries(c.statuses ?? {}));
        const footerData = {
          getGitBranch: () => c.branch ?? null,
          getAvailableProviderCount: () => c.availableProviderCount ?? 1,
          getExtensionStatuses: () => statuses,
        };
        const comp = new footerMod.FooterComponent(session, footerData);
        if (c.autoCompact === false) comp.setAutoCompactEnabled(false);
        value = [...comp.render(c.width ?? 60)];
      }
      cases.push({ name: c.name, value });
    }
    result = { cases };
  } else if (probe === "evals") {
    const planMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/evals/src/plan.ts")).href);
    const reportMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/evals/src/report.ts")).href);
    const harnessMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/evals/src/harness.ts")).href);
    const normalizeJson = (v) => JSON.parse(JSON.stringify(v));
    const runTry = (fn) => { try { return { ok: true, value: normalizeJson(fn()) }; } catch (e) { return { ok: false, error: e.message }; } };
    const cases = [];
    for (const c of input.cases ?? []) {
      let value;
      if (c.kind === "parseCases") value = runTry(() => planMod.parseDiscoveredCases(c.value));
      else if (c.kind === "createPlan") value = runTry(() => { const parsed = planMod.parseDiscoveredCases(c.cases); return planMod.createTaskPlan(parsed, c.model, c.runs); });
      else if (c.kind === "summarize") value = runTry(() => reportMod.summarizeEvalObservations(c.protocolDigest, c.expectedRuns, c.observations));
      else if (c.kind === "formatReport") value = runTry(() => reportMod.formatEvalComparisonReport(c.report));
      else if (c.kind === "errored") value = runTry(() => reportMod.erroredObservation(c.task));
      else if (c.kind === "modelSelection") value = runTry(() => harnessMod.resolveModelSelection(c.explicit ?? undefined, c.env ?? {}));
      else if (c.kind === "docVariant") value = runTry(() => harnessMod.resolveDocumentationVariant(c.value));
      else if (c.kind === "excludeDocs") value = runTry(() => harnessMod.excludePiDocumentation(c.prompt));
      else if (c.kind === "docTools") value = runTry(() => harnessMod.DOCUMENTATION_EVAL_TOOLS);
      cases.push({ name: c.name, ...value });
    }
    result = { cases };
  } else if (probe === "env") {
    const envMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/env/dist/index.js")).href);
    const cases = [];
    for (const c of input.cases ?? []) {
      let value;
      if (c.kind === "paths") {
        value = {
          folders: envMod.piFoldersOn(c.platform, c.env ?? {}, c.home),
          env: envMod.envPathsOn(c.platform, c.env ?? {}, c.home),
          remoteTools: envMod.remoteToolsDir({ platform: c.platform, home: c.home, ...(c.dataHome !== undefined ? { dataHome: c.dataHome } : {}) }),
        };
      } else if (c.kind === "sshArgs") {
        try { value = { ok: true, args: envMod.sshArguments(c.target, c.strict ?? true, c.knownHostsFile ?? undefined) }; }
        catch (e) { value = { ok: false, error: e.message }; }
      } else if (c.kind === "nodePlatform") {
        value = envMod.nodePlatform({ os: c.os, arch: c.arch });
      } else if (c.kind === "remoteError") {
        const e = new envMod.RemoteError(c.fields);
        value = { name: e.name, message: e.message, code: e.code, path: e.path ?? null, lost: envMod.isConnectionLost(e) };
      } else if (c.kind === "hostkey") {
        const file = c.file;
        const results = [];
        for (const step of c.steps ?? []) {
          try {
            if (step.op === "accept") { await envMod.acceptHostKey({ host: step.host, hostKeyAlias: step.alias, knownHostsFile: file }, step.lines); results.push({ ok: true }); }
            else if (step.op === "forget") { await envMod.forgetHostKey({ host: step.host, hostKeyAlias: step.alias, knownHostsFile: file }); results.push({ ok: true }); }
            if (step.op === "read") results[results.length - 1].file = (await import("node:fs")).readFileSync(file, "utf8");
          } catch (e) { results.push({ ok: false, error: e.name + ": " + e.message }); }
          if (step.op !== "read" && step.read) {
            try { results[results.length - 1].file = (await import("node:fs")).readFileSync(file, "utf8"); } catch { results[results.length - 1].file = null; }
          }
        }
        value = results;
      } else if (c.kind === "connection") {
        const logs = [];
        const writes = [];
        const eventsSeen = [];
        let closedTransport = false;
        let eventsRef;
        const encode = (type, id, json, payload = Buffer.alloc(0)) => {
          const body = Buffer.from(JSON.stringify(json), "utf8");
          const header = Buffer.alloc(13);
          header.writeUInt32BE(9 + body.length + payload.length, 0);
          header.writeUInt8(type, 4);
          header.writeUInt32BE(id, 5);
          header.writeUInt32BE(body.length, 9);
          return Buffer.concat([header, body, payload]);
        };
        const info = { protocol: 1, version: "1.0.0", os: "linux", arch: "x86_64", home: "/home/u", tmpdir: "/tmp", separator: "/", cwd: "/home/u", driveCwds: {}, pid: 42, features: ["listFiles"] };
        const conn = new envMod.Connection({
          onLog: (text) => logs.push(text),
          transport: async (token, events) => {
            eventsRef = events;
            let buffer = Buffer.alloc(0);
            let firstData = true;
            const send = (type, id, json, payload = Buffer.alloc(0)) => events.data(encode(type, id, json, payload));
            return {
              write(data) {
                buffer = Buffer.concat([buffer, Buffer.from(data)]);
                while (buffer.length >= 4) {
                  const length = buffer.readUInt32BE(0);
                  if (buffer.length < 4 + length) break;
                  const body = buffer.subarray(4, 4 + length);
                  buffer = buffer.subarray(4 + length);
                  const type = body.readUInt8(0);
                  const id = body.readUInt32BE(1);
                  const jsonLength = body.readUInt32BE(5);
                  const json = JSON.parse(body.subarray(9, 9 + jsonLength).toString("utf8"));
                  const payload = Buffer.from(body.subarray(9 + jsonLength));
                  writes.push({ type, id, json, payload: payload.toString("base64") });
                  if (type !== 1) continue;
                  if (json.op === "hello") {
                    const prefix = firstData ? Buffer.from(`boot banner\nPI-ENV ${token}\n`) : Buffer.alloc(0);
                    firstData = false;
                    events.data(Buffer.concat([prefix, encode(2, id, info)]));
                  } else if (json.op === "echo") {
                    send(4, id, { event: "progress", n: 1 }, Buffer.from("abc"));
                    send(4, id, { event: "progress", n: 2 }, Buffer.alloc(0));
                    send(2, id, { ok: true, echo: json.value ?? null }, Buffer.from("xyz"));
                  } else if (json.op === "fail") {
                    send(3, id, { code: "ENOENT", message: "no such file", path: json.path ?? "/x" });
                  }
                }
              },
              close() { closedTransport = true; return Promise.resolve(); },
            };
          },
        });
        const out = {};
        out.info = await conn.info();
        const sessionId = await conn.session();
        out.sessionId = sessionId;
        const starts = [];
        const r1 = await conn.request("echo", { value: 7 }, { payload: new TextEncoder().encode("req"), onEvent: (j, p) => eventsSeen.push({ json: j, payload: Buffer.from(p).toString("base64") }), onStart: (id, s) => starts.push({ id, session: s }) });
        out.echo = { json: r1.json, payload: Buffer.from(r1.payload).toString("base64"), session: r1.session, starts, events: eventsSeen };
        try { await conn.request("fail", { path: "/missing" }); out.fail = null; }
        catch (e) { out.fail = { isRemote: e instanceof envMod.RemoteError, name: e.name, message: e.message, code: e.code, path: e.path ?? null, lost: envMod.isConnectionLost(e) }; }
        const r2 = await conn.request("echo", { value: 9 }, { session: sessionId });
        out.echo2 = { json: r2.json, payload: Buffer.from(r2.payload).toString("base64") };
        try { await conn.request("echo", {}, { session: sessionId + 5 }); out.stale = null; }
        catch (e) { out.stale = { message: e.message, code: e.code, lost: envMod.isConnectionLost(e) }; }
        await conn.close();
        try { await conn.info(); out.closed = null; }
        catch (e) { out.closed = { message: e.message, code: e.code }; }
        out.closedTransport = closedTransport;
        out.logs = logs;
        out.writes = writes;
        value = out;
      }
      cases.push({ name: c.name, value });
    }
    result = { cases };
  } else if (probe === "oauth") {
    const authResolve = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/auth/resolve.js")).href);
    const credStoreMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/auth/credential-store.js")).href);
    const allProviders = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/providers/all.js")).href);
    const googleProviderMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/ai/dist/providers/google-ai-ultra.js")).href);
    const clientIdentity = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/coding-agent/dist/core/client-identity.js")).href);
    const providerMap = new Map(allProviders.builtinProviders().map((p) => [p.id, p]));
    providerMap.set("google-ai-ultra", googleProviderMod.googleAiUltraProvider(clientIdentity.PI_GOOGLE_AI_ULTRA_CLIENT));
    const settle = (fn) => { try { return { ok: true, value: JSON.parse(JSON.stringify(fn())) }; } catch (e) { return { ok: false, error: e instanceof Error ? e.message : String(e) }; } };
    const cases = [];
    for (const c of input.cases ?? []) {
      const providerId = c.provider;
      const provider = providerMap.get(providerId);
      const name = c.name ?? "";
      if (c.kind === "meta") {
        const oauth = provider?.auth?.oauth;
        cases.push({ name, ok: true, value: oauth ? { name: oauth.name, isSubscription: oauth.isSubscription === true, ...(oauth.loginLabel !== undefined ? { loginLabel: oauth.loginLabel } : {}), ...(oauth.signedInLabel !== undefined ? { signedInLabel: oauth.signedInLabel } : {}) } : null });
      } else if (c.kind === "toAuth") {
        let out;
        try {
          const oauth = provider?.auth?.oauth;
          if (!oauth) throw new Error(`Provider ${providerId} has no OAuth handler`);
          const auth = await oauth.toAuth(c.credential ?? {});
          out = { ok: true, value: JSON.parse(JSON.stringify(auth)) };
        } catch (e) { out = { ok: false, error: e instanceof Error ? e.message : String(e) }; }
        cases.push({ name, ...out });
      } else if (c.kind === "refresh" || c.kind === "resolve") {
        const requests = [];
        const responses = [...(c.responses ?? [])];
        const realFetch = globalThis.fetch;
        const realDateNow = Date.now;
        const envBackup = {};
        const env = c.env ?? {};
        for (const [k, v] of Object.entries(env)) { envBackup[k] = process.env[k]; process.env[k] = String(v); }
        const now = c.nowMs ?? 1700000000000;
        Date.now = () => now;
        globalThis.fetch = async (input, init = {}) => {
          const url = typeof input === "string" ? input : input instanceof URL ? input.toString() : input.url;
          const method = init.method ?? "GET";
          const headers = {};
          if (init.headers) new Headers(init.headers).forEach((v, k) => { headers[k.toLowerCase()] = v; });
          const body = init.body == null ? null : String(init.body);
          requests.push({ method, url, headers, body });
          const spec = responses.length > 0 ? responses.shift() : { status: 500, body: "no scripted response" };
          if (spec.error !== undefined) throw new Error(spec.error);
          const status = spec.status ?? 500;
          const statusText = spec.statusText ?? "";
          const responseBody = spec.json !== undefined ? JSON.stringify(spec.json) : (spec.body ?? "");
          return new Response(responseBody, { status, statusText, headers: spec.headers ?? {} });
        };
        try {
          if (c.kind === "refresh") {
            try {
              const oauth = provider?.auth?.oauth;
              if (!oauth) throw new Error(`Provider ${providerId} has no OAuth handler`);
              const updated = await oauth.refresh(c.credential ?? {}, new AbortController().signal);
              cases.push({ name, ok: true, value: JSON.parse(JSON.stringify(updated)), requests });
            } catch (e) {
              cases.push({ name, ok: false, error: e instanceof Error ? e.message : String(e), requests });
            }
          } else {
            const store = new credStoreMod.InMemoryCredentialStore();
            if (c.credential) await store.modify(providerId, async () => c.credential);
            const authContext = { env: async (key) => process.env[key], fileExists: async () => false };
            const overrides = { ...(c.minValidityMs !== undefined ? { minOAuthValidityMs: c.minValidityMs } : {}) };
            let value = null, error = null;
            const calls = c.calls ?? 1;
            try {
              const oauth = provider?.auth?.oauth;
              if (!oauth) throw new Error(`Provider ${providerId} has no OAuth handler`);
              const providerObj = { id: providerId, name: providerId, auth: { oauth } };
              for (let i = 0; i < calls; i++) {
                const result = await authResolve.resolveProviderAuth(providerObj, store, authContext, overrides);
                value = result ? JSON.parse(JSON.stringify(result.auth)) : null;
              }
            } catch (e) { error = e instanceof Error ? e.message : String(e); }
            const stored = (await store.read(providerId)) ?? null;
            cases.push({ name, ok: error === null, ...(error !== null ? { error } : { value }), stored: stored === null ? null : JSON.parse(JSON.stringify(stored)), requests });
          }
        } finally {
          globalThis.fetch = realFetch;
          Date.now = realDateNow;
          for (const [k, old] of Object.entries(envBackup)) { if (old === undefined) delete process.env[k]; else process.env[k] = old; }
        }
      } else {
        cases.push({ name, ok: false, error: "unknown kind" });
      }
    }
    result = { cases };
  } else if (probe === "chord") {
    const chord = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/chord/dist/index.js")).href);
    const snapMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/chord/dist/contracts/snapshot.js")).href);
    const deltaMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/chord/dist/delta/index.js")).href);
    const outputMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/chord/dist/output.js")).href);
    const contextMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/chord/dist/context/index.js")).href);
    const languageMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/chord/dist/surfaces/language.js")).href);
    const translationsMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/chord/dist/surfaces/translations.js")).href);
    const formatMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/chord/dist/surfaces/format.js")).href);
    const themesMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/chord/dist/surfaces/themes.js")).href);
    const failureMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/chord/dist/data/failure.js")).href);
    const norm = (v) => JSON.parse(JSON.stringify(v));
    const runTry = (fn) => { try { return { ok: true, value: norm(fn()) }; } catch (e) { return { ok: false, error: e instanceof Error ? e.message : String(e), errorName: e && e.name ? e.name : "Error" }; } };
    const schema = (spec) => spec;
    const members = (spec) => {
      if (spec && typeof spec === "object" && !Array.isArray(spec)) {
        if ("method" in spec) {
          const m = spec.method;
          if (m.args === undefined && m.result === undefined) return chord.method();
          if (m.args === undefined) return chord.method(undefined, schema(m.result));
          if (m.result === undefined) return chord.method(schema(m.args));
          return chord.method(schema(m.args), schema(m.result));
        }
        if ("event" in spec) return chord.event(schema(spec.event));
        if ("keyed" in spec) return chord.keyed(schema(spec.keyed.schema ?? spec.keyed), spec.keyed.key ? chord.hostKind(spec.keyed.key) : undefined);
        if ("followed" in spec) return chord.whileFollowed(schema(spec.followed));
      }
      return schema(spec);
    };
    const cases = [];
    for (const c of input.cases ?? []) {
      const name = c.name ?? "";
      let result;
      const kind = c.kind ?? "";
      if (kind === "schema") {
        result = runTry(() => {
          const snap = c.closed === true ? snapMod.snapshotArguments(c.source, c.path ?? "x") : snapMod.snapshotSchema(c.source, c.path ?? "x");
          return { schema: snap.schema, normal: snap.normal, bytes: snap.bytes };
        });
      } else if (kind === "schemaFp") {
        result = runTry(() => chord.schemaFingerprint(c.source, c.path ?? "x"));
      } else if (kind === "contract") {
        result = runTry(() => {
          const decl = c.declaration ?? {};
          let contract;
          if (c.contractKind === "local") {
            const converted = {};
            for (const [k, v] of Object.entries(decl.members ?? {})) converted[k] = members(v);
            contract = chord.local(c.name ?? "", { version: decl.version, params: decl.params ?? {}, members: converted });
          } else {
            const state = decl.state ? Object.fromEntries(Object.entries(decl.state).map(([k, v]) => [k, ("followed" in v) ? chord.whileFollowed(schema(v.followed)) : schema(v)])) : {};
            const methods = decl.methods ? Object.fromEntries(Object.entries(decl.methods).map(([k, v]) => [k, members(v)])) : {};
            const events = decl.events ? Object.fromEntries(Object.entries(decl.events).map(([k, v]) => [k, schema(v)])) : {};
            contract = chord.remote(c.name ?? "", {
              version: decl.version, params: decl.params ?? {}, hostAddress: () => ({ kind: "h", params: {}, key: "h" }),
              state, methods, events, ticks: decl.ticks ?? {},
            });
          }
          return { kind: contract.kind, name: contract.name, version: contract.version, fingerprint: contract.fingerprint, memberNames: chord.memberNames(contract), ticksOf: chord.ticksOf(contract) };
        });
      } else if (kind === "error") {
        result = runTry(() => {
          const op = c.op ?? "";
          if (op === "invalid") {
            const e = chord.invalid(c.reason ?? "", c.message ?? "", c.details);
            return { name: e.name, isChordError: chord.isChordError(e), code: e.code, reason: e.reason, message: e.message, details: e.details, json: e.toJSON() };
          }
          if (op === "forbidden") {
            const e = chord.forbidden(c.message ?? "", c.details);
            return { name: e.name, isChordError: chord.isChordError(e), code: e.code, reason: e.reason, message: e.message, details: e.details, json: e.toJSON() };
          }
          if (op === "plugin") {
            const e = new chord.PluginError(c.code ?? "", c.message ?? "", c.details);
            return { name: e.name, isChordError: chord.isChordError(e), code: e.code, message: e.message, details: e.details };
          }
          if (op === "openFailure") {
            const thrown = c.thrownKind === "chord" ? chord.invalid(c.reason ?? "args", c.message ?? "") : new Error(c.message ?? "");
            return failureMod.openFailure(thrown, c.label ?? "open");
          }
          throw new Error("unknown error op");
        });
      } else if (kind === "deltaApply") {
        result = runTry(() => deltaMod.applyImmutableBatches(c.target, c.batches ?? []));
      } else if (kind === "deltaMixed") {
        result = runTry(() => {
          const target = c.target;
          const applied = deltaMod.apply(target, c.ops ?? []);
          return { target, result: applied };
        });
      } else if (kind === "deltaCodec") {
        result = runTry(() => {
          const encoder = deltaMod.encoder();
          const decoder = deltaMod.decoder();
          const encoded = [], decoded = [];
          for (const batch of c.batches ?? []) {
            const wire = encoder.encode(batch);
            encoded.push(wire);
            decoded.push(decoder.decode(wire));
          }
          return { encoded, decoded };
        });
      } else if (kind === "pending") {
        result = runTry(() => {
          const pending = new deltaMod.PendingOps();
          const timeline = [];
          for (const step of c.steps ?? []) {
            if ("push" in step) { pending.push(step.push); timeline.push({ size: pending.size }); }
            else if (step.take === true) { const take = pending.take(); timeline.push({ take, size: pending.size }); }
          }
          return timeline;
        });
      } else if (kind === "output") {
        const op = c.op ?? "";
        result = runTry(() => {
          if (op === "sanitize") return outputMod.sanitizeOutput(c.text ?? "");
          if (op === "bytes") return outputMod.utf8ByteLength(c.text ?? "");
          if (op === "bound") { const s = outputMod.boundOutput(c.text ?? "", c.limits); return s; }
          if (op === "buffer") {
            const buffer = new outputMod.OutputBuffer(c.limits);
            const stored = [];
            for (const chunk of c.chunks ?? []) {
              let accepted;
              if (chunk.base64 !== undefined) accepted = buffer.push(new Uint8Array(Buffer.from(chunk.base64, "base64")), chunk.skip);
              else accepted = buffer.push(chunk.text ?? "", chunk.skip);
              stored.push({ accepted, storedBytes: buffer.storedBytes });
            }
            if (c.end === true) buffer.end();
            const snap = buffer.snapshot();
            return { stored, text: snap.text, droppedBytes: snap.droppedBytes, droppedLines: snap.droppedLines };
          }
          throw new Error("unknown output op");
        });
      } else if (kind === "context") {
        result = runTry(() => {
          const key = contextMod.createContextKey(c.description ?? "k");
          const key2 = contextMod.createContextKey("other");
          const ctx = contextMod.withContextValue(key, c.value ?? "", contextMod.BACKGROUND_CONTEXT);
          const nested = contextMod.withContextValue(key2, 42, ctx);
          const noAbort = contextMod.withoutAbortSignal(ctx);
          const { context: cancelCtx, cancel } = contextMod.withCancel(ctx);
          const before = cancelCtx.abortSignal?.aborted === true;
          cancel();
          const after = cancelCtx.abortSignal?.aborted === true;
          const missing = contextMod.createContextKey("missing");
          return {
            background: contextMod.BACKGROUND_CONTEXT.toString(), todo: contextMod.TODO_CONTEXT.toString(),
            ctx: ctx.toString(), nested: nested.toString(),
            value: ctx.value(key), nestedOuter: nested.value(key), nestedInner: nested.value(key2),
            missing: ctx.value(missing) === undefined,
            noAbort: noAbort.toString(), cancelBefore: before, cancelAfter: after,
          };
        });
      } else if (kind === "surface") {
        const op = c.op ?? "";
        result = runTry(() => {
          if (op === "locale") {
            const lang = c.directionTag ? languageMod.createLanguage(translationsMod.canonicalLocale(c.directionTag) ?? c.directionTag, translationsMod.NO_TRANSLATIONS, () => {}) : undefined;
            return {
              canonical: translationsMod.canonicalLocale(c.tag),
              direction: lang ? lang.dir : null,
              matched: languageMod.matchLocale(c.preferred ?? [], c.offered ?? []),
              resolved: languageMod.resolveLocale(c.pick ?? null, c.preferred ?? [], c.offered ?? []),
            };
          }
          if (op === "theme") {
            const out = {};
            if (c.themes) {
              const active = themesMod.activeTheme(c.themes, c.pick ?? { dark: null, light: null }, c.mode ?? "dark");
              out.active = active;
              out.variables = themesMod.themeVariables(active);
            }
            if (c.theme && c.colors) out.colors = c.colors.map((s) => themesMod.terminalColor(c.theme, s.role, s.depth ?? "truecolor", s.layer ?? "fg"));
            return out;
          }
          if (op === "format") {
            const lang = languageMod.createLanguage(c.locale, translationsMod.NO_TRANSLATIONS, () => {});
            return languageMod.inLanguage(lang, () => ({
              number: formatMod.formatNumber(c.number ?? 0),
              time: formatMod.formatTime(c.time ?? 0),
            }));
          }
          throw new Error("unknown surface op");
        });
      } else {
        result = { ok: false, error: "unknown kind", errorName: "Error" };
      }
      cases.push({ name, ...result });
    }
    result = { cases };
  } else if (probe === "apps") {
    const fp = await import(pathToFileURL(resolve(root, ".oracle/pi/apps/p4/src/api/v1/shared/full-paths.ts")).href);
    const p4Files = await import(pathToFileURL(resolve(root, ".oracle/pi/apps/p4/src/files.ts")).href);
    const p4Pipe = await import(pathToFileURL(resolve(root, ".oracle/pi/apps/p4/src/local-pipe.ts")).href);
    const p2Dirs = await import(pathToFileURL(resolve(root, ".oracle/pi/apps/p2/src/runtime/host-dirs.ts")).href);
    const p2Name = await import(pathToFileURL(resolve(root, ".oracle/pi/apps/p2/src/runtime/server-name-file.ts")).href);
    const p2Config = await import(pathToFileURL(resolve(root, ".oracle/pi/apps/p2/src/runtime/config-json.ts")).href);
    const p2Loc = await import(pathToFileURL(resolve(root, ".oracle/pi/apps/p2/src/runtime/location.ts")).href);
    const p2Model = await import(pathToFileURL(resolve(root, ".oracle/pi/apps/p2/src/runtime/default-model.ts")).href);
    const p2Owner = await import(pathToFileURL(resolve(root, ".oracle/pi/apps/p2/src/runtime/owner-link.ts")).href);
    const p2Local = await import(pathToFileURL(resolve(root, ".oracle/pi/apps/p2/src/runtime/local-owner.ts")).href);
    const p2Filter = await import(pathToFileURL(resolve(root, ".oracle/pi/apps/p2/src/hosts/tui-filter.ts")).href);
    const p2Prin = await import(pathToFileURL(resolve(root, ".oracle/pi/apps/p2/src/hosts/principals.ts")).href);
    const norm = (v) => JSON.parse(JSON.stringify(v === undefined ? null : v));
    const runTry = (fn) => { try { return { ok: true, value: norm(fn()) }; } catch (e) { return { ok: false, error: e instanceof Error ? e.message : String(e) }; } };
    const cases = [];
    for (const c of input.cases ?? []) {
      const name = c.name ?? "";
      const kind = c.kind ?? "";
      let result;
      if (kind === "fullPaths") {
        const op = c.op ?? "";
        result = runTry(() => {
          switch (op) {
            case "isFullPath": return fp.isFullPath(c.path ?? "");
            case "pathParts": {
              const p = fp.pathParts(c.path ?? "", c.relative ?? "");
              return p === undefined ? null : { system: p.rules.system, root: p.root, names: p.names };
            }
            case "normalPath": return fp.normalPath(c.path ?? "") ?? null;
            case "resolvedPath": return fp.resolvedPath(c.folder ?? "", c.relative ?? "") ?? null;
            case "appendedPath": return fp.appendedPath(c.folder ?? "", c.relative ?? "") ?? null;
            case "parentPath": return fp.parentPath(c.path ?? "") ?? null;
            case "lastName": return fp.lastName(c.path ?? "");
            case "pathBelow": return fp.pathBelow(c.folder ?? "", c.path ?? "") ?? null;
            case "fromHome": return fp.fromHome(c.path ?? "", c.home ?? "") ?? null;
            case "pathSegments": return fp.pathSegments(c.path ?? "");
            case "segmentsPath": return fp.segmentsPath(c.segments ?? []) ?? null;
            case "fileUrlPath": return fp.fileUrlPath(new URL(c.url));
            case "lastSeparator": return fp.lastSeparator(c.text ?? "", c.folder ?? "");
            default: throw new Error("unknown fullPaths op");
          }
        });
      } else if (kind === "p4") {
        const op = c.op ?? "";
        result = runTry(() => {
          switch (op) {
            case "isPiName": return p4Files.isPiName(c.name);
            case "inOneDirectory": return p4Files.inOneDirectory(c.dir ?? "");
            case "serverLog": return p4Files.serverLog(c.stateDir ?? "");
            case "piDirsOn": return p4Files.piDirsOn(c.platform ?? "linux", c.env ?? {}, c.home ?? "", c.name ?? "default");
            case "pisDirsOn": return p4Files.pisDirsOn(c.platform ?? "linux", c.env ?? {}, c.home ?? "");
            case "pipeOf": return p4Pipe.pipeOf(c.path ?? "");
            case "isNonce": return p4Pipe.isNonce(c.line ?? "");
            case "proofOf": return p4Pipe.proofOf(c.key ?? "", c.nonce ?? "");
            case "isProof": return p4Pipe.isProof(c.line ?? "", c.key ?? "", c.nonce ?? "");
            default: throw new Error("unknown p4 op");
          }
        });
      } else if (kind === "p2") {
        const op = c.op ?? "";
        result = runTry(() => {
          if (op === "hostDirs") {
            const d = c.dataDir ?? "";
            return {
              server: p2Dirs.serverDirectory(d), plugins: p2Dirs.userPluginsDirectory(d),
              session: p2Dirs.sessionDirectory(d, c.id ?? "s1"), store: p2Dirs.hostStore(d),
              files: p2Dirs.hostFiles(d), telemetry: p2Dirs.telemetryStore(d),
            };
          }
          if (op === "serverName") return p2Name.normalizeServerName(c.input ?? "") ?? null;
          if (op === "stripJsonComments") return p2Config.stripJsonComments(c.input ?? "");
          if (op === "stripBom") return p2Config.stripBom(c.input ?? "");
          if (op === "location") {
            const a = c.a ?? {}, b = c.b ?? {};
            return {
              same: p2Loc.sameLocation(a, b), text: p2Loc.locationText(a), shortPath: p2Loc.shortPath(c.path ?? ""),
              isRooted: p2Loc.isRooted(c.path ?? ""), joinPath: p2Loc.joinPath(c.base ?? "", c.rel ?? ""),
              parsed: p2Loc.parseLocation(c.text ?? "", c.envs ?? [], { env: c.fallbackEnv ?? null, ...(c.fallbackCwd !== undefined ? { cwd: c.fallbackCwd } : {}) }),
            };
          }
          if (op === "parseLocation") return p2Loc.parseLocation(c.text ?? "", c.envs ?? [], { env: c.fallbackEnv ?? null, ...(c.fallbackCwd !== undefined ? { cwd: c.fallbackCwd } : {}) });
          if (op === "envDefaultModel") return p2Model.envDefaultModel(c.env ?? {}) ?? null;
          if (op === "ownerOrigin") return p2Owner.ownerOrigin(c.value ?? "").origin;
          if (op === "ownerLinkToken") return p2Owner.ownerLinkToken(c.value ?? "", new URL(c.origin));
          if (op === "localOwnerProof") return p2Local.localOwnerProof(c.key ?? "", c.port ?? 0, c.challenge ?? "");
          if (op === "filter") return p2Filter.filterTerminalOutput(c.input ?? "", c.modes ? new Set(c.modes) : p2Filter.BASE_MODES);
          if (op === "parseAllowedHosts") return p2Prin.parseAllowedHosts(c.value);
          if (op === "principals") {
            const r = c.request ?? {};
            const allowed = c.allowed ?? [];
            const origin = p2Prin.requestOrigin(r, allowed);
            return {
              origin: origin ? { origin: origin.origin, remote: origin.remote, port: origin.port } : null,
              sameOrigin: origin ? p2Prin.sameOrigin(r, origin) : null,
              foreign: p2Prin.foreignBrowserRequest(r),
              crossSiteRead: p2Prin.crossSiteRead(r),
              pageNavigation: p2Prin.pageNavigation(r),
              csp: p2Prin.contentSecurityPolicy(c.nonce ?? "", origin),
            };
          }
          if (op === "csp") return p2Prin.contentSecurityPolicy(c.nonce ?? "", undefined);
          throw new Error("unknown p2 op");
        });
      } else result = { ok: false, error: "unknown kind" };
      cases.push({ name, ...result });
    }
    result = { cases };
  } else if (probe === "durable") {
    const durableMod = await import(pathToFileURL(resolve(root, ".oracle/pi/packages/durable/dist/index.js")).href);
    const storage = new durableMod.MemoryStorage();
    const context = {};
    const results = [];
    const runTry = async (fn) => {
      try { return { ok: true, value: await fn() }; }
      catch (e) { return { ok: false, error: (e && e.name ? e.name : "Error") + ": " + (e && e.message ? e.message : String(e)) }; }
    };
    for (const op of input.ops ?? []) {
      let res;
      try {
        if (op.op === "mintId") res = { ok: true, value: await storage.mintId() };
        else if (op.op === "commit") {
          const received = [];
          const result = await storage.commit(op.batches, (index, seq) => received.push({ index, seq }), context);
          res = { ok: true, value: { kind: result.kind, stored: result.stored, ...(result.refused !== undefined ? { refused: result.refused.message ?? String(result.refused) } : {}), received } };
        } else if (op.op === "conversation") res = await runTry(async () => (await storage.conversation(op.id, context)) ?? null);
        else if (op.op === "scanConversations") res = await runTry(async () => await storage.scanConversations(op.query ?? {}, op.limit, op.cursor, context));
        else if (op.op === "entry") res = await runTry(async () => op.conversationId !== undefined ? ((await storage.entry(op.conversationId, op.id, context)) ?? null) : ((await storage.entry(op.id, context)) ?? null));
        else if (op.op === "scanEntries") res = await runTry(async () => await storage.scanEntries(op.query, op.limit, op.cursor, context));
        else if (op.op === "latestHeadMarker") res = await runTry(async () => (await storage.findLatestHeadMarker(op.conversationId, op.atOrBeforeEntryId, context)) ?? null);
        else if (op.op === "task") res = await runTry(async () => (await storage.task(op.id, context)) ?? null);
        else if (op.op === "scanTasks") res = await runTry(async () => await storage.scanTasks(op.query ?? {}, op.limit, op.cursor, context));
        else if (op.op === "submission") res = await runTry(async () => (await storage.submission(op.id, context)) ?? null);
        else if (op.op === "scanSubmissions") res = await runTry(async () => await storage.scanSubmissions(op.query ?? {}, op.limit, op.cursor, context));
        else if (op.op === "submissionByRequest") res = await runTry(async () => (await storage.submissionByRequest(op.conversationId, op.requestId, context)) ?? null);
        else if (op.op === "findDocument") res = await runTry(async () => (await storage.findDocument(op.address, op.at ?? "current", context)) ?? null);
        else if (op.op === "document") res = await runTry(async () => (await storage.document(op.id, op.at ?? "current", context)) ?? null);
        else if (op.op === "scanDocuments") res = await runTry(async () => await storage.scanDocuments(op.query, op.limit, op.cursor, context));
        else if (op.op === "close") { await storage.close(context); res = { ok: true, value: null }; }
        else res = { ok: false, error: "unknown op" };
      } catch (e) {
        res = { ok: false, error: (e && e.name ? e.name : "Error") + ": " + (e && e.message ? e.message : String(e)) };
      }
      results.push({ name: op.name ?? "", ...JSON.parse(JSON.stringify(res)) });
    }
    result = { results };
  } else {
    throw new Error(`unknown probe: ${probe}`);
  }
  mkdirSync(dirname(resolve(outputPath)), { recursive: true });
  writeFileSync(outputPath, JSON.stringify(result, null, 2), "utf8");
} catch (error) {
  console.error(error instanceof Error ? error.message : String(error));
  process.exit(1);
}
