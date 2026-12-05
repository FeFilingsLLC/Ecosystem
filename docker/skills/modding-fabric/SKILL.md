---
name: modding-fabric
description: Use when dissecting a Minecraft Fabric mod or building one from what it teaches. JDK 21 and git are in the image; Gradle comes from the project.
tags: minecraft, fabric, java, gradle, test-bed
---

# Minecraft, Fabric, from the sources

This is the test bed for "read real code, then write real code": take a public mod, learn what its
API looks like, and produce a mod that compiles.

`java` (Temurin 21), `git`, `rg`, `jq`, `curl`, `unzip` are in this image. **Gradle is not** — every
Fabric project carries a `gradlew` wrapper, and the first `./gradlew` downloads it.

## Dissect one

```
cd /home/agent/repos
git clone --depth 1 https://github.com/<owner>/<mod>
rg --files <mod> | head -50
cat <mod>/src/main/resources/fabric.mod.json      # entry points, mixins, depends
rg -n "ModInitializer|ClientModInitializer|@Inject|@Redirect" <mod>/src/main/java | head -40
```

Three files tell you what a Fabric mod is: `fabric.mod.json` (what it registers and what it needs),
the entrypoint class (`onInitialize`), and any `mixins/*.json` (which game classes it rewrites).
That is the API surface: registries, events, and mixins.

Write what you learned to a KB page **before** writing code — one page per mod, under `products/`.

## Build one

```
cd /home/agent/repos
git clone --depth 1 https://github.com/FabricMC/fabric-example-mod <name>
cd <name>
./gradlew build --no-daemon
ls build/libs/*.jar
```

A jar in `build/libs/` that is not `-sources` is the deliverable. `worked = it built`.

## Rules

- The first build downloads Gradle and Minecraft's artifacts and takes minutes. Run it with a long
  timeout and wait — a timeout is not a failure, and retrying from scratch costs more.
- Change `fabric.mod.json` (`id`, `name`, `entrypoints`) before anything else, or the game will not
  load the mod and the build will still pass — a green build proves it compiles, not that it loads.
- Do not fetch anything private. This test bed exists precisely because these repos are public.
