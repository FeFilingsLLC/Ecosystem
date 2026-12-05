#!/usr/bin/env python3
"""Resize one image for ES.KB.

Reads the image on stdin, writes the result to --out, and reports one JSON line on stderr.

`changed: false` means "this image already fits" — the caller then keeps the ORIGINAL bytes, so an
unchanged image stays byte-identical and re-uploading one still commits nothing.

Called by KbImage, which documents why this is a helper rather than a library.

Pillow is the one third-party piece it uses, and it is OPTIONAL: without it the caller stores the
image unresized and says so. It is a package this feature relies on — it happens to be installed on
this host, but nothing else here uses it.
"""
import argparse
import io
import json
import sys

# What Pillow reports -> (format to save as, content type)
FORMATS = {
    "PNG": ("PNG", "image/png"),
    "JPEG": ("JPEG", "image/jpeg"),
    "JPG": ("JPEG", "image/jpeg"),
    "WEBP": ("WEBP", "image/webp"),
    "GIF": ("GIF", "image/gif"),
}


def _resampler(Image):
    """Pillow 10 moved these to Image.Resampling and dropped the old names; the host's Pillow
    version is not ours to pin, so take whichever this one has."""
    resampling = getattr(Image, "Resampling", None)
    if resampling is not None and hasattr(resampling, "LANCZOS"):
        return resampling.LANCZOS
    return getattr(Image, "LANCZOS", getattr(Image, "BICUBIC", 3))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--max", type=int, default=2048)
    ap.add_argument("--out", required=True)
    ap.add_argument("--jpeg", action="store_true",
                    help="always emit a JPEG (what a vision model is given)")
    ap.add_argument("--quality", type=int, default=80)
    args = ap.parse_args()

    raw = sys.stdin.buffer.read()

    try:
        from PIL import Image, ImageOps
    except ImportError:
        # The caller degrades to storing the image as-is; say so plainly rather than crashing.
        sys.stderr.write(json.dumps(
            {"error": "Pillow is not installed on this host", "changed": False}) + "\n")
        return 3

    src = Image.open(io.BytesIO(raw))
    src.load()
    # The format name lives on the ORIGINAL image; transposing hands back a copy and drops it.
    fmt, mime = FORMATS.get((src.format or "PNG").upper(), ("PNG", "image/png"))
    orig_w, orig_h = src.size

    if (args.max <= 0 or max(orig_w, orig_h) <= args.max) and not args.jpeg:
        # Hand the input back untouched — the caller keeps its own bytes either way, but writing
        # them makes this helper safe to use as a plain "resize if needed" tool.
        with open(args.out, "wb") as f:
            f.write(raw)
        sys.stderr.write(json.dumps({"width": orig_w, "height": orig_h, "changed": False,
                                     "mime": mime}) + "\n")
        return 0

    # A phone photo keeps its rotation in EXIF and relies on the VIEWER to apply it. Browsers do; a
    # vision model does not, and a re-encode without the tag loses it — so a portrait photo would be
    # stored and described SIDEWAYS. Rotate the pixels upright here, on the re-encoding paths only,
    # so what comes out needs no tag to be read correctly.
    # NOTE: this discards the rest of the EXIF along with it, GPS included — deliberate for a
    # knowledge base, where a phone photo's location should not be published by accident.
    src = ImageOps.exif_transpose(src)
    src_w, src_h = src.size
    too_big = args.max > 0 and max(src_w, src_h) > args.max

    out_img = src
    if too_big:
        if src_w >= src_h:
            size = (args.max, max(1, round(src_h * args.max / src_w)))
        else:
            size = (max(1, round(src_w * args.max / src_h)), args.max)
        out_img = src.resize(size, _resampler(Image))

    buf = io.BytesIO()
    if args.jpeg:
        out_img.convert("RGB").save(buf, format="JPEG", quality=args.quality, optimize=True)
        out_mime = "image/jpeg"
    elif fmt == "JPEG":
        out_img.convert("RGB").save(buf, format="JPEG", quality=85)
        out_mime = mime
    elif fmt == "PNG":
        # optimize: a screenshot or flat graphic can otherwise come back LARGER than the original
        # after a downscale, because the source was already compressed better than a naive re-save.
        out_img.save(buf, format="PNG", optimize=True)
        out_mime = mime
    else:
        out_img.save(buf, format=fmt)
        out_mime = mime

    with open(args.out, "wb") as f:
        f.write(buf.getvalue())

    width, height = out_img.size
    sys.stderr.write(json.dumps({
        "width": width, "height": height, "changed": True, "mime": out_mime,
        "src": [src_w, src_h], "bytes_in": len(raw), "bytes_out": len(buf.getvalue()),
    }) + "\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
