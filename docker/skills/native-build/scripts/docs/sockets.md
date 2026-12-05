# Reaching the Docker daemon (the only thing the build needs from the machine)

`build.sh` and `build.ps1` install nothing. They are Docker clients: every compiler lives in a pinned image
named by `build/matrix.json`, so the host needs exactly one thing — a reachable Docker daemon. This page is how
to make that true in each environment we build in, and what to do when policy says no.

Check first:

```sh
docker info --format '{{.ServerVersion}} {{.OperatingSystem}}'
```

If that prints a version, nothing below is needed.

---

## 1. Docker Desktop on the work laptop (Windows)

Docker Desktop already runs the daemon; PowerShell reaches it through its named pipe and needs no extra setup.
If `docker info` in **PowerShell** fails, Docker Desktop is not running — start it, and the build works.

**Inside WSL2**, Docker Desktop's integration puts a socket at `/var/run/docker.sock` for enabled distros:

> Settings → Resources → **WSL Integration** → enable your distro → Apply & restart

Then `docker info` works from the WSL shell too, and `./build.sh` runs there unchanged.

⚠️ That socket is a **proxy to the Windows daemon**, not a second engine: images built from WSL and from
PowerShell are the same images.

---

## 2. Inside a container (an agent container, a devcontainer)

A container has no daemon by default. There are three ways to give it one, in order of preference.

### 2a. Mount the socket (Linux container, local daemon)

```sh
docker run --rm -it \
  -v /var/run/docker.sock:/var/run/docker.sock \
  -v "$PWD:/work" -w /work \
  <agent-image>
```

If the daemon refuses with `permission denied`, the container's user is not in the host's `docker` group — the
group id differs between host and image. Pass it explicitly:

```sh
--group-add "$(getent group docker | cut -d: -f3)"
```

`devcontainer.json` equivalent:

```jsonc
{
  "mounts": ["source=/var/run/docker.sock,target=/var/run/docker.sock,type=bind"],
  "runArgs": ["--group-add", "docker"]
}
```

**Windows containers** use a named pipe instead of a socket:

```powershell
docker run --rm -it -v "//./pipe/docker_engine://./pipe/docker_engine" <agent-image>
```

### 2b. TCP endpoint (when the socket cannot be mounted)

Docker Desktop can publish the daemon on a TCP port:

> Settings → General → **Expose daemon on tcp://localhost:2375 without TLS**

Then in the container:

```sh
export DOCKER_HOST=tcp://host.docker.internal:2375
```

⚠️ **That endpoint has no authentication and no TLS.** Anything that can reach the port is root on the host.
Use it only on a laptop where you are the only thing running, never on a shared build host, and never through a
port forward that leaves the machine.

### 2c. Rootless or daemonless

- **Rootless Podman**: `podman system service --time=0 &` then `export DOCKER_HOST=unix://$XDG_RUNTIME_DIR/podman/podman.sock`. Most `docker run` invocations work unchanged.
- **Buildah** (no daemon at all): replace `docker run` with `buildah run`, but note the scripts assume Docker's
  volume syntax.
- **CI**: a DinD sidecar (`docker:dind`) with `DOCKER_HOST=tcp://docker:2376` and `DOCKER_TLS_VERIFY=1`.

---

## 3. When policy forbids all three

Some environments do not allow a container to reach a daemon. Then the build has to move, not the policy:

1. **Run the build on the host** (or a build box) and copy `dist/` and the delivery folder back. The scripts are
   unchanged there — this is the same command.
2. **Bake the toolchains into the agent image.** The images in `build/images/` are the shopping list:
   `build-essential`, `gcc-aarch64-linux-gnu`, `mingw-w64`, `cmake`, a JDK 17, and the Android NDK. An agent
   image that contains all three toolchains is roughly 6–9 GB and needs no daemon at all; the cost is that every
   agent pays that pull and the versions only move when *you* rebuild the image.
3. **Push and let CI build.** Slowest loop, but it is the one that always exists.

⚠️ **A mounted socket is root-equivalent on the host.** If the agent is not trusted with the host (it runs
unreviewed code from a model), options 1–3 are the honest choice — the socket is convenient, not safe.

---

## 4. Behind a corporate proxy

Docker pulls and `apt-get` inside the build need the proxy:

```sh
export HTTP_PROXY=http://proxy:8080 HTTPS_PROXY=http://proxy:8080 NO_PROXY=localhost,127.0.0.1
```

Docker Desktop: Settings → Resources → **Proxies**. For a build, pass it through:

```sh
docker build --build-arg HTTP_PROXY --build-arg HTTPS_PROXY -f build/images/linux.Dockerfile -t native-build/linux:1 .
```

For an air-gapped laptop, move the images once:

```sh
# on a machine that can pull
docker save native-build/linux:1 native-build/windows:1 native-build/android:1 -o native-builders.tar
# on the locked machine
docker load -i native-builders.tar
```

---

## 5. Proving it, before handing the build to an agent

```sh
docker info --format '{{.ServerVersion}}'         # daemon reachable
docker run --rm native-build/linux:1 g++ --version  # image present and usable
./build.sh --list                                  # the contract, read from the matrix
./build.sh linux-x64                               # one target, verified, prints the proof block
```
