---
name: repo-inventory
description: Use when a repository must be understood before any work starts. One scan gives its languages, build, entry points and size.
tags: repositories, analysis, migration, inventory
---

# Repository inventory

A checkout lands at `/home/agent/repos/<name>` (read-write: clone, build and branch there).

```
S=/rt/appData/skills/repo-inventory/scripts
python3 $S/inventory.py /home/agent/repos/<name>
```

One page, no reading of every file:

```
210 file(s), 0.7 MB
languages      JavaScript 142 · HTML 8 · Markdown 4
builds with    package.json
entry points   web bootstrap  index.js
biggest        lib/router/index.js  119 KB
declared HTTP routes: 19   (api-surface-diff lists them)
```

## What to do with it

1. Run the scan — do not open files one at a time to find out what a repository is.
2. Read the **entry points** and the **biggest files**. That is where behaviour lives; the rest is
   usually glue.
3. If the repo declares HTTP routes, run `api-surface-diff` next — that is the migration question.
4. Write it up as one KB page per repository, under `products/` or `infrastructure/`:

```
kb_write.py products/<repo>-inventory.md --content-file /tmp/page.md --section "Inventory"
```

A page that says "the entry point is `index.js` and 19 routes are declared in `lib/`" saves the next
run from discovering it again.

## Rules

- The scan is mechanical: it names what exists, not what matters. Say which is which.
- Never present the file list as an analysis. Name the entry points, the route count and the three
  files worth reading first.
