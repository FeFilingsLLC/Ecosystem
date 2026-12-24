# Automated improvement workflow

**Status: routine-owned issue intake, triage, implementation, review, merge and
release verification; EC2-specific deployment.** The live work runs in the
EC2 Routine Manager (`esroutine`, state `/opt/ecosystem/state/routines.dat`);
routine definitions are not tracked in this repository. The EC2 release
reconciler (`ecosystem-release-deploy.timer`) owns stack convergence and applies
the final `agent/deployed` label.

## Flow

```
GitHub issue
  -> ecosystem-issue-intake (scheduled, every 2 minutes)
       -> ecosystem-issue-triage-one (coordinator agent)
       -> [maintainer applies agent/ready]
       -> ecosystem-issue-implement-one (software-1 agent, GitHub App push/PR)
       -> ecosystem-pr-review-one (architect agent, reviewer PAT review)
       -> [agent/changes-requested ? implementer revision on the same PR]
       -> ecosystem-pr-merge-one (squash merge, reviewer PAT)
       -> ecosystem-release-tag-one (next patch tag)
       -> ecosystem-release-publish-one (wait images, publish GitHub release)
       -> ecosystem-release-verify-one (bundle/packages, assets, apt delivery)
       -> EC2 release reconciler (deploy, .release/TAG, agent/deployed)
```

The scheduler processes at most one **active** run per routine per tick: a run
parked in `waiting` for a fan-out child still occupies the slot, so the next cron
tick cannot dispatch a second copy of the same stage. The intake also keeps the
shared clone on `main`; implementation and review check out a **per-run worktree**
under `/home/agent/repos/.worktrees/<RunId>/Ecosystem` via `Git Checkout
Worktree=Yes`, which outputs `{RepoPath}` for the agent prompt and the later
`Git ChangedPaths`/`Commit`/`Push` steps. `Git WorktreeRemove` deletes that
worktree after the stage. Labels are the durable queue and the claim:

| Stage | Label on the issue |
|---|---|
| Triaged | `agent/triaged` + `agent/confirmed` / `agent/needs-info` / `agent/declined` |
| Maintainer gate | `agent/ready` (applied by a human) |
| In progress | `agent/implementing` (applied before the implementer starts) |
| PR open | `agent/pr-open` |
| Review | `agent/approved` or `agent/changes-requested` |
| Merge | `agent/merged` |
| Release tag | `agent/tagged` |
| Release published | `agent/release-published` |
| Verified on landing/apt | `agent/released` |
| Deployed on EC2 | `agent/deployed` |

## Routine-owned stages

- **`ecosystem-issue-intake`** (scheduled): `Git SyncMain` on
  `/home/agent/repos/Ecosystem`, then dispatches triage, initial implementation,
  revision, review, merge and the three closed-issue release stages.
- **`ecosystem-issue-triage-one`**: fetches issue fields, runs the read-only
  `coordinator` agent, validates the outcome label, posts the triage comment and
  applies `agent/triaged` plus the outcome label. It never applies `agent/ready`.
- **`ecosystem-issue-implement-one`**: applies the `agent/implementing` claim
  first, checks out `agent/issue-<n>` in a per-run worktree from `origin/main`
  (or the existing remote branch on a revision via `StartPoint=auto`), runs
  `software-1` in `{RepoPath}`, requires
  `STATUS: READY-FOR-PR`, enforces the `src/`/`tests/`/`docs/` allowlist, commits
  and pushes with the GitHub App installation token, opens or adopts the PR
  through the `githubapp` Http target (an existing PR's `422` is accepted and
  looked up by head branch), comments the PR link, applies `agent/pr-open` and
  clears the claim and removes the worktree. A failed run leaves
  `agent/implementing` in place; a human clears it (or applies
  `agent/needs-human`) before a retry, so a systematic failure cannot loop every
  tick.
- **`ecosystem-pr-review-one`**: finds the PR from the issue comment, verifies
  the PR is open and authored by `ecosystemlander[bot]`, skips while the
  `build` check is incomplete, enforces the allowlist, checks out the PR head
  (`FetchRef=pull/<n>/head`) in a per-run worktree, runs the independent
  `architect` reviewer, posts the formal review, removes the worktree and applies
  `agent/approved` or `agent/changes-requested`.
- **`ecosystem-pr-merge-one`**: rechecks `agent/ready`, PR state/author and a
  green `build` check, re-enforces the allowlist, squash-merges with the
  reviewer PAT, deletes the branch, comments the merge link and applies
  `agent/merged`.
- **`ecosystem-release-tag-one`**: reads `main` and `/releases/latest`, computes
  the next patch with `Version NextPatch`, creates the tag, applies
  `agent/tagged` and comments the tag + main SHA.
- **`ecosystem-release-publish-one`**: waits for the tag's `images.yml` run,
  publishes the GitHub release, applies `agent/release-published` and comments
  the release link.
- **`ecosystem-release-verify-one`**: waits for `bundle.yml` and `packages.yml`,
  verifies `SHA256SUMS`, `SHA256SUMS.packages`, the versioned bundle zip/update
  archive and at least 12 `.deb` assets, then verifies the fefilings.com apt
  mirror advertises `ecosystem-esengine` at the release version, applies
  `agent/released`.

## Human role

The workflow is deliberately routine-owned after a maintainer authorizes work:

1. A collaborator or maintainer files the issue.
2. A **maintainer** reads triage and applies `agent/ready` — the one required
   human gate before implementation. Nothing applies it automatically.
3. Implementation, independent agent review, policy-gated merge, release tag,
   GitHub release publication and apt verification run without a human action.
4. The **EC2 release reconciler** deploys the published release and applies
   `agent/deployed` to matching released issues.
5. A human can intervene at any time by removing `agent/ready`, applying
   `agent/needs-human`, clearing `agent/implementing` after a failed attempt, or
   merging/blocking manually. Protected paths and failed gates stop the routine
   and leave a visible failed run.

## EC2 deployment and `agent/deployed`

`automation/ecosystem-workflow/` contains only the EC2-specific deploy
reconciler (`config.py`, `deploy.py`, `__main__.py`, its tests and systemd
units); host workflow controller modules have been removed. The reconciler:

- reads the newest stable GitHub release and `TAG`/`.release` state;
- pulls/up the stack, health-checks containers, rolls back on failure;
- after a successful deploy (or a no-op at the deployed version for backfill),
  searches closed issues carrying `agent/released` and not `agent/deployed`,
  matches the issue's `Automated release created tag v<deployed version>` comment,
  applies `agent/deployed` and comments the deploy.

## Credentials and boundary

- `github` Http target: reviewer PAT file under the engine secrets mount
  (`/home/agent/.secrets/github-reviewer.token`).
- `githubapp` Http target + Git Push: GitHub App metadata/private key
  (`/home/agent/.secrets/github-app.json`, `.pem`); tokens are minted per call
  and never written to run values or prompts.
- EC2 deploy reconciler token: `/opt/ecosystem-workflow/secrets/reviewer.token`.
- Agents never hold GitHub credentials; public issue/PR text is untrusted input.
- EC2 redeploy stays EC2-specific; the routine container has no Docker socket or
  host bridge.

## Tests

```bash
PYTHONPATH=automation/ecosystem-workflow python3 -m unittest discover \
  -s automation/ecosystem-workflow/tests -v
```

Routine handler tests live under `src/ES.Routine.UnitTests`.
