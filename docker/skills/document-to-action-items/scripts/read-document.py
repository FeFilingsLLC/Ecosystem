#!/usr/bin/env python3
"""Print a document's text, for structuring into obligations and tasks.

An engine has no generic file-read tool, so reading a document is a script — the
same shape as `web-fetch` for URLs. Text formats pass straight through; PDF,
docx and xlsx need a converter, and this says which one is missing rather than
returning silence.

Usage
-----
  read-document.py <path> [--max-chars N] [--pages 1-5]

Exit codes: 0 read, 1 usage error, 2 cannot read (missing file, unsupported
type, or a converter that is not installed).
"""

from __future__ import annotations

import argparse
import os
import shutil
import subprocess
import sys
import zipfile

DEFAULT_MAX_CHARS = 40_000

TEXT_SUFFIXES = {".txt", ".md", ".markdown", ".csv", ".json", ".yaml", ".yml", ".log", ".html", ".htm"}


def fail(message: str) -> int:
    print(f"CANNOT READ: {message}", file=sys.stderr)
    return 2


def read_pdf(path: str, pages: str | None, max_chars: int) -> str:
    if not shutil.which("pdftotext"):
        raise RuntimeError(
            "pdftotext is not installed on this engine (package: poppler-utils)"
        )

    command = ["pdftotext", "-layout"]
    if pages:
        first, _, last = pages.partition("-")
        command += ["-f", first, "-l", last or first]
    command += [path, "-"]

    result = subprocess.run(command, capture_output=True, text=True, timeout=120)

    if result.returncode != 0:
        raise RuntimeError(f"pdftotext failed: {result.stderr.strip()[:200]}")

    return result.stdout


def read_docx(path: str, max_chars: int) -> str:
    """A .docx is a zip; word/document.xml holds the text. No dependency needed."""
    with zipfile.ZipFile(path) as archive:
        try:
            xml = archive.read("word/document.xml").decode("utf-8", errors="replace")
        except KeyError as exc:
            raise RuntimeError(f"not a Word document: {exc}") from exc

    import re

    xml = re.sub(r"(?i)</w:p>", "\n", xml)
    text = re.sub(r"<[^>]+>", "", xml)

    import html

    return html.unescape(text)


def read_xlsx(path: str, max_chars: int) -> str:
    try:
        import openpyxl  # type: ignore
    except ImportError as exc:
        raise RuntimeError("openpyxl is not installed on this engine") from exc

    book = openpyxl.load_workbook(path, read_only=True, data_only=True)

    lines = []
    for sheet in book.worksheets:
        lines.append(f"--- sheet: {sheet.title} ---")
        for row in sheet.iter_rows(values_only=True):
            if row is None:
                continue
            cells = ["" if c is None else str(c) for c in row]
            if any(cells):
                lines.append("\t".join(cells))

    return "\n".join(lines)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("path")
    parser.add_argument("--max-chars", type=int, default=DEFAULT_MAX_CHARS)
    parser.add_argument("--pages", default=None, help="PDF page range, e.g. 1-5")
    args = parser.parse_args()

    path = os.path.expanduser(args.path)

    if not os.path.isfile(path):
        return fail(f"no such file: {path}")

    size = os.path.getsize(path)
    suffix = os.path.splitext(path)[1].lower()

    try:
        if suffix in TEXT_SUFFIXES:
            with open(path, encoding="utf-8", errors="replace") as handle:
                text = handle.read()
        elif suffix == ".pdf":
            text = read_pdf(path, args.pages, args.max_chars)
        elif suffix == ".docx":
            text = read_docx(path, args.max_chars)
        elif suffix in (".xlsx", ".xlsm"):
            text = read_xlsx(path, args.max_chars)
        else:
            return fail(
                f"unsupported type '{suffix or '(none)'}'. Text, PDF, docx and xlsx are "
                f"handled; anything else needs a converter added to this script"
            )
    except Exception as exc:  # noqa: BLE001
        return fail(str(exc))

    truncated = len(text) > args.max_chars
    text = text[: args.max_chars]

    print(f"# {path}")
    print(f"# type={suffix} bytes={size} chars={len(text)}"
          + (" TRUNCATED" if truncated else ""))
    print()
    print(text.strip())

    return 0


if __name__ == "__main__":
    sys.exit(main())
