# Requirements

Ecosystem is a self-hosted agent harness: the services needed to run AI agents against your own model
endpoints, on your own machines, with your own data. The goal is that an organisation of any size — one
person at a desk, or a team with a rack and a few inference boxes — can install this stack, point it at an
OpenAI-compatible endpoint they control, and give agents real work to do: read a knowledge base, call
tools, run scheduled routines, and leave a record of everything they did. Nothing in the stack should
require a cloud account, a vendor's control plane, or a network path to anyone but the endpoint you choose.

This file is deliberately lite. It states what the product must be, not how it is built. Each requirement
has an identifier so an issue or a pull request can say which one it serves.

## How to read this

- Requirements describe properties of the shipped product, not tasks on a list.
- An identifier (`R3`, `N2`) is stable; the wording may change as the product does.
- If a change makes one of these untrue, that is a design decision to raise, not an implementation detail.

## Product requirements

**R1 — Self-hosted by default.** A complete deployment runs on hardware you own, with no required
outbound dependency except the model endpoint and, optionally, an update source. Air-gapped use is a
supported configuration, not an accident.

**R2 — Model-agnostic.** Any OpenAI-compatible `/v1/chat/completions` endpoint is a first-class citizen:
a hosted provider, a local vLLM or llama.cpp server, or something else. No component may assume a
particular vendor, model name, or feature set beyond that contract.

**R3 — Explicit authority.** An agent is a prompt plus tool grants plus skills, and nothing else. A tool
the agent was not granted is not callable, a skill it was not granted is not loadable, and neither is
discovered by accident.

**R4 — Everything is recorded.** Agent sessions, routine runs, and tool calls produce a durable record
that can be read back and audited after the fact. "What did it do and why" is answerable without
re-running anything.

**R5 — The knowledge base is portable.** Documents are plain files in a plain repository. Answers cite
the documents they came from, and the corpus can be read, diffed, backed up and moved with ordinary
tools.

**R6 — Your data stays on your machine.** No telemetry, no phone-home, no required third-party account,
and no component that sends content anywhere except the endpoint the operator configured.

**R7 — Services are separable.** Each service is independently deployable, addressable by a stable name
and port contract, and able to run on a workstation, a team box, or a server-class host. A small
deployment is a subset of a large one, not a different product.

**R8 — Install and upgrade are uneventful.** Installation is a package manager or a compose file.
Versions are explicit and inspectable. Upgrading preserves state, and rolling back is possible without
restoring from backup.

## Non-functional requirements

**N1 — Modest hardware.** A full stack must be usable on a small-form-factor machine or an arm64
single-board computer; heavy inference is optional and lives in its own service.

**N2 — Safe defaults.** Services that cannot authenticate themselves do not listen beyond the host
unless the operator opts in, and say so when they do. TLS is the default posture; plaintext is a
deliberate choice with a visible warning.

**N3 — Portable build.** Linux and Windows, amd64 and arm64, from one source tree with the common SDK
toolchain. No platform-specific dependency in a service that does not need one.

**N4 — Open and clean.** Apache-2.0. No secrets, credentials, or deployment-specific configuration in
the repository. Contributions are accepted under the same licence.

## Non-goals

- **A hosted service.** We publish software; we do not operate a control plane for other people's agents.
- **A model.** The stack runs and routes inference; training and fine-tuning are out of scope.
- **A framework.** The contract is the service API and the file formats, not an SDK you must adopt.

## Status

Pre-release. Requirements here are the ones the current builds already aim at; as the product matures this
file grows sections and identifiers rather than being rewritten. Work in flight is tracked as issues, and
a change to a requirement is argued in an issue before it is made in a pull request.
