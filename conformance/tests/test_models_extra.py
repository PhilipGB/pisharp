import unittest
from _common import harness


FIXTURES = [
    "models_extra_catalog",
    "models_extra_images",
    "models_extra_classifiers",
]


class ConformanceModelsExtra(unittest.TestCase):
    def test_images_classifiers_and_catalogs(self):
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
