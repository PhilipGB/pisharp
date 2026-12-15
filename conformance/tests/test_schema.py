import unittest
from _common import harness


FIXTURES = [
    "schema_contracts",
    "schema_suite",
]


class ConformanceSchema(unittest.TestCase):
    def test_validation_coercion_builders_and_suite(self):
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
