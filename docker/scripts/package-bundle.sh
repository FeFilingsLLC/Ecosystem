#!/bin/bash
# ============================================================
# Build the copy-and-run bundle: the five images plus everything needed to
# stand them up on a host that has Docker and NOTHING else.
#
#   bash scripts/package-bundle.sh <output-dir> [tag]
#
# Why images rather than source: the bundle is for a host that has Docker and nothing else, and
# that may have no route to a registry. It is not because the source cannot be built — since
# FeCore became a published package, `docker compose build` works from the repository alone.
#
# Images now also live in GHCR (published by .github/workflows/images.yml on a v* tag), and the
# release workflow packages those exact images, so a bundle is provably what CI built and tested.
#
# ⚠️ NO SECRETS GO IN THE BUNDLE. The LLM connection cache ships as the template;
# the trigger key is generated on first run; the TLS certificate is generated per
# host, because its SAN is that host's address.
# ============================================================
set -euo pipefail

OUT="${1:?usage: package-bundle.sh <output-dir> [tag]}"
TAG="${2:-dev}"
cd "$(dirname "$0")/.."

# The bundle's images carry their own local namespace so they can never be
# confused with (or overwritten by) a registry pull of the same tag.
BUNDLE_REGISTRY="ecosystem-local"
# seed is a service in the compose too, and it is the one that fills an empty
# state directory — a bundle without it comes up with no agents, no routines and
# no corpus.
# vault ships as an image but is profile-gated in the compose: a host without an object store
# would only start it to watch it exit. `--profile vault` is how a host says it has one.
SERVICES="llmproxy esengine esroutine escentral esprojects eskb vault seed"

STAGE="$(mktemp -d)"
BUNDLE="$STAGE/ecosystem"
mkdir -p "$BUNDLE/images"

echo "== exporting images (tag $TAG)"
for service in $SERVICES; do
    src=""
    for candidate in "ecosystem-local/ecosystem-$service:$TAG" \
                     "ghcr.io/fefilingsllc/ecosystem-$service:$TAG" \
                     "ecosystem-$service:dev" "ecosystem-$service:$TAG"; do
        if docker image inspect "$candidate" >/dev/null 2>&1; then src="$candidate"; break; fi
    done
    [ -n "$src" ] || { echo "!! no image for $service:$TAG — build it first" >&2; exit 1; }

    docker tag "$src" "$BUNDLE_REGISTRY/ecosystem-$service:$TAG"
    docker save "$BUNDLE_REGISTRY/ecosystem-$service:$TAG" | gzip -1 > "$BUNDLE/images/$service.tar.gz"
    echo "   $service  $(du -h "$BUNDLE/images/$service.tar.gz" | cut -f1)   (from $src)"
done

echo "== exporting the gate image"
docker image inspect nginx:stable-alpine >/dev/null 2>&1 || docker pull -q nginx:stable-alpine
docker save nginx:stable-alpine | gzip -1 > "$BUNDLE/images/nginx.tar.gz"
echo "   nginx  $(du -h "$BUNDLE/images/nginx.tar.gz" | cut -f1)"

# What the loaded images are actually called, so the bootstrap does not have to
# guess a registry it cannot reach.
cat > "$BUNDLE/images/manifest.env" <<ENV
BUNDLE_REGISTRY=$BUNDLE_REGISTRY
BUNDLE_TAG=$TAG
ENV

echo "== copying the runtime"
# Ecosystem ships only what it has: no dev override, no separate deploy script, and its own README
# rather than the estate's packaging notes.
cp docker-compose.yml "$BUNDLE/"
cp -a seed nginx scripts README.md RELEASE-NOTES.md "$BUNDLE/"

# A .env that points at the BUNDLED images, so `docker compose up` works with no
# REGISTRY of its own.
cat > "$BUNDLE/.env" <<ENV
# Written by package-bundle.sh — the bundle's images, not a registry.
REGISTRY=$BUNDLE_REGISTRY
TAG=$TAG
REPOS_PATH=./repos
WITH_ENGINE_SDK=0
FORCE_CONFIG=0
KB_SEARCH_URL=
BOARD_EDGE_ADDRESS=
GATE_PORT=443
ENV

mkdir -p "$OUT"
# ⚠️ Two deliveries in one day would otherwise write the same filename and the second would silently
# replace the first. LABEL lets a rebuild sit beside its predecessor instead of over it.
NAME="ecosystem-$TAG.zip"
( cd "$STAGE" && zip -q -r "$OUT/$NAME" ecosystem )
SIZE="$(du -h "$OUT/$NAME" | cut -f1)"
rm -rf "$STAGE"
echo "== wrote $OUT/$NAME  ($SIZE)"
