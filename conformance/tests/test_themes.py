import unittest
from _common import harness


FIXTURES = [
    "themes_contracts",
    "themes_lifecycle",
    "themes_settings",
]


class ConformanceThemes(unittest.TestCase):
    def test_themes_and_selection(self):
        failures = []
        for name in FIXTURES:
            if not harness.fixture_path(name).exists():
                failures.append(f"missing expected fixture for {name}")
                continue
            ok, diff = harness.compare_fixture(name)
            if not ok:
                failures.append(f"{name}:\n{diff}")
        if failures:
            raise AssertionError("\n\n".join(failures))


if __name__ == "__main__":
    unittest.main()
