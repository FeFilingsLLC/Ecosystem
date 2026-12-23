"""Command line entry point for the workflow controller scaffold."""

from __future__ import annotations

import argparse
import dataclasses
import json
import sys
from pathlib import Path

from . import __version__
from .config import ConfigError, WorkflowConfig, load_config
from .preflight import format_report, run_preflight


DEFAULT_CONFIG_PATH = Path("/opt/ecosystem-workflow/config.json")


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(prog="python3 -m ecosystem_workflow")
    parser.add_argument("--version", action="version", version=__version__)
    sub = parser.add_subparsers(dest="command", required=True)

    preflight = sub.add_parser("preflight", help="verify reviewer PAT and GitHub App credentials")
    preflight.add_argument("--config", type=Path, default=None)
    preflight.add_argument("--secrets-dir", type=Path, default=None)
    preflight.add_argument("--repo", default=None)
    preflight.add_argument("--reviewer-login", default=None)
    preflight.add_argument("--implementer-slug", default=None)
    preflight.add_argument("--json", action="store_true", help="print the report as JSON")
    return parser


def _resolve_config(args: argparse.Namespace) -> WorkflowConfig:
    if args.config is not None:
        config = load_config(args.config)
    elif DEFAULT_CONFIG_PATH.exists():
        config = load_config(DEFAULT_CONFIG_PATH)
    else:
        config = WorkflowConfig()

    overrides = {}
    if args.secrets_dir is not None:
        overrides["secrets_dir"] = args.secrets_dir
    if args.repo is not None:
        overrides["repo"] = args.repo
    if args.reviewer_login is not None:
        overrides["reviewer_login"] = args.reviewer_login
    if args.implementer_slug is not None:
        overrides["implementer_slug"] = args.implementer_slug
    return dataclasses.replace(config, **overrides)


def main(argv: list[str] | None = None) -> int:
    parser = _build_parser()
    args = parser.parse_args(argv)
    try:
        config = _resolve_config(args)
    except ConfigError as exc:
        print(f"configuration error: {exc}", file=sys.stderr)
        return 2

    if args.command == "preflight":
        report = run_preflight(config)
        if args.json:
            print(json.dumps(report, indent=2, sort_keys=True))
        else:
            print(format_report(report))
        return 0 if report.get("ok") else 1

    return 2


if __name__ == "__main__":
    raise SystemExit(main())
