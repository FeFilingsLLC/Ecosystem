---
name: project-board
description: Use when project board cards must be listed, created, edited, moved or split. One CLI, one call per action; ids are numbers.
tags: projects, kanban, api, planning
---

# Project Board

Boards hold columns; columns hold cards. The board is a service (`esprojects`); a plain agent shell may
need to set `BOARD_URL`.

**Use the bundled CLI.** Do not hand-roll `curl`: list endpoints return top-level JSON arrays, mutations
need a CSRF header, and the token must never appear in a command line.

```sh
export BOARD_URL=http://esprojects:59796/api/v1  # if a plain shell has not set it
CLI=/rt/appData/skills/project-board/scripts/board.py
```

## The one command to remember

```sh
python3 $CLI board Ecosystem
```

Prints every column and card with ids and full titles (output abbreviated from a real run):

```
board 'Ecosystem': 3 column(s), 39 card(s)

[4] TODO (2 cards)
    #63   (cto)          standard   Board CLI: show tier, category and engine in the one-call listing and stop clipping titles
    #57   (cto)          standard   Cut a new tag (v0.1.21)
...
[5] Completed (35 cards)
    #24   (unassigned)   -          QUESTION (no work until answered) - which connection generates images, and who may spend on one?
...
[6] Blocked (2 cards)
    #52   (software-3)   standard   Project board UI: replace every glyph-only button with a labelled control and remove the glyph buttons
    #55   (software-3)   standard   Project board UI: manage categories in the console (create, recolour, archive)
```

Every card shows its tier, or `-` when no tier is set. An engine id appears only when it differs from
the service's default engine; blank and default-engine cards add no engine text. Categories are shown
as comma-joined names, never ids, and the category column disappears when no card has a resolved name.
Use `python3 $CLI board Ecosystem --all` to include archived cards in their columns and mark them
`(archived)`; `--json` uses the same archived-inclusive fetch.

With no slug, exactly one non-archived board is selected automatically. If there are several, the CLI
names them and refuses; this stack therefore needs `Aquarium` or `Ecosystem`. The same rule applies to
`--board` on `columns`, `cards`, `create`, `move`, `break`, `apply` and `delete-column`. An explicit slug
is always used unchanged. `#58` is a card id; column names are used wherever a column is asked for.

## Multi-word text from the harness

The harness runner's `args` is **whitespace-split** and **cannot carry quoted spaces**: it honours no shell
quoting. For example, `--title "Fix X"` arrives as separate tokens. Do not fight quoting: put the text in
the tool's `input` and read it from stdin. These calls run verbatim from `run_skill_script`:

```python
run_skill_script(skill="project-board", script="board.py", args="create --board Ecosystem --column TODO --title-file -", input="Fix the multi-word title")
run_skill_script(skill="project-board", script="board.py", args="edit 59 --title-file -", input="A better multi-word title")
```

`--title-file FILE` also reads a file literally; use `-` for stdin. Give `--title` or `--title-file`, not
both. For batches, JSON strings preserve spaces without any argv quoting:

```python
run_skill_script(skill="project-board", script="board.py", args="apply -", input='[{"op":"create","board":"Ecosystem","column":"TODO","title":"Fix the multi-word title"}]')
```

## Read and change

```sh
python3 $CLI boards
python3 $CLI columns --board Ecosystem
python3 $CLI cards --board Ecosystem --column TODO
python3 $CLI card 58 --events 2
python3 $CLI agents
python3 $CLI boards --json                 # --json works on every command
```

For writes, set `BOARD` to your board and `CARD` to a card id returned by `create`. This stack's column
names are `TODO`, `Completed` and `Blocked`; agent ids come from `agents` (for example `software-1`).
The same default-board rule applies to `categories` and the `category-*` verbs. On `edit`, `--board` is
used to resolve `--category`; a category-free edit remains card-only. Never practise writes on a live
board: run `python3 $CLI new scratch --columns "TODO,Completed,Blocked"` first.
The quoted commands below are for a plain shell, not the whitespace-splitting harness runner:

| Goal | Command |
|---|---|
| create | `python3 $CLI create --board "$BOARD" --column TODO --title "Fix X" --description "Why and what"` |
| create with categories | `python3 $CLI create --board "$BOARD" --column TODO --title "Fix X" --category Bug --category 2` |
| change the title | `python3 $CLI edit "$CARD" --title "Better title"` |
| replace categories | `python3 $CLI edit "$CARD" --board "$BOARD" --category Bug --category Docs` |
| clear categories | `python3 $CLI edit "$CARD" --board "$BOARD" --category none` |
| change the body | `python3 $CLI edit "$CARD" --description-file /tmp/body.md` |
| move | `python3 $CLI move "$CARD" Completed --board "$BOARD"` |
| assign | `python3 $CLI assign "$CARD" software-1` |
| split a card | `python3 $CLI break "$CARD" --board "$BOARD" --into "part one" "part two" --park Blocked` |
| add a note | `python3 $CLI note "$CARD" "What I did"` |
| archive | `python3 $CLI archive "$CARD"` |

`edit` changes only what you name; everything else on the card is preserved. In particular, an edit that
does not mention categories leaves the card's category set alone. Naming `--category` **replaces the
whole set**, not just one entry; repeat the flag for several names or numeric ids. `--category none`
(or `clear`) sends an empty set. Unknown names and ids are refused with the board's category names.
Plain `create` keeps its original empty category set; `--category` opts into a set.

`break` creates one card per part **in the same column**, links each back to the parent in its
description, and notes the split on the parent. Parts inherit the parent's tier unless `--tier` names
another; apply `break` follows the same rule and accepts an optional `"tier"` override. `--park Blocked`
also moves the parent out of the way.

## Categories

```sh
python3 $CLI categories --board "$BOARD"           # live categories, one per line
python3 $CLI categories --board "$BOARD" --all     # include archived
python3 $CLI categories --board "$BOARD" --json
python3 $CLI category-create --board "$BOARD" --name Bug --colour red
python3 $CLI category-edit 1 --board "$BOARD" --name Defect --colour orange
python3 $CLI category-archive 1 --board "$BOARD"
python3 $CLI category-restore 1 --board "$BOARD"
```

`category-edit` sends both name and colour, preserving the stored value for the one not named. Edit,
archive and restore first read the stored category (including archived rows) and send its current
version in `If-Match`. The service refuses to archive a category still used by a live card; remove it
from those cards first. Every verb supports `--json`.

## Several changes in one call

When you already know the whole sequence, write it once:

```json
[{"op": "create", "board": "scratch", "column": "TODO", "title": "Step 1", "description": "..."},
 {"op": "create", "board": "scratch", "column": "TODO", "title": "Step 2", "assignee": "software-1"}]
```

```sh
python3 $CLI apply ops.json --board "$BOARD" --dry-run  # says what would happen, changes nothing
python3 $CLI apply ops.json --board "$BOARD"            # runs it in order
```

### Retries: every create carries an Idempotency-Key

`create` (and every `create` op, and each part of a `break`) always sends an `Idempotency-Key` header.
The key is a hash of the board slug + column id + normalised title + actor, so the same logical create
always derives the same key in any process. The board stores that key with the card it makes and, when
the key comes back, returns the card it already made instead of making a second one.

The consequence: **re-running the same ops file creates each card once and reports the cards that were
already there** —

```
op 1 create 'Step 1': card 41
op 1 create 'Step 1': card 41 (already existed)     <- the second run
```

`--dry-run` prints the key it would derive and still writes nothing.

The trade, stated plainly: two genuinely DISTINCT cards with the SAME title, in the SAME column, by the
SAME actor now collapse into one card. That is the price of retry safety. When you mean the second one,
override the key — `--idempotency K` on `create`, or `"idempotency": "K"` on a create op — and an
explicit key always wins over the derived one. Parts of a `break` are keyed by their position as well as
their title, so equal part titles in one split stay separate cards.

An op's own `"board"` wins over `--board`; otherwise the command default is resolved once per batch.
`--dry-run` validates every op as the real run would (columns, cards, tier, named assignee and
categories); a passing rehearsal means the real run will not refuse for those reasons, though
server-side failures are still possible. Category lookups are cached per board for the batch.

Ops run in order and stop at the first refusal, naming which op failed and confirming that the ones
before it were applied.

Create and edit accept either `"categoryIds": [1,2]` or names such as
`"categories": ["Bug","Docs"]`; give one key, not both. Both replace the complete set, and `[]`
clears it. **Present or absent matters:** an edit with neither key leaves the existing set alone,
and unrelated title/tier edits re-send the stored ids so they are not wiped. Create without either
key keeps the CLI's original empty-set default. Unknown ids or names are refused during `--dry-run`
with the board's category names. Numeric ids can still be sent if the lookup endpoint is unavailable;
name resolution cannot be guessed in that case.

```json
[{"op":"create","board":"scratch","column":"TODO","title":"Step 1","categories":["Bug","Docs"]},
 {"op":"edit","id":58,"board":"scratch","tier":"design"},
 {"op":"edit","id":58,"board":"scratch","categoryIds":[]}]
```

## When a command refuses

Every refusal names the fix. Read it and do that, instead of retrying:

- `this stack has 2 boards: Aquarium, Ecosystem. Name one: board.py board <slug>` → name a slug.
- `no column named 'Doing' on board 'Ecosystem'` → use `TODO`, `Completed` or `Blocked`.
- `the board refused as a conflict (409)` → `card "$CARD"` again, then repeat the change.
- `not found …` → `board Ecosystem` to see what exists.
- `cannot reach the board at …` → set `BOARD_URL=http://esprojects:59796/api/v1` in a plain shell.

## Rules

- One command per intent; `board Ecosystem` (or your board's slug) before you plan.
- Cards are archived, never deleted.
- `--json` on any command prints the raw response.
- `BOARD_ACTOR` names you in the card's history; the stack sets a default.
