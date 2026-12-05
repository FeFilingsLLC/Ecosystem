# Tiered deployment — company / team / workstation

**Status: design only.** Nothing in this document is built. It describes how one EcoScratch install can
be split across three levels of an organisation so that a developer works with their local context, their
team's context and the company's context at the same time — and how the three levels trust each other.

**Audience:** anyone deploying EcoScratch in an organisation with more than one team, and anyone
contributing to the feature. Nothing here is specific to one customer: every hostname below is a
placeholder, every sizing number is a starting point to be re-measured, and every rule is written to be
true for any user. If a sentence in this document only makes sense for one deployment, it is a bug in
the document.

---

## 0. Why tiers at all

A single install gives one person one knowledge base, one roster of agents and one model endpoint. In an
organisation that is the wrong shape in both directions:

- **Too much shared.** Everyone's agents, routines and knowledge in one place means every developer's
  experiments and every team's notes land in the company's corpus, and one person's long agent run
  competes with everyone else's for one model endpoint.
- **Too little shared.** One install per person means the company's agent catalogue, the skills that make
  an agent useful, and the knowledge base of record are not where the work happens — so each person
  rebuilds them, differently.

Three tiers put each thing where it belongs: **the company keeps truth and the catalogue; the team keeps
the work and the models; the workstation keeps the individual's scratch space.**

---

## 1. The three tiers

| | **Company** | **Team** | **Workstation** |
|---|---|---|---|
| **Runs** | `esengine`, `esroutine`, `llmproxy`, `eskb`, `escentral`, `esprojects` | `esengine`, `esroutine`, `llmproxy` (**local inference**) | `esengine`, `esroutine`, `eskb` (**no `llmproxy`**) |
| **Model path** | a hosted provider through its own `llmproxy` | local inference (one or more GPU hosts) through its own `llmproxy` | **through the Team `llmproxy`** over mutual TLS |
| **Agents & skills** | the catalogue of record; authoring happens here | subscribes to Company; may add team-local agents and pin team-local skills | subscribes to Team **and** Company |
| **Knowledge** | company KB — the truth | team KB — project material | local KB — scratch, plus a read path to the company KB |
| **Identity** | server certificate | server certificate | **device (client) certificate** |
| **Trusts** | the organisation's CA | the CA; Company as upstream; its workstations as clients | the CA only |
| **Holds** | company truth and secrets | team secrets | **no company secrets**; at most a read-only credential to the company KB |

Tier names are deliberately plain (`company`, `team`, `workstation`) and are used as `OU` values in the
certificates and as compose profiles. They are not a hierarchy of importance — they are a hierarchy of
**who may reach whom**.

### The four rules the shape depends on

1. **A tier only talks up.** Workstation → Team → Company. No workstation-to-workstation, no
   Company-pushed writes to a laptop. Every hop is a client identity the organisation issued.
2. **A workstation has no model endpoint of its own.** That is what makes the crossing authenticated
   instead of a developer quietly holding a provider key. Accept the consequence: **a workstation is not
   useful offline** unless the deployment later adds a local model behind its own `llmproxy` (a
   legitimate Team-in-a-box or solo-developer shape — see §7).
3. **Grants are re-evaluated at every hop.** A profile may *request* capabilities; the receiving engine
   grants only what its own policy allows. A company profile cannot hand `run_command` or a
   push-to-production grant to a laptop just by asking for it.
4. **Nothing is inherited by default.** A workstation that follows no upstream is a complete, useful
   install. Subscription is opt-in at every level.

---

## 2. What exists today

EcoScratch already delivers a **complete single install**, and most of the pieces the tiering needs exist
in some form. Read this section as "what we are building on", not "what is done".

| Piece | State | Where |
|---|---|---|
| Stack as containers | ✅ one image per service + one-shot `seed` + TLS gate; compose profiles | `Dev/Docker/EcoScratch/` |
| Services | engine, routine manager, project board, KB, LLM proxy, console | compose `services:` |
| Doors | `443` console (basic auth), `8443` board (bearer), `8444` KB (basic auth); gRPC `expose:`d only | compose port rule |
| First run | `bootstrap-host.sh` / `bootstrap-windows.ps1` | `scripts/` |
| Updates | separate update archive, `update.sh --check/--import/--rollback`, rehearsed | `scripts/update.sh` |
| Delivery | bundle zip + update tarball + `deliveries.json` page + SHA-256 per artefact | `scripts/package-*.sh` |
| **Model-proxy mutual TLS** | ✅ the proxy starts a **keyed listener** beside the plaintext one (`HarnessTls.ServerCredentials`) — *"ADDITIONAL, so the plaintext port keeps serving until every client holds a key"* | `ES.LLMProxy/Program.cs` |
| **Engine-side trust API** | ✅ `IssueDeviceCertificate`, `GetTlsCertificate`, `List/Add/RemoveTrustedClient`, `Get/CreateCertificateAuthority` | `ES.Proto/engine.proto` |
| **Bring-your-own-CA workflow** | ✅ the *requirement* is settled — sign a CSR (the requester keeps the private key), support client/server/card profiles and bare public keys for hardware. **No CA tool ships in this tree**: any CA that can sign a CSR works | external CA |
| **Engine → engine sharing** | ❌ not built. Design: signed, versioned **profiles** over mutual TLS, `Peers`/`Profiles` console pages, shareable-vs-box-local config split, create/update-never-delete | the engine-network design (a separate design document, not yet in this tree) |
| **KB federation** | ❌ not designed. A KB per install, indexed locally | this document §5 |
| **Engine → remote proxy** | ❌ **the engine's LLM client dials plaintext** and the connection record carries no TLS identity. This is the single most important gap in the whole plan | `ES.Engine` |

---

## 3. The five hops

### H1 · Workstation engine → Team proxy (the model hop)

The proxy side exists. What is missing is on the client side:

- **The engine must present a client certificate.** Without it a workstation either cannot use a remote
  proxy or must use the plaintext port across a network boundary — which must never be offered as an
  option.
- **The connection record needs a TLS identity.** Today `llm_connection_cache.cfg` holds
  `{id, url, model, contextwindow}`. A remote connection needs to say *"this endpoint is TLS and my key
  is at `<path>`"* — as a field, or by a scheme plus a fixed location under the secrets directory.
- **Revocation must be proven before it is advertised.** The deny-list interceptor is implemented; a
  denied fingerprint has been observed *not* to be refused. Until that is settled, **certificate lifetime
  is the only real control on a lost laptop** — which is why short device lifetimes are the default
  rather than a nicety.

### H2 · Workstation → catalogue (agents + skills)

Follows the engine-network design (a separate design document, not yet in this tree), unbuilt. Two additions the tiering needs:

- **Subscription** — an engine records the upstreams it follows and checks for new profile versions, in
  addition to pulling one by name.
- **Overrides** — a workstation that wants to tweak a company agent keeps a **local override** that the
  next import must not clobber. The existing rule ("a local edit since the last import is a conflict →
  refuse and report") becomes "and record it as an override, so the local intent survives".

### H3 · Team → Company

The same protocol one level up; what differs is policy:

- a team may **add** agents and pin **team-local** skills;
- the company decides what a team-originated profile may request;
- **box-local configuration never travels** (roots, host lists, ports, engine name). A profile carrying
  one is refused.

### H4 · KB across tiers

Not designed yet. Three options, cheapest first:

1. **A read-only query skill.** The company KB exposes search over HTTP; a downstream agent calls it
   through a skill holding a credential in the standard per-skill secrets file. Retrieval, not
   replication — the same posture the product already takes (cite, or refuse).
2. **A published corpus mirror.** The company KB publishes a signed snapshot that a downstream engine
   pulls on a schedule into a second, clearly named corpus root. Offline search, at the cost of staleness
   and disk.
3. **No cross-tier KB.** The workstation KB is scratch. Honest and cheap, but it undercuts the premise.

**A downstream machine must never hold a credential that can write to an upstream KB.** Whatever option
is chosen, that is the invariant.

### H5 · Delivery and enrolment

Bundles, updates, rehearsals and hashes exist. The gap is a **public or otherwise reachable distribution
point** for the organisation (or the vendor) and an enrolment step that turns a laptop into a
first-class client in one command (§6).

---

## 4. The network surface

Keep this small. Three names, one job each, all placeholders:

| Host | What | How |
|---|---|---|
| `downloads.<domain>` | bundles, update archives, `deliveries.json`, `SHA256SUMS`, release notes | static nginx; **no signing key on this host** |
| `harness.<domain>` | Company console, board and KB doors | HTTPS gate in front of the Company stack; `443` only |
| `mtls.<domain>:<port>` | the gRPC plane — the keyed proxy listener, later the engine peer RPC | **TCP passthrough** |

Three rules that are easy to get wrong:

- ⚠️ **mTLS traffic must be passed through, not terminated.** If a TLS-terminating proxy is placed in
  front, the peer certificate is consumed at the edge and the service sees the proxy — so the service's
  own trusted-client list and deny list have nothing to inspect. Use an L4/stream proxy, or terminate
  and re-present (which means the edge holds identities — usually not what you want).
- ⚠️ **One port, one authentication scheme.** A bearer token and basic auth share the `Authorization`
  header; mixing them on one vhost makes the browser prompt for a password in the middle of a page's own
  API calls. The board already has its own port for this reason.
- ⚠️ **The console has no login of its own.** The gate is the whole of authentication.

**Where the Company tier lives** is a deployment decision, not a product one. Support both:

| Shape | Good for | Cost |
|---|---|---|
| **Company tier reachable from the internet** | distributed teams, no VPN | the code-executing tier is internet-reachable; every secret and repository mounts behind one gate |
| **Company tier inside the network; only distribution is public** *(recommended default)* | most organisations | needs internal DNS/VPN; enrolment needs one reachable endpoint |
| **Distribution + enrolment relay only** | hardest security review | an extra service to run, and the relay must be write-only |

The product must not assume any of the three: hostnames, ports and the presence of a private CA are all
configuration.

---

## 5. Enrolment — what "easy" has to mean

One command, one certificate, and **no secret ever generated on the server side**:

```bash
bash scripts/bootstrap-host.sh --address <laptop-ip> --from-bundle \
     --tier workstation --enrol https://<enrolment-endpoint>
```

1. **The machine generates the key.** `openssl req -new` → CSR. The private key never leaves the machine;
   the CA signs the CSR. (The CA tooling already supports this, and separately supports signing a bare
   public key for hardware-backed keys.)
2. **The organisation's CA signs it** as a `client` certificate with the tier in `OU` and a short
   lifetime.
3. **Trust is pinned, not assumed.** The bootstrap fetches the trust bundle and compares its fingerprint
   against a value compiled into the bootstrap. A bundle that is not the pinned one stops the install.
   *Product rule: the fingerprint is a build-time input per deployment, never a hard-coded vendor value.*
4. **The seed writes the configuration**, not the operator: the proxy connection points at the Team
   endpoint over TLS with the device key path; the agent roster stays empty until H2 lands.
5. **One proof script.** `harness-doctor` prints five lines and exits non-zero on any failure:
   certificate verifies against the bundle → TLS handshake to the proxy succeeds → one completion
   returns → catalogue fetch succeeds (once H2 exists) → KB query returns (once H4 exists).
   *"It installed" is a port check; this is the first thing that is a deploy.*

⚠️ **Windows has no openssl and no sudo**, and PowerShell 5.1 cannot chain a method onto a static call.
Enrolment there must run inside an image the bundle already ships, or ship a `.p12` for manual import.
Do not present the Windows path as tested because its POSIX twin is.

---

## 6. Containerising the tiers

Four additions to the existing delivery shape:

1. **Compose profiles per tier** rather than four compose files: `company` (all services), `team` (no
   console/board unless wanted), `workstation` (engine, routine, KB, seed — **no `llmproxy`**, so the
   model hop is enforced by absence rather than by configuration).
2. **One seed image, three payloads.** The seed merges only what does not exist; it needs a tier argument
   so a workstation seed does not write a proxy row for a service that is not in its profile.
   ⚠️ The seed is an **image** — a seeding change means rebuilding it, not just the service images.
3. **Nothing deployment-specific compiled in.** A shipped artefact must not carry the builder's
   hostnames, presets or addresses. This check already exists for our own estate; it must be extended to
   the *pilot's* names as well, and proven by feeding it a planted line.
4. **Registry pulls *and* the bundle path must both work.** Many corporate laptops cannot reach a public
   registry; `--from-bundle` is the fallback and must stay first-class.

---

## 7. Shapes beyond the three tiers

The tier model must not become a cage. Legitimate variants, all supported by the same primitives:

- **Solo developer / small shop:** one install with its own `llmproxy` — "Team" and "Workstation"
  collapsed. This is what EcoScratch ships today and must keep working.
- **Team in a box:** a Team tier with a local model and no Company upstream, following a public
  catalogue instead.
- **Air-gapped:** all three tiers, distribution by removable media, trust by offline CA.

A feature that only works when an upstream exists is therefore **not** all-potential-user scoped.

---

## 8. Trust model

- **Identities are per install, from one CA** the organisation controls. `OU` names the tier, so policy
  can say "a team engine accepts workstation clients; a workstation accepts none".
- ⚠️ **Revocation must be proven before it is promised.** Otherwise the honest statement is: lifetime is
  the control.
- ⚠️ **The gRPC services have no authentication of their own** and the engine's tools are arbitrary code
  execution as the service user. Every cross-machine hop must be on a TLS listener *before* the hop is
  offered; the plaintext port is for loopback only.
- **Secrets stay per install.** Durable secrets live in a per-install vault; a profile carries secret
  *names*, never values, and a machine that lacks one fails honestly.
- **Upstream is read-only.** No credential issued downstream may write upstream.

---

## 9. Phasing

| Phase | Work | Proves |
|---|---|---|
| **P0** | distribution surface + pinned trust bundle; per-tier compose profiles; `enrol.sh` (CSR → CA); `harness-doctor`; Windows enrolment path | a developer can stand up a workstation and hand-reach a team proxy |
| **P1** | engine presents a client certificate; connection record carries TLS identity; deny-list refusal proven | **H1** — the model hop is authenticated and is one config line |
| **P2** | engine-network first slice: one agent + its skills over mTLS, `Peers`/`Profiles` pages | **H2** — a workstation actually follows company agents |
| **P3** | team tier, inheritance/override rules, per-tier grant policy | **H3** |
| **P4** | KB read path (skill first, mirror later) | **H4** |
| **P5** | enrolment in the console (issue/renew/revoke from a page) | day-two operations |

P0 alone is a demo anyone can run on one laptop; P1 is what makes it a deployment.

---

## 10. Open decisions

1. **Console on every tier?** The workstation profile above keeps it (a developer needs some UI). That is
   an assumption, not a decision.
2. **One CA or a CA per tier?** One, with tiers in `OU`, is fewer trust bundles and fewer things to
   revoke.
3. **Does a downstream KB mirror upstream material or only query it?** Query first.
4. **Which distribution shape (§4) is the default** the docs tell people to use?
5. **How does a tier discover its upstreams?** A list in config, a signed directory document, or manual
   entry — the engine-network design assumes the first and should say so.

---

## Appendix — how this was derived

Read from the live tree, not assumed: `Dev/Docker/EcoScratch/` (`docker-compose.yml`, `Dockerfile`,
`README.md`, `scripts/`, `seed/`, `tests/`), `ES.Proto/engine.proto` (device-certificate and trusted-client
RPCs), `ES.Engine/Service/DeviceCertificateAuthority.cs`, `ES.LLMProxy/Program.cs` (the keyed listener),
`ES.Harness.Transport/HarnessTls.cs`, a CA tool that signs CSRs, and the separate engine-network design document.

Deployment-specific material — the pilot organisation, its hostnames, its CA, its constraints and its
rollout — is deliberately kept out of this tree. It lives with the people running that pilot and is
never copied into the product.

---

## 11. Open-source readiness — what the tiering needs *from the project*, not from a deployment

If this is to be distributed as open source, five things block a stranger from using the tiering at all,
and each is a project-level decision rather than a deployment one:

1. **The private dependency.** `FeCore` (and `FeMaui`) are consumed as a **build context** because they
   are not on a public package feed. An outside contributor cannot build the images at all. Before a
   public release the choice is explicit: open those packages, publish them to a public feed, or vendor
   the needed sources into this tree. Until one is chosen, "open source" means "source available to
   people we hand a package feed to".
2. **Extract, do not flip visibility.** Today this lives inside one large private repository that also
   carries unrelated material. A public product needs its **own repository with its own history**
   (`git filter-repo` or a fresh tree), so that visibility is not the only thing standing between
   internal notes and the internet.
3. **Choose a licence, in writing.** There is no licence file anywhere in the tree yet. It must be chosen
   deliberately, and it must be compatible with the dependency decision in (1).
4. **Extend the deployment-string gate to cover *every* deployment, not just ours.** An artefact must not
   carry our hostnames, and it must not carry a pilot's either. The pattern list is a living thing with a
   test that fails on a planted line.
5. **No vendor in the defaults.** Preset model names, example endpoints, seeded service rows, page text
   and update URLs must all be placeholders. A shipped default that dials the author's network is the
   failure mode; the check is against the **built artefact**, in both string encodings, not the source.

Two more that are "should" rather than "block":

- **Self-hostable distribution.** The update channel must be a directory plus a manifest that anyone can
  serve; a hard dependency on the author's download host makes the product single-vendor.
- **A neutral CA story.** Ship a self-signed bootstrap for evaluation *and* document bringing your own
  CA. The tiering assumes an organisation CA; an individual must be able to run the whole thing without
  one.
