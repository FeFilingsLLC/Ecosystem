#!/bin/sh
# Verify one artifact against the matrix row. Runs inside the builder image, right after the link.
#
# ⚠️ THIS IS THE PART THAT STOPS "IT BUILT" FROM MEANING "IT WORKS". Every check below is a failure that
# otherwise surfaces at the customer: wrong architecture, a glibc floor above the supported host, a dependency
# nobody packages, or a Java_ symbol that was not exported because the glue lost its extern "C".
set -eu

: "${TARGET:?}" "${OS:?}" "${ARCH:?}" "${ARTIFACT:?}"

FILE="dist/$TARGET/$ARTIFACT"
INC="build/jni/include"
FAILED=0

fail() { echo "   FAIL  $*"; FAILED=1; }
ok()   { echo "   ok    $*"; }

echo "-- [$TARGET] $FILE ($(wc -c < "$FILE") bytes)"

# ---------------------------------------------------------------- architecture
case "$OS" in
  linux|android)
    MACHINE=$(readelf -h "$FILE" | awk -F: '/Machine:/ {gsub(/^ +/, "", $2); print $2}')
    case "$ARCH:$MACHINE" in
      x86_64:*X86-64*)  ok "arch $MACHINE" ;;
      aarch64:*AArch64*) ok "arch $MACHINE" ;;
      arm:*ARM*)        ok "arch $MACHINE" ;;
      *)                fail "arch is [$MACHINE], matrix says [$ARCH]" ;;
    esac
    ;;
  windows)
    # ⚠️ NOT the "architecture:" line — a PE file reports `architecture: i386` there for BOTH 32- and 64-bit,
    # which is how a correct x64 DLL got failed once. The file format is the truth: pei-x86-64 vs pei-i386.
    FMT=$(x86_64-w64-mingw32-objdump -f "$FILE" | sed -n 's/^.*file format //p' | tr -d '\r')
    case "$ARCH:$FMT" in
      x86_64:*pei-x86-64*) ok "arch x86-64 (PE, $FMT)" ;;
      *)                   fail "arch is [$FMT], matrix says [$ARCH]" ;;
    esac
    ;;
esac

# ---------------------------------------------------------------- glibc floor
if [ "$OS" = "linux" ]; then
    FLOOR="${GLIBC_FLOOR:?}"
    HIGHEST=$(readelf --version-info "$FILE" \
              | grep -o 'GLIBC_[0-9][0-9.]*' | sed 's/GLIBC_//' | sort -Vu | tail -1)
    HIGHEST="${HIGHEST:-none}"

    # ⚠️ sort -V comparison, not a string compare: "2.9" > "2.31" is true as text and false as a version.
    if [ "$HIGHEST" = "none" ]; then
        ok "no glibc symbol requirement (fully static)"
    elif [ "$(printf '%s\n%s\n' "$FLOOR" "$HIGHEST" | sort -V | tail -1)" = "$FLOOR" ] || [ "$HIGHEST" = "$FLOOR" ]; then
        ok "glibc floor $HIGHEST (baseline $FLOOR)"
    else
        fail "glibc floor $HIGHEST is above the baseline $FLOOR"
    fi
fi

# ---------------------------------------------------------------- dependencies
if [ "$OS" = "linux" ]; then
    NEEDED=$(readelf -d "$FILE" | sed -n 's/.*NEEDED.*\[\(.*\)\]/\1/p' | tr '\n' ' ')
    echo "   deps  ${NEEDED:-none}"

    for lib in $NEEDED; do
        case "$lib" in
            libc.so.6|libm.so.6|libdl.so.2|librt.so.1|libpthread.so.0|ld-linux-*.so.*) ;;
            *) fail "unexpected dependency [$lib] — it must be statically linked or shipped" ;;
        esac
    done
elif [ "$OS" = "android" ]; then
    NEEDED=$(readelf -d "$FILE" | sed -n 's/.*NEEDED.*\[\(.*\)\]/\1/p' | tr '\n' ' ')
    echo "   deps  ${NEEDED:-none}"

    case "$NEEDED" in
        *libc++_shared.so*) fail "links libc++_shared.so — the device would need it packaged" ;;
    esac
elif [ "$OS" = "windows" ]; then
    DEPS=$(x86_64-w64-mingw32-objdump -p "$FILE" | sed -n 's/^\s*DLL Name: //p' | tr '\n' ' ')
    echo "   deps  ${DEPS:-none}"

    for dll in $DEPS; do
        case "$dll" in
            KERNEL32.dll|msvcrt.dll|api-ms-win-*) ;;
            *) fail "unexpected dependency [$dll] — statically link it or ship it beside the jar" ;;
        esac
    done
fi

# ---------------------------------------------------------------- JNI exports
EXPECTED=$(grep -ho 'Java_[A-Za-z0-9_]*' "$INC"/*.h 2>/dev/null | sort -u || true)

if [ -z "$EXPECTED" ]; then
    fail "no Java_ prototypes in $INC — javac -h produced nothing, so nothing was checked"
else
    case "$OS" in
        linux|android)
            EXPORTED=$(readelf --dyn-syms --wide "$FILE" | awk '$4 == "FUNC" && $8 != "UND" {print $8}') ;;
        windows)
            EXPORTED=$(x86_64-w64-mingw32-nm -g --defined-only "$FILE" | awk '$2 ~ /^[Tt]$/ {print $3}') ;;
    esac

    MISSING=0
    for symbol in $EXPECTED; do
        if ! printf '%s\n' "$EXPORTED" | grep -qx "$symbol"; then
            fail "no export for $symbol"
            MISSING=1
        fi
    done

    COUNT=$(printf '%s\n' "$EXPECTED" | wc -l)
    [ "$MISSING" = "0" ] && ok "JNI exports $COUNT/$COUNT"
fi

if [ "$FAILED" != "0" ]; then
    # ⚠️ THE ARTIFACT IS REMOVED, NOT LEFT BESIDE THE OTHERS. A dist/ that still holds the library that just
    # failed its checks is a dist/ someone ships by mistake — the delivery step copies whatever is there.
    rm -f "$FILE"
    echo "-- [$TARGET] VERIFY FAILED — $FILE removed so it cannot be delivered"
    exit 1
fi

echo "-- [$TARGET] verified"
