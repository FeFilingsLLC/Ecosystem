# Ecosystem

A self-contained agent harness: **agents that run on your machines, with your tools, against your own
model endpoints.**

Ecosystem is the service stack behind a family of agent deployments. One install gives you:

| Service | What it does |
|---|---|
| **Engine** | Runs agents — one thread per request, tool calls, a session record for each |
| **Routine manager** | Runs routines: scheduled or HTTP-triggered sequences of steps |
| **LLM proxy** | The only component that talks to a model endpoint; every connection and key lives here |
| **Knowledge base** | Markdown, indexed, searchable, citable — the corpus an agent reasons over |
| **Project board** | Work items, states and burn-down, with its own token |
| **Vault** | Document records: an S3-compatible bucket, a catalog, a hash per file, and a verify that proves the bytes are still the bytes |
| **Console** | The web UI over all of the above |

An **agent** is a prompt plus a set of tool grants and skills; a **routine** is an ordered list of steps
(agent runs, guards, HTTP calls, notifications) that the manager executes and records. The model is
whatever OpenAI-compatible endpoint you point the proxy at — a hosted provider, a local vLLM or llama.cpp
server, or anything else that speaks `/v1/chat/completions`.

## Status: pre-release, and it builds

The source is here, and it works. On a clean clone with the .NET 8 SDK:

```bash
dotnet build Ecosystem.sln -c Release   # 45 projects
dotnet test  Ecosystem.sln -c Release   # 891 tests
```

What exists and is exercised daily:

| | |
|---|---|
| **Packages** | Twelve Debian packages — six services × amd64/arm64 — built by CI and published with a release. `apt install ecosystem-escentral` works against a signed repository. |
| **Images** | One container image per service, published to GHCR (`ghcr.io/fefilingsllc/ecosystem-*`). |
| **Stack** | `docker/docker-compose.yml` brings up the services on an internal network, with a one-shot `seed` that fills an empty state directory; the gate is an opt-in profile. |
| **Platforms** | Linux (amd64, arm64) is the reference. The Windows service compiles and runs; the Android console app builds with the `android` workload. |

It is **pre-release** because the interfaces are still moving and there is no version 1.0 promise: an
upgrade may need a config change, and the service API has not been frozen. The pieces below are real
enough to install and run, not sketches.

| | |
|---|---|
| Installing | [`docs/deploy.md`](docs/deploy.md) — the runbook: install directory, secrets, TLS, first start, update, rollback. Debian packages: [`/packages`](https://fefilings.com/packages). |
| Updating | [`docker/README.md`](docker/README.md) — the update archive runs `update.sh` on Linux and its twin `update.ps1` on Windows: check, import, rollback. |
| Requirements | [`REQUIREMENTS.md`](REQUIREMENTS.md) — what the product must be, as numbered requirements |
| Design docs | [`docs/tiered-deployment.md`](docs/tiered-deployment.md) — company / team / workstation tiers |
| Layout | `src/` (the .NET projects and solution), `docker/` (images, compose, gate), `packaging/` (Debian), `docs/` |
| Shared libraries | [`FeFilingsLLC/FeCore`](https://github.com/FeFilingsLLC/FeCore) — the `Fe.*` packages this builds on |
| Licence | **Apache-2.0** — see [`LICENSE`](LICENSE); contributions are accepted under it |

## What a deployment looks like

Containers, one image per service plus a one-shot `seed` that fills an empty state directory on first
start, behind a TLS gate. The gate is a compose profile (`--profile tls`), so `docker compose up` alone
starts the services on the internal network and publishes nothing:

| Port | What | Authentication |
|---|---|---|
| `443` | Console | HTTP basic auth at the gate |
| `8443` | Project board | the board's own bearer token |
| `8444` | Knowledge base | HTTP basic auth at the gate |

`GATE_PORT` exists so the gate can sit on another port where `443` is taken. TLS material is yours to
provide in `docker/tls/` — self-signed is fine for a LAN, and the CA for a fleet is described in
`docs/deploy.md`.

`ES.Vault` is the document-records service: an S3-compatible bucket, a catalog of everything filed with
a SHA-256 per document, removal that moves to `_trash/` rather than deleting, and a `/verify` that proves
the bytes are still the bytes filed. Its **folders are data**, kept in the bucket at
`_folders/folders.json` and created or removed through `/folders` or over the API — a deployment's filing
scheme is not compiled into the code.

The three gRPC services (engine `9797`, routine manager `59797`, LLM proxy `59898`) are **not published**
— they have no authentication of their own and the engine's tools are arbitrary code execution as the
service user. Inside a stack they are reachable only by their compose siblings; across a machine boundary
they belong behind a mutual-TLS listener, which the proxy already provides.

Two listeners are the exception, and both are deliberate:

- **The routine manager's HTTP trigger front** (`59798`, published by default) is how something outside
  the stack asks a routine to run. It **refuses to start without a key** — no key, no listener — and
  `TRIGGER_BIND` narrows it to an address when `0.0.0.0` is too much.
- **The engine's plaintext gRPC port is opt-in.** No `ESEngineRPCPort`, no plaintext listener: TLS is the
  default posture, and turning the plaintext one on logs a line saying it has no authentication.

One state directory means one engine: the engine's SQLite database and its JSON session files assume a
single writer. Do not scale these services.

## Building

.NET **8 SDK**, any platform, with no private feed:

```bash
dotnet build Ecosystem.sln -c Release      # 45 projects
dotnet test  Ecosystem.sln -c Release      # 891 tests
```

The build restores **`FeCore` from nuget.org** (currently `1.0.1`), so a clean clone compiles and tests
without credentials. `FeCore` is published there by its own CI on a `v*` tag, through nuget.org trusted
publishing — there is no stored NuGet key anywhere.

One project is in the tree but **not** in the solution:

| Project | Why | Build it with |
|---|---|---|
| `src/ES.Engine.CenterConsole` | targets `net8.0-android34.0`; needs the `android` workload | `dotnet workload install android`, then build the project directly |

The Windows service **is** in the solution and compiles on any runner: it targets `net8.0-windows` with
`EnableWindowsTargeting`, so Linux CI catches a compile break even though the binary only runs on Windows.
It used to depend on `FeWin` (.NET Framework 4.8); the service itself no longer references it, and the
three Windows platform classes it used now live in `src/ES.EngineWindowsService/Platform/`. Three test
projects still reference `FeWin`, conditionally on `'$(OS)' == 'Windows_NT'`, because the framework types
they exercise exist only there.

Assemblies are **not strong-name signed** in this repository. There is no signing key here, by design — a
public repository cannot carry a private one — and .NET Core ignores the one legacy `SignAssembly` flag
that survives in a project file.

## Installing

Two supported routes, both in `docs/deploy.md`:

- **Debian packages.** `apt install ecosystem-esengine` and friends from the signed repository at
  <https://fefilings.com/apt> — the how-to, the key fingerprint and the service list are on
  [`/packages`](https://fefilings.com/packages). One package per service, unit included, and the package
  does not start the service for you: it is installed and configured, then you start it.
- **Containers.** `docker compose up` from `docker/`, then `--profile tls` for the gate once your
  certificates are in place.

## Contributing

`main` is protected: changes arrive as pull requests, not direct pushes. See
[`CONTRIBUTING.md`](CONTRIBUTING.md) before your first one, and [`SECURITY.md`](SECURITY.md) for anything
that looks like a vulnerability — please do not open a public issue for it.
