"""Shared helpers for verification scripts.

All YAML loading is strict: duplicate mapping keys are rejected, including keys
introduced by YAML merge keys.  Missing PyYAML is a hard error rather than a
silent skip.
"""
from __future__ import annotations

from pathlib import Path
from typing import Any

PINNED_REFERENCE_SHA = "c5f7ea7d68395fff23c0504e9d4d39eda5f26a6e"
PINNED_REFERENCE_VERSION = "1.10.0"


class DuplicateKeyError(ValueError):
    pass


def _make_loader():
    try:
        import yaml
    except ImportError as exc:  # pragma: no cover - environment failure
        raise RuntimeError("PyYAML is required for verification scripts") from exc

    class StrictLoader(yaml.SafeLoader):
        pass

    def construct_mapping(loader, node, deep=False):
        loader.flatten_mapping(node)
        mapping = {}
        for key_node, value_node in node.value:
            key = loader.construct_object(key_node, deep=deep)
            try:
                duplicate = key in mapping
            except TypeError as exc:
                raise DuplicateKeyError(
                    f"unhashable YAML mapping key {key!r} at line {key_node.start_mark.line + 1}"
                ) from exc
            if duplicate:
                raise DuplicateKeyError(
                    f"duplicate YAML key {key!r} at line {key_node.start_mark.line + 1}"
                )
            mapping[key] = loader.construct_object(value_node, deep=deep)
        return mapping

    StrictLoader.add_constructor(
        yaml.resolver.BaseResolver.DEFAULT_MAPPING_TAG, construct_mapping
    )
    return yaml, StrictLoader


def load_yaml_strict_text(text: str) -> Any:
    yaml, loader = _make_loader()
    return yaml.load(text, Loader=loader)


def load_yaml_strict(path: Path) -> Any:
    try:
        text = Path(path).read_text(encoding="utf-8")
    except OSError as exc:
        raise ValueError(f"cannot read {path}: {exc}") from exc
    return load_yaml_strict_text(text)


def heading_anchors(spec_text: str) -> set[str]:
    """Return explicit `{#anchor}` ids that occur on Markdown heading lines."""
    anchors: set[str] = set()
    in_fence = False
    for line in spec_text.splitlines():
        stripped = line.strip()
        if stripped.startswith("```") or stripped.startswith("~~~"):
            in_fence = not in_fence
            continue
        if in_fence or not stripped.startswith("#"):
            continue
        # Markdown heading line: find explicit {#id} anchors in the heading text.
        import re

        for match in re.finditer(r"\{#([A-Za-z0-9_.:-]+)\}", stripped):
            anchors.add(match.group(1))
    return anchors


def repo_path(root: Path, value: str) -> Path | None:
    """Resolve a repository-relative path, rejecting absolute/escaping paths."""
    if not value or value.startswith("/") or value.startswith("\\"):
        return None
    candidate = (root / value).resolve()
    try:
        candidate.relative_to(root.resolve())
    except ValueError:
        return None
    return candidate
