#!/bin/bash
# ============================================================
# package-release.sh — build an UPDATE archive for an installation that already exists.
#
#   bash scripts/package-release.sh <out-dir> <version>
#
# The difference from package-bundle.sh: that one is a fresh install for a machine that has nothing.
# This one is for a machine already running Ecosystem, whose state, secrets, corpus and .env must
# survive. So it ships:
#
#   update.sh            --check / --import / --rollback
#   release.env          the version, the image names, and the ID of every image in this release
#   images/*.tar.gz      the images (update.sh loads ONLY the ones whose ID differs)
#   config/              the files a release owns: docker-compose.yml, nginx/, scripts/
#   RELEASE-NOTES.md     what changed and what to verify
#   SHA256SUMS           so a truncated copy is caught before anything runs
#
# The install keeps its own state/, secrets/, kb/, config/, repos/, tls/ and .env. None of those are in
# this archive and none of them are read by it.
# ============================================================
set -euo pipefail

OUT="${1:?usage: package-release.sh <out-dir> <version> [source-tag]}"
VERSION="${2:?usage: package-release.sh <out-dir> <version> [source-tag]}"
SOURCE_TAG="${3:-prod}"
# ⚠️ --only ships a DELTA. Services not named keep the image the installation already has: their
# image file is left out AND their IMAGE_ID_ line is not written, which is exactly what update.sh
# already treats as "no image in this release, skipped". The saving is the point — an update archive
# carrying all eight images is 961 MB whether one service changed or eight did.
ONLY=""

cd "$(dirname "$0")/.."
ROOT="$(pwd)"

BUNDLE_REGISTRY="ecosystem-local"
BUNDLE_TAG="prod"
SERVICES="llmproxy esengine esroutine escentral esprojects eskb vault seed"

shift 3 2>/dev/null || true
while [ $# -gt 0 ]; do
    case "$1" in
        --only) ONLY="${2:?--only needs a value}"; shift 2 ;;
        *) echo "!! unknown argument $1" >&2; exit 2 ;;
    esac
done

STAGE="$(mktemp -d)"
NAME="ecosystem-update-$VERSION"
RELEASE="$STAGE/$NAME"

mkdir -p "$RELEASE/images" "$RELEASE/config"

echo "== exporting images"
{
    echo "RELEASE=$VERSION"
    echo "BUNDLE_REGISTRY=$BUNDLE_REGISTRY"
    echo "BUNDLE_TAG=$BUNDLE_TAG"
    echo "SERVICES=\"$SERVICES\""
} > "$RELEASE/release.env"

omitted=""
for service in $SERVICES; do
    # ⚠️ The archive's images are tagged with the RELEASE, not with :prod. Retagging :prod at packaging
    # time would move the very tag an installed stack is running from — the update would appear to have
    # happened before it was imported, and --check could no longer see a difference.
    source="$BUNDLE_REGISTRY/ecosystem-$service:$SOURCE_TAG"
    docker image inspect "$source" >/dev/null 2>&1 || source="$BUNDLE_REGISTRY/ecosystem-$service:$BUNDLE_TAG"
    docker image inspect "$source" >/dev/null 2>&1 || { echo "!! no image for $service — build it first" >&2; exit 1; }

    if [ -n "$ONLY" ] && ! echo " $ONLY " | grep -q " $service "; then
        omitted="$omitted $service"
        printf '   %-10s unchanged in this release, not shipped\n' "$service"
        continue
    fi

    docker tag "$source" "$BUNDLE_REGISTRY/ecosystem-$service:$VERSION"
    image="$BUNDLE_REGISTRY/ecosystem-$service:$VERSION"

    docker save "$image" | gzip -1 > "$RELEASE/images/$service.tar.gz"

    image_id="$(docker image inspect -f '{{.Id}}' "$image")"
    echo "IMAGE_ID_$service=$image_id" >> "$RELEASE/release.env"

    printf '   %-10s %-10s %s\n' "$service" "$(du -h "$RELEASE/images/$service.tar.gz" | cut -f1)" "${image_id:7:12}"
done

omitted="$(echo $omitted)"
if [ -n "$omitted" ]; then
    echo "OMITTED=\"$omitted\"" >> "$RELEASE/release.env"
fi

cat > "$RELEASE/images/manifest.env" <<ENV
BUNDLE_REGISTRY=$BUNDLE_REGISTRY
BUNDLE_TAG=$BUNDLE_TAG
ENV

echo "== copying the config this release owns"
cp -a docker-compose.yml "$RELEASE/config/"
cp -a nginx "$RELEASE/config/"
mkdir -p "$RELEASE/config/scripts"
for file in "$ROOT"/scripts/*; do
    base="$(basename "$file")"
    case "$base" in
        package-bundle.sh|package-release.sh|update.sh|update.ps1) continue ;;   # build-side and root-level
    esac
    cp -a "$file" "$RELEASE/config/scripts/"
done

# ⚠️ BOTH update scripts ship at the archive root, side by side. A Windows installation runs update.ps1 and a
# Linux one runs update.sh; shipping only the POSIX one made the Windows path a hand-written sequence of docker
# commands, which is how a stack ends up updated by whoever is at the keyboard.
cp -a "$ROOT/scripts/update.sh" "$RELEASE/update.sh"
chmod +x "$RELEASE/update.sh"

if [ -f "$ROOT/scripts/update.ps1" ]; then
    cp -a "$ROOT/scripts/update.ps1" "$RELEASE/update.ps1"
fi

if [ -f "$ROOT/RELEASE-NOTES.md" ]; then
    {
        echo "# Ecosystem $VERSION"
        echo
        echo "Built $(date -u +%Y-%m-%dT%H:%MZ) from $(git -C "$ROOT" rev-parse --short HEAD 2>/dev/null || echo 'a working tree')."
        echo
        cat "$ROOT/RELEASE-NOTES.md"
    } > "$RELEASE/RELEASE-NOTES.md"
else
    printf '# Ecosystem %s\n\nBuilt %s.\n' "$VERSION" "$(date -u +%Y-%m-%dT%H:%MZ)" > "$RELEASE/RELEASE-NOTES.md"
fi

echo "== checksums"
( cd "$RELEASE" && find . -type f ! -name SHA256SUMS -print0 | sort -z | xargs -0 sha256sum > SHA256SUMS )
echo "   $(wc -l < "$RELEASE/SHA256SUMS") file(s)"

mkdir -p "$OUT"
ARCHIVE="$OUT/$NAME.tar.gz"
tar czf "$ARCHIVE" -C "$STAGE" "$NAME"

echo
echo "wrote $ARCHIVE  ($(du -h "$ARCHIVE" | cut -f1))"
echo "sha256 $(sha256sum "$ARCHIVE" | cut -d' ' -f1)"
echo
echo "on the target host:"
echo "   tar xzf $NAME.tar.gz"
echo "   ./$NAME/update.sh --check --install <install-dir>"
echo "   ./$NAME/update.sh --import --install <install-dir>"
echo
echo "   on a Windows host (PowerShell, same verbs):"
# ⚠️ Forward slashes on purpose: a single backslash before $NAME escapes the dollar and ships the literal
# string "$NAME" in the instructions. PowerShell accepts forward slashes, so nothing is lost.
echo "   ./$NAME/update.ps1 -Check -Install C:/Ecosystem"
echo "   ./$NAME/update.ps1 -Import -Install C:/Ecosystem"

rm -rf "$STAGE"
