#!/usr/bin/env python3
"""Read build/matrix.json for the shell scripts.

⚠️ THIS EXISTS SO THE MATRIX IS READ, NOT RE-PARSED. build.sh, build.ps1 and the delivery step all ask this
file the same questions; if a target is added, every one of them sees it. Standard library only: the host is
whatever the laptop happens to be, and a build contract that needs a pip install is a build contract nobody runs.
"""
import json
import os
import sys

# ⚠️ Resolved beside this file, not from the caller's working directory: an agent that runs
# `python3 tools/matrix.py list` from anywhere must get the contract, not a FileNotFoundError.
MATRIX = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "build", "matrix.json")

OS_DOCKERFILE = {
    "linux": "build/images/linux.Dockerfile",
    "windows": "build/images/windows.Dockerfile",
    "android": "build/images/android.Dockerfile",
}


def load():
    with open(MATRIX) as handle:
        return json.load(handle)


def rows(matrix):
    baseline = matrix.get("baseline", {})
    glibc = baseline.get("glibc", "none")
    api = str(baseline.get("androidApi", ""))

    for name, target in matrix["targets"].items():
        yield {
            "target": name,
            "os": target["os"],
            "arch": target["arch"],
            "image": target["image"],
            "artifact": target["artifact"],
            "jniLibs": target.get("jniLibs") or "-",
            "glibc": glibc,
            "api": api if target["os"] == "android" else "",
        }


def main():
    if len(sys.argv) < 2:
        print("usage: matrix.py list|targets|has <target>|field <name>|images")
        return 2

    command = sys.argv[1]
    matrix = load()

    if command == "list":
        print(f"{'target':22} {'os':8} {'arch':8} {'artifact':14} {'jniLibs':12} image")
        for row in rows(matrix):
            print(f"{row['target']:22} {row['os']:8} {row['arch']:8} {row['artifact']:14} "
                  f"{row['jniLibs']:12} {row['image']}")
        baseline = matrix.get("baseline", {})
        print(f"\nglibc baseline {baseline.get('glibc')} · android API {baseline.get('androidApi')}")
        return 0

    if command == "targets":
        # Optional filter: `matrix.py targets linux-x64 windows-x64` prints only those rows, so the caller never
        # has to reassemble a row from a name — that is how a target ended up passed as a bare name once already.
        wanted = set(sys.argv[2:])

        for row in rows(matrix):
            if wanted and row["target"] not in wanted:
                continue
            print(" ".join([row["target"], row["os"], row["arch"], row["image"], row["artifact"],
                            row["jniLibs"], row["glibc"], row["api"]]))
        return 0

    if command == "has":
        wanted = sys.argv[2] if len(sys.argv) > 2 else ""
        return 0 if wanted in matrix["targets"] else 2

    if command == "field":
        name = sys.argv[2] if len(sys.argv) > 2 else ""
        value = matrix.get(name)
        if value is None:
            print(f"!! no field [{name}] in {MATRIX}", file=sys.stderr)
            return 2
        print(value)
        return 0

    if command == "images":
        seen = set()
        for row in rows(matrix):
            if row["image"] in seen:
                continue
            seen.add(row["image"])
            print(row["image"], OS_DOCKERFILE[row["os"]], row["image"])
        return 0

    print(f"unknown command [{command}]", file=sys.stderr)
    return 2


if __name__ == "__main__":
    try:
        sys.exit(main())
    except BrokenPipeError:
        # `| head` closes the pipe; that is not an error worth a traceback in an agent's transcript.
        sys.exit(0)
