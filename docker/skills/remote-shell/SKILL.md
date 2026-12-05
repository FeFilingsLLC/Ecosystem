---
name: remote-shell
description: Run a command on another host over ssh using a key or certificate from the credentials store. Use when work must happen ON a remote machine (an EC2 instance, another box in the estate) and the login material lives in the harness rather than in your hands. Takes any key type and passes ssh options straight through.
tags: ssh, remote, credentials, ec2, estate, ops
---

# Remote execution over ssh

Run something on another machine and read its output, without the key ever passing through
your context. The key file, its path and any password material stay inside the engine; you name
the host and the command.

```
ssh_exec.py --host 203.0.113.7 --user ubuntu -- systemctl status myapp
```

One line in, one command out. Every choice below exists because the alternative put a secret in a
transcript, a command line, or the model's memory.

## Where the key comes from

The script resolves it, in this order:

1. `--key NAME` — an **environment variable name** whose value is a path or the key itself.
   These arrive from `<secrets>/common.env` (box-wide) and the skill's own env file; both are
   already in this process's environment, so nothing has to be looked up twice.
2. `--key PATH` — an existing file. `0600` is the mode ssh insists on, and the harness stores them
   that way.
3. `--key` with the material itself (`-----BEGIN …`) — written to a `0600` temp file for the run and
   deleted afterwards. Use this only when there is no file in the store.
4. **Nothing given** — auto-detect: any environment variable whose value is an existing file that
   looks like a key (`*_KEY`, `*_PEM`, `*_IDENTITY`, `*_KEY_FILE`, or a value beginning with
   `-----BEGIN`). One candidate is used; **two or more is an error** listing the names, because
   guessing which credential to log in with is how the wrong account gets used.

Environment variables are read from the process **and** from the file named by `ES_SKILL_SECRETS`,
so a key stored as a value in the env file works exactly like one exported in the environment.

## Short-lived certificates

If the credentials page issued an ssh certificate for a key, point at it and ssh will present it:

```
ssh_exec.py --host 203.0.113.7 --user ubuntu --cert EC2_PROD_CERT -- uptime
```

`--cert` takes the same three forms as `--key` (env name, path, or material) and becomes
`-o CertificateFile=…`. A certificate expires; when it does, issue another rather than reusing a
long-lived authorised key.

## Anything ssh supports

`--ssh-opt K=V` is repeated into `-o K=V`, so whatever the ssh on the box understands, this does:

```
ssh_exec.py --host 10.0.0.5 --ssh-opt ProxyJump=bastion --ssh-opt ServerAliveInterval=30 -- df -h
```

`--program` swaps the binary: `scp`, `rsync`, `ssh-add` — the same key resolution applies, and the
remaining arguments go to it verbatim (`--program scp -- file.txt host:/tmp/`).

Defaults applied unless you override them with `--ssh-opt`:

| Option | Why |
|---|---|
| `-o BatchMode=yes` | no prompt can hang a run that has no one to answer it |
| `-o StrictHostKeyChecking=accept-new` | a first connection works; a **changed** key still fails |
| `-o ConnectTimeout=10` | a dead host fails in seconds, not at the run's timeout |
| `-o IdentitiesOnly=yes` | when a key is given, that key is the one tried — not whatever the agent holds |

## What it prints

stdout, then stderr, then `exit=N`. Nothing else — no key material, no path unless you ask with
`--dry-run`, which prints the command line it *would* run (the key shown by path only).

## Refusals worth expecting

- **Two candidate keys** — name one with `--key`.
- **The key is not 0600** — ssh refuses it; fix the mode rather than passing `-o` around it.
- **`Permission denied (publickey)`** — the remote user's `authorized_keys` (or its
  `TrustedUserCAKeys` for a certificate) does not accept this key. That is a fact about the remote
  host, not about the credential store.
- **`Host key verification failed`** — the host's key changed. Do not "fix" it with
  `StrictHostKeyChecking=no`; find out why before you connect.

## Rules

- **Never echo the key.** Do not `cat` it, do not pass it as an argument to another command, and do
  not put it in a card, a note or a commit. The engine scrubs known values from terminal output;
  that is a seatbelt, not permission.
- **One command per call.** Long pipelines are fine as one remote command; five separate logins to
  the same box are not.
- **This is not the way to run things on the engine's own host.** Local work is a terminal command;
  this exists for the machine the engine cannot reach.
