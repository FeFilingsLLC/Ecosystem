# syntax=docker/dockerfile:1.7
# ============================================================
# EcoScratch — one Dockerfile, five images.
#
#   target      service                        listens (inside the compose network)
#   llmproxy    ES.LLMProxy                    59898  gRPC
#   esengine    ES.EngineLinuxService          9797   gRPC
#   esroutine   ES.Routine.Manager.Linux       59797  gRPC  59798  HTTP trigger
#   escentral   ES.Web.Central                 8099   HTTP (never published)
#   esprojects  ES.Projects                    59796  HTTP (never published)
#
# WHY ONE FILE WITH TARGETS: the FeCore build below is the expensive half and it
# is identical for all five. Five separate Dockerfiles would either repeat it or
# drift. Each target still gets its OWN runtime stage, so the engine's extra
# packages and its optional SDK never reach the console or the proxy.
#
# ⚠️ FeCore is NOT cloned here. It arrives as a BuildKit named build context:
#      docker build --build-context fecore=~/repos/EcoScratch/FeCore ...
# so no token, and no private repository, is ever reachable from a layer. In CI
# the workflow checks FeCore out and passes the path.
#
# ⚠️ Strong-name keys are gitignored and exist only on the owner's machine, so
# throwaway ones are generated per build — the same choice android-apk.yml makes,
# for the same reason. .NET Core does not validate strong names at run time.
# ============================================================

ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG RUNTIME_IMAGE=debian:bookworm-slim

# ---------- build: FeCore + the five publish outputs ----------
FROM ${SDK_IMAGE} AS build

ARG CONFIGURATION=Release
ARG RID=linux-x64
# 1 = include the .NET SDK in the ENGINE image so `run_command` can build and
ARG WITH_ENGINE_SDK=0

ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1

WORKDIR /src

# python3: make_snk.py needs it, and the SDK image does not carry it.
RUN apt-get update \
 && apt-get install -y --no-install-recommends python3 \
 && rm -rf /var/lib/apt/lists/*

# The proven recipe, taken from the repo rather than re-invented.
COPY .github/scripts/make_snk.py .github/scripts/build-fecore.sh /build/

COPY . .

# FeCore arrives as a named context (see the header).
COPY --from=fecore . /fecore/

# BUILD_MAUI=0: this delivery consumes FeCore only. FeMaui is the MAUI library
# behind the Android APK and needs the android workload; building it here would
# add a gigabyte to prove nothing.
RUN rm -f /src/Data/Shared/SNK/AssemblyKey/*.snk /fecore/Data/Shared/SNK/AssemblyKey/*.snk \
 && mkdir -p /src/Data/Shared/SNK/AssemblyKey /fecore/Data/Shared/SNK/AssemblyKey \
 && python3 /build/make_snk.py /src/Data/Shared/SNK/AssemblyKey/ecosystem_assembly_key.snk 2048 \
 && python3 /build/make_snk.py /fecore/Data/Shared/SNK/AssemblyKey/fefilings_assembly_key.snk 2048 \

 && BUILD_MAUI=0 bash /build/build-fecore.sh /fecore /ci-nuget \
 && dotnet nuget add source /ci-nuget -n ci-local

# Self-contained: the runtime image then needs no .NET at all, and the published
# tree is the same artefact the Pi runs (modulo the RID).
RUN set -eux; \
    for project in ES.LLMProxy ES.EngineLinuxService ES.Routine.Manager.Linux \
                   ES.Web.Central ES.Projects ES.KB; do \
        case "$project" in \
            ES.LLMProxy)                out=llmproxy  ;; \
            ES.EngineLinuxService)      out=esengine  ;; \
            ES.Routine.Manager.Linux)   out=esroutine ;; \
            ES.Web.Central)             out=escentral ;; \
            ES.Projects)                out=esprojects ;; \
            ES.KB)                      out=eskb     ;; \
        esac; \
        dotnet publish "Dev/VS2022/$project/$project.csproj" \
            -c "$CONFIGURATION" -r "$RID" --self-contained true \
            -p:UseAppHost=true --nologo -v minimal \
            -o "/out/$out"; \
    done

# The .NET SDK as a copyable tree (engine image only, when asked for).
RUN if [ "$WITH_ENGINE_SDK" = "1" ]; then \
        curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh \
     && bash /tmp/dotnet-install.sh --channel 8.0 --install-dir /out/dotnet-sdk; \
    fi

# ---------- runtime base: everything the five share ----------
FROM ${RUNTIME_IMAGE} AS runtime

# The stack's services all read app data from /rt/appData and the port map from
# /data/reg/LinuxRegistry.cfg (hardcoded in Fe.Linux). Those paths are NOT a
# container choice — they are what the code looks for, so they are created here
# and mounted in compose.
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
    DOTNET_ENVIRONMENT=Production \
    HOME=/home/agent \
    TZ=America/Chicago

RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates tzdata \
 && rm -rf /var/lib/apt/lists/* \
 && groupadd --gid 10001 agent \
 && useradd --uid 10001 --gid 10001 --create-home --home-dir /home/agent --shell /bin/bash agent \
 && mkdir -p /rt/appData /rt/temp /rt/pubDocs /rt/desktop /rt/bin /data/reg /opt/esharness \
 && chown -R 10001:10001 /rt /data /opt/esharness /home/agent

# ---------- llmproxy ----------
FROM runtime AS llmproxy
WORKDIR /opt/esharness/llmproxy
COPY --from=build /out/llmproxy ./
USER 10001:10001
EXPOSE 59898
ENTRYPOINT ["./ES.LLMProxy"]

# ---------- esengine ----------
# The one image with a toolchain. python3+Pillow resize attachments, poppler and
# openpyxl serve the document-reader skill, git/ssh serve the Git handler and
# run_on_host, and `init: true` in compose reaps the children it spawns.
FROM runtime AS esengine

RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      bash python3 python3-pil python3-openpyxl poppler-utils \
      git openssh-client curl wget procps coreutils ca-certificates unzip less \
 && rm -rf /var/lib/apt/lists/*

# ---- repository-analysis tooling --------------------------------------------------------------
# This workspace exists to read other people's code: inventory a legacy repository, diff its API
# surface against its replacement, and build a mod from a public template. That needs rg and jq
# (reading), node (front ends), and a JDK 21 for Minecraft/Fabric.
#
# ⚠️ Debian bookworm ships JDK 17 only and Fabric 1.21 wants 21, so Temurin is fetched from Adoptium's
# API — one tarball, ~190 MB, pinned to the architecture of the image being built.
#
# WITH_REPO_TOOLS=0 keeps the lean image for a stack that only answers mail and reads the corpus.
ARG WITH_REPO_TOOLS=1
RUN if [ "$WITH_REPO_TOOLS" = "1" ]; then \
        apt-get update \
     && apt-get install -y --no-install-recommends ripgrep jq nodejs npm tree file \
     && rm -rf /var/lib/apt/lists/* \
     && case "$(dpkg --print-architecture)" in \
            arm64) JDK_ARCH=aarch64 ;; \
            *)     JDK_ARCH=x64 ;; \
        esac \
     && curl -fsSL "https://api.adoptium.net/v3/binary/latest/21/ga/linux/${JDK_ARCH}/jdk/hotspot/normal/eclipse" \
             -o /tmp/jdk21.tar.gz \
     && mkdir -p /opt/jdk \
     && tar xzf /tmp/jdk21.tar.gz -C /opt/jdk --strip-components=1 \
     && rm /tmp/jdk21.tar.gz \
     && /opt/jdk/bin/java -version; \
    fi
ENV JAVA_HOME=/opt/jdk

COPY --from=build /out/esengine /opt/esharness/esengine

# ⚠️ WITH_ENGINE_SDK=1 copies the SDK in place; the default is OFF because the
# default roster is not an engineering group — the engineers
# stay on the Pi. Turn it on when an agent on this host must compile code.
ARG WITH_ENGINE_SDK=0
RUN if [ "$WITH_ENGINE_SDK" = "1" ] && [ -d /out/dotnet-sdk ]; then \
        cp -a /out/dotnet-sdk /home/agent/.dotnet; \
        chown -R 10001:10001 /home/agent/.dotnet; \
    fi
ENV DOTNET_ROOT=/home/agent/.dotnet \
    PATH=/home/agent/.dotnet:/opt/jdk/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin

WORKDIR /opt/esharness/esengine
USER 10001:10001
EXPOSE 9797
ENTRYPOINT ["./ES.EngineLinuxService"]

# ---------- esroutine ----------
FROM runtime AS esroutine

RUN apt-get update \
 && apt-get install -y --no-install-recommends bash git openssh-client ca-certificates \
 && rm -rf /var/lib/apt/lists/*

WORKDIR /opt/esharness/esroutine
COPY --from=build /out/esroutine ./
USER 10001:10001
EXPOSE 59797 59798
ENTRYPOINT ["./ES.Routine.Manager.Linux"]

# ---------- escentral ----------
FROM runtime AS escentral
WORKDIR /opt/esharness/central
COPY --from=build /out/escentral ./
USER 10001:10001
EXPOSE 8099
ENTRYPOINT ["./ES.Web.Central"]

# ---------- esprojects ----------
FROM runtime AS esprojects
WORKDIR /opt/esharness/esprojects
COPY --from=build /out/esprojects ./
USER 10001:10001
EXPOSE 59796
ENTRYPOINT ["./ES.Projects"]

# ---------- eskb ----------
# The business knowledge base the agents read. It serves the same GET /search the
# stack's search service does, which is what KB_SEARCH_URL points at.
# python3+Pillow are for the image resizer it carries; embeddings are OFF here
# (KB_EMBED_URL unset) because there is no Ollama on the harness host, so search is
# keyword/FTS rather than semantic. That is a real reduction and it is stated in
# the README rather than left to be discovered.
FROM runtime AS eskb
RUN apt-get update \
 && apt-get install -y --no-install-recommends bash python3 python3-pil git \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /opt/esharness/eskb
COPY --from=build /out/eskb ./
# A fresh corpus has no index and ES.KB refuses to serve without one, so the
# entrypoint builds it once and then starts the service.
# Writing is ON in the image. The corpus is a local, bind-mounted directory and the write path
# is already guarded (CSRF header, path scope, optimistic concurrency), so the useful default
# for a fresh stack is that an agent can add a page. The compose can still set it to 0.
ENV KB_WRITE_ENABLED=1

COPY Dev/Docker/EcoScratch/scripts/start-kb.sh /opt/esharness/eskb/start-kb.sh
RUN chmod +x /opt/esharness/eskb/start-kb.sh
ENV ASPNETCORE_URLS=http://0.0.0.0:8711 \
    KB_ROOT=/kb
USER 10001:10001
EXPOSE 8711
ENTRYPOINT ["/opt/esharness/eskb/start-kb.sh"]

# ---------- seed: the first-run config, applied ONCE ----------
# A one-shot container, because the rule from install-harness.sh is load-bearing:
# operator-owned files are SEEDED, never overwritten. A redeploy that erased the
# agent org or the routine store would be a silent disaster on a box nobody was
# watching — so the copy happens only where a file does not already exist.
# The seed installs git so it can give a fresh corpus a committed baseline. Without it the
# first write still succeeds (the service tolerates a corpus that is not a repository) but the
# KB has no history to show or revert to.
FROM runtime AS seed
RUN apt-get update \
 && apt-get install -y --no-install-recommends git \
 && rm -rf /var/lib/apt/lists/*
# Paths are relative to the BUILD CONTEXT, which is the repo root.
COPY Dev/Docker/EcoScratch/seed/ /seed/
# The stack's skill library, merged into /rt/appData/skills by id. An agent only
# ever loads what its own skillIds name, so shipping the library is not the same
# as granting it — but it means a console edit and a repo skill cannot live in two
# places. (Source: the tree install-harness.sh already merges on the Pi.)
COPY Dev/Docker/EcoScratch/skills /seed/tree/skills
# The file mode in a Windows-backed checkout is not trustworthy, and the repo
# tracks these as 644, so the bit is set here rather than assumed.
RUN chmod +x /seed/seed.sh
USER 10001:10001
ENTRYPOINT ["/seed/seed.sh"]
