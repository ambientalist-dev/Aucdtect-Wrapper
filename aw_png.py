# SPDX-License-Identifier: GPL-3.0-or-later
"""PNG encoding, atomic PNG writes and the related build self-checks."""
from __future__ import annotations

import io
import logging
import os
import sys
from pathlib import Path

import numpy as np

from aw_config import CFG, _PNG_DPI, _PNG_OXIPNG_LEVEL, _PNG_SIGNATURE
from aw_textlayout import _WCWIDTH_AVAILABLE, wcswidth

logger = logging.getLogger("aucdtect_wrapper")

try:
    import oxipng as _oxipng
except Exception:       # missing or broken native module: Pillow-only fallback
    _oxipng = None


_oxipng_unavailable_logged = False


def encode_png_bytes(pixels: np.ndarray, dpi: int = _PNG_DPI,
                     optimize: "bool | None" = None) -> bytes:
    """Losslessly encode an (H, W, 3|4) uint8 array to PNG bytes.

    optimize=None follows CFG.optimize_png (default False: Pillow only).
    With optimization requested but oxipng missing or failing, the Pillow
    encoder is used instead and the export still succeeds.
    """
    global _oxipng_unavailable_logged
    from PIL import Image

    if optimize is None:
        optimize = CFG.optimize_png

    arr = np.asarray(pixels)
    if arr.dtype != np.uint8 or arr.ndim != 3 or arr.shape[2] not in (3, 4):
        raise ValueError(f"expected an HxWx3/4 uint8 array, got {arr.dtype} {arr.shape}")
    if arr.shape[2] == 4 and bool((arr[..., 3] == 255).all()):
        arr = arr[..., :3]
    arr = np.ascontiguousarray(arr)
    # Pillow infers RGB/RGBA from the array shape (the mode argument is deprecated).
    image = Image.fromarray(arr)

    if optimize and _oxipng is None and not _oxipng_unavailable_logged:
        _oxipng_unavailable_logged = True
        logger.warning("PNG optimization via oxipng is enabled but oxipng is not available; "
                       "using the Pillow encoder.")

    if optimize and _oxipng is not None:
        try:
            quick = io.BytesIO()
            # zlib level only affects speed here: oxipng recompresses anyway.
            image.save(quick, format="PNG", dpi=(dpi, dpi), compress_level=1)
            optimized = bytes(_oxipng.optimize_from_memory(
                quick.getvalue(), level=_PNG_OXIPNG_LEVEL))
            if not optimized.startswith(_PNG_SIGNATURE):
                raise RuntimeError("oxipng returned a non-PNG result")
            return optimized
        except Exception:
            logger.debug("oxipng failed; using the Pillow encoder", exc_info=True)

    out = io.BytesIO()
    image.save(out, format="PNG", dpi=(dpi, dpi), compress_level=9)
    return out.getvalue()


def write_png_atomic(path: Path, png: bytes) -> None:
    """Write next to the target and rename, so a failure never leaves a torn PNG."""
    tmp = path.with_name(path.name + ".part")
    try:
        with open(tmp, "wb") as fh:
            fh.write(png)
        os.replace(tmp, path)
    except BaseException:
        try:
            tmp.unlink()
        except OSError:
            pass
        raise


def run_png_encoder_info(args) -> int:
    """--png-encoder-info: report which encoder this build really uses.

    Prints "oxipng" and returns 0 only if the native oxipng module loads AND
    actually optimizes a PNG; otherwise prints "pillow-fallback" and returns 3.
    build_all.cmd runs this on the packaged AW.exe, because a PyInstaller build
    that misses the native module would otherwise silently fall back to Pillow
    (valid PNGs, but about twice the size).
    """
    try:
        if _oxipng is None:
            raise RuntimeError("oxipng module not importable")
        probe = io.BytesIO()
        from PIL import Image
        Image.fromarray(np.zeros((8, 8, 3), dtype=np.uint8)).save(probe, format="PNG")
        optimized = bytes(_oxipng.optimize_from_memory(probe.getvalue(), level=_PNG_OXIPNG_LEVEL))
        if not optimized.startswith(b"\x89PNG\r\n\x1a\n"):
            raise RuntimeError("oxipng returned a non-PNG result")
        print("oxipng")
        return 0
    except Exception as exc:
        print(f"pillow-fallback ({exc})")
        return 3


def run_text_width_info(args) -> int:
    """--text-width-info: verify the pinned Unicode width engine in this build.

    Reference values measured with wcwidth==0.9.5 (22 Nov 2026).
    rc 0 = wcwidth present and all reference values match;
    rc 3 = wcwidth is not bundled (build error);
    rc 4 = wcwidth present but the check failed (drift or measurement error).
    """
    if not _WCWIDTH_AVAILABLE:
        print("fallback (wcwidth is not bundled)")
        return 3

    # Build the test strings from codepoints so source-file normalization
    # by an editor cannot silently change the probe data.
    titles = {
        "Hindi": "Hindi_" + "".join(map(chr, (
            0x0938, 0x0902, 0x0917, 0x0940, 0x0924, 0x005F,
            0x092A, 0x0930, 0x0940, 0x0915, 0x094D, 0x0937, 0x0923,
        ))),
        "Bengali": "Bengali_" + "".join(map(chr, (
            0x09B8, 0x0999, 0x09CD, 0x0997, 0x09C0, 0x09A4, 0x005F,
            0x09AA, 0x09B0, 0x09C0, 0x0995, 0x09CD, 0x09B7, 0x09BE,
        ))),
        "Thai": "Thai_" + "".join(map(chr, (
            0x0E17, 0x0E14, 0x0E2A, 0x0E2D, 0x0E1A,
            0x0E40, 0x0E2A, 0x0E35, 0x0E22, 0x0E07,
        ))),
    }
    reference = {"Hindi": 17, "Bengali": 18, "Thai": 14}
    family = "\U0001F468\u200d\U0001F469\u200d\U0001F467\u200d\U0001F466"

    try:
        import wcwidth as _wcw
        measured = {key: wcswidth(value) for key, value in titles.items()}
        zwj_width = wcswidth(family)
    except Exception as exc:
        print(f"check-failed ({exc})")
        return 4

    print(
        f"wcwidth {getattr(_wcw, '__version__', 'unknown')}; "
        f"Hindi={measured['Hindi']} Bengali={measured['Bengali']} "
        f"Thai={measured['Thai']} ZWJ={zwj_width}"
    )
    return 0 if measured == reference and zwj_width == 2 else 4


def run_encode_png(args) -> int:
    """--encode-png <width> <height> <out.png> [--optimize-png]: BGRA32 pixels on stdin -> PNG.

    Used by the Real-Time window's Save PNG so it shares encode_png_bytes()
    with the normal export. Nothing is written to stdout.
    """
    try:
        # Optional --optimize-png (the launcher setting) may appear anywhere.
        optimize = "--optimize-png" in args
        args = [a for a in args if a != "--optimize-png"]
        if len(args) != 3:
            raise ValueError("usage: AW.py --encode-png <width> <height> <out.png> [--optimize-png]")
        width, height = int(args[0]), int(args[1])
        if width <= 0 or height <= 0 or width * height > 1 << 28:
            raise ValueError(f"bad dimensions {width}x{height}")
        expected = width * height * 4
        data = sys.stdin.buffer.read(expected + 1)
        if len(data) != expected:
            raise ValueError(f"expected {expected} bytes on stdin, got {len(data)}")
        bgra = np.frombuffer(data, dtype=np.uint8).reshape((height, width, 4))
        rgba = bgra[..., [2, 1, 0, 3]]
        write_png_atomic(Path(args[2]), encode_png_bytes(rgba, optimize=optimize))
        return 0
    except Exception as exc:
        print(f"encode-png failed: {exc}", file=sys.stderr)
        return 1
