"""Live credential preflight for the workflow controller.

Checks that the reviewer PAT is the configured non-admin identity with write
access and that the GitHub App installation token reaches only the configured
repository. It never prints token values.
"""

from __future__ import annotations

from pathlib import Path
from typing import Any

from .config import WorkflowConfig
from .github_auth import (
    api_request,
    load_app_metadata,
    load_reviewer_token,
    make_app_jwt,
    mint_installation_token,
    private_key_path,
)


def run_preflight(config: WorkflowConfig) -> dict[str, Any]:
    errors: list[str] = []
    report: dict[str, Any] = {
        "ok": False,
        "repo": config.repo,
        "secrets_dir": str(config.secrets_dir),
        "reviewer": {},
        "app": {},
        "errors": errors,
    }
    secrets_dir = Path(config.secrets_dir)
    repo = config.repo
    repo_owner, repo_name = repo.split("/", 1)

    try:
        reviewer_token = load_reviewer_token(secrets_dir)
        user = api_request(reviewer_token, "GET", "/user")
        if user.status != 200 or not isinstance(user.data, dict):
            errors.append(f"reviewer /user failed: HTTP {user.status} {user.error or ''}".strip())
        else:
            login = user.data.get("login")
            report["reviewer"]["login"] = login
            report["reviewer"]["type"] = user.data.get("type")
            report["reviewer"]["scopes"] = user.headers.get("X-OAuth-Scopes")
            if login != config.reviewer_login:
                errors.append(
                    f"reviewer token authenticates as {login!r}, expected {config.reviewer_login!r}"
                )

        repo_info = api_request(reviewer_token, "GET", f"/repos/{repo}")
        if repo_info.status != 200 or not isinstance(repo_info.data, dict):
            errors.append(f"reviewer GET repo failed: HTTP {repo_info.status} {repo_info.error or ''}".strip())
        else:
            permissions = repo_info.data.get("permissions") or {}
            report["reviewer"]["permissions"] = {
                key: bool(permissions.get(key))
                for key in ("admin", "maintain", "push", "triage", "pull")
            }
            if permissions.get("admin"):
                errors.append("reviewer token has admin permission on the repository")
            if not permissions.get("push"):
                errors.append("reviewer token does not have push permission on the repository")

        protection = api_request(
            reviewer_token, "GET", f"/repos/{repo}/branches/main/protection"
        )
        report["reviewer"]["branch_protection_status"] = protection.status
        if protection.status == 200:
            errors.append("reviewer token can read branch protection (unexpected for a non-admin)")
    except Exception as exc:  # noqa: BLE001 - preflight reports, never traces secrets
        errors.append(f"reviewer credential check failed: {exc}")

    try:
        metadata = load_app_metadata(secrets_dir)
        key_path = private_key_path(secrets_dir)
        jwt = make_app_jwt(metadata.app_id, key_path)
        app_info = api_request(jwt, "GET", "/app")
        if app_info.status != 200 or not isinstance(app_info.data, dict):
            errors.append(f"app GET /app failed: HTTP {app_info.status} {app_info.error or ''}".strip())
        else:
            app_data = app_info.data
            report["app"]["id"] = app_data.get("id")
            report["app"]["slug"] = app_data.get("slug")
            report["app"]["permissions"] = app_data.get("permissions")
            if app_data.get("slug") != config.implementer_slug:
                errors.append(
                    f"app slug is {app_data.get('slug')!r}, expected {config.implementer_slug!r}"
                )
            app_permissions = app_data.get("permissions") or {}
            if app_permissions.get("contents") != "write":
                errors.append("app lacks contents: write")
            if app_permissions.get("pull_requests") != "write":
                errors.append("app lacks pull_requests: write")

        installs = api_request(jwt, "GET", "/app/installations")
        installation: dict[str, Any] | None = None
        if installs.status != 200 or not isinstance(installs.data, list):
            errors.append(f"app GET installations failed: HTTP {installs.status} {installs.error or ''}".strip())
        else:
            candidates = [
                item
                for item in installs.data
                if isinstance(item, dict)
                and (item.get("account") or {}).get("login") == repo_owner
            ]
            if metadata.installation_id is not None:
                matched = [i for i in candidates if i.get("id") == metadata.installation_id]
                if matched:
                    installation = matched[0]
                elif candidates:
                    errors.append(
                        f"app metadata installation_id {metadata.installation_id} does not match "
                        f"{[i.get('id') for i in candidates]}"
                    )
            elif candidates:
                installation = candidates[0]
            if installation is None:
                errors.append(f"no app installation found for account {repo_owner!r}")
            else:
                report["app"]["installation_id"] = installation.get("id")
                report["app"]["installation_permissions"] = installation.get("permissions")

        if installation is not None:
            token_response, _ = mint_installation_token(
                metadata.app_id, key_path, installation["id"], repository=repo
            )
            if token_response.status not in (200, 201) or not isinstance(token_response.data, dict):
                errors.append(
                    f"installation token failed: HTTP {token_response.status} "
                    f"{token_response.error or ''}".strip()
                )
            else:
                token_data = token_response.data
                token = token_data.get("token")
                report["app"]["installation_permissions"] = token_data.get("permissions")
                report["app"]["repository_selection"] = token_data.get("repository_selection")
                if not token:
                    errors.append("installation token response had no token")
                else:
                    repos_response = api_request(token, "GET", "/installation/repositories")
                    if repos_response.status != 200 or not isinstance(repos_response.data, dict):
                        errors.append(
                            f"installation repositories failed: HTTP {repos_response.status} "
                            f"{repos_response.error or ''}".strip()
                        )
                    else:
                        accessible = sorted(
                            str(item.get("full_name"))
                            for item in repos_response.data.get("repositories", [])
                            if isinstance(item, dict) and item.get("full_name")
                        )
                        report["app"]["repositories"] = accessible
                        if accessible != [repo]:
                            errors.append(
                                f"installation reaches {accessible!r}; expected only [{repo!r}]"
                            )
                    repo_response = api_request(token, "GET", f"/repos/{repo}")
                    report["app"]["repo_status"] = repo_response.status
                    if repo_response.status != 200:
                        errors.append(
                            f"installation token cannot read {repo}: HTTP {repo_response.status}"
                        )
    except Exception as exc:  # noqa: BLE001
        errors.append(f"app credential check failed: {exc}")

    report["ok"] = not errors
    return report


def format_report(report: dict[str, Any]) -> str:
    lines = [
        f"preflight: {'OK' if report.get('ok') else 'FAILED'}",
        f"repo: {report.get('repo')}",
    ]
    reviewer = report.get("reviewer") or {}
    if reviewer:
        lines.append(
            "reviewer: "
            f"{reviewer.get('login', '?')} "
            f"permissions={reviewer.get('permissions', '?')} "
            f"scopes={reviewer.get('scopes', '?')}"
        )
    app = report.get("app") or {}
    if app:
        lines.append(
            "app: "
            f"{app.get('slug', '?')} id={app.get('id', '?')} "
            f"installation={app.get('installation_id', '?')} "
            f"repositories={app.get('repositories', '?')}"
        )
    for error in report.get("errors") or []:
        lines.append(f"ERROR: {error}")
    return "\n".join(lines)
