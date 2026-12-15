#!/usr/bin/env python3
"""Fail if production/test/spec/script files contain TODO/FIXME/stub markers."""
from __future__ import annotations

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PATTERN = re.compile(r"\bTODO\b|\bFIXME\b|NotImplementedException|not implemented in this slice|is not implemented yet")
SUFFIXES = {".cs", ".py", ".md", ".mjs", ".sh"}
EXCLUDED_DIRS = {"__pycache__", "fixtures", "vendor"}
SCAN_DIRS = ["src", "tests", "spec", "conformance", "scripts"]


def main() -> int:
    found: list[str] = []
    for dirname in SCAN_DIRS:
        base = ROOT / dirname
        if not base.exists():
            continue
        for path in sorted(base.rglob("*")):
            if not path.is_file() or path.suffix not in SUFFIXES:
                continue
            rel = path.relative_to(ROOT)
            if rel.as_posix() == "scripts/check-stub-markers.py":
                continue
            if any(part in EXCLUDED_DIRS for part in rel.parts):
                continue
            try:
                text = path.read_text(encoding="utf-8")
            except UnicodeDecodeError:
                continue
            for lineno, line in enumerate(text.splitlines(), 1):
                if PATTERN.search(line):
                    found.append(f"{rel.as_posix()}:{lineno}:{line.strip()}")
    if found:
        for item in found:
            print(item, file=sys.stderr)
        print(f"stub marker check FAILED: {len(found)} marker(s) found", file=sys.stderr)
        return 1
    print("stub markers: none")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
