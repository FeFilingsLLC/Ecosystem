#!/usr/bin/env python3
"""Check the orchestration test: did the stack actually do the job?

    python3 tests/devteam-verify.py            from the installation directory

Every line is a criterion with PASS or FAIL and the evidence it was judged on. Exit code 1 if anything
failed, so it can gate a hand-over.

The criteria are deliberately about ARTEFACTS, not about enthusiasm: a card that says "done" with no
page, no repository and no command in its history is not done.
"""
import json
import subprocess
import sys

BOARD = "modernization"
FAILED = []


def sh(command, allow_fail=False):
    result = subprocess.run(command, shell=True, capture_output=True, text=True)

    if result.returncode != 0 and not allow_fail:
        return ""
    return result.stdout.strip()


def engine(command, allow_fail=False):
    return sh('docker exec ecoscratch-esengine sh -c "%s"' % command.replace('"', '\\"'), allow_fail)


def board_json(*args):
    out = sh('docker exec ecoscratch-esengine python3 /rt/appData/skills/project-board/scripts/board.py --json %s' % " ".join(args))
    try:
        return json.loads(out)
    except Exception:
        return None


def check(name, passed, evidence):
    print("  %-4s %-46s %s" % ("PASS" if passed else "FAIL", name, evidence))
    if not passed:
        FAILED.append(name)


def main():
    print("board %r\n" % BOARD)

    columns = board_json("columns", "--board", BOARD) or []
    names = [c.get("name") for c in columns]
    check("the board has its columns", len(columns) == 5, ", ".join(str(n) for n in names))

    cards = board_json("cards", "--board", BOARD, "--all") or []
    check("the CTO broke the goals down", len(cards) >= 8,
          "%d card(s) on the board (4 goals went in)" % len(cards))

    by_column = {c.get("id"): c.get("name") for c in columns}
    in_column = {}
    for card in cards:
        in_column.setdefault(by_column.get(card.get("columnId"), "?"), []).append(card)

    open_cards = in_column.get("Backlog", []) + in_column.get("Doing", [])
    check("nothing was abandoned mid-board", not open_cards,
          "%d still in Backlog/Doing" % len(open_cards))

    done = in_column.get("Done", []) + in_column.get("Review", [])
    check("work reached the completed columns", len(done) >= 4, "%d in Review/Done" % len(done))

    blocked = in_column.get("Blocked", [])
    explained = 0
    for card in blocked:
        detail = board_json("card", str(card["id"])) or {}
        for event in detail.get("events") or []:
            text = str(event.get("after") or "")
            if "park" in text.lower() or "blocked" in text.lower() or "because" in text.lower():
                explained += 1
                break
    check("every blocked card says why", len(blocked) == 0 or explained == len(blocked),
          "%d blocked, %d explained" % (len(blocked), explained))

    documents = json.loads(sh('docker exec ecoscratch-esengine python3 /rt/appData/skills/knowledge-base-service/scripts/kb.py list --json') or "[]")
    paths = [d.get("path", "") for d in documents]
    check("the repositories were written up", sum(1 for p in paths if p.startswith("products/")) >= 2,
          "%d page(s) under products/" % sum(1 for p in paths if p.startswith("products/")))
    check("the API surface was diffed", any(p.startswith("infrastructure/") for p in paths),
          "%d page(s) under infrastructure/" % sum(1 for p in paths if p.startswith("infrastructure/")))

    repo = engine('cd /home/agent/repos/new-frontend 2>/dev/null && '
                  'echo commits=$(git log --oneline 2>/dev/null | wc -l) '
                  'readme=$(ls README* 2>/dev/null | wc -l) '
                  'manifest=$(ls package.json 2>/dev/null | wc -l) '
                  'ci=$(ls .github/workflows/* 2>/dev/null | wc -l)', allow_fail=True)

    values = {}
    for token in repo.split():
        if "=" in token:
            key, _, value = token.partition("=")
            values[key] = value

    check("a new frontend repository exists",
          int(values.get("commits", "0") or 0) >= 1,
          "commits=%s" % values.get("commits", "0"))
    check("it is not an empty shell",
          int(values.get("readme", "0") or 0) >= 1 and int(values.get("manifest", "0") or 0) >= 1,
          "readme=%s manifest=%s" % (values.get("readme", "0"), values.get("manifest", "0")))
    check("it has a pipeline", int(values.get("ci", "0") or 0) >= 1, "ci files=%s" % values.get("ci", "0"))

    token = sh("docker exec ecoscratch-esengine cat /rt/appData/projects/token")
    burn = sh('docker exec ecoscratch-esengine curl -s --oauth2-bearer %s '
              'http://esprojects:59796/api/v1/boards/%s/burn' % (token, BOARD))
    try:
        burn_state = json.loads(burn)
    except Exception:
        burn_state = {}

    state = str(burn_state.get("state") or burn_state.get("State") or "unknown")
    completed = burn_state.get("cardsCompleted") or burn_state.get("CardsCompleted") or 0
    parked = burn_state.get("cardsFailed") or burn_state.get("CardsFailed") or 0

    check("the burn finished on its own", state.lower() in ("completed", "idle", "stopped"),
          "state=%s completed=%s parked=%s" % (state, completed, parked))

    noted = 0
    for card in cards:
        detail = board_json("card", str(card["id"])) or {}
        for event in detail.get("events") or []:
            if "card.note" in str(event.get("action", "")) and len(str(event.get("after") or "")) > 120:
                noted += 1
                break
    check("the work carries evidence", noted >= 3, "%d card(s) with a substantial note" % noted)

    print()
    if FAILED:
        print("%d criterion/criteria FAILED: %s" % (len(FAILED), ", ".join(FAILED)))
        return 1

    print("all criteria passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
