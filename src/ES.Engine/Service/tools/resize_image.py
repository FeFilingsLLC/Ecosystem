#!/usr/bin/env python3
"""Resize one image so its FILE SIZE fits a budget, keeping its aspect ratio.

Reads one JSON job on STDIN (never an argument — this estate has been bitten by .NET re-parsing a
command string and eating the quotes):

    {"input": "/path/in.png", "output": "/path/out.jpg", "max_bytes": 1048576}

Writes JSON on STDOUT: {"ok": true, "bytes": ..., "width": ..., "height": ..., "attempts": ..., "reencoded": bool}
or {"ok": false, "reason": "..."} and exits non-zero.

WHY A BYTE BUDGET AND NOT A PIXEL CAP: the owner's rule is a maximum FILE SIZE, and pixels are the wrong
unit for it — a 3000x2000 PNG of flat colour is tiny while a 1200x800 photo is large. So this starts from
the file on disk and shrinks until it fits. Aspect ratio is preserved on every step.

WHY JPEG WHEN IT HAS TO RE-ENCODE: a screenshot re-encoded to JPEG is what a vision model reads equally
well, and JPEG's quality knob is a continuous byte dial — which is what a byte budget needs and PNG's is
not. Alpha is flattened onto WHITE, because a transparent-background diagram composited onto black is
unreadable.

⚠️ A file that already fits is COPIED, not re-encoded: re-encoding one that was going to be fine loses
quality for nothing.
"""
import io
import json
import os
import shutil
import sys

try:
    from PIL import Image
except ImportError as exc:  # the caller must hear this, not guess it
    print(json.dumps({"ok": False, "reason": f"Pillow is not installed: {exc}"}))
    sys.exit(3)


def flatten(image):
    """Drop alpha onto white rather than letting a viewer composite it onto black."""
    if image.mode in ("RGBA", "LA", "P"):
        image = image.convert("RGBA")
        canvas = Image.new("RGB", image.size, (255, 255, 255))
        canvas.paste(image, mask=image.split()[-1])
        return canvas

    return image.convert("RGB")


def emit(payload):
    print(json.dumps(payload))


def main():
    try:
        job = json.load(sys.stdin)
    except Exception as exc:
        emit({"ok": False, "reason": f"could not read the job: {exc}"})
        return 2

    source, target, budget = job["input"], job["output"], int(job["max_bytes"])

    if os.path.getsize(source) <= budget:
        shutil.copyfile(source, target)
        emit({"ok": True, "bytes": os.path.getsize(target), "attempts": 0, "reencoded": False})
        return 0

    try:
        with Image.open(source) as opened:
            image = flatten(opened)
            original = (image.width, image.height)
            attempts = 0

            # Two dials, in the order that costs least: quality first at the original size, then scale.
            for quality in (85, 75, 65, 55, 45, 35):
                buffer = io.BytesIO()
                image.save(buffer, "JPEG", quality=quality, optimize=True)
                attempts += 1

                if buffer.tell() <= budget:
                    with open(target, "wb") as handle:
                        handle.write(buffer.getvalue())

                    emit({"ok": True, "bytes": buffer.tell(), "width": image.width,
                          "height": image.height, "attempts": attempts, "quality": quality,
                          "reencoded": True, "scaled": False})
                    return 0

            # Still too big: drop to ~70% of the pixels each pass (0.7071 per edge) until it fits.
            # Aspect ratio is untouched throughout.
            scale = 0.7071

            for _ in range(12):
                image = image.resize(
                    (max(1, int(original[0] * scale)), max(1, int(original[1] * scale))),
                    Image.Resampling.LANCZOS)
                buffer = io.BytesIO()
                image.save(buffer, "JPEG", quality=70, optimize=True)
                attempts += 1
                scale *= 0.7071

                if buffer.tell() <= budget:
                    with open(target, "wb") as handle:
                        handle.write(buffer.getvalue())

                    emit({"ok": True, "bytes": buffer.tell(), "width": image.width,
                          "height": image.height, "attempts": attempts, "quality": 70,
                          "reencoded": True, "scaled": True})
                    return 0
    except Exception as exc:
        emit({"ok": False, "reason": f"{type(exc).__name__}: {exc}"})
        return 1

    emit({"ok": False, "reason": f"could not reach {budget} bytes without going below a legible size"})
    return 1


if __name__ == "__main__":
    sys.exit(main())
