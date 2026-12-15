#!/usr/bin/env python3
"""Final DONE check for compat/matrix.yaml.

Requires every row to be Verified/N/A/Blocked. Verified rows need existing evidence paths
(test/fixture) and a spec file with the referenced anchor. N/A and Blocked rows require a
recorded user approval in compat/approvals.yaml.
"""
from __future__ import annotations

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent


def load_yaml(path: Path):
    try:
        import yaml
    except ImportError:
        print("PyYAML is required", file=sys.stderr)
        raise SystemExit(2)
    return yaml.safe_load(path.read_text(encoding="utf-8"))


def anchor_exists(spec_path: Path, anchor: str | None) -> tuple[bool, str]:
    if not spec_path.exists():
        return False, f"missing spec file {spec_path.relative_to(ROOT)}"
    if not anchor:
        return True, ""
    text = spec_path.read_text(encoding="utf-8")
    if re.search(r"\{#" + re.escape(anchor) + r"\}", text) or re.search(r"\b" + re.escape(anchor) + r"\b", text):
        return True, ""
    return False, f"missing anchor #{anchor} in {spec_path.relative_to(ROOT)}"


def main() -> int:
    matrix_path = ROOT / "compat" / "matrix.yaml"
    data = load_yaml(matrix_path)
    failures: list[str] = []
    approvals = {}
    approval_path = ROOT / "compat" / "approvals.yaml"
    if approval_path.exists():
        approval_data = load_yaml(approval_path)
        for item in approval_data.get("approvals", []) if isinstance(approval_data, dict) else []:
            if isinstance(item, dict) and item.get("approved") is True:
                for rid in item.get("rows", []):
                    approvals[rid] = item
    rows = data.get("rows", [])
    if not rows:
        failures.append("matrix has no rows")
    seen = set()
    for row in rows:
        rid = row.get("id", "<missing id>")
        if rid in seen:
            failures.append(f"{rid}: duplicate row id")
        seen.add(rid)
        status = row.get("status")
        if status not in ("Verified", "N/A", "Blocked"):
            failures.append(f"{rid}: status is {status!r}, expected Verified/N/A/Blocked")
            continue
        spec = str(row.get("spec", ""))
        spec_file, _, anchor = spec.partition("#")
        ok, msg = anchor_exists(ROOT / spec_file, anchor or None)
        if not ok:
            failures.append(f"{rid}: {msg}")
        tests = row.get("tests")
        test_paths = tests if isinstance(tests, list) else [tests] if tests else []
        test_paths = [str(t) for t in test_paths if t]
        evidence = row.get("evidence") or []
        evidence = evidence if isinstance(evidence, list) else [evidence]
        all_evidence = test_paths + [str(e) for e in evidence if e]
        if status == "Verified":
            if not all_evidence:
                failures.append(f"{rid}: Verified without test/fixture evidence")
            for item in all_evidence:
                path_text = item.split("#", 1)[0].split("::", 1)[0]
                if not (ROOT / path_text).exists():
                    failures.append(f"{rid}: evidence path does not exist: {path_text}")
        else:
            if rid not in approvals:
                failures.append(f"{rid}: status {status} requires recorded user approval in compat/approvals.yaml")
            if not row.get("blockedEvidence") and not evidence:
                failures.append(f"{rid}: status {status} requires evidence")
    if failures:
        for f in failures:
            print(f"matrix check FAILED: {f}", file=sys.stderr)
        return 1
    print(f"matrix: {len(rows)} rows verified/approved")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
