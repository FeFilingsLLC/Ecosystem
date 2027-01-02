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
import urllib.parse
import urllib.request
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from .config import WorkflowConfig

_VERSION_RE = re.compile(r"^v?(\d+)\.(\d+)\.(\d+)$")
_GATE_SERVICE = "nginx"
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


_DEPLOYED_LABEL = "agent/deployed"


def issue_matches_release(comments: Any, version: str) -> bool:
    """True when the issue's comments contain the release-tag marker for this version."""
    marker = f"Automated release created tag v{normalize_version(version)}"
    if not isinstance(comments, list):
        return False
    for comment in comments:
        if isinstance(comment, dict) and marker in str(comment.get("body") or ""):
            return True
    return False


def _reviewer_token(secrets_dir: Path) -> str:
    path = Path(secrets_dir) / "reviewer.token"
    try:
        token = path.read_text(encoding="utf-8").strip()
    except OSError as exc:
        raise DeployError(f"cannot read reviewer token file {path}: {exc}") from exc
    if not token or any(ch.isspace() for ch in token):
        raise DeployError(f"reviewer token file is empty or malformed: {path}")
    return token


def _github_api(token: str, method: str, path: str, body: dict[str, Any] | None = None, timeout: int = 20) -> tuple[int, Any]:
    data = None if body is None else json.dumps(body).encode("utf-8")
    headers = {
        "Accept": "application/vnd.github+json",
        "Authorization": f"Bearer {token}",
        "X-GitHub-Api-Version": "2022-11-28",
        "User-Agent": "ecosystem-workflow-deployer",
    }
    if data is not None:
        headers["Content-Type"] = "application/json"
    request = urllib.request.Request(
        f"https://api.github.com{path}", data=data, method=method, headers=headers
    )
    with urllib.request.urlopen(request, timeout=timeout) as response:
        raw = response.read().decode("utf-8")
        return response.status, json.loads(raw) if raw.strip() else {}


def apply_deployed_labels(config: WorkflowConfig, version: str, timeout: int = 20) -> list[int]:
    """Label closed, released issues whose release tag matches the deployed version.

    This runs on the EC2 host after a successful deploy (and on a no-op at the
    deployed version to backfill), so the routine workflow never needs a host
    bridge or Docker access.
    """
    token = _reviewer_token(config.secrets_dir)
    normalized = normalize_version(version)
    query = (
        f"repo:{config.repo} is:issue is:closed label:agent/released "
        f"-label:{_DEPLOYED_LABEL}"
    )
    status, data = _github_api(
        token, "GET", "/search/issues?" + urllib.parse.urlencode({"q": query, "per_page": "50"}),
        timeout=timeout,
    )
    if status != 200 or not isinstance(data, dict):
        raise DeployError(f"searching released issues failed: HTTP {status}")

    labelled: list[int] = []
    for item in data.get("items") or []:
        if not isinstance(item, dict) or item.get("number") is None:
            continue
        number = int(item["number"])
        status, comments = _github_api(
            token, "GET", f"/repos/{config.repo}/issues/{number}/comments?per_page=100", timeout=timeout
        )
        if status != 200 or not issue_matches_release(comments, normalized):
            continue
        status, _ = _github_api(
            token, "POST", f"/repos/{config.repo}/issues/{number}/labels",
            {"labels": [_DEPLOYED_LABEL]}, timeout=timeout,
        )
        if status not in (200, 201):
            raise DeployError(f"labelling issue #{number} deployed failed: HTTP {status}")
        _github_api(
            token, "POST", f"/repos/{config.repo}/issues/{number}/comments",
            {"body": f"Release v{normalized} is deployed on EC2."}, timeout=timeout,
        )
        labelled.append(number)
    return labelled


def _mark_deployed(config: WorkflowConfig, version: str) -> str:
    try:
        labelled = apply_deployed_labels(config, version)
    except Exception as exc:  # noqa: BLE001 - deployment succeeded; labelling is best-effort evidence
        return f"deployed-label failed: {str(exc)[:300]}"
    if labelled:
        return "labelled agent/deployed on issue(s) " + ", ".join(f"#{n}" for n in labelled)
    return "no released issues matched this version for agent/deployed"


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


def _prepare_mount_root(
    compose_dir: Path,
    tag: str,
    service: str,
    mount_path: str,
    display: str,
    host_path: str,
    env_var: str,
    consequence: str,
) -> str:
    """Make a service's bind mount writable without host-root privileges.

    The reconciler runs as ubuntu, which cannot chown a directory Docker created
    as root. Docker access is already required for the deploy, so use a one-off
    root container with that service's own mount. Overriding the entrypoint
    ensures the service itself never starts; --no-deps also keeps the seed and
    other services out of this repair. The chown is deliberately not recursive:
    existing toolchains keep their ownership.

    `mount_path` is the path INSIDE the container, not the host directory: the
    compose file maps ${TOOLS_PATH:-./tools} and ${CONSOLE_PATH:-./console} onto
    fixed container paths, so the repair needs no knowledge of the host override.

    Return an actionable warning instead of raising. A rootless Docker daemon or
    a root-squashing filesystem may refuse the chown; that must not roll back an
    otherwise healthy release, but the operator needs to know the mount is not ready.
    """
    try:
        repaired = _compose(
            compose_dir,
            tag,
            "run",
            "--rm",
            "--no-deps",
            "--user",
            "0:0",
            "--entrypoint",
            "/usr/bin/chown",
            service,
            "10001:10001",
            mount_path,
            timeout=300,
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        error = str(exc)[-300:]
    else:
        if repaired.returncode == 0:
            return ""
        error = (repaired.stderr or repaired.stdout).strip()[-300:]
    return (
        f"WARNING: {display} could not be made owned by 10001:10001; {consequence} "
        f"the operator runs 'sudo chown 10001:10001 {host_path}' from the compose directory "
        f"(substitute {env_var} when set) and recreates {service}"
        + (f": {error}" if error else "")
    )


def _prepare_tools_root(compose_dir: Path, tag: str) -> str:
    """Repair the engine's tools mount; see _prepare_mount_root."""
    return _prepare_mount_root(
        compose_dir,
        tag,
        "esengine",
        "/home/agent/tools",
        "~/tools",
        "./tools",
        "TOOLS_PATH",
        "agents cannot install there until",
    )


def _prepare_console_root(compose_dir: Path, tag: str) -> str:
    """Repair the console's own state mount; see _prepare_mount_root.

    An upgrade hits this the same way tools does: nothing has created the host
    ./console directory yet, so Docker creates it as root:root while escentral
    runs as 10001:10001. ConsoleService.Save() then fails with an access-denied
    it only logs, and the connection list still does not persist.
    """
    return _prepare_mount_root(
        compose_dir,
        tag,
        "escentral",
        "/home/agent/console",
        "~/console",
        "./console",
        "CONSOLE_PATH",
        "the console cannot save its connection list until",
    )


def _recreate_gate(compose_dir: Path, tag: str) -> subprocess.CompletedProcess[str]:
    """Recreate the TLS gate so nginx re-resolves its sibling upstream addresses.

    nginx resolves upstream hostnames once at startup. `up -d` recreates service
    containers with new bridge addresses while the gate container stays untouched,
    leaving 443 and 8444 pointed at dead addresses (502 Bad Gateway). The estate's
    own docker/scripts/update.sh already force-recreates the gate for this reason;
    the EC2 reconciler must do the same, including after a rollback.
    """
    return _compose(
        compose_dir, tag, "up", "-d", "--no-deps", "--force-recreate", _GATE_SERVICE, timeout=300
    )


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
        detail = "already at or ahead of this release"
        if not dry_run and parse_version(current) == parse_version(version):
            detail += "; " + _mark_deployed(config, version)
        return DeployResult(action="noop", version=version, previous=current, detail=detail)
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
    mount_warnings = [
        warning
        for warning in (
            _prepare_tools_root(config.compose_dir, version),
            _prepare_console_root(config.compose_dir, version),
        )
        if warning
    ]
    up = _compose(config.compose_dir, version, "up", "-d", "--remove-orphans")
    if up.returncode != 0:
        rollback = _compose(config.compose_dir, old_tag, "up", "-d", "--remove-orphans")
        rollback_gate = _recreate_gate(config.compose_dir, old_tag)
        return DeployResult(
            action="up_failed",
            version=version,
            previous=current,
            detail=((up.stderr or up.stdout).strip()[-300:] + " | rollback rc=" + str(rollback.returncode)
                    + " gate rc=" + str(rollback_gate.returncode)),
        )
    gate = _recreate_gate(config.compose_dir, version)
    if gate.returncode != 0:
        rollback = _compose(config.compose_dir, old_tag, "up", "-d", "--remove-orphans")
        rollback_gate = _recreate_gate(config.compose_dir, old_tag)
        return DeployResult(
            action="gate_failed",
            version=version,
            previous=current,
            detail=((gate.stderr or gate.stdout).strip()[-300:] + " | rollback rc=" + str(rollback.returncode)
                    + " gate rc=" + str(rollback_gate.returncode)),
        )
    healthy, detail = _containers_healthy()
    if not healthy:
        rollback = _compose(config.compose_dir, old_tag, "up", "-d", "--remove-orphans")
        rollback_gate = _recreate_gate(config.compose_dir, old_tag)
        return DeployResult(
            action="health_failed",
            version=version,
            previous=current,
            detail=(f"{detail} | rollback rc={rollback.returncode} gate rc={rollback_gate.returncode}"),
        )

    _write_env_tag(env_path, version)
    config.release_file.parent.mkdir(parents=True, exist_ok=True)
    config.release_file.write_text(f"{version}\n", encoding="utf-8")
    note = _mark_deployed(config, version)
    result_detail = f"{detail}; {note}"
    if mount_warnings:
        result_detail += "; " + "; ".join(mount_warnings)
    return DeployResult(action="deployed", version=version, previous=current, detail=result_detail)
