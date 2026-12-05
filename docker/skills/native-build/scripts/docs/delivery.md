# The delivery — what the application consumes

`./build.sh --deliver-to ./delivery` (or `.\build.ps1 -DeliverTo .\delivery`) writes:

```
delivery/
  lib/<lib>.jar                      the Java classes — host-independent, contains NO natives
  natives/linux-x64/<lib>.so         desktop Linux, loaded with -Djava.library.path
  natives/linux-arm64/<lib>.so
  natives/windows-x64/<lib>.dll
  android/jniLibs/arm64-v8a/<lib>.so   copied into the app's jniLibs by hand
  android/jniLibs/armeabi-v7a/<lib>.so
  android/jniLibs/x86_64/<lib>.so
  manifest.json                      every artifact: path, size, sha256, commit, baseline
```

## Installing into the app

**Android** — copy the `android/jniLibs/*` tree into the app module's `src/main/jniLibs/`:

```sh
cp -r delivery/android/jniLibs app/src/main/jniLibs
```

The ABI folder names are the ones the platform expects (`arm64-v8a`, `armeabi-v7a`, `x86_64`); a file in the
wrong folder is silently not packaged. `System.loadLibrary("<lib>")` then finds it — no extraction, no
`android:extractNativeLibs`.

**Desktop** — ship `natives/<target>/` beside the jar and point the JVM at it:

```sh
java -cp lib/<lib>.jar -Djava.library.path=natives/linux-x64 com.example.App
```

Or install them into a directory already on the loader path (`/usr/local/lib`, `%PATH%`). ⚠️ There is no
automatic extraction: if the application does not put the right native in front of `loadLibrary`, the failure is
`UnsatisfiedLinkError` at first use, and it names the library it could not find.

## Release checklist

1. `./build.sh` — six `verified` lines, no `FAIL`.
2. `./build.sh --deliver-to <dir>` — `manifest.json` says `"complete": true`.
3. `sha256sum -c` (or compare against the manifest) on the machine that will publish.
4. `unzip -l lib/<lib>.jar` — classes only. A `.so` or `.dll` inside the jar is a mistake: it will be stale next
   to the natives you install.
5. Record the `commit` from `manifest.json` with the release. That is the only way to tie a customer's crash
   back to the source that made it.

## When the delivery refuses to be written

`tools/deliver.py` exits non-zero and **leaves the output folder untouched** if any target in the matrix has no
artifact. That is deliberate: the folder is what the app installs, and a jar beside five of six natives is not a
smaller delivery — it is a broken one that fails only on the platform that is missing. Build the missing target,
or pass `--allow-missing` when a partial delivery is genuinely what you want.

## Versioning

The jar's `MANIFEST.MF` carries `Implementation-Title`; add `Implementation-Version` when the project has one.
Keep the jar version and the native build together: a jar calling a native method that an older `.so` does not
export fails at the call, not at load, and the stack trace points at Java.
