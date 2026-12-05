#!/usr/bin/env python3
"""inventory.py — what is in this repository, in one page.

    inventory.py <repo> [--top 10] [--json]

Answers, without reading every file:
  * how big it is, and in what languages
  * how it builds (and with what)
  * where it starts (entry points)
  * the biggest files — usually where the logic is hiding
  * how many HTTP routes it declares (api-surface-diff lists them)

No dependencies: this has to run in a container that has python3 and nothing else.
"""
import argparse
import json
import os
import re
import sys

SKIP_DIRS = {".git", "node_modules", "bin", "obj", "dist", "build", "target", ".venv", "venv",
             "__pycache__", ".idea", ".vs", "packages", ".gradle", "out", ".next"}

LANGUAGES = {
    ".cs": "C#", ".java": "Java", ".kt": "Kotlin", ".js": "JavaScript", ".ts": "TypeScript",
    ".jsx": "JavaScript", ".tsx": "TypeScript", ".py": "Python", ".go": "Go", ".rs": "Rust",
    ".rb": "Ruby", ".php": "PHP", ".c": "C", ".h": "C", ".cpp": "C++", ".hpp": "C++",
    ".vb": "Visual Basic", ".sql": "SQL", ".sh": "Shell", ".ps1": "PowerShell",
    ".html": "HTML", ".css": "CSS", ".scss": "SCSS", ".md": "Markdown", ".json": "JSON",
    ".xml": "XML", ".yml": "YAML", ".yaml": "YAML", ".proto": "Protobuf",
}

BUILD_FILES = [
    "*.sln", "*.csproj", "*.fsproj", "pom.xml", "build.gradle", "build.gradle.kts",
    "settings.gradle", "settings.gradle.kts", "gradlew", "package.json", "tsconfig.json",
    "pyproject.toml", "setup.py", "requirements.txt", "go.mod", "Cargo.toml", "Gemfile",
    "composer.json", "Makefile", "Dockerfile", "docker-compose.yml", "docker-compose.yaml",
    "webpack.config.js", "vite.config.ts", "fabric.mod.json", "gradle.properties",
]

ENTRY_PATTERNS = [
    (re.compile(r"\bstatic\s+(?:async\s+)?(?:Task|void|int)\s+Main\s*\("), "C# Main"),
    (re.compile(r"public\s+static\s+void\s+main\s*\("), "Java main"),
    (re.compile(r"if\s+__name__\s*==\s*.{1,2}__main__.{1,2}\s*:"), "Python __main__"),
    (re.compile(r"^\s*func\s+main\s*\(\s*\)", re.M), "Go main"),
    (re.compile(r"@SpringBootApplication"), "Spring Boot app"),
    (re.compile(r"createApp\s*\(|ReactDOM\.(?:render|createRoot)\s*\("), "web bootstrap"),
]

ROUTE_PATTERNS = [
    re.compile(r"""\.(?:MapGet|MapPost|MapPut|MapPatch|MapDelete)\(\s*"([^"]+)\""""),
    re.compile(r"""\[Http(?:Get|Post|Put|Patch|Delete)(?:\(\s*"([^"]*)"\s*\))?\]"""),
    re.compile(r"""@(?:Get|Post|Put|Patch|Delete|Request)Mapping\(\s*(?:value\s*=\s*)?"([^"]*)\""""),
    re.compile(r"""@(?:app|router|bp)\.(?:get|post|put|patch|delete)\(\s*['"]([^'"]+)['"]"""),
    re.compile(r"""\brouter\.(?:get|post|put|patch|delete)\(\s*['"`]([^'"`]+)['"`]"""),
    re.compile(r"""@(?:Get|Post|Put|Patch|Delete)\(\s*\{?\s*['"]([^'"]+)['"]"""),
]


def matches_build_file(name):
    lowered = name.lower()

    for pattern in BUILD_FILES:
        if pattern.startswith("*."):
            if lowered.endswith(pattern[1:]):
                return True
        elif lowered == pattern.lower():
            return True

    return False


def walk(root):
    for base, dirs, files in os.walk(root):
        dirs[:] = [d for d in dirs if d not in SKIP_DIRS and not d.startswith(".")]

        for name in files:
            yield os.path.join(base, name)


def scan(root, top):
    languages = {}
    build = []
    entries = []
    biggest = []
    routes = 0
    total_files = 0
    total_bytes = 0

    for path in walk(root):
        try:
            size = os.path.getsize(path)
        except OSError:
            continue

        total_files += 1
        total_bytes += size

        name = os.path.basename(path)
        ext = os.path.splitext(name)[1].lower()

        if matches_build_file(name):
            build.append(os.path.relpath(path, root))

        if ext in LANGUAGES:
            languages[LANGUAGES[ext]] = languages.get(LANGUAGES[ext], 0) + 1

        biggest.append((size, os.path.relpath(path, root)))

        if ext not in {".cs", ".java", ".py", ".go", ".js", ".ts", ".kt"} or size >= 2_000_000:
            continue

        try:
            with open(path, encoding="utf-8", errors="ignore") as handle:
                text = handle.read()
        except OSError:
            continue

        for pattern, label in ENTRY_PATTERNS:
            if pattern.search(text):
                entries.append([label, os.path.relpath(path, root)])
                break

        for pattern in ROUTE_PATTERNS:
            routes += len(pattern.findall(text))

    biggest.sort(reverse=True)

    return {
        "root": os.path.abspath(root),
        "files": total_files,
        "bytes": total_bytes,
        "languages": dict(sorted(languages.items(), key=lambda item: -item[1])),
        "build_files": sorted(build),
        "entry_points": entries[:12],
        "biggest": [[path, size] for size, path in biggest[:top]],
        "declared_routes": routes,
    }


def main():
    parser = argparse.ArgumentParser(description="what is in this repository, in one page")
    parser.add_argument("repo")
    parser.add_argument("--top", type=int, default=10)
    parser.add_argument("--json", action="store_true")
    args = parser.parse_args()

    if not os.path.isdir(args.repo):
        print("inventory: %s is not a directory" % args.repo, file=sys.stderr)
        return 2

    report = scan(args.repo, args.top)

    if args.json:
        print(json.dumps(report, indent=2))
        return 0

    print(report["root"])
    print("%s file(s), %.1f MB\n" % (format(report["files"], ","), report["bytes"] / 1048576.0))

    print("languages (by file count)")
    for language, count in list(report["languages"].items())[:10]:
        print("   %-16s %6d" % (language, count))

    print("\nbuilds with")
    if report["build_files"]:
        for path in report["build_files"][:12]:
            print("   " + path)
    else:
        print("   (nothing recognised - no solution, project, package or make file)")

    print("\nentry points")
    if report["entry_points"]:
        for label, path in report["entry_points"]:
            print("   %-18s %s" % (label, path))
    else:
        print("   (none found - a library, or a framework this scan does not know)")

    print("\ndeclared HTTP routes: %d  (list them with api-surface-diff)" % report["declared_routes"])

    print("\nbiggest files")
    for path, size in report["biggest"]:
        print("   %8.0f KB  %s" % (size / 1024.0, path))

    print("\nnext: write this into a KB page, then diff the route table against the target backend.")

    return 0


if __name__ == "__main__":
    sys.exit(main())
