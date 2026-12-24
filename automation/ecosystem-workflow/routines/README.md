# Workflow routines

These JSON files are specs for the routine-authoring compiler. The intake routine runs on the Routine Manager's cron; the triage and
implementation child routines are triggered on demand by the intake (or by a
controller payload for the retained host-side specs).

- `ecosystem-issue-intake.json` — scheduled every 2 minutes. Syncs the shared
  checkout to `origin/main`, queries GitHub for open issues without
  `agent/triaged` (and without `agent/triage-failed` / `agent/needs-human`),
  extracts the issue numbers, and fans out `ecosystem-issue-triage-one` with
  `EachItemsKey=PendingIssues` and `EachEmpty=Continue`. After that child batch
  finishes, the same tick searches for one ready, unimplemented issue and fans
  out `ecosystem-issue-implement-one` (`EachEmpty=Continue`, `EachMax=1`) so
  repository writes stay serialized. It then runs the same pattern for
  revision issues (`agent/changes-requested`), review-ready issues
  (`agent/pr-open`), approved issues (`agent/approved`), and the closed-issue
  release stages (`agent/merged` → `agent/tagged` → `agent/release-published`
  → `agent/released`).
- `ecosystem-issue-triage-one.json` — per-issue child. Fetches the issue JSON,
  extracts fields/labels, runs the `coordinator` agent, validates the outcome
  label, posts the triage comment and applies `agent/triaged` + the outcome
  label. No agent receives a GitHub credential; the `Http` handler uses the
  configured `github` target token file.
- `ecosystem-issue-implement-one.json` — per-issue implementation child. Runs
  only after a maintainer applies `agent/ready`. It checks out
  `agent/issue-<n>` from `origin/main`, fetches the issue and comments, runs the
  `software-1` implementer agent, enforces the `STATUS: READY-FOR-PR` gate and
  the `src/`, `tests/`, `docs/` path allowlist, commits and pushes the branch
  with the GitHub App identity (`githubapp` Http target and Git App auth), opens
  the pull request, and posts the PR link + `agent/pr-open` label. On a
  revision it checks out the existing remote branch (`StartPoint=auto`), reads
  the review feedback from comments, updates the same PR and removes
  `agent/changes-requested`.
- `ecosystem-pr-review-one.json` — per-issue review child. Locates the PR from
  the implementation comment, skips until the `build` check is complete, enforces
  the path allowlist, checks out the PR head, runs the `architect` reviewer, posts
  the formal review and applies `agent/approved` or `agent/changes-requested`.
- `ecosystem-pr-merge-one.json` — per-issue merge child. Rechecks
  `agent/ready`, PR author/state and the green `build` check, re-enforces the
  path allowlist, squash-merges, deletes the branch and applies `agent/merged`.
- `ecosystem-release-tag-one.json` — cuts the next patch tag on `main`, applies
  `agent/tagged` and comments the tag + main SHA.
- `ecosystem-release-publish-one.json` — waits for the tag's `images.yml` run,
  publishes the GitHub release, applies `agent/release-published` and comments
  the release link.
- `ecosystem-release-verify-one.json` — waits for `bundle`/`packages` runs,
  verifies release assets (checksum files, bundle/update archives, at least 12
  `.deb` files) and fefilings.com apt delivery, then applies `agent/released`.
- `ecosystem-issue-triage.json` — the original controller-triggered routine
  retained for the host poller until the routine-owned path is verified.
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
