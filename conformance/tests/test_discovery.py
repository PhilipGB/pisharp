import sys
import unittest
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import harness


class Discovery(unittest.TestCase):
    def test_every_fixture_has_known_category(self):
        known = {"modes", "tools", "sessions", "cli_config", "providers", "compaction", "rpc",
                 "extensions", "mcp", "streams", "errors", "auth", "packages", "caching", "keybindings", "telemetry", "terminal", "platform", "themes", "models_extra", "schema"}
        names = harness.list_fixtures()
        self.assertTrue(names, "no fixtures discovered")
        for name in names:
            scenario = harness.load_scenario(name)
            self.assertIn(scenario.get("category"), known, f"{name} has unknown/missing category")
            self.assertTrue(harness.fixture_path(name).exists(), f"{name} missing oracle-generated expected.json")
            test_file = Path(__file__).resolve().parent / f"test_{scenario.get('category')}.py"
            self.assertTrue(test_file.exists(), f"{name} category {scenario.get('category')} has no test file")


if __name__ == "__main__":
    unittest.main()
