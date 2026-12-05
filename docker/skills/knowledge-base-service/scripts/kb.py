#!/usr/bin/env python3
"""Query your organisation's knowledge base service.

An engine has no shell and no file reader, so "read the knowledge base" has to be a
script — the same shape as `web-fetch`. This is the read half: it talks to the
kb-search retrieval API over HTTP and prints what it finds.

    kb.py health
    kb.py search nginx port 444 [--k 5]
    kb.py ask which port serves the KB publicly
    kb.py map
    kb.py doc operations/knowledge-base-service.md [--lines 1-40]

The query is one-or-more words, NOT a quoted phrase: the engine splits `args` on spaces
and re-quotes each token before it reaches the script, so a quote is not something a run
can deliver. `search nginx port 444` arrives whole and is joined back together here.

WHERE THE SERVICE IS. The address is configuration, not a constant: this script runs
on whichever host the engine runs on, and the right address differs between the
deployment and AWS. Resolution order is

    1. --url http://host:port
    2. $KB_SEARCH_URL
    3. refuse, and say both of the above

Nothing here writes. The service's `/search` and `/ask` are read-only by design, and
authoring into the corpus is a separate, owner-authorized action with its own route —
see the skill.

Exit codes: 0 ok, 1 the service answered with an error, 2 a usage or config problem.
"""

import argparse
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request

DEFAULT_TIMEOUT = 30
ASK_TIMEOUT = 300          # /ask may run a model; 30s would be a false failure
MAX_CHARS = 6000           # keep a result from flooding the model's context


def resolve_base_url(explicit):
    # Precedence, most specific first:
    #
    #   1. --url on the command line
    #   2. this skill's own configuration file, KB_SEARCH_URL in $ES_SKILL_SECRETS
    #   3. $KB_SEARCH_URL, which the engine's unit sets for every script
    #
    # The per-skill file wins over the engine-wide variable on purpose: it is the one
    # that can differ per skill, and the engine-wide one is a default.
    url = (explicit or "").strip()

    if not url:
        url = read_own_config("KB_SEARCH_URL").strip()

    if not url:
        url = os.environ.get("KB_SEARCH_URL", "").strip()

    if not url:
        sys.stderr.write(
            "No knowledge base address. Any of these will do, in order of preference:\n"
            "  --url http://host:port\n"
            '  KB_SEARCH_URL in this skill\'s own configuration file  ($ES_SKILL_SECRETS)\n'
            "  KB_SEARCH_URL in the engine's environment\n"
            "  e.g. KB_SEARCH_URL=http://eskb:8711\n"
        )
        sys.exit(2)

    url = url.rstrip("/")

    if not url.startswith(("http://", "https://")):
        sys.stderr.write(f"Refusing '{url}': only http and https are supported.\n")
        sys.exit(2)

    return url


def read_own_config(key):
    """One value from this skill's configuration file, or "".

    The engine sets ES_SKILL_SECRETS to a 0600 file it owns, one per skill. Reading it is
    how a skill finds its own endpoint or credential without the caller passing one and
    without it appearing in the model's context.
    """
    path = os.environ.get("ES_SKILL_SECRETS", "").strip()

    if not path:
        return ""

    try:
        with open(path, "r", encoding="utf-8") as handle:
            for line in handle:
                line = line.strip()
                if not line or line.startswith("#") or "=" not in line:
                    continue
                name, _, value = line.partition("=")
                if name.strip() == key:
                    return value.strip().strip('"').strip("'")
    except OSError:
        return ""

    return ""


def call(base_url, endpoint, params=None, timeout=DEFAULT_TIMEOUT, raw=False):
    query = urllib.parse.urlencode(params or {})
    url = f"{base_url}/{endpoint}" + (f"?{query}" if query else "")

    request = urllib.request.Request(url, headers={"Accept": "application/json"})

    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            body = response.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as exc:
        detail = exc.read().decode("utf-8", "replace")[:400]
        sys.stderr.write(f"{endpoint} failed: HTTP {exc.code} {exc.reason}\n{detail}\n")
        sys.exit(1)
    except urllib.error.URLError as exc:
        sys.stderr.write(
            f"{endpoint} failed: cannot reach {base_url} ({exc.reason}).\n"
            "The service is LAN-only and read-only; check the address and that "
            "kb-search is running on the service box.\n"
        )
        sys.exit(1)

    # `/doc` answers with the document itself rather than JSON. Everything else is
    # JSON, and a change there is worth hearing about rather than silently passing on.
    if raw:
        return body

    try:
        return json.loads(body)
    except json.JSONDecodeError:
        sys.stderr.write(f"{endpoint} returned something that is not JSON:\n{body[:400]}\n")
        sys.exit(1)


def clip(text, limit=MAX_CHARS):
    if len(text) <= limit:
        return text

    return text[:limit] + f"\n… truncated ({len(text) - limit} more characters)"


def show(path, line=None):
    """A source reference in the shape the corpus uses, so it can be checked."""
    return f"{path}:{line}" if line is not None else path


def cmd_health(args):
    data = call(args.base_url, "health", timeout=DEFAULT_TIMEOUT)

    print(json.dumps(data, indent=2))

    return 0


def cmd_search(args):
    query = " ".join(args.query)

    data = call(args.base_url, "search", {"q": query, "k": args.k}, timeout=DEFAULT_TIMEOUT)

    results = data.get("results") or []

    if not results:
        print(f"No passages for '{query}' ({data.get('mode', '?')} search).")
        print("Try different words: the index is keyword + semantic over the corpus.")
        return 0

    print(f"{data.get('count', len(results))} passage(s) for '{query}' "
          f"[{data.get('mode', '?')}]\n")

    for i, hit in enumerate(results, 1):
        score = hit.get("score")
        shown = f"  (score {score:.3f})" if isinstance(score, (int, float)) else ""
        print(f"{i}. {show(hit.get('path'), hit.get('start_line'))}{shown}")
        if hit.get("heading"):
            print(f"   {hit['heading']}")
        snippet = (hit.get("snippet") or "").strip()
        if snippet:
            print(f"   {snippet}")
        print()

    print("Cite what you use as path:line. Quote from the passage, not from memory.")
    print("This always returns its top k, so a weak passage still arrives looking like an "
          "answer —\nread the snippet before trusting it. If nothing fits, say so rather "
          "than using the nearest hit.")

    return 0


def cmd_ask(args):
    try:
        data = call(args.base_url, "ask", {"q": " ".join(args.question)}, timeout=args.timeout)
    except SystemExit:
        # call() already reported it; say why this one is different, since a run is the
        # usual caller and the usual cause is the run's own script budget, not the service.
        sys.stderr.write(
            f"\n`ask` runs a model, so it can take minutes. An engine kills a skill script\n"
            f"at SKILL_SCRIPT_TIMEOUT (default 60s) and reports the script as failed — if\n"
            f"that is what happened, use `search` instead, which answers in under a second.\n"
        )
        raise

    answer = data.get("answer") or data.get("text") or ""
    print(clip(answer.strip()) if answer else json.dumps(data, indent=2))

    citations = data.get("sources") or data.get("citations") or []
    if citations:
        print("\nSources:")
        for citation in citations:
            if isinstance(citation, dict):
                where = show(citation.get("path"), citation.get("start_line"))
                heading = citation.get("heading")
                print(f"  {where}" + (f" — {heading}" if heading else ""))
            else:
                print(f"  {citation}")

        print("\nThese are what the service retrieved. If you are going to rely on an "
              "answer,\nread the source with `search` or `doc` and cite it as path:line — "
              "the prose above\nis a summary, and summaries drift.")

    if data.get("note"):
        print(f"\nNote from the service: {data['note']}")

    return 0


def cmd_map(args):
    # `/map` answers with the corpus's own map document (markdown), not JSON — the same
    # shape as `/doc`.
    body = call(args.base_url, "map", timeout=DEFAULT_TIMEOUT, raw=True)

    print(clip(body))

    return 0


def cmd_list(args):
    """What documents exist. Guessing a path and getting a 404 is the commonest wasted step."""
    data = call(args.base_url, "manifest", timeout=DEFAULT_TIMEOUT)

    documents = data.get("documents") or []

    if args.dir:
        prefix = args.dir.strip("/") + "/"
        documents = [d for d in documents if str(d.get("path", "")).startswith(prefix)]

    if args.json:
        print(json.dumps(documents, indent=2))
        return 0

    if not documents:
        where = f" under {args.dir}" if args.dir else ""
        print(f"No documents{where}. A fresh corpus is empty: write one with kb_write.py.")
        return 0

    current = None

    for document in sorted(documents, key=lambda d: str(d.get("path"))):
        path = str(document.get("path") or "")
        folder = path.rsplit("/", 1)[0] if "/" in path else "(root)"

        if folder != current:
            current = folder
            print(f"{folder}/")

        print(f"   {path.rsplit('/', 1)[-1]:<42} {document.get('bytes', 0):>7} B  {document.get('title') or ''}")

    print(f"\n{len(documents)} document(s). Read one whole: kb.py get <path>")

    return 0


def cmd_doc(args):
    body = call(args.base_url, "doc", {"path": args.path}, timeout=DEFAULT_TIMEOUT, raw=True)

    # The service answers with the document itself; an error comes back as JSON, so a
    # body that parses as an object carrying `error` is an error and not a document.
    if body.lstrip().startswith("{"):
        try:
            data = json.loads(body)
            if isinstance(data, dict) and data.get("error"):
                sys.stderr.write(f"{data['error']}\n")
                return 1
        except json.JSONDecodeError:
            pass

    lines = body.splitlines()

    if args.lines:
        start, _, end = args.lines.partition("-")
        lo = max(1, int(start or 1))
        hi = int(end) if end else len(lines)

        if lo > len(lines):
            sys.stderr.write(f"{args.path} has {len(lines)} line(s); {lo} is past the end.\n")
            return 1

        print(f"{args.path} lines {lo}-{hi} of {len(lines)}\n")
        lines = lines[lo - 1:hi]
    else:
        print(f"{args.path} ({len(lines)} lines)\n")

    print(clip("\n".join(lines)))

    return 0


def main():
    parser = argparse.ArgumentParser(
        prog="kb.py",
        description="Query your organisation's knowledge base service (read-only).",
    )
    parser.add_argument("--url", help="service base URL, e.g. http://eskb:8711")

    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("health", help="service status and index sizes").set_defaults(func=cmd_health)
    sub.add_parser("map", help="the corpus map: what is in the knowledge base").set_defaults(func=cmd_map)

    p_search = sub.add_parser("search", help="ranked passages with provenance — prefer this")
    # The engine splits `args` on spaces and re-quotes each token, so a quoted phrase
    # cannot survive the trip. Taking the query as one-or-more words and joining them is
    # the only form that works from a run: `search nginx port 444` is passed through whole.
    p_search.add_argument("query", nargs="+")
    p_search.add_argument("--k", type=int, default=5, help="how many passages (default 5)")
    p_search.set_defaults(func=cmd_search)

    p_ask = sub.add_parser("ask", help="retrieve, then answer with citations (SLOW — runs a model)")
    p_ask.add_argument("question", nargs="+")
    p_ask.add_argument("--timeout", type=int, default=ASK_TIMEOUT,
                       help=f"how long to wait (default {ASK_TIMEOUT}s); a run's script budget "
                            "is usually the real limit")
    p_ask.set_defaults(func=cmd_ask)

    p_list = sub.add_parser("list", help="what documents exist (optionally under a folder)")
    p_list.add_argument("--dir", help="only this folder, e.g. operations")
    p_list.add_argument("--json", action="store_true")
    p_list.set_defaults(func=cmd_list)

    # `doc` and `get` are the same command: "get" is the word a small model reaches for first.
    for name in ("doc", "get"):
        p_doc = sub.add_parser(name, help="read one corpus document")
        p_doc.add_argument("path")
        p_doc.add_argument("--lines", help="a range, e.g. 1-40")
        p_doc.set_defaults(func=cmd_doc)

    args = parser.parse_args()
    args.base_url = resolve_base_url(args.url)

    return args.func(args)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except KeyboardInterrupt:
        sys.exit(130)
    except BrokenPipeError:
        # Whatever was reading us went away first (a pipe closed early, or the engine
        # killed the process at its timeout). That is not this script's failure, and a
        # traceback on stderr would read as one. Point stdout at devnull so the
        # interpreter's final flush does not raise either.
        try:
            devnull = os.open(os.devnull, os.O_WRONLY)
            os.dup2(devnull, sys.stdout.fileno())
        except Exception:
            pass

        sys.exit(0)