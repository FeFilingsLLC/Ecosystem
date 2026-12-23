"""Host-side controller for the Ecosystem automated improvement workflow.

Phase 0 scaffold: configuration, auto-merge path policy, state storage, GitHub
App and reviewer credentials, and a live credential preflight. The poller,
routine triggers, PR/review/merge phases and release/deploy reconciler are NOT
implemented yet; see `docs/automation.md`.
"""

__version__ = "0.1.0"
