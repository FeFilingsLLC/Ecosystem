"""Phase 1 triage poller: assess new GitHub issues and publish the result.

The controller is the only writer to GitHub. The routine's agent sees the issue
as untrusted data, has no GitHub credential, and returns text; this module
parses that text, posts one comment, applies the triage labels and records the
per-issue state.
"""

from __future__ import annotations

import re
import subprocess
import time
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable, Mapping

from .config import WorkflowConfig
from .github_auth import api_request, load_reviewer_token
from .labels import (
    LABEL_DEFINITIONS,
    LABEL_TRIAGE_FAILED,
    LABEL_TRIAGED,
    OUTCOME_LABELS,
)
from .routine import (
    RunSnapshot,
    RoutineError,
    TriggerReply,
    extract_tape_value,
    trigger_routine,
    wait_for_run,
)
from .state import StateStore


class TriageError(Exception):
    """Triage could not produce a publishable result."""


@dataclass(frozen=True)
class TriageDecision:
    verdict: str
    assessment: str


_VERDICT_RE = re.compile(r"(?im)^\s*VERDICT\s*:\s*(CONFIRMED|UNCERTAIN|INVALID)\b")
_ASSESSMENT_RE = re.compile(r"(?is)\bASSESSMENT\s*:\s*(.*)$")


def parse_triage_result(text: str) -> TriageDecision:
    if not isinstance(text, str) or not text.strip():
        raise TriageError("triage result is empty")
    verdict_match = _VERDICT_RE.search(text)
    if not verdict_match:
        raise TriageError("triage result has no VERDICT line")
    assessment_match = _ASSESSMENT_RE.search(text)
    if not assessment_match:
        raise TriageError("triage result has no ASSESSMENT block")
    assessment = assessment_match.group(1).strip()
    if not assessment:
        raise TriageError("triage result has an empty ASSESSMENT block")
    return TriageDecision(assessment=assessment, verdict=verdict_match.group(1).upper())


def build_issue_payload(issue: Mapping[str, Any]) -> dict[str, str]:
    labels = []
    for label in issue.get("labels") or []:
        if isinstance(label, Mapping) and label.get("name"):
            labels.append(str(label["name"]))
        elif isinstance(label, str):
            labels.append(label)
    author = issue.get("user") or {}
    return {
        "IssueNumber": str(issue.get("number") or ""),
        "IssueTitle": str(issue.get("title") or ""),
        "IssueAuthor": str(author.get("login") or ""),
        "IssueUrl": str(issue.get("html_url") or ""),
        "IssueLabels": ", ".join(labels),
        "IssueBody": str(issue.get("body") or ""),
    }


def sync_repository(repo_dir: Path) -> None:
    """Bring the shared checkout to origin/main before a triage agent reads it.

    Triage runs against the host-side checkout mounted into the engine; without
    this, it inspects whatever commit the last implementation/review left behind.
    """
    command = ["git", "-c", f"safe.directory={repo_dir}", "-C", str(repo_dir)]
    for args in (
        ["fetch", "origin", "--prune"],
        ["checkout", "--force", "main"],
        ["reset", "--hard", "origin/main"],
        ["clean", "-fd"],
    ):
        result = subprocess.run([*command, *args], capture_output=True, text=True)
        if result.returncode != 0:
            detail = (result.stderr or result.stdout or "").strip()[:500]
            raise TriageError(f"git {' '.join(args[:2])} failed: {detail}")


def _issue_labels(issue: Mapping[str, Any]) -> set[str]:
    result: set[str] = set()
    for label in issue.get("labels") or []:
        if isinstance(label, Mapping) and label.get("name"):
            result.add(str(label["name"]))
        elif isinstance(label, str):
            result.add(label)
    return result


def _comment_body(decision: TriageDecision) -> str:
    return (
        "## Automated triage\n\n"
        f"**Verdict:** {decision.verdict}\n\n"
        f"{decision.assessment}\n\n"
        "---\n"
        "*Posted by the Ecosystem issue triage workflow. A maintainer can apply "
        "`agent/ready` to authorize agent implementation.*"
    )


class TriageController:
    def __init__(
        self,
        config: WorkflowConfig,
        api: Callable[..., Any] = api_request,
        trigger: Callable[..., TriggerReply] = trigger_routine,
        wait: Callable[..., RunSnapshot] = wait_for_run,
        sync: Callable[[Path], None] = sync_repository,
    ) -> None:
        self.config = config
        self.api = api
        self.trigger = trigger
        self.wait = wait
        self.sync = sync
        self.store = StateStore(config.state_dir)
        self.token = load_reviewer_token(config.secrets_dir)
        self._ensured_labels: set[str] = set()

    def _ensure_label(self, name: str) -> None:
        if name in self._ensured_labels:
            return
        if name not in LABEL_DEFINITIONS:
            raise TriageError(f"no label definition for {name!r}")
        color, description = LABEL_DEFINITIONS[name]
        response = self.api(
            self.token,
            "POST",
            f"/repos/{self.config.repo}/labels",
            {"name": name, "color": color, "description": description},
        )
        if response.status not in (200, 201, 422):
            raise TriageError(f"could not create label {name}: HTTP {response.status} {response.error or ''}".strip())
        self._ensured_labels.add(name)

    def _publish_result(self, number: str, entry: dict[str, Any], state: dict[str, Any]) -> None:
        verdict = entry.get("triage_verdict")
        assessment = entry.get("triage_assessment")
        if verdict not in OUTCOME_LABELS or not assessment:
            raise TriageError(f"issue #{number} has no saved triage result")
        outcome_label = OUTCOME_LABELS[verdict]
        self._ensure_label(LABEL_TRIAGED)
        self._ensure_label(outcome_label)

        if not entry.get("triage_comment_id"):
            response = self.api(
                self.token,
                "POST",
                f"/repos/{self.config.repo}/issues/{number}/comments",
                {"body": _comment_body(TriageDecision(verdict=verdict, assessment=assessment))},
            )
            if response.status not in (200, 201):
                raise TriageError(f"comment on #{number} failed: HTTP {response.status} {response.error or ''}".strip())
            comment_id = response.data.get("id") if isinstance(response.data, dict) else None
            entry["triage_comment_id"] = comment_id
            entry["triage_status"] = "commented"
            self.store.save(state)

        response = self.api(
            self.token,
            "POST",
            f"/repos/{self.config.repo}/issues/{number}/labels",
            {"labels": [LABEL_TRIAGED, outcome_label]},
        )
        if response.status not in (200, 201):
            raise TriageError(f"label #{number} failed: HTTP {response.status} {response.error or ''}".strip())
        entry["triage_status"] = "done"
        entry["triage_updated_at"] = datetime.now(timezone.utc).isoformat()
        self.store.save(state)

    def _triage_issue(self, issue: Mapping[str, Any], number: str, entry: dict[str, Any], state: dict[str, Any]) -> str:
        attempt = int(entry.get("triage_attempts") or 0)
        payload = build_issue_payload(issue)
        reply = self.trigger(
            self.config,
            self.config.triage_routine_id,
            payload,
            f"triage-issue-{number}-attempt-{attempt}",
        )
        entry["triage_run_id"] = reply.run_id
        self.store.save(state)
        snapshot = self.wait(self.config, reply.run_id)
        if snapshot.state != "done":
            detail = "; ".join(snapshot.messages[-3:]) if snapshot.messages else snapshot.state
            raise TriageError(f"routine run {reply.run_id} ended {snapshot.state}: {detail}")
        answer = extract_tape_value(snapshot, "TriageResult")
        if not answer:
            raise TriageError(f"routine run {reply.run_id} produced no TriageResult")
        decision = parse_triage_result(answer)
        entry["triage_verdict"] = decision.verdict
        entry["triage_assessment"] = decision.assessment
        entry["triage_status"] = "result_ready"
        self.store.save(state)
        self._publish_result(number, entry, state)
        return decision.verdict

    def _label_failure(self, number: str) -> None:
        self._ensure_label(LABEL_TRIAGE_FAILED)
        self.api(
            self.token,
            "POST",
            f"/repos/{self.config.repo}/issues/{number}/labels",
            {"labels": [LABEL_TRIAGE_FAILED]},
        )

    def run(self, dry_run: bool | None = None) -> dict[str, Any]:
        dry = self.config.dry_run if dry_run is None else dry_run
        summary: dict[str, Any] = {"dry_run": dry, "open_issues": 0, "processed": []}

        with self.store.lock():
            state = self.store.load()
            issues_state = state.setdefault("issues", {})
            if not dry:
                self.sync(self.config.repo_dir)
            response = self.api(
                self.token,
                "GET",
                f"/repos/{self.config.repo}/issues?state=open&per_page={self.config.poll_limit}"
                "&sort=created&direction=desc",
            )
            if response.status != 200 or not isinstance(response.data, list):
                raise TriageError(
                    f"listing issues failed: HTTP {response.status} {response.error or ''}".strip()
                )

            open_issues = [item for item in response.data if isinstance(item, dict) and not item.get("pull_request")]
            summary["open_issues"] = len(open_issues)

            for issue in open_issues:
                number = str(issue.get("number"))
                labels = _issue_labels(issue)
                entry = issues_state.setdefault(number, {})

                if entry.get("triage_status") == "done" or any(label.startswith("agent/") for label in labels):
                    continue

                if entry.get("triage_status") in ("result_ready", "commented"):
                    try:
                        self._publish_result(number, entry, state)
                        summary["processed"].append({"issue": number, "action": "triaged", "verdict": entry.get("triage_verdict")})
                    except Exception as exc:  # noqa: BLE001 - report per issue and continue
                        summary["processed"].append({"issue": number, "action": "publish_failed", "error": str(exc)[:300]})
                    continue

                attempts = int(entry.get("triage_attempts") or 0)
                if attempts >= self.config.triage_max_attempts:
                    entry["triage_status"] = "failed"
                    self.store.save(state)
                    continue

                if dry:
                    summary["processed"].append({"issue": number, "action": "would_triage"})
                    continue

                entry["triage_attempts"] = attempts + 1
                entry["triage_status"] = "running"
                entry["triage_started_at"] = datetime.now(timezone.utc).isoformat()
                self.store.save(state)
                try:
                    verdict = self._triage_issue(issue, number, entry, state)
                    summary["processed"].append({"issue": number, "action": "triaged", "verdict": verdict})
                except Exception as exc:  # noqa: BLE001 - one bad issue must not stop the poll
                    entry["triage_status"] = "failed"
                    entry["triage_last_error"] = str(exc)[:500]
                    self.store.save(state)
                    if int(entry.get("triage_attempts") or 0) >= self.config.triage_max_attempts:
                        try:
                            self._label_failure(number)
                        except Exception:
                            pass
                    summary["processed"].append({"issue": number, "action": "triage_failed", "error": str(exc)[:300]})

            state["last_poll_at"] = datetime.now(timezone.utc).isoformat()
            self.store.save(state)
        return summary
