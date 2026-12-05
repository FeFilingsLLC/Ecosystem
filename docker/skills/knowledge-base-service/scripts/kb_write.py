#!/usr/bin/env python3
"""Read the knowledge base's write surface, and write to it.

    kb_write.py <path> --content-file <file>     [--message "why"] [--base <sha>]
    kb_write.py <path> --content -               # body from stdin
    kb_write.py <path> --append-file <file> [--section "Heading"]
    kb_write.py <path> --append "one paragraph"
    kb_write.py <path> --history                 # what changed, newest first
    kb_write.py <path> --revert <commit>         # go back to that version
    kb_write.py --recent [N]                     # what changed across the corpus
    kb_write.py <path> --capabilities            # is writing even allowed here?
    kb_write.py --dirs                           # where a document may live

FOUR things must hold, in this order, and every refusal names the one in the way:

  1. the write gate   KB_WRITE_ENABLED=1 on the service (and, on a public edge, the edge's policy);
  2. the CSRF guard   header `X-KB-Write: 1` and `Content-Type: application/json` -- this tool sets
                      both, which is why an agent should use it rather than hand-rolled curl;
  3. the path guard   the path sits under one of the writable directories (see --dirs);
  4. concurrency      `baseSha` is the sha of the version you read. A stale one is REFUSED (409)
                      rather than overwriting somebody else's edit.

`--append` exists because rewriting a whole page to add a paragraph is how a small model loses the
rest of it: append reads the current text, adds one section at the end, and writes it back with the
sha it just read.

The actor is the `X-KB-User` header: set KB_ACTOR to your own agent id so the history names you.

A write lands as a file in the corpus, is committed to the corpus's git history, and the index picks
it up -- so a search run after a successful write is the proof it worked.
"""
import argparse
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request

DEFAULT_URL = "http://eskb:8711"
DEFAULT_DIRS = ("company", "infrastructure", "operations", "products")
ACTOR = os.environ.get("KB_ACTOR", "agent")
WRITE_HEADERS = {"X-KB-Write": "1", "Content-Type": "application/json", "X-KB-User": ACTOR}


def call(method, url, body=None, headers=None):
    data = json.dumps(body).encode() if body is not None else None
    request = urllib.request.Request(url, data=data, method=method)

    for key, value in (headers or {}).items():
        request.add_header(key, value)

    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return response.status, response.read().decode()
    except urllib.error.HTTPError as exc:
        return exc.code, exc.read().decode()
    except Exception as exc:                                     # noqa: BLE001
        return 0, str(exc)


def short_of(commit):
    return commit.get("short") or (commit.get("sha") or "")[:7]


def state_of(base_url, path):
    """The service's own record of a page: exists, sha, bytes, whether it may be written."""
    status, text = call("GET", base_url + "/api/stat?path=" + urllib.parse.quote(path))

    if status != 200:
        return {}

    try:
        return json.loads(text)
    except json.JSONDecodeError:
        return {}


def read_document(base_url, path):
    status, text = call("GET", base_url + "/doc?path=" + urllib.parse.quote(path))

    if status != 200:
        return None, text

    return text, None


def fail(message):
    print(f"kb_write: {message}", file=sys.stderr)

    return 1


def main():
    parser = argparse.ArgumentParser(description="read and write one knowledge base document")
    parser.add_argument("path", nargs="?", help="corpus path, e.g. operations/how-we-triage.md")
    parser.add_argument("--url", default=os.environ.get("KB_SEARCH_URL", DEFAULT_URL))
    parser.add_argument("--content-file", help="file holding the body")
    parser.add_argument("--content", help="the body itself, or - for stdin")
    parser.add_argument("--append-file", help="file whose text is appended as a new section")
    parser.add_argument("--append", help="text appended as a new section (quote it)")
    parser.add_argument("--section", default="Update", help="heading for --append (default: Update)")
    parser.add_argument("--message", default="write from the agent harness")
    parser.add_argument("--base", default=None,
                        help="sha of the version you read; omit only when creating a new page")
    parser.add_argument("--history", action="store_true", help="commits that touched this page")
    parser.add_argument("--revert", default=None, metavar="COMMIT", help="restore this revision")
    parser.add_argument("--recent", nargs="?", const="30", default=None, metavar="N",
                        help="recent commits across the corpus (default 30)")
    parser.add_argument("--capabilities", action="store_true", help="what this service allows")
    parser.add_argument("--dirs", action="store_true", help="list the writable directories")
    args = parser.parse_args()

    base_url = args.url.rstrip("/")

    if args.dirs:
        print("writable: " + ", ".join(DEFAULT_DIRS) + "  (Markdown only)")
        return 0

    if args.capabilities:
        status, text = call("GET", base_url + "/api/capabilities")
        print(status, text)
        return 0 if status == 200 else 1

    if args.recent is not None:
        try:
            limit = int(args.recent)
        except ValueError:
            return fail(f"--recent takes a number, not {args.recent!r}")

        status, text = call("GET", base_url + "/api/recent?limit=" + str(limit))

        if status != 200:
            return fail(f"recent failed ({status}): {text}")

        data = json.loads(text or "{}")

        for commit in data.get("commits") or []:
            print("%s  %s  %s" % (short_of(commit), (commit.get("date") or "")[:19],
                                  commit.get("subject") or ""))

        return 0

    if not args.path:
        parser.error("a corpus path is required (see --dirs)")

    # Refuse a path the service is certain to refuse, and say why here rather than after a round
    # trip. The service still has the last word: this is a courtesy, not the guard.
    first = args.path.split("/")[0]
    if first not in DEFAULT_DIRS and args.path != "START_HERE.md":
        return fail(f"'{args.path}' is outside the writable directories ({', '.join(DEFAULT_DIRS)}).")

    if args.history:
        status, text = call("GET", base_url + "/api/history?path=" + urllib.parse.quote(args.path))

        if status != 200:
            return fail(f"history failed ({status}): {text}")

        commits = json.loads(text or "{}").get("commits") or []

        if not commits:
            print(f"{args.path}: no history yet (a corpus that is not a git repository keeps none).")
            return 0

        for commit in commits:
            print("%s  %s  %s  %s" % (short_of(commit), (commit.get("date") or "")[:19],
                                      commit.get("author") or "", commit.get("subject") or ""))

        print("\nRestore one: kb_write.py %s --revert <sha>" % args.path)
        return 0

    if args.revert is not None:
        if not args.revert.strip():
            return fail("--revert needs a commit sha; run --history to see them.")

        status, text = call("POST", base_url + "/api/revert",
                            {"path": args.path, "rev": args.revert}, WRITE_HEADERS)

        print(status, text)
        return 0 if status == 200 else 1

    # ---------------------------------------------------------------- writes

    appending = args.append_file is not None or args.append is not None

    if appending and (args.content is not None or args.content_file):
        return fail("append and replace are different: give --append/--append-file OR --content/"
                    "--content-file, not both.")

    if appending:
        current, error = read_document(base_url, args.path)

        if current is None:
            # Appending to a page that does not exist would silently create a page with no context.
            return fail(f"{args.path} does not exist yet ({error}); write it first with --content-file, "
                        "then append.")

        if args.append_file:
            try:
                with open(args.append_file, encoding="utf-8") as handle:
                    addition = handle.read()
            except OSError as exc:
                return fail(f"cannot read {args.append_file} ({exc})")
        else:
            addition = sys.stdin.read() if args.append == "-" else args.append

        addition = addition or ""

        section = (args.section or "Update").strip()
        body = current.rstrip("\n") + "\n\n## " + section + "\n\n" + addition.strip() + "\n"
        message = args.message if args.message != "write from the agent harness" else f"append: {section}"
    else:
        if args.content_file:
            try:
                with open(args.content_file, encoding="utf-8") as handle:
                    body = handle.read()
            except OSError as exc:
                return fail(f"cannot read {args.content_file} ({exc})")
        elif args.content is not None:
            body = sys.stdin.read() if args.content == "-" else args.content
        else:
            parser.error("give --content-file, --content, --append or --append-file")

        message = args.message

    base_sha = args.base

    # Overwriting a page that already exists needs its current sha. Rather than make that a research
    # task, take it from the service -- and SAY SO, because a base taken at write time cannot detect
    # that somebody else changed the page between your read and your write.
    if base_sha is None:
        state = state_of(base_url, args.path)

        if state.get("exists") and state.get("sha"):
            base_sha = state["sha"]

            if not appending:
                print(f"note: base sha taken from the live file ({base_sha[:12]}); pass --base to pin "
                      "the version you actually read.", file=sys.stderr)

    payload = {"path": args.path, "content": body, "message": message, "baseSha": base_sha}
    status, text = call("POST", base_url + "/api/file", payload, WRITE_HEADERS)

    print(status, text)

    return 0 if status == 200 else 1


if __name__ == "__main__":
    sys.exit(main())
