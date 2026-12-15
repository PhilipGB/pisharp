#!/usr/bin/env python3
"""Machine-readable evidence for the current verification run.

`./verify` (and `./verify --final`) calls `begin`, records every build/test/check
step with logs and parsed counts, marks the run complete, and then requires
`check` to confirm that the evidence file describes this workspace state and a
fully passing run.  Final delivery additionally requires the final markers,
matrix and audit steps to have passed in the same run.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
import uuid
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_EVIDENCE = ROOT / ".verify" / "verification-evidence.json"

INCLUDE_DIRS = [
    "src", "tests", "spec", "conformance", "scripts", "compat", "docs",
    "tools/oracle-model-data", "tools/bin",
]
INCLUDE_FILES = [
    "verify", "PiSharp.slnx", "Directory.Build.props", "Directory.Packages.props",
]
EXCLUDED_PARTS = {
    ".verify", ".oracle", "reference", "bin", "obj", "__pycache__", ".git",
}
MAX_EVIDENCE_AGE_SECONDS = 24 * 60 * 60
FUTURE_SKEW_SECONDS = 300


def _iso_now() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def _parse_iso(value: Any) -> datetime | None:
    if not isinstance(value, str):
        return None
    try:
        return datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)
    except ValueError:
        return None


def _sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def _is_excluded(path: Path, root: Path) -> bool:
    try:
        rel = path.relative_to(root)
    except ValueError:
        return True
    return any(part in EXCLUDED_PARTS for part in rel.parts)


def compute_inputs_digest(root: Path = ROOT) -> str:
    h = hashlib.sha256()
    entries: list[Path] = []
    for dirname in INCLUDE_DIRS:
        base = root / dirname
        if not base.exists():
            continue
        if base.is_file():
            entries.append(base)
            continue
        for path in base.rglob("*"):
            if path.is_file() and not _is_excluded(path, root):
                entries.append(path)
    for filename in INCLUDE_FILES:
        path = root / filename
        if path.is_file():
            entries.append(path)
    seen: set[str] = set()
    for path in sorted(entries, key=lambda p: p.relative_to(root).as_posix()):
        rel = path.relative_to(root).as_posix()
        if rel in seen:
            continue
        seen.add(rel)
        h.update(rel.encode("utf-8"))
        h.update(b"\0")
        h.update(_sha256_file(path).encode("ascii"))
        h.update(b"\n")
    return h.hexdigest()


def _load(path: Path) -> dict[str, Any] | None:
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except Exception:
        return None
    return data if isinstance(data, dict) else None


def _write(path: Path, data: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=2, sort_keys=True) + "\n", encoding="utf-8")


def cmd_begin(args: argparse.Namespace) -> int:
    evidence = Path(args.evidence)
    if evidence.exists():
        evidence.unlink()
    data = {
        "version": 1,
        "runId": uuid.uuid4().hex,
        "mode": args.mode,
        "status": "running",
        "startedAt": _iso_now(),
        "completedAt": None,
        "gitHead": _git_head(),
        "inputsDigest": compute_inputs_digest(ROOT),
        "matrixDigest": _sha256_file(ROOT / "compat" / "matrix.yaml") if (ROOT / "compat" / "matrix.yaml").is_file() else None,
        "inventoryDigest": _sha256_file(ROOT / "compat" / "inventory.lock.json") if (ROOT / "compat" / "inventory.lock.json").is_file() else None,
        "steps": [],
    }
    _write(evidence, data)
    return 0


def _git_head() -> str | None:
    import subprocess
    try:
        p = subprocess.run(["git", "rev-parse", "HEAD"], cwd=ROOT, capture_output=True, text=True, timeout=10)
        return p.stdout.strip() if p.returncode == 0 else None
    except Exception:
        return None


def cmd_record(args: argparse.Namespace) -> int:
    evidence = Path(args.evidence)
    data = _load(evidence)
    if data is None:
        print(f"evidence: cannot read {evidence}", file=sys.stderr)
        return 1
    summary: Any = {}
    if args.summary_json:
        try:
            summary = json.loads(args.summary_json)
        except Exception:
            summary = {"raw": args.summary_json}
        if not isinstance(summary, dict):
            summary = {"value": summary}
    log_path = Path(args.log) if args.log else None
    log_sha = _sha256_file(log_path) if log_path and log_path.is_file() else None
    step = {
        "name": args.step,
        "status": "passed" if args.exit_code == 0 else "failed",
        "exitCode": args.exit_code,
        "completedAt": _iso_now(),
        "log": str(log_path.relative_to(ROOT)) if log_path and str(log_path).startswith(str(ROOT)) else str(log_path) if log_path else None,
        "logSha256": log_sha,
        "summary": summary,
    }
    steps = [s for s in data.get("steps", []) if isinstance(s, dict)]
    steps = [s for s in steps if s.get("name") != args.step]
    steps.append(step)
    data["steps"] = steps
    _write(evidence, data)
    return 0


def cmd_complete(args: argparse.Namespace) -> int:
    evidence = Path(args.evidence)
    data = _load(evidence)
    if data is None:
        print(f"evidence: cannot read {evidence}", file=sys.stderr)
        return 1
    data["status"] = args.status
    data["completedAt"] = _iso_now()
    if args.status != "passed":
        data["failure"] = args.reason or "verification step failed"
    _write(evidence, data)
    return 0


def cmd_summarize_dotnet(args: argparse.Namespace) -> int:
    text = Path(args.log).read_text(encoding="utf-8", errors="replace")
    pattern = re.compile(
        r"(?:Passed|Failed)!\s*-\s*Failed:\s*(\d+),\s*Passed:\s*(\d+),\s*Skipped:\s*(\d+),\s*Total:\s*(\d+)"
    )
    failed = passed = skipped = total = projects = 0
    for m in pattern.finditer(text):
        projects += 1
        failed += int(m.group(1))
        passed += int(m.group(2))
        skipped += int(m.group(3))
        total += int(m.group(4))
    print(json.dumps({
        "projects": projects,
        "failed": failed,
        "passed": passed,
        "skipped": skipped,
        "total": total,
    }, sort_keys=True))
    return 0


def cmd_summarize_conformance(args: argparse.Namespace) -> int:
    data = _load(Path(args.json))
    if data is None:
        return 1
    summary = {
        "testsRun": data.get("testsRun"),
        "failures": data.get("failures"),
        "errors": data.get("errors"),
        "skipped": data.get("skipped"),
        "expectedFailures": data.get("expectedFailures"),
        "unexpectedSuccesses": data.get("unexpectedSuccesses"),
        "successful": data.get("successful"),
        "durationSeconds": data.get("durationSeconds"),
    }
    print(json.dumps(summary, sort_keys=True))
    return 0


def cmd_summarize_matrix(args: argparse.Namespace) -> int:
    text = Path(args.log).read_text(encoding="utf-8", errors="replace")
    m = re.search(
        r"matrix:\s*(\d+)/(\d+)\s*Verified,\s*(\d+)\s*Open,\s*(\d+)\s*N/A,\s*(\d+)\s*Blocked",
        text,
    )
    if not m:
        return 1
    print(json.dumps({
        "verified": int(m.group(1)),
        "total": int(m.group(2)),
        "open": int(m.group(3)),
        "na": int(m.group(4)),
        "blocked": int(m.group(5)),
    }, sort_keys=True))
    return 0


def cmd_summarize_audit(args: argparse.Namespace) -> int:
    text = Path(args.log).read_text(encoding="utf-8", errors="replace")
    m = re.search(r"audit:\s*(\d+)\s+findings resolved", text)
    if not m:
        return 1
    print(json.dumps({"findingsResolved": int(m.group(1))}, sort_keys=True))
    return 0


def _validate_evidence(data: dict[str, Any], args: argparse.Namespace) -> list[str]:
    errors: list[str] = []
    if data.get("version") != 1:
        errors.append(f"unsupported evidence version {data.get('version')!r}")
    if data.get("status") != "passed":
        errors.append(f"verification run status is {data.get('status')!r}, expected 'passed'")
    if not isinstance(data.get("runId"), str) or not data.get("runId"):
        errors.append("runId missing")
    mode = data.get("mode")
    if args.mode == "final":
        if mode != "final":
            errors.append(f"evidence mode is {mode!r}, expected 'final'")
    elif args.mode == "final-approved-partial":
        if mode != "final-approved-partial":
            errors.append(f"evidence mode is {mode!r}, expected 'final-approved-partial'")
    elif args.mode == "default":
        if mode not in ("default", "final", "final-approved-partial"):
            errors.append(f"evidence mode is {mode!r}")
    started = _parse_iso(data.get("startedAt"))
    completed = _parse_iso(data.get("completedAt"))
    now = datetime.now(timezone.utc)
    if started is None or completed is None:
        errors.append("startedAt/completedAt missing or malformed")
    else:
        if completed < started:
            errors.append("completedAt precedes startedAt")
        age = (now - completed).total_seconds()
        if age > MAX_EVIDENCE_AGE_SECONDS:
            errors.append(f"evidence is stale ({int(age)}s old)")
        if age < -FUTURE_SKEW_SECONDS:
            errors.append("evidence completedAt is in the future")
    current_digest = compute_inputs_digest(ROOT)
    if data.get("inputsDigest") != current_digest:
        errors.append("evidence inputsDigest does not match current workspace files (stale or modified)")
    matrix_path = ROOT / "compat" / "matrix.yaml"
    current_matrix = _sha256_file(matrix_path) if matrix_path.is_file() else None
    if data.get("matrixDigest") != current_matrix:
        errors.append("evidence matrixDigest does not match current compat/matrix.yaml")
    inv_path = ROOT / "compat" / "inventory.lock.json"
    current_inv = _sha256_file(inv_path) if inv_path.is_file() else None
    if data.get("inventoryDigest") != current_inv:
        errors.append("evidence inventoryDigest does not match current compat/inventory.lock.json")
    required = ["oracle", "build", "isolation", "dotnet-tests", "conformance-tests", "specs"]
    if mode in ("final", "final-approved-partial"):
        required += ["final-markers", "final-matrix", "final-audit"]
    steps_list = data.get("steps")
    if not isinstance(steps_list, list) or not steps_list:
        errors.append("steps must be a non-empty list")
        steps_list = []
    steps: dict[str, dict] = {}
    for step in steps_list:
        if not isinstance(step, dict) or not isinstance(step.get("name"), str):
            errors.append("malformed step entry")
            continue
        steps[step["name"]] = step
    for name in required:
        step = steps.get(name)
        if step is None:
            errors.append(f"required verification step missing: {name}")
            continue
        if step.get("status") != "passed" or step.get("exitCode") != 0:
            errors.append(f"verification step did not pass: {name}")
        log_rel = step.get("log")
        if isinstance(log_rel, str) and log_rel:
            log_path = ROOT / log_rel if not Path(log_rel).is_absolute() else Path(log_rel)
            if not log_path.is_file():
                errors.append(f"log file missing for step {name}: {log_rel}")
            elif step.get("logSha256") and _sha256_file(log_path) != step.get("logSha256"):
                errors.append(f"log hash mismatch for step {name}")
    dotnet = steps.get("dotnet-tests", {}).get("summary", {})
    if isinstance(dotnet, dict):
        if dotnet.get("failed", 1) != 0:
            errors.append("dotnet test evidence reports failures")
        if dotnet.get("skipped", 1) != 0:
            errors.append("dotnet test evidence reports skipped tests")
        if dotnet.get("total", 0) <= 0 or dotnet.get("passed") != dotnet.get("total"):
            errors.append("dotnet test evidence does not show a nonzero fully passing run")
        if dotnet.get("projects", 0) < 1:
            errors.append("dotnet test evidence did not parse project results")
    else:
        errors.append("dotnet test summary missing")
    conf = steps.get("conformance-tests", {}).get("summary", {})
    if isinstance(conf, dict):
        if conf.get("failures") != 0 or conf.get("errors") != 0:
            errors.append("conformance test evidence reports failures/errors")
        if conf.get("skipped") != 0:
            errors.append("conformance test evidence reports skipped tests")
        if not isinstance(conf.get("testsRun"), int) or conf["testsRun"] <= 0:
            errors.append("conformance test evidence has no executed tests")
        if conf.get("successful") is not True:
            errors.append("conformance test evidence does not report success")
    else:
        errors.append("conformance test summary missing")
    if mode in ("final", "final-approved-partial"):
        matrix_summary = steps.get("final-matrix", {}).get("summary", {})
        if isinstance(matrix_summary, dict):
            if matrix_summary.get("open", 1) != 0:
                errors.append("final matrix evidence reports Open rows")
            if matrix_summary.get("verified") != matrix_summary.get("total") and mode == "final":
                errors.append("final matrix evidence is not full parity")
        audit_summary = steps.get("final-audit", {}).get("summary", {})
        if isinstance(audit_summary, dict):
            if not isinstance(audit_summary.get("findingsResolved"), int) or audit_summary["findingsResolved"] <= 0:
                errors.append("final audit evidence has no resolved findings")
    return errors


def cmd_check(args: argparse.Namespace) -> int:
    evidence = Path(args.evidence)
    if not evidence.is_file():
        print(f"evidence check FAILED: {evidence} missing (no current verification run evidence)", file=sys.stderr)
        return 1
    data = _load(evidence)
    if data is None:
        print(f"evidence check FAILED: {evidence} is not valid JSON", file=sys.stderr)
        return 1
    errors = _validate_evidence(data, args)
    if errors:
        for error in errors:
            print(f"evidence check FAILED: {error}", file=sys.stderr)
        return 1
    print(
        f"evidence: current verification run passed "
        f"(run {str(data.get('runId'))[:12]}, mode {data.get('mode')}, "
        f"{len(data.get('steps', []))} steps, digest {str(data.get('inputsDigest'))[:12]})"
    )
    return 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    p_begin = sub.add_parser("begin")
    p_begin.add_argument("--mode", choices=["default", "final", "final-approved-partial"], required=True)
    p_begin.add_argument("--evidence", default=str(DEFAULT_EVIDENCE))
    p_begin.set_defaults(func=cmd_begin)

    p_rec = sub.add_parser("record")
    p_rec.add_argument("--evidence", default=str(DEFAULT_EVIDENCE))
    p_rec.add_argument("--step", required=True)
    p_rec.add_argument("--exit-code", type=int, required=True)
    p_rec.add_argument("--log", default=None)
    p_rec.add_argument("--summary-json", default="{}")
    p_rec.set_defaults(func=cmd_record)

    p_complete = sub.add_parser("complete")
    p_complete.add_argument("--evidence", default=str(DEFAULT_EVIDENCE))
    p_complete.add_argument("--status", choices=["passed", "failed"], required=True)
    p_complete.add_argument("--reason", default=None)
    p_complete.set_defaults(func=cmd_complete)

    p_sd = sub.add_parser("summarize-dotnet")
    p_sd.add_argument("--log", required=True)
    p_sd.set_defaults(func=cmd_summarize_dotnet)

    p_sc = sub.add_parser("summarize-conformance")
    p_sc.add_argument("--json", required=True)
    p_sc.set_defaults(func=cmd_summarize_conformance)

    p_sm = sub.add_parser("summarize-matrix")
    p_sm.add_argument("--log", required=True)
    p_sm.set_defaults(func=cmd_summarize_matrix)

    p_sa = sub.add_parser("summarize-audit")
    p_sa.add_argument("--log", required=True)
    p_sa.set_defaults(func=cmd_summarize_audit)

    p_check = sub.add_parser("check")
    p_check.add_argument("--evidence", default=str(DEFAULT_EVIDENCE))
    p_check.add_argument("--mode", choices=["default", "final", "final-approved-partial"], required=True)
    p_check.set_defaults(func=cmd_check)

    args = ap.parse_args(argv)
    return args.func(args)


if __name__ == "__main__":
    raise SystemExit(main())
