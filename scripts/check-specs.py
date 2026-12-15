#!/usr/bin/env python3
"""Validate spec/ Markdown links, self-containment and matrix/spec cross references."""
from __future__ import annotations

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
LINK_RE = re.compile(r"\[[^\]]*\]\(([^)]+)\)")
FORBIDDEN_SOURCE_PATTERNS = [
    (re.compile(r"reference/pi\b"), "reference/pi path"),
    (re.compile(r"packages/[A-Za-z0-9_-]+/src/"), "monorepo source path"),
    (re.compile(r"`(?:src/|packages/|reference/)?[A-Za-z0-9_./-]+\.ts`"), "TypeScript source filename"),
    (re.compile(r"\b(?:at\s+)?packages/[A-Za-z0-9_-]+/[A-Za-z0-9_./-]+\.ts\b"), "TypeScript source path"),
]


def check_specs(root: Path | None = None) -> list[str]:
    root = root or ROOT
    spec_dir = root / "spec"
    errors: list[str] = []
    if not spec_dir.is_dir():
        return ["spec/ directory missing"]
    spec_files = sorted(spec_dir.glob("*.md"))
    if not spec_files:
        return ["spec/ contains no markdown files"]
    for path in spec_files:
        text = path.read_text(encoding="utf-8")
        rel = path.relative_to(root).as_posix()
        # Links outside fenced code blocks.
        in_fence = False
        for line_no, line in enumerate(text.splitlines(), 1):
            stripped = line.strip()
            if stripped.startswith("```") or stripped.startswith("~~~"):
                in_fence = not in_fence
                continue
            if in_fence:
                continue
            scan_line = re.sub(r"`[^`]*`", "", line)
            for match in LINK_RE.finditer(scan_line):
                target = match.group(1).strip()
                if target.startswith(("http://", "https://", "mailto:", "#")):
                    continue
                target_path = target.split("#", 1)[0]
                if not target_path:
                    continue
                resolved = (path.parent / target_path).resolve()
                try:
                    resolved.relative_to(root.resolve())
                except ValueError:
                    errors.append(f"{rel}:{line_no}: link escapes repository: {target}")
                    continue
                if not resolved.exists():
                    errors.append(f"{rel}:{line_no}: broken link: {target}")
        for line_no, line in enumerate(text.splitlines(), 1):
            for pattern, label in FORBIDDEN_SOURCE_PATTERNS:
                if pattern.search(line):
                    errors.append(f"{rel}:{line_no}: spec requires access to original source ({label}): {line.strip()[:120]}")
    # Every spec file must be indexed from README (except README itself).
    readme = spec_dir / "README.md"
    if not readme.is_file():
        errors.append("spec/README.md missing")
    else:
        readme_text = readme.read_text(encoding="utf-8")
        for path in spec_files:
            if path.name == "README.md":
                continue
            if f"({path.name})" not in readme_text:
                errors.append(f"spec/README.md: missing index link to {path.name}")
    return errors


def main() -> int:
    errors = check_specs()
    if errors:
        for error in errors:
            print(f"spec check FAILED: {error}", file=sys.stderr)
        return 1
    print(f"specs: {len(list((ROOT / 'spec').glob('*.md')))} files, links and self-containment OK")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
