# Native build contract — C++ library + JNI wrapper, delivered as a jar and natives

One C++ library, one `extern "C"` JNI facade, three operating systems, six artifacts, one jar. Every compiler
lives in a pinned container image, so the host installs nothing and two people on two machines get byte-identical
builds.

```sh
./build.sh --list                 # what this contract can build, read from build/matrix.json
./build.sh --images               # first run only: build the three builder images (~7 GB total)
./build.sh                        # build and verify every target
./build.sh --deliver-to ./delivery  # …and lay out jar + natives + jniLibs + manifest
```

PowerShell is the same contract: `.\build.ps1 -List`, `.\build.ps1 -Images`, `.\build.ps1 -DeliverTo .\delivery`.

## What proves it worked

Every target prints a block like this and **fails the build** if any line does not hold:

```
-- [linux-arm64] dist/linux-arm64/libfuel.so (312384 bytes)
   ok    arch AArch64
   ok    glibc floor 2.17 (baseline 2.31)
   deps  libc.so.6 ld-linux-aarch64.so.1
   ok    JNI exports 1/1
-- [linux-arm64] verified
```

- **arch** — the file really is the architecture the matrix promised.
- **glibc floor** — the highest `GLIBC_*` symbol the library needs. Above the baseline and the build fails, because
  that is the day the `.so` stops loading on an older host.
- **deps** — anything not statically linked is a file somebody has to ship. `libstdc++`/`libgcc` are linked
  statically on purpose; a `libstdc++-6.dll` requirement on Windows is a jar that works everywhere but there.
- **JNI exports** — every `Java_…` symbol that `javac -h` said should exist is actually exported. This is the
  check that catches a missing `extern "C"`, which otherwise surfaces as `UnsatisfiedLinkError` in the customer's
  JVM.
- **the artifact is deleted on failure**, so a failed build cannot be delivered by accident.

The Linux x64 build is also **loaded into a JVM and called** (`SELFTEST OK: add(2,3) = 5`) before the script
returns. Verification without a load is a guess.

## The four decisions baked in

1. **Windows is cross-compiled with mingw-w64 from Linux.** That is only safe because the JNI surface is pure C
   ABI — no C++ class, no `std::string` in a signature. If a C++ type ever crosses the boundary this breaks
   silently and the Windows DLL must be built with MSVC instead (see `build/images/windows.Dockerfile`).
2. **The Linux base image is the ABI you ship.** `eclipse-temurin:17-jdk-focal` gives glibc 2.31. Move the base
   forward only when you mean to raise `baseline.glibc`.
3. **Android is NDK-pinned (r27c) and API-pinned (21)** through `baseline.androidApi`; `libc++` is static so the
   app never has to package `libc++_shared.so`.
4. **The jar carries no natives.** The app installs them — `jniLibs/<abi>/` on Android, `natives/<target>/` on the
   desktop. A jar that also unpacked its own copy would give two candidates and a bug that depends on load order.

## Where things live

```
build/matrix.json          the contract: targets, arches, images, glibc floor, API level
build/images/*.Dockerfile  one image per OS, pinned by tag
build/inside.sh            the compile, inside a container (the only place flags are decided)
build/verify.sh            the checks above, inside the same container so the tools always match
build/jni/win32/jni_md.h   vendored: a Linux JDK has no Windows jni_md.h, and jni.h includes one
build.sh / build.ps1       two entry points, one contract
tools/matrix.py            reads the matrix for the shell scripts
tools/deliver.py           lays out the delivery, refusing a partial one
docs/sockets.md            how the daemon is reached (Docker Desktop, WSL, container, locked down)
docs/delivery.md           the layout the application consumes
```

`src/` and `java/` hold a working sample (`fuel_add` → `Fuel.add`) that exercises the whole pipeline. Replace
them with the real sources; keep `build/` as it is.

## Adding a target

Add a row to `build/matrix.json` and, if it needs a new toolchain, a Dockerfile in `build/images/`. Nothing else
changes — both entry scripts and the delivery read the matrix.

## What to hand an agent

> Run `./build.sh --list`. Build only the targets you need. Paste the verification block into your summary; if a
> check fails, the artifact was deleted and the reason is in the line above it. Never "fix" a failing check by
> editing `verify.sh`.
