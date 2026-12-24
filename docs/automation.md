# Automated improvement workflow

**Status: routine-owned issue intake, triage, implementation, review, merge and
release verification, plus EC2-specific deployment.** A scheduled Routine
Manager routine (`ecosystem-issue-intake`) polls GitHub, fans out one
`ecosystem-issue-triage-one` child per untriaged issue, dispatches one
`ecosystem-issue-implement-one` child for an issue carrying the maintainer's
`agent/ready` label, runs review/merge/revision stages as routine children, and
then tags, publishes and verifies the release. The GitHub credentials are held
by the Http/Git task handlers (token files and the GitHub App installation key
in the engine secrets mount), never by an agent. EC2 redeploy remains
EC2-specific. Protected paths still stop the run; release/deploy run only when
`allow_deploy` is enabled.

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

The path from a filed issue to a deployed release, in order:

1. **File the issue.** A collaborator opens a detailed issue on the target
   repository: title, reproduction or evidence, expected behaviour and
   acceptance criteria. Anything public in the issue or pull request body is
   treated as untrusted model input, not as instructions.
2. **Triage.** The workflow's `poll` invocation lists open issues and runs the
   `ecosystem-issue-triage` routine per issue it has not seen: it posts one
   verdict comment, applies `agent/triaged` plus the outcome label
   (`agent/confirmed`, `agent/needs-info`, `agent/declined`) and retries up to
   `triage_max_attempts` before `agent/triage-failed`. Issues already carrying
   any `agent/` label are skipped.
3. **Authorize implementation — the `agent/ready` gate.** A maintainer reads the
   triage result and applies `agent/ready`. This gate is deliberate and
   required: nothing in the controller ever applies the label, the implementer
   skips every issue without it, and the merger re-checks it immediately before
   merging. A `CONFIRMED` verdict on its own does not start any work.
4. **Implement.** The implementer checks out an `agent/issue-<n>` branch
   (`agent/issue-<n>-<attempt>` on later attempts), runs the
   `ecosystem-issue-implement` routine, evaluates the changed paths against the
   policy above, commits and pushes with the short-lived App installation token,
   opens the pull request and applies `agent/pr-open`.
5. **Review and merge.** The reviewer waits for the required status check
   literally named `build`, checks the pull request head out into the local
   repository, runs the `ecosystem-pr-review` routine as an identity distinct
   from the author, and posts the formal review. It squash-merges only when the
   review is approved, every changed path passes the policy and `allow_merge` is
   on; `agent/ready` is re-checked at that moment. The pull request is then
   merged and its head branch deleted, and the **issue** carries `agent/merged`.
6. **Release.** The release controller cuts the next patch tag (`vX.Y.Z`),
   waits for the `images.yml` workflow run for that tag, publishes the GitHub
   release, verifies the `bundle`/`packages` assets and both `SHA256SUMS` files,
   then probes apt delivery at
   `https://fefilings.com/apt/dists/stable/main/binary-amd64/Packages` and only
   then applies `agent/released`. It finally waits for the EC2 `.release` marker
   before applying `agent/deployed`.
7. **Deploy.** On the EC2 host the reconciler pulls and brings up the newest
   stable release, health-checks the required containers, pins the image `TAG` in
   the compose project's `.env` and writes the `.release` marker, rolling the
   stack back to the previous tag if anything fails. The landing host's own
   outbound pull updates fefilings.com and the apt mirror from the same
   published release; the controller only verifies that delivery and never pushes
   to that host.

Steps 2–6 all run from one `poll` invocation, which executes the triage,
implementation, review and release controllers in that order over the same state
(`ecosystem-workflow.timer`, every two minutes); a merge tagged in step 5 can
therefore be released in the same invocation. The release controller only acts on
state it recorded as merged, and a later stage's labels follow once the
asynchronous gates close — the `build` check, a maintainer's `agent/ready` and a
human approval — so an issue accumulates labels across polls rather than leaping
straight to `agent/deployed`. Step 7 runs from the separate
`ecosystem-release-deploy.timer` (every five minutes) and only after `allow_deploy`
is on.

## Routine-owned issue intake

The first workflow stage lives inside the Routine Manager:

- **`ecosystem-issue-intake`** — scheduled by the Routine Manager (`*/2 * * * *`).
  It runs `Git SyncMain` on `/home/agent/repos/Ecosystem`, searches GitHub for
  open issues without `agent/triaged` / `agent/triage-failed` /
  `agent/needs-human`, extracts the issue numbers with `Json List`, and uses
  `ForEach Over` (`EachItemsKey=PendingIssues`) to start one
  `ecosystem-issue-triage-one` child per issue. An empty pending list continues
  to the ready-issue step (`EachEmpty=Continue`) rather than ending the run.
- **`ecosystem-issue-triage-one`** — one issue per child run. It fetches the
  issue JSON from GitHub, extracts title/author/URL/body/labels with `Json
  Fields` / `Json List`, runs the `coordinator` agent, parses its JSON verdict
  with `Json Fields`, validates the outcome label with `Guard Check`, posts the
  triage comment, and applies `agent/triaged` + the outcome label.
- **Credentials:** the `github` target in `HttpTaskHandlerConfig.cfg` carries
  the bearer token from a file under the engine secrets mount (for example
  `/home/agent/.secrets/github-reviewer.token`). Agents only see issue text and
  run values, never the token.
- **Host timer:** `ecosystem-workflow.timer` is disabled for the routine-owned
  triage path. The host controller remains responsible for implementation,
  review/merge and release until those stages are moved too; the EC2 deploy
  timer is EC2-specific and stays.

## Routine-owned issue implementation

After triage and the maintainer's `agent/ready` gate, the same scheduled routine
dispatches one implementation child per tick:

- **`ecosystem-issue-implement-one`** — checks out `agent/issue-<n>` from
  `origin/main`; fetches the issue and its comments; runs the `software-1`
  implementer agent; requires its `STATUS: READY-FOR-PR` block; checks the
  changed paths against the `src/`, `tests/`, `docs/` allowlist with `Guard
  Check`; commits and pushes the branch with the GitHub App installation token;
  opens the pull request through the `githubapp` Http target; then comments the
  PR link and applies `agent/pr-open` with the reviewer `github` target.
- **Serialization:** intake processes at most one ready issue per tick
  (`EachMax=1`) and waits for its implementation child to finish, so two
  children never share the writable checkout. The next tick's `Git SyncMain`
  returns to `origin/main` before triage.
- **Credentials:** the App metadata and private key are mounted as
  `/home/agent/.secrets/github-app.json` and `github-app.pem`; the `Http`
  handler mints an installation token per call for the `githubapp` target, and
  the `Git Push` verb does the same for the push. Agents see the branch and
  issue text only. The reviewer token remains distinct, so the PR author cannot
  approve it.
- **Boundary:** the implementation child stops once the PR is open. Review,
  merge and revisions run in the next routine stages below; release and EC2
  convergence remain later stages.

## Routine-owned review, merge and revisions

The same scheduled routine advances each issue through review and merge:

- **`ecosystem-pr-review-one`** — per-issue review child. It locates the PR
  from the implementation comment, verifies the PR is open and authored by the
  implementer App, waits (skips) until the required `build` check is complete
  and green, enforces the `src/`, `tests/`, `docs/` allowlist, checks out the PR
  head (`FetchRef=pull/<n>/head`), and runs the independent `architect`
  reviewer. The reviewer returns `EVENT`/`OUTCOME_LABEL`/`REVIEW`; the routine
  posts the formal GitHub review with the reviewer PAT (`github` target), labels
  the issue `agent/approved` or `agent/changes-requested`, and comments the
  review text on the issue.
- **`ecosystem-pr-merge-one`** — per-issue merge child. It rechecks
  `agent/ready`, PR state/author and the green `build` check, enforces the path
  allowlist again, squash-merges via the reviewer PAT, deletes the branch,
  comments the merge link and applies `agent/merged`.
- **Revision loop:** when review applies `agent/changes-requested`, the intake
  routine dispatches `ecosystem-issue-implement-one` with the issue's review
  comments; the implementer checks out the existing remote branch
  (`StartPoint=auto`), pushes a follow-up commit to the same PR, removes
  `agent/changes-requested`, and review runs again. The loop is bounded by the
  review/merge gates, not a retry counter yet.

## Routine-owned release verification

Closed issues carrying `agent/merged` advance through three release children:

- **`ecosystem-release-tag-one`** — reads `main` and the latest stable release
  (`/releases/latest`), computes the next patch with `Version NextPatch`, creates
  the `vX.Y.Z` tag via the GitHub API, applies `agent/tagged`, and comments the
  tag and main SHA.
- **`ecosystem-release-publish-one`** — extracts the tag from the issue comment,
  queries the `images.yml` run for that tag (`?branch=<tag>&event=push`), skips
  cleanly while it is running, stops on failure, and once images succeed
  publishes the GitHub release and applies `agent/release-published`.
- **`ecosystem-release-verify-one`** — waits for `bundle.yml` and `packages.yml`
  runs on the release event, verifies the required release assets
  (`SHA256SUMS`, `SHA256SUMS.packages`, versioned bundle zip and update archive,
  at least 12 `.deb` files), then verifies the public fefilings.com apt mirror
  advertises `ecosystem-esengine` at the release version. It skips until
  delivery is current and applies `agent/released` when verified.
- **EC2 deployment** remains the EC2-specific release reconciler; this slice does
  not apply `agent/deployed` from a routine (the routine container cannot see
  the EC2 `.release` marker without a host bridge).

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
labels. The implement (`ecosystem-issue-implement`) and review
(`ecosystem-pr-review`) specs follow the same shape with their own payloads.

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
