import unittest
from _common import harness


PLAT_001_FIXTURES = [
    "cli_help",
    "cli_version",
    "cli_args_errors",
    "cli_bad_mode",
    "cli_unknown_short",
    "platform_process_markers",
    "basic_print",
    "cli_non_tty_fallback",
    "provider_http_error_print",
]


class ConformanceCliStartup(unittest.TestCase):
    def test_startup_and_exit_codes(self):
        failures = []
        for name in PLAT_001_FIXTURES:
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
