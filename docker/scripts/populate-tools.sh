#!/bin/sh
# Copy the toolchain into the mounted volume. Run once by the `engine-tools` compose service; the engine
# container then sees /opt/tools because both mount the same named volume.
#
# ⚠️ Without this, `--with-repo-tools` would install into a running container and lose everything at the
# next `--force-recreate` — which is exactly what a deployment update does.
set -eu

target="${TOOLS_TARGET:-/opt/tools}"

if [ -e "$target/jdk/bin/java" ]; then
    echo "tools already present in $target"
    exit 0
fi

mkdir -p "$target"
cp -a /dist/. "$target/"
echo "toolchain written to $target: $(ls "$target/bin" | tr '\n' ' ')"
