"""Phase 4 release controller: merge -> tag/release -> landing/apt -> deploy."""

from __future__ import annotations

import json
import re
import urllib.request
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable, Mapping

from .config import WorkflowConfig
from .deploy import DeployError, parse_version
from .github_auth import api_request, load_reviewer_token
from .labels import (
    LABEL_DEFINITIONS,
    LABEL_DEPLOYED,
    LABEL_RELEASE_FAILED,
    LABEL_RELEASED,
)
from .state import StateStore


class ReleaseError(Exception):
    """A merged change could not be released/deployed safely."""


class ReleaseController:
    def __init__(self, config: WorkflowConfig, api: Callable[..., Any] = api_request) -> None:
        self.config = config
        self.api = api
        self.store = StateStore(config.state_dir)
        self.token = load_reviewer_token(config.secrets_dir)
        self._ensured_labels: set[str] = set()

    def _ensure_label(self, name: str) -> None:
        if name in self._ensured_labels:
            return
        if name not in LABEL_DEFINITIONS:
            raise ReleaseError(f"no label definition for {name!r}")
        color, description = LABEL_DEFINITIONS[name]
        response = self.api(
            self.token, "POST", f"/repos/{self.config.repo}/labels",
            {"name": name, "color": color, "description": description},
        )
        if response.status not in (200, 201, 422):
            raise ReleaseError(f"could not create label {name}: HTTP {response.status}")
        self._ensured_labels.add(name)

    def _labels_and_comment(self, number: str, labels: list[str], comment: str | None = None) -> None:
        for label in labels:
            self._ensure_label(label)
        labels_response = self.api(
            self.token, "POST", f"/repos/{self.config.repo}/issues/{number}/labels", {"labels": labels}
        )
        if labels_response.status not in (200, 201):
            raise ReleaseError(f"label #{number} failed: HTTP {labels_response.status}")
        if comment:
            self.api(self.token, "POST", f"/repos/{self.config.repo}/issues/{number}/comments", {"body": comment})

    def _latest_release_tag(self) -> str | None:
        response = self.api(self.token, "GET", f"/repos/{self.config.repo}/releases?per_page=50")
        if response.status != 200 or not isinstance(response.data, list):
            raise ReleaseError(f"listing releases failed: HTTP {response.status}")
        candidates = []
        for release in response.data:
            if not isinstance(release, dict) or release.get("draft") or release.get("prerelease"):
                continue
            tag = str(release.get("tag_name") or "")
            if re.match(r"^v?\d+\.\d+\.\d+$", tag):
                candidates.append(tag)
        return max(candidates, key=parse_version) if candidates else None

    @staticmethod
    def _next_tag(latest: str | None) -> str:
        if not latest:
            return "v0.1.0"
        major, minor, patch = parse_version(latest)
        return f"v{major}.{minor}.{patch + 1}"

    def _release_exists(self, tag: str) -> bool:
        response = self.api(self.token, "GET", f"/repos/{self.config.repo}/releases/tags/{tag}")
        return response.status == 200

    def _create_tag(self, number: str, entry: dict[str, Any], state: dict[str, Any]) -> str:
        ref = self.api(self.token, "GET", f"/repos/{self.config.repo}/git/ref/heads/main")
        if ref.status != 200 or not isinstance(ref.data, dict):
            raise ReleaseError(f"cannot read main ref: HTTP {ref.status}")
        main_sha = str((ref.data.get("object") or {}).get("sha") or "")
        if not main_sha:
            raise ReleaseError("main ref has no sha")
        tag = self._next_tag(self._latest_release_tag())
        tag_ref = self.api(
            self.token, "POST", f"/repos/{self.config.repo}/git/refs",
            {"ref": f"refs/tags/{tag}", "sha": main_sha},
        )
        if tag_ref.status not in (201, 200, 422):
            raise ReleaseError(f"tag {tag} failed: HTTP {tag_ref.status}")
        entry["release_tag"] = tag
        entry["release_sha"] = main_sha
        entry["release_created_at"] = datetime.now(timezone.utc).isoformat()
        entry["release_status"] = "waiting_images"
        self.store.save(state)
        return tag

    def _create_github_release(self, number: str, entry: dict[str, Any], state: dict[str, Any]) -> str:
        tag = str(entry["release_tag"])
        main_sha = str(entry["release_sha"])
        if not self._release_exists(tag):
            body = f"Automated release for issue #{number}.\n\nMerged on main at `{main_sha}`."
            release = self.api(
                self.token, "POST", f"/repos/{self.config.repo}/releases",
                {"tag_name": tag, "target_commitish": main_sha, "name": tag, "body": body,
                 "draft": False, "prerelease": False},
            )
            if release.status not in (200, 201) or not isinstance(release.data, dict):
                raise ReleaseError(f"release {tag} failed: HTTP {release.status} {release.error or ''}".strip())
            release_url = release.data.get("html_url")
        else:
            existing = self.api(self.token, "GET", f"/repos/{self.config.repo}/releases/tags/{tag}")
            release_url = existing.data.get("html_url") if isinstance(existing.data, dict) else None
        entry["release_url"] = release_url
        entry["release_created_at"] = datetime.now(timezone.utc).isoformat()
        entry["release_status"] = "waiting_workflows"
        self.store.save(state)
        return tag

    @staticmethod
    def _parse_time(value: Any) -> datetime | None:
        try:
            return datetime.fromisoformat(str(value).replace("Z", "+00:00"))
        except Exception:
            return None

    def _workflow_run_state(
        self, workflow: str, event: str, tag: str, sha: str, created_at: str, branch_required: bool
    ) -> tuple[str, str]:
        created = self._parse_time(created_at)
        response = self.api(
            self.token, "GET",
            f"/repos/{self.config.repo}/actions/workflows/{workflow}/runs?per_page=50",
        )
        if response.status != 200 or not isinstance(response.data, dict):
            return "waiting", f"{workflow} runs unavailable"
        matching = []
        for run in response.data.get("workflow_runs", []):
            if not isinstance(run, dict):
                continue
            if str(run.get("event") or "").lower() != event:
                continue
            if sha and str(run.get("head_sha") or "") != sha:
                continue
            if branch_required and str(run.get("head_branch") or "") != tag:
                continue
            run_created = self._parse_time(run.get("created_at"))
            if created and run_created and run_created < created:
                continue
            matching.append(run)
        if not matching:
            return "waiting", f"{workflow} run not found"
        run = max(matching, key=lambda r: str(r.get("created_at") or ""))
        status = str(run.get("status") or "").lower()
        conclusion = str(run.get("conclusion") or "").lower()
        if status != "completed":
            return "waiting", f"{workflow} is {status}"
        if conclusion != "success":
            return "failed", f"{workflow} concluded {conclusion}"
        return "success", f"{workflow} succeeded"

    def _images_state(self, tag: str, sha: str, created_at: str) -> tuple[str, str]:
        return self._workflow_run_state("images.yml", "push", tag, sha, created_at, True)

    def _workflow_state(self, tag: str, sha: str, created_at: str) -> tuple[str, str]:
        for workflow in ("bundle.yml", "packages.yml"):
            state, detail = self._workflow_run_state(workflow, "release", tag, sha, created_at, False)
            if state != "success":
                return state, detail
        return "success", "bundle and packages succeeded"

    def _assets_ok(self, tag: str) -> tuple[bool, str]:
        response = self.api(self.token, "GET", f"/repos/{self.config.repo}/releases/tags/{tag}")
        if response.status != 200 or not isinstance(response.data, dict):
            return False, f"release unavailable: HTTP {response.status}"
        names = {str(a.get("name") or "") for a in response.data.get("assets", []) if isinstance(a, dict)}
        version = tag.lstrip("v")
        required = {
            "SHA256SUMS",
            "SHA256SUMS.packages",
            f"ecosystem-{version}.zip",
            f"ecosystem-update-{version}.tar.gz",
        }
        missing = sorted(required - names)
        debs = [name for name in names if name.endswith(".deb")]
        if len(debs) < 12:
            missing.append(f"{12 - len(debs)} .deb asset(s)")
        return (not missing), ", ".join(missing) if missing else "assets complete"

    def _delivery_ok(self, tag: str) -> bool:
        version = tag.lstrip("v")
        try:
            with urllib.request.urlopen(
                "https://fefilings.com/apt/dists/stable/main/binary-amd64/Packages", timeout=20
            ) as response:
                text = response.read().decode("utf-8", errors="replace")
        except Exception:  # noqa: BLE001
            return False
        for block in text.split("\n\n"):
            fields: dict[str, str] = {}
            for line in block.splitlines():
                if ":" in line and not line.startswith(" "):
                    key, value = line.split(":", 1)
                    fields[key.strip()] = value.strip()
            if fields.get("Package") == "ecosystem-esengine" and fields.get("Version") == version:
                return True
        return False

    def _deployed(self, tag: str) -> bool:
        try:
            value = self.config.release_file.read_text(encoding="utf-8").strip().lstrip("v")
        except OSError:
            return False
        return value == tag.lstrip("v")

    @staticmethod
    def _timed_out(entry: Mapping[str, Any], wait_seconds: int) -> bool:
        created = ReleaseController._parse_time(entry.get("release_created_at"))
        if created is None:
            return False
        return (datetime.now(timezone.utc) - created).total_seconds() > wait_seconds

    def _fail(self, number: str, entry: dict[str, Any], state: dict[str, Any], reason: str) -> None:
        entry["release_status"] = "failed"
        entry["release_last_error"] = reason[:500]
        self.store.save(state)
        try:
            self._labels_and_comment(number, [LABEL_RELEASE_FAILED], f"Automated release/deploy stopped: {reason[:500]}")
        except Exception:
            pass

    def run(self, dry_run: bool | None = None) -> dict[str, Any]:
        dry = self.config.dry_run if dry_run is None else dry_run
        summary: dict[str, Any] = {"dry_run": dry, "processed": []}
        if not self.config.allow_deploy:
            summary["skipped"] = "allow_deploy is false"
            return summary
        with self.store.lock():
            state = self.store.load()
            issues_state = state.setdefault("issues", {})
            for number, entry in sorted(issues_state.items()):
                if entry.get("review_status") != "merged":
                    continue
                status = entry.get("release_status")
                if status in ("deployed", "failed"):
                    continue
                if dry:
                    summary["processed"].append({"issue": number, "action": "would_release" if not entry.get("release_tag") else f"would_{status}"})
                    continue
                try:
                    if not entry.get("release_tag"):
                        tag = self._create_tag(number, entry, state)
                        summary["processed"].append({"issue": number, "action": "tag_created", "tag": tag})
                        continue
                    tag = str(entry["release_tag"])
                    if self._timed_out(entry, self.config.release_wait_seconds):
                        self._fail(number, entry, state, f"release {tag} timed out in state {status}")
                        summary["processed"].append({"issue": number, "action": "release_failed", "tag": tag, "error": "timeout"})
                        continue
                    if status == "waiting_images":
                        workflow_state, detail = self._images_state(tag, str(entry.get("release_sha") or ""), str(entry.get("release_created_at") or ""))
                        if workflow_state == "waiting":
                            summary["processed"].append({"issue": number, "action": "waiting_images", "tag": tag, "detail": detail})
                            continue
                        if workflow_state == "failed":
                            self._fail(number, entry, state, detail)
                            summary["processed"].append({"issue": number, "action": "release_failed", "tag": tag, "error": detail})
                            continue
                        self._create_github_release(number, entry, state)
                        summary["processed"].append({"issue": number, "action": "release_created", "tag": tag})
                        continue
                    if status == "waiting_workflows":
                        workflow_state, detail = self._workflow_state(tag, str(entry.get("release_sha") or ""), str(entry.get("release_created_at") or ""))
                        if workflow_state == "waiting":
                            summary["processed"].append({"issue": number, "action": "waiting_workflows", "tag": tag, "detail": detail})
                            continue
                        if workflow_state == "failed":
                            self._fail(number, entry, state, detail)
                            summary["processed"].append({"issue": number, "action": "release_failed", "tag": tag, "error": detail})
                            continue
                        assets_ok, assets_detail = self._assets_ok(tag)
                        if not assets_ok:
                            summary["processed"].append({"issue": number, "action": "waiting_assets", "tag": tag, "detail": assets_detail})
                            continue
                        entry["release_status"] = "waiting_delivery"
                        self.store.save(state)
                        summary["processed"].append({"issue": number, "action": "assets_verified", "tag": tag})
                        continue
                    if status == "waiting_delivery":
                        if not self._delivery_ok(tag):
                            summary["processed"].append({"issue": number, "action": "waiting_delivery", "tag": tag})
                            continue
                        entry["release_status"] = "waiting_deploy"
                        self.store.save(state)
                        self._labels_and_comment(
                            number, [LABEL_RELEASED],
                            f"Release {tag} is live on fefilings.com and the apt mirror; waiting for EC2 deploy.",
                        )
                        summary["processed"].append({"issue": number, "action": "delivery_verified", "tag": tag})
                        continue
                    if status == "waiting_deploy":
                        if not self._deployed(tag):
                            summary["processed"].append({"issue": number, "action": "waiting_deploy", "tag": tag})
                            continue
                        entry["release_status"] = "deployed"
                        entry["deployed_at"] = datetime.now(timezone.utc).isoformat()
                        self.store.save(state)
                        self._labels_and_comment(
                            number, [LABEL_DEPLOYED],
                            f"Release {tag} is deployed on EC2. {entry.get('release_url') or ''}".strip(),
                        )
                        summary["processed"].append({"issue": number, "action": "deployed", "tag": tag})
                        continue
                except Exception as exc:  # noqa: BLE001
                    self._fail(number, entry, state, str(exc))
                    summary["processed"].append({"issue": number, "action": "release_failed", "error": str(exc)[:300]})
            state["last_poll_at"] = datetime.now(timezone.utc).isoformat()
            self.store.save(state)
        return summary
