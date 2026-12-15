"""Portable conformance harness for PiSharp.

Fixtures are generated only from the pinned oracle (built from reference/pi).
The harness runs a scenario in isolated temporary HOME/agent/workspace with a
scripted localhost OpenAI-compatible stub server, records requests and outputs,
normalizes only genuinely nondeterministic values, and diffs against the
oracle-generated expected fixture.
"""
from __future__ import annotations

import base64
import copy
import hashlib
import http.server
import json
import os
import re
import shutil
import socket
import subprocess
import tempfile
import threading
import time
import difflib
from pathlib import Path
from typing import Any

try:
    from compression import zstd as _zstd  # Python 3.14+
except Exception:  # pragma: no cover - optional depending on interpreter
    _zstd = None

ROOT = Path(__file__).resolve().parent.parent
ORACLE_CLI = ROOT / ".oracle" / "pi" / "packages" / "coding-agent" / "dist" / "cli.js"
PORT_DLL = ROOT / "src" / "PiSharp.Cli" / "bin" / "Debug" / "net10.0" / "pi.dll"
PORT_PROJECT = ROOT / "src" / "PiSharp.Cli" / "PiSharp.Cli.csproj"
PROBE_DLL = ROOT / "tests" / "PiSharp.Probe" / "bin" / "Debug" / "net10.0" / "PiSharp.Probe.dll"
ORACLE_PROBE = Path(__file__).resolve().parent / "oracle_probe.mjs"
PACKAGE_DIR = str(ROOT / ".verify" / "pi-package")
FIXTURES = Path(__file__).resolve().parent / "fixtures"


def ensure_package_dir() -> None:
    pkg = Path(PACKAGE_DIR)
    (pkg / "docs").mkdir(parents=True, exist_ok=True)
    (pkg / "examples").mkdir(parents=True, exist_ok=True)
    pj = pkg / "package.json"
    if not pj.exists():
        pj.write_text(json.dumps({"name": "@earendil-works/pi-coding-agent", "version": "1.10.0"}), encoding="utf-8")
    readme = pkg / "README.md"
    if not readme.exists():
        readme.write_text("# pi\n", encoding="utf-8")
    dist = ROOT / ".oracle" / "pi" / "packages" / "coding-agent" / "dist"
    for rel in ("core/export-html", "modes/interactive/theme"):
        src_dir = dist / rel
        dst_dir = pkg / "dist" / rel
        if src_dir.exists() and not dst_dir.exists():
            shutil.copytree(src_dir, dst_dir)


ensure_package_dir()


def build_port() -> None:
    subprocess.run(["dotnet", "build", str(PORT_PROJECT), "-v", "q", "--nologo"], cwd=ROOT, check=True)


class StubServer:
    def __init__(self, responses: list[dict[str, Any]], get_responses: list[dict[str, Any]] | None = None):
        self.responses = responses
        self.get_responses = list(get_responses or [])
        self.get_response_index = 0
        self.requests: list[dict[str, Any]] = []
        self.response_index = 0
        outer = self

        class Handler(http.server.BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, *args):
                pass

            def _record(self, body: bytes | None) -> dict[str, Any]:
                parsed = None
                decoded_body = body
                encoding = (self.headers.get("content-encoding") or "").lower()
                if body and "zstd" in encoding and _zstd is not None:
                    try:
                        decoded_body = _zstd.decompress(body)
                    except Exception:
                        decoded_body = body
                if decoded_body:
                    try:
                        parsed = json.loads(decoded_body.decode("utf-8"))
                    except Exception:
                        parsed = {"__raw__": decoded_body.decode("utf-8", errors="replace")}
                rec = {
                    "method": self.command,
                    "path": self.path,
                    "headers": {k.lower(): v for k, v in self.headers.items()},
                    "body": parsed,
                    "_raw_body": body,
                }
                outer.requests.append(rec)
                return rec

            def _next_response(self) -> dict[str, Any] | None:
                if outer.response_index >= len(outer.responses):
                    return None
                resp = outer.responses[outer.response_index]
                outer.response_index += 1
                return resp

            def do_POST(self):
                length = int(self.headers.get("content-length", "0"))
                body = self.rfile.read(length) if length else b""
                self._record(body)
                resp = self._next_response() or {"status": 500, "json": {"error": {"message": "no scripted response"}}}
                if resp.get("type") == "raw":
                    raw_chunks = resp.get("chunks_base64")
                    if raw_chunks is None:
                        raw = base64.b64decode(resp.get("base64", ""))
                        raw_chunks = [base64.b64encode(raw).decode("ascii")]
                    self.send_response(resp.get("status", 200))
                    for hk, hv in (resp.get("headers") or {}).items():
                        self.send_header(hk, str(hv))
                    self.send_header("Content-Type", resp.get("content_type", "application/octet-stream"))
                    self.send_header("Connection", "close")
                    self.end_headers()
                    delay = resp.get("delay", 0)
                    try:
                        for chunk in raw_chunks:
                            if delay:
                                time.sleep(delay)
                            self.wfile.write(base64.b64decode(chunk))
                            self.wfile.flush()
                    except (BrokenPipeError, ConnectionResetError):
                        pass
                    self.close_connection = True
                elif resp.get("type") == "sse":
                    hd = resp.get("headers_delay", 0)
                    if hd:
                        time.sleep(hd)
                    self.send_response(resp.get("status", 200))
                    for hk, hv in (resp.get("headers") or {}).items():
                        self.send_header(hk, str(hv))
                    self.send_header("Content-Type", "text/event-stream")
                    self.send_header("Cache-Control", "no-cache")
                    self.send_header("Connection", "close")
                    self.end_headers()
                    delay = resp.get("delay", 0.015)
                    try:
                        for chunk in resp.get("chunks", []):
                            if delay:
                                time.sleep(delay)
                            data = chunk if isinstance(chunk, str) else json.dumps(chunk, ensure_ascii=False)
                            if resp.get("sse_event_lines") and isinstance(chunk, dict) and "type" in chunk:
                                self.wfile.write(f"event: {chunk['type']}\ndata: {data}\n\n".encode("utf-8"))
                            else:
                                self.wfile.write(f"data: {data}\n\n".encode("utf-8"))
                            self.wfile.flush()
                        if resp.get("done", True):
                            self.wfile.write(b"data: [DONE]\n\n")
                            self.wfile.flush()
                    except (BrokenPipeError, ConnectionResetError):
                        pass
                    self.close_connection = True
                else:
                    hd = resp.get("headers_delay", 0)
                    if hd:
                        time.sleep(hd)
                    status = resp.get("status", 200)
                    payload = resp.get("json", {})
                    raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
                    self.send_response(status)
                    for hk, hv in (resp.get("headers") or {}).items():
                        self.send_header(hk, str(hv))
                    self.send_header("Content-Type", resp.get("content_type", "application/json"))
                    self.send_header("Content-Length", str(len(raw)))
                    self.send_header("Connection", "close")
                    self.end_headers()
                    self.wfile.write(raw)
                    self.close_connection = True

            def do_GET(self):
                self._record(None)
                # GET requests use their own scripted queue (matched by optional path) and never consume POST responses.
                resp = None
                for idx, candidate in enumerate(outer.get_responses):
                    want_path = candidate.get("path")
                    if want_path is not None and want_path != self.path:
                        continue
                    resp = outer.get_responses.pop(idx)
                    break
                if resp is None:
                    resp = {"status": 404, "json": {"error": "not found"}}
                raw = json.dumps(resp.get("json", {}), ensure_ascii=False).encode("utf-8")
                self.send_response(resp.get("status", 404))
                self.send_header("Content-Type", resp.get("content_type", "application/json"))
                self.send_header("Content-Length", str(len(raw)))
                self.send_header("Connection", "close")
                self.end_headers()
                self.wfile.write(raw)
                self.close_connection = True

        self.server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.port = self.server.server_address[1]
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()

    def close(self):
        self.server.shutdown()
        self.server.server_close()


def make_temp_dir(prefix: str) -> Path:
    base = Path(os.environ.get("PI_CONFORMANCE_TMP_ROOT", "/tmp"))
    base.mkdir(parents=True, exist_ok=True)
    return Path(tempfile.mkdtemp(prefix=prefix, dir=str(base)))


def run_scenario(scenario: dict[str, Any], runner: str, request_delay: float | None = None) -> dict[str, Any]:
    if scenario.get("probe"):
        return run_probe_scenario(scenario, runner)
    if scenario.get("rpc_script"):
        return run_rpc_scenario(scenario, runner, request_delay)
    if scenario.get("steps"):
        return run_multistep_scenario(scenario, runner, request_delay)
    return run_single_scenario(scenario, runner, request_delay)


# --- Normalisation policy -------------------------------------------------
# Only values that are genuinely produced by a process clock, a random
# generator, a temporary path, an ephemeral localhost port, or the runtime
# transport/SDK itself may be rewritten.  Any deterministic field (body,
# message, status, tool output, user-authored header, stack trace, fixed id,
# content-type parameter, content-length, etc.) is compared byte-for-byte.
# Regression tests for every rule live in conformance/tests/test_normalization.py.

_FAUX_API_RE = re.compile(r"^faux:[0-9]+:[a-z0-9]+$")
_FAUX_ID_RE = re.compile(r"(?:deferred|tool):[0-9]+:[a-z0-9]+")

def normalize_faux_probe(value: Any, ctx: NormalizeContext | None = None) -> Any:
    """Faux-provider probe: preserve configured message payloads/timestamps,
    normalise only runtime clocks/durations and generated faux handles."""
    if ctx is None:
        ctx = NormalizeContext()
    normalized = normalize_runtime_tree(value, ctx, _root=True)
    def walk(v: Any) -> Any:
        if isinstance(v, dict):
            out = {}
            api = v.get("api")
            for k, x in v.items():
                if k == "api" and isinstance(x, str) and _FAUX_API_RE.match(x):
                    out[k] = "<FAUX_API>"
                elif (
                    k == "id" and isinstance(x, str) and _FAUX_ID_RE.fullmatch(x)
                    and isinstance(api, str) and api.startswith("faux")
                ):
                    out[k] = x.split(":", 1)[0] + ":<ID>"
                else:
                    out[k] = walk(x)
            return out
        if isinstance(v, list):
            return [walk(x) for x in v]
        return v
    def fix_faux_error_text(v: Any) -> Any:
        if isinstance(v, dict):
            out = {}
            for k, x in v.items():
                if k == "errorMessage" and isinstance(x, str):
                    out[k] = _FAUX_ID_RE.sub(lambda m: m.group(0).split(":", 1)[0] + ":<ID>", x)
                else:
                    out[k] = fix_faux_error_text(x)
            return out
        if isinstance(v, list):
            return [fix_faux_error_text(x) for x in v]
        return v
    return fix_faux_error_text(walk(normalized))

_PROBE_UUID_RE = re.compile(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")
_CODEMODE_HEADER_RE = re.compile(r"(Script (?:completed|failed)\nWall time )\d+(?:\.\d+)?( seconds\nOutput:\n)")

def _normalize_codemode_header(text: str) -> str:
    return _CODEMODE_HEADER_RE.sub(r"\1<WALL_TIME>\2", text)

def _normalize_codemode_content(content: Any) -> Any:
    if not isinstance(content, list):
        return content
    out = []
    for block in content:
        if isinstance(block, dict) and block.get("type") == "text" and isinstance(block.get("text"), str):
            copy = dict(block)
            copy["text"] = _normalize_codemode_header(copy["text"])
            out.append(copy)
        else:
            out.append(block)
    return out

def _normalize_codemode_details(details: Any) -> Any:
    if not isinstance(details, dict) or not isinstance(details.get("calls"), list):
        return details
    copy = dict(details)
    calls = []
    for call in details["calls"]:
        if isinstance(call, dict):
            c = dict(call)
            if isinstance(c.get("durationMs"), (int, float)) and not isinstance(c.get("durationMs"), bool):
                c["durationMs"] = "<DURATION>"
            calls.append(c)
        else:
            calls.append(call)
    copy["calls"] = calls
    return copy
_TELEMETRY_TIME_KEYS = {"startedMs", "endedMs", "timeMs", "intervalMs"}


def normalize_telemetry_probe(value: Any, ctx: NormalizeContext | None = None) -> Any:
    """Normalise telemetry span/metric instrumentation only; attributes are payload."""
    def norm_context(d: dict[str, Any]) -> dict[str, Any]:
        out = {}
        for k, v in d.items():
            if k == "pi-memory-scope" and isinstance(v, str) and UUID_RE.match(v):
                out[k] = "<SESSION_ID>"
            elif isinstance(v, str) and k in ("pi-memory-trace",):
                out[k] = _PROBE_UUID_RE.sub("<UUID>", v)
            elif isinstance(v, (dict, list)):
                out[k] = walk(v)
            else:
                out[k] = v
        return out

    def norm_uuid_string(v: Any) -> Any:
        return _PROBE_UUID_RE.sub("<UUID>", v) if isinstance(v, str) else v

    def walk(v: Any) -> Any:
        if isinstance(v, dict):
            out = {}
            for k, x in v.items():
                if k == "attributes":
                    # Attribute values are user/model telemetry payload.
                    out[k] = x
                elif k in ("context", "parentContext") and isinstance(x, dict):
                    out[k] = norm_context(x)
                elif k == "carrier" and isinstance(x, dict):
                    out[k] = norm_context(x)
                elif k in _TELEMETRY_TIME_KEYS and isinstance(x, (int, float)) and not isinstance(x, bool):
                    out[k] = "<TIME>"
                elif k in ("traceId", "spanId", "parentId"):
                    out[k] = norm_uuid_string(x)
                elif k == "id" and isinstance(x, str) and _PROBE_UUID_RE.search(x):
                    out[k] = norm_uuid_string(x)
                elif k in ("events", "links") and isinstance(x, list):
                    out[k] = [walk(item) for item in x]
                else:
                    out[k] = walk(x)
            return out
        if isinstance(v, list):
            return [walk(x) for x in v]
        return v

    return walk(value)

def normalize_probe_output(probe: str, parsed: Any, ctx: NormalizeContext) -> Any:
    if probe == "telemetry":
        return normalize_telemetry_probe(parsed, ctx)
    if probe == "faux":
        return normalize_faux_probe(parsed, ctx)
    # Probe outputs are structured contracts containing runtime message/session
    # objects; metadata normalisation is limited to recognised runtime envelopes.
    return normalize_runtime_tree(parsed, ctx, _root=True)


def run_probe_scenario(scenario: dict[str, Any], runner: str) -> dict[str, Any]:
    tmp = make_temp_dir("pi-conformance-")
    try:
        home = tmp / "home"; agent = tmp / "agent"; proj = tmp / "proj"
        home.mkdir(); agent.mkdir(); proj.mkdir()
        def repl_str(value: str) -> str:
            return value.replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent)).replace("{TMP}", str(tmp))
        for rel, content in (scenario.get("files") or {}).items():
            path = proj / rel; path.parent.mkdir(parents=True, exist_ok=True)
            if isinstance(content, dict) and "base64" in content: path.write_bytes(base64.b64decode(content["base64"]))
            else: path.write_text(repl_str(str(content)), encoding="utf-8")
        for rel, content in (scenario.get("agent_files") or {}).items():
            path = agent / repl_str(rel); path.parent.mkdir(parents=True, exist_ok=True)
            c = repl_str(str(content)) if isinstance(content, str) else json.dumps(content)
            path.write_text(c, encoding="utf-8")
        for rel, content in (scenario.get("project_pi_files") or {}).items():
            path = proj / ".pi" / rel; path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(repl_str(str(content)), encoding="utf-8")
        input_path = tmp / "probe-input.json"; output_path = tmp / "probe-output.json"
        input_path.write_text(json.dumps(scenario.get("probe_input") or {}, ensure_ascii=False), encoding="utf-8")
        env = {"PATH": str(ROOT / "tools" / "bin") + os.pathsep + os.environ.get("PATH", "/usr/bin:/bin"),
               "HOME": str(home), "PI_CODING_AGENT_DIR": str(agent), "PI_OFFLINE": "1",
               "PI_SKIP_VERSION_CHECK": "1", "PI_PACKAGE_DIR": PACKAGE_DIR,
               "LANG": "C.UTF-8", "LC_ALL": "C.UTF-8", "TZ": "UTC"}
        for k, v in (scenario.get("env") or {}).items(): env[k] = repl_str(str(v))
        if runner == "oracle":
            cmd = ["node", str(ORACLE_PROBE), scenario["probe"], str(input_path), str(output_path)]
        else:
            cmd = ["dotnet", str(PROBE_DLL), scenario["probe"], str(input_path), str(output_path)]
        ctx = make_normalize_context(scenario, str(tmp), str(proj), str(agent))
        started = _now_ms()
        p = subprocess.run(cmd, cwd=str(proj), env=env, capture_output=True, text=True, timeout=scenario.get("timeout", 30))
        ended = _now_ms()
        ctx.set_runtime_window(started, ended)
        ctx.note_generated_files(agent)
        out: dict[str, Any] = {"exit_code": p.returncode,
                               "stderr": ctx.finalize_string(p.stderr)}
        if output_path.exists():
            parsed = json.loads(output_path.read_text(encoding="utf-8"))
            probe_name = scenario["probe"]
            if isinstance(parsed, dict) and isinstance(parsed.get("records"), list):
                parsed["records"] = normalize_records(parsed["records"], scenario, ctx)
                for k, v in list(parsed.items()):
                    if k != "records":
                        parsed[k] = normalize_probe_output(probe_name, v, ctx)
            else:
                parsed = normalize_probe_output(probe_name, parsed, ctx)
            out["output"] = ctx.finalize(parsed)
        return out
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def run_rpc_scenario(scenario: dict[str, Any], runner: str, request_delay: float | None = None) -> dict[str, Any]:
    import queue
    tmp = make_temp_dir("pi-conformance-")
    server = None
    try:
        home = tmp / "home"; agent = tmp / "agent"; proj = tmp / "proj"
        home.mkdir(); agent.mkdir(); proj.mkdir()
        for rel, content in (scenario.get("files") or {}).items():
            path = proj / rel; path.parent.mkdir(parents=True, exist_ok=True)
            if isinstance(content, dict) and "base64" in content: path.write_bytes(base64.b64decode(content["base64"]))
            else: path.write_text(str(content), encoding="utf-8")
        responses = copy.deepcopy(scenario.get("responses", []))
        if request_delay is not None:
            for r in responses:
                if r.get("type") == "sse": r["delay"] = request_delay
        server = StubServer(responses, copy.deepcopy(scenario.get("get_responses")))
        base_url = f"http://127.0.0.1:{server.port}/v1"
        models_cfg = scenario.get("models_json") or {"providers": {"stub": {"baseUrl": "{BASE_URL}", "api": "openai-completions", "apiKey": "sk-test", "models": [{"id": "test-model", "name": "Test Model", "reasoning": False, "input": ["text"], "contextWindow": 32000, "maxTokens": 4096, "cost": {"input": 0, "output": 0, "cacheRead": 0, "cacheWrite": 0}}]}}}
        (agent / "models.json").write_text(json.dumps(models_cfg).replace("{BASE_URL_ROOT}", f"http://127.0.0.1:{server.port}").replace("{BASE_URL}", base_url), encoding="utf-8")
        for rel, content in (scenario.get("agent_files") or {}).items():
            r2 = rel.replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent))
            path = agent / r2; path.parent.mkdir(parents=True, exist_ok=True)
            c2 = str(content).replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent)) if isinstance(content, str) else json.dumps(content)
            path.write_text(c2, encoding="utf-8")
        for rel, content in (scenario.get("project_pi_files") or {}).items():
            path = proj / ".pi" / rel; path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(str(content).replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent)), encoding="utf-8")
        def repl(x: Any) -> Any:
            if isinstance(x, dict): return {k: repl(v) for k, v in x.items()}
            if isinstance(x, list): return [repl(v) for v in x]
            if isinstance(x, str): return x.replace("{PORT}", str(server.port)).replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent))
            return x
        args = [repl(a) for a in scenario.get("args", [])]
        rg_bin = _pin_rg_order(tmp)
        path_entries = [str(rg_bin), str(ROOT / "tools" / "bin"), os.environ.get("PATH", "/usr/bin:/bin")]
        env = {"PATH": os.pathsep.join(path_entries), "HOME": str(home), "PI_CODING_AGENT_DIR": str(agent), "PI_OFFLINE": "1", "PI_SKIP_VERSION_CHECK": "1", "PI_PACKAGE_DIR": PACKAGE_DIR, "LANG": "C.UTF-8", "LC_ALL": "C.UTF-8", "TZ": "UTC"}
        for k, v in (scenario.get("env") or {}).items(): env[k] = repl(v)
        if runner == "oracle": cmd = ["node", str(ORACLE_CLI)] + args
        else: cmd = ["dotnet", str(PORT_DLL)] + args
        ctx = make_normalize_context(scenario, str(tmp), str(proj), str(agent), server.port)
        err_path = tmp / "stderr.txt"
        started = _now_ms()
        with open(err_path, "wb") as fe:
            proc = subprocess.Popen(cmd, cwd=str(proj), env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=fe)
        lines_q: "queue.Queue[str | None]" = queue.Queue()
        def reader():
            assert proc.stdout is not None
            buf = b""
            while True:
                chunk = proc.stdout.read(1)
                if not chunk:
                    if buf:
                        lines_q.put(buf.decode("utf-8", errors="replace"))
                    lines_q.put(None)
                    break
                if chunk == b"\n":
                    lines_q.put(buf.decode("utf-8", errors="replace").rstrip("\r"))
                    buf = b""
                else:
                    buf += chunk
        threading.Thread(target=reader, daemon=True).start()
        records: list[Any] = []
        ui_responses = copy.deepcopy(scenario.get("ui_responses", []))
        def maybe_respond_ui(rec: Any) -> None:
            if not isinstance(rec, dict) or rec.get("type") != "extension_ui_request":
                return
            for idx, entry in enumerate(ui_responses):
                if not isinstance(entry, dict):
                    continue
                if entry.get("method") not in (None, rec.get("method")):
                    continue
                response = {"type": "extension_ui_response", "id": rec.get("id")}
                response.update(entry.get("response") or {})
                assert proc.stdin is not None
                proc.stdin.write((json.dumps(response, ensure_ascii=False) + "\n").encode("utf-8"))
                proc.stdin.flush()
                ui_responses.pop(idx)
                break
        def matches(rec: Any, cond: Any) -> bool:
            if isinstance(cond, list):
                return any(matches(rec, c) for c in cond)
            if not isinstance(rec, dict) or not isinstance(cond, dict):
                return False
            for k, v in cond.items():
                if k not in rec: return False
                if isinstance(v, dict):
                    if not matches(rec[k], v): return False
                elif rec[k] != v: return False
            return True
        for item in scenario["rpc_script"]:
            if "sleep" in item:
                import time as _time
                _time.sleep(float(item["sleep"]))
            if "wait_file" in item:
                import time as _time
                deadline = _time.time() + scenario.get("timeout", 30)
                target = proj / item["wait_file"]
                while not target.exists():
                    if _time.time() > deadline:
                        raise RuntimeError(f"timed out waiting for file {item['wait_file']}")
                    _time.sleep(0.01)
            if "send" in item:
                assert proc.stdin is not None
                proc.stdin.write((json.dumps(repl(item["send"]), ensure_ascii=False) + "\n").encode("utf-8"))
                proc.stdin.flush()
            elif "send_raw" in item:
                assert proc.stdin is not None
                proc.stdin.write((item["send_raw"] + "\n").encode("utf-8"))
                proc.stdin.flush()
            until = item.get("until")
            if until is not None:
                while True:
                    try:
                        line = lines_q.get(timeout=scenario.get("timeout", 30))
                    except queue.Empty:
                        raise RuntimeError(f"timed out waiting for {until}; got {records}")
                    if line is None:
                        raise RuntimeError(f"process exited waiting for {until}")
                    try:
                        parsed = json.loads(line)
                    except Exception:
                        parsed = {"__unparsed__": line}
                    records.append(parsed)
                    maybe_respond_ui(parsed)
                    if matches(parsed, until):
                        break
        if proc.stdin is not None:
            proc.stdin.close()
        # Drain remaining stdout until EOF.
        while True:
            try:
                line = lines_q.get(timeout=scenario.get("timeout", 30))
            except queue.Empty:
                break
            if line is None: break
            try: parsed = json.loads(line)
            except Exception: parsed = {"__unparsed__": line}
            records.append(parsed)
            maybe_respond_ui(parsed)
        try:
            proc.wait(timeout=scenario.get("timeout", 30))
        except subprocess.TimeoutExpired:
            proc.kill(); proc.wait()
        out = {"exit_code": proc.returncode, "stdout": "\n".join(json.dumps(r, ensure_ascii=False) for r in records) + "\n", "stderr": err_path.read_text(encoding="utf-8", errors="replace"), "requests": server.requests, "session_files": {}, "files": {}}
        if agent.exists():
            for f in sorted(agent.rglob("*.jsonl")):
                out["session_files"][str(f.relative_to(agent))] = f.read_text(encoding="utf-8")
        for f in sorted(proj.rglob("*")):
            if f.is_file():
                rel = str(f.relative_to(proj))
                try: out["files"][rel] = f.read_text(encoding="utf-8")
                except UnicodeDecodeError: out["files"][rel] = {"base64": base64.b64encode(f.read_bytes()).decode()}
        ended = _now_ms()
        ctx.set_runtime_window(started, ended)
        ctx.note_generated_files(agent)
        norm = normalize_run(out, {"args": ["--mode", "json"]}, str(tmp), str(proj), str(agent), ctx)
        return norm
    finally:
        if server: server.close()
        shutil.rmtree(tmp, ignore_errors=True)


def run_multistep_scenario(scenario: dict[str, Any], runner: str, request_delay: float | None = None) -> dict[str, Any]:
    tmp = make_temp_dir("pi-conformance-")
    results = []
    server = None
    try:
        home = tmp / "home"; agent = tmp / "agent"; proj = tmp / "proj"
        home.mkdir(); agent.mkdir(); proj.mkdir()
        all_responses = []
        for step in scenario["steps"]:
            for r in copy.deepcopy(step.get("responses", [])):
                if request_delay is not None and r.get("type") == "sse": r["delay"] = request_delay
                all_responses.append(r)
        server = StubServer(all_responses, copy.deepcopy(scenario.get("get_responses")))
        base_url = f"http://127.0.0.1:{server.port}/v1"
        base_root = f"http://127.0.0.1:{server.port}"
        def repl(x: Any) -> Any:
            if isinstance(x, dict): return {k: repl(v) for k, v in x.items()}
            if isinstance(x, list): return [repl(v) for v in x]
            if isinstance(x, str):
                return x.replace("{BASE_URL_ROOT}", base_root).replace("{BASE_URL}", base_url).replace("{PORT}", str(server.port)).replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent))
            return x
        server.get_responses = repl(server.get_responses)
        server.responses = repl(server.responses)
        for rel, content in (scenario.get("files") or {}).items():
            path = proj / rel; path.parent.mkdir(parents=True, exist_ok=True)
            if isinstance(content, dict) and "base64" in content: path.write_bytes(base64.b64decode(content["base64"]))
            else: path.write_text(repl(str(content)), encoding="utf-8")
        for rel, content in (scenario.get("agent_files") or {}).items():
            r = rel.replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent))
            path = agent / r; path.parent.mkdir(parents=True, exist_ok=True)
            c = repl(content if isinstance(content, str) else json.dumps(content))
            path.write_text(c, encoding="utf-8")
        for rel, content in (scenario.get("project_pi_files") or {}).items():
            path = proj / ".pi" / rel; path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(repl(str(content)), encoding="utf-8")
        models_cfg = scenario.get("models_json")
        if models_cfg is None:
            models_cfg = {"providers": {"stub": {"baseUrl": "{BASE_URL}", "api": "openai-completions", "apiKey": "sk-test", "models": [{"id": "test-model", "name": "Test Model", "reasoning": False, "input": ["text"], "contextWindow": 32000, "maxTokens": 4096, "cost": {"input": 0, "output": 0, "cacheRead": 0, "cacheWrite": 0}}]}}}
        (agent / "models.json").write_text(json.dumps(repl(models_cfg)), encoding="utf-8")
        ctx = make_normalize_context(scenario, str(tmp), str(proj), str(agent), server.port)
        scenario_started = _now_ms()
        rg_bin = _pin_rg_order(tmp)
        for step in scenario["steps"]:
            args = [repl(a) for a in step.get("args", [])]
            env = {"PATH": os.pathsep.join([str(rg_bin), str(ROOT / "tools" / "bin"), os.environ.get("PATH", "/usr/bin:/bin")]), "HOME": str(home), "PI_CODING_AGENT_DIR": str(agent), "PI_OFFLINE": "1", "PI_SKIP_VERSION_CHECK": "1", "PI_PACKAGE_DIR": PACKAGE_DIR, "LANG": "C.UTF-8", "LC_ALL": "C.UTF-8", "TZ": "UTC"}
            for k, v in (scenario.get("env") or {}).items(): env[k] = repl(v)
            for k, v in (step.get("env") or {}).items(): env[k] = repl(v)
            if runner == "oracle": cmd = ["node", str(ORACLE_CLI)] + args
            else: cmd = ["dotnet", str(PORT_DLL)] + args
            stdin_data = step.get("stdin")
            out_path = tmp / f"stdout-{len(results)}.txt"; err_path = tmp / f"stderr-{len(results)}.txt"
            kw: dict[str, Any] = {}
            if stdin_data is not None: kw["input"] = stdin_data.encode() if isinstance(stdin_data, str) else stdin_data
            req_start = len(server.requests)
            with open(out_path, "wb") as fo, open(err_path, "wb") as fe:
                p = subprocess.run(cmd, cwd=str(proj), env=env, stdout=fo, stderr=fe, timeout=scenario.get("timeout", 30), **kw)
            ended = _now_ms()
            ctx.set_runtime_window(scenario_started, ended)
            ctx.note_generated_files(agent)
            out = {"exit_code": p.returncode, "stdout": out_path.read_text(encoding="utf-8", errors="replace"), "stderr": err_path.read_text(encoding="utf-8", errors="replace"), "requests": server.requests[req_start:], "session_files": {}, "files": {}}
            if scenario.get("agent_files_snapshot"):
                out["agent_files"] = {}
                for rel in scenario["agent_files_snapshot"]:
                    ap = agent / rel
                    out["agent_files"][rel] = ap.read_text(encoding="utf-8") if ap.exists() else None
            if agent.exists():
                for f in sorted(agent.rglob("*.jsonl")):
                    out["session_files"][str(f.relative_to(agent))] = f.read_text(encoding="utf-8")
            for f in sorted(proj.rglob("*")):
                if f.is_file():
                    rel = str(f.relative_to(proj))
                    try: out["files"][rel] = f.read_text(encoding="utf-8")
                    except UnicodeDecodeError: out["files"][rel] = {"base64": base64.b64encode(f.read_bytes()).decode()}
            step_scenario = dict(scenario); step_scenario["args"] = step.get("args", [])
            results.append(normalize_run(out, step_scenario, str(tmp), str(proj), str(agent), ctx))
        return {"steps": results}
    finally:
        if server: server.close()
        shutil.rmtree(tmp, ignore_errors=True)


def run_single_scenario(scenario: dict[str, Any], runner: str, request_delay: float | None = None) -> dict[str, Any]:
    tmp = make_temp_dir("pi-conformance-")
    try:
        home = tmp / "home"
        agent = tmp / "agent"
        proj = tmp / "proj"
        home.mkdir()
        agent.mkdir()
        proj.mkdir()

        responses = copy.deepcopy(scenario.get("responses", []))
        if request_delay is not None:
            for r in responses:
                if r.get("type") == "sse":
                    r["delay"] = request_delay
        server = StubServer(responses, copy.deepcopy(scenario.get("get_responses")))
        try:
            base_url = f"http://127.0.0.1:{server.port}/v1"
            base_root = f"http://127.0.0.1:{server.port}"
            def _repl(value):
                if isinstance(value, dict): return {k: _repl(v) for k, v in value.items()}
                if isinstance(value, list): return [_repl(v) for v in value]
                if isinstance(value, str):
                    return value.replace("{BASE_URL_ROOT}", base_root).replace("{BASE_URL}", base_url).replace("{PORT}", str(server.port)).replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent))
                return value
            # Base setup: workspace files.
            for rel, content in (scenario.get("files") or {}).items():
                path = proj / rel.replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent))
                path.parent.mkdir(parents=True, exist_ok=True)
                if isinstance(content, dict) and "base64" in content:
                    path.write_bytes(base64.b64decode(content["base64"]))
                else:
                    path.write_text(_repl(str(content)), encoding="utf-8")
            # Agent files (settings, skills, prompts, auth etc).
            for rel, content in (scenario.get("agent_files") or {}).items():
                r = rel.replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent))
                path = agent / r
                path.parent.mkdir(parents=True, exist_ok=True)
                c = _repl(content if isinstance(content, str) else json.dumps(content))
                path.write_text(c, encoding="utf-8")
            # Project .pi files.
            for rel, content in (scenario.get("project_pi_files") or {}).items():
                path = proj / ".pi" / rel
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text(_repl(str(content)), encoding="utf-8")
            # models.json: provided verbatim (with {BASE_URL}) or default stub model.
            models_cfg = scenario.get("models_json")
            if models_cfg is None:
                models_cfg = {
                    "providers": {
                        "stub": {
                            "baseUrl": "{BASE_URL}",
                            "api": "openai-completions",
                            "apiKey": "sk-test",
                            "models": [
                                {
                                    "id": "test-model",
                                    "name": "Test Model",
                                    "reasoning": False,
                                    "input": ["text"],
                                    "contextWindow": 32000,
                                    "maxTokens": 4096,
                                    "cost": {"input": 0, "output": 0, "cacheRead": 0, "cacheWrite": 0},
                                }
                            ],
                        }
                    }
                }
            models_json = json.dumps(models_cfg).replace("{BASE_URL_ROOT}", f"http://127.0.0.1:{server.port}").replace("{BASE_URL}", base_url)
            (agent / "models.json").write_text(models_json, encoding="utf-8")

            server.responses = _repl(server.responses)
            server.get_responses = _repl(server.get_responses)
            args = [str(a).replace("{PORT}", str(server.port)).replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent)) for a in scenario.get("args", [])]
            rg_bin = _pin_rg_order(tmp)
            env = {
                "PATH": os.pathsep.join([str(rg_bin), str(ROOT / "tools" / "bin"), os.environ.get("PATH", "/usr/bin:/bin")]),
                "HOME": str(home),
                "PI_CODING_AGENT_DIR": str(agent),
                "PI_OFFLINE": "1",
                "PI_SKIP_VERSION_CHECK": "1",
                "PI_PACKAGE_DIR": PACKAGE_DIR,
                "LANG": "C.UTF-8",
                "LC_ALL": "C.UTF-8",
                "TZ": "UTC",
            }
            for k, v in (scenario.get("env") or {}).items():
                env[k] = str(v).replace("{PORT}", str(server.port)).replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent))
            if runner == "oracle":
                cmd = ["node", str(ORACLE_CLI)] + args
            else:
                cmd = ["dotnet", str(PORT_DLL)] + args
            stdin_data = scenario.get("stdin")
            out_path = tmp / "stdout.txt"
            err_path = tmp / "stderr.txt"
            kw: dict[str, Any] = {}
            if stdin_data is not None:
                kw["input"] = stdin_data.encode() if isinstance(stdin_data, str) else stdin_data
            ctx = make_normalize_context(scenario, str(tmp), str(proj), str(agent), server.port)
            started = _now_ms()
            with open(out_path, "wb") as fo, open(err_path, "wb") as fe:
                p = subprocess.run(
                    cmd,
                    cwd=str(proj),
                    env=env,
                    stdout=fo,
                    stderr=fe,
                    timeout=scenario.get("timeout", 30),
                    **kw,
                )
            ended = _now_ms()
            ctx.set_runtime_window(started, ended)
            ctx.note_generated_files(agent)
            out = {
                "exit_code": p.returncode,
                "stdout": out_path.read_text(encoding="utf-8", errors="replace"),
                "stderr": err_path.read_text(encoding="utf-8", errors="replace"),
                "requests": server.requests,
                "session_files": {},
                "files": {},
            }
            if scenario.get("agent_files_snapshot"):
                out["agent_files"] = {}
                for rel in scenario["agent_files_snapshot"]:
                    ap = agent / rel
                    out["agent_files"][rel] = ap.read_text(encoding="utf-8") if ap.exists() else None
            if agent.exists():
                for f in sorted(agent.rglob("*.jsonl")):
                    rel = str(f.relative_to(agent))
                    out["session_files"][rel] = f.read_text(encoding="utf-8")
            # Workspace file snapshot (non-.pi or original files).
            for f in sorted(proj.rglob("*")):
                if not f.is_file():
                    continue
                rel = str(f.relative_to(proj))
                if rel.startswith(".pi/") and rel not in (scenario.get("project_pi_files") or {}):
                    continue
                try:
                    out["files"][rel] = f.read_text(encoding="utf-8")
                except UnicodeDecodeError:
                    out["files"][rel] = {"base64": base64.b64encode(f.read_bytes()).decode()}
            return normalize_run(out, scenario, str(tmp), str(proj), str(agent), ctx)
        finally:
            server.close()
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


ISO_RE = re.compile(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$")
HEX8_RE = re.compile(r"^[0-9a-f]{8}$")
UUID_RE = re.compile(r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")

# Structural classification constants.  Normalisation is applied only to
# objects at known runtime envelope positions; values nested inside user,
# model or tool payloads (content, details, arguments, results, etc.) are
# never rewritten by generic key-name patterns.
PI_MESSAGE_ROLES = {
    "system", "developer", "user", "assistant", "tool", "toolResult",
    "bashExecution", "custom", "compactionSummary", "branchSummary",
    "hookMessage", "model",
}
SESSION_ENTRY_TYPES = {
    "session", "message", "model_change", "thinking_level_change", "usage",
    "compaction", "branch_summary", "custom", "custom_message", "context_edit",
    "label", "session_info",
}
SESSION_ID_REF_KEYS = {"parentId", "targetId", "firstKeptEntryId", "fromId", "leafId", "entryId"}
PAYLOAD_KEYS = {
    "content", "details", "arguments", "args", "input", "text", "summary",
    "prompt", "systemPrompt", "custom", "data", "partialResult", "structuredContent",
    "output", "stack", "sections",
}
EVENT_RECORD_TYPES = {
    "message_start", "message_update", "message_end", "turn_start", "turn_end",
    "agent_start", "agent_end", "agent_settled", "tool_execution_start",
    "tool_execution_update", "tool_execution_end", "queue_update", "response",
    "entry_appended", "auto_retry_start", "auto_retry_end", "compaction_start",
    "compaction_end", "bash_execution_update", "session_info_changed",
    "summarization_retry_scheduled", "summarization_retry_attempt_start",
    "summarization_retry_finished", "extension_error", "session_compact_failed",
    "session_before_switch", "session_before_fork", "session_before_compact",
    "session_before_tree", "session_tree", "session_compact", "input",
    "user_bash", "model_select", "thinking_level_select", "tool_call", "tool_result",
    "session_start", "session_shutdown", "resources_discover", "before_agent_start",
    "prepare_request", "finish_turn", "prepare_next_turn", "extension_ui_request",
}
SESSION_ID_HEADER_NAMES = {
    "session-id", "session_id", "x-client-request-id", "x-affinity",
    "x-session-affinity", "x-session-id", "x-opencode-session",
}
# Headers injected by Node's fetch/undici or vendor HTTP SDKs (not authored by Pi).
RUNTIME_IGNORED_HEADERS = {
    "connection", "accept-encoding", "accept-language", "sec-fetch-mode",
    "x-stainless-arch", "x-stainless-lang", "x-stainless-os",
    "x-stainless-package-version", "x-stainless-retry-count",
    "x-stainless-runtime", "x-stainless-runtime-version", "x-stainless-timeout",
}
STACK_TRACE_RE = re.compile(r"(?:^|\n)\s*at\s+\S+\s*\(?")
TEMPFILE_RE = re.compile(r"^pi-(?:bash|powershell|output)-([0-9a-f]{16})\.log$")


STACK_TRACE_RE = re.compile(r"(?:^|\n)\s*at\s+\S+\s*\(?")


def _looks_like_stack_trace(value: str) -> bool:
    return bool(STACK_TRACE_RE.search(value))


def _now_ms() -> int:
    return int(time.time() * 1000)


def _parse_iso_ms(value: str) -> int | None:
    if not ISO_RE.match(value):
        return None
    from datetime import datetime, timezone
    try:
        return int(datetime.strptime(value, "%Y-%m-%dT%H:%M:%S.%fZ").replace(tzinfo=timezone.utc).timestamp() * 1000)
    except ValueError:
        return None


def _collect_explicit_session_ids(scenario: dict[str, Any] | None) -> set[str]:
    """Collect session ids explicitly supplied by the scenario (never normalise them)."""
    ids: set[str] = set()
    if not isinstance(scenario, dict):
        return ids

    def add(value: Any) -> None:
        if isinstance(value, str) and UUID_RE.match(value):
            ids.add(value)

    def scan_args(args: Any) -> None:
        if not isinstance(args, list):
            return
        for idx, arg in enumerate(args[:-1]):
            if arg in ("--session-id", "--session"):
                add(args[idx + 1])

    scan_args(scenario.get("args"))
    for step in scenario.get("steps") or []:
        if isinstance(step, dict):
            scan_args(step.get("args"))
    for key in ("env",):
        env = scenario.get(key)
        if isinstance(env, dict):
            for k, v in env.items():
                if "SESSION" in str(k).upper():
                    add(v)
    for step in scenario.get("steps") or []:
        if isinstance(step, dict) and isinstance(step.get("env"), dict):
            for k, v in step["env"].items():
                if "SESSION" in str(k).upper():
                    add(v)

    def scan_probe_input(value: Any) -> None:
        if isinstance(value, dict):
            for k, v in value.items():
                if k in ("sessionId", "session_id"):
                    add(v)
                scan_probe_input(v)
        elif isinstance(value, list):
            for item in value:
                scan_probe_input(item)

    scan_probe_input(scenario.get("probe_input"))

    def scan_session_text(text: Any) -> None:
        if not isinstance(text, str):
            return
        for line in text.splitlines():
            line = line.strip()
            if not line.startswith("{"):
                continue
            try:
                obj = json.loads(line)
            except Exception:
                continue
            if isinstance(obj, dict) and obj.get("type") == "session" and isinstance(obj.get("id"), str):
                add(obj["id"])

    for field in ("files", "agent_files", "project_pi_files"):
        files = scenario.get(field)
        if isinstance(files, dict):
            for content in files.values():
                scan_session_text(content)
    # A single JSON object file may also be a session fixture (non-JSONL).
    for field in ("files", "agent_files"):
        files = scenario.get(field)
        if isinstance(files, dict):
            for content in files.values():
                if isinstance(content, str) and '"type"' in content and '"session"' in content:
                    try:
                        obj = json.loads(content)
                    except Exception:
                        continue
                    if isinstance(obj, dict) and obj.get("type") == "session":
                        add(obj.get("id"))
    return ids


class NormalizeContext:
    """Runtime values observed for one scenario execution.

    Only values that are genuinely produced by the running process may be
    canonicalised.  The runtime clock window gates timestamp normalisation so
    deterministic timestamps in model payloads (fixed fixture times, future
    sentinels, etc.) remain comparable.
    """

    def __init__(
        self,
        scenario: dict[str, Any] | None = None,
        tmp: str | None = None,
        proj: str | None = None,
        agent: str | None = None,
        port: int | str | None = None,
        runtime_window: tuple[int, int] | None = None,
        generated_session_files: set[str] | None = None,
        generated_bash_logs: set[str] | None = None,
        explicit_session_ids: set[str] | None = None,
        preexisting_session_files: set[str] | None = None,
    ):
        self.scenario = scenario
        self.preexisting_session_files = set(preexisting_session_files or ())
        self.tmp = tmp
        self.proj = proj
        self.agent = agent
        self.port = str(port) if port is not None else None
        now = _now_ms()
        self.runtime_window = runtime_window or (now - 10000, now + 10000)
        self.generated_session_files = set(generated_session_files or ())
        self.generated_bash_logs = set(generated_bash_logs or ())
        self.explicit_session_ids = set(explicit_session_ids or ()) | _collect_explicit_session_ids(scenario)
        self.id_map: dict[str, str] = {}

    def clone_fresh_ids(self) -> "NormalizeContext":
        return NormalizeContext(
            scenario=self.scenario,
            tmp=self.tmp,
            proj=self.proj,
            agent=self.agent,
            port=self.port,
            runtime_window=self.runtime_window,
            generated_session_files=self.generated_session_files,
            generated_bash_logs=self.generated_bash_logs,
            explicit_session_ids=self.explicit_session_ids,
            preexisting_session_files=self.preexisting_session_files,
        )

    def set_runtime_window(self, start_ms: int, end_ms: int) -> None:
        # Allow a small margin for clocks read just before/after the child.
        self.runtime_window = (start_ms - 5000, end_ms + 5000)

    def note_generated_files(self, agent_dir: Path, tmp_dir: Path | None = None) -> None:
        if agent_dir.exists():
            for path in agent_dir.rglob("*.jsonl"):
                if path.is_file() and path.name not in self.preexisting_session_files:
                    self.generated_session_files.add(path.name)
        roots = {Path("/tmp")}
        if self.tmp:
            roots.add(Path(self.tmp))
        if tmp_dir is not None:
            roots.add(tmp_dir)
        for root in roots:
            try:
                for path in root.iterdir():
                    m = TEMPFILE_RE.match(path.name)
                    if m and path.is_file():
                        self.generated_bash_logs.add(path.name)
            except OSError:
                pass

    def replace_runtime_port(self, text: str) -> str:
        if not self.port:
            return text
        return text.replace(f"127.0.0.1:{self.port}", "127.0.0.1:<PORT>")

    def finalize_string(self, text: str) -> str:
        s = text
        if self.proj:
            s = s.replace(self.proj, "<PROJ>")
        if self.agent:
            s = s.replace(self.agent, "<AGENT>")
        if self.tmp:
            s = s.replace(self.tmp, "<TMP>")
        if PACKAGE_DIR:
            s = s.replace(PACKAGE_DIR, "<PACKAGE>")
        if self.proj:
            encoded = "--" + self.proj.strip("/").replace("/", "-") + "--"
            s = s.replace(encoded + "/", "")
        for name in sorted(self.generated_session_files, key=len, reverse=True):
            if name:
                s = s.replace(name, "<SESSION_FILE>.jsonl")
        for name in sorted(self.generated_bash_logs, key=len, reverse=True):
            if name:
                s = s.replace(name, "pi-bash-<RANDOM>.log")
        s = re.sub(r"pi-codemode-[0-9a-f]{16}\.(txt|png|jpg|gif|webp)", r"pi-codemode-<RANDOM>.\1", s)
        return s

    def finalize(self, value: Any) -> Any:
        if isinstance(value, dict):
            return {k: self.finalize(v) for k, v in value.items()}
        if isinstance(value, list):
            return [self.finalize(v) for v in value]
        if isinstance(value, str):
            return self.finalize_string(value)
        return value


def make_normalize_context(scenario: dict[str, Any] | None, tmp: str, proj: str, agent: str, port: int | None = None) -> NormalizeContext:
    ctx = NormalizeContext(scenario=scenario, tmp=tmp, proj=proj, agent=agent, port=port)
    # Any session files already supplied by the scenario are deterministic
    # fixture inputs, not generated output.
    agent_path = Path(agent)
    preexisting: set[str] = set()
    if agent_path.exists():
        for path in agent_path.rglob("*.jsonl"):
            if path.is_file():
                preexisting.add(path.name)
    ctx.preexisting_session_files |= preexisting
    ctx.generated_session_files -= preexisting
    return ctx


def _is_runtime_clock_ms(value: Any, ctx: NormalizeContext) -> bool:
    if not isinstance(value, (int, float)) or isinstance(value, bool):
        return False
    return ctx.runtime_window[0] <= value <= ctx.runtime_window[1]


def _is_runtime_iso(value: Any, ctx: NormalizeContext) -> bool:
    if not isinstance(value, str):
        return False
    ms = _parse_iso_ms(value)
    return ms is not None and ctx.runtime_window[0] <= ms <= ctx.runtime_window[1]


def _is_generated_session_id(value: Any, ctx: NormalizeContext) -> bool:
    return (
        isinstance(value, str)
        and UUID_RE.match(value) is not None
        and value not in ctx.explicit_session_ids
    )


def _map_entry_id(value: Any, ctx: NormalizeContext) -> Any:
    if isinstance(value, str) and HEX8_RE.match(value):
        if value not in ctx.id_map:
            ctx.id_map[value] = f"<ID{len(ctx.id_map)+1}>"
        return ctx.id_map[value]
    return value


SESSION_FILENAME_RE = re.compile(r"^\d{4}-\d{2}-\d{2}T\d{2}-\d{2}-\d{2}-\d{3}Z_([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\.jsonl$")


def _normalize_session_path(value: str, ctx: NormalizeContext) -> str:
    s = ctx.finalize_string(value)
    sep = "/" if "/" in s else "\\"
    directory, _, base = s.rpartition(sep)
    if base in ctx.preexisting_session_files:
        return s
    m = SESSION_FILENAME_RE.match(base)
    if not m:
        return s
    if m.group(1) in ctx.explicit_session_ids:
        return s
    new_base = "<SESSION_FILE>.jsonl"
    return f"{directory}{sep}{new_base}" if directory else new_base


def _is_session_header(value: Any) -> bool:
    return (
        isinstance(value, dict)
        and value.get("type") == "session"
        and isinstance(value.get("id"), str)
        and isinstance(value.get("timestamp"), str)
    )


def _is_session_entry(value: Any) -> bool:
    return (
        isinstance(value, dict)
        and value.get("type") in SESSION_ENTRY_TYPES
        and value.get("type") != "session"
        and isinstance(value.get("id"), str)
        and ("parentId" in value or "timestamp" in value)
    )


def _is_message(value: Any) -> bool:
    return isinstance(value, dict) and value.get("role") in PI_MESSAGE_ROLES


def _is_model(value: Any) -> bool:
    return isinstance(value, dict) and "baseUrl" in value and any(k in value for k in ("provider", "api", "id"))


def _normalize_diagnostic(d: Any, ctx: NormalizeContext) -> Any:
    if not isinstance(d, dict):
        return d
    out = dict(d)
    if _is_runtime_clock_ms(out.get("timestamp"), ctx):
        out["timestamp"] = "<TS>"
    details = out.get("details")
    if isinstance(details, dict):
        det = dict(details)
        if _is_runtime_clock_ms(det.get("timestampMs"), ctx):
            det["timestampMs"] = "<TS>"
        if isinstance(det.get("url"), str):
            det["url"] = ctx.replace_runtime_port(det["url"])
        out["details"] = det
    error = out.get("error")
    if isinstance(error, dict) and isinstance(error.get("stack"), str) and _looks_like_stack_trace(error["stack"]):
        err_copy = dict(error)
        err_copy.pop("stack", None)
        out["error"] = err_copy
    return out


def _normalize_message(d: dict[str, Any], ctx: NormalizeContext) -> dict[str, Any]:
    out = dict(d)
    if _is_runtime_clock_ms(out.get("timestamp"), ctx):
        out["timestamp"] = "<TS>"
    if isinstance(out.get("durationMs"), (int, float)) and not isinstance(out.get("durationMs"), bool):
        out["durationMs"] = "<DURATION>"
    if isinstance(out.get("diagnostics"), list):
        out["diagnostics"] = [_normalize_diagnostic(x, ctx) for x in out["diagnostics"]]
    if isinstance(out.get("errorMessage"), str):
        out["errorMessage"] = ctx.replace_runtime_port(out["errorMessage"])
    if out.get("role") == "branchSummary" and isinstance(out.get("fromId"), str) and HEX8_RE.match(out["fromId"]):
        out["fromId"] = _map_entry_id(out["fromId"], ctx)
    if out.get("role") == "toolResult" and out.get("toolName") == "bash":
        details = out.get("details")
        if isinstance(details, dict) and isinstance(details.get("wall_time_seconds"), (int, float)) and not isinstance(details.get("wall_time_seconds"), bool):
            det = dict(details)
            det["wall_time_seconds"] = "<DURATION>"
            out["details"] = det
    if out.get("role") == "toolResult" and out.get("toolName") == "codemode":
        out["content"] = _normalize_codemode_content(out.get("content"))
        out["details"] = _normalize_codemode_details(out.get("details"))
        nested = out.get("nestedCalls")
        if isinstance(nested, dict) and isinstance(nested.get("calls"), list):
            nc = dict(nested)
            nc["calls"] = _normalize_codemode_details({"calls": nested["calls"]})["calls"]
            out["nestedCalls"] = nc
    return out


def _normalize_model(d: Any, ctx: NormalizeContext) -> Any:
    if not isinstance(d, dict):
        return d
    out = dict(d)
    if isinstance(out.get("baseUrl"), str):
        out["baseUrl"] = ctx.replace_runtime_port(out["baseUrl"])
    return out


def _normalize_session_header(d: dict[str, Any], ctx: NormalizeContext) -> dict[str, Any]:
    out = dict(d)
    if _is_generated_session_id(out.get("id"), ctx):
        out["id"] = "<SESSION_ID>"
    if _is_runtime_iso(out.get("timestamp"), ctx):
        out["timestamp"] = "<ISO>"
    if isinstance(out.get("parentSession"), str):
        out["parentSession"] = _normalize_session_path(out["parentSession"], ctx)
    return out


def _normalize_session_entry(d: dict[str, Any], ctx: NormalizeContext) -> dict[str, Any]:
    out = dict(d)
    if isinstance(out.get("id"), str):
        out["id"] = _map_entry_id(out["id"], ctx)
    for key in SESSION_ID_REF_KEYS:
        if key != "id" and isinstance(out.get(key), str) and HEX8_RE.match(out[key]):
            out[key] = _map_entry_id(out[key], ctx)
    if _is_runtime_iso(out.get("timestamp"), ctx):
        out["timestamp"] = "<ISO>"
    if isinstance(out.get("labelTimestamp"), str) and _is_runtime_iso(out.get("labelTimestamp"), ctx):
        out["labelTimestamp"] = "<ISO>"
    if _is_message(out.get("message")):
        out["message"] = _normalize_message(out["message"], ctx)
    if _is_message(out.get("systemMessage")):
        out["systemMessage"] = _normalize_message(out["systemMessage"], ctx)
    return out


def _normalize_tree_node(node: Any, ctx: NormalizeContext) -> Any:
    if not isinstance(node, dict):
        return node
    out = dict(node)
    if _is_session_entry(out.get("entry")):
        out["entry"] = _normalize_session_entry(out["entry"], ctx)
    if isinstance(out.get("labelTimestamp"), str) and _is_runtime_iso(out.get("labelTimestamp"), ctx):
        out["labelTimestamp"] = "<ISO>"
    if isinstance(out.get("children"), list):
        out["children"] = [_normalize_tree_node(c, ctx) for c in out["children"]]
    return out


def _normalize_runtime_state(d: Any, ctx: NormalizeContext) -> Any:
    """Normalise known runtime state containers (RPC response data snapshots)."""
    if not isinstance(d, dict):
        return d
    out = {}
    for k, v in d.items():
        if k in PAYLOAD_KEYS:
            out[k] = v
        elif k == "sessionId":
            out[k] = "<SESSION_ID>" if _is_generated_session_id(v, ctx) else v
        elif k == "sessionFile" and isinstance(v, str):
            out[k] = _normalize_session_path(v, ctx)
        elif k == "parentSession" and isinstance(v, str):
            out[k] = _normalize_session_path(v, ctx)
        elif k == "model":
            out[k] = _normalize_model(v, ctx)
        elif k == "models" and isinstance(v, list):
            out[k] = [_normalize_model(x, ctx) for x in v]
        elif k == "messages" and isinstance(v, list):
            out[k] = [_normalize_message(x, ctx) if _is_message(x) else x for x in v]
        elif k == "entries" and isinstance(v, list):
            out[k] = [_normalize_session_entry(x, ctx) if _is_session_entry(x) else x for x in v]
        elif k == "tree" and isinstance(v, list):
            out[k] = [_normalize_tree_node(x, ctx) for x in v]
        elif k in SESSION_ID_REF_KEYS and isinstance(v, str) and HEX8_RE.match(v):
            out[k] = _map_entry_id(v, ctx)
        elif isinstance(v, dict):
            out[k] = _normalize_runtime_state(v, ctx)
        elif isinstance(v, list):
            out[k] = [_normalize_runtime_state(x, ctx) if isinstance(x, dict) else x for x in v]
        else:
            out[k] = v
    return out


def _normalize_tool_event_result(event: dict[str, Any], key: str, ctx: NormalizeContext) -> None:
    if event.get("toolName") == "codemode":
        container = event.get(key)
        if isinstance(container, dict):
            new_container = dict(container)
            if "content" in new_container:
                new_container["content"] = _normalize_codemode_content(new_container.get("content"))
            if "details" in new_container:
                new_container["details"] = _normalize_codemode_details(new_container.get("details"))
            event[key] = new_container
        return
    if event.get("toolName") != "bash":
        return
    container = event.get(key)
    if not isinstance(container, dict):
        return
    structured = container.get("structuredContent")
    if isinstance(structured, dict) and isinstance(structured.get("wall_time_seconds"), (int, float)) and not isinstance(structured.get("wall_time_seconds"), bool):
        new_structured = dict(structured)
        new_structured["wall_time_seconds"] = "<DURATION>"
        new_container = dict(container)
        new_container["structuredContent"] = new_structured
        event[key] = new_container


def _normalize_event_record(d: dict[str, Any], ctx: NormalizeContext) -> dict[str, Any]:
    record_type = d.get("type")
    if record_type == "session":
        return _normalize_session_header(d, ctx)
    if _is_session_entry(d):
        return _normalize_session_entry(d, ctx)
    if record_type not in EVENT_RECORD_TYPES:
        return dict(d)
    out = dict(d)
    if record_type == "extension_ui_request" and isinstance(out.get("id"), str) and UUID_RE.match(out["id"]):
        out["id"] = "<UI_ID>"
    if _is_runtime_clock_ms(out.get("timestamp"), ctx):
        out["timestamp"] = "<TS>"
    if isinstance(out.get("timestamp"), str) and _is_runtime_iso(out.get("timestamp"), ctx):
        out["timestamp"] = "<ISO>"
    if isinstance(out.get("durationMs"), (int, float)) and not isinstance(out.get("durationMs"), bool):
        out["durationMs"] = "<DURATION>"
    if _is_message(out.get("message")):
        out["message"] = _normalize_message(out["message"], ctx)
    if isinstance(out.get("messages"), list):
        out["messages"] = [_normalize_message(x, ctx) if _is_message(x) else x for x in out["messages"]]
    if isinstance(out.get("toolResults"), list):
        out["toolResults"] = [_normalize_message(x, ctx) if _is_message(x) else x for x in out["toolResults"]]
    if _is_session_entry(out.get("entry")):
        out["entry"] = _normalize_session_entry(out["entry"], ctx)
    if record_type == "response" and isinstance(out.get("data"), dict):
        out["data"] = _normalize_runtime_state(out["data"], ctx)
    if record_type == "compaction_end" and isinstance(out.get("result"), dict):
        result = dict(out["result"])
        if isinstance(result.get("firstKeptEntryId"), str) and HEX8_RE.match(result["firstKeptEntryId"]):
            result["firstKeptEntryId"] = _map_entry_id(result["firstKeptEntryId"], ctx)
        out["result"] = result
    if record_type in ("tool_execution_end", "tool_execution_update"):
        _normalize_tool_event_result(out, "result", ctx)
        _normalize_tool_event_result(out, "partialResult", ctx)
    return out


def normalize_runtime_tree(value: Any, ctx: NormalizeContext, *, _root: bool = False) -> Any:
    if isinstance(value, list):
        return [normalize_runtime_tree(x, ctx) for x in value]
    if not isinstance(value, dict):
        return value
    if _is_session_header(value):
        return _normalize_session_header(value, ctx)
    if _is_session_entry(value):
        return _normalize_session_entry(value, ctx)
    if _is_message(value):
        return _normalize_message(value, ctx)
    if _is_model(value):
        return _normalize_model(value, ctx)
    if value.get("type") in EVENT_RECORD_TYPES and not _root:
        return _normalize_event_record(value, ctx)
    if value.get("type") in EVENT_RECORD_TYPES and _root:
        return _normalize_event_record(value, ctx)
    out = {}
    for k, v in value.items():
        if not _root and k in PAYLOAD_KEYS:
            out[k] = v
        elif k == "message" and _is_message(v):
            out[k] = _normalize_message(v, ctx)
        elif k == "messages" and isinstance(v, list):
            out[k] = [_normalize_message(x, ctx) if _is_message(x) else normalize_runtime_tree(x, ctx) for x in v]
        elif k == "toolResults" and isinstance(v, list):
            out[k] = [_normalize_message(x, ctx) if _is_message(x) else normalize_runtime_tree(x, ctx) for x in v]
        elif k == "entry" and _is_session_entry(v):
            out[k] = _normalize_session_entry(v, ctx)
        elif k == "entries" and isinstance(v, list):
            out[k] = [_normalize_session_entry(x, ctx) if _is_session_entry(x) else normalize_runtime_tree(x, ctx) for x in v]
        elif k == "tree" and isinstance(v, list):
            out[k] = [_normalize_tree_node(x, ctx) for x in v]
        elif k in ("model",):
            out[k] = _normalize_model(v, ctx)
        elif k in ("models",) and isinstance(v, list):
            out[k] = [_normalize_model(x, ctx) for x in v]
        elif k == "sessionId" and isinstance(v, str):
            out[k] = "<SESSION_ID>" if _is_generated_session_id(v, ctx) else v
        elif k in ("diagnostics",) and isinstance(v, list):
            out[k] = [_normalize_diagnostic(x, ctx) for x in v]
        elif k in SESSION_ID_REF_KEYS and isinstance(v, str) and HEX8_RE.match(v):
            out[k] = _map_entry_id(v, ctx)
        elif isinstance(v, (dict, list)):
            out[k] = normalize_runtime_tree(v, ctx)
        else:
            out[k] = v
    return out


def normalize_records(records: list[dict[str, Any]], scenario: dict[str, Any] | None, ctx: NormalizeContext | None = None) -> list[Any]:
    # Normalise generated session ids/entry ids consistently within one list.
    if ctx is None:
        ctx = NormalizeContext(scenario=scenario)
    else:
        ctx = ctx.clone_fresh_ids()
    out = []
    for rec in records:
        if isinstance(rec, dict):
            if _is_session_header(rec):
                r = _normalize_session_header(rec, ctx)
            elif _is_session_entry(rec):
                r = _normalize_session_entry(rec, ctx)
            elif rec.get("type") in EVENT_RECORD_TYPES:
                r = _normalize_event_record(rec, ctx)
            else:
                r = normalize_runtime_tree(rec, ctx)
        else:
            r = rec
        out.append(r)
    return _collapse_tool_execution_updates(out)


def _collapse_tool_execution_updates(records: list[Any]) -> list[Any]:
    """Streaming tool output chunk boundaries depend on OS pipe timing.

    Keep the first and last tool_execution_update per toolCallId (preserving
    presence/order of the initial empty update and the final partial snapshot),
    but drop intermediate chunk updates. First/last content and final tool
    results remain compared exactly.
    """
    update_indices: dict[str, list[int]] = {}
    for idx, rec in enumerate(records):
        if isinstance(rec, dict) and rec.get("type") == "tool_execution_update":
            key = str(rec.get("toolCallId", ""))
            update_indices.setdefault(key, []).append(idx)
    drop: set[int] = set()
    for indices in update_indices.values():
        if len(indices) > 2:
            drop.update(indices[1:-1])
    if not drop:
        return records
    return [rec for idx, rec in enumerate(records) if idx not in drop]


def normalize_value(v: Any, scenario: dict[str, Any] | None, ctx: NormalizeContext | None = None) -> Any:
    """Normalise runtime-envelope fields only; payload values are preserved."""
    if ctx is None:
        ctx = NormalizeContext(scenario=scenario)
    return normalize_runtime_tree(v, ctx, _root=True)


def normalize_request_body(body: Any, ctx: NormalizeContext) -> Any:
    if not isinstance(body, dict):
        return body
    out = dict(body)
    if "prompt_cache_key" in out and _is_generated_session_id(out["prompt_cache_key"], ctx):
        out["prompt_cache_key"] = "<SESSION_ID>"
    options = out.get("options")
    if isinstance(options, dict):
        opts = dict(options)
        if _is_generated_session_id(opts.get("sessionId"), ctx):
            opts["sessionId"] = "<SESSION_ID>"
        out["options"] = opts
    messages_in = out.get("messages")
    if isinstance(messages_in, list):
        norm_messages = []
        for m in messages_in:
            if isinstance(m, dict) and m.get("role") == "tool" and isinstance(m.get("content"), str):
                mm = dict(m)
                mm["content"] = _normalize_codemode_header(mm["content"])
                norm_messages.append(mm)
            else:
                norm_messages.append(m)
        out["messages"] = norm_messages
    context = out.get("context")
    if isinstance(context, dict):
        ctx_copy = dict(context)
        messages = ctx_copy.get("messages")
        if isinstance(messages, list):
            ctx_copy["messages"] = [_normalize_message(m, ctx) if _is_message(m) else m for m in messages]
        out["context"] = ctx_copy
    return out


def normalize_request(
    req: dict[str, Any],
    proj: str,
    agent: str,
    tmp: str,
    scenario: dict[str, Any] | None = None,
    ctx: NormalizeContext | None = None,
) -> dict[str, Any]:
    if ctx is None:
        ctx = NormalizeContext(scenario=scenario, tmp=tmp, proj=proj, agent=agent)
    else:
        # make finalisation of this request use this request's paths
        ctx = NormalizeContext(
            scenario=ctx.scenario,
            tmp=tmp, proj=proj, agent=agent,
            port=ctx.port,
            runtime_window=ctx.runtime_window,
            generated_session_files=ctx.generated_session_files,
            generated_bash_logs=ctx.generated_bash_logs,
            explicit_session_ids=ctx.explicit_session_ids,
            preexisting_session_files=ctx.preexisting_session_files,
        )
    headers = {}
    for k, v in req.get("headers", {}).items():
        if k in RUNTIME_IGNORED_HEADERS:
            continue
        if k == "host" and isinstance(v, str):
            port = ctx.port
            if port:
                v = v.replace(f"127.0.0.1:{port}", "127.0.0.1:<PORT>")
        elif k == "user-agent" and isinstance(v, str):
            v = re.sub(r"^pi/1\.10\.0 \(([^;]+); [^;]+; ([^)]+)\)$", r"pi/1.10.0 (\1; <runtime>; \2)", v)
            if "aws-sdk-js/" in v and v.endswith("pi/1.10.0"):
                v = "<AWS_SDK_UA> pi/1.10.0"
        elif k == "x-goog-api-client" and isinstance(v, str):
            v = re.sub(r"^(google-genai-sdk/\S+) gl-\S+$", r"\1 <runtime>", v)
        elif k in SESSION_ID_HEADER_NAMES and isinstance(v, str):
            if _is_generated_session_id(v, ctx):
                v = "<SESSION_ID>"
        elif k == "amz-sdk-invocation-id" and isinstance(v, str):
            v = "<AMZ_INVOCATION_ID>"
        elif k == "x-amz-date" and isinstance(v, str) and re.match(r"^\d{8}T\d{6}Z$", v):
            v = "<AMZ_DATE>"
        elif k == "x-amz-content-sha256" and isinstance(v, str) and re.match(r"^[0-9a-f]{64}$", v):
            v = "<BODY_SHA256>"
        elif k == "authorization" and isinstance(v, str) and v.startswith("AWS4-HMAC-SHA256 "):
            v = re.sub(r"Credential=([^/]+)/\d{8}/", r"Credential=\1/<AMZ_DATE>/", v)
            v = re.sub(r"Signature=[0-9a-f]{64}", "Signature=<SIGNATURE>", v)
        elif k in ("user-agent", "x-amz-user-agent") and isinstance(v, str) and v.endswith("pi/1.10.0") and "aws-sdk-js/" in v:
            v = "<AWS_SDK_UA> pi/1.10.0"
        headers[k] = v
    raw_body = req.get("_raw_body")
    content_length_valid = False
    if isinstance(raw_body, bytes) and "content-length" in headers:
        declared = headers["content-length"]
        if str(len(raw_body)) != str(declared).strip():
            headers["content-length"] = f"INVALID:{declared}!={len(raw_body)}"
        else:
            content_length_valid = True
    body = req.get("body")
    if body is not None:
        body = ctx.finalize(normalize_request_body(body, ctx))
        if content_length_valid:
            canonical = json.dumps(body, sort_keys=True, separators=(",", ":"), ensure_ascii=False)
            headers["content-length"] = str(len(canonical.encode("utf-8")))
    return {"method": req["method"], "path": req["path"], "headers": headers, "body": body}


_REAL_RG: str | None = None


def _pin_rg_order(tmp: Path) -> Path:
    """Make ripgrep traversal deterministic across filesystems.

    Reference and port both invoke ripgrep. Its default directory traversal order
    depends on the filesystem (tmpfs vs overlayfs), which is genuinely
    nondeterministic across isolated runs. Both sides share this shim so paths are
    emitted in stable lexicographic order; search results themselves are unchanged.
    """
    global _REAL_RG
    if _REAL_RG is None:
        _REAL_RG = shutil.which("rg") or "/usr/bin/rg"
    bin_dir = tmp / "bin"
    bin_dir.mkdir(parents=True, exist_ok=True)
    shim = bin_dir / "rg"
    shim.write_text(f'#!/bin/sh\nexec "{_REAL_RG}" --sort path "$@"\n', encoding="utf-8")
    shim.chmod(0o755)
    return bin_dir


def replace_paths(v: Any, tmp: str, proj: str, agent: str) -> Any:
    if isinstance(v, dict):
        return {k: replace_paths(x, tmp, proj, agent) for k, x in v.items()}
    if isinstance(v, list):
        return [replace_paths(x, tmp, proj, agent) for x in v]
    if isinstance(v, str):
        return v.replace(proj, "<PROJ>").replace(agent, "<AGENT>").replace(tmp, "<TMP>")
    return v


def normalize_auth_json_content(name: str, content: Any) -> Any:
    if not isinstance(content, str) or Path(name).name != "auth.json":
        return content
    try:
        parsed = json.loads(content)
    except Exception:
        return content
    if not isinstance(parsed, dict):
        return content
    now_ms = _now_ms()
    changed = False
    for cred in parsed.values():
        if isinstance(cred, dict) and cred.get("type") == "oauth" and isinstance(cred.get("expires"), (int, float)) and not isinstance(cred.get("expires"), bool):
            if abs(cred["expires"] - now_ms) < 30 * 86400 * 1000:
                cred["expires"] = "<EXPIRES>"
                changed = True
    if not changed:
        return content
    return json.dumps(parsed, indent=2, ensure_ascii=False)


def normalize_file_content(name: str, content: Any, tmp: str, proj: str, agent: str, ctx: NormalizeContext | None = None) -> Any:
    if not isinstance(content, str) or "session-data" not in content:
        return content
    if ctx is None:
        ctx = NormalizeContext(tmp=tmp, proj=proj, agent=agent)
    def repl(match: re.Match[str]) -> str:
        try:
            raw = base64.b64decode(match.group(1)).decode("utf-8")
            raw = ctx.finalize_string(raw)
            return '<script id="session-data" type="application/json">' + base64.b64encode(raw.encode("utf-8")).decode("ascii") + "</script>"
        except Exception:
            return match.group(0)
    content = re.sub(r'<script id="session-data" type="application/json">([^<]+)</script>', repl, content)
    return ctx.finalize_string(content)


def normalize_run(
    data: dict[str, Any],
    scenario: dict[str, Any],
    tmp: str,
    proj: str,
    agent: str,
    ctx: NormalizeContext | None = None,
) -> dict[str, Any]:
    if ctx is None:
        ctx = make_normalize_context(scenario, tmp, proj, agent)
    else:
        # Keep runtime observations but bind paths for finalisation.
        ctx = NormalizeContext(
            scenario=ctx.scenario,
            tmp=tmp, proj=proj, agent=agent,
            port=ctx.port,
            runtime_window=ctx.runtime_window,
            generated_session_files=ctx.generated_session_files,
            generated_bash_logs=ctx.generated_bash_logs,
            explicit_session_ids=ctx.explicit_session_ids,
            preexisting_session_files=ctx.preexisting_session_files,
        )
    norm: dict[str, Any] = {"exit_code": data["exit_code"]}
    args = scenario.get("args", [])
    json_mode = "--mode" in args and args.index("--mode") + 1 < len(args) and args[args.index("--mode") + 1] == "json"
    if json_mode and data["stdout"].strip():
        records = []
        for line in data["stdout"].splitlines():
            if not line.strip():
                continue
            try:
                records.append(json.loads(line))
            except Exception:
                records.append({"__unparsed__": line})
        norm["stdout_records"] = normalize_records(records, scenario, ctx)
    else:
        norm["stdout_text"] = data["stdout"]
    norm["stderr"] = data["stderr"]
    norm["requests"] = [normalize_request(r, proj, agent, tmp, scenario, ctx) for r in data["requests"]]
    sessions = {}
    for idx, (rel, content) in enumerate(sorted(data["session_files"].items())):
        lines = []
        for line in content.splitlines():
            if line.strip():
                try:
                    lines.append(json.loads(line))
                except Exception:
                    lines.append({"__unparsed__": line})
        sessions["sessions/" + f"session-{idx}.jsonl"] = normalize_records(lines, scenario, ctx)
    norm["session_files"] = sessions
    norm["files"] = {k: normalize_auth_json_content(k, normalize_file_content(k, v, tmp, proj, agent, ctx)) for k, v in data["files"].items()}
    if "agent_files" in data:
        norm["agent_files"] = {k: normalize_auth_json_content(k, v) for k, v in data["agent_files"].items()}
    return ctx.finalize(norm)


def fixture_path(name: str) -> Path:
    return FIXTURES / name / "expected.json"


def load_scenario(name: str) -> dict[str, Any]:
    path = FIXTURES / name / "scenario.json"
    return json.loads(path.read_text(encoding="utf-8"))


def save_scenario(name: str, scenario: dict[str, Any]) -> None:
    d = FIXTURES / name
    d.mkdir(parents=True, exist_ok=True)
    (d / "scenario.json").write_text(json.dumps(scenario, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def generate_fixture(name: str) -> dict[str, Any]:
    scenario = load_scenario(name)
    expected = run_scenario(scenario, "oracle")
    fixture_path(name).write_text(json.dumps(expected, indent=2, ensure_ascii=False, sort_keys=True) + "\n", encoding="utf-8")
    return expected


def compare_fixture(name: str) -> tuple[bool, str]:
    expected = json.loads(fixture_path(name).read_text(encoding="utf-8"))
    scenario = load_scenario(name)
    actual = run_scenario(scenario, "port")
    # JSON comparison after key sorting for deterministic diff.
    e = json.dumps(expected, indent=2, sort_keys=True, ensure_ascii=False)
    a = json.dumps(actual, indent=2, sort_keys=True, ensure_ascii=False)
    if e == a:
        return True, ""
    diff = "\n".join(difflib.unified_diff(e.splitlines(), a.splitlines(), fromfile=f"expected/{name}", tofile=f"actual/{name}", lineterm=""))
    return False, diff


def list_fixtures() -> list[str]:
    if not FIXTURES.exists():
        return []
    return sorted(p.name for p in FIXTURES.iterdir() if p.is_dir() and (p / "scenario.json").exists())
