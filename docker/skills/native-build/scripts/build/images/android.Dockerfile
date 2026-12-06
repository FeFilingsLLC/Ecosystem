# Android native builder: the NDK's own clang + sysroot, plus the JDK for javac.
#
# ⚠️ THE NDK VERSION IS THE ABI. r27c is pinned here; bump the URL and the image tag together, never one alone.
# ⚠️ minSdkVersion lives in matrix.json (baseline.androidApi) and is passed as --target=<triple><api>; a
# library compiled for a higher API level loads on nothing older, which is invisible until a device tries.
FROM eclipse-temurin:17-jdk-focal

ENV DEBIAN_FRONTEND=noninteractive
ENV NDK_VERSION=r27c
ENV ANDROID_NDK_HOME=/opt/android-ndk

RUN apt-get update && apt-get install -y --no-install-recommends \
        ca-certificates curl unzip file \
    && rm -rf /var/lib/apt/lists/*

RUN curl -fsSL -o /tmp/ndk.zip \
        "https://dl.google.com/android/repository/android-ndk-${NDK_VERSION}-linux.zip" \
    && unzip -q /tmp/ndk.zip -d /opt \
    && mv "/opt/android-ndk-${NDK_VERSION}" "$ANDROID_NDK_HOME" \
    && rm -f /tmp/ndk.zip \
    && test -f "$ANDROID_NDK_HOME/toolchains/llvm/prebuilt/linux-x86_64/sysroot/usr/include/jni.h"

ENV JAVA_HOME=/opt/java/openjdk
ENV PATH="$JAVA_HOME/bin:$PATH"

WORKDIR /work
