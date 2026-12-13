#!/bin/bash
# ============================================================
# Build an Ecosystem Debian package from a self-contained publish.
#
#   packaging/build-deb.sh <service> <version> <arch> [outdir]
#
#   service   esengine | esllmproxy | esroutine | eskb | esprojects | escentral
#   arch      amd64 | arm64
#
# ⚠️ Self-contained: the payload carries its own .NET runtime, so there is no runtime
#    dependency to get wrong on a machine that has never seen dotnet.
# ============================================================
set -euo pipefail

SVC="${1:?usage: build-deb.sh <service> <version> <arch> [outdir]}"
VER="${2:?version required, e.g. 0.2.0}"
ARCH="${3:?arch required: amd64 or arm64}"
OUTDIR="${4:-$PWD/dist}"

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RID="linux-$ARCH"
PKG="ecosystem-$SVC"

# ENVFILE=1 means the service is configured by /etc/ecosystem/<service>.env (a conffile) as well as the
# registry: ASP.NET's listener is ASPNETCORE_URLS, which is framework configuration, not one of our keys.
# EXTRA_DIRS are data directories postinst creates. EXTRA_POSTINST runs after the shared setup.
ENVFILE=0
EXTRA_ENV=""
EXTRA_DIRS=""
EXTRA_POSTINST=""
EXTRA_README=""

case "$SVC" in
    esengine)
        PROJ=ES.EngineLinuxService; BIN=ES.EngineLinuxService
        DESC="Ecosystem Engine — agent loop and execution layer"
        ;;
    esllmproxy)
        PROJ=ES.LLMProxy; BIN=ES.LLMProxy
        DESC="Ecosystem LLM proxy — gRPC wrapper over OpenAI-compatible endpoints"
        ;;
    esroutine)
        PROJ=ES.Routine.Manager.Linux; BIN=ES.Routine.Manager.Linux
        DESC="Ecosystem Routine Manager — cron-style scheduler"
        ;;
    eskb)
        PROJ=ES.KB; BIN=ES.KB
        DESC="Ecosystem knowledge base — retrieval and ask"
        ENVFILE=1
        EXTRA_ENV='ASPNETCORE_URLS=http://0.0.0.0:8711
KB_ROOT=/var/lib/ecosystem/kb'
        EXTRA_DIRS="/var/lib/ecosystem/kb"
        # The service REFUSES to start without an index rather than serving an empty knowledge base that
        # looks healthy. Good behaviour — but a fresh install must not leave the unit crash-looping, so
        # postinst builds the schema (and indexes whatever the corpus already holds).
        EXTRA_POSTINST='if [ -x /opt/ecosystem/eskb/ES.KB ]; then
    KBROOT=$(sed -n "s/^KB_ROOT=//p" /etc/ecosystem/eskb.env 2>/dev/null)
    KBROOT=${KBROOT:-/var/lib/ecosystem/kb}
    if env KB_ROOT="$KBROOT" /opt/ecosystem/eskb/ES.KB index >/dev/null 2>&1; then
        chown -R ecosystem:ecosystem "$KBROOT" 2>/dev/null || true
        echo "index created at $KBROOT/.index"
    else
        echo "WARNING: index not built. Run: sudo -u ecosystem env KB_ROOT=$KBROOT /opt/ecosystem/eskb/ES.KB index"
    fi
fi'
        ;;
    esprojects)
        PROJ=ES.Projects; BIN=ES.Projects
        DESC="Ecosystem project board"
        ENVFILE=1
        EXTRA_ENV='BOARD_DATA_DIR=/var/lib/ecosystem/projects'
        EXTRA_DIRS="/var/lib/ecosystem/projects"
        ;;
    escentral)
        PROJ=ES.Web.Central; BIN=ES.Web.Central
        DESC="Ecosystem Central — the web console"
        ENVFILE=1
        # ⚠️ LOOPBACK BY DEFAULT. This console has no login of its own and can drive an engine that executes
        # tools, so a package install must not put it on the network. Widening it is a deployment decision.
        #
        # ⚠️ The key is Kestrel__Endpoints__Http__Url, NOT ASPNETCORE_URLS: the console configures a named
        # Kestrel endpoint in appsettings.json, and a named endpoint wins over the framework's URL list. The
        # first attempt set ASPNETCORE_URLS and the service still bound 0.0.0.0:8099 — measured, not assumed.
        EXTRA_ENV='Kestrel__Endpoints__Http__Url=http://127.0.0.1:8099'
        EXTRA_DIRS="/var/lib/ecosystem/console"
        EXTRA_README='## This install listens on loopback only

    http://127.0.0.1:8099

    Deliberate: the console has no login of its own and can drive an engine that executes tools, so a package
    install must not expose it. To reach it from another machine, change Kestrel__Endpoints__Http__Url in
    /etc/ecosystem/escentral.env — and put something in front of it that authenticates. (That key, not
    ASPNETCORE_URLS: the console configures a named Kestrel endpoint, which wins over the framework list.)

    ## No gate is shipped

    This package contains no TLS, no Basic auth and no reverse proxy. The edge is the operator'"'"'s: put a
    TLS-terminating proxy in front of 8099 and authenticate there.

    ## Configuring it

    It starts with NO services configured, by design. Open /services and add the engines, proxies, boards and
    knowledge bases this console should manage. The Engine page says so until you do.

    ## Starting it

        systemctl enable --now ecosystem-escentral

    Edit /etc/ecosystem/escentral.env first if you want a different bind address.'
        ;;
    *)
        echo "unknown service: $SVC"; exit 1
        ;;
esac

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
ROOT="$WORK/root"

echo "== publishing $PROJ for $RID"
dotnet publish "$REPO/src/$PROJ/$PROJ.csproj" \
    -c Release -r "$RID" --self-contained true \
    -o "$ROOT/opt/ecosystem/$SVC" --nologo -v q

# ---- layout -------------------------------------------------
install -d "$ROOT/DEBIAN" \
           "$ROOT/lib/systemd/system" \
           "$ROOT/etc/ecosystem" \
           "$ROOT/usr/share/doc/$PKG" \
           "$ROOT/var/lib/ecosystem"

# ---- README -------------------------------------------------
{
    echo "# $PKG"
    echo
    echo "$DESC"
    echo
    echo "## What this installs"
    echo
    echo "- /opt/ecosystem/$SVC/ — the service, self-contained (its own .NET runtime)"
    echo "- /etc/ecosystem/registry.json — ports; created on first install, never overwritten"
    if [ "$ENVFILE" = "1" ]; then
        echo "- /etc/ecosystem/$SVC.env — a conffile; upgrades do not overwrite your edits"
    fi
    echo "- /var/lib/ecosystem/ — data, owned by the ecosystem system account"
    echo
    echo "## Starting and stopping"
    echo
    echo "The unit is installed DISABLED — installing a package is not a request to run a service."
    echo
    echo "    systemctl enable --now $PKG"
    echo "    systemctl status $PKG"
    echo "    journalctl -u $PKG -f"
    echo
    echo "## Removing"
    echo
    echo "dpkg -r $PKG stops and removes the service but KEEPS /var/lib/ecosystem. Deleting data is a separate"
    echo "decision, made deliberately."
    if [ -n "$EXTRA_README" ]; then
        echo
        printf '%s\n' "$EXTRA_README"
    fi
} > "$ROOT/usr/share/doc/$PKG/README.md"
chmod 0644 "$ROOT/usr/share/doc/$PKG/README.md"

# ⚠️ A conffile, so dpkg preserves local edits across upgrades and asks before replacing them.
if [ "$ENVFILE" = "1" ]; then
    {
        echo "# /etc/ecosystem/$SVC.env — configuration for $PKG"
        echo "#"
        echo "# A dpkg conffile: an upgrade will not overwrite what you change here."
        echo "# Listener and data settings only; ports the service reads from the registry stay in"
        echo "# /etc/ecosystem/registry.json."
        printf '%s\n' "$EXTRA_ENV"
    } > "$ROOT/etc/ecosystem/$SVC.env"
    chmod 0644 "$ROOT/etc/ecosystem/$SVC.env"
fi

# ---- systemd unit (shipped DISABLED: installing is not starting) ----
{
    echo "[Unit]"
    echo "Description=$DESC"
    echo "After=network-online.target"
    echo "Wants=network-online.target"
    echo
    echo "[Service]"
    echo "Type=simple"
    echo "User=ecosystem"
    echo "Group=ecosystem"
    echo "WorkingDirectory=/opt/ecosystem/$SVC"
    echo "ExecStart=/opt/ecosystem/$SVC/$BIN"
    echo "Environment=DOTNET_ENVIRONMENT=Production"
    echo "Environment=DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1"
    echo "Environment=HARNESS_REGISTRY=/etc/ecosystem/registry.json"
    echo "Environment=HARNESS_KEY_DIR=/var/lib/ecosystem/keys"
    if [ "$ENVFILE" = "1" ]; then
        echo "EnvironmentFile=/etc/ecosystem/$SVC.env"
    fi
    echo "Restart=always"
    echo "RestartSec=5"
    echo "NoNewPrivileges=yes"
    echo
    echo "[Install]"
    echo "WantedBy=multi-user.target"
} > "$ROOT/lib/systemd/system/$PKG.service"

# ---- maintainer scripts -------------------------------------
{
    cat <<'PART1'
#!/bin/sh
set -e

# A system account, not a login. --no-create-home: the data directory is the home.
if ! getent group ecosystem >/dev/null; then
    addgroup --system ecosystem
fi
if ! getent passwd ecosystem >/dev/null; then
    adduser --system --ingroup ecosystem --no-create-home \
            --home /var/lib/ecosystem --shell /usr/sbin/nologin \
            --gecos "Ecosystem services" ecosystem
fi

install -d -o ecosystem -g ecosystem -m 0750 /var/lib/ecosystem
install -d -o ecosystem -g ecosystem -m 0750 /var/lib/ecosystem/keys
# Per-service secrets. The routine manager refuses its HTTP endpoint without keys here, and says so.
install -d -o ecosystem -g ecosystem -m 0750 /var/lib/ecosystem/.secrets

# The services write to /rt/appData, which FeCore fixes (there is no env override yet). Point it at the
# packaged data directory when the machine has no /rt of its own; leave an existing deployment alone.
if [ ! -e /rt/appData ]; then
    mkdir -p /rt
    ln -s /var/lib/ecosystem/appdata /rt/appData
    install -d -o ecosystem -g ecosystem -m 0750 /var/lib/ecosystem/appdata
fi

# ⚠️ Shared config, created once rather than shipped: two packages cannot both own
# /etc/ecosystem/registry.json, and a file conflict is a failed install.
#
# ⚠️ The key names below are the values of ES.Harness.Transport.HarnessIDs — a shell script cannot
# reference C#, so if a name changes there it must change here. They are wire names: an install that
# disagrees with the binary looks configured and does nothing.
if [ ! -f /etc/ecosystem/registry.json ]; then
    cat > /etc/ecosystem/registry.json <<'REG'
{
  "pairs": [
    { "key": "ESEngineRPCPort", "value": "9797" },
    { "key": "ESEngineTLSPort", "value": "9798" },
    { "key": "LLMProxyServicePort", "value": "59898" },
    { "key": "LLMProxyTLSPort", "value": "59899" },
    { "key": "RoutineManagerServicePort", "value": "59797" },
    { "key": "RoutineManagerTLSPort", "value": "59798" },
    { "key": "KBServicePort", "value": "8711" },
    { "key": "ProjectBoardServicePort", "value": "59796" }
  ]
}
REG
    chmod 0644 /etc/ecosystem/registry.json
fi
PART1

    # service-specific data directories
    if [ -n "$EXTRA_DIRS" ]; then
        for d in $EXTRA_DIRS; do
            echo "install -d -o ecosystem -g ecosystem -m 0750 $d"
        done
    fi

    # service-specific hook (not expanded: the snippet carries its own shell)
    if [ -n "$EXTRA_POSTINST" ]; then
        printf '%s\n' "$EXTRA_POSTINST"
    fi

    cat <<'PART2'

if [ -d /run/systemd/system ]; then
    systemctl daemon-reload >/dev/null 2>&1 || true
fi

echo "INSTALLED_NAME installed. It is NOT started and NOT enabled."
echo "  configure : /etc/ecosystem/registry.json"
exit 0
PART2
} > "$ROOT/DEBIAN/postinst"

# the package name only exists at build time, and PART2 is quoted to keep $ out of the shell
sed -i "s/INSTALLED_NAME/$PKG/g" "$ROOT/DEBIAN/postinst"

cat > "$ROOT/DEBIAN/prerm" <<PRERM
#!/bin/sh
set -e
if [ -d /run/systemd/system ] && [ "\$1" = "remove" ] && systemctl is-active --quiet "$PKG"; then
    systemctl stop "$PKG" || true
fi
exit 0
PRERM

cat > "$ROOT/DEBIAN/postrm" <<'POSTRM'
#!/bin/sh
set -e
# ⚠️ Removing a package is not a request to delete data. /var/lib/ecosystem survives until somebody
# says otherwise, out loud, with rm.
if [ "$1" = "purge" ]; then
    echo "data kept in /var/lib/ecosystem — remove it by hand if that is what you want."
fi
if [ -d /run/systemd/system ]; then
    systemctl daemon-reload >/dev/null 2>&1 || true
fi
exit 0
POSTRM

chmod 0755 "$ROOT/DEBIAN/postinst" "$ROOT/DEBIAN/prerm" "$ROOT/DEBIAN/postrm"

# ---- control ------------------------------------------------
INSTALLED="$(du -sk "$ROOT" | cut -f1)"
cat > "$ROOT/DEBIAN/control" <<CONTROL
Package: $PKG
Version: $VER
Section: utils
Priority: optional
Architecture: $ARCH
Maintainer: FeFilings LLC <support@fefilings.com>
Installed-Size: $INSTALLED
Homepage: https://fefilings.com
Description: $DESC
 Part of the Ecosystem: a self-hosted agent harness with an engine, an
 LLM proxy, a routine scheduler, a knowledge base and a project board.
 .
 The service reads its ports from /etc/ecosystem/registry.json and stores
 data under /var/lib/ecosystem. It is installed disabled.
CONTROL

# ---- conffiles ----------------------------------------------
if [ "$ENVFILE" = "1" ]; then
    echo "/etc/ecosystem/$SVC.env" > "$ROOT/DEBIAN/conffiles"
else
    : > "$ROOT/DEBIAN/conffiles"
fi

# ---- build --------------------------------------------------
mkdir -p "$OUTDIR"
DEB="$OUTDIR/${PKG}_${VER}_${ARCH}.deb"

dpkg-deb --root-owner-group --build "$ROOT" "$DEB" >/dev/null
echo "built $DEB ($(du -h "$DEB" | cut -f1))"
