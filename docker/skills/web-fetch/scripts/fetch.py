#!/usr/bin/env python3
"""Fetch a web page and print its readable text.

This is the engine's only way to reach the web: a skill script, run in-process by
`run_skill_script`. There is no browser tool on an engine, so research procedures
call this and read the output.

Because a model chooses the URL, this script is also the engine's outbound
network boundary, and it is written as one:

  * http and https only — no file:, no ftp:, nothing that reads the host
  * the host is resolved and EVERY address it resolves to is checked, so a name
    that points at an internal address is refused too
  * loopback, private, link-local (which includes the cloud metadata address
    169.254.169.254), reserved and multicast ranges are refused unless
    --allow-private is passed explicitly
  * every redirect hop is checked the same way, so a public URL cannot bounce
    into the internal network
  * size, time and redirect caps, so one page cannot exhaust the engine

Usage
-----
  fetch.py <url> [--max-bytes N] [--timeout S] [--allow-private] [--raw]

  --raw            print the body as-is instead of extracted text
  --allow-private  permit internal addresses (deliberate, never the default)

Exit codes: 0 fetched, 1 usage error, 2 refused, 3 fetch failed.
"""

from __future__ import annotations

import argparse
import html
import ipaddress
import re
import socket
import sys
import urllib.error
import urllib.parse
import urllib.request

DEFAULT_MAX_BYTES = 2_000_000
DEFAULT_TIMEOUT = 30
MAX_REDIRECTS = 3
USER_AGENT = "HarnessEngine/1.0"

REFUSED_SCHEMES = ("file", "ftp", "gopher", "data", "dict", "ldap")


class Refused(Exception):
    """The request was not allowed to leave the engine."""


def resolve_addresses(host: str) -> list[str]:
    try:
        addresses = {str(info[4][0]) for info in socket.getaddrinfo(host, None)}
        return sorted(addresses)
    except socket.gaierror as exc:
        raise Refused(f"cannot resolve host {host!r}: {exc}") from exc


def address_is_blocked(address: str) -> bool:
    try:
        ip = ipaddress.ip_address(address)
    except ValueError:
        return True  # unparseable: refuse rather than guess

    if ip.is_loopback or ip.is_private or ip.is_link_local:
        return True

    if ip.is_reserved or ip.is_multicast or ip.is_unspecified:
        return True

    # 100.64.0.0/10 carrier-grade NAT: not "private" to ipaddress, still internal.
    if ip.version == 4 and ip in ipaddress.ip_network("100.64.0.0/10"):
        return True

    return False


def check_url(url: str, allow_private: bool) -> None:
    parsed = urllib.parse.urlsplit(url)

    if parsed.scheme not in ("http", "https"):
        if parsed.scheme in REFUSED_SCHEMES:
            raise Refused(f"scheme {parsed.scheme!r} is not allowed")

        raise Refused(f"scheme must be http or https, got {parsed.scheme!r}")

    if not parsed.hostname:
        raise Refused("no host in URL")

    if allow_private:
        return

    for address in resolve_addresses(parsed.hostname):
        if address_is_blocked(address):
            raise Refused(
                f"{parsed.hostname} resolves to {address}, which is an internal address; "
                f"pass --allow-private only if that is genuinely intended"
            )


class GuardedRedirectHandler(urllib.request.HTTPRedirectHandler):
    """Re-check every hop, so a public URL cannot redirect into this deployment."""

    def __init__(self, allow_private: bool):
        super().__init__()
        self._allow_private = allow_private

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        check_url(newurl, self._allow_private)
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def to_text(body: str) -> str:
    body = re.sub(r"(?is)<(script|style|noscript)[^>]*>.*?</\1>", " ", body)
    body = re.sub(r"(?is)<!--.*?-->", " ", body)
    body = re.sub(r"(?i)<br\s*/?>", "\n", body)
    body = re.sub(r"(?i)</(p|div|li|tr|h[1-6])>", "\n", body)
    body = re.sub(r"<[^>]+>", " ", body)
    body = html.unescape(body)
    body = re.sub(r"[ \t\u00a0]+", " ", body)
    body = re.sub(r"\n\s*\n\s*\n+", "\n\n", body)
    return body.strip()


def fetch(url: str, max_bytes: int, timeout: int, allow_private: bool, raw: bool) -> int:
    try:
        check_url(url, allow_private)
    except Refused as exc:
        print(f"REFUSED: {exc}", file=sys.stderr)
        return 2

    opener = urllib.request.build_opener(
        GuardedRedirectHandler(allow_private),
        urllib.request.HTTPCookieProcessor(),
    )

    request = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})

    try:
        with opener.open(request, timeout=timeout) as response:
            status = getattr(response, "status", 200)
            content_type = response.headers.get("Content-Type", "")
            body = response.read(max_bytes + 1)
            final_url = response.geturl()
    except Refused as exc:
        print(f"REFUSED: {exc}", file=sys.stderr)
        return 2
    except urllib.error.HTTPError as exc:
        print(f"FETCH FAILED: HTTP {exc.code} {exc.reason}", file=sys.stderr)
        return 3
    except Exception as exc:  # noqa: BLE001 - report anything to the caller
        print(f"FETCH FAILED: {type(exc).__name__}: {exc}", file=sys.stderr)
        return 3

    truncated = len(body) > max_bytes
    body = body[:max_bytes]

    charset = "utf-8"
    match = re.search(r"charset=([\w-]+)", content_type, re.I)
    if match:
        charset = match.group(1)

    try:
        text = body.decode(charset, errors="replace")
    except LookupError:
        text = body.decode("utf-8", errors="replace")

    if not raw and "html" in content_type.lower():
        text = to_text(text)

    print(f"# {final_url}")
    print(f"# status={status} type={content_type or 'unknown'} bytes={len(body)}"
          + (" TRUNCATED" if truncated else ""))
    print()
    print(text)

    return 0


def main() -> int:
    parser = argparse.ArgumentParser(add_help=True)

    parser.add_argument("url")
    parser.add_argument("--max-bytes", type=int, default=DEFAULT_MAX_BYTES)
    parser.add_argument("--timeout", type=int, default=DEFAULT_TIMEOUT)
    parser.add_argument("--allow-private", action="store_true")
    parser.add_argument("--raw", action="store_true")

    args = parser.parse_args()

    if args.max_bytes < 1:
        print("--max-bytes must be positive", file=sys.stderr)
        return 1

    return fetch(args.url, args.max_bytes, args.timeout, args.allow_private, args.raw)


if __name__ == "__main__":
    sys.exit(main())
