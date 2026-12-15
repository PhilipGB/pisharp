// Drives the reference RPC mode with a fake session to exercise the extension UI context.
const mod = await import(process.env.RPC_MODE_URL);
const outputGuard = await import(new URL("../../core/output-guard.js", process.env.RPC_MODE_URL).href);
let ui;
const log = [];
const encode = (value) => value === undefined ? { __undef: true } : value;

const session = {
  subscribe() { return () => {}; },
  agent: { subscribe() { return () => {}; } },
  get isIdle() { return true; },
  async bindExtensions(bindings) { ui = bindings.uiContext; },
  async prompt(message, options) {
    options?.preflightResult?.("started");
    const ops = JSON.parse(message);
    for (const step of ops.steps) {
      const args = step.args ?? [];
      const method = step.method;
      const dialogOptions = () => {
        let opts;
        if (step.timeout !== undefined) opts = { ...(opts ?? {}), timeout: step.timeout };
        if (step.abortBefore) {
          const ac = new AbortController();
          ac.abort();
          opts = { ...(opts ?? {}), signal: ac.signal };
        }
        if (step.abortAfterMs !== undefined) {
          const ac = new AbortController();
          setTimeout(() => ac.abort(), step.abortAfterMs);
          opts = { ...(opts ?? {}), signal: ac.signal };
        }
        return opts;
      };
      try {
        switch (method) {
          case "select":
            log.push({ method, result: encode(await ui.select(args[0], args[1] ?? [], dialogOptions())) });
            break;
          case "confirm":
            log.push({ method, result: encode(await ui.confirm(args[0], args[1] ?? "", dialogOptions())) });
            break;
          case "input":
            log.push({ method, result: encode(await ui.input(args[0], args[1], dialogOptions())) });
            break;
          case "editor":
            log.push({ method, result: encode(await ui.editor(args[0], args[1])) });
            break;
          case "notify":
            ui.notify(args[0], args[1]);
            log.push({ method, result: encode(undefined) });
            break;
          case "onTerminalInput": {
            const unsubscribe = ui.onTerminalInput(() => {});
            log.push({ method, result: typeof unsubscribe });
            if (typeof unsubscribe === "function") unsubscribe();
            break;
          }
          case "setStatus":
            ui.setStatus(args[0], args[1]);
            log.push({ method, result: encode(undefined) });
            break;
          case "setWorkingMessage":
            ui.setWorkingMessage(args[0]);
            log.push({ method, result: encode(undefined) });
            break;
          case "setWorkingVisible":
            ui.setWorkingVisible(args[0]);
            log.push({ method, result: encode(undefined) });
            break;
          case "setWorkingIndicator":
            ui.setWorkingIndicator(args[0]);
            log.push({ method, result: encode(undefined) });
            break;
          case "setHiddenThinkingLabel":
            ui.setHiddenThinkingLabel(args[0]);
            log.push({ method, result: encode(undefined) });
            break;
          case "setWidget": {
            const content = step.factory ? () => "x" : args[1];
            ui.setWidget(args[0], content, args[2]);
            log.push({ method, result: encode(undefined) });
            break;
          }
          case "setFooter":
            ui.setFooter(args[0]);
            log.push({ method, result: encode(undefined) });
            break;
          case "setHeader":
            ui.setHeader(args[0]);
            log.push({ method, result: encode(undefined) });
            break;
          case "setTitle":
            ui.setTitle(args[0]);
            log.push({ method, result: encode(undefined) });
            break;
          case "custom":
            log.push({ method, result: encode(await ui.custom(() => ({}))) });
            break;
          case "pasteToEditor":
            ui.pasteToEditor(args[0]);
            log.push({ method, result: encode(undefined) });
            break;
          case "setEditorText":
            ui.setEditorText(args[0]);
            log.push({ method, result: encode(undefined) });
            break;
          case "getEditorText":
            log.push({ method, result: encode(ui.getEditorText()) });
            break;
          case "addAutocompleteProvider":
            ui.addAutocompleteProvider(() => ({}));
            log.push({ method, result: encode(undefined) });
            break;
          case "setEditorComponent":
            ui.setEditorComponent(step.factory ? () => ({}) : undefined);
            log.push({ method, result: encode(undefined) });
            break;
          case "getEditorComponent":
            log.push({ method, result: encode(ui.getEditorComponent()) });
            break;
          case "getAllThemes":
            log.push({ method, result: encode(ui.getAllThemes()) });
            break;
          case "getTheme":
            log.push({ method, result: encode(ui.getTheme(args[0])) });
            break;
          case "setTheme":
            log.push({ method, result: encode(ui.setTheme(args[0])) });
            break;
          case "getToolsExpanded":
            log.push({ method, result: encode(ui.getToolsExpanded()) });
            break;
          case "setToolsExpanded":
            ui.setToolsExpanded(args[0]);
            log.push({ method, result: encode(undefined) });
            break;
          default:
            log.push({ method, error: "unknown method" });
            break;
        }
      } catch (error) {
        log.push({ method, error: error instanceof Error ? error.message : String(error) });
      }
    }
    await outputGuard.flushRawStdout();
    process.stderr.write(JSON.stringify({ type: "probe_result", log }) + "\n");
  },
};

const runtimeHost = {
  session,
  setRebindSession() {},
  async newSession() { return { cancelled: false }; },
  async switchSession() { return { cancelled: false }; },
  async fork() { return { cancelled: false, selectedText: "" }; },
  async dispose() {},
  takeUnreportedDiagnostics() { return []; },
};

await mod.runRpcMode(runtimeHost);
