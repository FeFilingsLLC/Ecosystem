#!/bin/sh
# Runs INSIDE a builder image. Never called by hand from the host — build.sh / build.ps1 pass the matrix row in
# as environment variables, so the flags for a target are decided in exactly one place.
#
#   TARGET OS ARCH ARTIFACT GLIBC_FLOOR ANDROID_API
#
# ⚠️ javac RUNS FIRST AND ITS HEADERS ARE COMPILED AGAINST. `javac -h` writes the exact C prototypes for the
# native methods in the Java sources; the JNI glue includes them, so a Java-side signature change that the C++
# does not follow becomes a COMPILE error here instead of an UnsatisfiedLinkError in the customer's JVM.
set -eu

: "${TARGET:?}" "${OS:?}" "${ARCH:?}" "${ARTIFACT:?}" "${LIBRARY:?}"

OUT="dist/$TARGET"
INC="build/jni/include"

mkdir -p "$OUT" "$INC" java/out

echo "== [$TARGET] javac + headers"
find java/src -name '*.java' > /tmp/java-sources.txt
javac -d java/out -h "$INC" @/tmp/java-sources.txt

SOURCES=$(find src -name '*.cpp')

case "$OS" in
  linux)
    if [ "$ARCH" = "aarch64" ]; then
        CXX="aarch64-linux-gnu-g++"
    else
        CXX="g++"
    fi

    echo "== [$TARGET] $CXX"
    # ⚠️ -static-libstdc++/-static-libgcc: the .so must depend on libc alone, or every host needs the same
    # libstdc++ version the image happened to have.
    $CXX -std=c++17 -O2 -fPIC -shared \
         -static-libstdc++ -static-libgcc \
         -Wl,--no-undefined -Wl,-soname,"$ARTIFACT" \
         -I src -I "$INC" -I "$JAVA_HOME/include" -I "$JAVA_HOME/include/linux" \
         $SOURCES -o "$OUT/$ARTIFACT"
    ;;

  windows)
    echo "== [$TARGET] x86_64-w64-mingw32-g++"
    # ⚠️ -I build/jni/win32 COMES FIRST: the Linux JDK has no Windows jni_md.h, and jni.h includes one
    # unconditionally. The vendored header supplies JNIEXPORT/JNICALL for a PE target.
    # ⚠️ --no-insert-timestamp: without it the PE header carries the link time, so the same source produces a
    # different DLL every minute and "did the artifact change?" cannot be answered from a hash.
    x86_64-w64-mingw32-g++ -std=c++17 -O2 -shared \
         -static-libstdc++ -static-libgcc \
         -Wl,--no-undefined \
         -Wl,--no-insert-timestamp \
         -I build/jni/win32 -I src -I "$INC" -I "$JAVA_HOME/include" \
         $SOURCES -o "$OUT/$ARTIFACT" -Wl,--out-implib,"$OUT/${LIBRARY}.dll.a"
    ;;

  android)
    : "${ANDROID_NDK_HOME:?}" "${ANDROID_API:?}"
    TOOLCHAIN="$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/linux-x86_64"

    case "$ARCH" in
      aarch64) TRIPLE="aarch64-linux-android" ;;
      arm)     TRIPLE="armv7a-linux-androideabi" ;;
      x86_64)  TRIPLE="x86_64-linux-android" ;;
      *) echo "!! unknown android arch [$ARCH]"; exit 1 ;;
    esac

    CXX="$TOOLCHAIN/bin/${TRIPLE}${ANDROID_API}-clang++"

    echo "== [$TARGET] $CXX (API $ANDROID_API)"
    # ⚠️ -static-libstdc++ keeps libc++_shared.so out of the delivery: an APK that needs an extra .so nobody
    # packaged fails only on the device.
    $CXX -std=c++17 -O2 -fPIC -shared \
         -static-libstdc++ \
         -Wl,--no-undefined -Wl,-soname,"$ARTIFACT" \
         -I src -I "$INC" -I "$TOOLCHAIN/sysroot/usr/include" \
         $SOURCES -o "$OUT/$ARTIFACT"
    ;;

  *)
    echo "!! unknown os [$OS]"; exit 1 ;;
esac

sh build/verify.sh

# A Linux build is the only one that can be LOADED here, so it is the only one that gets a runtime proof.
if [ "$OS" = "linux" ] && [ "$ARCH" = "x86_64" ]; then
    echo "== [$TARGET] loading the library in a JVM"
    java -cp java/out -Djava.library.path="$OUT" com.example.fuel.Selftest
fi

echo "== [$TARGET] done: $OUT/$ARTIFACT"
