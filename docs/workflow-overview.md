# Workflow overview

The Ecosystem workflow triages issues, implements approved changes on a branch,
opens a pull request, reviews it independently, and merges approved work. Intake,
triage, implementation, review, merge and revisions are routine-owned; release
and EC2 convergence stay host-side. See [automation.md](automation.md) for
detail.

1. **Scheduled intake.** `ecosystem-issue-intake` runs on cron every two minutes,
   syncing the checkout to `origin/main` before searching GitHub for work.
2. **Triage.** One child per untriaged issue posts a verdict comment and applies
   `agent/triaged` plus `agent/confirmed`, `agent/needs-info` or
   `agent/declined`.
3. **Maintainer gate.** Only a maintainer applies `agent/ready`; the merger
   re-checks that label immediately before merging.
4. **Implementation and pull request.** The routine dispatches at most one
   `ecosystem-issue-implement-one` child per tick: it checks out
   `agent/issue-<n>`, enforces the `src/`, `tests/`, `docs/` allowlist, pushes,
   opens the PR and applies `agent/pr-open`.
5. **Review, merge and revisions.** Routine-owned, gated by the required `build`
   check, an independent review and path policy: approved PRs are merged and
   labelled `agent/merged`; changes-requested issues loop back through the
   implementer on the same branch. Release and EC2 deployment remain host-side
   (`agent/released`, `agent/deployed`).
