# Automated improvement workflow

**Status: Phase 4 release + EC2 deploy reconciler.** This document describes
the intended mechanism and states plainly which parts exist today. Implemented
now: triage polling; implementation branches/PRs; independent PR review and
policy-gated auto-merge; release controller (next patch tag + GitHub release,
wait for workflows/assets, verify the apt mirror delivery, wait for the EC2
release file); and an idempotent EC2 deploy reconciler (compose pull/up health
check, env tag pinning, rollback on failure). Protected paths still stop at
`needs-human`; release/deploy run only when `allow_deploy` is enabled.

## Intended flow

```
GitHub issue on owner/repo
  -> host controller polls issue state
  -> controller triggers an on-demand Routine Manager routine
  -> engine agent triages / implements / reviews (no GitHub credentials)
  -> controller validates output, posts comment/labels, pushes branch, opens PR
  -> independent reviewer agent analyzes the PR; controller posts the review
  -> controller merges only when branch protection, checks and path policy pass
  -> controller cuts the next vX.Y.Z tag/release
  -> existing release workflow builds images/bundle/packages
  -> host deploy reconciler converges the stack to the newest stable release
```

The host controller is the only process that writes to GitHub or runs Docker.
Agents work from a local repository checkout and return structured text; they
hold no GitHub token, and their credentials mount never contains the controller
secrets. Public issue and PR text is untrusted input and is framed as data in
routine prompts.

## Collaborator flow

The path a reported problem takes to a running release. Step 3 is the only step
that needs a human; the rest is the controller.

1. A collaborator opens a detailed issue: title, reproduction or evidence,
   expected behavior and acceptance criteria. Triage self-skips any issue that
   already carries an `agent/` label, so a manually-labelled issue is left to the
   maintainers.
2. The triage controller lists the open issues, triggers the
   `ecosystem-issue-triage` routine, posts one comment with the verdict and
   assessment, applies `agent/triaged` plus the outcome label (`agent/confirmed`,
   `agent/needs-info` or `agent/declined`), and stops at `agent/triage-failed`
   after `triage_max_attempts` attempts.
3. A maintainer reviews that result and applies `agent/ready`. The gate is
   deliberate and required on both sides: the implement controller skips any
   issue without it, and the review controller re-checks it before merging. The
   controller never applies it itself.
4. The implement controller prepares an `agent/issue-<n>` branch (a retry, or a
   branch that already exists, becomes `agent/issue-<n>-<attempt>`), triggers
   the `ecosystem-issue-implement` routine, checks the changed paths against the
   `## Auto-merge path policy` rules below, commits and pushes with the App
   installation token, opens a pull request and applies `agent/pr-open`.
5. The review controller waits for the required check literally named `build`,
   checks out the pull request head, triggers the `ecosystem-pr-review` routine
   and posts the review from the separate reviewer identity. It squash-merges
   only when the review approves, every changed path is allowed by the policy
   below, `allow_merge` is on and `agent/ready` is still present; the merged
   pull request then carries `agent/merged`.
6. The release controller cuts the next patch tag, waits for the `images`
   workflow, publishes the GitHub release, verifies the `bundle`/`packages`
   assets including `SHA256SUMS.packages`, and probes
   `https://fefilings.com/apt/dists/stable/main/binary-amd64/Packages` to
   confirm the apt mirror serves the tag. It applies `agent/released` once that
   delivery check passes.
7. The deploy reconciler pulls up the newest stable release, health-checks the
   required containers, pins the `.env` TAG and writes the `.release` marker,
   rolling back on failure. It never writes to GitHub: the release controller
   reads the marker and is what applies `agent/deployed`. The landing host
   pulls the new packages itself; the apt probe in step 6 is the delivery check
   this document can make.

Steps 2, 4, 5 and 6 are the triage, implementation, review and release
controllers that one `poll` invocation runs in order, driven by
`ecosystem-workflow.timer` every two minutes; the reconciler is the separate
`ecosystem-release-deploy.timer` every five minutes. An invocation advances an
issue by at most one stage: each handler stops as soon as it has tagged an
issue, opened a pull request or merged one, so an issue collects its labels
over several polls rather than in a single pass.

## Trust boundary and credentials

The controller keeps its secrets outside the engine's mount, typically in a
`0700` directory with `0600` files:

| File | Purpose |
|---|---|
| `secrets/reviewer.token` | Classic PAT for the reviewer/merger identity: non-admin, repository write access, member of `CODEOWNERS` (required for code-owner approval). |
| `secrets/lander-app.pem` | Private key for the implementer GitHub App. |
| `secrets/lander-app.json` | `{"app_id": <number>, "slug": "<app-slug>", "installation_id": <number, optional>}`. |

The implementer is a GitHub App installed on the single target repository with
`contents: write`, `pull_requests: write`, `metadata: read`. Installation tokens
are short-lived and minted by the controller. The reviewer PAT and the App are
distinct identities, so the PR author cannot approve its own PR.

Some GitHub repositories cannot use fine-grained PATs for an outside
collaborator: a fine-grained PAT may only target repositories owned by its own
user account or an organization it belongs to. A classic `repo` PAT is the
portable reviewer credential in that case; scope it to the controller host and
track its expiry/rotation. A GitHub App can still be installed on a personal
account's repository by its owner.

Do not put either credential in an engine's box-wide or skill credentials, in
a repository, in the KB, or in a prompt/chat transcript. The controller never
prints secret values; `preflight` reports identity, permissions and repository
reach only.

## Configuration

Copy `automation/ecosystem-workflow/config.example.json` to
`/opt/ecosystem-workflow/config.json` and edit for the host. Unknown keys and
invalid values are rejected at startup.

| Key | Meaning |
|---|---|
| `repo` | `owner/name` of the target repository. |
| `repo_dir` | Local checkout agents read; prepared by the controller in later phases. |
| `state_dir` | Controller state directory (`state.json`, lock file). |
| `secrets_dir` | Host-only controller secrets directory. |
| `runs_dir` | Routine Manager run records directory (read for tape results). |
| `compose_dir` | Compose project directory reconciled by the EC2 deploy helper. |
| `release_file` | Marker file recording the deployed release version. |
| `trigger_url` | Routine Manager trigger URL; **must be loopback HTTP** (`127.0.0.1`/`localhost`). |
| `trigger_key_file` | Routine Manager trigger key file. |
| `reviewer_login` | Expected GitHub login for `reviewer.token`. |
| `implementer_slug` | Expected slug of the GitHub App. |
| `auto_merge_allowlist` | Globs for paths eligible for automatic merge. |
| `protected_paths` | Globs that always stop automatic merge, even if allowlisted. |
| `max_implementation_rounds` | Upper bound on implement/review loops. |
| `poll_interval_seconds` | Poll cadence for the timer-based poller. |
| `triage_routine_id` | Routine Manager id to trigger (default `ecosystem-issue-triage`). |
| `triage_max_attempts` | Maximum triage attempts per issue before `agent/triage-failed`. |
| `implement_routine_id` | Routine Manager id for implementation (default `ecosystem-issue-implement`). |
| `implement_max_attempts` | Maximum implementation attempts per issue. |
| `review_routine_id` | Routine Manager id for PR review (default `ecosystem-pr-review`). |
| `run_wait_seconds` | How long the poller waits for a triggered run to finish. |
| `release_wait_seconds` | How long release verification may remain pending before `needs-human`. |
| `poll_limit` | Maximum open issues fetched per poll (1–100). |
| `allow_merge`, `allow_deploy`, `dry_run` | Phase flags; all default **off/safe** (`false`, `false`, `true`). |

## Auto-merge path policy

`ecosystem_workflow/policy.py` is deny-by-default: a PR is eligible only when
every changed path is safe (relative POSIX path, no `..`), matches an allowlist
pattern, and matches no protected pattern. The default automatic scope is
`src/**`, `tests/**` and `docs/**`; `.github/**`, `docker/**`, `packaging/**`
and `automation/**` are always protected. Any violation marks the whole PR
`needs-human` and leaves it open. Branch protection remains enabled and
required checks/code-owner review must still pass; the controller never bypasses
them.

## Implemented modules

| Module | What it does now |
|---|---|
| `config.py` | Immutable config object, JSON loading, validation (repo shape, loopback trigger, pattern/flag types). |
| `policy.py` | Fail-closed path allowlist/protected evaluation. |
| `state.py` | `StateStore`: `flock`-guarded, atomic, mode-`0600` JSON document; rejects corrupt state and contention. |
| `github_auth.py` | Load reviewer PAT and App metadata; create RS256 App JWT with `openssl`; GitHub REST helper; mint installation token. Never logs token values. |
| `preflight.py` | Live checks: reviewer login/permissions/non-admin, App slug/permissions, installation scope, token reaches only the configured repo. |
| `labels.py` | Issue labels the workflow applies and their definitions. |
| `routine.py` | Trigger an on-demand routine on loopback, wait for its run file, read the run tape. |
| `triage.py` | Phase 1 poller: list open issues, trigger triage once per issue, parse `VERDICT`/`ASSESSMENT`, post one comment, apply `agent/triaged` + outcome label, retry up to the cap. |
| `implementation.py` | Phase 2 poller: for `agent/ready` issues, prepare branch, trigger implement routine, check changed paths, commit/push with the App token and open a PR (`agent/pr-open`). |
| `review.py` | Phase 3 poller: for agent PRs with a green required check, checkout the PR head, trigger the review routine, post the formal review, and merge only when approved, allowed by path policy and `allow_merge` is on. |
| `release.py` | Phase 4 controller: for merged changes, create the next patch tag, wait for the `images` workflow, publish the GitHub release, verify `bundle`/`packages` assets and apt delivery, then wait for the EC2 release marker. |
| `deploy.py` | EC2 reconciler: pull/up the newest stable release, health check, pin `.env` TAG and `.release`, roll back on failure. |
| `__main__.py` | `python3 -m ecosystem_workflow preflight [--config PATH] [--json]`, `poll [--config PATH] [--dry-run]`, and `deploy [--config PATH] [--tag TAG] [--dry-run]`. |

## Routines

Routine specs live in `automation/ecosystem-workflow/routines/`; each is an
`on-demand` routine compiled by the routine-authoring tool and enabled by the
owner. The triage spec (`ecosystem-issue-triage`) receives a flat payload
(`IssueNumber`, `IssueTitle`, `IssueAuthor`, `IssueUrl`, `IssueLabels`,
`IssueBody`), runs the read-only `coordinator` agent, and returns
`TriageResult` ending with `VERDICT:` and `ASSESSMENT:` blocks. The agent never
edits files and never calls GitHub; the controller posts the comment and applies
labels. The implement spec (`ecosystem-issue-implement`) and the review spec
(`ecosystem-pr-review`) return structured results the same way; their controller
handlers (`implementation.py`, `review.py`) are implemented.

Before enabling any routine, validate its spec with the routine-authoring CLI
(`routine.py check <spec>`) and make sure the controller safety checks and
flags exist for the phase. A saved spec is only a draft.

## Running the preflight and tests

```bash
# Unit tests (stdlib only; openssl optional for the App JWT test)
PYTHONPATH=automation/ecosystem-workflow python3 -m unittest discover \
  -s automation/ecosystem-workflow/tests -v

# Credential preflight on the host holding the secrets
PYTHONPATH=automation/ecosystem-workflow python3 -m ecosystem_workflow preflight \
  --config /opt/ecosystem-workflow/config.json
```

`preflight` exits 0 only when the reviewer token is the configured non-admin
write identity and the App installation token reaches only the configured
repository.

Run one poll manually on the controller host:

```bash
PYTHONPATH=/opt/ecosystem-workflow python3 -m ecosystem_workflow poll \
  --config /opt/ecosystem-workflow/config.json --dry-run
```

The systemd units in `automation/ecosystem-workflow/systemd/` run one poll
every two minutes as an idempotent oneshot; they are installed on the controller
host only after the routine is enabled and `dry_run` is turned off. The
`ecosystem-release-deploy.timer` runs the reconciler every five minutes; it is
enabled after `allow_deploy` is turned on and must run as a user in the docker
group.

## Security and operational rules

- Public issue/PR text is untrusted model input; only a maintainer-applied
  label authorizes implementation, and a separate agent reviews the PR.
- Agents hold no GitHub credentials; the controller host holds both identities
  and enforces merge/release policy in code.
- Auto-merge/deploy flags default off. A phase is enabled only after its tests
  and a real end-to-end run are recorded.
- The controller's trigger calls stay on loopback; do not expose the routine
  HTTP port to the internet.
- Release assets are verified (including both checksum files) and the deployed
  version is health-checked with rollback before success is recorded.

## Deliberately outside this document

Deployment-specific hosts, secret paths on a particular machine, labels,
rotation dates, release cadence and phase progress live in the operator's
knowledge base/runbook, not here. This page describes the reusable mechanism
and its contract.
