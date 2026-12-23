# Automated improvement workflow — controller scaffold

Host-side controller for turning a GitHub issue on this repository into an
agent-assisted, reviewed pull request and release. **Phase 0 scaffold only:**
configuration, path policy, state storage, GitHub App/reviewer credential
loading, a live credential preflight and the issue-triage routine spec exist.
The poller, routine triggering, PR/review/merge steps and release/deploy
reconciler are not implemented yet. See `docs/automation.md` for the design and
what is deliberately still unbuilt.

Run the tests from the repository root:

```bash
PYTHONPATH=automation/ecosystem-workflow python3 -m unittest discover \
  -s automation/ecosystem-workflow/tests -v
```

Run the credential preflight on the host that holds the secrets:

```bash
PYTHONPATH=automation/ecosystem-workflow python3 -m ecosystem_workflow preflight \
  --secrets-dir /opt/ecosystem-workflow/secrets
```
