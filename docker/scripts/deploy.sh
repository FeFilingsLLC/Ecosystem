#!/usr/bin/env bash
# ============================================================
# deploy.sh — run a deployment from the published images.
#
#   ./deploy.sh --check          what is missing, and change nothing
#   ./deploy.sh up               pull the pinned TAG and bring the stack up
#   ./deploy.sh status           service state and the two health endpoints
#   ./deploy.sh rollback 0.1.0   pin an older TAG, pull it, recreate
#
# ⚠️ This replaces the tarball delivery that scripts/update.sh still describes: images
# come from the registry by TAG, not from a .tar.gz somebody copied onto the host. The
# tarball flow belongs to the estate that still ships that way; it is not the product
# path any more.
#
# Run as the user who runs docker. sudo is not needed and can break the compose lookup.
# ============================================================
set -euo pipefail

say()  { printf '%s\n' "$*"; }
fail() { printf 'ERROR: %s\n' "$*" >&2; exit 1; }

INSTALL="${INSTALL:-}"
[ -n "$INSTALL" ] || { [ -f "$PWD/docker-compose.yml" ] && INSTALL="$PWD"; }
[ -n "$INSTALL" ] || { [ -f "$(dirname "$0")/../../docker-compose.yml" ] && INSTALL="$(cd "$(dirname "$0")/../.." && pwd)"; }
[ -n "$INSTALL" ] || fail "no docker-compose.yml here — run from the installation directory, or set INSTALL=/path"

COMPOSE=(docker compose -f "$INSTALL/docker-compose.yml" --project-directory "$INSTALL")

tag() { grep -E '^TAG=' "$INSTALL/.env" 2>/dev/null | tail -1 | cut -d= -f2- ; }

check() {
    local problems=0

    command -v docker >/dev/null || { say "MISSING: docker"; problems=$((problems+1)); }
    docker compose version >/dev/null 2>&1 || { say "MISSING: compose v2 (docker compose)"; problems=$((problems+1)); }

    [ -f "$INSTALL/docker-compose.yml" ] || { say "MISSING: docker-compose.yml"; problems=$((problems+1)); }
    [ -f "$INSTALL/.env" ] || { say "MISSING: .env (copy .env.example)"; problems=$((problems+1)); }
    [ -d "$INSTALL/state" ] || { say "MISSING: state/ (the engine's agents, routines and SQLite live here)"; problems=$((problems+1)); }
    [ -f "$INSTALL/config/LinuxRegistry.cfg" ] || say "NOTE: config/LinuxRegistry.cfg absent — the seed writes it on first run"

    if grep -q '^VAULT_BUCKET=' "$INSTALL/.env" 2>/dev/null; then
        [ -f "$INSTALL/secrets/objectstore.env" ] || { say "MISSING: secrets/objectstore.env (the vault will not start)"; problems=$((problems+1)); }
    fi

    [ -d "$INSTALL/tls" ] && [ -n "$(ls -A "$INSTALL/tls" 2>/dev/null)" ] \
        || say "NOTE: tls/ is empty — run scripts/gen-certs.sh before '--profile tls up'"

    say "install: $INSTALL"
    say "tag:     $(tag || echo '(unset)')"

    if [ "$problems" -eq 0 ]; then say "ready"; else fail "$problems problem(s) above"; fi
}

up() {
    local t="${1:-}"
    if [ -n "$t" ]; then
        # Pin without hand-editing: TAG is the one knob a rollback turns.
        if grep -q '^TAG=' "$INSTALL/.env"; then
            sed -i "s/^TAG=.*/TAG=$t/" "$INSTALL/.env"
        else
            printf 'TAG=%s\n' "$t" >> "$INSTALL/.env"
        fi
        say "pinned TAG=$t"
    fi

    say "pulling $(tag)"
    "${COMPOSE[@]}" pull
    say "starting"
    "${COMPOSE[@]}" up -d --remove-orphans
    status
}

status() {
    "${COMPOSE[@]}" ps
    say ""
    say -n "console  "
    curl -fsS -o /dev/null -w '%{http_code}\n' http://127.0.0.1:8099/ 2>/dev/null || say "not answering on 8099"
    say -n "kb       "
    "${COMPOSE[@]}" exec -T eskb bash -c 'exec 3<>/dev/tcp/127.0.0.1/8711' 2>/dev/null \
        && say "reachable" || say "not answering on 8711"
}

case "${1:-}" in
    --check|check)  check ;;
    up)             up "${2:-}" ;;
    status)         status ;;
    rollback)       [ -n "${2:-}" ] || fail "usage: $0 rollback <tag>"; up "$2" ;;
    *)              sed -n '2,15p' "$0" | sed 's/^# \{0,1\}//'; exit 1 ;;
esac
