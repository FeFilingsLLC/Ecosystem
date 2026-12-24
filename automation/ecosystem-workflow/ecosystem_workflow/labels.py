"""Labels used by the workflow controller."""

from __future__ import annotations

LABEL_TRIAGED = "agent/triaged"
LABEL_CONFIRMED = "agent/confirmed"
LABEL_NEEDS_INFO = "agent/needs-info"
LABEL_DECLINED = "agent/declined"
LABEL_TRIAGE_FAILED = "agent/triage-failed"
LABEL_READY = "agent/ready"
LABEL_IMPLEMENTING = "agent/implementing"
LABEL_PR_OPEN = "agent/pr-open"
LABEL_IMPLEMENT_FAILED = "agent/implementation-failed"
LABEL_REVIEWING = "agent/reviewing"
LABEL_APPROVED = "agent/approved"
LABEL_CHANGES_REQUESTED = "agent/changes-requested"
LABEL_CI_FAILED = "agent/ci-failed"
LABEL_MERGED = "agent/merged"
LABEL_RELEASED = "agent/released"
LABEL_TAGGED = "agent/tagged"
LABEL_RELEASE_PUBLISHED = "agent/release-published"
LABEL_DEPLOYED = "agent/deployed"
LABEL_RELEASE_FAILED = "agent/release-failed"
LABEL_NEEDS_HUMAN = "agent/needs-human"

OUTCOME_LABELS = {
    "CONFIRMED": LABEL_CONFIRMED,
    "UNCERTAIN": LABEL_NEEDS_INFO,
    "INVALID": LABEL_DECLINED,
}

LABEL_DEFINITIONS = {
    LABEL_TRIAGED: ("5319e7", "Issue assessed by the automated triage workflow"),
    LABEL_CONFIRMED: ("0e8a16", "Issue claim confirmed by triage; awaiting maintainer agent/ready"),
    LABEL_NEEDS_INFO: ("fbca04", "Triage could not confirm the claim; more information needed"),
    LABEL_DECLINED: ("d93f0b", "Triage found the issue invalid or not actionable"),
    LABEL_TRIAGE_FAILED: ("d93f0b", "Automated issue triage failed"),
    LABEL_READY: ("1d76db", "Maintainer authorized agent implementation"),
    LABEL_IMPLEMENTING: ("1d76db", "The workflow is implementing this issue on a branch"),
    LABEL_PR_OPEN: ("0e8a16", "The workflow opened a pull request for this issue"),
    LABEL_IMPLEMENT_FAILED: ("d93f0b", "Automated implementation failed"),
    LABEL_REVIEWING: ("1d76db", "The workflow is reviewing this pull request"),
    LABEL_APPROVED: ("0e8a16", "Independent reviewer approved this pull request"),
    LABEL_CHANGES_REQUESTED: ("fbca04", "Independent reviewer requested changes"),
    LABEL_CI_FAILED: ("d93f0b", "Required checks failed on this pull request"),
    LABEL_MERGED: ("0e8a16", "The workflow merged this pull request"),
    LABEL_RELEASED: ("0e8a16", "The workflow cut a release for this issue"),
    LABEL_TAGGED: ("1d76db", "The workflow created the release tag and is waiting for images"),
    LABEL_RELEASE_PUBLISHED: ("1d76db", "The workflow published the GitHub release and is waiting for assets and delivery"),
    LABEL_DEPLOYED: ("0e8a16", "The release containing this change was deployed on EC2"),
    LABEL_RELEASE_FAILED: ("d93f0b", "Automated release or deployment failed"),
    LABEL_NEEDS_HUMAN: ("d93f0b", "Automated workflow stopped for human review"),
}
