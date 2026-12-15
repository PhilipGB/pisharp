import re
import sys
import unittest
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import harness


class Discovery(unittest.TestCase):
    def test_every_fixture_has_known_category(self):
        known = {"modes", "tools", "sessions", "cli_config", "providers", "compaction", "rpc",
                 "extensions", "mcp", "errors", "auth", "packages", "caching", "keybindings", "telemetry", "terminal", "platform", "themes", "models_extra", "schema",
                 "tui", "evals", "env", "durable", "chord", "apps", "codemode"}
        names = harness.list_fixtures()
        self.assertTrue(names, "no fixtures discovered")
        categories = set()
        for name in names:
            scenario = harness.load_scenario(name)
            category = scenario.get("category")
            self.assertIn(category, known, f"{name} has unknown/missing category")
            categories.add(category)
            self.assertTrue(harness.fixture_path(name).exists(), f"{name} missing oracle-generated expected.json")
            test_file = Path(__file__).resolve().parent / f"test_{category}.py"
            self.assertTrue(test_file.exists(), f"{name} category {category} has no test file")
        missing = sorted(known - categories)
        self.assertFalse(missing, f"known categories without fixture coverage: {missing}")

    def test_no_skipped_tests(self):
        root = Path(__file__).resolve().parent.parent.parent
        py_skip = re.compile(r"@unittest\.skip|\bskipTest\(|unittest\.skipIf\(|unittest\.skipUnless\(")
        for path in sorted((root / "conformance" / "tests").glob("test_*.py")):
            self.assertNotRegex(path.read_text(encoding="utf-8"), py_skip, f"skipped test in {path.name}")
        cs_skip = re.compile(r"\bSkip\s*=")
        for path in sorted((root / "tests").rglob("*.cs")):
            self.assertNotRegex(path.read_text(encoding="utf-8"), cs_skip, f"skipped test in {path}")

    def test_every_test_file_is_discoverable(self):
        root = Path(__file__).resolve().parent.parent.parent
        test_files = sorted((root / "conformance" / "tests").glob("test_*.py"))
        self.assertTrue(test_files, "no conformance test files found")
        for path in test_files:
            text = path.read_text(encoding="utf-8")
            self.assertIn("unittest", text, f"{path.name} is not a unittest module")
            self.assertRegex(text, r"\bdef test_", f"{path.name} has no test method")


if __name__ == "__main__":
    unittest.main()
