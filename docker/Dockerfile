# syntax=docker/dockerfile:1.7
# ============================================================
# Ecosystem — one Dockerfile, eight images.
#
#   target      service                        listens (inside the compose network)
#   llmproxy    ES.LLMProxy                    59898  gRPC
#   esengine    ES.EngineLinuxService          9797   gRPC
#   esroutine   ES.Routine.Manager.Linux       59797  gRPC  59798  HTTP trigger
#   escentral   ES.Web.Central                 8099   HTTP (never published)
#   esprojects  ES.Projects                    59796  HTTP (never published)
#   eskb        ES.KB                          8711   HTTP (behind the gate)
#   vault       ES.Vault                       8720   HTTP (behind the gate)
#   tools       (volume payload)                —      the optional engine toolchain
#
# WHY ONE FILE WITH TARGETS: the restore+publish step below is identical for every
# service, and six separate Dockerfiles would either repeat it or drift. Each
# target still gets its OWN runtime stage, so the engine's toolchain never
# reaches the console, the KB or the vault.
#
# ⚠️ FeCore is NOT built here. It is a published package on nuget.org and the
# projects reference it by version, so the image restores the same FeCore the CI
# job tested. An earlier version of this file compiled FeCore from a sibling
# checkout passed as a named build context; that would silently ship a different
# library from the one under test, and it needed a signing key that a public
# repository cannot carry.
#
# ⚠️ Assemblies are unsigned (see src/GlobalAssemblyInfo.cs). .NET Core does not
# validate strong names at run time, so nothing here depends on a key.
# ============================================================

ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG RUNTIME_IMAGE=debian:bookworm-slim

# ---------- build: the publish outputs ----------
FROM ${SDK_IMAGE} AS build

ARG CONFIGURATION=Release
ARG RID=linux-x64
# 1 = include the .NET SDK in the ENGINE image so `run_command` can build code.
ARG WITH_ENGINE_SDK=0

ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1

WORKDIR /src

COPY . .

# Self-contained: the runtime image then needs no .NET at all, and the published
# tree is the same artefact the estate runs (modulo the RID).
#
# `dotnet publish` restores from nuget.org, which is where FeCore comes from. No
# token, no sibling checkout, no key.
RUN set -eux; \
    for project in ES.LLMProxy ES.EngineLinuxService ES.Routine.Manager.Linux \
                   ES.Web.Central ES.Projects ES.KB ES.Vault; do \
        case "$project" in \
            ES.LLMProxy)                out=llmproxy  ;; \
            ES.EngineLinuxService)      out=esengine  ;; \
            ES.Routine.Manager.Linux)   out=esroutine ;; \
            ES.Web.Central)             out=escentral ;; \
            ES.Projects)                out=esprojects ;; \
            ES.KB)                      out=eskb     ;; \
            ES.Vault)                   out=vault    ;; \
        esac; \
        dotnet publish "src/$project/$project.csproj" \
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
# ⚠️ The image is LEAN BY DEFAULT and the toolchain is optional. python3+Pillow resize attachments and
# openpyxl reads spreadsheets — those are small and always useful. ripgrep, jq, node and a JDK 21 are
# 250 MB of the 379 MB this image used to be, they are only needed on a host whose agent compiles code,
# and every customer downloads this image whether or not they do.
#
# The toolchain lives in a named volume at /opt/tools, populated on demand by `--with-repo-tools` in
# bootstrap-host.sh (the `engine-tools` image). So it survives `docker compose up --force-recreate`,
# which installing into a running container would not.
FROM runtime AS esengine

RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      bash python3 python3-pil python3-openpyxl poppler-utils \
      git openssh-client curl wget procps coreutils ca-certificates unzip less \
 && rm -rf /var/lib/apt/lists/*

COPY --from=build /out/esengine /opt/esharness/esengine

ARG WITH_ENGINE_SDK=0
RUN if [ "$WITH_ENGINE_SDK" = "1" ] && [ -d /out/dotnet-sdk ]; then \
        cp -a /out/dotnet-sdk /home/agent/.dotnet; \
        chown -R 10001:10001 /home/agent/.dotnet; \
    fi

ENV JAVA_HOME=/opt/tools/jdk \
    DOTNET_ROOT=/home/agent/.dotnet \
    PATH=/opt/tools/bin:/opt/tools/jdk/bin:/opt/tools/node/bin:/home/agent/.dotnet:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin

WORKDIR /opt/esharness/esengine
USER 10001:10001
EXPOSE 9797
ENTRYPOINT ["./ES.EngineLinuxService"]

# ---------- tools: the optional toolchain, as a volume payload ----------
# ⚠️ SELF-CONTAINED binaries, not apt packages and not symlinks. The volume is read by the ENGINE
# container, which does not have these packages installed — a symlink into /usr/bin would dangle there,
# and `apt-get install` cannot be pointed at a volume. Static builds and tarballs travel; nothing here
# depends on the image it was built in.
FROM debian:bookworm-slim AS tools

ARG RIPGREP_VERSION=14.1.1
ARG JQ_VERSION=1.7.1
ARG NODE_VERSION=20.18.1

RUN apt-get update \
 && apt-get install -y --no-install-recommends curl ca-certificates xz-utils \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir -p /dist/bin /dist/node /dist/jdk

# ripgrep: musl static build, so it runs anywhere.
RUN set -eux; \
    curl -fsSL "https://github.com/BurntSushi/ripgrep/releases/download/${RIPGREP_VERSION}/ripgrep-${RIPGREP_VERSION}-x86_64-unknown-linux-musl.tar.gz" \
      | tar xz -C /tmp; \
    install -m 755 "/tmp/ripgrep-${RIPGREP_VERSION}-x86_64-unknown-linux-musl/rg" /dist/bin/rg

# jq: single static binary.
RUN install -m 755 "$(curl -fsSL -o /tmp/jq "https://github.com/jqlang/jq/releases/download/jq-${JQ_VERSION}/jq-linux-amd64" && echo /tmp/jq)" /dist/bin/jq

# node + npm: the official tarball is a self-contained prefix.
RUN set -eux; \
    curl -fsSL "https://nodejs.org/dist/v${NODE_VERSION}/node-v${NODE_VERSION}-linux-x64.tar.xz" -o /tmp/node.tar.xz; \
    tar xJf /tmp/node.tar.xz -C /dist/node --strip-components=1; \
    ln -sf ../node/bin/node /dist/bin/node; \
    ln -sf ../node/bin/npm /dist/bin/npm; \
    ln -sf ../node/bin/npx /dist/bin/npx

# JDK 21 (Temurin), as the engine's JAVA_HOME points at /opt/tools/jdk.
RUN set -eux; \
    # Pin the Temurin 21 release asset: the Adoptium API redirect started answering 403 from CI.
    curl -fsSL "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.5%2B11/OpenJDK21U-jdk_x64_linux_hotspot_21.0.5_11.tar.gz" -o /tmp/jdk.tar.gz; \
    tar xzf /tmp/jdk.tar.gz -C /dist/jdk --strip-components=1; \
    rm /tmp/jdk.tar.gz /tmp/node.tar.xz; \
    /dist/jdk/bin/java -version; \
    /dist/bin/rg --version | head -1; \
    /dist/bin/jq --version; \
    /dist/bin/node --version

COPY --chmod=755 docker/scripts/populate-tools.sh /populate.sh

ENTRYPOINT ["/populate.sh"]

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

COPY docker/scripts/start-kb.sh /opt/esharness/eskb/start-kb.sh
RUN chmod +x /opt/esharness/eskb/start-kb.sh
ENV ASPNETCORE_URLS=http://0.0.0.0:8711 \
    KB_ROOT=/kb
USER 10001:10001
EXPOSE 8711
ENTRYPOINT ["/opt/esharness/eskb/start-kb.sh"]

# ---------- vault ----------
# The document records service. It talks to an S3-compatible store over the
# compose network and keeps its catalog and folder set IN the bucket, so the only
# volume it needs is none: state travels with the documents.
FROM runtime AS vault
RUN apt-get update \
 && apt-get install -y --no-install-recommends bash ca-certificates curl \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /opt/esharness/vault
COPY --from=build /out/vault ./
# VAULT_STORE_URL points at the object store; the credentials come from
# /home/agent/.secrets/objectstore.env, mounted by compose, never baked in.
ENV ASPNETCORE_URLS=http://0.0.0.0:8720 \
    VAULT_BUCKET=documents
USER 10001:10001
EXPOSE 8720
ENTRYPOINT ["./ES.Vault"]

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
COPY docker/seed/ /seed/
# The stack's skill library, merged into /rt/appData/skills by id. An agent only
# ever loads what its own skillIds name, so shipping the library is not the same
# as granting it — but it means a console edit and a repo skill cannot live in two
# places. (Source: the tree install-harness.sh already merges on the Pi.)
COPY docker/skills /seed/tree/skills
# The file mode in a Windows-backed checkout is not trustworthy, and the repo
# tracks these as 644, so the bit is set here rather than assumed.
RUN chmod +x /seed/seed.sh
USER 10001:10001
ENTRYPOINT ["/seed/seed.sh"]
