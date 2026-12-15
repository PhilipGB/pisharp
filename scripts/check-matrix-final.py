#!/usr/bin/env python3
"""Final DONE check for compat/matrix.yaml.

Modes:
  default / --full        full behavioural parity required: every row Verified
  --approved-partial      allow N/A/Blocked rows only with a recorded user
                          approval; reports approved partial delivery, NOT parity

Verification requirements:
- YAML is loaded with duplicate-key rejection (matrix and approvals).
- reference.commit must equal the pinned reference SHA.
- Every row's spec file exists and every fragment is an explicit `{#anchor}`
  on a Markdown heading.
- Every row's test/evidence paths exist and stay inside the repository.
- Verified rows must have discovery-backed test evidence: fixture evidence
  must include scenario.json + expected.json and a matching category test file
  (`conformance/tests/test_<category>.py`) that executes it; test-file
  evidence must be a real unittest/xUnit test source with at least one test.
- N/A/Blocked rows require recorded approval in compat/approvals.yaml with
  approver, date and reason, plus existing evidence.
"""
from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from verification_common import (  # noqa: E402
    PINNED_REFERENCE_SHA,
    DuplicateKeyError,
    heading_anchors,
    load_yaml_strict,
    repo_path,
)

VALID_STATUSES = {"Open", "Verified", "N/A", "Blocked"}
TEST_FILE_RE = re.compile(r"^test_[A-Za-z0-9_]+\.py$")
ISO_DATE_RE = re.compile(r"^\d{4}-\d{2}-\d{2}$")


def _string_list(value) -> list[str]:
    if value is None:
        return []
    if isinstance(value, str):
        return [value] if value else []
    if isinstance(value, list):
        out = []
        for item in value:
            if not isinstance(item, str) or not item:
                raise ValueError(f"expected non-empty string in list, got {item!r}")
            out.append(item)
        return out
    raise ValueError(f"expected string or list of strings, got {type(value).__name__}")


def _validate_fixture_evidence(root: Path, path_text: str, errors: list[str], rid: str) -> bool:
    fixture = repo_path(root, path_text)
    if fixture is None or not fixture.is_dir():
        errors.append(f"{rid}: fixture evidence path does not exist: {path_text}")
        return False
    scenario_path = fixture / "scenario.json"
    expected_path = fixture / "expected.json"
    if not scenario_path.is_file():
        errors.append(f"{rid}: fixture evidence missing scenario.json: {path_text}")
        return False
    if not expected_path.is_file():
        errors.append(f"{rid}: fixture evidence missing expected.json: {path_text}")
        return False
    try:
        scenario = json.loads(scenario_path.read_text(encoding="utf-8"))
        expected = json.loads(expected_path.read_text(encoding="utf-8"))
    except Exception as exc:
        errors.append(f"{rid}: invalid fixture JSON in {path_text}: {exc}")
        return False
    if not isinstance(scenario, dict) or not isinstance(expected, dict):
        errors.append(f"{rid}: fixture JSON must be objects: {path_text}")
        return False
    category = scenario.get("category")
    if not isinstance(category, str) or not category:
        errors.append(f"{rid}: fixture {path_text} has no category")
        return False
    category_test = root / "conformance" / "tests" / f"test_{category}.py"
    if not category_test.is_file():
        errors.append(f"{rid}: fixture {path_text} category {category!r} has no test file")
        return False
    test_text = category_test.read_text(encoding="utf-8")
    # The category test must actually run this fixture's category (or name it directly).
    fixture_name = fixture.name
    if f'run_category("{category}")' not in test_text and f"run_category('{category}')" not in test_text and fixture_name not in test_text:
        errors.append(
            f"{rid}: category test {category_test.relative_to(root)} does not execute category {category!r}"
        )
        return False
    if "def test_" not in test_text:
        errors.append(f"{rid}: category test {category_test.relative_to(root)} has no test method")
        return False
    return True


def _validate_test_source(root: Path, path_text: str, errors: list[str], rid: str) -> bool:
    spec_path = path_text.split("#", 1)[0]
    path = repo_path(root, spec_path)
    if path is None or not path.exists():
        errors.append(f"{rid}: test path does not exist: {spec_path}")
        return False
    if path.is_dir():
        # A fixture directory used in `tests` is validated as fixture evidence.
        return _validate_fixture_evidence(root, spec_path, errors, rid)
    if path.suffix == ".py":
        if path.parent != root / "conformance" / "tests" or not TEST_FILE_RE.match(path.name):
            errors.append(f"{rid}: Python test evidence must be a discovered conformance/tests/test_*.py file: {spec_path}")
            return False
        text = path.read_text(encoding="utf-8")
        if "def test_" not in text or "unittest" not in text:
            errors.append(f"{rid}: Python test file has no unittest test: {spec_path}")
            return False
        if re.search(r"@unittest\.skip|skipTest\(|unittest\.skipIf\(|unittest\.skipUnless\(", text):
            errors.append(f"{rid}: skipped Python tests are not valid passing evidence: {spec_path}")
            return False
        return True
    if path.suffix == ".cs":
        text = path.read_text(encoding="utf-8")
        if "[Fact" not in text and "[Theory" not in text:
            errors.append(f"{rid}: C# test file has no xUnit test: {spec_path}")
            return False
        if re.search(r"Skip\s*=", text):
            errors.append(f"{rid}: skipped C# tests are not valid passing evidence: {spec_path}")
            return False
        return True
    errors.append(f"{rid}: test evidence is not a test source or fixture: {spec_path}")
    return False


def _validate_evidence_path(root: Path, path_text: str, errors: list[str], rid: str) -> bool:
    base = path_text.split("#", 1)[0].split("::", 1)[0]
    path = repo_path(root, base)
    if path is None or not path.exists():
        errors.append(f"{rid}: evidence path does not exist: {base}")
        return False
    if path.is_dir():
        if (path / "scenario.json").exists() or (path / "expected.json").exists() or path.parent == root / "conformance" / "fixtures":
            return _validate_fixture_evidence(root, base, errors, rid)
        # Allow evidence directories only if they contain at least one file.
        if not any(p.is_file() for p in path.rglob("*")):
            errors.append(f"{rid}: evidence directory is empty: {base}")
            return False
        return True
    if not path.is_file():
        errors.append(f"{rid}: evidence path is not a file: {base}")
        return False
    if path.stat().st_size == 0:
        errors.append(f"{rid}: evidence file is empty: {base}")
        return False
    return True


def _load_approvals(root: Path, errors: list[str]) -> dict[str, dict]:
    approvals: dict[str, dict] = {}
    path = root / "compat" / "approvals.yaml"
    if not path.exists():
        return approvals
    try:
        data = load_yaml_strict(path)
    except (ValueError, DuplicateKeyError) as exc:
        errors.append(f"compat/approvals.yaml: {exc}")
        return approvals
    if not isinstance(data, dict):
        errors.append("compat/approvals.yaml: root must be a mapping")
        return approvals
    items = data.get("approvals", [])
    if items is None:
        items = []
    if not isinstance(items, list):
        errors.append("compat/approvals.yaml: approvals must be a list")
        return approvals
    for idx, item in enumerate(items):
        if not isinstance(item, dict):
            errors.append(f"compat/approvals.yaml: approvals[{idx}] must be a mapping")
            continue
        if item.get("approved") is not True:
            continue
        approver = item.get("approver") or item.get("approvedBy") or item.get("approved_by")
        date = item.get("date")
        reason = item.get("reason") or item.get("scope")
        rows = item.get("rows")
        approval_type = item.get("type", "row-exception")
        if not isinstance(approver, str) or not approver.strip():
            errors.append(f"compat/approvals.yaml: approvals[{idx}] approved=true missing approver")
            continue
        if not isinstance(date, str):
            iso = getattr(date, "isoformat", None)
            date = iso() if callable(iso) else date
        if not isinstance(date, str) or not ISO_DATE_RE.match(date):
            errors.append(f"compat/approvals.yaml: approvals[{idx}] approved=true missing YYYY-MM-DD date")
            continue
        if not isinstance(reason, str) or not reason.strip():
            errors.append(f"compat/approvals.yaml: approvals[{idx}] approved=true missing reason/scope")
            continue
        if approval_type in ("row-exception", "na", "blocked", "scope-exception"):
            if not isinstance(rows, list) or not rows or not all(isinstance(r, str) and r for r in rows):
                errors.append(f"compat/approvals.yaml: approvals[{idx}] approved=true requires non-empty rows")
                continue
        if rows is not None:
            if not isinstance(rows, list) or not rows or not all(isinstance(r, str) and r for r in rows):
                errors.append(f"compat/approvals.yaml: approvals[{idx}] rows must be a non-empty string list when present")
                continue
            for rid in rows:
                if rid in approvals:
                    errors.append(f"compat/approvals.yaml: duplicate approval for row {rid}")
                approvals[rid] = item
    return approvals


def _validate_inventory_lock(root: Path, rows: list[Any], errors: list[str]) -> None:
    """Protect the contract inventory from silent deletion or identity rewrites."""
    lock_path = root / "compat" / "inventory.lock.json"
    if not lock_path.is_file():
        errors.append("matrix: compat/inventory.lock.json missing (contract inventory not locked)")
        return
    try:
        lock = json.loads(lock_path.read_text(encoding="utf-8"))
    except Exception as exc:
        errors.append(f"compat/inventory.lock.json: invalid JSON: {exc}")
        return
    if not isinstance(lock, dict):
        errors.append("compat/inventory.lock.json: root must be an object")
        return
    if lock.get("version") != 1:
        errors.append(f"compat/inventory.lock.json: unsupported version {lock.get('version')!r}")
    if lock.get("referenceCommit") != PINNED_REFERENCE_SHA:
        errors.append("compat/inventory.lock.json: referenceCommit must equal pinned reference SHA")
    baseline = lock.get("rows")
    if not isinstance(baseline, list) or not baseline:
        errors.append("compat/inventory.lock.json: rows must be a non-empty list")
        return
    current: dict[str, dict] = {}
    for row in rows:
        if isinstance(row, dict) and isinstance(row.get("id"), str):
            current.setdefault(row["id"], row)
    seen_baseline: set[str] = set()
    for idx, entry in enumerate(baseline):
        if not isinstance(entry, dict) or not isinstance(entry.get("id"), str) or not entry.get("id"):
            errors.append(f"compat/inventory.lock.json: rows[{idx}] missing id")
            continue
        rid = entry["id"]
        if rid in seen_baseline:
            errors.append(f"compat/inventory.lock.json: duplicate baseline row id {rid}")
            continue
        seen_baseline.add(rid)
        row = current.get(rid)
        if row is None:
            errors.append(f"matrix: inventory row removed: {rid} (restore it or update compat/inventory.lock.json deliberately)")
            continue
        for field in ("title", "package", "source"):
            if rid in current and entry.get(field) != row.get(field):
                errors.append(
                    f"matrix: inventory row {rid} changed {field} without updating compat/inventory.lock.json"
                )
    if len(current) < len(baseline):
        errors.append(
            f"matrix: inventory has {len(current)} rows but baseline lock requires at least {len(baseline)}"
        )


def validate_matrix(root: Path, allow_approved_partial: bool = False) -> tuple[list[str], dict[str, int], str]:
    errors: list[str] = []
    matrix_path = root / "compat" / "matrix.yaml"
    if not matrix_path.exists():
        return ["compat/matrix.yaml missing"], {"Verified": 0, "Open": 0, "N/A": 0, "Blocked": 0}, "none"
    try:
        data = load_yaml_strict(matrix_path)
    except (ValueError, DuplicateKeyError) as exc:
        return [f"compat/matrix.yaml: {exc}"], {"Verified": 0, "Open": 0, "N/A": 0, "Blocked": 0}, "none"
    if not isinstance(data, dict):
        return ["compat/matrix.yaml: root must be a mapping"], {"Verified": 0, "Open": 0, "N/A": 0, "Blocked": 0}, "none"
    ref = data.get("reference")
    if not isinstance(ref, dict):
        errors.append("matrix: missing reference mapping")
    else:
        if ref.get("commit") != PINNED_REFERENCE_SHA:
            errors.append(
                f"matrix: reference.commit is {ref.get('commit')!r}, expected pinned {PINNED_REFERENCE_SHA}"
            )
        if ref.get("package_version") != "1.10.0":
            errors.append(f"matrix: reference.package_version is {ref.get('package_version')!r}, expected '1.10.0'")
    rows = data.get("rows")
    if not isinstance(rows, list) or not rows:
        errors.append("matrix has no rows")
        rows = []
    _validate_inventory_lock(root, rows, errors)
    approvals = _load_approvals(root, errors)
    counts = {"Verified": 0, "Open": 0, "N/A": 0, "Blocked": 0}
    seen: set[str] = set()
    for index, row in enumerate(rows):
        if not isinstance(row, dict):
            errors.append(f"rows[{index}]: must be a mapping")
            continue
        rid = row.get("id")
        if not isinstance(rid, str) or not rid:
            errors.append(f"rows[{index}]: missing id")
            continue
        if rid in seen:
            errors.append(f"{rid}: duplicate row id")
        seen.add(rid)
        for field in ("title", "package", "source", "spec", "status"):
            if not isinstance(row.get(field), str) or not row.get(field, "").strip():
                errors.append(f"{rid}: missing required field {field}")
        status = row.get("status")
        if status not in VALID_STATUSES:
            errors.append(f"{rid}: status is {status!r}, expected Verified/N/A/Blocked/Open")
            status = None
        if isinstance(status, str) and status in counts:
            counts[status] += 1

        spec = row.get("spec")
        if isinstance(spec, str) and spec:
            spec_file, sep, anchor = spec.partition("#")
            spec_path = repo_path(root, spec_file)
            if spec_path is None or not spec_path.is_file() or not spec_file.startswith("spec/"):
                errors.append(f"{rid}: spec file does not exist: {spec_file}")
            else:
                if sep:
                    anchors = heading_anchors(spec_path.read_text(encoding="utf-8"))
                    if anchor not in anchors:
                        errors.append(f"{rid}: missing explicit heading anchor #{anchor} in {spec_file}")

        try:
            test_paths = _string_list(row.get("tests"))
        except ValueError as exc:
            errors.append(f"{rid}: tests: {exc}")
            test_paths = []
        try:
            evidence_paths = _string_list(row.get("evidence"))
        except ValueError as exc:
            errors.append(f"{rid}: evidence: {exc}")
            evidence_paths = []
        try:
            blocked_evidence = _string_list(row.get("blockedEvidence"))
        except ValueError as exc:
            errors.append(f"{rid}: blockedEvidence: {exc}")
            blocked_evidence = []

        # Existing paths on all rows must resolve; Verified rows additionally need
        # actual test-source/fixture evidence.
        test_validity = []
        for test_path in test_paths:
            if status == "Verified":
                test_validity.append(_validate_test_source(root, test_path, errors, rid))
            else:
                base = test_path.split("#", 1)[0]
                p = repo_path(root, base)
                if p is None or not p.exists():
                    errors.append(f"{rid}: test path does not exist: {base}")
        for ev in evidence_paths:
            if status == "Verified":
                _validate_evidence_path(root, ev, errors, rid)
            else:
                base = ev.split("#", 1)[0].split("::", 1)[0]
                p = repo_path(root, base)
                if p is None or not p.exists():
                    errors.append(f"{rid}: evidence path does not exist: {base}")
        for ev in blocked_evidence:
            base = ev.split("#", 1)[0]
            p = repo_path(root, base)
            if p is None or not p.exists():
                errors.append(f"{rid}: blockedEvidence path does not exist: {base}")

        all_evidence = test_paths + evidence_paths
        if status == "Verified":
            if not all_evidence:
                errors.append(f"{rid}: Verified without test/fixture evidence")
            elif not any(test_validity):
                # Evidence entries may themselves be valid fixtures; require at least one fixture/evidence to validate as test backing.
                fixture_backed = any(
                    (lambda p: p is not None and p.is_dir())(repo_path(root, e.split("#", 1)[0].split("::", 1)[0]))
                    for e in evidence_paths
                )
                if not fixture_backed:
                    errors.append(f"{rid}: Verified without actual test evidence (test file or fixture-backed category test)")
            # Require at least one valid fixture/test path among tests + evidence.
            if all_evidence:
                validated_fixture = 0
                for item in all_evidence:
                    base = item.split("#", 1)[0].split("::", 1)[0]
                    p = repo_path(root, base)
                    if p is not None and p.is_dir() and (p / "scenario.json").exists():
                        # Errors already recorded by validation; count non-empty valid structure.
                        if (p / "expected.json").exists():
                            validated_fixture += 1
                if validated_fixture == 0 and not any(test_validity):
                    errors.append(f"{rid}: Verified without any valid fixture or test evidence")
        elif status in ("N/A", "Blocked"):
            if not allow_approved_partial:
                errors.append(
                    f"{rid}: status {status} is approved partial delivery, not full behavioural parity "
                    "(use --approved-partial to check partial delivery)"
                )
            if rid not in approvals:
                errors.append(f"{rid}: status {status} requires recorded user approval in compat/approvals.yaml")
            if not blocked_evidence and not evidence_paths:
                errors.append(f"{rid}: status {status} requires evidence")
        elif status == "Open":
            if allow_approved_partial:
                # Open rows are still incomplete even for partial delivery delivery checks;
                # they are simply reported in counts.
                pass
    if counts["Open"]:
        if allow_approved_partial:
            errors.append(
                f"matrix: {counts['Open']} Open row(s) remain; approved partial delivery requires every row to be Verified or user-approved N/A/Blocked"
            )
        else:
            errors.append(f"matrix: {counts['Open']} Open row(s) remain; full behavioural parity is not complete")
    if counts["N/A"] or counts["Blocked"]:
        if allow_approved_partial:
            label = "approved partial delivery (NOT full behavioural parity)"
        else:
            label = "not full behavioural parity"
    elif errors:
        label = "invalid"
    elif counts["Open"] == 0:
        label = "full behavioural parity"
    else:
        label = "incomplete"
    return errors, counts, label


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", default=str(Path(__file__).resolve().parent.parent))
    parser.add_argument("--approved-partial", action="store_true")
    parser.add_argument("--full", action="store_true")
    args = parser.parse_args(argv)
    if args.approved_partial and args.full:
        parser.error("--approved-partial and --full are mutually exclusive")
    root = Path(args.root).resolve()
    errors, counts, label = validate_matrix(root, allow_approved_partial=args.approved_partial)
    if errors:
        for error in errors:
            print(f"matrix check FAILED: {error}", file=sys.stderr)
        return 1
    total = sum(counts.values())
    print(
        f"matrix: {counts['Verified']}/{total} Verified, {counts['Open']} Open, "
        f"{counts['N/A']} N/A, {counts['Blocked']} Blocked — {label}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
