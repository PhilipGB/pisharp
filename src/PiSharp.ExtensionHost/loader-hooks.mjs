import { existsSync, readFileSync, statSync } from "node:fs";
import { fileURLToPath, pathToFileURL } from "node:url";
import { dirname, extname, resolve as resolvePath } from "node:path";
import { stripTypeScriptTypes } from "node:module";

const here = dirname(fileURLToPath(import.meta.url));
const shim = (name) => pathToFileURL(resolvePath(here, "shims", name)).href;

const ALIASES = {
  "typebox": shim("typebox.mjs"),
  "typebox/compile": shim("typebox-compile.mjs"),
  "typebox/value": shim("typebox-value.mjs"),
  "@sinclair/typebox": shim("typebox.mjs"),
  "@sinclair/typebox/compile": shim("typebox-compile.mjs"),
  "@sinclair/typebox/value": shim("typebox-value.mjs"),
  "@earendil-works/pi-coding-agent": shim("coding-agent.mjs"),
  "@earendil-works/pi-agent-core": shim("agent-core.mjs"),
  "@earendil-works/pi-tui": shim("tui.mjs"),
  "@earendil-works/pi-ai": shim("pi-ai.mjs"),
  "@earendil-works/pi-ai/compat": shim("pi-ai.mjs"),
  "@earendil-works/pi-ai/models": shim("pi-ai.mjs"),
  "@earendil-works/pi-ai/oauth": shim("pi-ai.mjs"),
  "@earendil-works/pi-ai/providers/all": shim("pi-ai.mjs"),
  "@mariozechner/pi-coding-agent": shim("coding-agent.mjs"),
  "@mariozechner/pi-agent-core": shim("agent-core.mjs"),
  "@mariozechner/pi-tui": shim("tui.mjs"),
  "@mariozechner/pi-ai": shim("pi-ai.mjs"),
  "@mariozechner/pi-ai/compat": shim("pi-ai.mjs"),
  "@mariozechner/pi-ai/models": shim("pi-ai.mjs"),
  "@mariozechner/pi-ai/oauth": shim("pi-ai.mjs"),
  "@mariozechner/pi-ai/providers/all": shim("pi-ai.mjs"),
};

function fileCandidates(specifier, parentURL) {
  let base;
  if (specifier.startsWith("file:")) {
    try { base = fileURLToPath(specifier); } catch { return []; }
  } else if (specifier.startsWith("/")) {
    base = specifier;
  } else if (parentURL && parentURL.startsWith("file:")) {
    base = resolvePath(dirname(fileURLToPath(parentURL)), specifier);
  } else {
    return [];
  }
  const candidates = [];
  const tryAdd = (candidate) => { if (!candidates.includes(candidate)) candidates.push(candidate); };
  tryAdd(base);
  if (!existsSync(base) || (existsSync(base) && statSync(base).isFile())) {
    const ext = extname(base);
    if (!ext) {
      for (const suffix of [".ts", ".mts", ".tsx", ".js", ".mjs", ".cjs", ".json"]) tryAdd(base + suffix);
    } else if (ext === ".js" || ext === ".mjs") {
      for (const suffix of [".ts", ".tsx", ".mts"]) {
        tryAdd(base.slice(0, -ext.length) + suffix);
      }
    }
  }
  tryAdd(resolvePath(base, "index.ts"));
  tryAdd(resolvePath(base, "index.tsx"));
  tryAdd(resolvePath(base, "index.js"));
  tryAdd(resolvePath(base, "index.mjs"));
  return candidates.filter((candidate) => existsSync(candidate) && statSync(candidate).isFile());
}

export async function resolve(specifier, context, nextResolve) {
  if (Object.prototype.hasOwnProperty.call(ALIASES, specifier)) {
    return { url: ALIASES[specifier], shortCircuit: true };
  }
  if (specifier.startsWith("./") || specifier.startsWith("../") || specifier.startsWith("/") || specifier.startsWith("file:")) {
    let search = "";
    if (specifier.startsWith("file:") || specifier.startsWith("./") || specifier.startsWith("../") || specifier.startsWith("/")) {
      const q = specifier.indexOf("?");
      if (q >= 0) search = specifier.slice(q);
    }
    const bareSpecifier = search ? specifier.slice(0, -search.length) : specifier;
    const candidates = fileCandidates(bareSpecifier, context.parentURL);
    if (candidates.length > 0) {
      return { url: pathToFileURL(candidates[0]).href + search, shortCircuit: true };
    }
  }
  try {
    return await nextResolve(specifier, context);
  } catch (error) {
    if (specifier.startsWith("@earendil-works/") || specifier.startsWith("@mariozechner/pi-")) {
      const fallback = specifier.startsWith("@earendil-works/pi-ai") || specifier.startsWith("@mariozechner/pi-ai")
        ? ALIASES["@earendil-works/pi-ai"]
        : specifier.includes("tui")
          ? ALIASES["@earendil-works/pi-tui"]
          : specifier.includes("agent-core")
            ? ALIASES["@earendil-works/pi-agent-core"]
            : ALIASES["@earendil-works/pi-coding-agent"];
      return { url: fallback, shortCircuit: true };
    }
    throw error;
  }
}

export async function load(url, context, nextLoad) {
  if (url.startsWith("file:")) {
    let path;
    try { path = fileURLToPath(url); } catch { path = ""; }
    const ext = extname(path).toLowerCase();
    if (ext === ".ts" || ext === ".mts" || ext === ".cts" || ext === ".tsx") {
      const source = readFileSync(path, "utf8");
      let js = source;
      try {
        js = stripTypeScriptTypes(source, { mode: "transform" });
      } catch (error) {
        // JSX in .tsx is not transformed by stripTypeScriptTypes; strip types as best-effort.
        if (ext !== ".tsx") throw error;
        js = stripTypeScriptTypes(source, { mode: "strip" });
      }
      return { format: "module", source: js, shortCircuit: true };
    }
    if (ext === ".js" || ext === ".mjs" || ext === ".jsx") {
      const source = readFileSync(path, "utf8");
      if (ext === ".jsx") {
        return { format: "module", source, shortCircuit: true };
      }
      const looksEsm = /(^|\n)\s*(?:import\s|export\s|export\s*\{|export\s+default\b)/m.test(source);
      if (looksEsm) {
        return { format: "module", source, shortCircuit: true };
      }
    }
  }
  return nextLoad(url, context);
}
