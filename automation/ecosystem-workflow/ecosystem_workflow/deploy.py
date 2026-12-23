"""Phase 4 EC2 release reconciler.

Converges the compose stack to the newest stable GitHub release, health-checks
it, records the deployed version and rolls back to the previous tag if the new
one does not come up healthy.
"""

from __future__ import annotations

import json
import os
import re
import subprocess
import tempfile
import time
import urllib.request
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from .config import WorkflowConfig

_VERSION_RE = re.compile(r"^v?(\d+)\.(\d+)\.(\d+)$")
_REQUIRED_CONTAINERS = (
    "ecosystem-escentral",
    "ecosystem-esengine",
    "ecosystem-esroutine",
    "ecosystem-eskb",
    "ecosystem-esprojects",
    "ecosystem-llmproxy",
    "ecosystem-gate",
)


class DeployError(Exception):
    """The EC2 release reconcile could not complete."""


@dataclass(frozen=True)
class DeployResult:
    action: str
    version: str = ""
    previous: str = ""
    detail: str = ""


def parse_version(tag: str) -> tuple[int, int, int]:
    match = _VERSION_RE.match((tag or "").strip())
    if not match:
        raise DeployError(f"not a stable semver tag: {tag!r}")
    return int(match.group(1)), int(match.group(2)), int(match.group(3))


def normalize_version(tag: str) -> str:
    return ".".join(str(part) for part in parse_version(tag))


def latest_stable_release(repo: str, timeout: int = 20) -> str | None:
    request = urllib.request.Request(
        f"https://api.github.com/repos/{repo}/releases?per_page=50",
        headers={"Accept": "application/vnd.github+json", "User-Agent": "ecosystem-workflow-deployer"},
    )
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            data = json.loads(response.read().decode("utf-8"))
    except Exception as exc:  # noqa: BLE001
        raise DeployError(f"cannot list releases: {exc}") from exc
    candidates = []
    for release in data if isinstance(data, list) else []:
        if not isinstance(release, dict) or release.get("draft") or release.get("prerelease"):
            continue
        tag = str(release.get("tag_name") or "")
        if _VERSION_RE.match(tag):
            candidates.append(tag)
    return max(candidates, key=parse_version) if candidates else None


def read_release_file(path: Path) -> str:
    try:
        raw = path.read_text(encoding="utf-8").strip()
    except OSError:
        return ""
    return normalize_version(raw) if raw else ""


def _env_tag(env_path: Path) -> str:
    try:
        for line in env_path.read_text(encoding="utf-8").splitlines():
            if line.strip().startswith("TAG="):
                return line.split("=", 1)[1].strip()
    except OSError:
        pass
    return ""


def _write_env_tag(env_path: Path, tag: str) -> None:
    stat_result = os.stat(env_path)
    lines = env_path.read_text(encoding="utf-8").splitlines(keepends=True)
    found = False
    output = []
    for line in lines:
        if line.strip().startswith("TAG="):
            output.append(f"TAG={tag}\n")
            found = True
        else:
            output.append(line)
    if not found:
        if output and not output[-1].endswith("\n"):
            output[-1] += "\n"
        output.append(f"TAG={tag}\n")
    fd, temp_path = tempfile.mkstemp(dir=env_path.parent, prefix=".env.deploy.", text=True)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            handle.writelines(output)
        os.chmod(temp_path, stat_result.st_mode & 0o777)
        os.chown(temp_path, stat_result.st_uid, stat_result.st_gid)
        os.replace(temp_path, env_path)
    finally:
        if os.path.exists(temp_path):
            os.unlink(temp_path)


def _compose(compose_dir: Path, tag: str, *args: str, timeout: int = 900) -> subprocess.CompletedProcess[str]:
    env = os.environ.copy()
    env["TAG"] = tag
    result = subprocess.run(
        ["docker", "compose", *args],
        cwd=str(compose_dir),
        env=env,
        capture_output=True,
        text=True,
        timeout=timeout,
    )
    return result


def _containers_healthy(timeout: int = 180) -> tuple[bool, str]:
    deadline = time.monotonic() + timeout
    last = ""
    while True:
        result = subprocess.run(
            ["docker", "ps", "--format", "{{.Names}}|{{.State}}|{{.Status}}"],
            capture_output=True,
            text=True,
        )
        if result.returncode != 0:
            return False, result.stderr.strip()[:300]
        rows = {}
        for line in result.stdout.splitlines():
            parts = line.split("|", 2)
            if len(parts) == 3:
                rows[parts[0].strip()] = (parts[1].strip().lower(), parts[2].strip())
        missing = [name for name in _REQUIRED_CONTAINERS if name not in rows]
        if missing:
            last = "missing: " + ", ".join(missing)
        else:
            bad = []
            for name in _REQUIRED_CONTAINERS:
                state, status = rows[name]
                lowered = status.lower()
                if state != "running" or "unhealthy" in lowered or "health: starting" in lowered:
                    bad.append(f"{name}={status}")
                elif "health:" in lowered and "(healthy)" not in lowered:
                    bad.append(f"{name}={status}")
            if not bad:
                return True, "all containers running/healthy"
            last = "; ".join(bad)
        if time.monotonic() >= deadline:
            return False, last
        time.sleep(5)


def deploy_release(config: WorkflowConfig, tag: str | None = None, dry_run: bool = False) -> DeployResult:
    target = tag or latest_stable_release(config.repo)
    if not target:
        return DeployResult(action="no_release", detail="no stable release found")
    version = normalize_version(target)
    current = read_release_file(config.release_file)
    if current and parse_version(current) >= parse_version(version):
        return DeployResult(action="noop", version=version, previous=current, detail="already at or ahead of this release")
    if dry_run:
        return DeployResult(action="would_deploy", version=version, previous=current)

    env_path = config.compose_dir / ".env"
    backup = config.compose_dir / f".env.bak-{datetime.now(timezone.utc).strftime('%Y%m%d-%H%M%S')}-deploy"
    if env_path.exists():
        backup.write_bytes(env_path.read_bytes())
    old_tag = _env_tag(env_path) or "main"

    pull = _compose(config.compose_dir, version, "pull")
    if pull.returncode != 0:
        return DeployResult(action="pull_failed", version=version, previous=current, detail=(pull.stderr or pull.stdout).strip()[-500:])
    up = _compose(config.compose_dir, version, "up", "-d", "--remove-orphans")
    if up.returncode != 0:
        rollback = _compose(config.compose_dir, old_tag, "up", "-d", "--remove-orphans")
        return DeployResult(
            action="up_failed",
            version=version,
            previous=current,
            detail=((up.stderr or up.stdout).strip()[-300:] + " | rollback rc=" + str(rollback.returncode)),
        )
    healthy, detail = _containers_healthy()
    if not healthy:
        rollback = _compose(config.compose_dir, old_tag, "up", "-d", "--remove-orphans")
        return DeployResult(
            action="health_failed",
            version=version,
            previous=current,
            detail=f"{detail} | rollback rc={rollback.returncode}",
        )

    _write_env_tag(env_path, version)
    config.release_file.parent.mkdir(parents=True, exist_ok=True)
    config.release_file.write_text(f"{version}\n", encoding="utf-8")
    return DeployResult(action="deployed", version=version, previous=current, detail=detail)
