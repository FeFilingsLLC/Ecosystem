---
name: project-board
description: Use when project board cards must be listed, created, edited, moved or split. One CLI, one call per action; ids are numbers.
tags: projects, kanban, api, planning
---

# Project Board

Boards hold columns; columns hold cards. The board is a service (`esprojects`), and `BOARD_URL` in this
stack already points at it.

**Use the bundled CLI.** Do not hand-roll `curl`: the board's list endpoints return top-level JSON
arrays, mutations need a CSRF header, and the token must never appear in a command line.

```
CLI=/rt/appData/skills/project-board/scripts/board.py
```

## The one command to remember

```
python3 $CLI board main
```

Prints every column and every card, with ids, in one call:

```
board 'main': 4 column(s), 7 card(s)

[1] Todo (3 cards)
    #4    (unassigned)   Fix the login redirect
    #5    (worker)       Import the old contacts
```

`#4` is the card id. Column names are used wherever a column is asked for.

## One command per change

| Goal | Command |
|---|---|
| read one card | `python3 $CLI card 12 --events 5` |
| create | `python3 $CLI create --column Todo --title "Fix X" --description "Why and what"` |
| change the title | `python3 $CLI edit 12 --title "Better title"` |
| change the body | `python3 $CLI edit 12 --description-file /tmp/body.md` |
| move | `python3 $CLI move 12 "In Progress"` |
| assign | `python3 $CLI assign 12 worker` |
| split a card | `python3 $CLI break 12 --into "part one" "part two" --park Blocked` |
| add a note | `python3 $CLI note 12 "What I did"` |
| archive | `python3 $CLI archive 12` |

`edit` changes only what you name; everything else on the card is preserved.

`break` creates one card per part **in the same column**, links each back to the parent in its
description, and notes the split on the parent. `--park Blocked` also moves the parent out of the way.

## Several changes in one call

When you already know the whole sequence, write it once:

```json
[{"op": "create", "column": "Todo", "title": "Step 1", "description": "..."},
 {"op": "move", "id": 12, "column": "Done"},
 {"op": "edit", "id": 12, "description": "new body"},
 {"op": "note", "id": 12, "text": "checked"},
 {"op": "break", "id": 12, "into": ["a", "b"]}]
```

```
python3 $CLI apply ops.json --dry-run     # says what would happen, changes nothing
python3 $CLI apply ops.json               # runs it in order
```

Ops run in order and stop at the first refusal, naming which op failed and confirming that the ones
before it were applied.

## When a command refuses

Every refusal names the fix. Read it and do that, instead of retrying:

- `no column named 'Doing' on board 'main'. Columns: 'Todo', 'In Progress', 'Done'` → use one of those.
- `the card changed since it was read (409)` → `card 12` again, then repeat the change.
- `not found …` → `board main` to see what exists.
- `cannot read the board token` → the token is regenerated when a stack is reseeded; do not guess it.

## Rules

- One command per intent; `board main` before you plan.
- Cards are archived, never deleted.
- `--json` on any command prints the raw response.
- `BOARD_ACTOR` names you in the card's history; the stack sets a default.
