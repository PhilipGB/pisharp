import unittest
from _common import harness


FIXTURES = [
    "virtual_models_contracts",
    "config_models_extended",
    "config_models_command_auth",
    "cli_model_resolution",
    "cli_model_defaults",
]


class ConformanceModels(unittest.TestCase):
    def test_virtual_models_and_resolution(self):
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
