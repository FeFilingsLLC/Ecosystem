"""GitHub App and reviewer credentials for the workflow controller.

The controller is the only process that holds GitHub credentials. This module
keeps them out of agent prompts and never prints their values.
"""

from __future__ import annotations

import base64
import json
import shutil
import subprocess
import time
import urllib.error
import urllib.request
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Mapping


class SecretError(Exception):
    """A required secret file is missing, empty or malformed."""


@dataclass(frozen=True)
class AppMetadata:
    app_id: int
    slug: str
    installation_id: int | None = None


@dataclass(frozen=True)
class ApiResponse:
    status: int | None
    headers: dict[str, str]
    data: Any
    error: str | None = None


def load_reviewer_token(secrets_dir: str | Path) -> str:
    path = Path(secrets_dir) / "reviewer.token"
    try:
        raw = path.read_text(encoding="utf-8")
    except OSError as exc:
        raise SecretError(f"cannot read reviewer token file {path}: {exc}") from exc
    token = raw.strip()
    if not token:
        raise SecretError(f"reviewer token file is empty: {path}")
    if any(ch.isspace() for ch in token):
        raise SecretError(f"reviewer token file must contain one token, no whitespace: {path}")
    return token


def load_app_metadata(secrets_dir: str | Path) -> AppMetadata:
    path = Path(secrets_dir) / "lander-app.json"
    try:
        raw = json.loads(path.read_text(encoding="utf-8"))
    except OSError as exc:
        raise SecretError(f"cannot read app metadata file {path}: {exc}") from exc
    except json.JSONDecodeError as exc:
        raise SecretError(f"app metadata file {path} is not valid JSON: {exc}") from exc
    if not isinstance(raw, Mapping):
        raise SecretError(f"app metadata file {path} must contain a JSON object")

    try:
        app_id = int(raw["app_id"])
    except (KeyError, TypeError, ValueError) as exc:
        raise SecretError(f"app metadata file {path} needs a numeric app_id") from exc
    slug = raw.get("slug")
    if not isinstance(slug, str) or not slug.strip():
        raise SecretError(f"app metadata file {path} needs a non-empty slug")
    installation_id = raw.get("installation_id")
    if installation_id is not None:
        try:
            installation_id = int(installation_id)
        except (TypeError, ValueError) as exc:
            raise SecretError(f"app metadata file {path} installation_id must be numeric") from exc
    return AppMetadata(app_id=app_id, slug=slug.strip(), installation_id=installation_id)


def private_key_path(secrets_dir: str | Path) -> Path:
    return Path(secrets_dir) / "lander-app.pem"


def _b64url(raw: bytes) -> str:
    return base64.urlsafe_b64encode(raw).rstrip(b"=").decode("ascii")


def make_app_jwt(app_id: int | str, key_path: str | Path, now: int | None = None, lifetime: int = 540) -> str:
    """Create a short-lived RS256 GitHub App JWT using the openssl CLI."""
    key_path = Path(key_path)
    if not key_path.exists() or key_path.stat().st_size == 0:
        raise SecretError(f"app private key missing or empty: {key_path}")
    pem = key_path.read_bytes()
    if not pem.startswith(b"-----BEGIN") or b"PRIVATE KEY-----" not in pem[:80]:
        raise SecretError(f"app private key does not look like a PEM private key: {key_path}")
    if shutil.which("openssl") is None:
        raise SecretError("openssl is required to sign GitHub App JWTs")

    issued = int(time.time() if now is None else now)
    header = _b64url(json.dumps({"alg": "RS256", "typ": "JWT"}, separators=(",", ":")).encode("utf-8"))
    payload = _b64url(
        json.dumps(
            {"iat": issued - 60, "exp": issued + lifetime, "iss": str(app_id)},
            separators=(",", ":"),
        ).encode("utf-8")
    )
    signing_input = f"{header}.{payload}".encode("ascii")
    try:
        signed = subprocess.run(
            ["openssl", "dgst", "-sha256", "-sign", str(key_path)],
            input=signing_input,
            capture_output=True,
            check=True,
            timeout=30,
        ).stdout
    except (OSError, subprocess.SubprocessError) as exc:
        raise SecretError(f"openssl failed to sign the app JWT: {exc}") from exc
    return f"{header}.{payload}.{_b64url(signed)}"


def api_request(
    token: str,
    method: str,
    path: str,
    body: Mapping[str, Any] | None = None,
    timeout: int = 25,
) -> ApiResponse:
    """Call api.github.com. HTTP errors are returned, not raised."""
    url = "https://api.github.com" + path
    headers = {
        "Authorization": "Bearer " + token,
        "Accept": "application/vnd.github+json",
        "User-Agent": "ecosystem-workflow-controller",
        "X-GitHub-Api-Version": "2022-11-28",
    }
    data = None
    if body is not None:
        data = json.dumps(dict(body)).encode("utf-8")
        headers["Content-Type"] = "application/json"

    request = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read().decode("utf-8", errors="replace")
            parsed: Any = None
            if raw:
                try:
                    parsed = json.loads(raw)
                except json.JSONDecodeError:
                    parsed = raw
            return ApiResponse(response.status, dict(response.headers), parsed)
    except urllib.error.HTTPError as exc:
        raw = exc.read().decode("utf-8", errors="replace")
        parsed = None
        if raw:
            try:
                parsed = json.loads(raw)
            except json.JSONDecodeError:
                parsed = raw[:500]
        return ApiResponse(exc.code, dict(exc.headers), parsed, error=raw[:500] or str(exc))
    except (urllib.error.URLError, TimeoutError, OSError) as exc:
        return ApiResponse(None, {}, None, error=str(exc))


def mint_installation_token(
    app_id: int,
    key_path: str | Path,
    installation_id: int,
    repository: str | None = None,
) -> tuple[ApiResponse, str]:
    """Return (response, jwt) for an installation token request."""
    jwt = make_app_jwt(app_id, key_path)
    body: dict[str, Any] = {}
    if repository is not None:
        body["repositories"] = [repository.split("/", 1)[-1]]
    response = api_request(jwt, "POST", f"/app/installations/{installation_id}/access_tokens", body=body)
    return response, jwt
