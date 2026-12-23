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

    poll = sub.add_parser("poll", help="poll open issues and triage new ones")
    poll.add_argument("--config", type=Path, default=None)
    poll.add_argument("--dry-run", action="store_true", help="list candidates without triggering or writing")
    poll.add_argument("--json", action="store_true", help="print the poll summary as JSON")

    deploy = sub.add_parser("deploy", help="reconcile the EC2 stack to the newest stable release")
    deploy.add_argument("--config", type=Path, default=None)
    deploy.add_argument("--tag", default=None, help="force a specific stable tag")
    deploy.add_argument("--dry-run", action="store_true")
    return parser


def _resolve_config(args: argparse.Namespace) -> WorkflowConfig:
    if args.config is not None:
        config = load_config(args.config)
    elif DEFAULT_CONFIG_PATH.exists():
        config = load_config(DEFAULT_CONFIG_PATH)
    else:
        config = WorkflowConfig()

    overrides = {}
    for name in ("secrets_dir", "repo", "reviewer_login", "implementer_slug"):
        value = getattr(args, name, None)
        if value is not None:
            overrides[name] = value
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

    if args.command == "poll":
        from .implementation import ImplementationController
        from .release import ReleaseController
        from .review import ReviewController
        from .triage import TriageController

        dry = True if args.dry_run else None
        try:
            report = {
                "dry_run": config.dry_run if dry is None else dry,
                "triage": TriageController(config).run(dry_run=dry),
                "implementation": ImplementationController(config).run(dry_run=dry),
                "review": ReviewController(config).run(dry_run=dry),
                "release": ReleaseController(config).run(dry_run=dry),
            }
        except Exception as exc:  # noqa: BLE001 - CLI boundary
            print(f"poll failed: {exc}", file=sys.stderr)
            return 1
        if args.json:
            print(json.dumps(report, indent=2, sort_keys=True))
        else:
            for part in ("triage", "implementation", "review", "release"):
                section = report[part]
                line = (
                    f"{part}: dry_run={section.get('dry_run')} "
                    f"open={section.get('open_issues', section.get('open_prs'))} "
                    f"processed={len(section.get('processed') or [])}"
                )
                if section.get("skipped"):
                    line += f" skipped={section['skipped']}"
                print(line)
                for item in section.get("processed") or []:
                    print(json.dumps(item, sort_keys=True))
        return 0

    if args.command == "deploy":
        from .deploy import deploy_release

        try:
            result = deploy_release(config, tag=args.tag, dry_run=args.dry_run)
        except Exception as exc:  # noqa: BLE001 - CLI boundary
            print(f"deploy failed: {exc}", file=sys.stderr)
            return 1
        print(json.dumps({"action": result.action, "version": result.version, "previous": result.previous, "detail": result.detail}, sort_keys=True))
        return 0 if result.action not in ("pull_failed", "up_failed", "health_failed") else 1

    return 2


if __name__ == "__main__":
    raise SystemExit(main())
