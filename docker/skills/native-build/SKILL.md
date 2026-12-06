---
name: native-build
description: Use when building a C++/Rust native library for Windows, Linux and Android and wrapping it for Java (JNI). Ships a pinned multi-target build contract that verifies its own artifacts.
---

# Native build — one C++ library, six artifacts, one jar

Use this when a project needs **native binaries for more than one platform** and a Java face on them. It is a
build contract, not a lesson: the toolchains live in pinned container images, so the host installs nothing and
two machines produce the same bytes.

## The contract

| target | image | artifact |
|---|---|---|
| `linux-x64`, `linux-arm64` | gcc/clang on glibc 2.31 (Ubuntu 20.04 base) | `lib<lib>.so` |
| `windows-x64` | **mingw-w64 cross-compile** (C ABI only) | `<lib>.dll` |
| `android-arm64-v8a`, `android-armeabi-v7a`, `android-x86_64` | **NDK**, `minSdk` from the matrix | `lib<lib>.so` |

```sh
./build.sh --list                 # what this contract can build, read from build/matrix.json
./build.sh --images               # first run only: build the builder images (~6.5 GB)
./build.sh                        # build + verify every target
./build.sh --deliver-to ./delivery
```

PowerShell is the same contract with PowerShell spelling: `.\build.ps1 -List`, `-Images`, `-Target linux-x64`,
`-DeliverTo .\delivery`. Same verbs, same order of work, and the two write byte-identical artifacts.

**Docker must be reachable.** Nothing else is needed on the host — no compiler, no JDK. If the daemon is not
reachable from the shell (a container, a locked-down laptop), `docs/sockets.md` in the kit has the ways to fix it
and the three fallbacks when policy forbids all of them.

## What the build proves, every time

```
-- [linux-arm64] dist/linux-arm64/libfuel.so (312384 bytes)
   ok    arch AArch64
   ok    glibc floor 2.17 (baseline 2.31)
   deps  libc.so.6 ld-linux-aarch64.so.1
   ok    JNI exports 1/1
-- [linux-arm64] verified
```

- **arch** — the file is the architecture the matrix promised (for PE, judged by file format, not the
  `architecture:` line, which says i386 for x64 too).
- **glibc floor** — the highest `GLIBC_*` symbol needed, compared as a *version* against the baseline.
- **deps** — anything not statically linked is a file somebody must ship. An unexpected DLL in the list is a
  jar that works everywhere except one platform.
- **JNI exports** — every `Java_…` symbol `javac -h` promised is exported. Catches a lost `extern "C"`, which
  otherwise surfaces as `UnsatisfiedLinkError` in the customer's JVM.
- **the artifact is deleted on failure**, so a failed build cannot be delivered by accident.
- on Linux x64 the library is also **loaded into a JVM and called** before the script returns.

## The rules that make it work

1. **No C++ type may cross the JNI boundary.** mingw and MSVC have different C++ ABIs; a pure `extern "C"` facade
   is C ABI and interchangeable. A `std::string` in a signature silently breaks Windows.
2. **The Linux base image is the ABI you ship.** Raising the base raises the glibc floor; change
   `baseline.glibc` in the matrix at the same time or the verification will fail — which is the point.
3. **Static runtime, or ship the runtime.** `-static-libgcc -static-libstdc++` (and `-static-libstdc++` on
   Android so `libc++_shared.so` is not needed).
4. **The jar carries no natives.** The application installs them — `jniLibs/<abi>/` on Android,
   `natives/<target>/` on the desktop. A second copy inside the jar is a bug that depends on load order.
5. **A Linux JDK has no Windows `jni_md.h`.** The kit carries one (`build/jni/win32/jni_md.h`); without it a
   cross-build cannot compile at all.
6. **Containers must run as the invoking user** (`--user $(id -u):$(id -g)`), or every artifact lands owned by
   root and the next build cannot replace it.

## Adding a target

Add a row to `build/matrix.json`; add a Dockerfile in `build/images/` only if it needs a new toolchain. Both
entry scripts and the delivery read the matrix, so nothing else changes.

## Delivering to an application

`--deliver-to` writes `lib/<lib>.jar`, `natives/<target>/`, `android/jniLibs/<abi>/` and a `manifest.json` with
hashes, sizes and the commit. It **refuses to write a partial delivery**: a jar beside five of six natives is not
a smaller delivery, it is a broken one that fails only where it is missing.

Run it, paste the verification block into the summary, and never edit `verify.sh` to make a check pass — the
check failing is the finding.
