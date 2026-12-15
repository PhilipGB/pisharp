import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import harness


def run_category(category: str) -> None:
    names = []
    for name in harness.list_fixtures():
        scenario = harness.load_scenario(name)
        if scenario.get("category") == category:
            names.append(name)
    if not names:
        raise AssertionError(f"no conformance fixtures for category {category}")
    failures = []
    for name in names:
        if not harness.fixture_path(name).exists():
            failures.append(f"missing expected fixture for {name}")
            continue
        ok, diff = harness.compare_fixture(name)
        if not ok:
            failures.append(f"{name}:\n{diff}")
    if failures:
        raise AssertionError("\n\n".join(failures))
