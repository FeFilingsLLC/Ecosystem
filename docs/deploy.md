# Deploying Ecosystem

A deployment is one directory, one compose file and eight images. This page is the runbook; the design
rationale is in [tiered-deployment.md](tiered-deployment.md).

## What you need

- A Linux host with **Docker Engine** and **Compose v2** (`docker compose`, not `docker-compose`)
- 4 GB RAM minimum for the core stack, more if you enable the engine's toolchains
- An S3-compatible store if you want the vault (MinIO is enough); the rest of the stack does not need it
- A TLS certificate for the address people will type

## The installation directory

```
/opt/ecosystem/
├── docker-compose.yml     ← copied from docker/docker-compose.yml
├── .env                   ← copied from docker/.env.example, edited
├── nginx/ecoscratch.conf  ← copied from docker/nginx/ecoscratch.conf
├── state/                 ← /rt/appData for every service: agents, routines, SQLite, sessions
├── config/                ← /data/reg: the LinuxRegistry.cfg port map
├── secrets/               ← credentials. NEVER in git, never in .env
├── repos/                 ← engine checkouts, owned by 10001:10001
├── tools/                 ← engine-installed toolchains, owned by 10001:10001
├── console/               ← the console's own state: its connection list, theme, nav, credential notes
├── kb/                    ← the knowledge base corpus (a git working copy is recommended)
└── tls/                   ← the gate's certificate and htpasswd
```

`state/` and `kb/` are the deployment. Back them up as a pair: the KB's index and the engine's SQLite
reference each other, and restoring one without the other gives you a stack that starts and misleads.

`console/` is the console's alone and is **not** `state/`: the console is a client of the engine, not the
engine, and one state directory has one writer. It is where the list of harnesses you have connected lives
(`console_services.json`), which is why it is a host mount at all. Add it to the backup.

## 1. Get the files

```bash
mkdir -p /opt/ecosystem && cd /opt/ecosystem
base=https://raw.githubusercontent.com/FeFilingsLLC/Ecosystem/main
curl -fsSLO --create-dirs $base/docker/docker-compose.yml
curl -fsSL  $base/docker/.env.example -o .env
mkdir -p state config secrets repos tools kb console tls nginx
curl -fsSL $base/docker/nginx/ecoscratch.conf -o nginx/ecoscratch.conf
```

Edit `.env`. Pin `TAG` to a version — `latest` moves when a tag is cut, and a deployment you did not
watch should not change underneath you. `REPOS_PATH` and `TOOLS_PATH` can point the engine's writable
roots elsewhere; their defaults are `./repos` and `./tools`.

The engine runs as `10001:10001` and needs to write both roots; so does the console, for its own
directory. Create them with that ownership before the first start (the bundle's `bootstrap-host.sh`
does this automatically):

```bash
sudo chown 10001:10001 repos tools console
```

Do not let Docker create a missing bind-mount source for you: it creates the host directory as root,
and the seed container (also uid 10001) cannot repair that ownership.

## 2. Secrets

Nothing secret belongs in `.env`; that file is read by compose and printed by `compose config`.

| File | What it holds | Needed by |
|---|---|---|
| `secrets/objectstore.env` | `S3_ACCESS_KEY=`, `S3_SECRET_KEY=` | vault |
| `tls/` | certificate + key + `.htpasswd` for the gate | gateway |
| `config/` | `LinuxRegistry.cfg` — the port map the Linux services read | all services |

Create them with mode 600 and an owner of `10001:10001` (the uid the images run as). The LLM credentials
are **not** here: they are entered in the console's proxy page and live in `state/llm_connection_cache.cfg`,
which is why a deployment never needs a model key on disk before first start.

## 3. TLS before the gate starts

```bash
bash docker/scripts/gen-certs.sh <address-or-ip> <user>
```

The console has **no login of its own**. This certificate and this htpasswd are the entire
authentication, so the gate is not started by a plain `up` — it is a compose profile:

```bash
docker compose --profile tls up -d
```

For anything on the public internet, use a publicly trusted certificate (Let's Encrypt or a commercial
one). The script's self-signed certificate is honest and correct for a LAN, and browsers will warn for
exactly the right reason.

## 4. First start

```bash
docker compose pull
docker compose up -d
```

The one-shot `seed` service runs first and copies the shipped defaults into `state/` and `config/`
**only where a file does not already exist**. It exits 0 whether or not it did anything: "already
configured" is a success.

```bash
docker compose ps                       # every service should be running, seed exited 0
docker compose logs --no-log-prefix --tail 5 escentral | grep -i listening
```

⚠️ **The console is not on a host port.** It is `expose`d inside the compose network, so
`curl http://127.0.0.1:8099/` gets nothing even when the console is perfectly healthy — the only way in is
the gate. That is the point, and it is why the check above is a log line rather than a request:

```bash
curl -kfsS -o /dev/null -w '%{http_code}\n' https://localhost:${GATE_PORT:-443}/                            # 401
curl -kfsS -o /dev/null -w '%{http_code}\n' -u "<user>:<password>" https://localhost:${GATE_PORT:-443}/     # 200
```

To build from source instead of pulling (a development host):

```bash
docker compose build && docker compose up -d
```

## 5. What must not be published

| Port | What | Exposure |
|---|---|---|
| `443` (`GATE_PORT`) | the console, KB and vault behind the gate | the only port that should face anything untrusted |
| `8443`, `8444` | project board, knowledge base on their own ports | your call; they have their own auth |
| `59798` | routine HTTP trigger | narrow to the caller, never the internet |
| `9797`, `59797`, `59898`, `8720` | engine, routine manager, LLM proxy, vault | **never published** |

The three gRPC services have no authentication of their own, and the engine's tools are arbitrary code
execution as the service user (`uid 10001`). They are `expose`d inside the compose network only. Treat
publishing one as handing out a shell.

**On a cloud host the security group is part of this table.** Only `443` belongs open to the world; `22`
to the operator's address; `8443`/`8444` only if you want the board and KB reachable without the console;
and `59798` only from whatever calls it. A host whose every port is reachable makes `TRIGGER_BIND` and this
table decorative. And a self-signed certificate for an IP address will warn in every browser — that is
correct behaviour for a certificate no authority has endorsed, not a fault to chase.

## 6. Update

```bash
docker compose pull && docker compose up -d
```

Pinning `TAG` is how you choose what you get. A merge to `main` publishes `:main`; a `v*` tag publishes
the version and moves `:latest`.

Before `up`, the EC2 release reconciler runs a one-off root `esengine` container that changes only the
`TOOLS_PATH` directory itself to `10001:10001`. This repairs a missing or root-owned tools directory
without requiring the reconciler's `ubuntu` user to chown on the host. It is intentionally not
recursive, so an existing toolchain is left alone. The fresh-install bootstrap remains unchanged.

If that repair is refused (for example, by a rootless Docker daemon or root-squashing filesystem), the
reconciler still deploys but includes a `WARNING: ~/tools` in its JSON result and systemd log. Run this
from the compose directory, substituting the configured `TOOLS_PATH` for `./tools` when necessary:

```bash
sudo chown 10001:10001 ./tools
docker compose up -d --force-recreate esengine
```

The same command repairs an installation updated with plain `docker compose up`, which does not run the
EC2 reconciler's preparation step.

⚠️ **Upgrading a stack that has run before:** the console's connection list used to live inside the
container, so the first recreate loses it once. `docker compose up -d --force-recreate escentral` picks up
the new `./console` mount and the list persists from then on — re-add your connections on `/services` that
one time.

The reconciler runs the same one-off root `chown` for that directory before `up`, as it does for tools,
but a host updated with plain `docker compose up` has nothing to create `./console`, and Docker creates a
missing bind-mount source as `root:root` while the console runs as `10001:10001` — the write fails, the
console only logs it, and the list still does not persist. On such a host, run the ownership step
yourself from the compose directory, substituting `CONSOLE_PATH` for `./console` when set, then recreate
the console:

```bash
sudo chown 10001:10001 ./console
docker compose up -d --force-recreate escentral
```

## Installing from a bundle (no registry)

The release page for a tagged version carries two files: `ecosystem-<version>-prod.zip` (every image, plus
the compose file, scripts and seed) and `ecosystem-update-<version>.tar.gz` (for a host already running).

```bash
unzip ecosystem-0.1.0-prod.zip -d /opt && cd /opt/ecosystem
bash scripts/bootstrap-host.sh --address <ip-or-name> --from-bundle --tag 0.1.0
```

`--from-bundle` loads `images/*.tar.gz` instead of pulling. Drop it and the bootstrap pulls from GHCR,
which is the smaller download if the host has a route.

`SHA256SUMS` is published beside both artifacts; check it before running anything from the archive.

**On a Windows host** the update archive carries `update.ps1` beside `update.sh` — the same three verbs, the
same order of work. Extract it and run it in PowerShell as the user who runs Docker Desktop, not elevated:

```powershell
.\ecosystem-update-0.1.0\update.ps1 -Check    -Install C:\Ecosystem
.\ecosystem-update-0.1.0\update.ps1 -Import   -Install C:\Ecosystem
.\ecosystem-update-0.1.0\update.ps1 -Rollback -Install C:\Ecosystem
```

A fresh bundle carries the same scripts under `scripts/`. The full description of an update — what is
replaced, what is backed up, and what is never touched — is in [`docker/README.md`](../docker/README.md).

## 7. Roll back

```bash
# in .env:  TAG=0.1.0     (the version that worked)
docker compose pull && docker compose up -d
```

Images are immutable, so a rollback is a tag change and a recreate. **State does not roll back**: if the
new version ran long enough to write `state/`, restore the backup pair (`state/` + `kb/`) or accept the
new data.

## When it will not start

| Symptom | Usually |
|---|---|
| a service restarts in a loop, `docker compose logs <svc>` shows no listener | `config/LinuxRegistry.cfg` missing — the seed did not run; `docker compose up seed` |
| vault exits immediately, log names `objectstore.env` | `secrets/objectstore.env` absent, unreadable, or owned by the wrong uid |
| gate returns 502 | the console is not up yet; the gate does not wait for it |
| gate serves a certificate warning | you are typing a different address than the certificate's SAN |
| KB starts and refuses to serve | the corpus has no index; the image builds one on first start, give it a minute |
