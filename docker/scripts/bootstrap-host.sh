#!/bin/bash
# ============================================================
# Stand the harness up on a bare host — an EC2 instance, or a laptop with
# Docker. One command, idempotent: run it again after changing anything.
#
#   bash scripts/bootstrap-host.sh --address <ip-or-name> [--from-bundle] [--tag prod]
#                                  [--gate-user USER] [--gate-password PASSWORD]
#
#     --address        what people will type in the browser. The certificate's SAN
#                      is built from it, so use the IP for an EC2 box with no DNS.
#     --from-bundle    load images/*.tar instead of pulling from a registry (the
#                      laptop package has them; a cloud host should pull).
#     --with-repo-tools  also populate the engine's optional toolchain (ripgrep, jq, node, JDK 21) into
#                      the ecosystem-engine-tools volume. Needs the tools image — present in the bundle
#                      only if it was added, otherwise pulled from the registry. Without it the engine
#                      runs lean and an agent that needs to compile code says so.
#     --tag            image tag (default: prod)
#     --gate-user      the console login's user name (default: admin)
#     --gate-password  the console login's password. Omit and one is generated and
#                      printed ONCE. Prefer GATE_PASSWORD in the environment: an
#                      argument is visible to anyone who can run `ps` on this host.
#
# The Windows twin takes the same two as -User and -ConsolePassword.
#
# It does NOT decide anything about state: ./state is created empty and the seed
# container fills it on first up. Re-running never overwrites what a person has
# edited.
# ============================================================
set -euo pipefail

ADDRESS=""
FROM_BUNDLE=0
TAG="${TAG:-latest}"
REGISTRY="${REGISTRY:-ghcr.io/fefilingsllc}"
GATE_USER="${GATE_USER:-admin}"
# An environment value wins over the flag's default, so a caller can keep the secret out of argv.
GATE_PASSWORD="${GATE_PASSWORD:-}"
WITH_REPO_TOOLS=0

while [ $# -gt 0 ]; do
    case "$1" in
        --address)     ADDRESS="${2:?--address needs a value}"; shift 2 ;;
        --from-bundle) FROM_BUNDLE=1; shift ;;
        --tag)         TAG="${2:?--tag needs a value}"; shift 2 ;;
        --gate-user)     GATE_USER="${2:?--gate-user needs a value}"; shift 2 ;;
        --gate-password) GATE_PASSWORD="${2:?--gate-password needs a value}"; shift 2 ;;
        --with-repo-tools) WITH_REPO_TOOLS=1; shift ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

[ -n "$ADDRESS" ] || { echo "usage: bootstrap-host.sh --address <ip-or-name> [--from-bundle] [--gate-user U] [--gate-password P]" >&2; exit 2; }

cd "$(dirname "$0")/.."

echo "== docker"
if ! command -v docker >/dev/null 2>&1; then
    echo "!! docker is not installed." >&2
    echo "   Debian/Ubuntu:  curl -fsSL https://get.docker.com | sh" >&2
    echo "   Windows/macOS:  install Docker Desktop, then run this from a WSL/Git Bash shell" >&2
    exit 1
fi
docker version --format '   client {{.Client.Version}} / server {{.Server.Version}}' 2>/dev/null || {
    echo "!! the docker daemon is not reachable as this user." >&2
    echo "   Add yourself to the docker group (sudo usermod -aG docker \$USER), log out and back in." >&2
    exit 1
}
docker compose version | sed 's/^/   /'

echo "== directories"
mkdir -p state config secrets tls repos tools kb console
[ -f config/LinuxRegistry.cfg ] || cp seed/reg/LinuxRegistry.cfg config/LinuxRegistry.cfg
if [ ! -f secrets/llm_connection_cache.cfg ]; then
    cp seed/llm_connection_cache.example.cfg secrets/llm_connection_cache.cfg
    chmod 600 secrets/llm_connection_cache.cfg
    echo "   ⚠️  created secrets/llm_connection_cache.cfg from the TEMPLATE."
    echo "       It contains placeholder keys — the proxy will fail every model call"
    echo "       until you put real ones in it."
fi

echo "== images"
if [ "$FROM_BUNDLE" = "1" ]; then
    [ -d images ] || { echo "!! --from-bundle but there is no images/ directory" >&2; exit 1; }
    # The bundle records the names its images were saved under, so nothing has to
    # guess a registry this machine cannot reach.
    if [ -f images/manifest.env ]; then
        # shellcheck disable=SC1091
        . images/manifest.env
        REGISTRY="${BUNDLE_REGISTRY:-ecosystem-local}"
        TAG="${BUNDLE_TAG:-$TAG}"
    fi
    for tar in images/*.tar.gz; do
        echo "   loading $(basename "$tar")"
        docker load -i "$tar" >/dev/null
    done
else
    for service in llmproxy esengine esroutine escentral esprojects eskb seed; do
        echo "   pulling $REGISTRY/ecosystem-$service:$TAG"
        docker pull -q "$REGISTRY/ecosystem-$service:$TAG" >/dev/null
    done
fi

echo "== the gate"
GATE_PASSWORD="$GATE_PASSWORD" bash scripts/gen-certs.sh "$ADDRESS" "$GATE_USER"

echo "== ownership"
# The containers run as uid 10001; a bind mount arrives with the HOST's
# ownership, so the seed cannot write its own state directory without this.
# ⚠️ repos belongs here. The engine writes into it (clone, build, branch) as uid 10001; left owned by
# the person who ran the bootstrap, every write fails and it looks like a policy, not a permission.
# `tools` is in this list for the same reason: the containers run as uid 10001, a fresh bind mount
# arrives root-owned, and an agent installing into its own tools directory would fail on permissions.
# `console` likewise: it is the console container's own writable directory (its connection list), and the
# container runs as 10001:10001.
sudo -n chown -R 10001:10001 state secrets config kb repos tools console 2>/dev/null || true
# chmod as root too: after the chown the directory belongs to 10001, so the
# invoking user can no longer change its mode ("Operation not permitted").
sudo -n chmod 700 secrets 2>/dev/null || chmod 700 secrets 2>/dev/null || true

# ---- optional toolchain, BEFORE the engine starts so the volume is ready when it does ----
if [ "$WITH_REPO_TOOLS" = "1" ]; then
    echo "== toolchain (optional)"
    if docker image inspect "${REGISTRY}/ecosystem-tools:${TAG}" >/dev/null 2>&1; then
        docker compose -f docker-compose.yml --profile tools run --rm engine-tools
    else
        echo "!! no ${REGISTRY}/ecosystem-tools:${TAG} locally and this was --from-bundle."
        echo "   The bundle does not carry the toolchain (it is optional). Either pull it:"
        echo "     docker pull ${REGISTRY}/ecosystem-tools:${TAG}"
        echo "   or drop --with-repo-tools and run the engine lean."
        exit 1
    fi
fi

echo "== starting"
TAG="$TAG" REGISTRY="$REGISTRY" docker compose -f docker-compose.yml --profile tls up -d --remove-orphans

echo "== waiting for health"
for _ in $(seq 1 40); do
    bad="$(docker compose -f docker-compose.yml --profile tls ps --format '{{.Name}} {{.Health}}' | grep -v healthy || true)"
    [ -z "$bad" ] && break
    sleep 3
done
docker compose -f docker-compose.yml --profile tls ps

echo
echo "== the harness is up"
echo "   console:  https://${ADDRESS}/        (self-signed — the browser warns once)"
echo "   login:    $GATE_USER / the password printed by gen-certs.sh above (tls/htpasswd)"
echo "   trigger:  http://${ADDRESS}:59798/trigger/{routineId}  (X-Routine-Key)"
echo "   key:      state/../secrets/routine-trigger.key  — generated on first seed;"
echo "             copy the same value into the portal's RoutineTrigger:Key"
echo
echo "   ⚠️  Port 59798 is now open on this host. On AWS the security group must"
echo "       admit it FROM THE PORTAL'S SECURITY GROUP ONLY, never from 0.0.0.0/0."
