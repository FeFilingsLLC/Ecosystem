#!/bin/sh
# Report the local health of an agent harness engine.
#
# Read-only. Reads the engine's app data and prints counts, so the answer
# describes the engine this runs on. Nothing here needs elevated privileges.
#
# usage: report.sh [app-data-directory]     (default /rt/appData)

APPDATA="${1:-/rt/appData}"

echo "Harness self check"
echo "  app data: ${APPDATA}"
echo "  when:     $(date -u '+%Y-%m-%d %H:%M:%SZ')"
echo

if [ ! -d "$APPDATA" ]; then
    echo "App data directory not found: ${APPDATA}"
    echo "Pass the correct directory as the first argument."
    exit 1
fi

# ---- sessions ---------------------------------------------------------------
echo "Sessions"

python3 - "$APPDATA/sessions" <<'PY'
import glob, json, os, sys, collections

directory = sys.argv[1]

if not os.path.isdir(directory):
    print("  (no sessions directory yet)")
    raise SystemExit(0)

files = glob.glob(os.path.join(directory, "*.json"))
counts = collections.Counter()
newest = None
stuck = []

for path in files:
    try:
        with open(path) as handle:
            data = json.load(handle)
    except Exception:
        counts["unreadable"] += 1
        continue

    state = data.get("state", "?")
    counts[state] += 1

    start = (data.get("starttime") or {}).get("unixtime") or 0
    if newest is None or start > newest:
        newest = start

    if state == "Running":
        stuck.append(os.path.basename(path)[:8])

for state in ("Running", "Completed", "Failed", "Stopped", "Interrupted", "unreadable"):
    if counts.get(state):
        print(f"  {state:<12} {counts[state]}")

if not files:
    print("  none yet")

if stuck:
    print(f"  long-running: {', '.join(stuck)} — verify these are still progressing")
PY

echo

# ---- skills -----------------------------------------------------------------
echo "Skills"

SKILLS="$APPDATA/skills"

if [ -d "$SKILLS" ]; then
    total=0
    broken=0

    for dir in "$SKILLS"/*/; do
        [ -d "$dir" ] || continue
        total=$((total + 1))

        if [ ! -f "${dir}SKILL.md" ]; then
            broken=$((broken + 1))
            echo "  broken: $(basename "$dir") — no SKILL.md"
        fi
    done

    echo "  ${total} skill(s), ${broken} broken"

    scripts=$(find "$SKILLS" -path '*/scripts/*' -type f 2>/dev/null | wc -l | tr -d ' ')
    echo "  ${scripts} script(s) shipped"
else
    echo "  (no skills directory yet)"
fi

echo

# ---- agents -----------------------------------------------------------------
echo "Agents"

AGENTS="$APPDATA/agents.json"

if [ -f "$AGENTS" ]; then
    python3 - "$AGENTS" <<'PY'
import json, sys

try:
    with open(sys.argv[1]) as handle:
        data = json.load(handle)
except Exception as exc:
    print(f"  agents.json is unreadable: {exc}")
    raise SystemExit(0)

agents = data.get("agents", [])

if not agents:
    print("  none defined")
    raise SystemExit(0)

for agent in agents:
    pinned = agent.get("skillIds") or agent.get("skill_ids") or []
    connections = agent.get("llmProxy") or agent.get("llm_proxy") or []
    suffix = f", skills: {', '.join(pinned)}" if pinned else ""
    print(f"  {agent.get('id')}: {len(connections)} connection(s){suffix}")
PY
else
    echo "  (no agents.json)"
fi

echo

# ---- disk -------------------------------------------------------------------
echo "Disk"

du -sh "$APPDATA" 2>/dev/null | sed 's/^/  app data: /'
df -h "$APPDATA" 2>/dev/null | tail -1 | awk '{print "  filesystem: " $4 " free of " $2}'

echo
echo "Done. This describes the engine it ran on; it makes no judgement about healthy."
