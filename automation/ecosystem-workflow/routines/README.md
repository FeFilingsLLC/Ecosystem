# Workflow routines

These JSON files are specs for the routine-authoring compiler, not stored
routines. A controller triggers the resulting routines with a flat payload;
a routine is always `trigger: "on-demand"` so nothing fires on its own.

- `ecosystem-issue-triage.json` — Phase 1. The controller supplies
  `IssueNumber`, `IssueTitle`, `IssueAuthor`, `IssueUrl`, `IssueLabels` and
  `IssueBody`; the `coordinator` agent returns `TriageResult` ending in
  `VERDICT:` and `ASSESSMENT:` blocks. The agent has no GitHub credentials and
  makes no edits; the controller posts the comment and applies labels.
- `ecosystem-issue-implement.json` — Phase 2. Triggered only for an issue
  carrying `agent/ready`. The controller checks out `{BranchName}`, passes the
  issue and triage assessment, and the `software-1` agent edits the working
  tree and returns `ImplementationResult` ending in `STATUS: READY-FOR-PR`
  (or `STATUS: BLOCKED`). The agent does not commit, push, or call GitHub; the
  controller validates paths, commits/pushes with the App token and opens the
  PR.
- `ecosystem-pr-review.json` — Phase 3. The controller checks out the PR head
  and passes PR/issue metadata plus the required check result to the
  `architect` agent. It returns `ReviewResult` ending in `VERDICT: APPROVED` or
  `VERDICT: CHANGES` and a `REVIEW:` comment; the controller posts the formal
  review and merges only when policy, checks, reviewer approval and
  `allow_merge` all permit.

Validate and save a spec with the routine-authoring CLI on the target host
(`routine.py check <spec>` then `routine.py save <spec>`). Saving creates a
draft; enabling it is the owner's key. The implementation and PR-review specs
are added in later phases; do not enable a routine before its controller
handler and safety checks exist.
