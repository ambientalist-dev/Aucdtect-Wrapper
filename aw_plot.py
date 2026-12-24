# SPDX-License-Identifier: GPL-3.0-or-later
"""Matplotlib canvas, decoration and cropping shared by PNG export and preview.

Import only after the Matplotlib backend has been set up (not in light modes).
"""
from __future__ import annotations

import io
import logging
import math
from pathlib import Path

import matplotlib.ticker as ticker
import numpy as np
from matplotlib.backends.backend_agg import FigureCanvasAgg
from matplotlib.figure import Figure
from matplotlib.transforms import Bbox
from mpl_toolkits.axes_grid1 import make_axes_locatable

from aw_config import (
    SC_CROP_BOTTOM_PX,
    SC_CROP_LEFT_PX,
    SC_CROP_RIGHT_PX,
    SC_CROP_TOP_PX,
    SC_MAX_YTICKS,
)
from aw_media import _SpectrogramAudioInfo

logger = logging.getLogger("aucdtect_wrapper")

# Set by register_unifont(); adds Unifont to the title font fallback chain.
UNIFONT_AVAILABLE = False


def register_unifont(path: Path) -> None:
    """Register the optional unifont.otf shipped next to the program."""
    global UNIFONT_AVAILABLE
    try:
        if path.exists():
            import matplotlib.font_manager as _fm
            _fm.fontManager.addfont(str(path))
            UNIFONT_AVAILABLE = True
    except Exception:
        UNIFONT_AVAILABLE = False


def _create_spectrogram_canvas(scale: float = 1.0):
    """Create the same Matplotlib canvas and measured plot area used by PNG and preview."""
    # Keep this setup identical for both paths: the colorbar cax is carved out
    # before measuring so it cannot shrink the plot after visual_columns is known.
    scale = max(1.0, float(scale))
    # Increase render DPI rather than figure inches so the crop, plot, axes,
    # labels, and colorbar all scale by the same exact factor.
    fig = Figure(figsize=(20, 11), dpi=100 * scale, facecolor="black")
    canvas = FigureCanvasAgg(fig)
    ax = fig.add_subplot(111)
    ax.set_facecolor("black")

    divider = make_axes_locatable(ax)
    cax = divider.append_axes("right", size="3%", pad=0.15)

    canvas.draw()
    renderer = canvas.get_renderer()
    visual_columns = max(
        1,
        int(round(ax.get_window_extent(renderer).width)),
    )
    return fig, canvas, ax, cax, visual_columns


def _configure_spectrogram_plot(
    fig,
    canvas,
    ax,
    cax,
    src: Path,
    audio_info: _SpectrogramAudioInfo,
    S_db: np.ndarray,
    db_floor: float,
):
    """Apply the canonical PNG/preview plot decoration to an already measured canvas."""
    sr = audio_info.sample_rate
    duration_sec = audio_info.duration_sec
    channels = audio_info.channels
    fmt_ext = audio_info.format_ext
    bit_depth = audio_info.bit_depth

    img = ax.imshow(
        S_db,
        origin="lower",
        aspect="auto",
        cmap="magma",
        vmin=db_floor,
        vmax=0.0,
        extent=[0, duration_sec, 0, sr / 2],
        interpolation="nearest",
        resample=False,
        rasterized=True,
    )

    ax.margins(0)
    ax.set_xlim(0, duration_sec)
    ax.set_ylim(0, sr / 2)

    grid_step = 2000 if sr <= 48000 else 4000
    # DSD decodes at 352.8 kHz and up: widen the step so labels stay readable.
    while (sr / 2) / grid_step > SC_MAX_YTICKS:
        grid_step *= 2
    ax.set_yticks(np.arange(0, sr / 2 + 1, grid_step))
    ax.yaxis.set_major_formatter(
        ticker.FuncFormatter(
            lambda v, _: f"{int(v / 1000)} kHz" if v > 0 else "0"
        )
    )

    # X-axis ticks and time formatter work in real seconds (duration_sec).
    def _format_time(x, _):
        total = int(round(x))
        hours, rem = divmod(total, 3600)
        minutes, seconds = divmod(rem, 60)
        if hours > 0:
            return f"{hours:02d}:{minutes:02d}:{seconds:02d}"
        return f"{minutes:02d}:{seconds:02d}"

    ax.xaxis.set_major_formatter(ticker.FuncFormatter(_format_time))
    ax.xaxis.set_minor_locator(ticker.NullLocator())

    if duration_sec <= 10:
        ax.xaxis.set_major_locator(ticker.MultipleLocator(2))
    elif duration_sec <= 30:
        ax.xaxis.set_major_locator(ticker.MultipleLocator(5))
    elif duration_sec <= 120:
        ax.xaxis.set_major_locator(ticker.MultipleLocator(10))
    elif duration_sec <= 300:
        ax.xaxis.set_major_locator(ticker.MultipleLocator(30))
    elif duration_sec <= 600:
        ax.xaxis.set_major_locator(ticker.MultipleLocator(60))
    elif duration_sec <= 1800:
        ax.xaxis.set_major_locator(ticker.MultipleLocator(120))
        ax.xaxis.set_minor_locator(ticker.MultipleLocator(60))
    elif duration_sec <= 3600:
        ax.xaxis.set_major_locator(ticker.MultipleLocator(300))
    else:
        ax.xaxis.set_major_locator(ticker.MultipleLocator(600))

    ax.tick_params(
        axis="x",
        which="major",
        colors="white",
        direction="out",
        length=6,
        labelsize=10,
    )

    ax.tick_params(
        axis="x",
        which="minor",
        colors="white",
        direction="out",
        length=3,
    )

    ax.tick_params(
        axis="y",
        which="major",
        colors="white",
        direction="out",
        length=6,
        labelsize=10,
    )

    for spine in ax.spines.values():
        spine.set_visible(True)
        spine.set_color("white")
        spine.set_linewidth(1.0)
        spine.set_zorder(100)

    # Match Real-Time Preview: use Matplotlib's plain ScalarFormatter (0, −20, …, −120),
    # without a forced plus sign or repeated dB suffix on every tick.
    cbar = fig.colorbar(img, cax=cax)
    cbar.ax.tick_params(colors="white", labelsize=10)
    cbar.outline.set_edgecolor("white")
    cbar.outline.set_linewidth(1.0)
    cbar.outline.set_zorder(100)

    _dur_total = int(duration_sec)
    _dur_h, _dur_rem = divmod(_dur_total, 3600)
    mm, ss = divmod(_dur_rem, 60)

    _title_font_chain = [
        "Segoe UI",
        "Segoe UI Symbol",
        "Segoe UI Historic",
        "Malgun Gothic",
        "Yu Gothic",
        "SimSun",
    ]
    if UNIFONT_AVAILABLE:
        _title_font_chain.append("Unifont")
    _title_font_chain.append("sans-serif")

    if _dur_h > 0:
        _dur_str = f"{_dur_h:02d}:{mm:02d}:{ss:02d}"
    else:
        _dur_str = f"{mm:02d}:{ss:02d}"

    # No repeats in the caption: "MP3 | MP3" collapses to "MP3".
    _fmt_parts = [fmt_ext]
    if bit_depth and bit_depth.upper() != fmt_ext.upper():
        _fmt_parts.append(bit_depth)

    ax.set_title(
        f"{src.name}\n"
        f"{' | '.join(_fmt_parts)} | {sr/1000:.1f} kHz | "
        f"{channels} ch | {_dur_str}",
        color="white",
        fontsize=11,
        pad=16,
        loc="left",
        fontfamily=_title_font_chain,
        linespacing=1.4,
    )
    return img, cbar


def _spectrogram_crop_bbox(fig, canvas, ax, cax, src: Path, margin_scale: float = 1.0):
    """Return the canonical PNG crop box, optionally scaling margins for hi-res preview."""
    dpi = fig.dpi
    margin_scale = max(1.0, float(margin_scale))
    crop_left = math.floor(ax.bbox.x0) - int(round(SC_CROP_LEFT_PX * margin_scale))
    crop_right = math.ceil(cax.bbox.x1) + int(round(SC_CROP_RIGHT_PX * margin_scale))
    crop_bottom = math.floor(ax.bbox.y0) - int(round(SC_CROP_BOTTOM_PX * margin_scale))
    crop_top = math.ceil(ax.bbox.y1) + int(round(SC_CROP_TOP_PX * margin_scale))
    # Grow the crop only if something does not fit (e.g. a very long
    # file name in the title), so nothing is ever cut off.
    try:
        need = fig.get_tightbbox(canvas.get_renderer())
        crop_left = min(crop_left, math.floor((need.x0 - 0.2) * dpi))
        crop_bottom = min(crop_bottom, math.floor((need.y0 - 0.2) * dpi))
        crop_right = max(crop_right, math.ceil((need.x1 + 0.2) * dpi))
        # Top uses a smaller margin (0.1 in) than the other sides: the
        # fixed value above already leaves ~20 px, and a larger check
        # would grow the top whenever a font has taller line metrics.
        crop_top = max(crop_top, math.ceil((need.y1 + 0.1) * dpi))
    except Exception as e:
        logger.debug("spectrogram %s: tight bbox check failed: %s", src.name, e)
    # +0.5 px: the canvas size is truncated to whole pixels.
    return Bbox.from_extents(
        crop_left / dpi, crop_bottom / dpi,
        (crop_right + 0.5) / dpi, (crop_top + 0.5) / dpi,
    )


def _preview_raw_rgba(fig, crop: Bbox, *, copy: bool = True) -> np.ndarray:
    """Render the cropped figure directly to a raw RGBA buffer (never an image file)."""
    buf = io.BytesIO()
    fig.savefig(
        buf,
        format="raw",
        dpi=fig.dpi,
        facecolor="black",
        bbox_inches=crop,
    )
    # getbuffer() avoids an additional full-frame bytes copy. The returned
    # ndarray retains this memoryview as its base when copy=False.
    raw = buf.getbuffer()
    expected_w = (crop.x1 - crop.x0) * fig.dpi
    expected_h = (crop.y1 - crop.y0) * fig.dpi
    width = None
    height = None
    # Agg rounds the half-pixel crop bounds to its final integer raster size.
    candidates = sorted({
        max(1, int(round(expected_w))),
        max(1, int(math.floor(expected_w))),
        max(1, int(math.ceil(expected_w))),
    })
    for candidate in candidates:
        if len(raw) % (candidate * 4) == 0:
            possible_h = len(raw) // (candidate * 4)
            if abs(possible_h - expected_h) <= 1.1:
                width, height = candidate, possible_h
                break
    if width is None or height is None:
        raise RuntimeError(
            f"unexpected raw RGBA buffer size {len(raw)} bytes for crop "
            f"{expected_w:.2f}x{expected_h:.2f} px"
        )
    rgba = np.frombuffer(raw, dtype=np.uint8).reshape((height, width, 4))
    return rgba.copy() if copy else rgba


def _preview_guide_rect(ax, crop: Bbox) -> dict[str, float]:
    """Return the exact Matplotlib data-axes rectangle in cropped-image pixels.

    Unlike the integer sentinel rectangle used for indexed-frame writes, this
    keeps the subpixel axes bounds. Frequency guides are data-coordinate
    overlays, so their position must follow Matplotlib's transform rather than
    an integer plot rectangle scaled from the original preview.
    """
    dpi = float(ax.figure.dpi)
    return {
        "x": float(ax.bbox.x0 - crop.x0 * dpi),
        "y": float(crop.y1 * dpi - ax.bbox.y1),
        "width": float(ax.bbox.width),
        "height": float(ax.bbox.height),
    }
