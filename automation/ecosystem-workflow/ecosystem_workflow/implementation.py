"""Phase 2 implementation: branch the issue, run the implementer, open a PR.

The controller prepares the working tree, triggers the implementer routine,
checks the changed paths against the policy, commits and pushes the branch
with a short-lived GitHub App token, and opens a PR. It never merges: human
review/merge is still required in this phase.
"""

from __future__ import annotations

import os
import re
import subprocess
import tempfile
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable, Mapping

from .config import WorkflowConfig
from .github_auth import (
    api_request,
    load_app_metadata,
    load_reviewer_token,
    mint_installation_token,
    private_key_path,
)
from .labels import (
    LABEL_DEFINITIONS,
    LABEL_IMPLEMENT_FAILED,
    LABEL_IMPLEMENTING,
    LABEL_NEEDS_HUMAN,
    LABEL_PR_OPEN,
    LABEL_READY,
)
from .policy import evaluate_paths
from .routine import (
    RunSnapshot,
    RoutineError,
    TriggerReply,
    extract_tape_value,
    trigger_routine,
    wait_for_run,
)
from .state import StateStore


class ImplementationError(Exception):
    """Implementation could not produce a safe, pushable pull request."""


class ImplementationPolicyError(ImplementationError):
    """The changed paths were outside the automatic allowlist or protected."""


@dataclass(frozen=True)
class ImplementationDecision:
    summary: str
    status: str


_STATUS_RE = re.compile(r"(?im)\bSTATUS\s*:\s*(READY-FOR-PR|BLOCKED)\b")


def parse_implementation_result(text: str) -> ImplementationDecision:
    if not isinstance(text, str) or not text.strip():
        raise ImplementationError("implementation result is empty")
    match = _STATUS_RE.search(text)
    if not match:
        raise ImplementationError("implementation result has no STATUS line")
    status = match.group(1).upper()
    if status != "READY-FOR-PR":
        raise ImplementationError("implementer reported BLOCKED")
    return ImplementationDecision(summary=text.strip(), status=status)


def _git(repo_dir: Path, args: list[str], env: Mapping[str, str] | None = None) -> subprocess.CompletedProcess[str]:
    command = ["git", "-c", f"safe.directory={repo_dir}", "-C", str(repo_dir), *args]
    merged_env = os.environ.copy()
    if env:
        merged_env.update(env)
    result = subprocess.run(command, capture_output=True, text=True, env=merged_env)
    if result.returncode != 0:
        detail = (result.stderr or result.stdout or "").strip()[:500]
        raise ImplementationError(f"git {' '.join(args[:2])} failed: {detail}")
    return result


def choose_branch(repo_dir: Path, issue_number: str, attempt: int) -> str:
    base = f"agent/issue-{issue_number}"
    candidate = base if attempt <= 1 else f"{base}-{attempt}"
    if attempt > 1:
        return candidate
    probe = _git(repo_dir, ["ls-remote", "--heads", "origin", candidate])
    if probe.stdout.strip():
        candidate = f"{base}-{attempt + 1}"
    return candidate


def prepare_repository(repo_dir: Path, branch: str) -> None:
    _git(repo_dir, ["fetch", "origin", "--prune"])
    status = _git(repo_dir, ["status", "--porcelain", "--untracked-files=all"]).stdout.strip()
    if status:
        _git(repo_dir, ["reset", "--hard", "origin/main"])
        _git(repo_dir, ["clean", "-fd"])
    _git(repo_dir, ["checkout", "-B", branch, "origin/main"])


def changed_paths(repo_dir: Path) -> list[str]:
    output = _git(repo_dir, ["status", "--porcelain", "--untracked-files=all"]).stdout
    paths: list[str] = []
    for line in output.splitlines():
        if len(line) < 4:
            continue
        path = line[3:].strip()
        if " -> " in path:
            path = path.split(" -> ", 1)[1]
        if path.startswith('"') and path.endswith('"'):
            path = path[1:-1]
        if path:
            paths.append(path)
    return paths


def commit_changes(repo_dir: Path, message: str) -> str:
    _git(repo_dir, ["add", "-A"])
    staged = subprocess.run(
        ["git", "-c", f"safe.directory={repo_dir}", "-C", str(repo_dir), "diff", "--cached", "--quiet"],
        capture_output=True,
        text=True,
        env=os.environ.copy(),
    )
    if staged.returncode == 0:
        raise ImplementationError("no changes to commit")
    _git(
        repo_dir,
        ["-c", "user.name=EcosystemLander", "-c", "user.email=ecosystemlander@users.noreply.github.com",
         "commit", "-m", message],
    )
    return _git(repo_dir, ["rev-parse", "HEAD"]).stdout.strip()


def push_branch(repo_dir: Path, branch: str, repo: str, token: str, state_dir: Path) -> None:
    state_dir.mkdir(parents=True, exist_ok=True, mode=0o700)
    fd, askpass = tempfile.mkstemp(dir=state_dir, prefix=".askpass-", text=True)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            handle.write(
                "#!/bin/sh\n"
                'case "$1" in\n'
                "  *Username*|*username*) echo x-access-token ;;\n"
                '  *) echo "$ECOSYSTEM_GIT_TOKEN" ;;\n'
                "esac\n"
            )
        os.chmod(askpass, 0o700)
        _git(
            repo_dir,
            ["push", f"https://github.com/{repo}.git", f"HEAD:refs/heads/{branch}"],
            env={"GIT_ASKPASS": askpass, "GIT_TERMINAL_PROMPT": "0", "ECOSYSTEM_GIT_TOKEN": token},
        )
    finally:
        if os.path.exists(askpass):
            os.unlink(askpass)


def _labels_of(issue: Mapping[str, Any]) -> set[str]:
    result: set[str] = set()
    for label in issue.get("labels") or []:
        if isinstance(label, Mapping) and label.get("name"):
            result.add(str(label["name"]))
        elif isinstance(label, str):
            result.add(label)
    return result


def _issue_payload(issue: Mapping[str, Any], entry: Mapping[str, Any], branch: str) -> dict[str, str]:
    author = issue.get("user") or {}
    labels = sorted(_labels_of(issue))
    assessment = str(entry.get("triage_assessment") or "")
    feedback = str(entry.get("review_feedback") or "").strip()
    if feedback:
        assessment = (
            (assessment + "\n\n" if assessment else "")
            + "Review feedback to address in this revision:\n" + feedback
            + "\n\nApply the feedback above and still end your response with exactly these blocks:\n"
            + "IMPLEMENTATION:\n<summary of files changed and why>\n"
            + "TESTS:\n<commands actually run and results, or 'not run: reason'>\n"
            + "STATUS: READY-FOR-PR"
        )
    return {
        "IssueNumber": str(issue.get("number") or ""),
        "IssueTitle": str(issue.get("title") or ""),
        "IssueAuthor": str(author.get("login") or ""),
        "IssueUrl": str(issue.get("html_url") or ""),
        "IssueLabels": ", ".join(labels),
        "IssueBody": str(issue.get("body") or ""),
        "TriageVerdict": str(entry.get("triage_verdict") or ""),
        "TriageAssessment": assessment,
        "BranchName": branch,
    }


class ImplementationController:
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
            raise ImplementationError(f"no label definition for {name!r}")
        color, description = LABEL_DEFINITIONS[name]
        response = self.api(
            self.token, "POST", f"/repos/{self.config.repo}/labels",
            {"name": name, "color": color, "description": description},
        )
        if response.status not in (200, 201, 422):
            raise ImplementationError(f"could not create label {name}: HTTP {response.status}")
        self._ensured_labels.add(name)

    def _add_labels(self, number: str, labels: list[str]) -> None:
        for label in labels:
            self._ensure_label(label)
        response = self.api(
            self.token, "POST", f"/repos/{self.config.repo}/issues/{number}/labels", {"labels": labels}
        )
        if response.status not in (200, 201):
            raise ImplementationError(f"label #{number} failed: HTTP {response.status} {response.error or ''}".strip())

    def _comment(self, number: str, body: str) -> None:
        response = self.api(
            self.token, "POST", f"/repos/{self.config.repo}/issues/{number}/comments", {"body": body}
        )
        if response.status not in (200, 201):
            raise ImplementationError(f"comment #{number} failed: HTTP {response.status} {response.error or ''}".strip())

    def _app_token(self) -> str:
        metadata = load_app_metadata(self.config.secrets_dir)
        if metadata.installation_id is None:
            raise ImplementationError("lander-app.json has no installation_id")
        response, _ = mint_installation_token(
            metadata.app_id,
            private_key_path(self.config.secrets_dir),
            metadata.installation_id,
            repository=self.config.repo,
        )
        if response.status not in (200, 201) or not isinstance(response.data, dict) or not response.data.get("token"):
            raise ImplementationError(f"app installation token failed: HTTP {response.status}")
        return str(response.data["token"])

    def _reset_repository(self) -> None:
        try:
            _git(self.config.repo_dir, ["reset", "--hard", "origin/main"])
            _git(self.config.repo_dir, ["clean", "-fd"])
        except Exception:
            pass

    def _implement_issue(self, issue: Mapping[str, Any], number: str, entry: dict[str, Any], state: dict[str, Any]) -> dict[str, Any]:
        attempt = int(entry.get("implementation_attempts") or 0)
        branch = choose_branch(self.config.repo_dir, number, attempt)
        prepare_repository(self.config.repo_dir, branch)
        entry["implementation_branch"] = branch
        self.store.save(state)

        reply = self.trigger(
            self.config,
            self.config.implement_routine_id,
            _issue_payload(issue, entry, branch),
            f"implement-issue-{number}-attempt-{attempt}",
        )
        entry["implementation_run_id"] = reply.run_id
        self.store.save(state)
        snapshot = self.wait(self.config, reply.run_id)
        if snapshot.state != "done":
            detail = "; ".join(snapshot.messages[-3:]) if snapshot.messages else snapshot.state
            raise ImplementationError(f"implementation run {reply.run_id} ended {snapshot.state}: {detail}")
        answer = extract_tape_value(snapshot, "ImplementationResult")
        if not answer:
            raise ImplementationError(f"implementation run {reply.run_id} produced no ImplementationResult")
        decision = parse_implementation_result(answer)

        paths = changed_paths(self.config.repo_dir)
        if not paths:
            raise ImplementationError("implementer changed no files")
        policy = evaluate_paths(paths, self.config.auto_merge_allowlist, self.config.protected_paths)
        if not policy.allowed:
            raise ImplementationPolicyError("path policy: " + "; ".join(policy.violations))

        title = str(issue.get("title") or f"Address issue #{number}").strip()
        title = title[:200]
        summary = decision.summary[:4000]
        body = (
            f"Fixes #{number}\n\n"
            f"## Summary\n{title}\n\n"
            f"## Triage\n{entry.get('triage_verdict') or 'not recorded'}: "
            f"{entry.get('triage_assessment') or 'no triage assessment recorded'}\n\n"
            f"## Implementation\n{summary}\n\n"
            "---\n"
            "*Opened by the Ecosystem automated improvement workflow. Human review is required.*"
        )
        commit_changes(self.config.repo_dir, f"fix: {title} (#{number})")
        token = self._app_token()
        push_branch(self.config.repo_dir, branch, self.config.repo, token, self.config.state_dir)

        response = self.api(
            token, "POST", f"/repos/{self.config.repo}/pulls",
            {"title": title, "head": branch, "base": "main", "body": body},
        )
        if response.status not in (200, 201) or not isinstance(response.data, dict):
            raise ImplementationError(f"opening PR failed: HTTP {response.status} {response.error or ''}".strip())
        pr_number = response.data.get("number")
        pr_url = response.data.get("html_url")
        if not pr_number:
            raise ImplementationError("opening PR returned no number")

        self._add_labels(number, [LABEL_PR_OPEN])
        self._comment(number, f"Automated implementation opened PR #{pr_number}: {pr_url}")

        # A revision replaces the reviewed PR; close the superseded one so the
        # review poller never sees two live PRs for the same issue.
        previous_pr = entry.get("pr_number") if entry.get("review_status") == "changes_requested" else None
        if previous_pr and str(previous_pr) != str(pr_number):
            close_response = self.api(token, "PATCH", f"/repos/{self.config.repo}/pulls/{previous_pr}", {"state": "closed"})
            if close_response.status in (200, 201):
                entry["superseded_pr"] = previous_pr

        entry["implementation_status"] = "pr_open"
        entry["pr_number"] = pr_number
        entry["pr_url"] = pr_url
        entry["review_status"] = "pending"
        entry["review_feedback"] = ""
        entry["implementation_updated_at"] = datetime.now(timezone.utc).isoformat()
        self.store.save(state)
        return {"issue": number, "action": "pr_opened", "pr": pr_number, "branch": branch}

    def run(self, dry_run: bool | None = None) -> dict[str, Any]:
        dry = self.config.dry_run if dry_run is None else dry_run
        summary: dict[str, Any] = {"dry_run": dry, "open_issues": 0, "processed": []}

        with self.store.lock():
            state = self.store.load()
            issues_state = state.setdefault("issues", {})
            response = self.api(
                self.token, "GET",
                f"/repos/{self.config.repo}/issues?state=open&per_page={self.config.poll_limit}"
                "&sort=created&direction=desc",
            )
            if response.status != 200 or not isinstance(response.data, list):
                raise ImplementationError(
                    f"listing issues failed: HTTP {response.status} {response.error or ''}".strip()
                )
            open_issues = [item for item in response.data if isinstance(item, dict) and not item.get("pull_request")]
            summary["open_issues"] = len(open_issues)
            for issue in open_issues:
                number = str(issue.get("number"))
                labels = _labels_of(issue)
                if LABEL_READY not in labels:
                    continue
                entry = issues_state.setdefault(number, {})
                revising = entry.get("review_status") == "changes_requested"
                if labels & {LABEL_IMPLEMENTING, LABEL_IMPLEMENT_FAILED, LABEL_NEEDS_HUMAN}:
                    continue
                if not revising and (LABEL_PR_OPEN in labels or entry.get("implementation_status") == "pr_open"):
                    continue
                attempts = int(entry.get("implementation_attempts") or 0)
                if attempts >= self.config.implement_max_attempts:
                    entry["implementation_status"] = "failed"
                    self.store.save(state)
                    try:
                        self._add_labels(number, [LABEL_NEEDS_HUMAN])
                        self._comment(number, "Automated implementation reached its attempt cap; human review required.")
                    except Exception:
                        pass
                    continue
                if dry:
                    summary["processed"].append({"issue": number, "action": "would_implement"})
                    continue
                entry["implementation_attempts"] = attempts + 1
                entry["implementation_status"] = "running"
                entry["implementation_started_at"] = datetime.now(timezone.utc).isoformat()
                self.store.save(state)
                try:
                    summary["processed"].append(self._implement_issue(issue, number, entry, state))
                except ImplementationPolicyError as exc:
                    entry["implementation_status"] = "needs_human"
                    entry["implementation_last_error"] = str(exc)[:500]
                    self.store.save(state)
                    self._reset_repository()
                    try:
                        self._add_labels(number, [LABEL_NEEDS_HUMAN])
                        self._comment(number, f"Automated implementation stopped for human review: {str(exc)[:500]}")
                    except Exception:
                        pass
                    summary["processed"].append({"issue": number, "action": "needs_human", "error": str(exc)[:300]})
                except Exception as exc:  # noqa: BLE001
                    entry["implementation_status"] = "failed"
                    entry["implementation_last_error"] = str(exc)[:500]
                    self.store.save(state)
                    self._reset_repository()
                    if int(entry.get("implementation_attempts") or 0) >= self.config.implement_max_attempts:
                        try:
                            self._add_labels(number, [LABEL_IMPLEMENT_FAILED])
                        except Exception:
                            pass
                    summary["processed"].append({"issue": number, "action": "implementation_failed", "error": str(exc)[:300]})

            state["last_poll_at"] = datetime.now(timezone.utc).isoformat()
            self.store.save(state)
        return summary
