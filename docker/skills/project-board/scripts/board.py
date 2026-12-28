#!/usr/bin/env python3
"""board.py — the safe way to read and write the Project Board.

The board's list endpoints return TOP-LEVEL JSON ARRAYS. An agent that assumes
{"columns": [...]} dies with `TypeError: list indices must be integers or slices, not str`.
This CLI reads the token, sets the CSRF and actor headers, resolves column names by name or id,
handles If-Match versions, and prints one line per object.

Designed for a SMALL model: one command per intent, ids are plain numbers, columns may be named
instead of numbered, and every refusal says what to do next rather than printing a status code.

  board.py board [SLUG] [--all]      whole board in one command: columns, cards, counts
  board.py columns [--board SLUG]
  board.py categories [--board SLUG] [--all]
  board.py category-create [--board SLUG] --name NAME [--colour COLOUR]
  board.py category-edit ID [--board SLUG] [--name NAME] [--colour COLOUR]
  board.py category-archive ID [--board SLUG] | category-restore ID [--board SLUG]
  board.py cards [--board SLUG] [--column NAME] [--assignee AGENT] [--overdue]
  board.py card ID [--events N]
  board.py create [--board SLUG] --column NAME (--title TITLE | --title-file FILE|-)
                   [--description TEXT] [--assignee AGENT] [--category NAME|ID ...]
  board.py edit ID [--title TITLE | --title-file FILE|-]
                   [--description TEXT | --description-file FILE] [--due DATE]
                   [--assignee AGENT] [--category NAME|ID ...]
  board.py move ID COLUMN [--position N]
  board.py note ID TEXT
  board.py assign ID AGENT
  board.py break ID --into "FIRST" "SECOND" ["THIRD" ...] [--column NAME] [--park COLUMN]
  board.py apply -|FILE              run a JSON list of ops in order (see SKILL.md)
  board.py archive ID | restore ID
  board.py delete-board SLUG --yes        PERMANENT: the board, its columns and every card on it
  board.py delete-card ID --yes           PERMANENT: the card with its notes, links, attachments
  board.py delete-column NAME|ID [--board SLUG] --yes
                                          PERMANENT; refused while the column holds cards
  board.py agents

With no SLUG/--board, exactly one non-archived board is used; if there are several, name one.

Environment:
  BOARD_URL         default http://127.0.0.1:59796/api/v1; in an agent container set
                    http://esprojects:59796/api/v1 (docker-compose.yml sets this for the engine)
  BOARD_TOKEN_FILE  default /rt/appData/projects/token
  BOARD_ACTOR       names you in every card's history (default: ES_AGENT_ID, which the
                    engine sets to the agent's id; else software-1)

Every command accepts --json (before or after the subcommand).
"""

import argparse
import hashlib
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request


BASE = os.environ.get("BOARD_URL", "http://127.0.0.1:59796/api/v1").rstrip("/")
TOKEN_FILE = os.environ.get("BOARD_TOKEN_FILE", "/rt/appData/projects/token")
# ⚠️ The actor is SET BY THE ENGINE. `run_skill_script` builds an argv, so the shell idiom
# `BOARD_ACTOR=x board.py …` arrives as a stray token and the command fails; without an actor the
# history then records the fallback whatever agent really ran. ES_AGENT_ID is set by the engine for
# every skill script (and is reserved, so a credential file cannot spoof it).
# ⚠️ `run_skill_script` also whitespace-splits `args`: quotes are not shell syntax and cannot keep a
# multi-word title in one token. Pass the title through stdin with `--title-file -` and the tool's
# `input`, or send a JSON title through `apply -`; never try to quote it in `args`.
DEFAULT_ACTOR = (os.environ.get("BOARD_ACTOR") or os.environ.get("ES_AGENT_ID") or "software-1").strip()


class BoardError(Exception):
    """A refusal that already reads like advice. Printed once, never tracebacked."""


def _token():
    try:
        with open(TOKEN_FILE, encoding="utf-8") as fh:
            return fh.read().strip()
    except OSError as exc:
        raise BoardError(
            "cannot read the board token at %s (%s). The token file lives beside the board's data; "
            "if this stack was seeded it is /rt/appData/projects/token." % (TOKEN_FILE, exc))


def _advice(status, method, path, raw):
    """Turn an HTTP failure into the next thing to do."""
    text = (raw or "").strip()
    snippet = text[:400]

    if status == 401:
        return ("the board refused the token (401). Read it again from %s — a stack that was reseeded "
                "generates a new one.\n%s" % (TOKEN_FILE, snippet))
    if status == 403:
        return ("the board refused the request (403): a mutation needs the X-Board-Request header, which "
                "this CLI always sends — so the board is probably running behind an edge that stripped it.\n%s"
                % snippet)
    if status == 404:
        return ("not found: %s %s. `board.py boards` lists the boards; `board.py board <slug>` lists "
                "one board's columns and cards.\n%s" % (method, path, snippet))
    if status == 409:
        return ("the board refused as a conflict (409): either the thing changed since it was read "
                "(read it again and repeat the change), or a rule said no — a burn in flight, a column "
                "that still holds cards, a name already taken. The board's own words:\n%s" % snippet)
    if status == 422:
        return "the board rejected the values (422).\n%s" % snippet
    return "HTTP %s %s %s\n%s" % (status, method, path, snippet)


def _call_raw(method, path, body=None, headers=None):
    """(status, data). Never exits: `apply` needs to decide what one failure means."""
    data = None if body is None else json.dumps(body).encode("utf-8")
    hdrs = {
        "Authorization": "Bearer " + _token(),
        "X-Board-Actor": DEFAULT_ACTOR,
        "Accept": "application/json",
    }
    if method != "GET":
        hdrs["X-Board-Request"] = "1"
        hdrs["Content-Type"] = "application/json"
    if headers:
        hdrs.update(headers)
    req = urllib.request.Request(BASE + path, data=data, headers=hdrs, method=method)
    try:
        with urllib.request.urlopen(req, timeout=30) as resp:
            raw = resp.read().decode("utf-8")
            status = resp.status
    except urllib.error.HTTPError as exc:
        raw = exc.read().decode("utf-8", "replace")
        status = exc.code
    except (urllib.error.URLError, TimeoutError, OSError) as exc:
        reason = exc.reason if isinstance(exc, urllib.error.URLError) else exc
        raise BoardError(
            "cannot reach the board at %s (%s); inside an agent container the board is another "
            "container, so set BOARD_URL=http://esprojects:59796/api/v1 (docker/docker-compose.yml "
            "sets exactly that for the engine service)." % (BASE, reason))
    if not raw.strip():
        return status, None
    try:
        return status, json.loads(raw)
    except json.JSONDecodeError:
        return status, raw


def _call(method, path, body=None, headers=None):
    status, data = _call_raw(method, path, body, headers)
    if status >= 400:
        raise BoardError(_advice(status, method, path, data if isinstance(data, str) else json.dumps(data)))
    return data


def _resolve_board(slug):
    """Use an explicit slug unchanged, or choose the only active board on the service."""
    if slug:
        return slug

    data = _call("GET", "/boards")
    if not isinstance(data, list):
        raise BoardError("unexpected boards response (%s); expected a list" % type(data).__name__)
    # archivedAt is the API's field; archived also covers older board payloads.
    active = [board for board in data
              if isinstance(board, dict) and not board.get("archivedAt") and not board.get("archived")]
    slugs = [board.get("slug") for board in active]
    if any(not isinstance(board_slug, str) or not board_slug for board_slug in slugs):
        raise BoardError("the boards response contained a board without a slug; cannot choose a default")

    if len(slugs) == 1:
        return slugs[0]
    if not slugs:
        raise BoardError("this stack has no non-archived boards. Create one: "
                         "board.py new <slug> --columns \"TODO,Completed,Blocked\"")
    raise BoardError("this stack has %d boards: %s. Name one: board.py board <slug>"
                     % (len(slugs), ", ".join(slugs)))


def _columns(board):
    cols = _call("GET", "/boards/%s/columns" % urllib.parse.quote(board))
    if not isinstance(cols, list):
        raise BoardError("unexpected columns response from %s (%s); expected a list"
                         % (board, type(cols).__name__))
    return cols


def _column_id(board, value, cache=None):
    """Resolve a column NAME (case-insensitive) or a numeric id.

    ``cache`` optionally maps board slugs to columns for one apply batch, avoiding one GET per op.
    """
    if value is None:
        return None
    text = str(value).strip()
    if text.isdigit():
        return int(text)
    if cache is not None and board in cache:
        cols = cache[board]
    else:
        cols = _columns(board)
        if cache is not None:
            cache[board] = cols
    for col in cols:
        if str(col.get("name", "")).lower() == text.lower():
            return int(col["id"])
    raise BoardError("no column named %r on board %r. Columns: %s"
                     % (value, board, ", ".join("%r" % c.get("name") for c in cols)))


def _categories(board, include_archived=False, cache=None):
    """Return a board's categories, optionally reusing one apply batch's lookup."""
    if cache is not None and board in cache:
        categories = cache[board]
        if categories is None:
            raise BoardError("the category lookup for board %r is unavailable" % board)
        return categories
    path = "/boards/%s/categories" % urllib.parse.quote(board)
    if include_archived:
        path += "?includeArchived=true"
    try:
        data = _call("GET", path)
        if not isinstance(data, list):
            raise BoardError("unexpected categories response from %s (%s); expected a list"
                             % (board, type(data).__name__))
    except BoardError:
        if cache is not None:
            # Cache the failure too: one unavailable endpoint must not cause one GET per apply op.
            cache[board] = None
        raise
    if cache is not None:
        cache[board] = data
    return data


def _category_names(categories):
    return ", ".join(repr(category.get("name")) for category in categories) or "(none)"


def _category_id(board, value, cache=None):
    """Resolve a category name case-insensitively, or validate a numeric id."""
    text = str(value).strip()
    if not text:
        raise BoardError("category names and ids cannot be blank")
    try:
        categories = _categories(board, cache=cache)
    except BoardError:
        # Numeric ids still have a useful meaning when the vocabulary endpoint is unavailable. Names
        # cannot be checked safely, so retain the id and let the board give its own refusal.
        if text.isdigit():
            return int(text)
        raise
    if text.isdigit():
        category_id = int(text)
        if any(category.get("id") == category_id for category in categories):
            return category_id
        raise BoardError("no category with id %d on board %r. Categories: %s"
                         % (category_id, board, _category_names(categories)))
    for category in categories:
        if str(category.get("name", "")).lower() == text.lower():
            return int(category["id"])
    raise BoardError("no category named %r on board %r. Categories: %s"
                     % (value, board, _category_names(categories)))


def _category_ids(board, values, cache=None):
    """Resolve a complete replacement set; an empty list deliberately clears it."""
    if not isinstance(values, (list, tuple)):
        raise BoardError("categories must be a list of category names or numeric ids")
    ids = [_category_id(board, value, cache) for value in values]
    if len(set(ids)) != len(ids):
        raise BoardError("a card cannot carry the same category more than once")
    return ids


def _category_args(board, values):
    """Translate repeatable CLI values, including the explicit 'none' clear."""
    if len(values) == 1 and values[0].strip().lower() in ("", "none", "clear"):
        values = []
    return _category_ids(board, values)


def _card(card_id):
    view = _call("GET", "/cards/%d" % card_id)
    if not isinstance(view, dict) or not isinstance(view.get("card"), dict):
        raise BoardError("card %d did not come back as a card. Run `board.py board <slug>` to list what exists."
                         % card_id)
    return view["card"], view


def _patch(card_id, **changes):
    """PATCH takes the WHOLE card, so unknown fields are re-sent from what is stored, not blanked."""
    card, view = _card(card_id)
    body = {
        "title": card.get("title"),
        "description": card.get("description") or "",
        "dueDate": card.get("dueDate"),
        "assignedAgentId": card.get("assignedAgentId"),
        "categoryIds": view.get("categoryIds") or [],
    }
    for key, value in changes.items():
        body[key] = value
    return _call("PATCH", "/cards/%d" % card_id, body, {"If-Match": str(card.get("version"))})


def _normalised_title(title):
    """The title as it participates in a derived idempotency key: whitespace-collapsed, case-folded.

    Only used for the KEY, never for the card body — a create stores the title exactly as it was given.
    """
    return " ".join(str(title or "").split()).casefold()


def _column_card_ids(board, column_id, cache, snapshots=None):
    """The card ids the column already holds, remembered for the rest of the batch.

    A create that comes back with an id already in this set is a REPLAY: the service recognised the
    Idempotency-Key and handed back the card it made earlier. `apply` uses the set to say so out loud
    instead of printing a card id as if it had just been created.

    A failed snapshot is not fatal: it degrades to an empty set, which can only mean "report it as a
    new card" — never the other way round, because hiding a real creation would be worse than the
    silence this helper exists to remove.
    """
    seen = cache.setdefault("card_ids", snapshots if snapshots is not None else {})
    cache_key = (board, column_id)
    if cache_key not in seen:
        ids = set()
        try:
            cards = _call("GET", "/boards/%s/cards" % urllib.parse.quote(board))
            if isinstance(cards, list):
                for card in cards:
                    if not isinstance(card, dict) or card.get("id") is None:
                        continue
                    if column_id is None or card.get("columnId") == column_id:
                        ids.add(int(card["id"]))
        except (BoardError, KeyError):
            # KeyError is the harness's stand-in for an endpoint the test double does not serve; a
            # transport failure is already a BoardError. Either way the snapshot is simply unknown.
            ids = set()
        seen[cache_key] = ids
    return seen[cache_key]


def _derive_idempotency_key(board, column_id, title, actor=None, part=None):
    """A deterministic Idempotency-Key for one logical create.

    Derived, not random: the same board + column + normalised title + actor always produce the same
    key, in every process, so a batch that is retried after a crash makes its cards once instead of
    twice. The board's service stores the key with the new card and returns the EXISTING card when it
    has seen the key before, so the retry is free.

    `part` is the sibling ordinal inside a `break`: two parts of one split can carry the SAME title, and
    a key that ignored their position would collapse them into one card. Adding the ordinal keeps them
    apart while staying stable across retries (the parts keep their order).

    An explicit key always wins over this — see the `idempotency` argument of `_create`.
    """
    material = [
        "board=%s" % (board or ""),
        "column=%s" % (column_id if column_id is not None else ""),
        "title=%s" % _normalised_title(title),
        "actor=%s" % (actor or DEFAULT_ACTOR),
    ]
    if part is not None:
        material.append("part=%s" % part)
    return hashlib.sha256("\n".join(material).encode("utf-8")).hexdigest()


def _create(board, column_id, title, description="", assignee=None, due=None, idempotency=None,
            tier=None, category_ids=None, part=None, actor=None):
    """Create one card. `idempotency` OVERRIDES the derived key; without it a key is always sent.

    `part` distinguishes sibling cards inside one `break` (see `_derive_idempotency_key`).
    """
    body = {
        "columnId": column_id,
        "title": title,
        "description": description or "",
        "assignedAgentId": assignee,
        "dueDate": due,
    }
    # Present and absent are different: [] clears, while an omitted key leaves categories alone.
    if category_ids is not None:
        body["categoryIds"] = category_ids
    # ⚠️ Tier is sent only when given: an absent key leaves the card unlabelled on create and preserves
    # the stored label on edit, matching the service's present-or-absent rule.
    if tier is not None:
        body["tier"] = tier.strip().lower() or None
    # Every create carries a key: derived from what the create IS, unless the caller named one.
    key = idempotency or _derive_idempotency_key(board, column_id, title, actor, part)
    headers = {"Idempotency-Key": key}
    result = _call("POST", "/boards/%s/cards" % urllib.parse.quote(board), body, headers)
    if not isinstance(result, dict) or "id" not in result:
        raise BoardError("the board accepted the create but returned no card id: %r" % (result,))
    return result


def _move(card_id, column_id, position=None):
    card, _ = _card(card_id)
    body = {"columnId": column_id}
    if position is not None:
        body["position"] = position
    return _call("POST", "/cards/%d/move" % card_id, body, {"If-Match": str(card.get("version"))})


def _note(card_id, text):
    return _call("POST", "/cards/%d/notes" % card_id, {"text": text})


# ---------------------------------------------------------------- commands


def _optional_get(path):
    """Best-effort GET for listing metadata: an older service simply omits that metadata."""
    try:
        status, data = _call_raw("GET", path)
        return data if status < 400 else None
    except BoardError:
        return None


def _default_engine_id():
    engines = _optional_get("/engines")
    if isinstance(engines, list):
        for engine in engines:
            if isinstance(engine, dict) and engine.get("isDefault") is True:
                engine_id = engine.get("id")
                if engine_id is not None and str(engine_id).strip():
                    return str(engine_id).strip()
    return "default"


def _card_category_names(slug):
    """Resolve each card's category ids once; never expose an unresolved id in the listing.

    Named apart from `_category_names` (which turns a category LIST into a comma-joined vocabulary
    for a refusal message) — the two arrived on different branches and mean different things.
    """
    quoted = urllib.parse.quote(slug)
    categories = _optional_get("/boards/%s/categories?includeArchived=true" % quoted)
    category_map = _optional_get("/boards/%s/card-categories" % quoted)
    if not isinstance(categories, list) or not isinstance(category_map, dict):
        return {}

    names = {}
    for category in categories:
        if not isinstance(category, dict) or category.get("id") is None:
            continue
        name = category.get("name")
        if isinstance(name, str) and name:
            names[str(category["id"])] = name

    resolved = {}
    for card_id, category_ids in category_map.items():
        if not isinstance(category_ids, list):
            continue
        card_names = [names[str(category_id)] for category_id in category_ids
                      if str(category_id) in names]
        if card_names:
            resolved[str(card_id)] = ", ".join(card_names)
    return resolved


def cmd_board(args):
    """The whole board in one command: the call a small model should never have to spell out."""
    slug = args.slug
    quoted = urllib.parse.quote(slug)
    cols = _columns(slug)
    cards = _call("GET", "/boards/%s/cards?includeArchived=%s"
                  % (quoted, "true" if args.all else "false"))
    if not isinstance(cards, list):
        raise BoardError("unexpected cards response for %r (%s)" % (slug, type(cards).__name__))

    if args.json:
        print(json.dumps({"board": slug, "columns": cols, "cards": cards}, indent=2))
        return

    default_engine = _default_engine_id()
    categories = _card_category_names(slug)
    rows = []
    by_column = {}
    for card in cards:
        engine_id = str(card.get("engineId") or "").strip()
        engine = engine_id if engine_id and engine_id != default_engine else ""
        assignee = "(%s)" % (card.get("assignedAgentId") or "unassigned")
        row = (card, engine, categories.get(str(card.get("id")), ""), assignee)
        rows.append(row)
        by_column.setdefault(card.get("columnId"), []).append(row)

    # Reserve a metadata column only when the board uses it, and align every title beneath the last one.
    id_width = max([4] + [len(str(row[0].get("id"))) for row in rows])
    assignee_width = max([14] + [len(row[3]) for row in rows])
    tier_width = max([10] + [len(str(row[0].get("tier") or "-")) for row in rows])
    engine_width = max([16] + [len(row[1]) for row in rows]) if any(row[1] for row in rows) else 0
    category_width = (max([20] + [len(row[2]) for row in rows])
                      if any(row[2] for row in rows) else 0)

    print("board %r: %d column(s), %d card(s)" % (slug, len(cols), len(cards)))

    for col in sorted(cols, key=lambda c: (c.get("position") or 0, c.get("id") or 0)):
        mine = by_column.get(col.get("id"), [])
        print("")
        print("[%s] %s (%d card%s)" % (col.get("id"), col.get("name"), len(mine),
                                       "" if len(mine) == 1 else "s"))
        for card, engine, category, assignee in mine:
            metadata = "%-*s" % (tier_width, card.get("tier") or "-")
            if engine_width:
                metadata += " %-*s" % (engine_width, engine)
            if category_width:
                metadata += " %-*s" % (category_width, category)
            archived = card.get("archivedAt") or card.get("archived")
            print("    #%-*s %-*s %s %s%s%s" % (
                id_width, card.get("id"),
                assignee_width, assignee,
                metadata,
                card.get("title") or "",
                "" if not card.get("dueDate") else "  due " + str(card["dueDate"]),
                "  (archived)" if archived else ""))

    stray = [row[0] for row in rows
             if row[0].get("columnId") not in {col.get("id") for col in cols}]
    if stray:
        print("")
        print("cards in no column: %s" % ", ".join("#%s" % c.get("id") for c in stray))


def cmd_columns(args):
    cols = _columns(args.board)
    if args.json:
        print(json.dumps(cols, indent=2))
        return
    for col in cols:
        print("%-4s | %-18s | position %s" % (col.get("id"), col.get("name"), col.get("position")))


def cmd_categories(args):
    categories = _categories(args.board, include_archived=args.all)
    if args.json:
        print(json.dumps(categories, indent=2))
        return
    if not categories:
        print("no categories match")
        return
    for category in categories:
        print("%-4s | %-24s | %-12s | v%-4s%s" % (
            category.get("id"), category.get("name"), category.get("colour") or "-",
            category.get("version"), "  (archived)" if category.get("archivedAt") else ""))


def cmd_category_create(args):
    result = _call("POST", "/boards/%s/categories" % urllib.parse.quote(args.board),
                   {"name": args.name, "colour": args.colour})
    print(json.dumps(result, indent=2) if args.json else
          "created category %s %r" % (result.get("id"), result.get("name")))


def _stored_category(board, category_id):
    """Read the current row so PATCH/archive/restore send its optimistic-lock version."""
    categories = _categories(board, include_archived=True)
    for category in categories:
        if category.get("id") == category_id:
            return category
    raise BoardError("no category with id %d on board %r. Run `board.py categories --board %s --all`."
                     % (category_id, board, board))


def cmd_category_edit(args):
    if args.name is None and args.colour is None:
        raise BoardError("nothing to change. Give at least one of --name or --colour.")
    category = _stored_category(args.board, args.id)
    body = {
        "name": args.name if args.name is not None else category.get("name"),
        "colour": args.colour if args.colour is not None else category.get("colour") or "",
    }
    result = _call("PATCH", "/categories/%d" % args.id, body,
                   {"If-Match": str(category.get("version"))})
    print(json.dumps(result, indent=2) if args.json else "edited category %d" % args.id)


def _cmd_category_versioned(args, action):
    category = _stored_category(args.board, args.id)
    result = _call("POST", "/categories/%d/%s" % (args.id, action), {},
                   {"If-Match": str(category.get("version"))})
    print(json.dumps(result, indent=2) if args.json else "%s category %d" % (action + "d", args.id))


def cmd_category_archive(args):
    _cmd_category_versioned(args, "archive")


def cmd_category_restore(args):
    _cmd_category_versioned(args, "restore")


def cmd_boards(args):
    data = _call("GET", "/boards")
    if not isinstance(data, list):
        raise BoardError("unexpected boards response (%s); expected a list" % type(data).__name__)
    if args.json:
        print(json.dumps(data, indent=2))
        return
    if not data:
        print("no boards yet. Create one: board.py new <slug> --columns \"TODO,Completed,Blocked\"")
        return
    for board in data:
        archived = board.get("archivedAt") or board.get("archived")
        print("%-4s | %-20s | %s%s" % (board.get("id"), board.get("slug"), board.get("name"),
                                       "  (archived)" if archived else ""))


def cmd_new(args):
    """A board with columns, in one command — an empty board service is a dead end for a small model."""
    slug = args.slug
    status, _ = _call_raw("GET", "/boards/%s" % urllib.parse.quote(slug))
    if status == 200:
        raise BoardError("board %r already exists. `board.py board %s` shows it." % (slug, slug))

    _call("POST", "/boards", {"slug": slug, "name": args.name or slug, "description": args.description or ""})

    created = []
    for name in [c.strip() for c in (args.columns or "").split(",") if c.strip()]:
        _call("POST", "/boards/%s/columns" % urllib.parse.quote(slug), {"name": name})
        created.append(name)

    if args.json:
        print(json.dumps({"board": slug, "columns": created}, indent=2))
        return
    print("created board %r with columns: %s" % (slug, ", ".join(created) if created else "(none)"))


def cmd_cards(args):
    query = {}
    if args.all:
        query["includeArchived"] = "true"
    cid = _column_id(args.board, args.column)
    if cid is not None:
        query["columnId"] = str(cid)
    if args.assignee:
        query["assignedAgentId"] = args.assignee
    if args.overdue:
        query["overdue"] = "true"
    path = "/boards/%s/cards" % urllib.parse.quote(args.board)
    if query:
        path += "?" + urllib.parse.urlencode(query)
    cards = _call("GET", path)
    if not isinstance(cards, list):
        raise BoardError("unexpected cards response (%s); expected a list" % type(cards).__name__)
    if args.json:
        print(json.dumps(cards, indent=2))
        return
    if not cards:
        print("no cards match")
        return
    for card in cards:
        print("%-5s | col %-3s | v%-4s | %-16s | %s" % (
            card.get("id"), card.get("columnId"), card.get("version"),
            (card.get("assignedAgentId") or "-")[:16], (card.get("title") or "")[:90]))


def _event_text(event):
    raw = event.get("after")
    if isinstance(raw, str):
        try:
            parsed = json.loads(raw)
        except json.JSONDecodeError:
            return raw
        if isinstance(parsed, dict):
            for key in ("Text", "text", "Note", "note"):
                if isinstance(parsed.get(key), str):
                    return parsed[key]
        return raw
    return "" if raw is None else str(raw)


def cmd_card(args):
    card, view = _card(args.id)
    if args.json:
        print(json.dumps(view, indent=2))
        return
    print("card %s | column %s | v%s | assignee %s | tier %s | due %s" % (
        card.get("id"), card.get("columnId"), card.get("version"),
        card.get("assignedAgentId") or "-", card.get("tier") or "-", card.get("dueDate") or "-"))
    print("title: %s" % (card.get("title") or ""))
    # ⚠️ The WHOLE description by default. It was clipped to 600 characters, which silently hid the
    # brief on any card with a long one — and a brief an agent cannot read is a brief that did not
    # reach the run. `--max-chars` is there for the rare case where the output is being pasted
    # somewhere it does not fit.
    desc = card.get("description") or ""
    limit = getattr(args, "max_chars", 0) or 0

    if limit and len(desc) > limit:
        print("description (%d chars, showing %d): %s..." % (len(desc), limit, desc[:limit]))
    else:
        print("description (%d chars): %s" % (len(desc), desc))
    print("categories: %s | links: %s | attachments: %s | events: %s" % (
        len(view.get("categoryIds") or []), len(view.get("links") or []),
        len(view.get("attachments") or []), len(view.get("events") or [])))
    events = view.get("events") or []
    if args.events:
        print("--- last %d event(s) ---" % args.events)
        for event in events[-args.events:]:
            text = _event_text(event)
            if text:
                text = " — " + text.replace("\n", " ")[:200]
            print("%s %s %s %s%s" % (event.get("id"), event.get("at"),
                                     event.get("actor"), event.get("action"), text))


def cmd_agents(args):
    """Who can be assigned: bare ids by default, and with --detail what each one IS.

    ⚠️ The default stays a bare list on purpose — it is what one-line prompts print and what an agent
    scans for a name. `--detail` is for the decision: description, the model behind the agent, its tools
    and skills, and how many live cards it already holds.
    """
    if getattr(args, "detail", False):
        data = _call("GET", "/agents?detail=1")
        if args.json:
            print(json.dumps(data, indent=2))
            return
        if not isinstance(data, dict) or not data.get("available"):
            print("the board cannot see the engine's agent roster right now; leave cards unassigned")
            return
        print("assignable agents (engine %s):" % (data.get("engine") or "default"))
        for agent in data.get("detail") or []:
            print(" - %s  (%s)" % (agent.get("id"), agent.get("name") or ""))
            if agent.get("description"):
                print("     %s" % agent["description"])
            facts = []
            if agent.get("model"):
                facts.append("model %s%s" % (agent["model"],
                                             " on %s" % agent["proxy"] if agent.get("proxy") else ""))
            facts.append("%d tool(s), %d skill(s)" % (agent.get("tools", 0), agent.get("skills", 0)))
            facts.append("%d live card(s)" % agent.get("liveCards", 0))
            print("     " + " · ".join(facts))
        return

    data = _call("GET", "/agents")
    if args.json:
        print(json.dumps(data, indent=2))
        return
    if not isinstance(data, dict) or not data.get("available"):
        print("the board cannot see the engine's agent roster right now; leave cards unassigned")
        return
    print("assignable agents:")
    for agent in data.get("agents") or []:
        print(" - %s" % agent)


def _title_from_args(args):
    """Read a title literally from a file or stdin when argv cannot carry its spaces."""
    if args.title is not None and args.title_file is not None:
        raise BoardError("give --title or --title-file, not both.")
    if args.title_file is None:
        return args.title
    if args.title_file == "-":
        return sys.stdin.read()
    try:
        with open(args.title_file, encoding="utf-8") as handle:
            return handle.read()
    except OSError as exc:
        raise BoardError("cannot read %s (%s)" % (args.title_file, exc))


def cmd_create(args):
    args.title = _title_from_args(args)

    # A brief longer than a paragraph belongs in a file: argv has limits, and a 300 KB description
    # pasted into a command line is how a launch fails with "argument list too long".
    if args.description_file:
        try:
            with open(args.description_file, encoding="utf-8") as handle:
                args.description = handle.read()
        except OSError as exc:
            raise BoardError("cannot read %s (%s)" % (args.description_file, exc))

    column_id = _column_id(args.board, args.column)
    # Plain create keeps its historical empty set unless the caller explicitly names categories.
    category_ids = (_category_args(args.board, args.category) if args.category is not None else [])
    result = _create(args.board, column_id, args.title, args.description, args.assignee, args.due,
                     args.idempotency, getattr(args, "tier", None), category_ids)
    print(json.dumps(result, indent=2) if args.json else
          "created card %s in column %r" % (result.get("id"), args.column))


def cmd_edit(args):
    args.title = _title_from_args(args)
    if not any([args.title is not None, args.description is not None,
                args.description_file is not None, args.due is not None, args.assignee is not None,
                getattr(args, "tier", None) is not None, args.category is not None]):
        raise BoardError("nothing to change. Give at least one of --title, --title-file, --description, "
                         "--description-file, --due, --assignee, --tier, --category.")

    changes = {}

    if args.title is not None:
        if not args.title.strip():
            raise BoardError("--title cannot be empty; the board would reject it.")
        changes["title"] = args.title

    if args.description is not None and args.description_file is not None:
        raise BoardError("give --description or --description-file, not both.")

    if args.description_file is not None:
        try:
            with open(args.description_file, encoding="utf-8") as fh:
                changes["description"] = fh.read()
        except OSError as exc:
            raise BoardError("cannot read %s (%s)" % (args.description_file, exc))
    elif args.description is not None:
        changes["description"] = args.description

    if args.due is not None:
        changes["dueDate"] = None if args.due.strip().lower() in ("", "none", "clear") else args.due

    if args.assignee is not None:
        changes["assignedAgentId"] = None if args.assignee.strip().lower() in ("", "none", "clear") else args.assignee

    if getattr(args, "tier", None) is not None:
        # 'none'/'clear'/'' removes the label; anything else is validated by the board.
        text = args.tier.strip().lower()
        changes["tier"] = None if text in ("", "none", "clear") else text

    if args.category is not None:
        changes["categoryIds"] = _category_args(args.board, args.category)

    result = _patch(args.id, **changes)
    if args.json:
        print(json.dumps(result, indent=2))
        return
    print("edited card %d: %s" % (args.id, ", ".join(sorted(changes))))


def cmd_move(args):
    column_id = _column_id(args.board, args.column)
    _move(args.id, column_id, args.position)
    print(json.dumps({"moved": args.id, "columnId": column_id, "position": args.position}, indent=2)
          if args.json else "moved card %d to column %r" % (args.id, args.column))


def cmd_note(args):
    result = _note(args.id, args.text)
    print(json.dumps(result, indent=2) if args.json else "noted card %d" % args.id)


def cmd_assign(args):
    _patch(args.id, assignedAgentId=args.agent)
    print(json.dumps({"assigned": args.id, "agent": args.agent}, indent=2)
          if args.json else "assigned card %d to %s" % (args.id, args.agent))


def cmd_archive(args):
    # ⚠️ The board refuses a mutation without If-Match (400 "must state If-Match"), and this verb was
    # the one place that forgot it — an agent that split a card and tried to retire the parent hit a
    # wall it could not see the shape of, and spent steps retrying it (found by the CTO on the dev-team
    # burn, 2026-11-08). Read the version, then send it, exactly like move and edit do.
    card, _ = _card(args.id)
    result = _call("POST", "/cards/%d/archive" % args.id, {},
                   {"If-Match": str(card.get("version"))})
    print(json.dumps(result, indent=2) if args.json else "archived card %d" % args.id)


def cmd_restore(args):
    card, _ = _card(args.id)
    result = _call("POST", "/cards/%d/restore" % args.id, {},
                   {"If-Match": str(card.get("version"))})
    print(json.dumps(result, indent=2) if args.json else "restored card %d" % args.id)


def cmd_break(args):
    """Split one card into smaller cards, in the card's own column, and say so on the parent.

    Deliberately ONE command: a model that has to create three cards, write three notes and move a
    parent will lose count, and a half-split card is worse than an unsplit one.
    """
    parts = [p.strip() for p in args.into if p and p.strip()]
    if len(parts) < 2:
        raise BoardError("--into needs at least two titles, e.g. --into \"split the parser\" \"add tests\"")
    if len(parts) > 12:
        raise BoardError("--into takes at most 12 titles; %d is a rewrite, not a split." % len(parts))

    card, _ = _card(args.id)
    board = args.board
    column_id = _column_id(board, args.column) if args.column else int(card.get("columnId"))

    # ⚠️ Tier: a split INHERITS the parent's label unless one is named. Inheriting keeps a design card's
    # parts out of a small model's hands; naming one explicitly is how a splitter lowers a part it knows is
    # mechanical (or raises one it only now sees is design) — saying it is the point.
    tier = args.tier if getattr(args, "tier", None) is not None else card.get("tier")

    created = []
    for position, title in enumerate(parts):
        result = _create(
            board, column_id, title,
            description="Part of card #%d: %s" % (args.id, card.get("title") or ""),
            assignee=card.get("assignedAgentId"),
            due=card.get("dueDate"),
            tier=tier,
            part=position,
        )
        created.append(result.get("id"))

    _note(args.id, "Split into %s — %s" % (
        ", ".join("#%s" % cid for cid in created), "; ".join(parts)))

    if args.park:
        _move(args.id, _column_id(board, args.park))

    if args.json:
        print(json.dumps({"parent": args.id, "created": created, "column": column_id}, indent=2))
        return

    print("split card %d into %d cards in column %s: %s"
          % (args.id, len(created), column_id, ", ".join("#%s" % cid for cid in created)))
    if args.park:
        print("parent #%d moved to %r and carries a note naming the parts" % (args.id, args.park))


def _normalized_tier(value, board, cache):
    """Return the API's tier value, or refuse a name the board does not support."""
    text = "" if value is None else str(value).strip().lower()
    if text in ("", "none", "clear"):
        return None

    # Tier names are service-wide, but cache them per target board just like columns so one apply
    # batch has no global state and never repeatedly asks the same board's service for its vocabulary.
    tiers = cache["tiers"]
    if board not in tiers:
        try:
            data = _call("GET", "/tiers")
            vocabulary = data.get("vocabulary") if isinstance(data, dict) else None
            if not isinstance(vocabulary, list):
                mappings = data.get("tiers") if isinstance(data, dict) else None
                vocabulary = list(mappings) if isinstance(mappings, dict) else []
            names = tuple(str(name).strip().lower() for name in vocabulary
                          if str(name).strip())
            # Older board services may not expose the vocabulary endpoint.  These are the three names
            # documented by TierRules; an unavailable endpoint must not make every labelled op fail.
            tiers[board] = names or ("mechanical", "standard", "design")
        except BoardError:
            tiers[board] = ("mechanical", "standard", "design")

    names = tiers[board]
    if text not in names:
        raise BoardError("[%s] is not a tier — use one of %s, or 'none' to clear it."
                         % (str(value).strip(), ", ".join(names)))
    return text


def _normalized_assignee(value, board, cache):
    """Return a trimmed agent id, skipping the check when the board cannot supply a roster."""
    text = "" if value is None else str(value).strip()
    if text.lower() in ("", "none", "clear"):
        return None

    agents_by_board = cache["agents"]
    if board not in agents_by_board:
        try:
            data = _call("GET", "/agents")
            agents = data.get("agents") if isinstance(data, dict) and data.get("available") else None
            # None means unavailable/malformed, not an empty roster: only a real list can refuse a name.
            agents_by_board[board] = agents if isinstance(agents, list) else None
        except BoardError:
            agents_by_board[board] = None

    agents = agents_by_board[board]
    if agents is not None and text not in agents:
        raise BoardError("the engine has no agent [%s]" % text)
    return text


def _apply_category_ids(op, board, cache):
    """Return a replacement set, or None when this op does not mention categories."""
    if "categoryIds" in op and "categories" in op:
        raise BoardError("give categoryIds or categories, not both")
    if "categoryIds" in op:
        return _category_ids(board, op["categoryIds"], cache["categories"])
    if "categories" in op:
        return _category_ids(board, op["categories"], cache["categories"])
    return None


def _apply_ops(ops, board, dry_run):
    """Run a list of ops in order. Stops at the first refusal and says which op it was."""
    results = []
    # Lazy, batch-local lookups: columns, tiers, rosters and categories are cached per target so a
    # batch never re-fetches them for every op and no state leaks between runs.
    cache = {"columns": {}, "tiers": {}, "agents": {}, "categories": {}}
    # A per-board snapshot of the card ids a column held before this batch's first real create on it.
    # Only populated for real runs; --dry-run must never issue this read (it is a GET, but a rehearsal
    # is contracted to be free of board chatter about state it cannot see).
    card_ids = {}

    for index, op in enumerate(ops, start=1):
        if not isinstance(op, dict) or "op" not in op:
            raise BoardError("op %d is not an object with an \"op\" key: %r" % (index, op))

        kind = str(op["op"]).lower()

        try:
            # cmd_apply resolved the shared default once; an op's explicit board still wins.
            target = op.get("board") or board
            if kind == "create":
                cid = _column_id(target, op.get("column"), cache["columns"])
                tier = _normalized_tier(op["tier"], target, cache) if "tier" in op else None
                assignee = (_normalized_assignee(op.get("assignee"), target, cache)
                            if "assignee" in op else None)
                # Apply create preserves the old unlabelled default; [] is an explicit clear.
                category_ids = (_apply_category_ids(op, target, cache)
                                if "categoryIds" in op or "categories" in op else [])
                if dry_run:
                    # Rehearsal writes nothing, but it can still say which key the real run would send.
                    results.append(
                        "op %d create %r: would create (idempotency-key %s)" % (
                            index, op.get("title"),
                            op.get("idempotency")
                            or _derive_idempotency_key(target, cid, op.get("title"))))
                    continue
                # Snapshot the column BEFORE the first real create on it, so a replayed batch can be
                # told apart from a fresh one below.
                known = _column_card_ids(target, cid, cache, card_ids)
                card = _create(target, cid, op.get("title"), op.get("description", ""),
                               assignee, op.get("due"), op.get("idempotency"), tier, category_ids)
                # Test membership BEFORE adding: the snapshot is "what the column held beforehand".
                replay = card.get("id") in known
                known.add(card.get("id"))
                results.append("op %d create %r: card %s%s" % (
                    index, op.get("title"), card.get("id"), " (already existed)" if replay else ""))

            elif kind == "move":
                cid = _column_id(target, op.get("column"), cache["columns"])
                if dry_run:
                    # The real _move reads the card itself; rehearsal must perform that same lookup.
                    _card(int(op["id"]))
                    results.append("op %d move #%s -> %r: would move" % (index, op.get("id"), op.get("column")))
                    continue
                _move(int(op["id"]), cid, op.get("position"))
                results.append("op %d move #%s -> %r: ok" % (index, op.get("id"), op.get("column")))

            elif kind == "edit":
                keys = ("title", "description", "dueDate", "assignedAgentId", "tier")
                changes = {k: op[k] for k in keys if k in op}
                category_ids = _apply_category_ids(op, target, cache)
                if category_ids is not None:
                    changes["categoryIds"] = category_ids
                if not changes:
                    raise BoardError("edit needs at least one of title, description, dueDate, "
                                     "assignedAgentId, tier, categoryIds, categories")
                if "assignedAgentId" in changes:
                    changes["assignedAgentId"] = _normalized_assignee(
                        changes["assignedAgentId"], target, cache)
                if "tier" in changes:
                    changes["tier"] = _normalized_tier(changes["tier"], target, cache)
                if dry_run:
                    _card(int(op["id"]))
                    results.append("op %d edit #%s (%s): would edit" % (index, op.get("id"), ",".join(changes)))
                    continue
                _patch(int(op["id"]), **changes)
                results.append("op %d edit #%s (%s): ok" % (index, op.get("id"), ",".join(changes)))

            elif kind == "note":
                if dry_run:
                    _card(int(op["id"]))
                    results.append("op %d note #%s: would note" % (index, op.get("id")))
                    continue
                _note(int(op["id"]), op.get("text", ""))
                results.append("op %d note #%s: ok" % (index, op.get("id")))

            elif kind == "break":
                parts = [p for p in (op.get("into") or []) if p]
                if len(parts) < 2:
                    raise BoardError("break needs \"into\" with at least two titles")
                card, _ = _card(int(op["id"]))
                cid = (_column_id(target, op.get("column"), cache["columns"])
                       if op.get("column") else int(card.get("columnId")))
                tier = (_normalized_tier(op["tier"], target, cache)
                        if "tier" in op else card.get("tier"))
                if dry_run:
                    results.append("op %d break #%s: would split into %d" % (index, op.get("id"), len(parts)))
                    continue
                # Each part is its own create, so each part carries its own derived key. `part=i` is
                # folded into the key: two parts of one split may share a title, and the ordinal keeps
                # them apart while remaining stable across retries (the part order never changes).
                known = _column_card_ids(target, cid, cache, card_ids)
                made = []
                replayed = []
                for position, title in enumerate(parts):
                    created = _create(target, cid, title,
                                      "Part of card #%s: %s" % (op["id"], card.get("title") or ""),
                                      card.get("assignedAgentId"), card.get("dueDate"),
                                      part=position, tier=tier)
                    card_id = created.get("id")
                    replayed.append(card_id in known)  # same rule: test, then add
                    known.add(card_id)
                    made.append(card_id)
                _note(int(op["id"]), "Split into %s" % ", ".join("#%s" % m for m in made))
                results.append("op %d break #%s: %s%s" % (
                    index, op.get("id"), ", ".join("#%s" % m for m in made),
                    " (%s already existed)" % ", ".join(
                        "#%s" % m for m, was in zip(made, replayed) if was) if any(replayed) else ""))

            else:
                raise BoardError("unknown op %r at position %d. Ops are: create, move, edit, note, break."
                                 % (kind, index))

        except BoardError as exc:
            results.append("op %d %s FAILED: %s" % (index, kind, exc))
            for line in results:
                print(line)
            raise BoardError("stopped at op %d of %d; %s" % (
                index, len(ops),
                "nothing was applied." if index == 1 else "the ops before it were applied."))

    for line in results:
        print(line)


def cmd_apply(args):
    if args.file == "-":
        raw = sys.stdin.read()
    else:
        try:
            with open(args.file, encoding="utf-8") as fh:
                raw = fh.read()
        except OSError as exc:
            raise BoardError("cannot read %s (%s)" % (args.file, exc))

    try:
        ops = json.loads(raw)
    except json.JSONDecodeError as exc:
        raise BoardError("the ops file is not JSON (%s). Expected a LIST like "
                         "[{\"op\": \"move\", \"id\": 4, \"column\": \"Completed\"}]." % exc)

    if isinstance(ops, dict) and "ops" in ops:
        ops = ops["ops"]
    if not isinstance(ops, list) or not ops:
        raise BoardError("expected a non-empty JSON list of ops.")

    board = args.board

    def needs_default(op):
        if not isinstance(op, dict) or op.get("board"):
            return False
        kind = str(op.get("op", "")).lower()
        return (kind in ("create", "move", "break") or
                (kind == "edit" and ("categoryIds" in op or "categories" in op)))

    if not board and any(needs_default(op) for op in ops):
        board = _resolve_board(None)
    _apply_ops(ops, board, args.dry_run)


def cmd_delete_board(args):
    """Delete a board and everything in it. ⚠️ PERMANENT: there is no restore for a deleted row."""
    board = _call("GET", "/boards/%s" % urllib.parse.quote(args.slug))
    if not args.yes:
        raise BoardError(
            "deleting board %r removes it and its %d card(s) permanently, and nothing can restore it. "
            "Re-run with --yes if that is what you want."
            % (args.slug, len([c for c in _call("GET", "/boards/%s/cards" % urllib.parse.quote(args.slug))])))
    result = _call("DELETE", "/boards/%s?confirm=%s"
                   % (urllib.parse.quote(args.slug), urllib.parse.quote(args.slug)))
    if args.json:
        print(json.dumps(result, indent=2))
    else:
        print("deleted board %r: %d column(s), %d card(s), %d event(s)"
              % (result.get("name"), result.get("columns", 0), result.get("cards", 0),
                 result.get("events", 0)))
        for warning in result.get("warnings") or []:
            print("  ! " + warning)
    return 0


def cmd_delete_card(args):
    """Delete a card permanently — with its notes, links and attachments. Archive is reversible."""
    card, _ = _card(args.id)
    if not args.yes:
        raise BoardError("deleting card %d permanently cannot be undone; `board.py archive %d` hides it "
                         "and can be restored. Re-run with --yes to delete." % (args.id, args.id))
    result = _call("DELETE", "/cards/%d?confirm=%d" % (args.id, args.id))
    print(json.dumps(result, indent=2) if args.json
          else "deleted card %d (%d attachment row(s), %d link(s))"
               % (args.id, result.get("attachments", 0), result.get("links", 0)))
    return 0


def cmd_delete_column(args):
    """Delete a column permanently. Refused while it holds cards, and never the last column."""
    if not args.yes:
        raise BoardError("deleting column %r permanently cannot be undone; `board.py` can archive a "
                         "column instead. Re-run with --yes to delete." % args.column)
    column_id = args.column if str(args.column).isdigit() else None
    if column_id is None:
        column_id = _column_id(args.board, args.column)
    result = _call("DELETE", "/columns/%d?confirm=%s"
                   % (int(column_id), urllib.parse.quote(str(args.column))))
    print(json.dumps(result, indent=2) if args.json
          else "deleted column %r" % result.get("name"))
    return 0



def build_parser():
    parser = argparse.ArgumentParser(
        description="Read and write this deployment's Project Board.",
        epilog="Start with: board.py board <slug>")
    parser.add_argument("--json", action="store_true", help="print the raw JSON response")
    sub = parser.add_subparsers(dest="command", required=True)

    def add(name, help_text, func):
        p = sub.add_parser(name, help=help_text)
        p.add_argument("--json", action="store_true", default=argparse.SUPPRESS,
                       help="print the raw JSON response")
        p.set_defaults(func=func)
        return p

    p = add("board", "the WHOLE board in one call: columns, cards, counts", cmd_board)
    p.add_argument("slug", nargs="?")
    p.add_argument("--all", action="store_true", help="include and mark archived cards")

    add("boards", "list the boards that exist", cmd_boards)

    p = add("new", "create a board with columns in one command", cmd_new)
    p.add_argument("slug")
    p.add_argument("--name", default=None)
    p.add_argument("--description", default="")
    p.add_argument("--columns", default="TODO,Completed,Blocked",
                   help="comma-separated column names")

    p = add("columns", "list a board's columns", cmd_columns)
    p.add_argument("--board", default=None)

    p = add("categories", "list a board's categories", cmd_categories)
    p.add_argument("--board", default=None)
    p.add_argument("--all", action="store_true", help="include archived categories")

    p = add("category-create", "create a board category", cmd_category_create)
    p.add_argument("--board", default=None)
    p.add_argument("--name", required=True)
    p.add_argument("--colour", default="")

    p = add("category-edit", "change a category's name or colour", cmd_category_edit)
    p.add_argument("id", type=int)
    p.add_argument("--board", default=None)
    p.add_argument("--name")
    p.add_argument("--colour")

    p = add("category-archive", "archive an unused category", cmd_category_archive)
    p.add_argument("id", type=int)
    p.add_argument("--board", default=None)

    p = add("category-restore", "restore an archived category", cmd_category_restore)
    p.add_argument("id", type=int)
    p.add_argument("--board", default=None)

    p = add("cards", "list cards (optionally filtered)", cmd_cards)
    p.add_argument("--board", default=None)
    p.add_argument("--column", help="column name or numeric id")
    p.add_argument("--assignee")
    p.add_argument("--overdue", action="store_true")
    p.add_argument("--all", action="store_true", help="include archived")

    p = add("card", "read one card", cmd_card)
    p.add_argument("id", type=int)
    p.add_argument("--events", type=int, default=0, help="print the last N events")
    p.add_argument("--max-chars", type=int, default=0, dest="max_chars",
                   help="clip the description to this many characters (default: all of it)")

    p = add("agents", "list the engine roster", cmd_agents)
    p.add_argument("--detail", action="store_true",
                   help="who each agent IS: description, model, tools, skills, live cards")

    p = add("create", "create a card", cmd_create)
    p.add_argument("--board", default=None)
    p.add_argument("--column", required=True)
    title = p.add_mutually_exclusive_group(required=True)
    title.add_argument("--title")
    title.add_argument("--title-file", help="read the title literally from a file, or - for stdin")
    p.add_argument("--description", default="")
    p.add_argument("--description-file", help="read the brief from a file (for long ones)")
    p.add_argument("--assignee", default=None)
    p.add_argument("--due", default=None)
    p.add_argument("--idempotency", default=None)
    p.add_argument("--tier", default=None,
                   help="how hard the card is to get right: mechanical | standard | design "
                        "(blank = unlabelled, which is what every card was before tiers)")
    p.add_argument("--category", action="append", default=None, metavar="NAME|ID",
                   help="category to assign; repeat for several, or use 'none' for no categories")

    p = add("edit", "change a card's fields or replace its categories", cmd_edit)
    p.add_argument("id", type=int)
    title = p.add_mutually_exclusive_group()
    title.add_argument("--title")
    title.add_argument("--title-file", help="read the title literally from a file, or - for stdin")
    p.add_argument("--description")
    p.add_argument("--description-file")
    p.add_argument("--due", help="YYYY-MM-DD, or 'none' to clear")
    p.add_argument("--assignee", help="agent id, or 'none' to clear")
    p.add_argument("--tier", help="mechanical | standard | design, or 'none' to clear")
    p.add_argument("--board", default=None, help="board used to resolve category names and ids")
    p.add_argument("--category", action="append", default=None, metavar="NAME|ID",
                   help="replace categories; repeat for several, or use 'none' to clear")

    p = add("move", "move a card to a column", cmd_move)
    p.add_argument("id", type=int)
    p.add_argument("column", help="column name or numeric id")
    p.add_argument("--board", default=None)
    p.add_argument("--position", type=int, default=None, help="0-based position (default: end)")

    p = add("note", "add a note to a card", cmd_note)
    p.add_argument("id", type=int)
    p.add_argument("text")

    p = add("assign", "assign a card to an agent", cmd_assign)
    p.add_argument("id", type=int)
    p.add_argument("agent")

    p = add("break", "split one card into several smaller cards", cmd_break)
    p.add_argument("id", type=int)
    p.add_argument("--into", nargs="+", required=True, help="titles of the parts (2 or more)")
    p.add_argument("--board", default=None)
    p.add_argument("--column", help="where the parts go (default: the card's own column)")
    p.add_argument("--park", help="move the parent card here after the split, e.g. 'Blocked'")
    p.add_argument("--tier", help="tier for the parts (default: the parent's)")

    p = add("apply", "run a JSON list of ops in order", cmd_apply)
    p.add_argument("file", help="a JSON file, or - for stdin")
    p.add_argument("--board", default=None)
    p.add_argument("--dry-run", action="store_true", help="say what would happen, change nothing")

    p = add("archive", "archive a card", cmd_archive)
    p.add_argument("id", type=int)

    p = add("restore", "restore an archived card", cmd_restore)
    p.add_argument("id", type=int)

    p = add("delete-board", "DELETE a board and everything in it (permanent)", cmd_delete_board)
    p.add_argument("slug")
    p.add_argument("--yes", action="store_true", help="required: confirms the delete")

    p = add("delete-card", "DELETE a card and its notes/links/attachments (permanent)", cmd_delete_card)
    p.add_argument("id", type=int)
    p.add_argument("--yes", action="store_true", help="required: confirms the delete")

    p = add("delete-column", "DELETE a column (permanent; refused while it holds cards)",
            cmd_delete_column)
    p.add_argument("column", help="column name or numeric id")
    p.add_argument("--board", default=None)
    p.add_argument("--yes", action="store_true", help="required: confirms the delete")


    return parser


def main():
    args = build_parser().parse_args()

    # A subcommand flag defaults with SUPPRESS, so the global --json has to be merged back in.
    if not hasattr(args, "json"):
        args.json = False

    try:
        # Card-only commands never need a board listing. cmd_apply resolves its shared default
        # after reading the ops, so an explicit per-op slug remains authoritative.
        if args.command == "board":
            args.slug = _resolve_board(args.slug)
        elif (hasattr(args, "board") and args.command != "apply" and
              not (args.command == "edit" and args.category is None)):
            # A category-free edit is card-only and must not suddenly require a board listing.
            args.board = _resolve_board(args.board)
        args.func(args)
    except BoardError as exc:
        sys.stderr.write("board: %s\n" % exc)
        sys.exit(1)


if __name__ == "__main__":
    main()
