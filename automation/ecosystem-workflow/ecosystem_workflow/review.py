"""Phase 3 PR review and policy-gated auto-merge."""

from __future__ import annotations

import re
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable, Mapping

from .config import WorkflowConfig
from .github_auth import api_request, load_reviewer_token
from .labels import (
    LABEL_APPROVED,
    LABEL_CHANGES_REQUESTED,
    LABEL_CI_FAILED,
    LABEL_DEFINITIONS,
    LABEL_MERGED,
    LABEL_NEEDS_HUMAN,
    LABEL_READY,
    LABEL_REVIEWING,
)
from .policy import evaluate_paths
from .routine import (
    RunSnapshot,
    TriggerReply,
    extract_tape_value,
    trigger_routine,
    wait_for_run,
)
from .state import StateStore


class ReviewError(Exception):
    """A pull request could not be reviewed or merged safely."""


@dataclass(frozen=True)
class ReviewDecision:
    verdict: str
    review: str


_VERDICT_RE = re.compile(r"(?im)^\s*VERDICT\s*:\s*(APPROVED|CHANGES)\b")
_REVIEW_RE = re.compile(r"(?is)\bREVIEW\s*:\s*(.*)$")
_BRANCH_RE = re.compile(r"^agent/issue-(\d+)(?:-\d+)?$")


def parse_review_result(text: str) -> ReviewDecision:
    if not isinstance(text, str) or not text.strip():
        raise ReviewError("review result is empty")
    verdict_match = _VERDICT_RE.search(text)
    if not verdict_match:
        raise ReviewError("review result has no VERDICT line")
    review_match = _REVIEW_RE.search(text)
    if not review_match:
        raise ReviewError("review result has no REVIEW block")
    review = review_match.group(1).strip()
    if not review:
        raise ReviewError("review result has an empty REVIEW block")
    return ReviewDecision(verdict=verdict_match.group(1).upper(), review=review)


def _labels_of(item: Mapping[str, Any]) -> set[str]:
    result: set[str] = set()
    for label in item.get("labels") or []:
        if isinstance(label, Mapping) and label.get("name"):
            result.add(str(label["name"]))
        elif isinstance(label, str):
            result.add(label)
    return result


def _git(repo_dir: Path, args: list[str]) -> None:
    import os
    import subprocess

    result = subprocess.run(
        ["git", "-c", f"safe.directory={repo_dir}", "-C", str(repo_dir), *args],
        capture_output=True,
        text=True,
        env=os.environ.copy(),
    )
    if result.returncode != 0:
        detail = (result.stderr or result.stdout or "").strip()[:500]
        raise ReviewError(f"git {' '.join(args[:2])} failed: {detail}")


class ReviewController:
    def __init__(
        self,
        config: WorkflowConfig,
        api: Callable[..., Any] = api_request,
        trigger: Callable[..., TriggerReply] = trigger_routine,
        wait: Callable[..., RunSnapshot] = wait_for_run,
    ) -> None:
        self.config = config
        self.api = api
        self.trigger = trigger
        self.wait = wait
        self.store = StateStore(config.state_dir)
        self.token = load_reviewer_token(config.secrets_dir)
        self._ensured_labels: set[str] = set()

    def _ensure_label(self, name: str) -> None:
        if name in self._ensured_labels:
            return
        if name not in LABEL_DEFINITIONS:
            raise ReviewError(f"no label definition for {name!r}")
        color, description = LABEL_DEFINITIONS[name]
        response = self.api(
            self.token, "POST", f"/repos/{self.config.repo}/labels",
            {"name": name, "color": color, "description": description},
        )
        if response.status not in (200, 201, 422):
            raise ReviewError(f"could not create label {name}: HTTP {response.status}")
        self._ensured_labels.add(name)

    def _label(self, number: int, labels: list[str]) -> None:
        for label in labels:
            self._ensure_label(label)
        response = self.api(
            self.token, "POST", f"/repos/{self.config.repo}/issues/{number}/labels", {"labels": labels}
        )
        if response.status not in (200, 201):
            raise ReviewError(f"label PR #{number} failed: HTTP {response.status}")

    def _comment_pr(self, number: int, body: str) -> None:
        self.api(self.token, "POST", f"/repos/{self.config.repo}/issues/{number}/comments", {"body": body})

    def _checks(self, sha: str) -> tuple[str, str] | None:
        response = self.api(
            self.token, "GET", f"/repos/{self.config.repo}/commits/{sha}/check-runs?per_page=100"
        )
        if response.status != 200 or not isinstance(response.data, dict):
            return None
        runs = [r for r in response.data.get("check_runs", []) if isinstance(r, dict)]
        build = next((r for r in runs if r.get("name") == "build"), None)
        if build is None:
            return ("running", "build check has not appeared yet")
        status = str(build.get("status") or "").lower()
        conclusion = str(build.get("conclusion") or "").lower()
        if status != "completed":
            return ("running", f"build is {status}")
        if conclusion != "success":
            return ("failed", f"build conclusion is {conclusion}")
        return ("success", "build is green")

    def _reset_repository(self) -> None:
        try:
            _git(self.config.repo_dir, ["fetch", "origin", "--prune"])
            _git(self.config.repo_dir, ["checkout", "--force", "main"])
            _git(self.config.repo_dir, ["reset", "--hard", "origin/main"])
            _git(self.config.repo_dir, ["clean", "-fd"])
        except Exception:
            pass

    def _checkout_pr(self, pr: Mapping[str, Any]) -> None:
        _git(self.config.repo_dir, ["fetch", "origin", "--prune"])
        _git(self.config.repo_dir, ["fetch", "origin", f"pull/{pr['number']}/head"])
        _git(self.config.repo_dir, ["checkout", "--detach", "FETCH_HEAD"])

    def _issue_for(self, number: str) -> dict[str, Any] | None:
        response = self.api(self.token, "GET", f"/repos/{self.config.repo}/issues/{number}")
        if response.status == 200 and isinstance(response.data, dict):
            return response.data
        return None

    def _merge(self, pr: Mapping[str, Any], number: str, entry: dict[str, Any], state: dict[str, Any]) -> dict[str, Any]:
        issue = self._issue_for(number)
        if issue is None or LABEL_READY not in _labels_of(issue):
            raise ReviewError(f"issue #{number} no longer carries agent/ready")
        merged = self.api(
            self.token, "PUT", f"/repos/{self.config.repo}/pulls/{pr['number']}/merge",
            {"merge_method": "squash", "commit_title": f"{pr.get('title')} (#{pr['number']})"},
        )
        if merged.status not in (200, 201):
            raise ReviewError(f"merge PR #{pr['number']} failed: HTTP {merged.status} {merged.error or ''}".strip())
        branch = str((pr.get("head") or {}).get("ref") or "")
        if branch:
            self.api(
                self.token, "DELETE",
                f"/repos/{self.config.repo}/git/refs/heads/{branch}",
            )
        self._label(int(number), [LABEL_MERGED])
        self._comment_pr(
            int(number),
            f"Automated review approved and merged PR #{pr['number']}: {pr.get('html_url')}",
        )
        entry["review_status"] = "merged"
        entry["merged_at"] = datetime.now(timezone.utc).isoformat()
        entry["merge_pr_number"] = pr["number"]
        self.store.save(state)
        self._reset_repository()
        return {"pr": pr["number"], "action": "merged"}

    def run(self, dry_run: bool | None = None) -> dict[str, Any]:
        dry = self.config.dry_run if dry_run is None else dry_run
        summary: dict[str, Any] = {"dry_run": dry, "open_prs": 0, "processed": []}
        with self.store.lock():
            state = self.store.load()
            issues_state = state.setdefault("issues", {})
            response = self.api(
                self.token, "GET",
                f"/repos/{self.config.repo}/pulls?state=open&per_page={self.config.poll_limit}",
            )
            if response.status != 200 or not isinstance(response.data, list):
                raise ReviewError(f"listing PRs failed: HTTP {response.status} {response.error or ''}".strip())
            prs = [
                pr for pr in response.data
                if isinstance(pr, dict) and _BRANCH_RE.match(str((pr.get("head") or {}).get("ref") or ""))
            ]
            summary["open_prs"] = len(prs)
            for pr in prs:
                pr_number = int(pr["number"])
                head = pr.get("head") or {}
                branch = str(head.get("ref") or "")
                match = _BRANCH_RE.match(branch)
                if not match:
                    continue
                number = match.group(1)
                entry = issues_state.setdefault(number, {})
                labels = _labels_of(pr)
                if LABEL_NEEDS_HUMAN in labels or LABEL_CHANGES_REQUESTED in labels:
                    continue
                if LABEL_MERGED in labels:
                    continue

                files_response = self.api(
                    self.token, "GET", f"/repos/{self.config.repo}/pulls/{pr_number}/files?per_page=100"
                )
                if files_response.status != 200 or not isinstance(files_response.data, list):
                    raise ReviewError(f"files for PR #{pr_number} failed: HTTP {files_response.status}")
                paths = [str(f.get("filename")) for f in files_response.data if isinstance(f, dict)]
                policy = evaluate_paths(paths, self.config.auto_merge_allowlist, self.config.protected_paths)
                if not policy.allowed:
                    if not dry:
                        self._label(pr_number, [LABEL_NEEDS_HUMAN])
                        self._comment_pr(pr_number, "Automated review stopped: " + "; ".join(policy.violations))
                        entry["review_status"] = "needs_human"
                        entry["review_last_error"] = "; ".join(policy.violations)
                        self.store.save(state)
                    summary["processed"].append({"pr": pr_number, "action": "needs_human", "error": "; ".join(policy.violations)})
                    continue

                if LABEL_APPROVED in labels:
                    if not self.config.allow_merge:
                        continue
                    if dry:
                        summary["processed"].append({"pr": pr_number, "action": "would_merge"})
                        continue
                    try:
                        summary["processed"].append(self._merge(pr, number, entry, state))
                    except Exception as exc:  # noqa: BLE001
                        entry["review_status"] = "needs_human"
                        entry["review_last_error"] = str(exc)[:500]
                        self.store.save(state)
                        summary["processed"].append({"pr": pr_number, "action": "merge_failed", "error": str(exc)[:300]})
                    continue

                checks = self._checks(str(head.get("sha") or ""))
                if checks is None:
                    summary["processed"].append({"pr": pr_number, "action": "checks_unavailable"})
                    continue
                status, check_detail = checks
                if status == "running":
                    summary["processed"].append({"pr": pr_number, "action": "waiting_for_checks", "detail": check_detail})
                    continue
                if status == "failed":
                    if not dry:
                        self._label(pr_number, [LABEL_CI_FAILED])
                        self._comment_pr(pr_number, f"Automated review stopped: {check_detail}")
                        entry["review_status"] = "ci_failed"
                        entry["review_last_error"] = check_detail
                        self.store.save(state)
                    summary["processed"].append({"pr": pr_number, "action": "ci_failed", "detail": check_detail})
                    continue

                if dry:
                    summary["processed"].append({"pr": pr_number, "action": "would_review"})
                    continue

                try:
                    self._checkout_pr(pr)
                    payload = {
                        "PRNumber": str(pr_number),
                        "PRTitle": str(pr.get("title") or ""),
                        "PRAuthor": str((pr.get("user") or {}).get("login") or ""),
                        "PRUrl": str(pr.get("html_url") or ""),
                        "IssueNumber": number,
                        "IssueTitle": str(entry.get("issue_title") or ""),
                        "ChecksSummary": check_detail,
                    }
                    reply = self.trigger(
                        self.config, self.config.review_routine_id, payload,
                        f"review-pr-{pr_number}-{head.get('sha', '')[:12]}",
                    )
                    snapshot = self.wait(self.config, reply.run_id)
                    if snapshot.state != "done":
                        raise ReviewError(f"review run {reply.run_id} ended {snapshot.state}")
                    answer = extract_tape_value(snapshot, "ReviewResult")
                    if not answer:
                        raise ReviewError(f"review run {reply.run_id} produced no ReviewResult")
                    decision = parse_review_result(answer)
                    event = "APPROVE" if decision.verdict == "APPROVED" else "REQUEST_CHANGES"
                    review_response = self.api(
                        self.token, "POST", f"/repos/{self.config.repo}/pulls/{pr_number}/reviews",
                        {"event": event, "body": decision.review},
                    )
                    if review_response.status not in (200, 201):
                        raise ReviewError(f"posting review failed: HTTP {review_response.status}")
                    entry["review_verdict"] = decision.verdict
                    entry["review_run_id"] = reply.run_id
                    entry["review_updated_at"] = datetime.now(timezone.utc).isoformat()
                    if decision.verdict == "APPROVED":
                        self._label(pr_number, [LABEL_APPROVED])
                        entry["review_status"] = "approved"
                        self.store.save(state)
                        summary_item = {"pr": pr_number, "action": "approved"}
                        if self.config.allow_merge:
                            if dry:
                                summary_item["action"] = "would_merge"
                            else:
                                summary_item = self._merge(pr, number, entry, state)
                        summary["processed"].append(summary_item)
                    else:
                        self._label(pr_number, [LABEL_CHANGES_REQUESTED])
                        entry["review_status"] = "changes_requested"
                        entry["review_feedback"] = decision.review
                        self.store.save(state)
                        summary["processed"].append({"pr": pr_number, "action": "changes_requested"})
                except Exception as exc:  # noqa: BLE001
                    entry["review_status"] = "needs_human"
                    entry["review_last_error"] = str(exc)[:500]
                    self.store.save(state)
                    summary["processed"].append({"pr": pr_number, "action": "review_failed", "error": str(exc)[:300]})
                finally:
                    self._reset_repository()

            state["last_poll_at"] = datetime.now(timezone.utc).isoformat()
            self.store.save(state)
        return summary
