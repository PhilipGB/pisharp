#!/usr/bin/env python3
"""Run the Python conformance/verification unittest suite and emit JSON results."""
from __future__ import annotations

import argparse
import json
import sys
import time
import unittest
from pathlib import Path
from datetime import datetime, timezone

ROOT = Path(__file__).resolve().parent.parent


def _iso_now() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--json-out", required=True)
    args = ap.parse_args(argv)
    tests_dir = ROOT / "conformance" / "tests"
    loader = unittest.TestLoader()
    suite = loader.discover(start_dir=str(tests_dir), pattern="test_*.py")
    runner = unittest.TextTestRunner(stream=sys.stderr, verbosity=2)
    started_at = _iso_now()
    t0 = time.monotonic()
    result = runner.run(suite)
    duration = time.monotonic() - t0
    completed_at = _iso_now()
    failed_tests = [getattr(t, "id", lambda: str(t))() for t, _ in result.failures + result.errors]
    payload = {
        "version": 1,
        "startedAt": started_at,
        "completedAt": completed_at,
        "durationSeconds": round(duration, 3),
        "testsRun": result.testsRun,
        "failures": len(result.failures),
        "errors": len(result.errors),
        "skipped": len(result.skipped),
        "expectedFailures": len(result.expectedFailures),
        "unexpectedSuccesses": len(result.unexpectedSuccesses),
        "successful": result.wasSuccessful(),
        "failedTests": failed_tests,
    }
    out = Path(args.json_out)
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(json.dumps(payload, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    return 0 if result.wasSuccessful() else 1


if __name__ == "__main__":
    raise SystemExit(main())
