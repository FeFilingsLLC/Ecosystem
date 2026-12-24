# Workflow overview

The Ecosystem workflow triages issues, implements approved changes on a branch,
opens a pull request, reviews it independently, and merges approved work. Intake,
triage, implementation, review, merge and revisions are routine-owned; release
tagging, GitHub release publication, asset checks and apt-mirror verification
are routine-owned as well. EC2 convergence/deployment stays EC2-specific. See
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
5. **Review, merge and revisions.** Routine-owned, gated by the required `build`
   check, an independent review and path policy: approved PRs are merged and
   labelled `agent/merged`; changes-requested issues loop back through the
   implementer on the same branch.
6. **Release and deploy.** Routine-owned: the next patch tag is created
   (`agent/tagged`), the GitHub release is published once images succeed
   (`agent/release-published`), and assets plus apt-mirror delivery are verified
   (`agent/released`). The EC2-specific reconciler deploys the release and
   applies `agent/deployed`.
