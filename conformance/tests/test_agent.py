import unittest
from _common import harness


AGENT_005_FIXTURES = [
    "agent_tool_runner_contracts",
    "tool_validation",
    "provider_length_tool_calls",
    "provider_multi_tools",
]

AGENT_006_007_FIXTURES = [
    "agent_hooks_contracts",
]


class ConformanceAgent(unittest.TestCase):
    def test_tool_hooks_and_validation(self):
        failures = []
        for name in AGENT_005_FIXTURES:
            if not harness.fixture_path(name).exists():
                failures.append(f"missing expected fixture for {name}")
                continue
            ok, diff = harness.compare_fixture(name)
            if not ok:
                failures.append(f"{name}:\n{diff}")
        if failures:
            raise AssertionError("\n\n".join(failures))

    def test_turn_hooks_and_continue(self):
        failures = []
        for name in AGENT_006_007_FIXTURES:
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
