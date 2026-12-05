#!/usr/bin/env python3
"""Search the web and print the results as text.

The engine could *read* a URL it was given but had no way to **find** one. This is the
other half of `web-fetch`: it turns a query into a short list of candidate URLs, which
`fetch.py` then reads. Both live in one skill because they are one capability used in one
breath — find, then read — and because the thing that decides what may leave the engine
should exist once.

⚠️ The network boundary is NOT re-implemented here. This script imports the guards from
`fetch.py` in the same directory (check_url, the redirect handler, the address rules), so
there is exactly one place in the engine that decides what may leave it. Two copies of an
SSRF rule are two chances for them to disagree.

Usage
-----
  search.py <query> [--max N] [--endpoint URL] [--timeout S] [--allow-private]

Endpoint resolution, most specific first:

  1. --endpoint
  2. WEB_SEARCH_URL in this skill's configuration file ($ES_SKILL_SECRETS)
  3. $WEB_SEARCH_URL in the engine's environment
  4. the keyless default, https://mwmbl.org/api/v1/search/

⚠️ The engine kills a skill script at 60 seconds, so --timeout must stay well under that.

A key, if the endpoint needs one: WEB_SEARCH_KEY, and WEB_SEARCH_KEY_HEADER to send it as
a header rather than as the `key` query parameter. Setting those two is the whole change
from a keyless endpoint to a key-based API — the parser already understands both the
DuckDuckGo HTML page and the JSON shape a search API returns.

Exit codes: 0 results printed, 1 usage error, 2 refused, 3 search failed.
"""

from __future__ import annotations

import argparse
import html
import json
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from fetch import (  # noqa: E402 - the guards, deliberately shared
    GuardedRedirectHandler,
    Refused,
    USER_AGENT,
    check_url,
    address_is_blocked,
    resolve_addresses,
)

DEFAULT_ENDPOINT = "https://mwmbl.org/api/v1/search/"

# The keyless default is now Mwmbl's JSON API. BOTH DuckDuckGo front ends began serving this
# deployment's address a bot wall (HTTP 202 with zero results) instead of the results page, so
# DDG is no longer usable keyless. Mwmbl needs no key and answers with real results. The DDG
# HTML parser below is kept for any other HTML endpoint or a keyed deployment — `html.` and
# `lite.` label the same index differently, so both sets of classes are still recognised.
LINK_CLASSES = ("result__a", "result-link")
SNIPPET_CLASSES = ("result__snippet", "result-snippet")

# Mwmbl's keyless API reads its query from "s"; a key-based search API conventionally uses "q".
KEYLESS_QUERY_PARAM = "s"

# Well under the engine's 60-second cap for a script: a search that takes longer than this
# is a search that will be killed, and being killed is not a useful answer.
DEFAULT_TIMEOUT = 20

DEFAULT_MAX_RESULTS = 10
MAX_RESULTS = 25

# A search page is small. If it is not, something is wrong with the endpoint, not with us.
MAX_BYTES = 1_000_000


def read_own_config(key: str) -> str:
    """One value from this skill's configuration file, or "".

    The engine sets ES_SKILL_SECRETS to a 0600 file it owns, one per skill. Reading it is
    how a skill finds its own endpoint or credential without the caller passing one and
    without it appearing in the model's context.
    """
    path = os.environ.get("ES_SKILL_SECRETS", "").strip()

    if not path:
        return ""

    try:
        with open(path, "r", encoding="utf-8") as handle:
            for line in handle:
                line = line.strip()
                if not line or line.startswith("#") or "=" not in line:
                    continue
                name, _, value = line.partition("=")
                if name.strip() == key:
                    return value.strip().strip('"').strip("'")
    except OSError:
        return ""

    return ""


def resolve_endpoint(explicit: str) -> str:
    url = (explicit or "").strip()

    if not url:
        url = read_own_config("WEB_SEARCH_URL").strip()

    if not url:
        url = os.environ.get("WEB_SEARCH_URL", "").strip()

    if not url:
        url = DEFAULT_ENDPOINT

    return url


def resolve_key():
    """(key, header_name) — either may be empty, and both empty is the keyless default."""
    key = read_own_config("WEB_SEARCH_KEY").strip() or os.environ.get("WEB_SEARCH_KEY", "").strip()
    header = read_own_config("WEB_SEARCH_KEY_HEADER").strip() or os.environ.get("WEB_SEARCH_KEY_HEADER", "").strip()

    return key, header


def plain(fragment: str) -> str:
    """Tags off, entities decoded, whitespace collapsed — for a title or a snippet."""
    text = re.sub(r"(?is)<[^>]+>", " ", fragment or "")
    text = html.unescape(text)
    text = re.sub(r"\s+", " ", text)

    return text.strip()


def unwrap_redirect(url: str) -> str:
    """DuckDuckGo wraps result links as /l/?uddg=<encoded>. The real URL is in there."""
    if "uddg=" not in url:
        return url

    parsed = urllib.parse.urlsplit(url)
    query = urllib.parse.parse_qs(parsed.query)

    target = query.get("uddg", [""])[0]

    return urllib.parse.unquote(target) if target else url


def parse_html_results(body: str):
    """Results out of a search results page.

    Two markups, one index: the `html.` front end labels a result `result__a` with its
    `result__snippet`, and the `lite.` front end labels the same things `result-link` and
    `result-snippet`. Both put the snippet after the link, which is why the snippet is
    searched for in the window between one result link and the next — that is what keeps
    this from pairing the first result's title with the third result's description.
    """
    link_pattern = re.compile(
        r"<a([^>]*)\bclass=['\"][^'\"]*(?:" + "|".join(LINK_CLASSES) + r")[^'\"]*['\"]([^>]*)>(.*?)</a>",
        re.IGNORECASE | re.DOTALL,
    )

    snippet_pattern = re.compile(
        r"class=['\"][^'\"]*(?:" + "|".join(SNIPPET_CLASSES) + r")[^'\"]*['\"][^>]*>(.*?)</(?:a|td)>",
        re.IGNORECASE | re.DOTALL,
    )

    matches = list(link_pattern.finditer(body))
    results = []

    for index, match in enumerate(matches):
        attributes = f"{match.group(1)} {match.group(2)}"

        href = re.search(r"href=['\"]([^'\"]+)['\"]", attributes, re.IGNORECASE)

        if not href:
            continue

        url = unwrap_redirect(html.unescape(href.group(1)))

        if not url.startswith(("http://", "https://")):
            continue

        start = match.end()
        end = matches[index + 1].start() if index + 1 < len(matches) else len(body)

        snippet_match = snippet_pattern.search(body[start:end])

        results.append(
            {
                "title": plain(match.group(3)) or "(untitled)",
                "url": url,
                "snippet": plain(snippet_match.group(1)) if snippet_match else "",
            }
        )

    return results


def flatten(value) -> str:
    """A JSON field that may be a plain string or a list of {"value": ...} segments.

    Mwmbl returns a title and an extract as an array of highlighted fragments
    (``[{"value": "Raspberry", "is_bold": true}, ...]``); other APIs return the same field as
    a plain string. Joining the fragments is what makes one parser read both.
    """
    if isinstance(value, list):
        return "".join(str(part.get("value", "")) if isinstance(part, dict) else str(part) for part in value)

    return "" if value is None else str(value)


def parse_json(body: str):
    """Results out of a JSON search API.

    Three shapes are understood, which covers the common cases: a SearxNG-style
    {"results": [{"title", "url", "content"}]}, a Brave-style
    {"web": {"results": [{"title", "url", "description"}]}}, and the bare top-level array
    Mwmbl returns ({"url", "title", "extract"} per row, with title/extract as segment lists).
    Anything else needs a small parser added here, and that is the only code a bespoke API
    would require.
    """
    try:
        payload = json.loads(body)
    except ValueError:
        return None

    rows = None

    if isinstance(payload, list):
        rows = payload
    elif isinstance(payload, dict):
        if isinstance(payload.get("results"), list):
            rows = payload["results"]
        elif isinstance(payload.get("web"), dict) and isinstance(payload["web"].get("results"), list):
            rows = payload["web"]["results"]

    if rows is None:
        return None

    results = []

    for row in rows:
        if not isinstance(row, dict):
            continue

        url = str(row.get("url") or row.get("link") or "").strip()

        if not url:
            continue

        title = flatten(row.get("title")) or flatten(row.get("name")) or "(untitled)"
        snippet = (
            flatten(row.get("content"))
            or flatten(row.get("description"))
            or flatten(row.get("snippet"))
            or flatten(row.get("extract"))
        )

        results.append(
            {
                "title": plain(title),
                "url": url,
                "snippet": plain(snippet),
            }
        )

    return results


def search(query: str, endpoint: str, max_results: int, timeout: int, allow_private: bool) -> int:
    try:
        check_url(endpoint, allow_private)
    except Refused as exc:
        print(f"REFUSED: {exc}", file=sys.stderr)
        return 2

    key, header = resolve_key()

    # The keyless default (Mwmbl) reads its query from "s"; a key-based API expects "q".
    params = {("q" if key else KEYLESS_QUERY_PARAM): query}

    if key and not header:
        params["key"] = key

    url = endpoint + ("&" if "?" in endpoint else "?") + urllib.parse.urlencode(params)

    headers = {"User-Agent": USER_AGENT, "Accept": "text/html,application/json"}

    if key and header:
        headers[header] = key

    opener = urllib.request.build_opener(
        GuardedRedirectHandler(allow_private),
        urllib.request.HTTPCookieProcessor(),
    )

    request = urllib.request.Request(url, headers=headers)

    try:
        with opener.open(request, timeout=timeout) as response:
            content_type = response.headers.get("Content-Type", "")
            body = response.read(MAX_BYTES + 1)[:MAX_BYTES].decode("utf-8", "replace")
            final_url = response.geturl()
    except Refused as exc:
        print(f"REFUSED: {exc}", file=sys.stderr)
        return 2
    except urllib.error.HTTPError as exc:
        print(f"SEARCH FAILED: HTTP {exc.code} {exc.reason}", file=sys.stderr)
        return 3
    except Exception as exc:  # noqa: BLE001 - report anything to the caller
        print(f"SEARCH FAILED: {type(exc).__name__}: {exc}", file=sys.stderr)
        return 3

    results = parse_json(body) if "json" in content_type.lower() else None

    if results is None:
        results = parse_html_results(body)

    if not results:
        if re.search(r"(?i)\bno results\b|did not match any", body):
            print(f"# {final_url}")
            print(f"# query={query} results=0")
            print()
            print("No results. The query is the thing to change.")
            return 0

        # A page with no results in it is usually a bot wall or an anomaly page, not an
        # empty result set. Saying which is more useful than printing nothing.
        excerpt = plain(body)[:300]

        print(
            f"SEARCH FAILED: the endpoint returned a page with no results in it — it may be "
            f"refusing automated queries, or the endpoint may not be a search page.\n"
            f"  endpoint: {endpoint}\n"
            f"  first text on the page: {excerpt}",
            file=sys.stderr,
        )

        return 3

    results = results[:max_results]

    print(f"# {final_url}")
    print(f"# query={query} results={len(results)}")
    print()

    for index, result in enumerate(results, start=1):
        note = ""

        # A search engine can return an internal address, and printing it as if it were a
        # normal result would invite the next step to try it. Marked, not hidden: the agent
        # should see that it was there and that it is not fetchable.
        try:
            for address in resolve_addresses(urllib.parse.urlsplit(result["url"]).hostname or ""):
                if address_is_blocked(address):
                    note = "   [internal address — fetch.py will refuse this]"
                    break
        except Exception:  # noqa: BLE001 - an unresolvable host is fetch.py's problem, not ours
            pass

        print(f"{index}. {result['title']}")
        print(f"   {result['url']}{note}")

        if result["snippet"]:
            print(f"   {result['snippet']}")

        print()

    print("Read one with: run_skill_script {skill: \"web-fetch\", script: \"fetch.py\", args: \"<url>\"}")

    return 0


def main() -> int:
    parser = argparse.ArgumentParser(add_help=True)

    parser.add_argument("query", nargs="+", help="what to search for")
    parser.add_argument("--max", type=int, default=DEFAULT_MAX_RESULTS, help=f"results to print (default {DEFAULT_MAX_RESULTS}, most {MAX_RESULTS})")
    parser.add_argument("--endpoint", default="", help="override the search endpoint")
    parser.add_argument("--timeout", type=int, default=DEFAULT_TIMEOUT)
    parser.add_argument("--allow-private", action="store_true")

    args = parser.parse_args()

    query = " ".join(args.query).strip()

    if not query:
        print("Nothing to search for.", file=sys.stderr)
        return 1

    if args.timeout < 1 or args.timeout > 55:
        print("--timeout must be between 1 and 55 seconds; the engine kills a script at 60.", file=sys.stderr)
        return 1

    endpoint = resolve_endpoint(args.endpoint)

    if not endpoint.startswith(("http://", "https://")):
        print(f"Refusing endpoint {endpoint!r}: only http and https are supported.", file=sys.stderr)
        return 2

    return search(query, endpoint, max(1, min(args.max, MAX_RESULTS)), args.timeout, args.allow_private)


if __name__ == "__main__":
    sys.exit(main())