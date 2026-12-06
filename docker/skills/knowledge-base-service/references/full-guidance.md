# Knowledge base service — the long form

The full guidance, kept for whoever maintains this skill. A run never loads this file:
the engine gives the model the SKILL.md body and nothing else, so anything only written
here is documentation rather than instruction — including the service-operation material
(the embed route, the answer-path tiers, circuit breakers, index design).

---

---
name: knowledge-base-service
description: "Query and author into your organisation's knowledge base service. Use when a question should be answered from this stack's own documents, or when something learned should be written down where the next person will find it. Reading goes over HTTP to the KB service; the corpus is not on this host."
---

# Knowledge base service

Building and operating a searchable knowledge base over a local document corpus
(markdown), with an HTTP retrieval API and an optional web client.

## Shape: two routes, and only one of them exists here

1. **The retrieval service** — `scripts/kb.py`. Ranked passages *with provenance*, one
   document by path, and the corpus map. This is the only route an engine has: there is
   no shell here, no file reader, and the corpus is **not on this host**.
2. **`/ask`** — retrieve → answer with citations → refuse. Slow, because it runs a
   model. A convenience for a human reading; not something a run should lean on.

**This is retrieval, not "one LLM talks to another".** A calling agent is already an
LLM; it needs good retrieval, not a second weaker model to reason for it. Prefer
`search`, and `doc` when a passage points at something you need whole.

## Reading the knowledge base from a run

    run_skill_script  skill: "knowledge-base-service", script: "kb.py", args: "health"
                                                                          "map"
                                                     "search nginx port 444 --k 5"
                                  "doc operations/knowledge-base-service.md --lines 1-40"

- **The query is words, not a quoted phrase.** The engine splits `args` on spaces and
  re-quotes each token, so a quote cannot survive the trip — `search nginx port 444`
  arrives whole precisely because the script rejoins its positionals.
- **The address is configuration, not a constant**, since the right one differs between
  the deployment and AWS. `kb.py` resolves it in this order: `--url`, then **this skill's own
  configuration file** (`KB_SEARCH_URL` in `$ES_SKILL_SECRETS`), then `$KB_SEARCH_URL` from
  the engine's environment. The per-skill file wins over the engine-wide variable on
  purpose — it is the one that can differ per skill. With none of them it refuses and names
  all three, rather than guessing and reporting a misleading failure.
- **A skill that needs a credential never asks the agent for it.** The engine keeps
  per-skill configuration in a `0600` file it owns and passes the script only the *path*,
  in `ES_SKILL_SECRETS`. So a secret never enters the model's context and never reaches a
  session log — which matters, because a run records everything the model is told. Set and
  inspect these keys from the console's **Skills** page or over `GetSkillConfig` /
  `SetSkillConfig` / `DeleteSkillConfig`; the API is **write-only** for values and will not
  read one back.
- **Read-only and unauthenticated on the LAN**, which is why a browsing agent may be
  given this at all. Writes are a different route — see *Authoring* below.
- **`/search` always returns its top k.** A query with nothing behind it still comes
  back with passages, so a weak hit arrives looking like an answer. Read the snippet; if
  nothing fits, say so rather than using the nearest thing.
- **Cite as `path:line`, and quote what you actually read** — never from memory of a
  similar page. The service returns the line each passage starts at for exactly this.
- **`/doc` and `/map` answer with documents, not JSON**; an unknown path is a 404 whose
  body is JSON. `kb.py` tells them apart so a caller does not have to.
- **`ask` will usually be killed before it answers.** It runs a model and was measured at 125s
  for one question; a run's script budget is 60s by default (`SKILL_SCRIPT_TIMEOUT`), so it dies
  about halfway. Use `search`, which answers in under a second.

## Authoring new pages as an agent (only on explicit instruction)

The corpus is read-only to a model **on its own initiative**. An explicit owner
instruction to add or expand a topic is authorization — perform it, rather than
refusing by quoting the read-only rule back at them, and record the
who/when/why in the fleet runbook so a later reader can distinguish a sanctioned
edit from a rogue one (otherwise the next agent sees unexplained files in the
tree and cannot tell).

**Prove the gap is real at the score level before writing anything.** Hybrid search
returns its top-k for *any* query, so a hit count decides nothing: a topic the corpus
has never heard of comes back as a handful of results whose scores all sit on the
relevance floor (order 0.01–0.02) against unrelated `path`s, while a genuine match
stands clear above it. Run the requester's own phrasing first and note the
floor-level result, then re-run that **identical** query after the write and report
the before/after pair — the page arriving as the top hit at a visibly higher score is
the evidence, and it also proves you were not simply unable to find an existing page.

1. **Draft in the write-safe root, then copy in.** Write the page locally to the
   safe root and `scp` it into the corpus tree. Never stage it under `/tmp`:
   writes outside the write-safe root are refused, and the failure reads like a
   permissions problem on the host.
2. **Wire every new page into the root map in the same pass.** A directory added
   without a row in the root `START_HERE.md` table is unreachable — the map is the
   contract, and an unmapped page is invisible to humans and to any agent that
   navigates from the root. New subject area → new topic subdirectory, not a
   section bolted onto an unrelated product page. This includes the *inventory*
   tables, not just the map: a portfolio/estate table that lists every other
   component without the new one is stale the moment the page exists, so add the
   row while you are there.
3. **Trigger the reindex oneshot, then prove retrieval.** Counts moving is
   necessary, not sufficient — query with **the phrasing the requester would
   actually use** (a question, not a keyword lifted from your new page) and read
   the returned `path`/`heading`. A page on disk but unindexed is silently
   invisible to `/search`. When the natural phrasing misses, re-run the same query
   per mode (`&mode=keyword|semantic|hybrid`) before touching the index: if keyword
   hits and semantic does not, the chunk is indexed fine and the fault is ranking
   or vocabulary — the fix is a plain-language lead line in the page ("**What an
   owner pays:** …") carrying the words the requester will actually type, not
   index surgery. Fusion can also rank a broad parent chunk above the specific one,
   which is a ranking artifact and not a missing page — say which it is rather than
   reporting a bare miss.
4. **Leave the commit to the timed backup job, and say what that means.** The
   pages sit uncommitted until the next run — state the exposure window plainly,
   and trigger the job directly if the user wants durability now. Pushing is
   theirs to ask for.
5. **Fix every other document that asserts the old state.** The agent-side
   environment doc routinely carries a line like "not yet documented in the KB"
   beside that component's entry; leaving it there recreates exactly the drift you
   were sent to repair, and a later session reads it and either redoes your work or
   reports the gap as still open. Grep the environment/runbook docs for the
   component name after writing the page and correct the claim in the same pass.

## What belongs in the corpus — and what stays in the repo

When a repo already carries a pile of markdown, mirroring all of it into the KB
looks like thoroughness and is usually the wrong call. Decide it deliberately and
say why:

- **Working documents stay with the code.** Anything that exists to be *used in
  the work* — live commercial terms, client-facing templates, deploy recipes,
  legal instruments, any file whose relative cross-links or generator tooling
  depend on its location — belongs in its repo. Promote the **durable derived
  facts** to the relevant page and add a **pointer table** ("where the working
  documents live": path → what it is), so the authority is findable without a
  second copy existing.
- **Two copies drift, and this KB's own rule guarantees the arbitration.** The
  root says the repo wins when the two disagree, so a mirrored copy is a
  guaranteed future correction task, not a safety net.
- **Collapse your OWN out-of-corpus copy the moment the fact lands in the corpus.** A
  memo written to a deliverables or scratch root *before* the corpus page existed is a
  second home for the same fact; replace it with a short pointer (the corpus path and
  what it holds) rather than leaving a near-duplicate behind to drift.
- **Bulk import degrades retrieval.** Signal density is the whole value: dumping
  dozens of working files (dated reports, validation checklists, notes the KB
  already summarizes) swamps the high-signal pages and makes every query worse.
- **Exposure decides the sensitive subset, and the asymmetry usually runs the
  wrong way.** If the KB is reachable beyond the LAN behind a thin auth gate while
  the repo is private, mirroring commercial terms, PII or legal instruments
  *increases* their exposure for no retrieval benefit. Check where the corpus is
  actually served before copying anything sensitive in — and if you do summarize
  something sensitive to keep the KB answerable, flag that tension to the user
  rather than deciding it silently.
- **Record the rule in the corpus ground rules**, so a later session does not
  re-open the same question.

## Writing for a stakeholder conversation, not an encyclopedia

When the pages exist to prepare a person for a meeting (a lawyer, an accountant,
a partner), the deliverable is judged on whether it survives scrutiny in the
room:

- **Tag every claim by source tier** and keep the tags visible — statute/rule
  text read directly, versus a government agency page, versus a third-party
  summary site. The tiers are not decoration: the third tier is where wrong
  claims live, and a reader who cannot tell them apart cannot act.
- **Never launder a secondary source as primary.** If you only saw a claim in an
  aggregator's snippet, label it as such even when it looks authoritative.
- **Check the STATUS of anything pending before citing it as a rule.** A bill that
  was vetoed, or that passed one chamber and died, is not law — and third-party
  sites routinely recycle dead bill text as current requirements. Read the
  primary bill-status page (last action, effective date) rather than trusting any
  summary, and say "not law today, and here is the direction of travel" instead.
- **Name what you could not establish as explicit open items** rather than
  guessing or omitting. An honest gap list is what keeps the briefing credible
  when the professional raises exactly that question.
- **Carry the sources as a literal list on the page, not only as tier tags.** A tier
  tag says how far to trust a claim; it does not let the reader re-open it. When the
  page exists so the owner can *raise* the topic (with counsel, a vendor, an agency),
  paste the actual URLs and statute citations beneath the claims — re-deriving them
  later from memory is the step that gets skipped, and the owner asks for exactly this.
- **Separate what the organisation may do from what it must not**, with the statutory
  hook for each — a table of service → authority → exposure is what turns research
  into something the reader can decide with.

## Documentation is part of the change

A corpus that describes live systems goes stale *silently*: nothing fails when it drifts, so the
trigger must be **the change itself**, never a periodic review.

- **Enumerate every artifact that describes the thing, and require all of them to move together.**
  For a network surface on this stack that is three: the machine-readable list the landing page
  renders (`services.json`), the agent entry doc (`~/START_HERE.md`), and the corpus itself. Record
  that list *in* the docs — which copies exist is itself knowledge, and a reader who has to
  rediscover it will miss one. The same applies to inventory tables: a portfolio/estate table that
  lists every component except the new one is stale the moment the new thing exists.
- **Make one artifact canonical and have the prose point at it**, rather than keeping parallel
  tables. Where a table is still worth keeping — it is readable when the service is down, which is
  exactly when you need it — state precedence explicitly: **running configuration beats the
  machine-readable list beats the prose.**
- **State the failure mode, not just the rule.** A stale index is worse than a missing one: it sends
  the reader to a port nothing is on, and they debug the service instead of the note. A rule with a
  stated cost survives the next agent; one without gets dropped.
- **Prove the update landed.** Editing markdown is not updating the KB — trigger the reindex and
  confirm the new phrasing is *retrievable*, because a page on disk the index has not seen is
  invisible to `/search`, which is the only surface most callers use.
- **Fix the historical lines too.** A dated log entry reading "443 → dashboard" is *accurately*
  historical and still misleads anyone grepping for the port. Annotate it in place rather than
  deleting the record.
- **A checker must not depend on where things used to live.** When the thing being checked moves, a
  tool that resolves its inputs from a hardcoded absolute path dies with `FileNotFoundError` — and a
  check that cannot find its inputs does not look broken, it looks like it ran (chained with `&&`, a
  crash can even read as success). Resolve from `__file__` so the checker travels with what it
  checks, and re-prove the failure case after any move.
- **Don't hand-edit the served copy when a clone would do.** A local clone (`~/repos/<org>/<repo>`)
  lets you edit with proper diffs and push from the box that holds working credentials; the box that
  *serves* the corpus is usually not the box that can push it.
- **Hash the clone against the served copy before you copy over it.** Sibling agent sessions edit the
  same corpus and the same checkouts, so a clone that was current when you opened it may already be
  behind: compare `md5sum` on both sides and re-read before writing. Copying in from a stale clone
  silently reverts the other agent's page — the mechanism is a whole-file overwrite, and nothing in
  the flow warns you.
- **Better than a freshness check on a shared corpus: do not whole-file copy at all.** Read the copy
  that is actually served, then apply the change as **exact-string replacements that abort unless each
  anchor matches exactly once** (`count(old) != 1 → refuse and re-read`, never "replace anyway").
  Anchored edits are immune to a sibling's concurrent change elsewhere in the file, whereas any
  whole-file write — from a clone, a scratch file, or your editor's save — silently reverts every line
  you had not seen. Do it in one script so a partial application is impossible.
- **With a master copy and a published copy, the ORDER is edit → push to the master → publish.** A
  sync/publish command reads the *master* and overwrites the derived copies, so running it after
  editing only the local checkout silently reverts your work while reporting success. Read the sync
  tool's source to learn which side it treats as the master, put your edit there first, then run it
  and re-run its `check` verb to prove the copies agree (most such tools also have a `capture`
  direction for an edit made on the derived copy by mistake). Pair every new sibling document with
  the reference the corpus's own checker requires — a plan file beside the entry doc that the entry
  doc never names is reported as unreferenced, so add the name in the same pass.
- **A decision that replaces a named tool or vendor invalidates prose far beyond the docs
  directory.** Grep the **whole tree**, not `*.md`: customer-visible copy usually lives in a
  component or page file the docs describe second-hand (`web/Components/Pages/*.razor`) or in a
  template under a lead-magnet/assets folder. Then load the **rendered** page and grep it too — the
  live surface is the authoritative statement, and a repo-only sweep will report "docs updated"
  while the site still names the old vendor.
- **Classify every hit before editing it, by exposure.** Internal working documents (scope,
  onboarding SOP, architecture notes) get corrected in the same pass as the corpus. **Public copy,
  sales positioning and contract/agreement templates are the owner's wording to approve** — report
  them with `file:line` and leave them alone. Note separately that editing a page the product
  renders is a *deploy* on any repo whose workflow watches that path, so it needs a go-ahead on top
  of the wording call.

## Pitfalls

- **A refusal is a symptom, not a verdict — check retrieval AND generation before believing the
  corpus lacks the answer.** "It isn't in the knowledge base" can come from four different faults:
  the passage really is absent; vector search is silently dead so the answer path was handed
  keyword-only context; the generator timed out and returned nothing; or the passage was retrieved
  but *clipped*. When a user reports misses for things the corpus holds, test the retrieval leg
  first (`/search?mode=semantic` must return passages **and carry no `note`**), then the generation
  leg, then the passage the question needs — in that order. Answering from the top of this list is
  how a service stays broken while everyone blames the corpus.
- **A chat-only shim must not serve the embed route.** Routing the answer model through a proxy is
  fine, but if the same base URL is used for query embeddings, `/api/embed` hits the shim, 404s, and
  **semantic search dies silently** while hybrid quietly degrades to keyword-only. Give the search
  service two bases — one for `/api/chat`, one for `/api/embed` — and default the embed base to the
  box that actually holds the embedding model.
- **A snippet is not context.** Search snippets are windows centred on a matched term; feeding them
  to the answer model can clip the very sentence that answers the question, so the model refuses (or
  guesses — a confidently wrong answer from a clipped fragment) on a passage that does contain it.
  Feed whole passages for the top hits. Keep lower-ranked hits as snippets on purpose when a small
  CPU fallback model is in the chain: sending everything whole pushed generation past its timeout
  and turned an answer into an error.
- **A timeout must not open the circuit breaker unless the remote is actually down.** A slow
  reasoning model that is up will keep answering, so skipping it for the next N seconds routes the
  *following* question to the weaker fallback — and both legs then fail, returning an error for a
  question the corpus answers. Trip the breaker on unreachable/HTTP failures, not on timeouts, and
  size the ladder's budgets so the sum of every leg fits inside EVERY hop's timeout; widening the
  hops is usually the right answer, since shrinking the legs to fit an old ceiling starves the last
  tier of the turn it exists to provide.
- **Cap the generation budget with care on a reasoning model.** A thinking model spends its token
  budget on reasoning before emitting content, so a tight cap yields *thinking-only* output with an
  empty answer (surface the reasoning with a note rather than returning blank), and disabling
  thinking is not portable — a shim may ignore the flag entirely. Measure the model's real latency on
  a *full-size* prompt: latency on a trivial prompt says nothing about a 5 K-char context.
- **Vector search always returns results.** A nonsense query still scores above a
  loose threshold. When testing "did deleting a document work", check **keyword**
  mode or the DB directly — hybrid will show a spurious semantic hit and look like a
  stale index.
- **Embedding latency dominates indexing.** Budget roughly 0.2–0.3 s per chunk for a
  small local embedding model on CPU; that is the whole reason incremental reindex
  exists.
- **Reachability is separate from health.** If `kb.py` cannot connect, suspect the address
  or this engine's network before the corpus — `kb.py health` on the service box would
  still say ok. Check `$KB_SEARCH_URL` first, then the service's bind address and
  firewall. A service listening only on its own loopback is not reachable from here.
- **The index being healthy is not the corpus being right.** `/health` reports counts,
  not correctness; spot-check the markdown.
- **A `writable` flag must mean "writable NOW", not "writable in principle".** A field
  computed only from the path guard will advertise writability through a read-only
  edge or while the kill switch is off, and the UI will render edit controls that can
  never succeed. Fold the kill switch and the edge veto into that field, and expose
  path eligibility under a separate name so a refusal is still explainable.
- **A path guard will reject your own test fixtures.** Requiring a leading alphanumeric
  (a sane default) means `_draft.md` and `.notes.md` are refused — so a naive suite
  fails wholesale *at the validation step* and looks like a broken guard. Name fixtures
  so they satisfy the guard, and when every case in a class fails identically, suspect
  the fixture before the logic.

## The instance this skill talks to

The organisation's KB is a service on the network, and this skill reaches it over HTTP —
nothing here reads the corpus from disk. Two things follow from that:

- **Where it is, is configuration** (`$KB_SEARCH_URL`, carried by the engine's unit), so
  nobody has to remember an address and nothing breaks silently on the move to AWS.
- **Its own documentation is the live source.** Endpoints, paths, retrieval width and the
  roadmap change; a copy inside this skill would not. Before relying on any of it, read it
  through the service:

      run_skill_script  skill: "knowledge-base-service", script: "kb.py",
                        args: "doc operations/knowledge-base-service.md"
                        args: "map"      # the corpus's own map of itself

Building and operating the service — index design, the tier ladder behind `/ask`,
backups, cold-start — is `references/building-the-kb-service.md`, and is not a run's
business.

## References

- `references/writable-corpus-guardrails.md` — the rules for writing into the corpus.
- `references/building-the-kb-service.md` — running the service: reliability ladder,
  index design, the HTTP surface, writing to the corpus, history and out-of-band edits,
  cold-start assessment, the demo playbook, and this instance.
- `references/answer-path-model-tiers.md` — the generation ladder behind `/ask`: tiers,
  budgets, and why it is slow. Operating material, not needed to read the corpus.
