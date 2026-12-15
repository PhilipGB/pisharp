#!/usr/bin/env python3
"""Final DONE check for the cold-read audit record.

A fresh agent must be given only spec/ and conformance/ and produce
docs/audits/cold-read.json recording resolved findings. Every gap must be resolved with
evidence before DONE.
"""
from __future__ import annotations

import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent


def main() -> int:
    audit_path = ROOT / "docs" / "audits" / "cold-read.json"
    if not audit_path.exists():
        print("audit check FAILED: docs/audits/cold-read.json missing", file=sys.stderr)
        return 1
    try:
        audit = json.loads(audit_path.read_text(encoding="utf-8"))
    except Exception as exc:
        print(f"audit check FAILED: invalid audit JSON: {exc}", file=sys.stderr)
        return 1
    failures = []
    if audit.get("status") != "resolved":
        failures.append(f"status is {audit.get('status')!r}, expected 'resolved'")
    if not audit.get("auditor"):
        failures.append("auditor missing")
    if not audit.get("date"):
        failures.append("date missing")
    findings = audit.get("findings")
    if not isinstance(findings, list) or not findings:
        failures.append("findings must be a non-empty list")
        findings = []
    for idx, finding in enumerate(findings):
        if not isinstance(finding, dict):
            failures.append(f"finding[{idx}] must be an object")
            continue
        if finding.get("resolved") is not True:
            failures.append(f"finding[{idx}] unresolved: {finding.get('description', '')}")
        if not finding.get("evidence"):
            failures.append(f"finding[{idx}] missing resolution evidence")
    if failures:
        for f in failures:
            print(f"audit check FAILED: {f}", file=sys.stderr)
        return 1
    print(f"audit: {len(findings)} findings resolved")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
