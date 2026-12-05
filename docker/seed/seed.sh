#!/bin/bash
# ============================================================
# First-run seed for /rt/appData and /data/reg.
#
# ⚠️ TWO RULES, BOTH LEARNED THE HARD WAY (they are the reason this is a
# one-shot container rather than a line in each service's entrypoint):
#
#   1. SEED, NEVER OVERWRITE. agents.json, esengine.cfg and routines.dat are
#      edited through the console and written by the services. A redeploy that
#      replaced them would erase the agent org, the tool grants and the host
#      lists — silently, on a machine nobody was watching. FORCE_CONFIG=1 takes
#      the image's copy and is what a genuine config change asks for.
#
#   2. MERGE the skill tree, do not replace it. Skills created through the
#      console live in the same directory as the ones that ship, so a bundled
#      skill of the same id is updated file by file and nothing else is removed.
#
# Runs as uid 10001 and exits 0 whether it seeded anything or not: "already
# configured" is a success, not a failure.
# ============================================================
set -euo pipefail

APP=/rt/appData
REG=/data/reg
FORCE_CONFIG="${FORCE_CONFIG:-0}"

mkdir -p "$APP"/sessions "$APP"/skills "$APP"/memory "$APP"/projects "$APP"/trash \
         "$APP"/projects/attachments "$REG"
chmod 755 "$APP" "$REG" 2>/dev/null || true

seeded=0
kept=0

# ---- config files: flat into /rt/appData (the Fe.Linux hosts all read there) ----
while IFS= read -r -d '' file; do
    rel="${file#/seed/tree/}"
    dest="$APP/$rel"

    if [ -e "$dest" ] && [ "$FORCE_CONFIG" != "1" ]; then
        kept=$((kept + 1))
        continue
    fi

    mkdir -p "$(dirname "$dest")"
    cp -a "$file" "$dest"
    echo "   seeded $rel"
    seeded=$((seeded + 1))
done < <(find /seed/tree -type f -print0)

# ---- the port map: this deployment's ONE place for ports ----
if [ -e "$REG/LinuxRegistry.cfg" ] && [ "$FORCE_CONFIG" != "1" ]; then
    echo "   kept existing $REG/LinuxRegistry.cfg"
else
    cp -a /seed/reg/LinuxRegistry.cfg "$REG/LinuxRegistry.cfg"
    echo "   seeded LinuxRegistry.cfg"
fi

# ---- the business corpus: merge, never overwrite ----
# The knowledge base reads /kb. A document a person has edited on this host must
# survive a redeploy, so only missing files are written.
if [ -d /seed/kb ]; then
    mkdir -p /kb
    kb_new=0
    while IFS= read -r -d '' file; do
        rel="${file#/seed/kb/}"
        [ -e "/kb/$rel" ] && continue
        mkdir -p "/kb/$(dirname "$rel")"
        cp -a "$file" "/kb/$rel"
        kb_new=$((kb_new + 1))
    done < <(find /seed/kb -type f -print0)
    echo "   knowledge base: $kb_new document(s) seeded into /kb"

    # ---- kb-history: give a fresh corpus a committed baseline ----
    # The write path commits every change, and a corpus with no repository made the first write
    # return "file written but not committed" — which reads as a failure while the file is on disk.
    # Initialising here means history exists from the first minute, and the identity is set locally so
    # an agent's write does not fail for want of a git user.
    if [ -d /kb ] && [ ! -d /kb/.git ] && command -v git >/dev/null 2>&1; then
        # kb-index-ignore: the index is machine state, not a document. Without this a later
        # `git add -A` (a person tidying up, or a tool) would commit the search index.
        printf '.index/\n' > /kb/.gitignore
        git -C /kb init -q 2>/dev/null || true
        git -C /kb config user.name  "knowledge base" 2>/dev/null || true
        git -C /kb config user.email "kb@localhost"    2>/dev/null || true
        git -C /kb add -A 2>/dev/null || true
        git -C /kb commit -q -m "seed: initial corpus" 2>/dev/null || true
        echo "   knowledge base: initialised its history"
    fi
fi

# ---- the board's token, and the console's copy of it ----
# ES.Projects resolves its token from BOARD_TOKEN, else <data>/token, else it generates one on first
# start — and it starts *after* this seed, so the seed cannot read what it will create. So the seed
# writes the token and the board adopts the file, which also lets the console be given its own copy
# here. The console reads ~/.secrets/harness/<TokenSecret>.token; its board row's secret is
# `board-local`. This is what makes the Board page work on a fresh stack with no SSH and no paste.
# ⚠️ Do not set BOARD_TOKEN on esprojects: the environment wins over the file, and the console's copy
#    would then be a different token.
BOARD_TOKEN_FILE="$APP/projects/token"
CONSOLE_TOKEN="/home/agent/.secrets/harness/board-local.token"
mkdir -p "$(dirname "$CONSOLE_TOKEN")"

if [ -s "$BOARD_TOKEN_FILE" ]; then
    if [ -s "$CONSOLE_TOKEN" ]; then
        echo "   kept the board token and the console's copy of it"
    else
        cp "$BOARD_TOKEN_FILE" "$CONSOLE_TOKEN"
        chmod 600 "$CONSOLE_TOKEN"
        echo "   copied the board's token to $CONSOLE_TOKEN"
    fi
else
    TOKEN=$(openssl rand -hex 32 2>/dev/null || head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n')
    printf '%s\n' "$TOKEN" > "$BOARD_TOKEN_FILE"; chmod 600 "$BOARD_TOKEN_FILE"
    printf '%s\n' "$TOKEN" > "$CONSOLE_TOKEN"; chmod 600 "$CONSOLE_TOKEN"
    echo "   generated the board token at $BOARD_TOKEN_FILE"
    echo "   and the console's copy at $CONSOLE_TOKEN"
fi

# ---- the trigger key: only if the operator has not mounted one ----
KEY=/home/agent/.secrets/routine-trigger.key
if [ ! -e "$KEY" ]; then
    mkdir -p "$(dirname "$KEY")"
    # 32 bytes, hex — the manager reads the file and compares the header to it.
    openssl rand -hex 32 > "$KEY" 2>/dev/null || head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n' > "$KEY"
    chmod 600 "$KEY"
    echo "   generated $KEY"
    echo "   ⚠️  READ IT AND PUT THE SAME VALUE IN THE PORTAL'S RoutineTrigger:Key —"
    echo "       the trigger endpoint will refuse every call until the two agree."
else
    echo "   kept mounted $KEY"
fi

# ---- the stack's OWN certificate authority (never the estate's) ----
# ⚠️ Security, not branding: a customer stack must have an independent root, so a certificate issued by one is
#    worthless to the other and no FeFilings identity ships in a downloadable bundle. The subject is deliberately
#    neutral. If a stack already has a CA, it is KEPT — regenerating would invalidate every device certificate the
#    operator has already enrolled.
CA_DIR=/home/agent/.secrets/ca
mkdir -p "$CA_DIR"
chmod 700 "$CA_DIR"

if [ -s "$CA_DIR/tls-ca.key" ] && [ -s "$CA_DIR/tls-ca.crt" ]; then
    echo "   kept this stack's TLS CA ($CA_DIR)"
else
    if command -v openssl >/dev/null 2>&1; then
        openssl genrsa -out "$CA_DIR/tls-ca.key" 4096 2>/dev/null
        chmod 600 "$CA_DIR/tls-ca.key"
        openssl req -x509 -new -nodes -key "$CA_DIR/tls-ca.key" -sha256 -days 3650 \
            -subj "/CN=EcoScratch Local CA/O=EcoScratch/OU=harness" \
            -addext "basicConstraints=critical,CA:TRUE,pathlen:0" \
            -addext "keyUsage=critical,keyCertSign,cRLSign" \
            -addext "subjectKeyIdentifier=hash" \
            -out "$CA_DIR/tls-ca.crt" 2>/dev/null
        chmod 644 "$CA_DIR/tls-ca.crt"
        [ -f "$CA_DIR/deny.txt" ] || { : > "$CA_DIR/deny.txt"; chmod 600 "$CA_DIR/deny.txt"; }
        echo "   generated a certificate authority for this stack at $CA_DIR"
        echo "   sha256 $(openssl x509 -in "$CA_DIR/tls-ca.crt" -noout -fingerprint -sha256 | sed 's/.*=//')"
    else
        echo "   !! openssl is missing, so no CA was generated — device certificates cannot be issued"
    fi
fi

echo "== seed done: $seeded file(s) written, $kept kept as configured"
exit 0
