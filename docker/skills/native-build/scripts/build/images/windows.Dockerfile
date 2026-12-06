# Windows (x64) native builder, cross-compiled from Linux.
#
# ⚠️ THIS IS ONLY VALID BECAUSE NO C++ TYPE CROSSES THE JNI BOUNDARY. mingw-w64 and MSVC have different C++
# ABIs, so a class or std::string in a jni signature would break. A pure `extern "C"` JNI facade is C ABI,
# and that is interchangeable — which is what makes shipping a Windows DLL from a Linux container safe.
#
# ⚠️ STATIC RUNTIME IS NOT OPTIONAL. The link uses -static-libgcc -static-libstdc++; without it the DLL needs
# libstdc++-6.dll and libgcc_s_seh-1.dll on the customer's machine and the jar fails only on Windows.
FROM eclipse-temurin:17-jdk-focal

ENV DEBIAN_FRONTEND=noninteractive

RUN apt-get update && apt-get install -y --no-install-recommends \
        mingw-w64 \
        cmake make file binutils-mingw-w64-x86-64 \
    && rm -rf /var/lib/apt/lists/*

ENV JAVA_HOME=/opt/java/openjdk
ENV PATH="$JAVA_HOME/bin:$PATH"

WORKDIR /work
