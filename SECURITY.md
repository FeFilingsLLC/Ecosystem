# Security policy

## Reporting a vulnerability

Please use **Security → Report a vulnerability** on this repository. That advisory is private to the
maintainers until a fix is published; a public issue, a pull request or a chat message is visible to
everyone the moment you send it.

Useful in a report:

- what you were running (version or commit, which service, container or native),
- what an attacker gains — code execution, credential disclosure, cross-tenant access, denial of service,
- the smallest reproduction, with credentials and hostnames redacted.

You will get an acknowledgement, an assessment, and a fix or a reasoned refusal. Please give a reasonable
window to ship a fix before publishing details.

## What is in scope

The whole stack, and specifically:

- **The engine's tool surface.** `run_command`, `file_edit` and the host/estate tools execute as the
  service user. Anything that escapes the intended boundary — a path traversal in a file tool, a command
  that runs with more privilege than the agent was granted, a tool grant that can be acquired without
  authorisation — is in scope and serious.
- **The gRPC services.** The engine, routine manager and LLM proxy have **no authentication of their
  own**; they are designed to be reachable only by their compose siblings or behind a mutual-TLS
  listener. If you find a deployment path where that assumption is violated by the product itself (a
  published port, a default binding, a bootstrap that exposes one), that is in scope.
- **Credential handling.** The LLM proxy holds provider keys; skills hold their own secrets; the console
  gate holds the operator's login. Disclosure, leakage into logs, or a page that reveals a secret it was
  only meant to set, are in scope.
- **The certificate and enrolment paths**, including anything that lets a client present an identity it
  was not issued.

## What is not a vulnerability

- **The gRPC ports being unauthenticated on loopback inside a stack.** That is the documented design; the
  boundary is the compose network and the gate.
- **The console having no login of its own.** The TLS gate is the authentication, and it is documented.
- **A stack that runs the engine with broad filesystem access.** The engine is an agent runner: it is
  expected to be able to run what the operator can run, inside the container or user it was given. What
  matters is that it cannot exceed that.
- **Anything requiring the operator to have already granted the agent the tool in question.** An agent
  doing what its grants allow is not an escalation.

## Supported versions

Pre-release: only the current `main` is supported. There are no maintained older branches yet, and the
first tagged release will say which versions get fixes.
