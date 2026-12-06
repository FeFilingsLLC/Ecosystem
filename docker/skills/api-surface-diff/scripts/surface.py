#!/usr/bin/env python3
"""surface.py — the HTTP surface of a repository, and the diff between two of them.

    surface.py <repo>                 list the routes it declares
    surface.py <repo> --json
    surface.py --diff <old-repo> <new-repo>

The migration question is never "is this code different" — it is "which of these endpoints has no
counterpart in the new backend". So this reads route DECLARATIONS (the cheap, reliable signal) and
compares them by method and by a normalised path, so `/users/{id}` and `/users/<int:id>` are the same
endpoint and `/users/42` in a test is not an endpoint at all.

It is a scanner, not a compiler: a router built at run time (a table, a loop, a config file) will not
appear. Say so in the report rather than presenting a partial list as complete.
"""
import argparse
import json
import os
import re
import sys

SKIP_DIRS = {".git", "node_modules", "bin", "obj", "dist", "build", "target", ".venv", "venv",
             "__pycache__", ".idea", ".vs", "packages", ".gradle", "out", ".next", "test", "tests",
             "spec", "__tests__", "fixtures", "samples", "examples"}

SOURCE_EXTENSIONS = {".cs", ".java", ".kt", ".py", ".js", ".ts", ".jsx", ".tsx", ".go", ".php", ".rb"}

# (regex, method group or literal, path group) — one entry per framework this estate has met.
SIGNATURES = [
    # Minimal API: app.MapGet("/x/{id}", ...)
    (re.compile(r"""\.Map(Get|Post|Put|Patch|Delete)\(\s*"([^"]+)\""""), 1, 2),
    # ASP.NET attributes: [HttpGet("{id}")]
    (re.compile(r"""\[Http(Get|Post|Put|Patch|Delete)(?:\(\s*"([^"]*)"\s*\))?\]"""), 1, 2),
    # Spring: @GetMapping("/x")
    (re.compile(r"""@(Get|Post|Put|Patch|Delete|Request)Mapping\(\s*(?:value\s*=\s*)?"([^"]*)\""""), 1, 2),
    # Flask / FastAPI: @app.get("/x")
    (re.compile(r"""@(?:app|router|bp|api)\.(get|post|put|patch|delete)\(\s*['"]([^'"]+)['"]""", re.I), 1, 2),
    # Express: router.get('/x', ...)
    (re.compile(r"""\b(?:router|app)\.(get|post|put|patch|delete)\(\s*['"`]([^'"`]+)['"`]""", re.I), 1, 2),
    # NestJS: @Get('x')
    (re.compile(r"""@(Get|Post|Put|Patch|Delete)\(\s*\{?\s*['"]([^'"]+)['"]"""), 1, 2),
]

PARAM = re.compile(r"(\{[^}/]+\}|<[^>/]+>|:[A-Za-z_][A-Za-z0-9_]*|\$[A-Za-z_][A-Za-z0-9_]*)")


def normalise(path):
    """`/users/{id}` == `/users/<int:id>` == `/users/:id` -> `/users/{param}`."""
    cleaned = PARAM.sub("{param}", (path or "").strip())
    cleaned = re.sub(r"/+", "/", cleaned)

    if len(cleaned) > 1:
        cleaned = cleaned.rstrip("/")

    return cleaned if cleaned.startswith("/") else "/" + cleaned


def looks_like_path(text):
    return bool(text) and (text.startswith("/") or text.startswith("~/"))


def walk(root):
    for base, dirs, files in os.walk(root):
        dirs[:] = [d for d in dirs if d not in SKIP_DIRS and not d.startswith(".")]

        for name in files:
            yield os.path.join(base, name)


def extract(root):
    found = {}

    for path in walk(root):
        if os.path.splitext(path)[1].lower() not in SOURCE_EXTENSIONS:
            continue

        rel = os.path.relpath(path, root)

        try:
            with open(path, encoding="utf-8", errors="ignore") as handle:
                text = handle.read()
        except OSError:
            continue

        for pattern, method_group, path_group in SIGNATURES:
            for match in pattern.finditer(text):
                method = (match.group(method_group) or "").upper()
                route = match.group(path_group)

                if method == "REQUEST":
                    method = "ANY"
                if not looks_like_path(route):
                    continue

                line = text.count("\n", 0, match.start()) + 1
                key = "%s %s" % (method, normalise(route))

                if key not in found:
                    found[key] = "%s:%d" % (rel, line)

    return found


def main():
    parser = argparse.ArgumentParser(description="the HTTP surface of a repository, or the diff of two")
    parser.add_argument("repo", nargs="?")
    parser.add_argument("--diff", nargs=2, metavar=("OLD", "NEW"))
    parser.add_argument("--json", action="store_true")
    args = parser.parse_args()

    if args.diff:
        old_root, new_root = args.diff

        for root in (old_root, new_root):
            if not os.path.isdir(root):
                print("surface: %s is not a directory" % root, file=sys.stderr)
                return 2

        old = extract(old_root)
        new = extract(new_root)

        matched = sorted(set(old) & set(new))
        missing = sorted(set(old) - set(new))
        added = sorted(set(new) - set(old))

        if args.json:
            print(json.dumps({"matched": matched, "missing": missing, "added": added}, indent=2))
            return 0

        print("old: %d route(s)   new: %d route(s)\n" % (len(old), len(new)))
        print("MATCHED  %d" % len(matched))
        for key in matched:
            print("   %-28s %s  ->  %s" % (key, old[key], new[key]))

        print("\nMISSING  %d   (declared by the old backend, absent from the new one)" % len(missing))
        for key in missing:
            print("   %-28s %s" % (key, old[key]))

        print("\nADDED    %d   (new backend only — a decision, or a gap in this scan)" % len(added))
        for key in added:
            print("   %-28s %s" % (key, new[key]))

        print("\nEvery MISSING row is either work or a deliberate retirement. Neither this scan nor an "
              "agent can tell which: put the question on the card and let a person answer it.")

        return 0

    if not args.repo:
        parser.error("give a repository, or --diff OLD NEW")

    if not os.path.isdir(args.repo):
        print("surface: %s is not a directory" % args.repo, file=sys.stderr)
        return 2

    routes = extract(args.repo)

    if args.json:
        print(json.dumps(routes, indent=2))
        return 0

    if not routes:
        print("no route declarations found in %s." % args.repo)
        print("Either it declares none, or its router is built at run time (a table, a loop, config). "
              "Say which in the report — a partial list presented as complete is worse than none.")
        return 0

    for key in sorted(routes):
        print("%-28s %s" % (key, routes[key]))

    print("\n%d route(s). This is a static scan: routes assembled at run time are not here."
          % len(routes))

    return 0


if __name__ == "__main__":
    sys.exit(main())
