#!/usr/bin/env python3
"""Lay out a delivery folder from dist/.

  lib/<lib>.jar                  the classes, host-independent
  natives/<target>/<artifact>    the desktop binaries, loaded with -Djava.library.path
  android/jniLibs/<abi>/<file>   what is copied into the app's jniLibs by hand
  manifest.json                  every artifact with its sha256, size and the commit it was built from

⚠️ THE JAR CARRIES NO NATIVES ON PURPOSE. The application installs them (jniLibs on Android, natives/<target>/
on the desktop), so a jar that also unpacked its own copy would give you two candidates and a bug that depends
on load order.

⚠️ NOTHING IS WRITTEN UNTIL EVERY ARTIFACT IS ACCOUNTED FOR. A delivery is what the customer's app installs; a
jar beside one native is not a smaller delivery, it is a broken one that fails only on the platforms that are
missing. The output folder is also never wiped: it may be the app's own project directory.

⚠️ THE JAR IS WRITTEN BY ZIPFILE, NOT `jar`. A valid jar is a zip with META-INF/MANIFEST.MF first; using the
standard library means the delivery step needs no JDK on the host, which is the same rule the build follows.
"""
import argparse
import hashlib
import json
import os
import subprocess
import sys
import time
import zipfile


def sha256(path):
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def commit():
    try:
        return subprocess.check_output(["git", "rev-parse", "--short", "HEAD"],
                                       stderr=subprocess.DEVNULL).decode().strip()
    except Exception:
        return None


def class_files(classes_dir):
    for root, _, files in os.walk(classes_dir):
        for name in files:
            if name.endswith(".class"):
                yield os.path.join(root, name)


# ⚠️ A FIXED TIMESTAMP AND A SORTED ORDER, or the same sources produce a different jar on every run (javac
# rewrites the .class files, and zip stores their mtime). A jar whose hash changes when nothing changed cannot
# be compared between two machines, which is the whole point of shipping a manifest.
_ZIP_EPOCH = (1980, 1, 1, 0, 0, 0)


def build_jar(classes_dir, out_path, library):
    with zipfile.ZipFile(out_path, "w", zipfile.ZIP_DEFLATED) as jar:
        def add(name, data=None, path=None):
            info = zipfile.ZipInfo(name, date_time=_ZIP_EPOCH)
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o644 << 16
            jar.writestr(info, data if data is not None else open(path, "rb").read())

        add("META-INF/MANIFEST.MF",
            data=f"Manifest-Version: 1.0\nImplementation-Title: {library}\n".encode())

        for full in sorted(class_files(classes_dir), key=lambda p: os.path.relpath(p, classes_dir)):
            add(os.path.relpath(full, classes_dir), path=full)


def destination_for(out, target, artifact):
    if target.get("jniLibs"):
        return os.path.join(out, "android", "jniLibs", target["jniLibs"], artifact)

    return os.path.join(out, "natives", target["name"], artifact)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--dist", default="dist")
    parser.add_argument("--out", required=True)
    parser.add_argument("--matrix",
                        default=os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "build", "matrix.json"))
    parser.add_argument("--classes", default="java/out")
    parser.add_argument("--allow-missing", action="store_true",
                        help="write a partial delivery on purpose when a target has no artifact")
    args = parser.parse_args()

    with open(args.matrix) as handle:
        matrix = json.load(handle)

    library = matrix["library"]
    classes = list(class_files(args.classes))

    # ---------------------------------------------------------------- plan (nothing written yet)
    if not classes:
        print(f"!! no compiled classes in {args.classes} — there is nothing to put in the jar", file=sys.stderr)
        return 2

    plan = []
    missing = []

    for name, target in matrix["targets"].items():
        source = os.path.join(args.dist, name, target["artifact"])

        if not os.path.isfile(source):
            print(f"!! {name}: {source} is missing — was that target built?", file=sys.stderr)
            missing.append(name)
            continue

        plan.append({
            "kind": "native", "target": name, "os": target["os"], "arch": target["arch"],
            "source": source, "path": destination_for(args.out, dict(target, name=name), target["artifact"]),
        })

    if missing and not args.allow_missing:
        print(f"\n!! delivery INCOMPLETE — {len(missing)} target(s) not built: {', '.join(missing)}\n"
              f"   {args.out} was left untouched. Build the targets, or pass --allow-missing for a partial "
              f"delivery on purpose.", file=sys.stderr)
        return 2

    # ---------------------------------------------------------------- write
    jar_path = os.path.join(args.out, "lib", f"{library}.jar")
    os.makedirs(os.path.dirname(jar_path), exist_ok=True)
    build_jar(args.classes, jar_path, library)

    entries = [{"kind": "jar", "path": os.path.relpath(jar_path, args.out),
                "bytes": os.path.getsize(jar_path), "sha256": sha256(jar_path)}]

    for item in plan:
        os.makedirs(os.path.dirname(item["path"]), exist_ok=True)

        with open(item["source"], "rb") as source, open(item["path"], "wb") as sink:
            sink.write(source.read())

        entries.append({"kind": "native", "target": item["target"], "os": item["os"], "arch": item["arch"],
                        "path": os.path.relpath(item["path"], args.out),
                        "bytes": os.path.getsize(item["path"]), "sha256": sha256(item["path"])})

    manifest = {
        "library": library,
        "builtAt": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "commit": commit(),
        "baseline": matrix.get("baseline", {}),
        "complete": not missing,
        "artifacts": entries,
    }

    with open(os.path.join(args.out, "manifest.json"), "w") as handle:
        json.dump(manifest, handle, indent=2)

    print(f"== delivery written to {args.out}" + (" (PARTIAL)" if missing else ""))
    for entry in entries:
        print(f"   {entry['path']:52} {entry['bytes']:>10} bytes  {entry['sha256'][:16]}")
    print("   manifest.json")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except BrokenPipeError:
        sys.exit(0)
