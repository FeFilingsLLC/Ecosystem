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
| **Console** | The web UI over all of the above |

An **agent** is a prompt plus a set of tool grants and skills; a **routine** is an ordered list of steps
(agent runs, guards, HTTP calls, notifications) that the manager executes and records. The model is
whatever OpenAI-compatible endpoint you point the proxy at — a hosted provider, a local vLLM or llama.cpp
server, or anything else that speaks `/v1/chat/completions`.

## Status: pre-release

**Nothing here is buildable yet.** This repository is the public home for the product; the source is
being brought across from the private tree that runs it, in dependency order, with deployment-specific
material left behind. Expect the layout below to appear over the next releases rather than to be here
today.

| | |
|---|---|
| Deploying | [`docs/deploy.md`](docs/deploy.md) — the runbook: install directory, secrets, TLS, first start, update, rollback |
| Requirements | [`REQUIREMENTS.md`](REQUIREMENTS.md) — what the product must be, as numbered requirements |
| Design docs | [`docs/tiered-deployment.md`](docs/tiered-deployment.md) — company / team / workstation tiers |
| Planned layout | `src/` (the .NET projects and solution), `docker/` (images, compose, bootstrap), `docs/` |
| Shared libraries | [`FeFilingsLLC/FeCore`](https://github.com/FeFilingsLLC/FeCore) — the `Fe.*` packages this builds on |
| Licence | **Apache-2.0** — see [`LICENSE`](LICENSE); contributions are accepted under it |

## What a deployment looks like

Containers, one image per service plus a one-shot `seed` that fills an empty state directory on first
start, behind a TLS gate:

| Port | What | Authentication |
|---|---|---|
| `443` | Console | HTTP basic auth at the gate |
| `8443` | Project board | the board's own bearer token |
| `8444` | Knowledge base | HTTP basic auth at the gate |

`ES.Vault` is the document-records service: an S3-compatible bucket, a catalog of everything filed with
a SHA-256 per document, removal that moves to `_trash/` rather than deleting, and a `/verify` that proves
the bytes are still the bytes filed. Its **folders are data**, kept in the bucket at
`_folders/folders.json` and created or removed through `/folders` or over the API — a deployment's filing
scheme is not compiled into the code.

The three gRPC services (engine `9797`, routine manager `59797`, LLM proxy `59898`) are **not published**
— they have no authentication of their own and the engine's tools are arbitrary code execution as the
service user. Inside a stack they are reachable only by their compose siblings; across a machine boundary
they belong behind a mutual-TLS listener, which the proxy already provides.

One state directory means one engine: the engine's SQLite (WAL) and its JSON session files assume a
single writer. Do not scale these services.

## Building

.NET **8 SDK**, any platform:

```bash
dotnet build Ecosystem.sln -c Release      # 42 projects
dotnet test  Ecosystem.sln -c Release      # 832 tests
```

One project is in the tree but **not** in the solution:

| Project | Why | Build it with |
|---|---|---|
| `src/ES.Engine.CenterConsole` | targets `net8.0-android34.0`; needs the `android` workload | `dotnet workload install android`, then build the project directly |

The Windows service **is** in the solution and compiles on any runner: it targets `net8.0-windows` with
`EnableWindowsTargeting`, so Linux CI catches a compile break even though the binary only runs on Windows.
It used to depend on `FeWin` (.NET Framework 4.8); that dependency is gone and the three Windows platform
classes it used now live in `src/ES.EngineWindowsService/Platform/`.

**FeCore is consumed as the `FeCore` package**, not as a project: every project declares
`<PackageReference Include="FeCore" Version="1.0.0.0" />`. Until those packages are on a feed you can
reach, a clean clone will fail to restore. That is the current blocker on "clone and build", and it is
tracked in `docs/tiered-deployment.md` §11.

Assemblies are **unsigned** here. The private tree signs with a key that lives outside it; a public
repository cannot carry a private signing key.

## Contributing

`main` is protected: changes arrive as pull requests, not direct pushes. See
[`CONTRIBUTING.md`](CONTRIBUTING.md) before your first one, and [`SECURITY.md`](SECURITY.md) for anything
that looks like a vulnerability — please do not open a public issue for it.
