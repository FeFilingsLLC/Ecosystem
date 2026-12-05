#!/bin/bash
# ============================================================
# Create the console gate's certificate and login.
#
#   bash scripts/gen-certs.sh <address-or-ip> [user]
#
# ⚠️ The console has NO login of its own — this certificate and this htpasswd are
# the whole of the authentication. Generate them before `docker compose --profile
# tls up`, because nginx with no certificate starts and serves nothing useful.
#
# The SAN must be the address PEOPLE TYPE. A certificate for the hostname does
# not validate for an IP literal, and vice versa; that mismatch is the usual
# reason a self-signed cert "does not work" when it is in fact correct.
# ============================================================
set -euo pipefail

ADDRESS="${1:?usage: gen-certs.sh <address-or-ip> [user]}"
USER_NAME="${2:-EcoScratch}"
cd "$(dirname "$0")/.."

mkdir -p tls

# ⚠️ Say it out loud. Without this the openssl failure was sent to /dev/null and `set -e` exited with
# NO output at all: the script looked like it had done nothing, and nginx then failed to start with
# "cannot load certificate ... No such file or directory" — a long way from the real cause.
if [ ! -f tls/server.crt ] && ! command -v openssl >/dev/null 2>&1; then
    echo "gen-certs: openssl is not installed on this host." >&2
    echo "           Install it (apt-get install openssl), or generate the pair inside a container:" >&2
    echo "           docker run --rm -v \"\$PWD/tls:/tls\" alpine:3.20 sh -c 'apk add -q openssl && openssl req -x509 -newkey rsa:2048 -nodes -days 825 -keyout /tls/server.key -out /tls/server.crt -subj /CN=ecoscratch-central -addext subjectAltName=IP:${ADDRESS}'" >&2
    exit 1
fi

if [ -f tls/server.crt ]; then
    echo "   tls/server.crt already exists — keeping it (delete it to reissue)"
else
    openssl req -x509 -newkey rsa:2048 -nodes -days 825 \
        -keyout tls/server.key -out tls/server.crt \
        -subj "/CN=ecoscratch-central" \
        -addext "subjectAltName=IP:${ADDRESS}" \
        -addext "basicConstraints=critical,CA:FALSE" \
        -addext "keyUsage=critical,digitalSignature,keyEncipherment" \
        -addext "extendedKeyUsage=serverAuth" 2>/dev/null
    chmod 600 tls/server.key
    echo "   wrote tls/server.{crt,key} for IP:${ADDRESS}"
fi

# One login, generated once and PRINTED ONCE. It is not written to the repo or
# to the compose file; it lives only in tls/htpasswd (gitignored).
if [ -f tls/htpasswd ]; then
    echo "   tls/htpasswd already exists — keeping it"
else
    PASSWORD="${GATE_PASSWORD:-$(openssl rand -base64 18 | tr -d '/+=')}"
    if command -v htpasswd >/dev/null 2>&1; then
        # -B: bcrypt. -i: read the password from stdin, so it never appears in the
        # process list (`htpasswd -b` puts it in argv, which any user on the box can read).
        printf '%s\n' "$PASSWORD" | htpasswd -B -i -c tls/htpasswd "$USER_NAME"
    else
        # htpasswd is in apache2-utils, which a bare host does not have. nginx
        # reads apr1 too, and openssl is already required for the certificate.
        printf '%s:%s\n' "$USER_NAME" "$(openssl passwd -apr1 "$PASSWORD")" > tls/htpasswd
    fi
    # 0644, and that is deliberate: the file holds a HASH, not a password, and
    # nginx's worker user (not root) must be able to read it — 0640 gave a
    # "Permission denied" in the error log and a 500 to every authenticated
    # request, which reads like a broken login rather than a file mode.
    chmod 644 tls/htpasswd
    echo
    echo "   ============================================================"
    echo "   login for ${USER_NAME}:"
    echo "     ${PASSWORD}"
    echo "   This is printed once. It is stored only in tls/htpasswd."
    echo "   ============================================================"
    echo
fi

ls -l tls
