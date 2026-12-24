# Workflow overview

The Ecosystem workflow triages issues, implements approved changes on a branch,
and opens a pull request for review. Intake, triage and implementation are
routine-owned; review, merge and release stay host-side. See
[automation.md](automation.md) for detail.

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
5. **Review and merge.** Host-side, gated by the required `build` check, an
   independent review and path policy, ending in `agent/merged`, `agent/released`
   and `agent/deployed`.
