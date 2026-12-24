"""EC2 deployment reconciler command line.

The live workflow routines run inside the EC2 Routine Manager; this package now
contains only the EC2-specific stack reconciler used by
`ecosystem-release-deploy.timer`.
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

from . import __version__
from .config import ConfigError, WorkflowConfig, load_config


DEFAULT_CONFIG_PATH = Path("/opt/ecosystem-workflow/config.json")


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(prog="python3 -m ecosystem_workflow")
    parser.add_argument("--version", action="version", version=__version__)
    sub = parser.add_subparsers(dest="command", required=True)

    deploy = sub.add_parser("deploy", help="reconcile the EC2 stack to the newest stable release")
    deploy.add_argument("--config", type=Path, default=None)
    deploy.add_argument("--tag", default=None, help="force a specific stable tag")
    deploy.add_argument("--dry-run", action="store_true")
    return parser


def _resolve_config(args: argparse.Namespace) -> WorkflowConfig:
    if args.config is not None:
        return load_config(args.config)
    if DEFAULT_CONFIG_PATH.exists():
        return load_config(DEFAULT_CONFIG_PATH)
    return WorkflowConfig()


def main(argv: list[str] | None = None) -> int:
    parser = _build_parser()
    args = parser.parse_args(argv)
    try:
        config = _resolve_config(args)
    except ConfigError as exc:
        print(f"configuration error: {exc}", file=sys.stderr)
        return 2

    if args.command == "deploy":
        from .deploy import deploy_release

        try:
            result = deploy_release(config, tag=args.tag, dry_run=args.dry_run)
        except Exception as exc:  # noqa: BLE001 - CLI boundary
            print(f"deploy failed: {exc}", file=sys.stderr)
            return 1
        print(json.dumps({
            "action": result.action,
            "version": result.version,
            "previous": result.previous,
            "detail": result.detail,
        }, sort_keys=True))
        return 0 if result.action not in ("pull_failed", "up_failed", "health_failed") else 1

    return 2


if __name__ == "__main__":
    raise SystemExit(main())
