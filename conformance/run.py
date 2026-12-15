#!/usr/bin/env python3
"""Run PiSharp conformance fixtures, or regenerate expected fixtures from the pinned oracle."""
import argparse
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import harness


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--generate", nargs="?", const="__all__", help="generate fixture(s) from oracle")
    ap.add_argument("--oracle-check", action="store_true", help="verify stored fixtures still match oracle output")
    ap.add_argument("names", nargs="*", help="fixture names")
    args = ap.parse_args()

    names = args.names or harness.list_fixtures()
    if args.generate is not None:
        targets = harness.list_fixtures() if args.generate == "__all__" else names
        for name in targets:
            harness.generate_fixture(name)
            print(f"generated {name}")
        return 0
    if not names:
        print("no conformance fixtures found", file=sys.stderr)
        return 1
    failed = 0
    for name in names:
        if not harness.fixture_path(name).exists():
            print(f"MISSING fixture expected.json for {name}", file=sys.stderr)
            failed += 1
            continue
        if args.oracle_check:
            actual = harness.run_scenario(harness.load_scenario(name), "oracle")
            import json
            expected = json.loads(harness.fixture_path(name).read_text(encoding="utf-8"))
            if json.dumps(actual, sort_keys=True) != json.dumps(expected, sort_keys=True):
                print(f"ORACLE DRIFT {name}", file=sys.stderr)
                failed += 1
                continue
        ok, diff = harness.compare_fixture(name)
        if ok:
            print(f"PASS {name}")
        else:
            failed += 1
            print(f"FAIL {name}\n{diff}", file=sys.stderr)
    print(f"conformance: {len(names) - failed}/{len(names)} passed")
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
