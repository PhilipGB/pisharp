import unittest
from _common import harness


AI_025_FIXTURES = [
    "constrained_sampling_contracts",
    "openai_strict_tools",
    "anthropic_strict_tools",
    "openai_responses_strict_tools",
    "google_strict_tools",
    "mistral_strict_tools",
    "azure_responses_basic",
    "openai_responses_tool_roundtrip",
    "google_tools",
    "google_vertex_tools",
    "mistral_tools",
    "anthropic_tool_use",
]


class ConformanceProviderTools(unittest.TestCase):
    def test_constrained_sampling_and_tool_schemas(self):
        failures = []
        for name in AI_025_FIXTURES:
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
