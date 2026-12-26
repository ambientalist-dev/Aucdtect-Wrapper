# SPDX-License-Identifier: GPL-3.0-or-later
"""Preview rendering: full-resolution views and axis pixel calibration.

Import only after the Matplotlib backend has been set up (not in light modes).
"""
from __future__ import annotations

import logging
import math
import struct
from pathlib import Path

import matplotlib
import numpy as np
from matplotlib.colors import BoundaryNorm, ListedColormap, Normalize
from matplotlib.transforms import Bbox

from aw_media import _SpectrogramAudioInfo
from aw_plot import (
    _configure_spectrogram_plot,
    _create_spectrogram_canvas,
    _preview_guide_rect,
    _preview_raw_rgba,
    _spectrogram_crop_bbox,
)
from aw_preview_store import SpectrogramPreviewStore
from aw_spectrum import CLIP_DB_MIN, _preview_db_to_indices

logger = logging.getLogger("aucdtect_wrapper")


def _preview_render_full_resolution(
    audio_path: Path,
    audio_info: _SpectrogramAudioInfo,
    store: SpectrogramPreviewStore,
    *,
    request_id: int,
    scale: float,
    expected_total_columns: int,
    reduction: str = "max",
) -> tuple[bytes, np.ndarray]:
    """Re-render from stored STFT frames at a larger native raster size."""
    scale = max(1.0, min(4.0, float(scale)))
    # Keep the complete file time axis while decoding; unprocessed time columns
    # remain at the dB floor in the requested raster.
    duration = float(audio_info.duration_sec)
    view_info = _SpectrogramAudioInfo(
        sample_rate=audio_info.sample_rate,
        total_frames=audio_info.total_frames,
        duration_sec=duration,
        channels=audio_info.channels,
        format_ext=audio_info.format_ext,
        bit_depth=audio_info.bit_depth,
        codec_name=audio_info.codec_name,
        stream_bitrate_kbps=audio_info.stream_bitrate_kbps,
        file_bitrate_kbps=audio_info.file_bitrate_kbps,
        bitrate_basis=audio_info.bitrate_basis,
    )

    fig = None
    db_matrix = None
    try:
        fig, canvas, ax, cax, _ = _create_spectrogram_canvas(scale=scale)
        canvas.draw()
        renderer = canvas.get_renderer()
        target_columns = max(1, int(round(ax.get_window_extent(renderer).width)))
        db_matrix, _ = store.db_view(
            output_columns=target_columns,
            expected_total_columns=expected_total_columns,
            reduction=reduction,
        )
        _ = _configure_spectrogram_plot(
            fig, canvas, ax, cax, audio_path, view_info, db_matrix, CLIP_DB_MIN
        )
        crop = _spectrogram_crop_bbox(fig, canvas, ax, cax, audio_path, margin_scale=scale)
        guide_rect = _preview_guide_rect(ax, crop)
        rgba = _preview_raw_rgba(fig, crop, copy=False)
        height, width = rgba.shape[:2]
        if width * height * 4 > 240 * 1024 * 1024:
            raise ValueError("requested full-resolution preview exceeds the 240 MiB safety limit")

        # The raw RGBA view owns its BytesIO buffer. Release Matplotlib's much
        # larger canvas before creating the BGRA output buffer.
        try:
            fig.clear()
        except Exception:
            logger.debug("Ignored error in _preview_render_full_resolution", exc_info=True)
        fig = None
        _ = None
        canvas = ax = cax = crop = None

        bgra = np.ascontiguousarray(rgba[:, :, [2, 1, 0, 3]])
        rgba = None
        # Type 10: request id, bitmap width/height, rendered scale, exact axes
        # rectangle (x/y/width/height as float32), then BGRA32 pixels. The axes
        # rectangle is measured from this render, not scaled from the base view.
        # Return separate prefix/pixel buffers to avoid another full-frame copy.
        prefix = struct.pack(
            "<IIIf4f",
            int(request_id), width, height, scale,
            guide_rect["x"], guide_rect["y"],
            guide_rect["width"], guide_rect["height"],
        )
        return prefix, bgra
    finally:
        db_matrix = None
        if fig is not None:
            try:
                fig.clear()
            except Exception:
                logger.debug("Ignored error in _preview_render_full_resolution", exc_info=True)
        # Drop every Matplotlib reference to the temporary view before returning.
        _ = None
        canvas = ax = cax = crop = None
        # The rendered view is an in-memory array; only the raw STFT cache remains
        # on disk and is removed when the preview closes.
        try:
            import gc
            gc.collect()
        except Exception:
            logger.debug("Ignored error in _preview_render_full_resolution", exc_info=True)


def _preview_sentinel_cmap(count: int):
    """Create a deterministic unique RGB colour for each integer sentinel value."""
    values = np.arange(1, count + 1, dtype=np.uint32)
    colors = np.empty((count, 4), dtype=np.float64)
    colors[:, 0] = (values & 0xFF) / 255.0
    colors[:, 1] = ((values >> 8) & 0xFF) / 255.0
    colors[:, 2] = ((values >> 16) & 0xFF) / 255.0
    colors[:, 3] = 1.0
    cmap = ListedColormap(colors)
    norm = BoundaryNorm(np.arange(count + 1, dtype=np.float64) - 0.5, count)
    return cmap, norm


def _preview_decode_sentinel(raw: np.ndarray, count: int):
    rgb = raw[:, :, 0].astype(np.uint32)
    rgb |= raw[:, :, 1].astype(np.uint32) << 8
    rgb |= raw[:, :, 2].astype(np.uint32) << 16
    decoded = rgb.astype(np.int64) - 1
    valid = (decoded >= 0) & (decoded < count) & (raw[:, :, 3] == 255)
    return decoded, valid


def _trim_isolated_ends(indices: np.ndarray) -> np.ndarray:
    """Drop isolated first/last indices (no adjacent index) from a sorted index array."""
    idx = indices
    while idx.size >= 2 and idx[1] - idx[0] > 1:
        idx = idx[1:]
    while idx.size >= 2 and idx[-1] - idx[-2] > 1:
        idx = idx[:-1]
    return idx


def _preview_search_region(fig, ax, crop: Bbox):
    """Pixel box that limits the sentinel search, as (x0, x1, y0, y1)."""
    dpi = fig.dpi
    # The known axes bbox only limits the search. The actual replaceable rect is
    # discovered from rendered sentinel colours, excluding the overlaid spines.
    crop_left_px = crop.x0 * dpi
    crop_top_px = crop.y1 * dpi
    search_x0 = max(0, int(math.floor(ax.bbox.x0 - crop_left_px)) - 2)
    search_x1 = min(
        int(round((crop.x1 - crop.x0) * dpi)),
        int(math.ceil(ax.bbox.x1 - crop_left_px)) + 2,
    )
    search_y0 = max(0, int(math.floor(crop_top_px - ax.bbox.y1)) - 2)
    search_y1 = min(
        int(round((crop.y1 - crop.y0) * dpi)),
        int(math.ceil(crop_top_px - ax.bbox.y0)) + 2,
    )
    return search_x0, search_x1, search_y0, search_y1


def _preview_locate_plot(valid, region):
    """Bounding box of the valid sentinel pixels inside the search region."""
    search_x0, search_x1, search_y0, search_y1 = region
    region_valid = valid[search_y0:search_y1, search_x0:search_x1]
    ys, xs = np.where(region_valid)
    if len(xs) == 0:
        raise RuntimeError("could not locate the rendered plot area from sentinel pixels")
    rx0, ry0 = int(xs.min()), int(ys.min())
    rx1, ry1 = int(xs.max()) + 1, int(ys.max()) + 1
    plot_rect = {
        "x": search_x0 + rx0,
        "y": search_y0 + ry0,
        "width": rx1 - rx0,
        "height": ry1 - ry0,
    }
    return plot_rect, rx0, ry0, rx1, ry1


def _preview_single_pass_mapping(fig, ax, img, crop: Bbox, region, source_rows: int, source_columns: int):
    """One combined row/column sentinel render; raises RuntimeError if it cannot be decoded."""
    search_x0, search_x1, search_y0, search_y1 = region
    dpi = fig.dpi
    crop_left_px = crop.x0 * dpi
    crop_top_px = crop.y1 * dpi
    pair_count = int(source_rows) * int(source_columns)
    # Encode (row * source_columns + column + 1) into RGB. Zero remains
    # reserved for the black background/spines outside the image. Alpha
    # stays fully opaque, so Agg does not blend or alter the marker bytes.
    row_ids = np.arange(source_rows, dtype=np.uint32)[:, None]
    col_ids = np.arange(source_columns, dtype=np.uint32)[None, :]
    packed = row_ids * np.uint32(source_columns) + col_ids + np.uint32(1)
    sentinel_rgba = np.empty((source_rows, source_columns, 4), dtype=np.uint8)
    sentinel_rgba[:, :, 0] = packed & 0xFF
    sentinel_rgba[:, :, 1] = (packed >> 8) & 0xFF
    sentinel_rgba[:, :, 2] = (packed >> 16) & 0xFF
    sentinel_rgba[:, :, 3] = 255

    img.set_data(sentinel_rgba)
    raw = _preview_raw_rgba(fig, crop)
    decoded, valid = _preview_decode_sentinel(raw, pair_count)

    # Find each edge along the middle of the opposite axis. This avoids
    # treating antialiased spine pixels as marker codes while keeping
    # the exact integer bounds of the rendered image interior.
    sample_x = int(round((ax.bbox.x0 + ax.bbox.x1) * 0.5 - crop_left_px))
    sample_y = int(round(crop_top_px - (ax.bbox.y0 + ax.bbox.y1) * 0.5))
    if not (search_x0 <= sample_x < search_x1 and search_y0 <= sample_y < search_y1):
        raise RuntimeError("plot center is outside the sentinel search region")
    valid_y = np.flatnonzero(valid[search_y0:search_y1, sample_x])
    valid_x = np.flatnonzero(valid[sample_y, search_x0:search_x1])
    if valid_y.size == 0 or valid_x.size == 0:
        raise RuntimeError("could not locate the rendered plot area from sentinel center lines")
    # A combined marker space of ~10^6 values lets an isolated dark antialiased
    # fringe pixel (e.g. the tip of a tick on the centre line) pass as a marker.
    # The image interior is contiguous, so drop isolated pixels at either end.
    valid_y = _trim_isolated_ends(valid_y)
    valid_x = _trim_isolated_ends(valid_x)
    y0, y1 = search_y0 + int(valid_y[0]), search_y0 + int(valid_y[-1]) + 1
    x0, x1 = search_x0 + int(valid_x[0]), search_x0 + int(valid_x[-1]) + 1
    plot_rect = {
        "x": x0,
        "y": y0,
        "width": x1 - x0,
        "height": y1 - y0,
    }
    region_decoded = decoded[y0:y1, x0:x1]
    region_valid = valid[y0:y1, x0:x1]
    # A thin antialiased axis/grid mark can cross a center scanline.
    # Each row carries the same row ID across X, and each column carries
    # the same column ID across Y, so the median of valid pixels recovers
    # the exact ID without another render.
    row_map = np.empty(y1 - y0, dtype=np.int32)
    for py in range(y1 - y0):
        values = region_decoded[py, region_valid[py]]
        if values.size == 0:
            raise RuntimeError("row/column sentinel was obscured across a plot row")
        row_map[py] = int(np.median(values // source_columns))

    col_map = np.empty(x1 - x0, dtype=np.int32)
    for px in range(x1 - x0):
        values = region_decoded[region_valid[:, px], px]
        if values.size == 0:
            raise RuntimeError("row/column sentinel was obscured across a plot column")
        col_map[px] = int(np.median(values % source_columns))
    if (np.any(row_map < 0) or np.any(row_map >= source_rows)
            or np.any(col_map < 0) or np.any(col_map >= source_columns)):
        raise RuntimeError("combined row/column sentinel decoded outside source bounds")
    return plot_rect, row_map, col_map


def _preview_two_pass_mapping(fig, img, crop: Bbox, region, source_rows: int, source_columns: int):
    """Separate row and column sentinel renders."""
    search_x0, _search_x1, search_y0, _search_y1 = region

    def draw_sentinel(test_values, count):
        sentinel_cmap, sentinel_norm = _preview_sentinel_cmap(count)
        img.set_data(test_values)
        img.set_cmap(sentinel_cmap)
        img.set_norm(sentinel_norm)
        raw = _preview_raw_rgba(fig, crop)
        decoded, valid = _preview_decode_sentinel(raw, count)
        plot_rect, rx0, ry0, rx1, ry1 = _preview_locate_plot(valid, region)
        return decoded, plot_rect, rx0, ry0, rx1, ry1

    row_test = np.broadcast_to(
        np.arange(source_rows, dtype=np.int32)[:, None],
        (source_rows, max(1, min(source_columns, 4))),
    ).copy()
    decoded_rows, plot_rect, rx0, ry0, rx1, ry1 = draw_sentinel(
        row_test, source_rows
    )
    plot_w = rx1 - rx0
    plot_h = ry1 - ry0
    sample_x = search_x0 + rx0 + plot_w // 2
    row_map = np.empty(plot_h, dtype=np.int32)
    for py in range(plot_h):
        value = int(decoded_rows[search_y0 + ry0 + py, sample_x])
        if value < 0 or value >= source_rows:
            raise RuntimeError("row sentinel was obscured inside the plot interior")
        row_map[py] = value

    col_test = np.broadcast_to(
        np.arange(source_columns, dtype=np.int32)[None, :],
        (source_rows, source_columns),
    ).copy()
    decoded_cols, rect2, cx0, cy0, cx1, cy1 = draw_sentinel(
        col_test, source_columns
    )
    if rect2 != plot_rect:
        raise RuntimeError(
            f"empirical plot rect changed between sentinels: {plot_rect} vs {rect2}"
        )
    col_map = np.empty(plot_w, dtype=np.int32)
    sample_y = search_y0 + ry0 + plot_h // 2
    for px in range(plot_w):
        value = int(decoded_cols[sample_y, search_x0 + rx0 + px])
        if value < 0 or value >= source_columns:
            raise RuntimeError("column sentinel was obscured inside the plot interior")
        col_map[px] = value
    return plot_rect, row_map, col_map


def _preview_empirical_plot_mapping(
    fig,
    canvas,
    ax,
    img,
    cbar,
    crop: Bbox,
    source_rows: int,
    source_columns: int,
):
    """Recover exact plot bounds and both nearest-neighbour maps in one render.

    For ordinary preview dimensions, one RGBA sentinel stores the combined
    (row, column) index in its RGB channels. This replaces the previous two
    separate scalar sentinel renders. Larger row counts use the
    two-pass path because RGB resampling can alias marker values when the image
    is reduced too aggressively in the vertical direction.
    """
    original_data = np.asarray(img.get_array()).copy()
    original_cmap = img.get_cmap()
    original_norm = img.norm
    region = _preview_search_region(fig, ax, crop)

    try:
        # Sentinel passes inspect only the image axes. Hiding the colorbar avoids
        # rebuilding its ticks while the image temporarily contains marker data.
        cbar.ax.set_visible(False)

        mapping = None
        if source_rows <= 2049 and int(source_rows) * int(source_columns) < 0xFFFFFF:
            try:
                mapping = _preview_single_pass_mapping(
                    fig, ax, img, crop, region, source_rows, source_columns)
            except RuntimeError as exc:
                # Never turn a faster-path failure into a failed preview: fall back to the
                # two-pass sentinel method below.
                logger.warning("single-pass sentinel mapping failed (%s); using two-pass mapping", exc)
        if mapping is None:
            # Two-pass method: used when the dimensions do not fit in the
            # 24-bit combined marker, or when the single pass failed.
            mapping = _preview_two_pass_mapping(fig, img, crop, region, source_rows, source_columns)
        plot_rect, row_map, col_map = mapping

        if np.any(np.diff(row_map) > 0):
            raise RuntimeError("empirical row map is not top-to-bottom monotonic")
        if np.any(np.diff(col_map) < 0):
            raise RuntimeError("empirical column map is not left-to-right monotonic")
        return plot_rect, row_map, col_map
    finally:
        img.set_data(original_data)
        img.set_cmap(original_cmap)
        img.set_norm(original_norm)
        cbar.ax.set_visible(True)
        cbar.update_normal(img)


def _preview_build_palette():
    cmap = matplotlib.colormaps["magma"]
    rgba = np.asarray(cmap(np.arange(256), bytes=True), dtype=np.uint8)
    palette_bgra = np.ascontiguousarray(rgba[:, [2, 1, 0, 3]])
    return cmap, rgba, palette_bgra


def _preview_verify_lut_mapping(cmap, palette_rgba, db_floor: float) -> None:
    rng = np.random.default_rng(0xA57EC)
    probes = np.concatenate((
        np.array([db_floor, db_floor / 2.0, -1.0, -0.5, -1e-6, 0.0], dtype=np.float32),
        rng.uniform(db_floor, 0.0, size=8192).astype(np.float32),
    ))
    expected = np.asarray(cmap(Normalize(vmin=db_floor, vmax=0.0)(probes), bytes=True), dtype=np.uint8)
    actual = palette_rgba[_preview_db_to_indices(probes, db_floor)]
    if not np.array_equal(actual, expected):
        mismatch = int(np.count_nonzero(np.any(actual != expected, axis=1)))
        raise RuntimeError(f"dB-to-LUT mapping does not match Matplotlib ({mismatch} probe values differ)")


def _preview_final_edge_payload(fig, img, crop, final_db, plot_rect, sequence):
    """Render once at EOF and return the 1-px antialiased plot rim as BGRA."""
    # The canonical plot already has the same magma cmap and fixed dB norm
    # (CLIP_DB_MIN..0) from _configure_spectrogram_plot(). Only its image data
    # changes at EOF. Re-setting the cmap/norm and notifying the colorbar here
    # is redundant: the colorbar scale is fixed and does not depend on the data.
    img.set_data(final_db)
    # _preview_raw_rgba() uses Figure.savefig(format="raw"), which performs
    # the required Agg render itself, so no canvas.draw() is needed here.
    final_rgba = _preview_raw_rgba(fig, crop)

    x, y = plot_rect["x"], plot_rect["y"]
    w, h = plot_rect["width"], plot_rect["height"]
    if x < 1 or y < 1 or x + w >= final_rgba.shape[1] or y + h >= final_rgba.shape[0]:
        raise RuntimeError("plot perimeter is outside the final rendered background")

    top = final_rgba[y - 1, x - 1:x + w + 1]
    bottom = final_rgba[y + h, x - 1:x + w + 1]
    left = final_rgba[y:y + h, x - 1]
    right = final_rgba[y:y + h, x + w]
    ring_rgba = np.concatenate((top, bottom, left, right), axis=0)
    ring_bgra = np.ascontiguousarray(ring_rgba[:, [2, 1, 0, 3]])
    return struct.pack("<I", int(sequence)) + ring_bgra.tobytes()
