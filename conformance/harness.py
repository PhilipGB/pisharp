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
    def __init__(self, responses: list[dict[str, Any]]):
        self.responses = responses
        self.requests: list[dict[str, Any]] = []
        self.response_index = 0
        outer = self

        class Handler(http.server.BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, *args):
                pass

            def _record(self, body: bytes | None) -> dict[str, Any]:
                parsed = None
                if body:
                    try:
                        parsed = json.loads(body.decode("utf-8"))
                    except Exception:
                        parsed = {"__raw__": body.decode("utf-8", errors="replace")}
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
                if resp.get("type") == "sse":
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
                resp = self._next_response() or {"status": 404, "json": {"error": "not found"}}
                raw = json.dumps(resp.get("json", {}), ensure_ascii=False).encode("utf-8")
                self.send_response(resp.get("status", 404))
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)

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

def normalize_faux_probe(value: Any) -> Any:
    """The faux provider generates api/ids containing Date.now() and random suffix."""
    if isinstance(value, dict):
        out = {}
        for k, v in value.items():
            if k == "api" and isinstance(v, str) and _FAUX_API_RE.match(v):
                out[k] = "<FAUX_API>"
            elif k == "id" and isinstance(v, str) and _FAUX_ID_RE.fullmatch(v):
                out[k] = v.split(":", 1)[0] + ":<ID>"
            else:
                out[k] = normalize_faux_probe(v)
        return out
    if isinstance(value, list):
        return [normalize_faux_probe(v) for v in value]
    if isinstance(value, str):
        if _FAUX_API_RE.match(value): return "<FAUX_API>"
        return _FAUX_ID_RE.sub(lambda m: m.group(0).split(":", 1)[0] + ":<ID>", value)
    return value

_PROBE_UUID_RE = re.compile(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")
_TELEMETRY_TIME_KEYS = {"startedMs", "endedMs", "timeMs", "intervalMs"}

def normalize_telemetry_probe(value: Any) -> Any:
    """Telemetry uses monotonic/wall timestamps and random trace/span UUIDs."""
    if isinstance(value, dict):
        out = {}
        for k, v in value.items():
            if k in _TELEMETRY_TIME_KEYS and isinstance(v, (int, float)) and not isinstance(v, bool):
                out[k] = "<TIME>"
            else:
                out[k] = normalize_telemetry_probe(v)
        return out
    if isinstance(value, list):
        return [normalize_telemetry_probe(v) for v in value]
    if isinstance(value, str):
        return _PROBE_UUID_RE.sub("<UUID>", value)
    return value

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
        p = subprocess.run(cmd, cwd=str(proj), env=env, capture_output=True, text=True, timeout=scenario.get("timeout", 30))
        out: dict[str, Any] = {"exit_code": p.returncode,
                               "stderr": p.stderr.replace(str(proj), "<PROJ>").replace(str(agent), "<AGENT>").replace(str(tmp), "<TMP>")}
        if output_path.exists():
            parsed = json.loads(output_path.read_text(encoding="utf-8"))
            if isinstance(parsed, dict) and isinstance(parsed.get("records"), list):
                parsed["records"] = replace_paths(normalize_records(parsed["records"], scenario), str(tmp), str(proj), str(agent))
                for k, v in list(parsed.items()):
                    if k != "records": parsed[k] = replace_paths(normalize_value(v, scenario), str(tmp), str(proj), str(agent))
                out["output"] = parsed
            else:
                out["output"] = replace_paths(normalize_value(parsed, scenario), str(tmp), str(proj), str(agent))
            if scenario["probe"] == "telemetry":
                out["output"] = normalize_telemetry_probe(out["output"])
            if scenario["probe"] == "faux":
                out["output"] = normalize_faux_probe(out["output"])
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
        server = StubServer(responses)
        base_url = f"http://127.0.0.1:{server.port}/v1"
        models_cfg = scenario.get("models_json") or {"providers": {"stub": {"baseUrl": "{BASE_URL}", "api": "openai-completions", "apiKey": "sk-test", "models": [{"id": "test-model", "name": "Test Model", "reasoning": False, "input": ["text"], "contextWindow": 32000, "maxTokens": 4096, "cost": {"input": 0, "output": 0, "cacheRead": 0, "cacheWrite": 0}}]}}}
        (agent / "models.json").write_text(json.dumps(models_cfg).replace("{BASE_URL_ROOT}", f"http://127.0.0.1:{server.port}").replace("{BASE_URL}", base_url), encoding="utf-8")
        for rel, content in (scenario.get("agent_files") or {}).items():
            r2 = rel.replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent))
            path = agent / r2; path.parent.mkdir(parents=True, exist_ok=True)
            c2 = str(content).replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent)) if isinstance(content, str) else json.dumps(content)
            path.write_text(c2, encoding="utf-8")
        def repl(x: Any) -> Any:
            if isinstance(x, dict): return {k: repl(v) for k, v in x.items()}
            if isinstance(x, list): return [repl(v) for v in x]
            if isinstance(x, str): return x.replace("{PORT}", str(server.port)).replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent))
            return x
        args = [repl(a) for a in scenario.get("args", [])]
        env = {"PATH": str(ROOT / "tools" / "bin") + os.pathsep + os.environ.get("PATH", "/usr/bin:/bin"), "HOME": str(home), "PI_CODING_AGENT_DIR": str(agent), "PI_OFFLINE": "1", "PI_SKIP_VERSION_CHECK": "1", "PI_PACKAGE_DIR": PACKAGE_DIR, "LANG": "C.UTF-8", "LC_ALL": "C.UTF-8", "TZ": "UTC"}
        if runner == "oracle": cmd = ["node", str(ORACLE_CLI)] + args
        else: cmd = ["dotnet", str(PORT_DLL)] + args
        err_path = tmp / "stderr.txt"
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
            try: records.append(json.loads(line))
            except Exception: records.append({"__unparsed__": line})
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
        norm = normalize_run(out, {"args": ["--mode", "json"]}, str(tmp), str(proj), str(agent))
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
        server = StubServer(all_responses)
        base_url = f"http://127.0.0.1:{server.port}/v1"
        base_root = f"http://127.0.0.1:{server.port}"
        def repl(x: Any) -> Any:
            if isinstance(x, dict): return {k: repl(v) for k, v in x.items()}
            if isinstance(x, list): return [repl(v) for v in x]
            if isinstance(x, str):
                return x.replace("{BASE_URL_ROOT}", base_root).replace("{BASE_URL}", base_url).replace("{PORT}", str(server.port)).replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent))
            return x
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
        for step in scenario["steps"]:
            args = [repl(a) for a in step.get("args", [])]
            env = {"PATH": str(ROOT / "tools" / "bin") + os.pathsep + os.environ.get("PATH", "/usr/bin:/bin"), "HOME": str(home), "PI_CODING_AGENT_DIR": str(agent), "PI_OFFLINE": "1", "PI_SKIP_VERSION_CHECK": "1", "PI_PACKAGE_DIR": PACKAGE_DIR, "LANG": "C.UTF-8", "LC_ALL": "C.UTF-8", "TZ": "UTC"}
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
            results.append(normalize_run(out, step_scenario, str(tmp), str(proj), str(agent)))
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
        server = StubServer(responses)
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
            args = [str(a).replace("{PORT}", str(server.port)).replace("{PROJ}", str(proj)).replace("{AGENT}", str(agent)) for a in scenario.get("args", [])]
            env = {
                "PATH": str(ROOT / "tools" / "bin") + os.pathsep + os.environ.get("PATH", "/usr/bin:/bin"),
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
            return normalize_run(out, scenario, str(tmp), str(proj), str(agent))
        finally:
            server.close()
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


ISO_RE = re.compile(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$")
HEX8_RE = re.compile(r"^[0-9a-f]{8}$")
UUID_RE = re.compile(r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")

# Fields that carry runtime-generated clocks/ids.  ISO timestamp text and UUID
# values outside these fields are deterministic data and must remain comparable.
TIMESTAMP_KEYS = {"timestamp", "timestampMs", "labelTimestamp"}
DURATION_KEYS = {"durationMs", "wall_time_seconds"}
SESSION_ID_KEYS = {"sessionId", "session_id", "prompt_cache_key", "pi-memory-scope"}
SESSION_ID_HEADER_NAMES = {
    "session-id", "session_id", "x-client-request-id", "x-affinity",
    "x-session-affinity", "x-session-id", "x-opencode-session",
}
# Headers injected by Node's fetch/undici or vendor HTTP SDKs (not authored by Pi).
# They vary by runtime/SDK build; Pi-authored headers (including host, content-length,
# content-type with parameters and custom headers) are compared exactly.
RUNTIME_IGNORED_HEADERS = {
    "connection", "accept-encoding", "accept-language", "sec-fetch-mode",
    "x-stainless-arch", "x-stainless-lang", "x-stainless-os",
    "x-stainless-package-version", "x-stainless-retry-count",
    "x-stainless-runtime", "x-stainless-runtime-version", "x-stainless-timeout",
}
# Session entry ids are randomly generated 8-hex ids.  Only ids on recognised
# session-entry/reference fields are canonicalised by encounter order; an
# arbitrary nested "id" is never rewritten.
SESSION_ENTRY_TYPES = {
    "session", "message", "model_change", "thinking_level_change", "usage",
    "compaction", "branch_summary", "custom", "custom_message", "context_edit",
    "label", "session_info",
}
SESSION_ID_REF_KEYS = {"parentId", "targetId", "firstKeptEntryId", "fromId", "leafId", "entryId"}

STACK_TRACE_RE = re.compile(r"(?:^|\n)\s*at\s+\S+\s*\(?")

def _looks_like_stack_trace(value: str) -> bool:
    """Only runtime stack traces (Node/V8 frame lines) are runtime-specific; arbitrary user data in a field named stack is kept."""
    return bool(STACK_TRACE_RE.search(value))


def normalize_run(data: dict[str, Any], scenario: dict[str, Any], tmp: str, proj: str, agent: str) -> dict[str, Any]:
    # Parse stdout JSONL when applicable and normalize iff JSON mode.
    norm: dict[str, Any] = {"exit_code": data["exit_code"]}
    json_mode = "--mode" in scenario.get("args", []) and scenario.get("args", [])[scenario.get("args", []).index("--mode") + 1] == "json"
    if json_mode and data["stdout"].strip():
        records = []
        for line in data["stdout"].splitlines():
            if not line.strip():
                continue
            try:
                records.append(json.loads(line))
            except Exception:
                records.append({"__unparsed__": line})
        norm["stdout_records"] = replace_paths(normalize_records(records, scenario), tmp, proj, agent)
    else:
        text = data["stdout"]
        text = text.replace(proj, "<PROJ>").replace(agent, "<AGENT>").replace(tmp, "<TMP>")
        text = re.sub(r"pi-bash-[0-9a-f]{16}\.log", "pi-bash-<RANDOM>.log", text)
        norm["stdout_text"] = text
    stderr = data["stderr"].replace(proj, "<PROJ>").replace(agent, "<AGENT>").replace(tmp, "<TMP>")
    stderr = re.sub(r"pi-bash-[0-9a-f]{16}\.log", "pi-bash-<RANDOM>.log", stderr)
    norm["stderr"] = stderr
    norm["requests"] = [normalize_request(r, proj, agent, tmp) for r in data["requests"]]
    sessions = {}
    for idx, (rel, content) in enumerate(sorted(data["session_files"].items())):
        # Normalize file name timestamp/session id deterministically by sorted creation order.
        name = f"session-{idx}.jsonl"
        lines = []
        for line in content.splitlines():
            if line.strip():
                try:
                    lines.append(json.loads(line))
                except Exception:
                    lines.append({"__unparsed__": line})
        sessions["sessions/" + name] = replace_paths(normalize_records(lines, scenario), tmp, proj, agent)
    norm["session_files"] = sessions
    norm["files"] = {k: normalize_file_content(k, v, tmp, proj, agent) for k, v in data["files"].items()}
    if "agent_files" in data:
        norm["agent_files"] = {k: replace_paths(normalize_value(v, scenario), tmp, proj, agent) for k, v in data["agent_files"].items()}
    return norm


def normalize_file_content(name: str, content: Any, tmp: str, proj: str, agent: str) -> Any:
    if not isinstance(content, str) or "session-data" not in content:
        return content
    def repl(match: re.Match[str]) -> str:
        try:
            raw = base64.b64decode(match.group(1)).decode("utf-8")
            raw = replace_paths(raw, tmp, proj, agent)
            return '<script id="session-data" type="application/json">' + base64.b64encode(raw.encode("utf-8")).decode("ascii") + "</script>"
        except Exception:
            return match.group(0)
    content = re.sub(r'<script id="session-data" type="application/json">([^<]+)</script>', repl, content)
    return replace_paths(content, tmp, proj, agent)


def normalize_request(req: dict[str, Any], proj: str, agent: str, tmp: str) -> dict[str, Any]:
    headers = {}
    for k, v in req.get("headers", {}).items():
        if k in RUNTIME_IGNORED_HEADERS:
            continue
        if k == "host" and isinstance(v, str):
            v = re.sub(r"127\.0\.0\.1:\d+", "127.0.0.1:<PORT>", v)
        elif k == "user-agent" and isinstance(v, str):
            v = re.sub(r"^pi/1\.10\.0 \(([^;]+); [^;]+; ([^)]+)\)$", r"pi/1.10.0 (\1; <runtime>; \2)", v)
        elif k == "x-goog-api-client" and isinstance(v, str):
            v = re.sub(r"^(google-genai-sdk/\S+) gl-\S+$", r"\1 <runtime>", v)
        elif k in SESSION_ID_HEADER_NAMES and isinstance(v, str):
            v = UUID_RE.sub("<SESSION_ID>", v)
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
        body = replace_paths(normalize_value(body, scenario=None), tmp, proj, agent)
        if content_length_valid:
            canonical = json.dumps(body, sort_keys=True, separators=(",", ":"), ensure_ascii=False)
            headers["content-length"] = str(len(canonical.encode("utf-8")))
    return {"method": req["method"], "path": req["path"], "headers": headers, "body": body}


def normalize_records(records: list[dict[str, Any]], scenario: dict[str, Any] | None) -> list[Any]:
    # Normalize generated session UUIDs/entry ids consistently across a list.
    id_map: dict[str, str] = {}
    out = []
    for rec in records:
        r = copy.deepcopy(rec)
        if isinstance(r, dict) and r.get("type") == "session":
            # Random UUIDv7 session ids are normalised; explicit/custom ids are deterministic.
            if isinstance(r.get("id"), str) and UUID_RE.match(r["id"]):
                r["id"] = "<SESSION_ID>"
        def remap_ids(v: Any) -> Any:
            if isinstance(v, dict):
                out_d = {}
                entry_like = v.get("type") in SESSION_ENTRY_TYPES
                for k, val in v.items():
                    is_ref = (k == "id" and entry_like) or k in SESSION_ID_REF_KEYS
                    if is_ref and isinstance(val, str) and HEX8_RE.match(val):
                        if val not in id_map:
                            id_map[val] = f"<ID{len(id_map)+1}>"
                        out_d[k] = id_map[val]
                    else:
                        out_d[k] = remap_ids(val)
                return out_d
            if isinstance(v, list):
                return [remap_ids(x) for x in v]
            return v
        r = remap_ids(r)
        r = normalize_value(r, scenario)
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


def normalize_value(v: Any, scenario: dict[str, Any] | None, field: str | None = None) -> Any:
    if isinstance(v, dict):
        out = {}
        for k, val in v.items():
            if k == "stack" and isinstance(val, str) and _looks_like_stack_trace(val):
                # Error.stack on Node includes runtime paths/line numbers; generated error
                # diagnostics serialize it. Non-stack deterministic data under "stack" is kept.
                continue
            if k in TIMESTAMP_KEYS:
                if isinstance(val, int) and not isinstance(val, bool):
                    out[k] = "<TS>"
                    continue
                if isinstance(val, str) and ISO_RE.match(val):
                    out[k] = "<ISO>"
                    continue
            if k in DURATION_KEYS and isinstance(val, (int, float)) and not isinstance(val, bool):
                out[k] = "<DURATION>"
                continue
            out[k] = normalize_value(val, scenario, k)
        return out
    if isinstance(v, list):
        return [normalize_value(x, scenario, field) for x in v]
    if isinstance(v, str):
        s = v
        if field in SESSION_ID_KEYS and UUID_RE.match(s):
            return "<SESSION_ID>"
        s = re.sub(r"127\.0\.0\.1:\d+", "127.0.0.1:<PORT>", s)
        s = re.sub(r"pi-bash-[0-9a-f]{16}\.log", "pi-bash-<RANDOM>.log", s)
        s = re.sub(r"\d{4}-\d{2}-\d{2}T[\d-]+Z_[0-9a-f-]+\.jsonl", "<SESSION_FILE>.jsonl", s)
        s = re.sub(r"/sessions/[^/\"]+/[^/\"]*\.jsonl", "/sessions/<SESSION_FILE>.jsonl", s)
        return s
    return v


def replace_paths(v: Any, tmp: str, proj: str, agent: str) -> Any:
    if isinstance(v, dict):
        return {k: replace_paths(x, tmp, proj, agent) for k, x in v.items()}
    if isinstance(v, list):
        return [replace_paths(x, tmp, proj, agent) for x in v]
    if isinstance(v, str):
        return v.replace(proj, "<PROJ>").replace(agent, "<AGENT>").replace(tmp, "<TMP>")
    return v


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
