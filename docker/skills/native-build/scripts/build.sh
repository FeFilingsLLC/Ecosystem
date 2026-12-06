#!/usr/bin/env bash
# Build the native library (and its JNI wrapper) for every target in build/matrix.json.
#
#   ./build.sh                        # every target, verified
#   ./build.sh linux-x64 windows-x64   # named targets only
#   ./build.sh --list                  # what this contract can build
#   ./build.sh --images                # (re)build the builder images, pinned by matrix.json
#   ./build.sh --deliver-to DIR        # also lay out a delivery folder (jar + natives + jniLibs)
#
# ⚠️ NOTHING IS INSTALLED ON THE HOST. Every compiler lives in a pinned image named by matrix.json; the host
# needs only a reachable Docker daemon. That is what makes the versions identical on the laptop, on a builder
# box and in CI — see docs/sockets.md for reaching the daemon in a locked-down environment.
set -euo pipefail

cd "$(dirname "$0")"

MATRIX="build/matrix.json"
DELIVER=""
WANT=()
IMAGES=0

usage() { sed -n '2,12p' "$0" | sed 's/^# \{0,1\}//'; }

# ⚠️ python3 or python: the name differs between WSL, Linux and a git-bash install, and the build itself does not
# care which one reads the matrix.
if command -v python3 >/dev/null; then
    PY=python3
elif command -v python >/dev/null; then
    PY=python
else
    echo "!! python3 (or python) is needed to read $MATRIX"
    exit 1
fi

while [ $# -gt 0 ]; do
    case "$1" in
        --list)          $PY tools/matrix.py list ;;
        --images)        IMAGES=1; shift ;;
        --deliver-to)    DELIVER="${2:?--deliver-to needs a directory}"; shift 2 ;;
        -h|--help)       usage; exit 0 ;;
        -*)              echo "unknown option [$1]"; usage; exit 2 ;;
        *)               WANT+=("$1"); shift ;;
    esac
done

if ! docker info >/dev/null 2>&1; then
    cat >&2 <<'EOF'
!! no Docker daemon reachable.

   The builders are container images on purpose: the host installs no compiler, so the versions are identical
   everywhere. If the daemon is there but the socket is not visible to this shell, docs/sockets.md has the
   three ways to fix it (mounted socket, TCP endpoint, rootless) and what to do if the environment forbids all
   three. Nothing here needs a compiler on the host.
EOF
    exit 1
fi

if [ "$IMAGES" = "1" ]; then
    $PY tools/matrix.py images | while read -r image dockerfile tag; do
        echo "== image $image ($dockerfile)"
        docker build -f "$dockerfile" -t "$tag" .
    done
    exit 0
fi

# ⚠️ TWO BRANCHES, NOT "${WANT[@]:-}". Under `set -u` an empty array expands to ONE EMPTY STRING, so
# `matrix.py targets ""` filters every row out and the script builds nothing while reporting success — a silent
# no-op is the worst possible answer from a build.
if [ ${#WANT[@]} -eq 0 ]; then
    TARGETS=$($PY tools/matrix.py targets)
else
    for want in "${WANT[@]}"; do
        $PY tools/matrix.py has "$want" || { echo "!! no target [$want] in $MATRIX"; exit 2; }
    done

    TARGETS=$($PY tools/matrix.py targets "${WANT[@]}")
fi

[ -n "$TARGETS" ] || { echo "!! nothing to build — $MATRIX has no matching targets"; exit 2; }

mkdir -p dist

while read -r line; do
    [ -z "$line" ] && continue

    # target os arch image artifact jniLibs glibc androidApi — positional, because a `read ... <<EOF` inside
    # this loop eats the loop's own stdin and silently leaves every variable empty.
    set -- $line
    # ⚠️ ${n:-} on the tail fields: a non-android row has no API level, so `set --` drops the empty field and
    # `set -u` would abort on an unset $8.
    TARGET=${1:?} OS=$2 ARCH=$3 IMAGE=$4 ARTIFACT=$5 JNILIBS=${6:-} GLIBC=${7:-none} API=${8:-}

    echo
    echo "===== $TARGET ($OS/$ARCH) — $IMAGE"

    # ⚠️ --user $(id -u):$(id -g) IS NOT COSMETIC. Without it every artifact lands in the repository owned by
    # root, and the next build cannot overwrite or delete it — the failure looks like a permissions bug in the
    # project rather than what it is. HOME points at /tmp because javac writes a cache under it.
    docker run --rm \
        --user "$(id -u):$(id -g)" -e HOME=/tmp \
        -v "$PWD:/work" -w /work \
        -e TARGET="$TARGET" -e OS="$OS" -e ARCH="$ARCH" -e ARTIFACT="$ARTIFACT" \
        -e GLIBC_FLOOR="$GLIBC" -e ANDROID_API="$API" \
        -e LIBRARY="$($PY tools/matrix.py field library)" \
        "$IMAGE" sh build/inside.sh
done <<< "$TARGETS"

if [ -n "$DELIVER" ]; then
    $PY tools/deliver.py --dist dist --out "$DELIVER" --matrix "$MATRIX"
fi

echo
echo "== done. artifacts are under dist/. A delivery layout needs --deliver-to DIR."
