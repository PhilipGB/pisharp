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
  } else {
    throw new Error(`unknown probe: ${probe}`);
  }
  mkdirSync(dirname(resolve(outputPath)), { recursive: true });
  writeFileSync(outputPath, JSON.stringify(result, null, 2), "utf8");
} catch (error) {
  console.error(error instanceof Error ? error.message : String(error));
  process.exit(1);
}
