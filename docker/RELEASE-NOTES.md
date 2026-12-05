What is in this build, and what to check after importing it.

**Next** — native builds for three operating systems, and an update path that a Windows host can run.

* **`native-build` skill** — a C++ library (or Rust, with a C ABI) built for Linux x64/arm64, Windows x64 and
  three Android ABIs from pinned container images, wrapped for Java through JNI and delivered as a jar plus
  natives. Every build verifies itself before it is handed over: architecture, the glibc floor it requires, the
  libraries it depends on, and that every `Java_…` symbol `javac -h` promised is actually exported — and it
  deletes the artifact when a check fails, so a failed build cannot be shipped by accident. The Linux build is
  loaded in a JVM and called as the last step. Grant the skill to the agents that build; the kit is under
  `skills/native-build/scripts/` (`build.sh`, `build.ps1`, `build/matrix.json`).
* **`scripts/update.ps1`** — the Windows twin of `update.sh`, with the same three verbs: `-Check`, `-Import`,
  `-Rollback`. Same semantics, not merely similar: it compares the *container's* image ID rather than the tag,
  always recreates the gate because nginx resolves its upstream once, judges health from the status line so a
  crash-looping container is not "fine", and never touches `state/`, `secrets/`, `kb/`, `config/`, `repos/`,
  `tls/` or `.env`. Release archives now carry both scripts at their root.

## Installing on a bare machine

**2026.11.13.1** — the console can reach its board, and you can set the board's token from the page.

* The console's Board page has a **Board token** row: it shows the fingerprint and mode of the token the
  console is using, takes a pasted replacement, and saves it write-only to
  `~/.secrets/harness/<TokenSecret>.token` (`0600`). It never shows, logs or returns the value — the
  fingerprint is how you tell two tokens apart.
* A fresh stack no longer needs that paste. The console container now mounts `./secrets`, so it can read
  the token at all; the seeded board row takes its endpoint from `Harness__BoardHost`/`Harness__BoardPort`
  (shipped as `esprojects:59796`, because `127.0.0.1` inside the console container is the console); and
  the seed writes `state/projects/token` **and** the console's copy, so both sides start out agreeing.
* Upgrading an existing install picks all three up: `update.sh` recreates the seed and the console from
  the new images, and the seed only writes the token files when they are missing.
* An install that predates this release keeps its old `state/console_services.json`, where the seeded board
  row still says `127.0.0.1`. The console repairs exactly that row — the one it seeded itself, and only
  when the deployment declares a different `Harness__BoardHost` — and leaves every other row, and the rest
  of `state/`, alone. On the first start after the update, `/board` lists the board with no edits.

## Installing on a bare machine

```
unzip ecoscratch-<date>-prod.zip
cd ecoscratch
sudo bash scripts/bootstrap-host.sh --address <this-host-ip> --gate-user <you> --gate-password '<a password>'
```

`--gate-user` / `--gate-password` set the console login to what **you** choose, and `--gate-password`
may be left out with `GATE_PASSWORD` in the environment instead — that keeps the password out of the
shell history and out of `ps`. Omit both and one is generated and printed once, which is easy to lose.
The default user is `admin`.

The Windows twin takes the same two: `bootstrap-windows.ps1 -Address <ip> -User <you> -ConsolePassword '<pw>'`.

Either way the login is written to `tls/htpasswd` as a hash (never as plain text), and the certificate is
generated for the address you gave: browse to `https://<address>/` and accept it as self-signed.

## Updating a machine that is already running

```
tar xzf ecoscratch-update-<version>.tar.gz
./ecoscratch-update-<version>/update.sh --check  --install <install-dir>   # touches nothing
./ecoscratch-update-<version>/update.sh --import --install <install-dir>
```

⚠️ **Run it as your own user, not with `sudo`.** `docker compose` is a CLI *plugin*, and where it was
installed per user (the usual case) root does not have it — under sudo the import dies inside docker with
`unknown shorthand flag: 'd' in -d`, which does not mention compose at all. The script now finds the
working form itself and, if there is none, says so in those words.

`--import` loads **only** the images whose ID differs from what is installed, replaces **only**
`docker-compose.yml`, `nginx/` and `scripts/`, and recreates **only** the services that changed. Each
file it replaces is kept beside itself as `.bak-<timestamp>`, and if a service does not come up healthy
it puts the previous images and config back on its own.

Never touched, in any mode: `state/`, `secrets/`, `kb/`, `config/`, `repos/`, `tls/`, `.env` — the
tokens, API keys, corpus, agent and routine records, and the certificate are yours, not the release's.

If you want it back the way it was: `./update.sh --rollback --install <install-dir>`.

## In this release (2026.11.12.1)

- **A Credentials page.** Per skill, on the console: tokens, passwords and endpoint settings, grouped by
  the part of the key before its last underscore — so two GitHub accounts in one skill are two groups
  (`GITHUB_WORK_TOKEN`, `GITHUB_PERSONAL_TOKEN`). **Values are write-only**: the engine returns key names
  and whether each is set, never a value, and the page shows a truncated SHA-256 of what it wrote instead.
  Set, rotate and remove — there is no reveal, in the page, the API or the logs.
- **Box-wide credentials** (`Credentials → Box-wide (all skills)`): a credential every skill needs, written
  once. The engine loads it into the environment of every skill script before the skill's own file, so a
  skill can override one value. An agent's *shell* still gets none of it — `run_command` builds its child
  environment from an allow-list.
- **Key and certificate files.** Upload a `.pem` (or any key/certificate) and the page stores it `0600`
  in a `0700` directory, then points an ordinary key at its **path** — a script receives the path, never the
  material. The page knows it is a certificate (subject and expiry, read from the file at upload) without
  ever reading it back.
- **Short-lived SSH certificates from the engine's own CA.** Create the CA on the Credentials page (nothing
  exists until you do), then sign a stored **public** key with a principal list and a TTL (default 30 min,
  capped at 8 h). A host trusts the CA once via `TrustedUserCAKeys` and every certificate after that expires
  by itself. The CA key never leaves `secrets/ca/`, `0600`.
- **`remote-shell` skill** (`skills/remote-shell`): `ssh_exec.py --host H --user U -- COMMAND`. It resolves
  the login key itself — an environment variable name, a path, or inline material (written to a `0600` temp
  file and deleted after the run) — so a key never passes through the agent or the transcript. `--cert`
  presents a certificate; `--ssh-opt K=V` passes any `ssh -o` through; `--program scp|rsync|ssh` swaps the
  binary. Two candidate keys is an error naming both rather than a guess, and `--dry-run` prints the command
  line with the key **by path**.
- **The Overview shows the whole mesh.** It lists every service the console knows about — engines, routine
  managers, LLM proxies, project boards, knowledge bases — probing each in parallel and marking the active
  instance, plus a Secrets block per engine. Previously it probed three services at this process's own
  `127.0.0.1` addresses, which on a mesh reported on the wrong machines.
- **The navigation column no longer moves between tabs** (a scrolling page used to shift the layout by the
  scrollbar's width), and it can be hidden from under the brand for the full page width, remembered per box.
- **Credential forms line up**: labels in their own right-aligned column, so every input starts on the same
  edge; below 820 px they stack.

### One config file changes, and why

`--check` will report **`docker-compose.yml` — WOULD BE REPLACED**. It is replaced only because its
*build* paths were wrong (`context:` pointed one directory above the repository, and `FECORE_PATH` one
level inside it, so `docker compose build` could not work from any checkout). Nothing an installation
runs changes: compose resolves services from `image:`, not from those two lines, and your `.env`,
volumes and ports are read exactly as before. The previous file is kept beside it as
`docker-compose.yml.bak-<timestamp>`. `nginx/` and `scripts/` are identical to the last release and are
left alone.

### From 2026.11.8.4, if you skipped it


- **Azure Government model support.** `auth` (`bearer`/`api-key`/`none`/`entra`), extra headers, query
  parameters (`api-version`), and `reasoning_effort` — a dropdown on the LLM Proxy page. A URL on an
  Azure host now defaults to the `api-key` header, because Azure ignores a Bearer one.
- **`reasoning_effort: none` matters**: on gpt-5.6 and later, a request carrying function tools is
  refused without it, and this harness sends tools on every step.
- **The board CLI has the verbs a small model needs**: `board <slug>` (whole board in one call),
  `edit`, `break`, `apply`, plus `boards`/`new` so an empty board service is not a dead end.
- **The console login is yours to choose** at install time (`--gate-user` / `--gate-password`, or
  `GATE_PASSWORD`; `-User` / `-ConsolePassword` on Windows) instead of a generated password printed
  once and lost.
- **A failed session can be retried as it stands** — the Retry button on the session page re-launches
  the same history without appending an empty turn to it, and the session header shows the prompt and
  cached token counts, updating as the run goes.
- **The LLM Proxy form no longer hides itself.** *Add connection* used to grey the button while the
  form sat open below the fold, so a working click looked like a dead control; the form now scrolls
  itself into view and the button is replaced by a line saying the form is open.
- **Cards show their number.** Agents refer to cards by id (`split into #14, #15, #16`); the board used
  to show only the title, so every note that named one was a lookup. The number sits in the card header
  and in the card dialog's heading.
- **`board.py archive` / `restore` now send `If-Match`** like every other mutation. They were the two
  verbs that refused with `400 must state If-Match` no matter what an agent tried — found by the CTO
  during a burn, which spent a dozen steps working around a tool defect it could not see.
- **The KB has read verbs and an append that cannot lose the page**: `kb.py list|get|search|map`,
  `kb_write.py --append/--history/--revert/--recent`. Writing is on by default, and a fresh corpus
  starts with its own git history.

## Leaving a run unattended

A run ends in one of four named ways, and only one of them is a failure:

| State | What happened | What to do |
|---|---|---|
| `Completed` | the agent finished | nothing |
| `Capped` | it hit its own time limit — the session says which, and after how many steps | raise the agent's limit, or split the card |
| `Interrupted` | the engine or the host restarted mid-run | re-launch the card; nothing is corrupted |
| `Failed` | the model could not be reached, or the proxy gave up after its retries | check the proxy log; `timeout_seconds` on a slow connection |

The limits live in **two** places, and the agent's own numbers win:

- `state/agents.json` — `runDeadlineSeconds` (time spent working) and `runWallCapSeconds` (absolute
  wall clock, waiting included). A worker ships with 7200 / 14400: two hours of work, four hours total.
- `state/esengine.cfg` — `RUNDEADLINESECONDS`, `RUNWALLCAPSECONDS`, `SKILLSCRIPTTIMEOUTSECONDS`, used
  by any agent that does not set its own. This build raises the defaults to 3600 / 43200 / 900 so a
  Gradle build or a long clone is not cut off at a minute.

⚠️ The seed only fills files that are MISSING. Raising those numbers in a release does not change an
installation that already has the file — edit `state/esengine.cfg` and `state/agents.json` on the box,
then `docker compose up -d --force-recreate esengine`.

## Verify after importing

1. `docker compose ps` — every service `healthy`.
2. Console login, then **LLM Proxy → Test** on your model: a connection that refuses says which
   parameter it disliked (`401 InvalidApiKey`, `404 DeploymentNotFound`, `400 UnsupportedParameter`).
3. `board.py board main` from the engine — one call, the whole board.
4. **Overview** — every service row shows `up`, and the Secrets block names this engine.
5. **Credentials** — the skill list appears, and a key you set shows `set` with a fingerprint.
6. **`remote-shell`** — it appears in `Skills`; attach it to an agent that should reach another host, put a
   key path in `Credentials → Box-wide (all skills)` (or the skill's own file), then from that agent:
   `ssh_exec.py --host <host> --user <user> -- hostname`.

⚠️ Your existing `state/`, `secrets/`, `kb/`, `config/`, `repos/`, `tls/` and `.env` are **not** part of this
archive and are never read by it. The skills library is *merged* by id — this release adds `remote-shell`
beside whatever you have and touches nothing else.
4. `kb.py list` then `kb_write.py operations/hello.md --content "…"` — a write returns `200` with a
   `sha` and a `commit`.
