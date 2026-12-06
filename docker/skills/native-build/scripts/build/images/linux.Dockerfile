# Linux native builder: glibc 2.31 (Ubuntu 20.04 base) + gcc/g++ + the JDK's jni headers.
#
# ⚠️ THE BASE IS THE ABI YOU SHIP. Debian 11's glibc is old enough for every supported server (2021+) while
# still being maintained. Never move this to a newer base without deliberately raising baseline.glibc in
# matrix.json — that is the day the .so stops loading on an older host.
#
# ⚠️ The JDK comes from the temurin image rather than `apt install openjdk-17-jdk-headless`: Debian's security
# pool and its index drift apart for a day at a time, and a build that fails with 404 on a package is a build
# nobody can reproduce. A pinned image tag is the reproducible answer.
#
# ⚠️ THE BASE'S OWN SUPPORT LIFECYCLE DOES NOT CHANGE THE ARTIFACT'S ABI. focal is used for its glibc 2.31; if a
# CVE in the builder image forces a newer base, the result is a 2.35 floor and baseline.glibc must move with it.
FROM eclipse-temurin:17-jdk-focal

ENV DEBIAN_FRONTEND=noninteractive

RUN apt-get update && apt-get install -y --no-install-recommends \
        build-essential \
        gcc-aarch64-linux-gnu g++-aarch64-linux-gnu \
        cmake make pkg-config file binutils \
    && rm -rf /var/lib/apt/lists/*

ENV JAVA_HOME=/opt/java/openjdk
ENV PATH="$JAVA_HOME/bin:$PATH"

WORKDIR /work
