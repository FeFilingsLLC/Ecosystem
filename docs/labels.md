# Workflow labels

The `agent/*` labels are how the automated improvement workflow records where
an issue is in the pipeline. They are applied by the host controller (see
[automation.md](automation.md)); a human maintainer never has to remember the
names, only `agent/ready`, which is the human go-ahead for Phase 2.

The authoritative list of implemented labels lives in
`automation/ecosystem-workflow/ecosystem_workflow/labels.py`. Keep this page
and that file in sync.

## Issue labels

| Label | Meaning | State |
|---|---|---|
| `agent/triaged` | The issue has been assessed by automated triage. Applied on every triage run regardless of outcome. | implemented |
| `agent/confirmed` | Triage confirmed the claim in the issue; the issue is waiting for a maintainer to authorise implementation. | implemented |
| `agent/needs-info` | Triage could not confirm the claim; more information is needed before work can start. | implemented |
| `agent/declined` | Triage found the issue invalid or not actionable; no agent work will be done. | implemented |
| `agent/triage-failed` | The triage run itself failed; nothing was concluded about the issue. | implemented |
| `agent/ready` | **Human-applied.** A maintainer has authorised agent implementation; this is the only label a person is expected to set. | implemented |
| `agent/implementing` | The workflow is working on the issue on a branch. | implemented |
| `agent/pr-open` | The workflow opened a pull request for the issue. | implemented |
| `agent/implementation-failed` | The automated implementation run failed. | implemented |
| `agent/needs-human` | The workflow stopped and needs human review before continuing. | implemented |

## Pull-request and review labels

These describe the review/auto-merge side of the flow. **Not yet implemented** —
they are the planned vocabulary for the review step and automatic merge
described in [automation.md](automation.md). Nothing in the controller applies
them today.

| Label | Planned meaning |
|---|---|
| `agent/reviewing` | An independent reviewer agent is analysing the pull request. |
| `agent/approved` | The review passed and the pull request is eligible for automatic merge. |
| `agent/changes-requested` | The review asked for changes; the implementation must be reworked. |
| `agent/merged` | The controller merged the pull request under the auto-merge path policy. |

Automatic merge is gated by the path policy in
`automation/ecosystem-workflow/ecosystem_workflow/policy.py`: a pull request is
only merged automatically when every changed path is inside the allowlist.
`agent/approved` alone is never sufficient.
