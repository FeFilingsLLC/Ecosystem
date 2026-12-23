"""Auto-merge path policy.

The policy is deliberately a deny-by-default allowlist: a pull request may be
merged automatically only when *every* changed path is safe and matches one of
the configured allowlist patterns, and no path matches a protected pattern.
"""

from __future__ import annotations

from dataclasses import dataclass
from fnmatch import fnmatchcase
from typing import Iterable

from .config import DEFAULT_AUTO_MERGE_ALLOWLIST, DEFAULT_PROTECTED_PATHS


@dataclass(frozen=True)
class PolicyDecision:
    allowed: bool
    violations: tuple[str, ...]
    allowed_paths: tuple[str, ...]


def _path_is_safe(path: object) -> bool:
    if not isinstance(path, str) or not path:
        return False
    if "\\" in path or path.startswith("/"):
        return False
    segments = path.split("/")
    if any(segment in ("", ".", "..") for segment in segments):
        return False
    return True


def matches_any(path: str, patterns: Iterable[str]) -> bool:
    return any(fnmatchcase(path, pattern) for pattern in patterns)


def evaluate_paths(
    paths: Iterable[str],
    allowlist: Iterable[str] = DEFAULT_AUTO_MERGE_ALLOWLIST,
    protected: Iterable[str] = DEFAULT_PROTECTED_PATHS,
) -> PolicyDecision:
    """Return whether a PR's changed paths are eligible for automatic merge."""
    allow = tuple(allowlist)
    deny = tuple(protected)
    ordered: list[str] = []
    seen: set[str] = set()
    for path in paths:
        if isinstance(path, str) and path not in seen:
            ordered.append(path)
            seen.add(path)

    if not ordered:
        return PolicyDecision(False, ("no changed paths",), ())

    violations: list[str] = []
    allowed_paths: list[str] = []
    for path in ordered:
        if not _path_is_safe(path):
            violations.append(f"{path!r}: unsafe path")
        elif matches_any(path, deny):
            violations.append(f"{path}: protected path")
        elif not matches_any(path, allow):
            violations.append(f"{path}: outside the auto-merge allowlist")
        else:
            allowed_paths.append(path)

    return PolicyDecision(
        allowed=not violations and bool(allowed_paths),
        violations=tuple(violations),
        allowed_paths=tuple(allowed_paths),
    )
