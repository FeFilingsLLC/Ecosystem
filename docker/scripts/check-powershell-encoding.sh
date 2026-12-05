#!/usr/bin/env bash
# check-powershell-encoding.sh - a delivered .ps1 must be pure ASCII with a UTF-8 BOM.
#
# Why this exists: measured on 2026-12-02, on a Windows host, against the published archive.
#
#   At C:\...\update.ps1:84 char:63
#   Die "$Install has no docker-compose.yml pass -Install <dir>"
#   The '<' operator is reserved for future use
#
# The sentence had an em dash in it. In UTF-8 that is three bytes, E2 80 94; Windows PowerShell 5.1 reads a .ps1
# WITHOUT a BOM as the system ANSI code page, so the third byte became 0x94 - a right double quote. The string
# ended there, "pass -Install <dir>" was parsed as code, and the first '<' stopped the file. The same script was
# fine on PowerShell 7, which assumes UTF-8: a defect that only exists on the version Windows ships.
#
# Usage:  check-powershell-encoding.sh <dir> [<dir> ...]
# Exit 0 clean, 1 anything unparseable, 2 usage.
set -uo pipefail

[ $# -ge 1 ] || { echo "usage: $0 <dir> [<dir> ...]" >&2; exit 2; }

fail=0
checked=0

for root in "$@"; do
    [ -d "$root" ] || { echo "no such directory: $root" >&2; exit 2; }

    while IFS= read -r file; do
        checked=$((checked + 1))

        # 1. a BOM, so 5.1 decodes the file as UTF-8 whatever is in it
        if [ "$(head -c 3 "$file" | od -An -tx1 | tr -d ' \n')" != "efbbbf" ]; then
            echo "!! no UTF-8 BOM: $file" >&2
            fail=1
        fi

        # 2. no byte above 127 AFTER the BOM (the BOM is three of them, and flagging it would fail every
        #    correct file), so no code page can reinterpret a quote or a bracket
        if dd if="$file" bs=1 skip=3 2>/dev/null | LC_ALL=C grep -qP '[\x80-\xFF]' 2>/dev/null; then
            echo "!! non-ASCII bytes: $file" >&2
            dd if="$file" bs=1 skip=3 2>/dev/null | LC_ALL=C grep -nP '[\x80-\xFF]' | head -3 | sed 's/^/     /' >&2
            fail=1
        fi
    done < <(find "$root" -name '*.ps1' -not -path '*/obj/*' -not -path '*/bin/*' | sort)
done

if [ "$fail" != 0 ]; then
    echo "!! a .ps1 above would fail to parse on Windows PowerShell 5.1" >&2
    exit 1
fi

echo "   $checked PowerShell script(s): ASCII with a UTF-8 BOM"
