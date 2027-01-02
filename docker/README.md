# EcoScratch

A self-contained agent harness with **no company data in it**. You get a clean slate: an empty
knowledge base, a generic two-agent roster, no mailbox, no repositories and no references to
anything outside this folder.

It is the same service code as the estate delivery — the difference is entirely in the **seed**, which
is where every name lived.

## What runs

| Service | What it does |
|---|---|
| `esengine` | Runs agents: one thread per request, tool calls, a session record for each |
| `esroutine` | Runs routines: scheduled or HTTP-triggered sequences of steps |
| `esprojects` | The project board, including burn-down |
| `eskb` | The knowledge base: Markdown, indexed, searchable, citable |
| `llmproxy` | The only component that talks to a model endpoint |
| `seed` | One-shot: fills an empty `./state` on first start, then exits |

## The three doors

| Port | What | Authentication |
|---|---|---|
| 443 | Console | HTTP basic auth |
| 8443 | Project board | the board's own token (see below) |
| 8444 | Knowledge base | HTTP basic auth |

The board is on its own port on purpose: it authenticates with a bearer token in the same
`Authorization` header basic auth uses, so on a shared port the browser prompts for a password in the
middle of the page's own API calls.

**The board's token** is generated on first start and written to `state/projects/token` (`0600`). The
console needs its own copy — it lives at `secrets/harness/board-local.token` — and the seed writes both
before either service starts, so **the Board page in the console works with nothing to set up**. The
console's Board page shows the token it is using as a fingerprint, and takes a pasted replacement if you
ever want to rotate one: paste the same value into `state/projects/token` (then `docker compose restart
esprojects escentral`) and into the page.

Print it with `sudo cat state/projects/token`. Agents reach the board through the `project-board` skill,
which reads the same file inside the engine container — nothing to configure.

⚠️ Do not set `BOARD_TOKEN` for `esprojects`: the environment wins over the file, and the console's copy
would then be a different token.

## First run

```bash
bash scripts/bootstrap-host.sh --address <this-host-ip> --from-bundle
```

The console login is generated once and printed once (it lives only as a hash in `tls/htpasswd`).
To choose it instead — a readable password is easier to hand to someone than a random one:

```bash
GATE_PASSWORD='something-readable' bash scripts/bootstrap-host.sh --address <this-host-ip> \
    --from-bundle --gate-user roger
```

`--gate-password` puts the value in the process list; `GATE_PASSWORD` in the environment does not, and
both work. The Windows twin takes the same pair as `-User` and `-ConsolePassword`.



```bash
bash scripts/bootstrap-host.sh --address <ip-or-name> --from-bundle   # Linux
powershell -ExecutionPolicy Bypass -File .\scripts\bootstrap-windows.ps1   # Windows
```

Then **put a model endpoint in place**, because the seed ships a placeholder:

- edit `secrets/llm_connection_cache.cfg` (a template is in `seed/llm_connection_cache.example.cfg`),
  or
- use the console's **LLM Proxy** page, which writes that file for you.

Any OpenAI-compatible `/chat/completions` endpoint works — a hosted provider, a local vLLM, Ollama
with an OpenAI shim. The connection id must match the one in `state/agents.json`; the seed ships one
that matches `11111111-1111-4111-8111-111111111111`.

## What is in the box, and what is not

**In:** six skills, all generic — `grounded-citations`, `document-to-action-items`, `web-fetch`,
`knowledge-base-service`, `project-board`, `harness-selfcheck`. Two agents (`coordinator`, `worker`).
An empty corpus that explains how to use it.

**Out:** every mailbox and email skill, every deployment/host skill, every repository convention, the
company knowledge corpus, and the customised agent prompts. If you need one of those, add it — the
console has a Skills page.

## Where state lives

`./state` — agents, skills, sessions, the board database, the corpus. Created empty on first start,
never overwritten afterwards. Back it up by copying it. `docker compose down` does not touch it.

`./console` — the console's own directory: the list of harnesses you have connected
(`console_services.json`), the theme, the hidden-nav flag and the credential fingerprints. It is
deliberately NOT `state/` — the console is a client of the engine, not the engine, and the state
directory has one writer. Bind-mounted into the console container alone, so it survives a recreate
(and `docker compose down`); back it up beside `state/` and `kb/`. Point it elsewhere with
`CONSOLE_PATH` in `.env`.

## Making a bundle

```bash
bash scripts/package-bundle.sh /tmp/out prod
```

Writes `ecoscratch-<date>-prod.zip`: the six images, the compose, the seed, both bootstrap scripts
and this README. On the target machine, `bootstrap-host.sh --from-bundle` (or the PowerShell twin)
loads the images and brings the stack up without needing a registry or a build toolchain.

## Updating an installation that already runs

A fresh bundle is for a machine with nothing on it. A machine that is already running EcoScratch gets
an **update archive** instead, and keeps everything that is its own:

```bash
bash scripts/package-release.sh /tmp/out 2026.11.6      # -> ecoscratch-update-2026.11.6.tar.gz
```

On the target host:

```bash
tar xzf ecoscratch-update-2026.11.6.tar.gz
./ecoscratch-update-2026.11.6/update.sh --check  --install /path/to/install   # what would change
./ecoscratch-update-2026.11.6/update.sh --import --install /path/to/install   # do it
./ecoscratch-update-2026.11.6/update.sh --rollback --install /path/to/install # undo it
```

Windows runs the same update through `update.ps1`, the twin of `update.sh` — same three verbs and the same
order of work. Extract the archive first, then in PowerShell, as the user who runs Docker Desktop (**not**
elevated — `docker compose` is a per-user plugin and elevation is what makes it "disappear"):

```powershell
.\ecoscratch-update-2026.11.6\update.ps1 -Check    -Install C:\Ecosystem   # what would change
.\ecoscratch-update-2026.11.6\update.ps1 -Import   -Install C:\Ecosystem   # do it
.\ecoscratch-update-2026.11.6\update.ps1 -Rollback -Install C:\Ecosystem   # undo it
```

Both scripts ship in the same update archive, side by side at its root, and a fresh bundle carries them under
`scripts/`. `-Install` is optional in both cases: run the script from the installation directory (the one
holding `docker-compose.yml`) instead, and it uses the current directory. `-Force` exists for parity with
`--force`; it does not skip the archive checksum verification.

`--import` loads **only** the images whose ID differs from what is installed, replaces **only**
`docker-compose.yml`, `nginx/` and `scripts/`, and recreates **only** the services that changed. Each
file it replaces is kept beside itself as `.bak-<timestamp>`. Loaded images are retagged to the image
locator the installation's `.env` resolves (`REGISTRY`/`TAG`) as well as the release tag, so compose
actually recreates from them without editing `.env`. If a service does not come up healthy it puts the
previous images and config back on its own and says so.

**Never touched, in any mode:** `state/`, `secrets/`, `kb/`, `config/`, `repos/`, `tls/`, `console/`,
`.env`. Your tokens, API keys, corpus, agent and routine records, the console's connection list and the
certificate belong to the box.

`RELEASE-NOTES.md` inside the archive says what changed and what to verify afterwards.

## Note on the build

The images are built from a shared .NET framework whose strong-name key file carries an internal
name (`fefilings_assembly_key.snk`). That name exists **only inside the build stage** — it is not in
any runtime image, any seed file, or anything the stack serves. Renaming it would mean forking the
framework, so it is left alone and recorded here rather than hidden.
