#!/usr/bin/env python3
"""ssh_exec.py — run a command on another host, with the credential resolved here.

The point is that the login material never travels through the caller: the key is a path in the
harness's sealed store (or, at worst, a value in a 0600 file), this script turns it into the right
ssh invocation, and only stdout/stderr/exit code come back.

  ssh_exec.py --host HOST [--user USER] [--port N] [--key NAME|PATH|MATERIAL]
              [--cert NAME|PATH|MATERIAL] [--program ssh|scp|rsync]
              [--ssh-opt K=V]... [--timeout S] [--dry-run] -- COMMAND [ARGS...]

  ssh_exec.py HOST -- COMMAND          # the host may be the first bare argument

Key resolution, first match wins:
  1. the value of the environment variable named by --key
  2. a path that exists
  3. material beginning with "-----BEGIN" (written to a 0600 temp file, deleted after the run)
  4. with no --key: an auto-detected environment variable whose value is an existing key file, or
     key material. MORE THAN ONE matches is an error, not a guess.

The environment searched is this process's, plus the file at $ES_SKILL_SECRETS — which is how the
engine hands a skill its own credentials (the box-wide ones arrive as real environment variables).

Nothing here prints key material. --dry-run prints the command line with the key BY PATH.
"""

import argparse
import os
import shutil
import subprocess
import sys
import tempfile

# Names that suggest a login credential when the caller does not say which one to use.
KEY_NAME_HINTS = ("_KEY", "_PEM", "_IDENTITY", "KEY_FILE", "IDENTITY_FILE", "_CRT", "_CERT")

# Never treated as a candidate: these are values, not files, and naming them "key" is a trap.
NEVER_CANDIDATES = ("ES_SKILL_SECRETS", "ES_SKILL_ID", "SSH_AUTH_SOCK")

DEFAULT_OPTS = {
    "BatchMode": "yes",
    "StrictHostKeyChecking": "accept-new",
    "ConnectTimeout": "10",
}


def environment():
    """This process's environment, plus the skill's own secrets file if the engine set one."""
    values = dict(os.environ)

    path = values.get("ES_SKILL_SECRETS")

    if path and os.path.isfile(path):
        try:
            with open(path, "r", encoding="utf-8", errors="replace") as handle:
                for line in handle:
                    text = line.strip()

                    if not text or text.startswith("#") or text.startswith(";"):
                        continue

                    if text.startswith("export "):
                        text = text[len("export "):].lstrip()

                    key, equals, value = text.partition("=")

                    if not equals or not key.strip():
                        continue

                    value = value.strip()

                    if len(value) >= 2 and value[0] == value[-1] and value[0] in "\"'":
                        value = value[1:-1]

                    # The file wins for its own keys: it is the skill's configuration, and the
                    # process environment may carry a box-wide value of the same name.
                    values[key.strip()] = value
        except OSError:
            pass

    return values


def looks_like_material(value):
    return isinstance(value, str) and "-----BEGIN" in value and "PRIVATE KEY" in value or \
           (isinstance(value, str) and value.strip().startswith("-----BEGIN"))


def looks_like_key_file(path):
    if not os.path.isfile(path):
        return False

    try:
        if os.path.getsize(path) > 65536:
            return False

        with open(path, "r", encoding="utf-8", errors="replace") as handle:
            head = handle.read(4096)
    except OSError:
        return False

    return "PRIVATE KEY" in head or "BEGIN OPENSSH" in head or "BEGIN RSA" in head or \
           "BEGIN EC" in head or "BEGIN CERTIFICATE" in head


def resolve(given, values, what):
    """Turn --key/--cert into ('value'|'material', resolved) or raise SystemExit with a reason."""
    if given:
        if given in values and values[given]:
            return from_value(values[given], what, source=given)

        if os.path.isfile(given):
            return ("value", given, given)

        if looks_like_material(given):
            return ("material", given, "literal material")

        # An env name that exists but is empty is almost always a typo.
        if given in values:
            raise SystemExit(f"{what} [{given}] is set but empty")

        raise SystemExit(
            f"{what} [{given}] is not an environment variable, a file, or key material.\n"
            f"  Known candidates: {', '.join(candidates(values)) or 'none'}")

    return auto_detect(values, what)


def from_value(value, what, source):
    if looks_like_material(value):
        return ("material", value, source)

    if os.path.isfile(value):
        return ("value", value, source)

    raise SystemExit(
        f"{what} [{source}] holds neither a path nor key material.\n"
        f"  If the credential is a value, it belongs in the credentials page as a file, not a string.")


def candidates(values):
    found = []

    for name, value in values.items():
        if name in NEVER_CANDIDATES or not value:
            continue

        if os.path.isfile(value) and looks_like_key_file(value):
            found.append((name, value))

    # A name hint outranks "it happens to be a file", so an unrelated pem in the environment does
    # not make a deliberate credential ambiguous.
    hinted = [(n, v) for n, v in found if any(h in n.upper() for h in KEY_NAME_HINTS)]

    return [n for n, _ in (hinted or found)]


def auto_detect(values, what):
    pairs = []

    for name, value in values.items():
        if name in NEVER_CANDIDATES or not value:
            continue

        if os.path.isfile(value) and looks_like_key_file(value):
            pairs.append((name, value))

    hinted = [(n, v) for n, v in pairs if any(h in n.upper() for h in KEY_NAME_HINTS)]
    chosen = hinted or pairs

    if len(chosen) == 1:
        return ("value", chosen[0][1], chosen[0][0])

    if not chosen:
        raise SystemExit(
            f"No {what} found.\n"
            f"  Name one with --{what} NAME, or store it on the credentials page "
            f"(box-wide for every skill, or this skill's own file).")

    names = ", ".join(n for n, _ in chosen)

    raise SystemExit(
        f"More than one possible {what}: {names}.\n"
        f"  Say which: --{what} NAME. Guessing here logs in as the wrong account.")


def materialise(material, suffix):
    """A temp file ssh will accept: 0600, in a directory nobody else can read."""
    handle, path = tempfile.mkstemp(prefix="sshcred-", suffix=suffix)
    os.fchmod(handle, 0o600)

    with os.fdopen(handle, "w", encoding="utf-8") as out:
        out.write(material if material.endswith("\n") else material + "\n")

    return path


def build(args, values, cleanup):
    program = args.program or "ssh"
    command = []

    if shutil.which(program) is None:
        raise SystemExit(f"[{program}] is not installed on this machine")

    command.append(program)

    key_used = None

    if args.key or args.program in (None, "ssh", "scp", "rsync"):
        kind, resolved, source = resolve(args.key, values, "key")

        if kind == "material":
            resolved = materialise(resolved, ".key")
            cleanup.append(resolved)

        key_used = source
        command += ["-i", resolved]

    if args.cert:
        kind, resolved, source = resolve(args.cert, values, "cert")

        if kind == "material":
            resolved = materialise(resolved, "-cert.pub")
            cleanup.append(resolved)

        command += ["-o", f"CertificateFile={resolved}"]

    options = dict(DEFAULT_OPTS)

    if key_used:
        options["IdentitiesOnly"] = "yes"

    for entry in args.ssh_opt or []:
        name, equals, value = entry.partition("=")

        if not equals or not name.strip():
            raise SystemExit(f"--ssh-opt needs K=V, got [{entry}]")

        options[name.strip()] = value

    for name, value in options.items():
        command += ["-o", f"{name}={value}"]

    if args.port:
        command += ["-p" if program == "ssh" else "-P", str(args.port)]

    if program == "ssh":
        if not args.host:
            raise SystemExit("--host is required")
        command.append(f"{args.user}@{args.host}" if args.user else args.host)

    command += args.command

    return command, key_used


def main():
    parser = argparse.ArgumentParser(
        prog="ssh_exec.py",
        description="Run a command on a remote host using a credential from the harness store.")

    parser.add_argument("--host", help="the machine to connect to")
    parser.add_argument("--user", default=os.environ.get("SSH_USER", "ubuntu"),
                        help="remote user (default: $SSH_USER, else ubuntu)")
    parser.add_argument("--port", type=int, help="ssh port")
    parser.add_argument("--key", help="env var name, path, or key material")
    parser.add_argument("--cert", help="ssh certificate: env var name, path, or material")
    parser.add_argument("--program", help="ssh (default), scp, rsync, ...")
    parser.add_argument("--ssh-opt", action="append", metavar="K=V",
                        help="any ssh -o option; repeatable")
    parser.add_argument("--timeout", type=int, default=120, help="seconds before the run is killed")
    parser.add_argument("--dry-run", action="store_true", help="print the command line and stop")
    parser.add_argument("command", nargs=argparse.REMAINDER, help="the remote command, after --")

    args = parser.parse_args()

    command = args.command

    # argparse keeps the "--" separator; drop it.
    if command and command[0] == "--":
        command = command[1:]

    # A bare first argument is the host: `ssh_exec.py 10.0.0.5 -- uptime`.
    if not args.host and command and not command[0].startswith("-") and "://" not in command[0] \
            and args.program in (None, "ssh"):
        args.host, command = command[0], command[1:]

    if command and command[0] == "--":
        command = command[1:]

    args.command = command

    if not args.command:
        parser.error("give a command to run, after --")

    values = environment()
    cleanup = []

    try:
        line, key_used = build(args, values, cleanup)

        if args.dry_run:
            print(" ".join(_quote(part) for part in line))
            print(f"  key: {key_used or 'none (ssh agent)'}")
            return 0

        try:
            completed = subprocess.run(line, capture_output=True, text=True, timeout=args.timeout)
        except subprocess.TimeoutExpired:
            print(f"timed out after {args.timeout}s: {args.command[0]}")
            return 124
        except OSError as exc:
            print(f"could not run {line[0]}: {exc}")
            return 127

        if completed.stdout:
            print(completed.stdout.rstrip("\n"))

        if completed.stderr:
            print(completed.stderr.rstrip("\n"))

        print(f"exit={completed.returncode}")

        return 0
    finally:
        for path in cleanup:
            try:
                os.unlink(path)
            except OSError:
                pass


def _quote(part):
    text = str(part)
    return f'"{text}"' if (" " in text or not text) else text


if __name__ == "__main__":
    sys.exit(main())
