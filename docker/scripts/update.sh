#!/bin/bash
# ============================================================
# update.sh — bring an EXISTING Ecosystem installation up to this release.
#
#   ./update.sh --check      what would change; touches nothing
#   ./update.sh --import     load only the images that changed, replace only the config files this
#                            release owns, recreate only the services that changed
#   ./update.sh --rollback   undo the last --import
#
# Run it AS THE USER WHO RUNS DOCKER — sudo is not needed and can break the compose lookup.
# Run it from the installation directory (the one holding docker-compose.yml), or pass
#   --install /path/to/install
#
# WHAT IS NEVER TOUCHED, in any mode:
#   state/  secrets/  kb/  config/  repos/  tls/  console/  .env   — your tokens, API keys, corpus, agent
#   and routine records, the console's connection list, and the certificate belong to the box, not to the
#   release.
#
# WHAT THIS RELEASE OWNS and will replace (each one backed up beside itself as .bak-<timestamp>):
#   docker-compose.yml, nginx/, scripts/
# ============================================================
set -uo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
MODE=""
INSTALL=""
FORCE=0

while [ $# -gt 0 ]; do
    case "$1" in
        --check|--import|--rollback) MODE="${1#--}" ;;
        --install) INSTALL="$2"; shift ;;
        --force) FORCE=1 ;;
        -h|--help) sed -n '2,20p' "$0"; exit 0 ;;
        *) echo "update: unknown argument $1" >&2; exit 2 ;;
    esac
    shift
done

[ -n "$MODE" ] || MODE="check"
INSTALL="${INSTALL:-$PWD}"

die()  { echo "update: $*" >&2; exit 1; }
note() { echo "  $*"; }

cd "$INSTALL" 2>/dev/null || die "cannot enter $INSTALL"
[ -f docker-compose.yml ] || die "$INSTALL has no docker-compose.yml — pass --install <dir>"

# ------------------------------------------------------------------ the release's own facts
[ -f "$HERE/release.env" ] || die "$HERE/release.env is missing; this is not a release archive"
# shellcheck disable=SC1091
. "$HERE/release.env"

[ -n "${RELEASE:-}" ] || die "release.env has no RELEASE"
[ -n "${SERVICES:-}" ] || die "release.env has no SERVICES"

# ⚠️ What `docker compose` in $INSTALL will actually resolve. A fresh bundle's .env sets the image
# locator to the version it was installed from (TAG=0.1.2, not the release's :prod) and this script
# never edits .env. Retag the loaded images to this locator as well, or compose finds the old image
# under the old tag, sees no change, and leaves the old containers running while reporting success.
env_file_value() {
    local key="$1" default="$2" raw=""
    if [ -f "$INSTALL/.env" ]; then
        raw="$(grep -E "^[[:space:]]*${key}=" "$INSTALL/.env" 2>/dev/null | tail -1 | cut -d= -f2- || true)"
        # Compose trims unquoted whitespace and strips surrounding quotes from .env values; match that
        # before using the value as a docker tag.
        raw="${raw#"${raw%%[![:space:]]*}"}"
        raw="${raw%"${raw##*[![:space:]]}"}"
        case "$raw" in
            \"*\") raw="${raw#\"}"; raw="${raw%\"}" ;;
            \'*\') raw="${raw#\'}"; raw="${raw%\'}" ;;
        esac
    fi
    printf '%s' "${raw:-$default}"
}

INSTALL_REGISTRY="${REGISTRY:-$(env_file_value REGISTRY ghcr.io/fefilingsllc)}"
INSTALL_TAG="${TAG:-$(env_file_value TAG latest)}"

install_image() {  # the image reference compose will use for a service in this installation
    printf '%s/ecosystem-%s:%s' "$INSTALL_REGISTRY" "$1" "$INSTALL_TAG"
}

# ⚠️ `docker compose` is a CLI PLUGIN, and on a host where it was installed for a user (the usual case
# here) root does not have it. Running this script with sudo then fails inside docker with
# "unknown shorthand flag: 'd' in -d", which says nothing about the real problem — measured on an ARM host
# on 2026-11-08. Find the form that actually works, and if none does, say which.
COMPOSE=""
for candidate in "docker compose" "docker-compose"; do
    if $candidate version >/dev/null 2>&1; then COMPOSE="$candidate"; break; fi
done
[ -n "$COMPOSE" ] || die "no working 'docker compose' (tried 'docker compose' and 'docker-compose'). Run this as the user who owns the docker socket — sudo is NOT needed, and the compose plugin is usually installed per user."
CONFIG_FILES="docker-compose.yml nginx scripts"

container_of() {  # the container this installation runs for a compose SERVICE, if any
    docker ps -a \
        --filter "label=com.docker.compose.service=$1" \
        --filter "label=com.docker.compose.project.working_dir=$INSTALL" \
        --format '{{.ID}}' 2>/dev/null | head -1
}

current_id() {
    # ⚠️ What the container is RUNNING, not what the tag happens to point at. A rebuilt image on the
    # same host moves the tag without recreating anything, and comparing tags then reports "unchanged"
    # for the one thing that actually needs recreating. The container's image ID is the honest answer.
    local service="$1" container

    container="$(container_of "$service")"

    if [ -n "$container" ]; then
        docker inspect -f '{{.Image}}' "$container" 2>/dev/null || true
        return
    fi

    # No container yet (a service this install never started): the tag compose would use is the best
    # answer there is.
    docker image inspect -f '{{.Id}}' "$(install_image "$service")" 2>/dev/null || true
}

released_id() {  # the image ID this release carries for a service
    local key="IMAGE_ID_$1"
    echo "${!key:-}"
}

# ------------------------------------------------------------------ check
do_check() {
    echo "release $RELEASE  ($HERE)"
    echo "install $INSTALL"
    echo "images  $INSTALL_REGISTRY/ecosystem-*:$INSTALL_TAG"
    echo

    printf '%-12s %-14s %-14s %s\n' SERVICE RUNNING RELEASE ACTION
    local changed=""

    for service in $SERVICES; do
        local image running released action
        image="$BUNDLE_REGISTRY/ecosystem-$service:$BUNDLE_TAG"
        running="$(current_id "$service")"
        released="$(released_id "$service")"

        if [ -z "$released" ]; then
            action="no image in this release"
        elif [ -z "$running" ]; then
            action="NOT INSTALLED — import would add it"
            changed="$changed $service"
        elif [ "$running" = "$released" ]; then
            action="unchanged"
        else
            action="import + recreate"
            changed="$changed $service"
        fi

        printf '%-12s %-14s %-14s %s\n' "$service" "${running:7:12}" "${released:7:12}" "$action"
    done

    echo
    echo "config files this release owns:"
    for entry in $CONFIG_FILES; do
        if [ -e "$HERE/config/$entry" ]; then
            if [ -e "$INSTALL/$entry" ] && diff -rq "$HERE/config/$entry" "$INSTALL/$entry" >/dev/null 2>&1; then
                note "$entry — identical, left alone"
            else
                note "$entry — WOULD BE REPLACED (backed up as .bak-<timestamp>)"
                changed="$changed $entry"
            fi
        fi
    done

    echo
    if [ -z "${changed// }" ]; then
        echo "nothing to do: this installation is already at $RELEASE."
    else
        echo "would change:$changed"
        echo "states, secrets, corpus and .env are NOT part of this and are never touched."
        echo "run: $0 --import"
    fi
}

# ------------------------------------------------------------------ import
copy_config() {
    local entry="$1" stamp
    stamp="$(date +%Y%m%d-%H%M%S)"

    if [ -e "$INSTALL/$entry" ]; then
        if diff -rq "$HERE/config/$entry" "$INSTALL/$entry" >/dev/null 2>&1; then
            note "$entry unchanged"
            return 1
        fi
        cp -a "$INSTALL/$entry" "$INSTALL/$entry.bak-$stamp" || die "cannot back up $entry"
        note "$entry backed up to $entry.bak-$stamp"
    fi

    rm -rf "$INSTALL/$entry"
    cp -a "$HERE/config/$entry" "$INSTALL/$entry" || die "cannot install $entry"
    note "$entry installed"
    return 0
}

wait_healthy() {
    local limit="${1:-180}" elapsed=0 bad

    while [ $elapsed -lt "$limit" ]; do
        # ⚠️ The STATUS LINE, not State+Health. A crash-looping container reports State=running between
        # restarts and no health at all, so a check built on those two columns called a dead service
        # "fine" — and the rollback this exists to trigger never fired (measured, 2026-11-06).
        # A container is healthy when its status begins "Up" and says neither Restarting nor
        # (health: starting) nor (unhealthy). The seed is a one-shot job that exits by design.
        bad="$($COMPOSE ps -a --format '{{.Name}}|{{.Status}}' 2>/dev/null |
               awk -F'|' '$1 !~ /seed/ { s = $2; if (s !~ /^Up / || s ~ /Restarting|unhealthy|health: starting/) print $1 " " s }' || true)"

        [ -z "$bad" ] && return 0
        sleep 5
        elapsed=$((elapsed + 5))
    done

    echo "$bad" >&2
    return 1
}

do_import() {
    local stamp services_to_load="" services_to_recreate="" config_changed=0

    echo "== verifying the archive"
    if [ -f "$HERE/SHA256SUMS" ]; then
        ( cd "$HERE" && sha256sum -c --quiet SHA256SUMS ) || die "SHA256SUMS does not match; the archive is damaged"
        note "checksums ok"
    else
        echo "!! no SHA256SUMS in the archive — continuing, but nothing has verified these files" >&2
    fi

    echo "== comparing"
    for service in $SERVICES; do
        local image running released
        image="$BUNDLE_REGISTRY/ecosystem-$service:$BUNDLE_TAG"
        running="$(current_id "$service")"
        released="$(released_id "$service")"

        [ -z "$released" ] && { note "$service: no image in this release, skipped"; continue; }
        [ "$running" = "$released" ] && { note "$service: unchanged"; continue; }

        [ -f "$HERE/images/$service.tar.gz" ] || die "$service is listed but images/$service.tar.gz is missing"

        services_to_load="$services_to_load $service"
        services_to_recreate="$services_to_recreate $service"
    done

    if [ -z "$services_to_recreate" ] && ! [ -e "$HERE/config/docker-compose.yml" ]; then
        echo "nothing to import: already at $RELEASE."
        return 0
    fi

    # A leading space here is not cosmetic: `SERVICES_LOADED= esengine` is, to bash, an empty
    # assignment followed by a command called `esengine`. The rollback then restores nothing and
    # reports "command not found". Measured, 2026-11-06.
    services_to_load="$(echo $services_to_load)"
    services_to_recreate="$(echo $services_to_recreate)"

    stamp="$(date +%Y%m%d-%H%M%S)"
    rm -f "$INSTALL/.last-update.config"
    echo "== remembering what to fall back to (tag :rollback, record .last-update)"
    previous="$(cat "$INSTALL/.release" 2>/dev/null || echo unknown)"
    {
        echo "RELEASE_PREVIOUS=$previous"
        echo "STAMP=$stamp"
        echo "INSTALL_REGISTRY='$INSTALL_REGISTRY'"
        echo "INSTALL_TAG='$INSTALL_TAG'"
        echo "SERVICES_RECREATED='$services_to_recreate'"
        echo "SERVICES_LOADED='$services_to_load'"
    } > "$INSTALL/.last-update"

    # Save what is running, by image ID: the old image need not be tagged at any particular name.
    for service in $services_to_load; do
        local running
        running="$(current_id "$service")"

        if [ -n "$running" ]; then
            docker tag "$running" "$BUNDLE_REGISTRY/ecosystem-$service:rollback" || die "cannot tag $service"
        else
            docker image rm "$BUNDLE_REGISTRY/ecosystem-$service:rollback" >/dev/null 2>&1 || true
        fi
    done

    echo "== loading images:$services_to_load"
    for service in $services_to_load; do
        docker load -i "$HERE/images/$service.tar.gz" >/dev/null || die "cannot load $service"

        # The archive carries its images under the RELEASE tag; retag to both the release tag and the
        # locator this installation's .env resolves, so compose actually recreates from the new image.
        released="$BUNDLE_REGISTRY/ecosystem-$service:$RELEASE"
        docker image inspect "$released" >/dev/null 2>&1 || die "loaded $service but $released is missing"

        prod="$BUNDLE_REGISTRY/ecosystem-$service:$BUNDLE_TAG"
        docker tag "$released" "$prod" || die "cannot retag $service"

        locator="$(install_image "$service")"
        if [ "$locator" != "$prod" ]; then
            docker tag "$released" "$locator" || die "cannot retag $service for the installation"
        fi

        note "$service loaded"
    done

    echo "== config files"
    for entry in $CONFIG_FILES; do
        [ -e "$HERE/config/$entry" ] || continue
        copy_config "$entry" && { config_changed=1; echo "$entry" >> "$INSTALL/.last-update.config"; }
    done

    echo "== recreating:$services_to_recreate"
    if [ -n "$services_to_recreate" ]; then
        # shellcheck disable=SC2086
        $COMPOSE up -d --no-deps $services_to_recreate || die "compose up failed"
    fi

    # ⚠️ ALWAYS recreate the gate, not only when a config file changed. nginx resolves an upstream
    # hostname ONCE, at startup, so recreating a service behind it leaves nginx dialling the old IP —
    # and the console answers 502 with every container reporting healthy. Measured on an ARM host,
    # 2026-11-08, on the first import that changed no config at all. (`nginx`, not `gate`: gate is the
    # container name; asking compose for `gate` fails with "no such service".)
    note "recreating the gate so it resolves the new addresses"
    $COMPOSE up -d --no-deps --force-recreate nginx || note "gate recreate failed; check docker compose ps"

    echo "== waiting for health"
    if wait_healthy 180; then
        echo "$RELEASE" > "$INSTALL/.release"
        echo
        echo "imported $RELEASE"
        $COMPOSE ps --format '{{.Name}} {{.Status}}'
        return 0
    fi

    echo
    echo "!! a service did not become healthy — rolling back" >&2
    do_rollback "import failed"
    return 1
}

# ------------------------------------------------------------------ rollback
do_rollback() {
    local reason="${1:-requested}"
    [ -f "$INSTALL/.last-update" ] || die "there is no .last-update record here; nothing to roll back to"

    echo "== rolling back ($reason)"
    # shellcheck disable=SC1091
    . "$INSTALL/.last-update"

    local restored=""

    for service in ${SERVICES_LOADED:-}; do
        local rollback prod locator
        rollback="$BUNDLE_REGISTRY/ecosystem-$service:rollback"

        if docker image inspect "$rollback" >/dev/null 2>&1; then
            locator="$(install_image "$service")"
            prod="$BUNDLE_REGISTRY/ecosystem-$service:$BUNDLE_TAG"
            docker tag "$rollback" "$locator" || die "cannot restore $service"
            if [ "$prod" != "$locator" ]; then
                docker tag "$rollback" "$prod" || die "cannot restore $service"
            fi
            restored="$restored $service"
            note "$service restored to the previous image"
        fi
    done

    if [ -f "$INSTALL/.last-update.config" ]; then
        while read -r entry; do
            [ -n "$entry" ] || continue
            local backup
            backup="$(ls -1d "$INSTALL/$entry".bak-* 2>/dev/null | tail -1 || true)"

            if [ -n "$backup" ]; then
                rm -rf "$INSTALL/$entry"
                cp -a "$backup" "$INSTALL/$entry" || die "cannot restore $entry"
                note "$entry restored from $(basename "$backup")"
            fi
        done < "$INSTALL/.last-update.config"
    fi

    if [ -n "$restored" ]; then
        # shellcheck disable=SC2086
        $COMPOSE up -d --no-deps --force-recreate $restored || die "compose up after rollback failed"
    fi

    echo "== waiting for health"
    wait_healthy 180 || { echo "!! still unhealthy after rollback — check 'docker compose logs'" >&2; return 1; }

    mv "$INSTALL/.last-update" "$INSTALL/.last-update.rolled-back-$(date +%Y%m%d-%H%M%S)" 2>/dev/null || true

    echo
    echo "rolled back. States, secrets, corpus and .env were never touched, so nothing of yours moved."
    return 0
}

case "$MODE" in
    check)    do_check ;;
    import)   do_import ;;
    rollback) do_rollback "requested" ;;
esac
