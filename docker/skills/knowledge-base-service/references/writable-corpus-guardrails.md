# Guardrails for a writable corpus

Adding create/edit/move/delete to a service that until now only read from disk. Pair
with `remote-host-ops → references/service-exposure-nginx-auth.md`, which covers the
network front door; this file covers the write path itself.

## Layer four independent guards

So that no single mistake produces a write:

1. **Operator kill switch.** An env flag read at startup; unset/`0` ⇒ every mutating
   endpoint returns `503`. This is the "freeze everything, now" lever — one restart,
   no code rollback. Default it OFF.
2. **Edge marker.** The reverse proxy *sets* a header (`X-Edge: public`) on requests
   arriving at the public front door — **set**, never passed through, so a client can
   neither forge nor strip it. The app refuses any write carrying it, so a future proxy
   misconfiguration still cannot produce an off-LAN write.
3. **CSRF header pair.** Require BOTH `Content-Type: application/json` AND a custom
   header (`X-Write: 1`). A cross-site HTML form can produce neither, and asking for a
   custom header forces a CORS preflight the origin never grants. This matters
   specifically because HTTP Basic credentials are re-attached by the browser
   automatically and there are no cookies for `SameSite` to protect. Never emit
   `Access-Control-Allow-Origin`.
4. **Deny-by-default path guard.** Allow markdown under the content directories (plus
   any explicitly named root file). Refuse: code/service-unit dirs, derived and dot
   dirs, non-markdown, absolute paths, any `..` segment, and any component starting
   with `.`. Re-walk the resolved chain rejecting symlinks, then re-check containment
   against `realpath(root) + os.sep`.

## Conflict model

- The index already stores a per-document content hash — reuse it as the
  optimistic-concurrency token instead of inventing an etag scheme.
- Update requires `base_sha`. Mismatch ⇒ `409` with the current content attached.
  **Missing** `base_sha` on an existing document ⇒ also `409`; a blind overwrite is the
  exact failure this exists to prevent.
- Serialize **write → commit → reindex** under a file lock (`flock`), non-blocking with
  a bounded retry so a second writer gets a clean "busy" rather than interleaving a
  read-modify-write.
- Reindex **incrementally** (the one changed document), never a full rebuild.
- A directory-create endpoint is only meaningful with a file in it — git does not
  track empty directories, so say so rather than implying it persisted.

## Endpoint shapes

| Method | Path | Body |
|---|---|---|
| `POST` | `/api/file` | `{path, content, base_sha?, message?}` — create or replace |
| `DELETE` | `/api/file` | `{path, base_sha?}` |
| `POST` | `/api/move` | `{from, to}` |
| `GET` | `/api/stat?path=` | `{exists, sha, bytes, mtime, writable, path_eligible}` |

`/api/stat` is what makes conflict detection usable by a UI without a second round
trip.

## The systemd trap

A hardened unit usually carries `ProtectHome=read-only` and/or `ProtectSystem=strict`.
Those **silently deny writes**, and the resulting permission error points at the file
rather than at the policy, so it reads as a code bug. Every directory the service
writes must be granted explicitly:

```ini
ProtectSystem=strict
ProtectHome=read-only
ReadWritePaths=/srv/kb          # corpus + .git + the index
```

Grant the **corpus**, not just the index directory: the moment the service writes
documents or makes git commits, a `ReadWritePaths` scoped to `<root>/.index` is too
narrow. Confirm with
`systemctl show <unit> -p ReadWritePaths -p ProtectHome -p ProtectSystem`.

## Verification matrix

Assert on response **bodies**, not just status codes — a handler that emits its status
line and then fails while writing the body passes every code-only check.

Refusals, each as its own case:
- no credentials → `401`; missing custom header → `403`; form content-type → `403`;
  edge marker present → `403`; kill switch off → `503`
- malformed JSON → `400`; oversize body → `413`; NUL byte in content → `422`
- path guard: a code file, a unit file, the index, `../…`, an absolute path, a path
  containing a dot segment, a non-`.md` file, a dot-file, an empty path

Accepts:
- create → file on disk, git commit present, incrementally reindexed, and findable by
  **keyword** search (not hybrid — a spurious semantic hit will mask a stale index)
- update with correct `base_sha` → sha changes; stale `base_sha` → `409` + current
  content; missing `base_sha` on an existing doc → `409`
- move → old path gone and searchable under the new path only; move onto an existing
  path → `409`
- delete → gone from disk and from keyword search; delete of a missing doc → `404`

Concurrency: fire N simultaneous creates of the same new path and assert **exactly
one** `200` and N−1 `409`. That is the entire point of the lock plus `base_sha`.

Keep the suite in the repo and re-run it as a regression gate after any change to the
guard logic. Run it against a temporarily-armed instance, and restore the disarmed
state afterwards (a `trap` that flips the switch back on exit is the reliable way).

## Undo the test run

A suite that exercises real writes leaves real git commits behind. Record the base
before arming, and reset to it afterwards:

```bash
BASE=$(git rev-parse HEAD)     # before the run
# ... arm, run, disarm ...
git reset "$BASE"              # after: drops the test commits, keeps the tree
```

Use a **mixed** reset (the default), never `--hard` — the test commits sit on top of
your own uncommitted work, and `--hard` would take that work with them. This is only
safe because a write API should stage *only the paths it touched*: unrelated
uncommitted changes in the working tree survive untouched. Confirm with
`git status --short`, then run a full rebuild so nothing the tests created lingers in
search (an incremental reindex of the deleted path is easy to forget).

## Verifying the write path through its own UI

Drive the real UI, not just the API: the controls, the conflict flow and the refusal
state are all invisible to an API test, and they are where the bugs live.

- **Interleaving is the only honest conflict test.** Open a document in the editor and
  leave it unsaved, change the same file server-side, then save from the UI. Expect
  the conflict banner, **both** hashes named, and the user's edit still sitting in the
  textarea. A single-threaded suite cannot produce this state at all.
- **Stub the native dialogs** before clicking a destructive control in an automated
  browser: `window.confirm = () => true`, `window.prompt = (m, d) => 'new/path.md'`.
  Otherwise the browser blocks or auto-dismisses them and the click reads as a no-op.
- **Fire the events the app actually listens for.** Assigning `.value` is not enough —
  dispatch `new Event('input')` or the dirty-state and autosave logic never sees it.
- **Credentials embedded in the URL are unreliable for the page's own `fetch`/XHR.**
  The document authenticates but the first load's API calls can fail before the
  credential cache is warm, so the UI renders "unavailable" while the same requests
  succeed on reload. Let the browser answer the auth challenge, or simply reload — do
  not diagnose the service from a first-load failure under URL credentials.
- **Prove the degradation, not just the feature.** Trip the kill switch and reload:
  controls must disappear and the badge must carry the reason. Hidden controls over a
  field that still reports "writable" is exactly the bug this catches.

## Editor UI rules

- **Controls are gated on `capabilities`; refusals are explained.** No write permission
  ⇒ no edit/create/rename/delete controls, and a badge that says why.
- **A conflict is never resolved silently.** Show both versions; let the user choose.
  "Overwrite" adopts the current `sha` and resubmits; "load theirs" replaces the
  editor buffer and clears the dirty flag. Both paths must leave the user unsurprised.
- **Report the resulting commit in the success toast.** It is what makes a write read
  as *recorded and reversible* rather than merely accepted.
- **Guard unsaved work**: a `beforeunload` handler plus a confirm on navigation, and
  `Ctrl/Cmd-S` / `Esc` for save / cancel.
- **A control that shares a class with a delegated handler needs that handler's data
  attribute or it gets swallowed.** A `+ New` button carrying the tab class but no
  `data-tab` was captured by the tab listener and blanked the panel; scope the wiring
  to `[data-tab]`. The same bug applies to any `querySelectorAll('.<class>')` wiring.
- **Cancelling a create must restore what was on screen** — the previous document and
  its title — not leave the create flow's placeholder header behind.

## History, revert and out-of-band edits

Reads — all of these work on a read-only surface too:

| Method | Path | Returns |
|---|---|---|
| `GET` | `/api/history?path=` | revisions of one document, newest first |
| `GET` | `/api/revision?path=&commit=` | that document's content at a revision |
| `GET` | `/api/recent?limit=` | recent commits, each with the files it touched |
| `POST` | `/api/revert` | `{path, commit}` — a *write*, gated like every other |

Git plumbing that works:

- Per-file history: `git log -n<N> --follow --format=<fields>` with fields separated by
  `%x1f` and split on the unit separator in the caller. `--follow` stops a rename from
  ending the trail.
- One revision's content: `git show <commit>:<path>`; try `:<path>` then `:./<path>` — a
  path that resolves from the shell may not resolve as a tree path from the repo root.
- Multi-commit listing with files: `git log -n<N> --name-status --format=%x00<fields>`.
  **A literal NUL cannot go in argv**, so use git's `%x00` escape as the commit
  separator and split the output on `\x00`.
- Validate the caller's commit id against `^[0-9a-fA-F]{4,40}$` before handing it to git;
  refuse bad input with `422` rather than letting it reach the plumbing.

Rules:

- **Revert must write through the SAME lock → commit → reindex path as a normal save.** A
  separate code path is a second place for the guards to be wrong.
- **A revert is a forward commit**, subject `revert <path> to <short>` — the replaced
  version stays in history, so the revert is itself undoable.
- **Hide the edit control while a revision is displayed.** Saving historical text over
  the current file is a silent rollback; gate on "not viewing history" as well as on
  write permission.
- Drive the revert button off `capabilities` exactly like the other write controls:
  history is readable everywhere, reverting is not.

### The reindex timer (for edits the app cannot see)

```ini
# kb-reindex.service — Type=oneshot
ExecStart=/usr/bin/python3 <root>/tools/kb_index.py --root <root> --changed
ReadWritePaths=<root>/.index        # this job touches ONLY the derived index
```

```ini
# kb-reindex.timer
OnBootSec=5min
OnUnitActiveSec=15min
Persistent=true
```

`--changed` hashes every document and refreshes only those that differ from the index
(plus rows whose file has gone), so the common case costs ~0 s and the interval can be
short. Verify both directions: a no-op when current, and that it picks up a marker
appended straight over SSH — then drops it again when the edit is reverted.

A write reindexes inline and needs no timer; the timer exists *only* for out-of-band
edits. Do not "simplify" it away as redundant.
