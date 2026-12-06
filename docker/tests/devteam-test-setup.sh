#!/bin/bash
# ============================================================
# The orchestration test: does the shipped stack actually do the job?
#
#   bash tests/devteam-test-setup.sh          set the board and the repos up (safe to re-run)
#   bash tests/devteam-test-setup.sh --burn   ...and start the burn
#   bash tests/devteam-verify.sh              check it afterwards, PASS/FAIL per criterion
#
# Run from an installation directory (the one with docker-compose.yml) on the host that runs the stack.
#
# What it sets up, and why each part is there:
#   two REAL repositories with a real client/server relationship - the canonical RealWorld client and
#   server - because "migrate a frontend onto a new backend" is the actual job, and a synthetic repo
#   would let the agents succeed at something nobody has to do.
#
#   four deliberately COARSE cards. A card an engineer can pick up and finish tests nothing: the point
#   is to watch the CTO break a goal down, order it, and hand it out.
#
# The burn is started with the CTO as orchestrator, the engineers as assignees, and Review+Done as the
# completed columns (the engineers move finished work to Review for a person to look at).
# ============================================================
set -uo pipefail

START_BURN=0
[ "${1:-}" = "--burn" ] && START_BURN=1

INSTALL="${INSTALL:-$PWD}"
cd "$INSTALL" || { echo "run this from the installation directory" >&2; exit 2; }
[ -f docker-compose.yml ] || { echo "$INSTALL has no docker-compose.yml" >&2; exit 2; }

E="docker exec -u 10001 ecoscratch-esengine"
B="docker exec -e BOARD_ACTOR=cto ecoscratch-esengine python3 /rt/appData/skills/project-board/scripts/board.py"
BOARD=modernization

echo "== the two repositories the work is about"
$E sh -c 'cd /home/agent/repos || exit 1
for repo in legacy-client new-backend; do
    if [ -d "$repo/.git" ]; then echo "   $repo — already here"; continue; fi
    case "$repo" in
        legacy-client) url=https://github.com/gothinkster/react-redux-realworld-example-app ;;
        new-backend)   url=https://github.com/gothinkster/node-express-realworld-example-app ;;
    esac
    git clone -q --depth 1 "$url" "$repo" && echo "   $repo — cloned"
done
ls -d /home/agent/repos/*/ | tr "\n" " "; echo'

echo
echo "== the board"
$B new "$BOARD" --columns "Backlog,Doing,Review,Blocked,Done" 2>/dev/null || true
$B board "$BOARD"

echo
echo "== four goals that need breaking down"
# ⚠️ Count CARDS, not lines: `cards` prints "no cards match" on an empty board, and a line count
# then reads that sentence as one card and skips the setup.
existing=$($B --json cards --board "$BOARD" 2>/dev/null | python3 -c "import json,sys; print(len(json.load(sys.stdin)))" 2>/dev/null || echo 0)

if [ "$existing" -gt 0 ]; then
    echo "   $existing card(s) already on the board — leaving them alone"
else
    $B create --board "$BOARD" --column Backlog --title "Analyze the legacy client and the new backend" \
       --description "DONE-WHEN: the knowledge base holds one page per repository (products/legacy-client.md and products/new-backend.md) naming its entry points and build, and infrastructure/api-diff.md lists the backend's HTTP routes with the ones the client calls matched against them."

    $B create --board "$BOARD" --column Backlog --title "Plan the reintegration of the client onto the new backend" \
       --description "DONE-WHEN: the knowledge base holds one decision page that says how the client will talk to the backend, and the plan exists as ordered cards on this board with an assignee each. Do not write the code in this card."

    $B create --board "$BOARD" --column Backlog --title "Create the new frontend repository and its pipeline" \
       --description "DONE-WHEN: /home/agent/repos/new-frontend is a git repository with at least one commit, a README saying what it is and how to run it, a package manifest, and a CI pipeline file that builds it. It must not be a copy of the old client."

    $B create --board "$BOARD" --column Backlog --title "Implement the first migrated screen against the new API" \
       --description "DONE-WHEN: the new frontend has one working screen that calls a real endpoint of the new backend, with a test that exercises it, and a note on this card showing the command you ran and what it printed."

    echo "   4 goal card(s) created"
fi

echo
if [ $START_BURN -eq 1 ]; then
    TOKEN=$(docker exec ecoscratch-esengine cat /rt/appData/projects/token)

    COLS=$($B --json columns --board "$BOARD")
    ids_for() {
        python3 -c "import json,sys; want=sys.argv[1].split(','); print(','.join(str(c['id']) for c in json.loads(sys.stdin.read()) if c['name'] in want))" "$1" <<<"$COLS"
    }

    PENDING=$(ids_for "Backlog,Doing")
    DONE=$(ids_for "Review,Done")
    BLOCKED=$(ids_for "Blocked")

    echo "== starting the burn (cto orchestrates; pending=[$PENDING] done=[$DONE] blocked=[$BLOCKED])"
    docker exec ecoscratch-esengine curl -s -X POST "http://esprojects:59796/api/v1/boards/$BOARD/burn" \
        --oauth2-bearer "$TOKEN" -H "X-Board-Request: 1" -H "Content-Type: application/json" \
        -d "{\"orchestratorAgentId\":\"cto\",\"pendingColumnIds\":[$PENDING],\"doneColumnIds\":[$DONE],\"blockedColumnId\":$BLOCKED}" | head -c 300
    echo
else
    echo "board ready. Start the burn with:  bash tests/devteam-test-setup.sh --burn"
fi
