"""Regression tests for verification scripts (strict YAML, matrix, audit, specs)."""
from __future__ import annotations

import hashlib
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent.parent
sys.path.insert(0, str(ROOT / "scripts"))
from verification_common import PINNED_REFERENCE_SHA, load_yaml_strict  # noqa: E402
import importlib.util  # noqa: E402


def _load_script(name: str):
    spec = importlib.util.spec_from_file_location(name.replace("-", "_"), ROOT / "scripts" / name)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


matrix_mod = _load_script("check-matrix-final.py")
audit_mod = _load_script("check-audit.py")
specs_mod = _load_script("check-specs.py")


def make_minimal_root(root: Path, rows: list[dict] | None = None, specs: dict[str, str] | None = None) -> None:
    (root / "compat").mkdir(parents=True, exist_ok=True)
    (root / "spec").mkdir(parents=True, exist_ok=True)
    (root / "conformance" / "tests").mkdir(parents=True, exist_ok=True)
    (root / "conformance" / "fixtures").mkdir(parents=True, exist_ok=True)
    if specs is None:
        specs = {"spec/foo.md": "# Foo\n\n## Prompt {#prompt}\n\nText.\n"}
    for rel, content in specs.items():
        p = root / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(content, encoding="utf-8")
    rows = rows if rows is not None else [
        {
            "id": "X-001", "title": "Test", "package": "x", "source": "internal",
            "spec": "spec/foo.md#prompt", "status": "Verified",
            "tests": "conformance/tests/test_modes.py",
            "evidence": ["conformance/fixtures/demo"],
        }
    ]
    # Build matrix YAML manually to avoid depending on an emitter for duplicate-key tests.
    lines = [
        "version: 1",
        "reference:",
        f"  commit: {PINNED_REFERENCE_SHA}",
        "  package_version: 1.10.0",
        "  license: MIT",
        "rows:",
    ]
    for row in rows:
        lines.append(f"  - id: {row['id']}")
        for key in ("title", "package", "source", "spec", "tests", "evidence", "blockedEvidence", "status"):
            if key not in row:
                continue
            val = row[key]
            if isinstance(val, list):
                rendered = "[" + ", ".join(repr(v) for v in val) + "]"
            elif isinstance(val, str):
                rendered = repr(val)
            else:
                rendered = str(val)
            lines.append(f"    {key}: {rendered}")
    (root / "compat" / "matrix.yaml").write_text("\n".join(lines) + "\n", encoding="utf-8")


def add_valid_fixture(root: Path, name: str = "demo", category: str = "modes") -> None:
    (root / "conformance" / "tests").mkdir(parents=True, exist_ok=True)
    fixture = root / "conformance" / "fixtures" / name
    fixture.mkdir(parents=True, exist_ok=True)
    (fixture / "scenario.json").write_text(json.dumps({"category": category}), encoding="utf-8")
    (fixture / "expected.json").write_text(json.dumps({"exit_code": 0}), encoding="utf-8")
    test = root / "conformance" / "tests" / f"test_{category}.py"
    test.write_text(
        "import unittest\nfrom _common import run_category\n"
        f"class T(unittest.TestCase):\n    def test_category(self):\n        run_category(\"{category}\")\n",
        encoding="utf-8",
    )


class VerificationScriptTests(unittest.TestCase):
    def test_duplicate_yaml_keys_rejected(self):
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "dup.yaml"
            p.write_text("a: 1\na: 2\n", encoding="utf-8")
            with self.assertRaises(Exception) as ctx:
                load_yaml_strict(p)
            self.assertIn("duplicate YAML key", str(ctx.exception))

    def test_loose_spec_word_is_not_a_valid_anchor(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            make_minimal_root(root, rows=[{
                "id": "X-001", "title": "Test", "package": "x", "source": "x",
                "spec": "spec/foo.md#prompt", "status": "Open",
            }], specs={"spec/foo.md": "# Foo\n\n## Prompt\n\nText mentioning #prompt in prose.\n"})
            errors, counts, _ = matrix_mod.validate_matrix(root, allow_approved_partial=True)
            self.assertTrue(any("missing explicit heading anchor #prompt" in e for e in errors), errors)
            (root / "spec" / "foo.md").write_text("# Foo\n\n## Prompt {#prompt}\n", encoding="utf-8")
            errors, _, _ = matrix_mod.validate_matrix(root, allow_approved_partial=True)
            self.assertEqual(errors, ["matrix: 1 Open row(s) remain; approved partial delivery requires every row to be Verified or user-approved N/A/Blocked"])

    def test_verified_requires_real_passing_test_evidence(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            add_valid_fixture(root)
            make_minimal_root(root)
            errors, _, label = matrix_mod.validate_matrix(root)
            self.assertEqual(errors, [], errors)
            self.assertEqual(label, "full behavioural parity")
            # A verified row pointing at a non-test file must fail.
            make_minimal_root(root, rows=[{
                "id": "X-001", "title": "Test", "package": "x", "source": "x",
                "spec": "spec/foo.md#prompt", "status": "Verified",
                "tests": "spec/foo.md", "evidence": ["conformance/fixtures/demo"],
            }])
            errors, _, _ = matrix_mod.validate_matrix(root)
            self.assertTrue(any("test evidence" in e for e in errors), errors)
            # Missing expected.json must fail.
            (root / "conformance" / "fixtures" / "demo" / "expected.json").unlink()
            make_minimal_root(root)
            errors, _, _ = matrix_mod.validate_matrix(root)
            self.assertTrue(any("missing expected.json" in e for e in errors), errors)

    def test_open_and_partial_modes_require_approval_and_do_not_claim_parity(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            make_minimal_root(root, rows=[{
                "id": "X-001", "title": "Test", "package": "x", "source": "x",
                "spec": "spec/foo.md#prompt", "status": "Blocked",
                "blockedEvidence": ["spec/foo.md"],
            }])
            errors, _, _ = matrix_mod.validate_matrix(root, allow_approved_partial=True)
            self.assertTrue(any("requires recorded user approval" in e for e in errors), errors)
            (root / "compat" / "approvals.yaml").write_text(
                "approvals:\n  - approved: true\n    approver: reviewer\n    date: 2026-12-15\n"
                "    reason: platform unavailable\n    rows: [X-001]\n",
                encoding="utf-8",
            )
            errors, _, label = matrix_mod.validate_matrix(root, allow_approved_partial=False)
            self.assertTrue(any("approved partial delivery, not full behavioural parity" in e for e in errors), errors)
            errors, _, label = matrix_mod.validate_matrix(root, allow_approved_partial=True)
            self.assertEqual(errors, [], errors)
            self.assertIn("NOT full behavioural parity", label)
            # Open rows keep final partial delivery incomplete.
            make_minimal_root(root, rows=[{
                "id": "X-001", "title": "Test", "package": "x", "source": "x",
                "spec": "spec/foo.md#prompt", "status": "Open",
            }])
            errors, _, _ = matrix_mod.validate_matrix(root, allow_approved_partial=True)
            self.assertTrue(any("Open row(s) remain" in e for e in errors), errors)

    def test_spec_links_and_source_references_checked(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "spec").mkdir()
            (root / "spec" / "index.md").write_text("[ok](other.md)\n[bad](missing.md)\n", encoding="utf-8")
            (root / "spec" / "other.md").write_text("See reference/pi/pkg/file.ts\n", encoding="utf-8")
            errors = specs_mod.check_specs(root)
            self.assertTrue(any("missing.md" in e for e in errors), errors)
            self.assertTrue(any("reference/pi" in e for e in errors), errors)

    def test_audit_evidence_must_exist_and_be_verifiable(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            make_minimal_root(root)
            add_valid_fixture(root)
            (root / "docs" / "audits").mkdir(parents=True)
            evidence_file = root / "spec" / "foo.md"
            sha = hashlib.sha256(evidence_file.read_bytes()).hexdigest()
            audit = {
                "status": "resolved",
                "auditor": "independent-reviewer",
                "independent": True,
                "date": "2026-12-15",
                "referenceCommit": PINNED_REFERENCE_SHA,
                "scope": ["spec/", "conformance/"],
                "inputs": ["spec/", "conformance/"],
                "findings": [{
                    "id": "F-1",
                    "description": "gap",
                    "resolved": True,
                    "resolution": "fixed in spec",
                    "evidence": [{
                        "path": "spec/foo.md",
                        "sha256": sha,
                        "contains": "# Foo",
                        "line": 1,
                        "matrixRow": "X-001",
                    }],
                }],
            }
            path = root / "docs" / "audits" / "cold-read.json"
            path.write_text(json.dumps(audit), encoding="utf-8")
            failures = audit_mod.validate_audit(root)
            # X-001 in matrix is verified but its fixture/spec exists in this minimal repository.
            self.assertEqual(failures, [], failures)
            # Nonexistent evidence.
            bad = json.loads(json.dumps(audit))
            bad["findings"][0]["evidence"] = [{"path": "spec/missing.md"}]
            path.write_text(json.dumps(bad), encoding="utf-8")
            failures = audit_mod.validate_audit(root)
            self.assertTrue(any("does not exist" in f for f in failures), failures)
            # Hash mismatch and traversal.
            bad = json.loads(json.dumps(audit))
            bad["findings"][0]["evidence"][0]["sha256"] = "0" * 64
            path.write_text(json.dumps(bad), encoding="utf-8")
            self.assertTrue(any("sha256 mismatch" in f for f in audit_mod.validate_audit(root)))
            bad = json.loads(json.dumps(audit))
            bad["findings"][0]["evidence"] = [{"path": "../outside"}]
            path.write_text(json.dumps(bad), encoding="utf-8")
            failures = audit_mod.validate_audit(root)
            self.assertTrue(any("does not exist" in f or "repository" in f for f in failures), failures)
            # Missing independence/invalid inputs.
            bad = json.loads(json.dumps(audit))
            bad["independent"] = False
            bad["inputs"] = ["spec/", "src/"]
            path.write_text(json.dumps(bad), encoding="utf-8")
            failures = audit_mod.validate_audit(root)
            self.assertTrue(any("independent" in f for f in failures), failures)
            self.assertTrue(any("limited to spec/ and conformance/" in f for f in failures), failures)

    def test_oracle_script_rejects_non_pinned_reference(self):
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "scripts").mkdir()
            script_src = (ROOT / "scripts" / "oracle-build.sh").read_text(encoding="utf-8")
            script = root / "scripts" / "oracle-build.sh"
            script.write_text(script_src, encoding="utf-8")
            script.chmod(0o755)
            ref = root / "reference" / "pi"
            ref.mkdir(parents=True)
            subprocess.run(["git", "init", "-q"], cwd=ref, check=True)
            subprocess.run(["git", "config", "user.email", "test@example.com"], cwd=ref, check=True)
            subprocess.run(["git", "config", "user.name", "Test"], cwd=ref, check=True)
            (ref / "package.json").write_text("{}", encoding="utf-8")
            pkg = ref / "packages" / "coding-agent"
            pkg.mkdir(parents=True)
            (pkg / "package.json").write_text('{"version":"1.10.0"}', encoding="utf-8")
            subprocess.run(["git", "add", "."], cwd=ref, check=True)
            subprocess.run(["git", "commit", "-q", "-m", "fake"], cwd=ref, check=True)
            proc = subprocess.run([str(script), "--check"], capture_output=True, text=True)
            self.assertNotEqual(proc.returncode, 0)
            self.assertIn("expected pinned", proc.stderr)
            self.assertIn("c5f7ea7d68395fff23c0504e9d4d39eda5f26a6e", script_src)


if __name__ == "__main__":
    unittest.main()
