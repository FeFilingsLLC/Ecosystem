---
name: api-surface-diff
description: Use when a frontend or client must be matched against a backend, or an old backend against its replacement. Lists and diffs HTTP routes.
tags: repositories, migration, api, diff
---

# API surface, and the diff between two

The migration question is not "is this code different" — it is **which endpoints have no counterpart**.
Answer it from route declarations, not by reading every file.

```
S=/rt/appData/skills/api-surface-diff/scripts
python3 $S/surface.py /home/agent/repos/<name>            # what this tree declares
python3 $S/surface.py --diff <old> <new>                   # matched / missing / added
```

Output is `METHOD /normalised/path  file:line`, where `/users/{id}`, `/users/<int:id>` and
`/users/:id` are all `/users/{param}` — the same endpoint spelled three ways.

## Reading the diff

| Section | Means |
|---|---|
| `MATCHED` | present in both — still check the payload shape, which this cannot see |
| `MISSING` | the old backend declares it, the new one does not: **work, or a deliberate retirement** |
| `ADDED` | new-only: a decision, or a route this scan missed |

⚠️ **A MISSING row is a question, not a task.** Put it on a card with the method, path and the old
file:line, and let a person say whether it was retired on purpose. An agent that deletes or re-creates
endpoints on its own judgement is how a migration loses a feature nobody remembered.

## What this cannot see

- routes built at run time (a table, a loop, a config file);
- payload shapes, status codes, auth rules, pagination;
- anything behind a generated client.

Say so in the write-up. A partial list presented as complete is worse than no list.

## Writing it up

```
kb_write.py infrastructure/<migration>-api-diff.md --content-file /tmp/diff.md --section "Routes"
```

Then one card per MISSING row that a person has confirmed, on the board the migration lives on.
