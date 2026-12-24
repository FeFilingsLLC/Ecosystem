# Automated improvement workflow — EC2 deploy reconciler

This directory now contains only the EC2-specific release reconciler used by
`ecosystem-release-deploy.timer`:

- `ecosystem_workflow/config.py`
- `ecosystem_workflow/deploy.py`
- `ecosystem_workflow/__main__.py`
- `tests/test_deploy.py` and `tests/test_config.py`
- `systemd/ecosystem-release-deploy.{service,timer}`

The live improvement workflow routines (intake, triage, implementation, review,
merge, release tag/publish/verify) exist only in the EC2 Routine Manager state
(`/opt/ecosystem/state/routines.dat`); routine definitions are deliberately not
tracked here. The removed host-controller modules are obsolete.

After a successful deploy the reconciler applies `agent/deployed` to closed
issues whose release-tag comment matches the deployed version.

Run the tests from the repository root:

```bash
PYTHONPATH=automation/ecosystem-workflow python3 -m unittest discover \
  -s automation/ecosystem-workflow/tests -v
```

Run the reconciler on EC2:

```bash
PYTHONPATH=/opt/ecosystem-workflow python3 -m ecosystem_workflow deploy \
  --config /opt/ecosystem-workflow/config.json --dry-run
```
