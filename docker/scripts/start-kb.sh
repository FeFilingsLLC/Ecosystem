#!/bin/bash
# ============================================================
# Start the knowledge base, building its index first if this corpus has never
# been indexed.
#
# ⚠️ ES.KB REFUSES to start without an index ("no index at … — run the indexer
# first") and that guard is deliberate: an empty knowledge base that looks healthy
# is worse than one that is visibly down. So a fresh host needs `ES.KB index` once,
# and this is the place that knows it.
#
# The index is derived, not data: deleting it only costs a rebuild.
# ============================================================
set -euo pipefail

INDEX="${KB_ROOT:-/kb}/.index/kb.sqlite3"

if [ ! -f "$INDEX" ]; then
    echo "[kb] no index at $INDEX — building one from ${KB_ROOT:-/kb}"
    ./ES.KB index || {
        echo "[kb] !! the indexer failed; the service will not start without an index" >&2
        exit 1
    }
fi

exec ./ES.KB
