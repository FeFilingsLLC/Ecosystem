---
name: harness-selfcheck
description: How to check the health of this agent harness and read the numbers. Use when asked whether the harness, its sessions or its skills are healthy, or why a thread is not running.
tags: engine, operations, harness
---

# Harness self check

A procedure for answering "is the harness healthy?" without guessing. Every number
below comes from the engine's own app data, so the answer describes the engine you
are running on rather than the stack in general.

## What to look at

1. **Sessions by state.** A healthy engine has sessions in `Completed` and `Stopped`.
   A run of `Failed` sessions pointing at the LLM proxy is a model or timeout problem,
   not an engine problem. Any session stuck at `Running` with no new events for longer
   than the slowest step you expect is a thread that should have ended — check
   `MAXCONCURRENTOPERATIONS`, because a leaked thread holds one of those slots.
2. **`Interrupted` sessions.** These are written at startup for any session still
   marked `Running` when the process stopped. One or two after a deploy is normal. A
   steady trickle means the engine is being restarted or killed mid-run.
3. **Skills.** The count should match what the image ships. A skill listed as broken is
   almost always a directory that arrived without its `SKILL.md`.
4. **Disk.** Session files are small but unbounded in count. Past `SESSIONRETENTION`
   they are pruned at startup, so a session directory at the limit means the retention
   value is too high for the traffic, not that pruning is broken.

## Running the check

`run_skill_script` with `skill: harness-selfcheck`, `script: report.sh`. An optional
single argument overrides the app data directory (default `/rt/appData`).

Read the output as a description of the engine, not a pass/fail test: the script
reports what it finds and never decides for you what counts as healthy.

## When it disagrees with the console

The script reads the filesystem; the console reads the same files through the engine's
RPCs. If they disagree, the engine's in-memory view is stale — restart the engine and
re-read, because a session stuck in memory will be marked `Interrupted` at startup and
the mismatch tells you that is what happened.
