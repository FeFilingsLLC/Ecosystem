"""Configuration for the Ecosystem workflow controller."""

from __future__ import annotations

import json
import re
from dataclasses import dataclass, fields
from pathlib import Path
from typing import Any, Mapping
from urllib.parse import urlparse


class ConfigError(ValueError):
    """The workflow configuration is missing or invalid."""


_REPO_RE = re.compile(r"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")

DEFAULT_AUTO_MERGE_ALLOWLIST = ("src/**", "tests/**", "docs/**")
DEFAULT_PROTECTED_PATHS = (
    ".github/**",
    "docker/**",
    "packaging/**",
    "automation/**",
)


@dataclass(frozen=True)
class WorkflowConfig:
    """Configuration for one repo's improvement workflow.

    Paths default to the conventional host controller layout
    (`/opt/ecosystem-workflow`); every field can be overridden from JSON.
    """

    repo: str = "FeFilingsLLC/Ecosystem"
    repo_dir: Path = Path("/opt/ecosystem/repos/Ecosystem")
    state_dir: Path = Path("/opt/ecosystem-workflow/state")
    secrets_dir: Path = Path("/opt/ecosystem-workflow/secrets")
    runs_dir: Path = Path("/opt/ecosystem/state/runs")
    compose_dir: Path = Path("/opt/ecosystem")
    release_file: Path = Path("/opt/ecosystem/.release")
    trigger_url: str = "http://127.0.0.1:59798"
    trigger_key_file: Path = Path("/opt/ecosystem-workflow/secrets/routine-trigger.key")
    reviewer_login: str = "FeFilings"
    implementer_slug: str = "ecosystemlander"
    auto_merge_allowlist: tuple[str, ...] = DEFAULT_AUTO_MERGE_ALLOWLIST
    protected_paths: tuple[str, ...] = DEFAULT_PROTECTED_PATHS
    max_implementation_rounds: int = 2
    poll_interval_seconds: int = 120
    triage_routine_id: str = "ecosystem-issue-triage"
    triage_max_attempts: int = 2
    implement_routine_id: str = "ecosystem-issue-implement"
    implement_max_attempts: int = 1
    review_routine_id: str = "ecosystem-pr-review"
    run_wait_seconds: int = 600
    release_wait_seconds: int = 3600
    poll_limit: int = 50
    allow_merge: bool = False
    allow_deploy: bool = False
    dry_run: bool = True

    def __post_init__(self) -> None:
        if not _REPO_RE.match(self.repo or ""):
            raise ConfigError(f"repo must look like owner/name, got {self.repo!r}")

        parsed = urlparse(self.trigger_url)
        if parsed.scheme != "http" or parsed.hostname not in ("127.0.0.1", "localhost", "::1"):
            raise ConfigError(
                "trigger_url must be an http URL on the loopback interface "
                f"(127.0.0.1/localhost/::1), got {self.trigger_url!r}"
            )

        if not self.auto_merge_allowlist:
            raise ConfigError("auto_merge_allowlist must not be empty")
        for pattern in (*self.auto_merge_allowlist, *self.protected_paths):
            if not isinstance(pattern, str) or not pattern.strip():
                raise ConfigError(f"path pattern must be a non-empty string, got {pattern!r}")

        if not isinstance(self.max_implementation_rounds, int) or self.max_implementation_rounds < 1:
            raise ConfigError("max_implementation_rounds must be an integer >= 1")
        if not isinstance(self.poll_interval_seconds, int) or self.poll_interval_seconds < 15:
            raise ConfigError("poll_interval_seconds must be an integer >= 15")
        if not isinstance(self.triage_routine_id, str) or not self.triage_routine_id.strip():
            raise ConfigError("triage_routine_id must be a non-empty string")
        if not isinstance(self.triage_max_attempts, int) or self.triage_max_attempts < 1:
            raise ConfigError("triage_max_attempts must be an integer >= 1")
        if not isinstance(self.implement_routine_id, str) or not self.implement_routine_id.strip():
            raise ConfigError("implement_routine_id must be a non-empty string")
        if not isinstance(self.implement_max_attempts, int) or self.implement_max_attempts < 1:
            raise ConfigError("implement_max_attempts must be an integer >= 1")
        if not isinstance(self.review_routine_id, str) or not self.review_routine_id.strip():
            raise ConfigError("review_routine_id must be a non-empty string")
        if not isinstance(self.run_wait_seconds, int) or self.run_wait_seconds < 30:
            raise ConfigError("run_wait_seconds must be an integer >= 30")
        if not isinstance(self.release_wait_seconds, int) or self.release_wait_seconds < 60:
            raise ConfigError("release_wait_seconds must be an integer >= 60")
        if not isinstance(self.poll_limit, int) or self.poll_limit < 1 or self.poll_limit > 100:
            raise ConfigError("poll_limit must be an integer between 1 and 100")

        for name in ("allow_merge", "allow_deploy", "dry_run"):
            if not isinstance(getattr(self, name), bool):
                raise ConfigError(f"{name} must be true or false")

    @classmethod
    def from_mapping(cls, data: Mapping[str, Any]) -> "WorkflowConfig":
        if not isinstance(data, Mapping):
            raise ConfigError("configuration must be a JSON object")

        known = {f.name for f in fields(cls)}
        unknown = sorted(set(data) - known)
        if unknown:
            raise ConfigError(f"unknown configuration key(s): {', '.join(unknown)}")

        values = dict(data)
        for name in ("repo_dir", "state_dir", "secrets_dir", "runs_dir", "trigger_key_file", "compose_dir", "release_file"):
            if name in values and not isinstance(values[name], (str, Path)):
                raise ConfigError(f"{name} must be a path string")
            if name in values:
                values[name] = Path(values[name])

        for name in ("auto_merge_allowlist", "protected_paths"):
            if name in values:
                if not isinstance(values[name], (list, tuple)):
                    raise ConfigError(f"{name} must be a list of patterns")
                values[name] = tuple(values[name])

        return cls(**values)

    @classmethod
    def from_file(cls, path: str | Path) -> "WorkflowConfig":
        path = Path(path)
        try:
            raw = json.loads(path.read_text(encoding="utf-8"))
        except FileNotFoundError as exc:
            raise ConfigError(f"configuration file not found: {path}") from exc
        except json.JSONDecodeError as exc:
            raise ConfigError(f"configuration file {path} is not valid JSON: {exc}") from exc
        return cls.from_mapping(raw)


def load_config(path: str | Path | None = None) -> WorkflowConfig:
    """Load configuration from a file, or return the documented defaults."""
    if path is None:
        return WorkflowConfig()
    return WorkflowConfig.from_file(path)
