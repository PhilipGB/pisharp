#!/usr/bin/env python3
"""Final DONE check for the cold-read audit record.

The cold-read audit is performed by an independent reviewer given only spec/
and conformance/ (no source code, no reference checkout). Resolution evidence
for every finding must exist in the repository and be independently
verifiable:

- top-level: status=resolved, auditor (independent identity), date (YYYY-MM-DD),
  referenceCommit equal to the pinned commit, scope includes "spec/" and
  "conformance/", findings is a non-empty list;
- each finding: unique id, non-empty description, resolved=true, resolution
  non-empty, and evidence as a non-empty list of repository paths or evidence
  objects;
- each evidence entry must resolve inside the repository, exist, be non-empty,
  and may include sha256 (verified against file bytes), contains (verified
  substring), line (1-based line within the file), test (a test file that
  exists and contains a test), matrixRow (row exists in compat/matrix.yaml,
  is Verified, and its spec/evidence resolve).
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from verification_common import (  # noqa: E402
    PINNED_REFERENCE_SHA,
    DuplicateKeyError,
    load_yaml_strict,
    repo_path,
)

ISO_DATE_RE = re.compile(r"^\d{4}-\d{2}-\d{2}$")
HEX64_RE = re.compile(r"^[0-9a-f]{64}$")


def _check_evidence(root: Path, rid: str, item, findings: list[str]) -> bool:
    if isinstance(item, str):
        item = {"path": item}
    if not isinstance(item, dict):
        findings.append(f"{rid}: evidence entry must be a repository path string or object")
        return False
    path_text = item.get("path")
    if not isinstance(path_text, str) or not path_text:
        findings.append(f"{rid}: evidence entry missing path")
        return False
    path = repo_path(root, path_text)
    if path is None or not path.exists():
        findings.append(f"{rid}: evidence path does not exist: {path_text}")
        return False
    if path.is_dir():
        if not any(p.is_file() and p.stat().st_size > 0 for p in path.rglob("*")):
            findings.append(f"{rid}: evidence directory has no non-empty files: {path_text}")
            return False
        return True
    if not path.is_file():
        findings.append(f"{rid}: evidence path is not a file: {path_text}")
        return False
    if path.stat().st_size == 0:
        findings.append(f"{rid}: evidence file is empty: {path_text}")
        return False
    data = path.read_bytes()
    sha = item.get("sha256")
    if sha is not None:
        if not isinstance(sha, str) or not HEX64_RE.match(sha):
            findings.append(f"{rid}: evidence sha256 must be 64 lowercase hex chars: {path_text}")
            return False
        actual = hashlib.sha256(data).hexdigest()
        if actual != sha:
            findings.append(f"{rid}: evidence sha256 mismatch for {path_text}")
            return False
    try:
        text = data.decode("utf-8")
    except UnicodeDecodeError:
        text = None
    if "contains" in item:
        needle = item.get("contains")
        if not isinstance(needle, str) or not needle:
            findings.append(f"{rid}: evidence contains must be a non-empty string: {path_text}")
            return False
        if text is None or needle not in text:
            findings.append(f"{rid}: evidence does not contain {needle!r}: {path_text}")
            return False
    if "line" in item:
        line_no = item.get("line")
        if not isinstance(line_no, int) or isinstance(line_no, bool) or line_no < 1:
            findings.append(f"{rid}: evidence line must be a positive integer: {path_text}")
            return False
        if text is None or line_no > len(text.splitlines()):
            findings.append(f"{rid}: evidence line {line_no} out of range for {path_text}")
            return False
    if "test" in item:
        test_path = item.get("test")
        if not isinstance(test_path, str) or not test_path:
            findings.append(f"{rid}: evidence test must be a repo-relative path")
            return False
        tp = repo_path(root, test_path)
        if tp is None or not tp.is_file():
            findings.append(f"{rid}: evidence test file missing: {test_path}")
            return False
        test_text = tp.read_text(encoding="utf-8", errors="replace")
        if not re.search(r"\bdef test_|\b\[Fact\b|\b\[Theory\b", test_text):
            findings.append(f"{rid}: evidence test file contains no test: {test_path}")
            return False
    if "matrixRow" in item:
        row_id = item.get("matrixRow")
        if not isinstance(row_id, str) or not row_id:
            findings.append(f"{rid}: evidence matrixRow must be a row id")
            return False
        matrix_path = root / "compat" / "matrix.yaml"
        try:
            matrix = load_yaml_strict(matrix_path)
        except (OSError, ValueError, DuplicateKeyError) as exc:
            findings.append(f"{rid}: cannot verify matrixRow {row_id}: {exc}")
            return False
        rows = matrix.get("rows", []) if isinstance(matrix, dict) else []
        row = next((r for r in rows if isinstance(r, dict) and r.get("id") == row_id), None)
        if row is None:
            findings.append(f"{rid}: evidence matrixRow does not exist: {row_id}")
            return False
        if row.get("status") != "Verified":
            findings.append(f"{rid}: evidence matrixRow is not Verified: {row_id}")
            return False
        spec_file = str(row.get("spec", "")).split("#", 1)[0]
        sp = repo_path(root, spec_file)
        if sp is None or not sp.is_file():
            findings.append(f"{rid}: evidence matrixRow spec missing: {spec_file}")
            return False
    return True


def validate_audit(root: Path, audit_path: Path | None = None) -> list[str]:
    path = audit_path or (root / "docs" / "audits" / "cold-read.json")
    if not path.exists():
        return ["docs/audits/cold-read.json missing"]
    try:
        audit = json.loads(path.read_text(encoding="utf-8"))
    except Exception as exc:
        return [f"invalid audit JSON: {exc}"]
    if not isinstance(audit, dict):
        return ["audit record must be a JSON object"]
    failures: list[str] = []
    if audit.get("status") != "resolved":
        failures.append(f"status is {audit.get('status')!r}, expected 'resolved'")
    if not isinstance(audit.get("auditor"), str) or not audit.get("auditor", "").strip():
        failures.append("auditor missing")
    if not isinstance(audit.get("independent"), bool) or audit.get("independent") is not True:
        failures.append("independent must be true (fresh agent with spec/ + conformance/ only)")
    date = audit.get("date")
    if not isinstance(date, str) or not ISO_DATE_RE.match(date):
        failures.append("date missing or not YYYY-MM-DD")
    if audit.get("referenceCommit") != PINNED_REFERENCE_SHA:
        failures.append(f"referenceCommit must equal pinned {PINNED_REFERENCE_SHA}")
    scope = audit.get("scope")
    if not isinstance(scope, list) or "spec/" not in scope or "conformance/" not in scope:
        failures.append("scope must include 'spec/' and 'conformance/'")
    inputs = audit.get("inputs")
    if inputs is not None:
        if not isinstance(inputs, list) or any(not isinstance(x, str) for x in inputs):
            failures.append("inputs must be a list of paths")
        else:
            bad = [x for x in inputs if not (x.startswith("spec/") or x.startswith("conformance/"))]
            if bad:
                failures.append(f"cold-read inputs must be limited to spec/ and conformance/: {bad}")
    findings = audit.get("findings")
    if not isinstance(findings, list) or not findings:
        failures.append("findings must be a non-empty list")
        findings = []
    seen: set[str] = set()
    for idx, finding in enumerate(findings):
        if not isinstance(finding, dict):
            failures.append(f"finding[{idx}] must be an object")
            continue
        fid = finding.get("id") or f"finding[{idx}]"
        if "id" in finding:
            if not isinstance(fid, str) or not fid:
                failures.append(f"{fid}: finding id must be a non-empty string")
            elif fid in seen:
                failures.append(f"{fid}: duplicate finding id")
            else:
                seen.add(fid)
        desc = finding.get("description")
        if not isinstance(desc, str) or not desc.strip():
            failures.append(f"{fid}: description missing")
        if finding.get("resolved") is not True:
            failures.append(f"{fid}: unresolved: {desc or ''}")
        resolution = finding.get("resolution")
        if resolution is not None and (not isinstance(resolution, str) or not resolution.strip()):
            failures.append(f"{fid}: resolution must be a non-empty description")
        evidence = finding.get("evidence")
        if isinstance(evidence, (str, dict)):
            evidence = [evidence]
        if not isinstance(evidence, list) or not evidence:
            failures.append(f"{fid}: missing resolution evidence")
            continue
        for eidx, item in enumerate(evidence):
            if not _check_evidence(root, f"{fid}.evidence[{eidx}]", item, failures):
                continue
    return failures


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", default=str(Path(__file__).resolve().parent.parent))
    parser.add_argument("--audit", default=None)
    args = parser.parse_args(argv)
    root = Path(args.root).resolve()
    audit_path = Path(args.audit).resolve() if args.audit else None
    failures = validate_audit(root, audit_path)
    if failures:
        for failure in failures:
            print(f"audit check FAILED: {failure}", file=sys.stderr)
        return 1
    audit = json.loads((audit_path or root / "docs" / "audits" / "cold-read.json").read_text(encoding="utf-8"))
    print(f"audit: {len(audit.get('findings', []))} findings resolved with verified evidence")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
