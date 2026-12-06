---
name: knowledge-base-service
description: Use when a document must be found, read, written or appended in the knowledge base. One CLI per action; search results cite path:line.
tags: knowledge-base, search, citations, writing
---

# Knowledge base

The corpus is Markdown under `/kb`; the service indexes it and answers search. This stack already
points at it (`KB_SEARCH_URL` / `KB_URL`), so no address is needed.

Two scripts, both in this skill's `scripts/` directory:

| script | does |
|---|---|
| `kb.py` | read: `list`, `get`, `search`, `ask`, `map` |
| `kb_write.py` | write: create, replace, `append`, `history`, `revert` |

```
S=/rt/appData/skills/knowledge-base-service/scripts
```

## Read

```
python3 $S/kb.py list                        # what exists: folders, titles, sizes
python3 $S/kb.py list --dir operations       # one folder
python3 $S/kb.py get operations/triage.md    # one document, whole
python3 $S/kb.py search gross commission     # ranked passages, cited path:line
python3 $S/kb.py map                         # the corpus's own index page
```

`search` is the fast path to a cited answer. `ask` runs a model and is slow — inside a run it can
exceed the script budget, so prefer `search`.

**Never guess a path.** `list` first, then `get`.

## Write

```
python3 $S/kb_write.py operations/how-we-triage.md --content-file /tmp/page.md --message "why"
python3 $S/kb_write.py operations/how-we-triage.md --append-file /tmp/section.md --section "Escalation"
python3 $S/kb_write.py operations/how-we-triage.md --append "One paragraph." --section "Note"
```

A write needs four things, and every refusal names the one in the way:

1. the service's write gate (`KB_WRITE_ENABLED`) — `kb_write.py --capabilities` says;
2. the CSRF header and `Content-Type` — this tool always sets them;
3. a path under `company/`, `infrastructure/`, `operations/` or `products/` — `--dirs` lists them;
4. the sha of the version you read. Omit `--base` and the tool takes the live sha for you; a stale one
   is refused (409) rather than overwriting somebody else's edit.

⚠️ **Append, don't rewrite.** A model that rewrites a whole page to add a paragraph loses the rest of
it. `--append` reads the page, adds one section at the end, and writes it back with the sha it just read.

The reply is `200 {"ok":true,"sha":…,"commit":…}`. Record it: it is the version you can revert to.

## Undo

```
python3 $S/kb_write.py operations/triage.md --history       # what changed, newest first
python3 $S/kb_write.py operations/triage.md --revert <sha>  # go back to that version
python3 $S/kb_write.py --recent 10                          # across the corpus
```

## Rules

- Cite `path:line`. A page nobody can find is not a page that happened.
- One command per intent; read what it printed before the next.
- `--json` is not needed: every command already prints one line per object.
