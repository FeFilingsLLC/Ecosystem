# Automated improvement workflow — EC2 controller support code

This tree contains the Python helpers used by the EC2-specific release
reconciler (`ecosystem-release-deploy.timer`) and the retained legacy
host-controller modules for reference. The live workflow itself runs inside the
EC2 Routine Manager (`esroutine` / `routines.dat`); its routine definitions are
deliberately **not** tracked in this repository. Routine specs and exports must
stay on the EC2 deployment.

See `docs/automation.md` for the workflow contract and the routine-owned stages.

Run the tests from the repository root:

```bash
PYTHONPATH=automation/ecosystem-workflow python3 -m unittest discover \
  -s automation/ecosystem-workflow/tests -v
```

Run the credential preflight on the EC2 host that holds the secrets:

```bash
PYTHONPATH=automation/ecosystem-workflow python3 -m ecosystem_workflow preflight \
  --secrets-dir /opt/ecosystem-workflow/secrets
```
