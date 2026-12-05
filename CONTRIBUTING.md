# Contributing to Ecosystem

Thanks for looking. This project is at the pre-release stage, so the most useful contributions right now
are bug reports, design review and documentation — the source lands incrementally (see the README).

## The rules that matter

**`main` is protected. Everything arrives as a pull request.** Direct pushes are rejected, force pushes
and branch deletion are blocked, and a pull request needs a review before it merges. Work on a branch in
your own fork:

```bash
git clone https://github.com/<you>/Ecosystem.git
cd Ecosystem
git switch -c fix/whatever-you-found
# ... commit ...
git push -u origin fix/whatever-you-found
# then open the pull request against main
```

Keep a pull request to one concern. A change that fixes a bug and renames three files is two changes.

## Licensing of contributions

The project is **Apache-2.0** (see [`LICENSE`](LICENSE)). By opening a pull request you agree that your
contribution is licensed under the same terms — inbound equals outbound — including the patent grant in
section 3. There is no separate contributor agreement to sign.

## Never commit a secret

No API keys, tokens, passwords, private keys or certificates — not in source, not in a config file, not in
a test fixture, not in a screenshot. This repository is public and its history is forever. Configuration
that needs a credential reads it from the environment or from a file the operator owns; if you find a
committed secret, report it through [`SECURITY.md`](SECURITY.md) rather than in an issue.

## Never commit deployment material

This is the product, not one deployment of it. Hostnames, internal addresses, customer names, seeded
rosters that name a real organisation and defaults that dial a particular network do not belong here. A
default is a decision that ships to every user, so make it a placeholder and make it configurable.

## Code

- **.NET 8**, C#. Match the surrounding style rather than reformatting; a diff that touches unrelated
  lines makes review harder than the change itself.
- **A fix comes with the test that would have caught it.** The suite is the contract; a bug fixed without
  a test tends to come back.
- **Do not weaken a gate to make a test pass.** The permission checks, the config validation and the
  "refuse rather than guess" paths exist because something went wrong once.
- **Say what you changed and why** in the commit message body. The subject says what; the body says what
  was wrong before it, which is the part that is invisible in a diff six months later.

## Reporting a bug

Include the version (or commit), the service, what you expected, what happened, and the smallest
reproduction you can manage — the request or routine that triggered it, and the log lines around it.
Redact credentials and hostnames from anything you paste.

## Reporting a vulnerability

Do **not** open an issue. Use the repository's **Security → Report a vulnerability** advisory, which is
private to the maintainers until a fix is published.
