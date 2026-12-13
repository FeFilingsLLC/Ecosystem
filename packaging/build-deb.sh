#!/bin/bash
# ============================================================
# Build an Ecosystem Debian package from a self-contained publish.
#
#   packaging/build-deb.sh <service> <version> <arch> [outdir]
#
#   service   esengine | esllmproxy | esroutine | eskb | esprojects | escentral
#   arch      amd64 | arm64
#
# ⚠️ Self-contained: the payload carries its own .NET runtime, so there is no
#    runtime dependency to get wrong on a machine that has never seen dotnet.
# ============================================================
set -euo pipefail

SVC="${1:?usage: build-deb.sh <service> <version> <arch> [outdir]}"
VER="${2:?version required, e.g. 0.2.0}"
ARCH="${3:?arch required: amd64 or arm64}"
OUTDIR="${4:-$PWD/dist}"

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RID="linux-$ARCH"
PKG="ecosystem-$SVC"

# service -> project : binary : description
case "$SVC" in
    esengine)   PROJ=ES.EngineLinuxService;      BIN=ES.EngineLinuxService;      DESC="Ecosystem Engine — agent loop and execution layer" ;;
    esllmproxy) PROJ=ES.LLMProxy;                BIN=ES.LLMProxy;                DESC="Ecosystem LLM proxy — gRPC wrapper over OpenAI-compatible endpoints" ;;
    esroutine)  PROJ=ES.Routine.Manager.Linux;   BIN=ES.Routine.Manager.Linux;   DESC="Ecosystem Routine Manager — cron-style scheduler" ;;
    eskb)       PROJ=ES.KB;                      BIN=ES.KB;                      DESC="Ecosystem knowledge base — retrieval and ask" ;;
    esprojects) PROJ=ES.Projects;                BIN=ES.Projects;                DESC="Ecosystem project board" ;;
    escentral)  PROJ=ES.Web.Central;             BIN=ES.Web.Central;             DESC="Ecosystem Central — the web console" ;;
    *) echo "unknown service: $SVC"; exit 1 ;;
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

# data + key directories are created by postinst so they can be preserved on remove

# ---- systemd unit (shipped DISABLED: installing is not starting) ----
cat > "$ROOT/lib/systemd/system/$PKG.service" <<UNIT
[Unit]
Description=$DESC
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=ecosystem
Group=ecosystem
WorkingDirectory=/opt/ecosystem/$SVC
ExecStart=/opt/ecosystem/$SVC/$BIN
Environment=DOTNET_ENVIRONMENT=Production
Environment=DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
Environment=HARNESS_REGISTRY=/etc/ecosystem/registry.json
Environment=HARNESS_KEY_DIR=/var/lib/ecosystem/keys
Restart=always
RestartSec=5
NoNewPrivileges=yes

[Install]
WantedBy=multi-user.target
UNIT

# ---- maintainer scripts -------------------------------------
cat > "$ROOT/DEBIAN/postinst" <<POSTINST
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
# Per-service secrets. The routine manager refuses its HTTP endpoint without keys here, and says so —
# create the directory so the message points at a place that exists.
install -d -o ecosystem -g ecosystem -m 0750 /var/lib/ecosystem/.secrets

# The services write to /rt/appData, which FeCore fixes (there is no env override yet).
# Point it at the packaged data directory when the machine has no /rt of its own, and leave
# an existing /rt/appData alone — that is a box with a deployment already on it.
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

if [ -d /run/systemd/system ]; then
    systemctl daemon-reload >/dev/null 2>&1 || true
fi

echo "$PKG installed. It is NOT started and NOT enabled."
echo "  configure : /etc/ecosystem/registry.json"
echo "  start     : systemctl enable --now $PKG"
exit 0
POSTINST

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
# ⚠️ Removing a package is not a request to delete data. /var/lib/ecosystem survives until
# somebody says otherwise, out loud, with rm.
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
 The service binds its ports from /etc/ecosystem/registry.json and stores
 data under /var/lib/ecosystem. It is installed disabled.
CONTROL

# ---- build --------------------------------------------------
mkdir -p "$OUTDIR"
DEB="$OUTDIR/${PKG}_${VER}_${ARCH}.deb"

# conffile marker: nothing shipped under /etc is a conffile yet, so the list is empty on purpose.
: > "$ROOT/DEBIAN/conffiles"

dpkg-deb --root-owner-group --build "$ROOT" "$DEB" >/dev/null
echo "built $DEB ($(du -h "$DEB" | cut -f1))"
