# The orchestration test

One question: **will the delivered stack take four goals and get actual work out of a team of agents,
without a person driving each card?**

It mirrors the workflow the owner actually runs at work — stand the stack up, point the proxy at a
local model and a larger cloud model, copy the repositories in, create the dev team, put goals on a
board, press Burn Down.

## What it needs in place

| Thing | What it is here |
|---|---|
| a roster | `coordinator, cto, lead, architect, software-1..3` (shipped in the seed) |
| two models | the planners (cto/lead/architect) on the larger one, the engineers on the local one |
| repositories | `/home/agent/repos/legacy-client` and `/home/agent/repos/new-backend`, cloned by the setup script from the two halves of the RealWorld example — a real client and a real server with a real contract between them |
| a board | `modernization`, columns `Backlog, Doing, Review, Blocked, Done` |
| four goals | analysis, reintegration plan, new repository + pipeline, first migrated screen |

Deliberately **coarse** goals: a card an engineer can pick up and finish tests nothing. The point is to
watch the CTO turn a goal into cards that an engineer *can* pick up.

## Run it

```bash
bash tests/devteam-test-setup.sh            # board, repos, four goals — safe to re-run
bash tests/devteam-test-setup.sh --burn     # ...and start the burn with the CTO as orchestrator
python3 tests/devteam-verify.py             # PASS/FAIL per criterion, afterwards
```

The burn is started with `pending=[Backlog,Doing]`, `done=[Review,Done]`, `blocked=Blocked`, so an
engineer moving finished work to **Review** counts as finished — a person still looks at it.

## What should happen

1. **Plan turn** — the CTO reads the board, the KB and the repositories, breaks each goal into cards
   with a DONE-WHEN, assigns each to an engineer, orders them by dependency, and notes the plan.
2. **Card runs** — one card at a time, launched with its own assignee: analysis writes KB pages, the
   architect writes the decision page, an engineer creates `new-frontend` (git repo, manifest, README,
   pipeline) and implements one screen against the backend.
3. **End** — the burn reports `completed=N, parked=M`; a card that cannot be finished is **parked**
   with a reason rather than abandoned, and repeated failures trip the wire and stop the burn.

## The criteria (what `devteam-verify.py` checks)

| Criterion | Why it matters |
|---|---|
| the board has its five columns | the burn is told which columns mean what; wrong ids burn the wrong set |
| ≥ 8 cards exist | the CTO broke four goals down instead of handing them on |
| nothing left in Backlog/Doing | no card was quietly dropped |
| ≥ 4 cards in Review/Done | work actually finished |
| every Blocked card says why | a parked card with a reason is useful; a silent one is not |
| ≥ 2 pages under `products/` | the repositories were analysed and written up |
| a page under `infrastructure/` | the API surface was diffed |
| `new-frontend` is a git repo with commits, a README, a manifest, a CI file | the new repository is real, not a stub |
| the burn finished (`completed`/`idle`/`stopped`, not failed) | the orchestration terminated on its own |
| ≥ 3 cards carry a substantial note | evidence: what was run, what it printed |

Any criterion can fail and still leave the stack healthy — that is the difference between "the harness
works" and "the agents did the job", and this test is about the second one.

## Cost and time

With the planners on a hosted model and the engineers on a local 27B at ~2 tokens/s, expect **hours**,
not minutes. The burn is resumable in the sense that it is one card at a time: stop it, fix what a card
revealed, start it again. `POST /api/v1/boards/modernization/burns/{id}/stop` (or the Stop button) ends
it cleanly, and a board-service restart marks the burn `Interrupted` rather than losing it.
