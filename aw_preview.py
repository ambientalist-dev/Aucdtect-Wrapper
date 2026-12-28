# SPDX-License-Identifier: GPL-3.0-or-later
"""Real-Time preview: AWSP protocol, control commands and the main loop.

Import only after the Matplotlib backend has been set up (not in light modes).
The decoder and the file probes stay in AW.py and are passed in as arguments.
"""
from __future__ import annotations

import dataclasses
import errno
import json
import logging
import os
import queue
import struct
import sys
import threading
import time
from pathlib import Path

import numpy as np

from aw_cleanup import cleanup_stale_mpl_dirs, cleanup_stale_preview_stores
from aw_config import (
    PACKET_PROBE_DEADLINE_SECONDS,
    PACKET_PROBE_WAIT_SECONDS,
    PREVIEW_CHUNK_SAMPLES,
    PREVIEW_FRAME_INTERVAL_SECONDS,
    PREVIEW_PROTOCOL_MAGIC,
    PREVIEW_PROTOCOL_VERSION,
)
from aw_plot import (
    _configure_spectrogram_plot,
    _create_spectrogram_canvas,
    _preview_guide_rect,
    _preview_raw_rgba,
    _spectrogram_crop_bbox,
)
from aw_preview_render import (
    _preview_build_palette,
    _preview_empirical_plot_mapping,
    _preview_final_edge_payload,
    _preview_render_full_resolution,
    _preview_verify_lut_mapping,
)
from aw_preview_store import SpectrogramPreviewStore
from aw_spectrum import (
    CLIP_DB_MIN,
    FFT_N,
    HOP,
    SpectrogramAccumulator,
    _preview_make_frame_pixels,
)

logger = logging.getLogger("aucdtect_wrapper")

PREVIEW_MESSAGE_HEADER = struct.Struct("<4sBBHI")


class _PreviewPipeClosed(Exception):
    """The preview reader closed stdout; stop without leaving FFmpeg running."""


def _preview_write_all(stream, data) -> None:
    """Write a complete buffer to an unbuffered pipe, handling partial writes."""
    view = memoryview(data).cast("B")
    offset = 0
    while offset < len(view):
        written = stream.write(view[offset:])
        if written is None or written <= 0:
            raise OSError("binary preview pipe accepted no bytes")
        offset += written


def _preview_send_message_parts(stream, message_type: int, payload_parts) -> None:
    """Send one AWSP v6 message from multiple contiguous buffers without joining them."""
    views = []
    payload_length = 0
    for part in payload_parts:
        view = memoryview(part).cast("B")
        if view.nbytes:
            views.append(view)
            payload_length += view.nbytes
    header = PREVIEW_MESSAGE_HEADER.pack(
        PREVIEW_PROTOCOL_MAGIC,
        PREVIEW_PROTOCOL_VERSION,
        int(message_type),
        0,
        payload_length,
    )
    try:
        _preview_write_all(stream, header)
        for view in views:
            _preview_write_all(stream, view)
    except (BrokenPipeError, OSError, ValueError) as exc:
        raise _PreviewPipeClosed from exc


def _preview_send_message(stream, message_type: int, payload: bytes = b"") -> None:
    _preview_send_message_parts(stream, message_type, (payload,))


# ------------------------------------------------------------------
# Real-Time preview: control commands and main loop
# ------------------------------------------------------------------

def _preview_read_control_commands(control_queue, closed_event, input_fd=0):
    """Read ASCII viewport commands from the raw stdin pipe."""
    pending = bytearray()
    try:
        while True:
            chunk = os.read(input_fd, 256)
            if not chunk:
                return
            pending.extend(chunk)
            while True:
                newline = pending.find(b"\n")
                if newline < 0:
                    break
                raw = bytes(pending[:newline]).strip()
                del pending[:newline + 1]
                command = raw.decode("ascii", errors="ignore").strip()
                upper = command.upper()
                if upper.startswith("VIEW="):
                    try:
                        parts = command[5:].split(",")
                        if len(parts) == 2:
                            request_id = int(parts[0])
                            scale = float(parts[1])
                            if request_id >= 0 and 1.0 < scale <= 4.0:
                                control_queue.put(("view", request_id, scale))
                    except (ValueError, OverflowError):
                        pass
                elif upper in ("AVG=0", "AVG=1"):
                    control_queue.put(("average", upper.endswith("=1")))
            if len(pending) > 512:
                pending.clear()
    except (OSError, ValueError):
        return
    finally:
        closed_event.set()


def _preview_drain_control_commands(control_queue):
    """Return the latest viewport request and Average-mode toggle, if any."""
    latest_view = None
    latest_average_mode = None
    while True:
        try:
            item = control_queue.get_nowait()
        except queue.Empty:
            break
        if isinstance(item, tuple) and len(item) == 3 and item[0] == "view":
            latest_view = (int(item[1]), float(item[2]))
        elif isinstance(item, tuple) and len(item) == 2 and item[0] == "average":
            latest_average_mode = bool(item[1])
    return latest_view, latest_average_mode


class _PreviewRender:
    """The base figure, its pixel maps and the palette of one preview."""

    fig = canvas = ax = cax = img = cbar = crop = None
    visual_columns = source_columns = raw_source_rows = 0
    plot_rect = row_map = col_map = final_col_map = None
    background_bgra = palette_bgra = None
    background_width = background_height = 0

    def release_figure(self) -> None:
        """Drop the base figure; full-resolution zoom renders its own."""
        try:
            if self.fig is not None:
                self.fig.clear()
        except Exception:
            logger.debug("Ignored error in _run_spectro_preview", exc_info=True)
        self.fig = self.canvas = self.ax = self.cax = self.img = self.cbar = self.crop = None


class _PreviewSession:
    """Everything the stages of one preview job share."""

    def __init__(self, stream, audio_path: Path, reduction: str):
        self.stream = stream
        self.audio_path = audio_path
        self.audio_info = None
        self.total_columns = 0
        self.render = _PreviewRender()
        self.preview_store = None
        self.accumulator = None
        self.sequence = 0
        self.control_queue = queue.Queue()
        self.control_closed = threading.Event()
        self.has_control_pipe = False
        self.active_view_request = None
        self.initial_reduction = "mean" if str(reduction).lower() in ("mean", "average") else "max"
        self.reset_average()
        self.zoom_unavailable_notified = False

    def send(self, message_type: int, payload: bytes = b"") -> None:
        _preview_send_message(self.stream, message_type, payload)

    def send_parts(self, message_type: int, payload_parts) -> None:
        _preview_send_message_parts(self.stream, message_type, payload_parts)

    def set_average(self, enabled: bool) -> None:
        self.average_mode_enabled = enabled
        self.active_reduction = "mean" if enabled else "max"

    def reset_average(self) -> None:
        """Back to the reduction the accumulator was started with."""
        self.average_mode_enabled = self.initial_reduction == "mean"
        self.active_reduction = self.initial_reduction

    def take_controls(self):
        """Drain the queued commands; a new viewport request becomes the active one."""
        view_request, average_request = _preview_drain_control_commands(self.control_queue)
        if view_request is not None:
            self.active_view_request = view_request
        return view_request, average_request

    def disable_zoom(self, reason: str) -> None:
        """Drop the optional raw cache but keep the ordinary live preview running."""
        if self.accumulator is not None:
            self.accumulator.full_resolution_store = None
        if self.preview_store is not None:
            try:
                self.preview_store.close()
            except Exception:
                logger.debug("Ignored error in disable_preview_zoom", exc_info=True)
            self.preview_store = None
        self.active_view_request = None
        # Average mode and native zoom both depend on the same raw STFT cache.
        # Without that cache, retain the accumulator's initial reduction; it
        # cannot be changed retroactively from its already-rendered columns.
        self.reset_average()
        if not self.zoom_unavailable_notified:
            detail = (reason or "temporary storage is unavailable").strip()
            logger.warning(
                "full-resolution preview zoom disabled for %s: %s",
                self.audio_path,
                detail,
            )
            self.send(12, detail.encode("utf-8", errors="replace")[:4096])
            self.zoom_unavailable_notified = True

    def disable_zoom_if_store_failed(self) -> None:
        if self.preview_store is not None and not self.preview_store.available:
            self.disable_zoom(self.preview_store.failure_reason)

    def send_view(self) -> bool:
        """Render and send the active viewport; False if zoom had to be disabled."""
        view_id, view_scale = self.active_view_request
        self.send(11, struct.pack("<If", int(view_id), float(view_scale)))
        try:
            view_prefix, view_pixels = _preview_render_full_resolution(
                self.audio_path, self.audio_info, self.preview_store,
                request_id=view_id, scale=view_scale,
                expected_total_columns=max(1, self.total_columns),
                reduction=self.active_reduction,
            )
        except (OSError, MemoryError) as exc:
            self.disable_zoom(str(exc))
            return False
        self.send_parts(10, (view_prefix, view_pixels))
        return True

    def stored_db(self):
        """The dB matrix of the active reduction, rebuilt from the raw STFT store."""
        final_db, _db_owners = self.preview_store.db_view(
            output_columns=self.render.source_columns,
            expected_total_columns=max(1, self.total_columns),
            reduction=self.active_reduction,
        )
        return final_db


def _preview_start_control_reader(session: _PreviewSession) -> None:
    # The launcher redirects stdin to a control pipe. Do not consume an
    # interactive user's console input when preview is run manually.
    try:
        session.has_control_pipe = not os.isatty(0)
    except OSError:
        session.has_control_pipe = False
    if session.has_control_pipe:
        threading.Thread(
            target=_preview_read_control_commands,
            args=(session.control_queue, session.control_closed, 0),
            name="spectrogram-preview-control",
            daemon=True,
        ).start()


def _preview_start_packet_probe(audio_path: Path, audio_info, probe_packet_stats):
    """(thread, result, start time) of the packet bitrate pass, or None if not needed.

    The packet pass (FLAC, Vorbis and streams without bit_rate) reads every
    audio packet of the file. Run it beside the canvas/sentinel renders.
    It is optional metadata: neither a failure nor a timeout may stop the
    preview or leave a nominal Vorbis header rate looking measured.
    """
    if audio_info.bitrate_basis == "pcm" or not (
        audio_info.stream_bitrate_kbps is None
        or audio_info.codec_name.lower() == "vorbis"
    ):
        return None
    packet_result = {}
    packet_duration = float(audio_info.duration_sec)
    packet_started = time.monotonic()

    def _measure_packet_bitrate():
        try:
            packet_result["stats"] = probe_packet_stats(
                audio_path,
                packet_duration,
                timeout_sec=PACKET_PROBE_WAIT_SECONDS,
            )
        except Exception as exc:
            packet_result["error"] = exc

    packet_thread = threading.Thread(
        target=_measure_packet_bitrate,
        name="preview-packet-bitrate",
        daemon=True,
    )
    packet_thread.start()
    return packet_thread, packet_result, packet_started


def _preview_finish_packet_probe(audio_path: Path, audio_info, probe):
    """audio_info with the measured bitrate, or with the fallback if there is none."""
    packet_thread, packet_result, packet_started = probe
    packet_join_budget = max(
        0.0,
        PACKET_PROBE_DEADLINE_SECONDS - (time.monotonic() - packet_started),
    )
    packet_thread.join(packet_join_budget)
    stats = None
    fallback_detail = None
    if packet_thread.is_alive():
        # run_cmd(timeout=...) already killed FFprobe; this is a rare
        # scheduling tail. Do not hold the preview any longer.
        fallback_detail = (
            "worker still running after %.0fs" % packet_join_budget
        )
    elif "error" in packet_result:
        fallback_detail = "probe raised: %s" % packet_result["error"]
    else:
        stats = packet_result.get("stats")
    rate = stats[1] if stats is not None else None
    if rate is not None:
        return dataclasses.replace(
            audio_info,
            stream_bitrate_kbps=rate,
            bitrate_basis="packets",
        )
    # run_cmd() normally reports missing ffprobe / non-zero exit /
    # timeout as (None, None), not as a Python exception. Log the
    # fallback here as well, so every unavailable measurement is
    # visible in AW_debug.log, regardless of how it failed.
    if fallback_detail is None:
        fallback_detail = "ffprobe returned no packet bitrate"
    logger.warning(
        "preview packet bitrate unavailable for %s (%s); "
        "using fallback bitrate",
        audio_path, fallback_detail,
    )
    if audio_info.codec_name.lower() == "vorbis":
        audio_info = dataclasses.replace(
            audio_info,
            stream_bitrate_kbps=None,
            bitrate_basis="file",
        )
    return audio_info


def _preview_build_render(session: _PreviewSession) -> None:
    """Draw the base figure and derive the pixel maps, background and palette."""
    render = session.render
    total_columns = session.total_columns
    # One empirical map is sufficient: the preview and final image use
    # the same full-resolution FFT rows.
    (render.fig, render.canvas, render.ax, render.cax,
     render.visual_columns) = _create_spectrogram_canvas()
    visual_columns = render.visual_columns
    render.source_columns = max(1, min(total_columns, visual_columns)) if total_columns <= visual_columns else visual_columns
    initial_db = np.full((FFT_N // 2 + 1, render.source_columns), CLIP_DB_MIN, dtype=np.float32)
    render.img, render.cbar = _configure_spectrogram_plot(
        render.fig, render.canvas, render.ax, render.cax,
        session.audio_path, session.audio_info, initial_db, CLIP_DB_MIN
    )
    render.crop = _spectrogram_crop_bbox(
        render.fig, render.canvas, render.ax, render.cax, session.audio_path)
    render.raw_source_rows = FFT_N // 2 + 1
    render.plot_rect, render.row_map, render.col_map = _preview_empirical_plot_mapping(
        render.fig, render.canvas, render.ax, render.img, render.cbar, render.crop,
        render.raw_source_rows,
        render.source_columns,
    )
    plot_rect = render.plot_rect
    if plot_rect["width"] != len(render.col_map) or plot_rect["height"] != len(render.row_map):
        raise RuntimeError("empirical plot map dimensions do not match the plot rectangle")

    # Reuse the same figure for the background. _preview_empirical_plot_mapping
    # restores the original data/cmap/norm; savefig performs the necessary draw.
    background_rgba = _preview_raw_rgba(render.fig, render.crop)
    bg_h, bg_w = background_rgba.shape[:2]
    x0, y0 = plot_rect["x"], plot_rect["y"]
    pw, ph = plot_rect["width"], plot_rect["height"]
    if x0 < 0 or y0 < 0 or x0 + pw > bg_w or y0 + ph > bg_h:
        raise RuntimeError(f"plot rect is outside background bitmap: {plot_rect}, background={bg_w}x{bg_h}")
    background_rgba[y0:y0 + ph, x0:x0 + pw, :3] = 0
    background_rgba[y0:y0 + ph, x0:x0 + pw, 3] = 255
    render.background_bgra = np.ascontiguousarray(background_rgba[:, :, [2, 1, 0, 3]])
    render.background_width, render.background_height = bg_w, bg_h

    cmap, palette_rgba, render.palette_bgra = _preview_build_palette()
    _preview_verify_lut_mapping(cmap, palette_rgba, CLIP_DB_MIN)


def _preview_create_store(total_columns: int):
    """(zoom cache, "") or (None, why there is no cache)."""
    def _make_preview_store():
        return SpectrogramPreviewStore(
            expected_frames=max(1, total_columns),
            n_bins=FFT_N // 2 + 1,
        )

    try:
        return _make_preview_store(), ""
    except (OSError, MemoryError) as exc:
        # Caches left by killed runs can hold exactly the free space this
        # store needs. Reclaim them here (not on the first-frame path) and
        # retry once, so full-resolution zoom is not lost needlessly.
        reclaimed = False
        if isinstance(exc, OSError) and exc.errno == errno.ENOSPC:
            try:
                cleanup_stale_preview_stores()
                cleanup_stale_mpl_dirs()
                reclaimed = True
            except Exception:
                logger.debug("Ignored error in _run_spectro_preview", exc_info=True)
        if reclaimed:
            try:
                return _make_preview_store(), ""
            except (OSError, MemoryError) as exc2:
                return None, str(exc2) or "temporary preview cache could not be created"
        return None, str(exc) or "temporary preview cache could not be created"


def _preview_header(session: _PreviewSession) -> dict:
    audio_info = session.audio_info
    render = session.render
    return {
        "protocol_version": PREVIEW_PROTOCOL_VERSION,
        "file_name": session.audio_path.name,
        "sample_rate": audio_info.sample_rate,
        "duration_sec": audio_info.duration_sec,
        "channels": audio_info.channels,
        "format_ext": audio_info.format_ext,
        "bit_depth": audio_info.bit_depth,
        "codec_name": audio_info.codec_name,
        "stream_bitrate_kbps": (float(audio_info.stream_bitrate_kbps)
                                 if audio_info.stream_bitrate_kbps is not None else -1.0),
        "file_bitrate_kbps": (float(audio_info.file_bitrate_kbps)
                              if audio_info.file_bitrate_kbps is not None else -1.0),
        "bitrate_basis": audio_info.bitrate_basis,
        "db_floor": CLIP_DB_MIN,
        "total_columns": session.total_columns,
        "background_width": render.background_width,
        "background_height": render.background_height,
        "plot_rect": render.plot_rect,
        "guide_rect": _preview_guide_rect(render.ax, render.crop),
        "plot_mapping": "pixel",
        "palette_format": "BGRA32",
        "frame_format": "Indexed8",
        "frame_edge_required": True,
        "frame_edge_format": "BGRA32",
        "frame_edge_thickness_px": 1,
        "full_resolution_zoom": bool(session.preview_store is not None),
        "full_resolution_max_scale": 4.0,
        "full_resolution_format": "BGRA32",
    }


def _preview_send_opening(session: _PreviewSession) -> None:
    """HEADER, palette and background."""
    render = session.render
    header = _preview_header(session)
    session.send(1, json.dumps(header, ensure_ascii=False, separators=(",", ":")).encode("utf-8"))
    session.send(2, render.palette_bgra.tobytes())
    session.send(3, struct.pack("<II", render.background_width, render.background_height)
                 + render.background_bgra.tobytes())
    render.background_bgra = render.palette_bgra = None


def _preview_decode(session: _PreviewSession, audio_stream) -> None:
    """Feed the decoded PCM to the accumulator, sending live frames and views."""
    render = session.render
    total_columns = session.total_columns
    last_frame_time = 0.0
    last_view_render_time = 0.0

    # This protocol can render full-resolution VIEW requests during the decode loop,
    # but the WPF launcher intentionally gates CanInteractWithZoom() until the
    # initial analysis completes. Keep that gate: live frames below use
    # PREVIEW_LIVE_REFERENCE_FLOOR, while preview_store.db_view() normalizes a
    # full-resolution VIEW against the currently decoded maximum. If live zoom
    # is ever enabled, pass the same live reference floor into that render path
    # before relaxing the WPF gate, or the two views can differ in brightness.
    if session.preview_store is not None:
        estimated_store_bytes = max(1, total_columns) * (FFT_N // 2 + 1) * 4
        live_view_refresh_interval = min(
            12.0, max(0.75, estimated_store_bytes / (128 * 1024 * 1024))
        )
    else:
        live_view_refresh_interval = 0.75
    for y_chunk in audio_stream:
        columns_processed = session.accumulator.feed(y_chunk)
        session.disable_zoom_if_store_failed()

        view_request, average_request = session.take_controls()
        if average_request is not None:
            session.set_average(average_request)
        now = time.monotonic()
        if (session.active_view_request is not None and session.preview_store is not None and
                (view_request is not None or now - last_view_render_time >= live_view_refresh_interval)):
            if session.send_view():
                last_view_render_time = time.monotonic()
        if now - last_frame_time >= PREVIEW_FRAME_INTERVAL_SECONDS:
            x_filled, pixels = _preview_make_frame_pixels(
                session.accumulator, render.row_map, render.col_map, CLIP_DB_MIN, final=False
            )
            if x_filled > 0:
                if total_columns > 0:
                    percent = min(98, int(columns_processed * 98 / total_columns))
                else:
                    percent = 98
                frame_prefix = struct.pack("<IBBHI", session.sequence, percent, 0, 0, x_filled)
                session.send(4, frame_prefix + pixels)
                session.sequence += 1
                last_frame_time = now


def _preview_final_db(session: _PreviewSession):
    if session.active_reduction == session.initial_reduction:
        # The accumulator has been maintaining this reduction from the
        # beginning. For Peak Hold this is the same final dB matrix used by
        # ordinary export. Reading the raw preview store for the same mode
        # can introduce tiny dtype and normalization differences.
        return session.accumulator.snapshot_db()
    if session.preview_store is not None and session.preview_store.available:
        # Only a reduction changed during preview needs to be reconstructed
        # from the raw STFT store (for example Peak Hold -> Average).
        return session.stored_db()
    # Without the raw cache, the alternate reduction cannot be rebuilt.
    # Keep the UI state aligned with the accumulator's initial mode.
    session.reset_average()
    return session.accumulator.snapshot_db()


def _preview_send_full_frame(session: _PreviewSession, message_type: int, pixels) -> None:
    frame_prefix = struct.pack("<IBBHI", session.sequence, 100, 1, 0, session.render.plot_rect["width"])
    session.send(message_type, frame_prefix + pixels)


def _preview_send_final(session: _PreviewSession) -> None:
    """The final frame, its edge and the DONE message."""
    render = session.render
    session.accumulator.finish()
    session.disable_zoom_if_store_failed()

    # Honour one last queued zoom request before the final frame.
    _, average_request = session.take_controls()
    if average_request is not None:
        session.set_average(average_request)

    final_db = _preview_final_db(session)
    final_columns = max(1, final_db.shape[1])
    if final_columns != render.source_columns:
        plot_rect2, row_map2, col_map2 = _preview_empirical_plot_mapping(
            render.fig, render.canvas, render.ax, render.img, render.cbar, render.crop,
            render.raw_source_rows,
            final_columns,
        )
        if plot_rect2 != render.plot_rect or not np.array_equal(row_map2, render.row_map):
            raise RuntimeError("final empirical plot geometry differs from initial mapping")
        render.final_col_map = col_map2
    else:
        render.final_col_map = render.col_map
    x_filled, pixels = _preview_make_frame_pixels(
        session.accumulator, render.row_map, render.final_col_map, CLIP_DB_MIN,
        final=True, snapshot=final_db
    )
    pw, ph = render.plot_rect["width"], render.plot_rect["height"]
    if x_filled != pw or len(pixels) != ph * pw:
        raise RuntimeError(
            f"final frame dimensions are invalid: x={x_filled}, bytes={len(pixels)}, expected={pw}x{ph}"
        )
    # Publish the complete spectrogram immediately. The antialiased 1-px
    # plot rim requires a separate Matplotlib render; do not make the user
    # wait for that cosmetic step before the final image columns appear.
    _preview_send_full_frame(session, 4, pixels)
    edge_payload = _preview_final_edge_payload(
        render.fig, render.img, render.crop, final_db, render.plot_rect, session.sequence
    )
    session.send(7, edge_payload)
    session.sequence += 1
    session.send(5, b"")


def _preview_send_alternate_mode(session: _PreviewSession) -> None:
    """Send the other reduction of the finished image, for the launcher's cache.

    Message type 14: the launcher and AW.exe must come from the same build.
    It lets Average switch at once after paging back to this track, without
    decoding the file again. Optional: a failure leaves the preview as it is.
    """
    render = session.render
    if session.preview_store is None or not session.preview_store.available:
        return
    shown = session.active_reduction
    alternate = "max" if session.average_mode_enabled else "mean"
    try:
        if alternate == session.initial_reduction:
            alternate_db = session.accumulator.snapshot_db()
        else:
            session.active_reduction = alternate
            alternate_db = session.stored_db()
        x_filled, pixels = _preview_make_frame_pixels(
            session.accumulator, render.row_map, render.final_col_map, CLIP_DB_MIN,
            final=True, snapshot=alternate_db,
        )
        pw, ph = render.plot_rect["width"], render.plot_rect["height"]
        if x_filled != pw or len(pixels) != ph * pw:
            raise RuntimeError("alternate-mode frame has invalid dimensions")
    except Exception as exc:  # optional: never lose the finished preview
        logger.warning("alternate preview mode was not prepared: %s", exc)
        return
    finally:
        session.active_reduction = shown
    # The reserved field names the mode of these pixels: 1 is Average.
    frame_prefix = struct.pack(
        "<IBBHI", session.sequence, 100, 1, int(alternate == "mean"), x_filled)
    session.send(14, frame_prefix + pixels)
    session.sequence += 1


def _preview_start_stale_cleanup() -> None:
    def _cleanup_stale_preview_dirs():
        try:
            cleanup_stale_preview_stores()
            cleanup_stale_mpl_dirs()
        except Exception:
            logger.debug("Ignored error in _cleanup_stale_preview_dirs", exc_info=True)

    threading.Thread(
        target=_cleanup_stale_preview_dirs,
        name="preview-cleanup",
        daemon=True,
    ).start()


def _preview_send_mode_replacement(session: _PreviewSession) -> None:
    """Redraw the finished image after an Average toggle."""
    render = session.render
    if session.preview_store is None or not session.preview_store.available:
        # No raw cache: the accumulator is locked to its startup
        # reduction. Do not report a mode that the pixels cannot show.
        session.reset_average()
        return
    try:
        if session.active_reduction == session.initial_reduction:
            replacement_db = session.accumulator.snapshot_db()
        else:
            replacement_db = session.stored_db()
        replacement_x, replacement_pixels = _preview_make_frame_pixels(
            session.accumulator, render.row_map, render.final_col_map, CLIP_DB_MIN,
            final=True, snapshot=replacement_db,
        )
        pw, ph = render.plot_rect["width"], render.plot_rect["height"]
        if replacement_x != pw or len(replacement_pixels) != ph * pw:
            raise RuntimeError("preview-mode replacement frame has invalid dimensions")
        _preview_send_full_frame(session, 13, replacement_pixels)
        session.sequence += 1
    except (OSError, MemoryError) as exc:
        session.disable_zoom(str(exc))


def _preview_serve_requests(session: _PreviewSession) -> None:
    """Answer VIEW and AVG commands until the control pipe closes."""
    while not session.control_closed.is_set():
        session.control_closed.wait(0.10)
        _, average_request = session.take_controls()

        if average_request is not None and average_request != session.average_mode_enabled:
            session.set_average(average_request)
            _preview_send_mode_replacement(session)

        if (session.preview_store is not None and session.active_view_request is not None and
                session.preview_store.frame_count > 0):
            if session.send_view():
                session.active_view_request = None


def _preview_close(session: _PreviewSession, audio_stream) -> None:
    for resource, method in ((audio_stream, "close"), (session.render.fig, "clear"),
                             (session.preview_store, "close")):
        if resource is not None:
            try:
                getattr(resource, method)()
            except Exception:
                logger.debug("Ignored error in _run_spectro_preview", exc_info=True)


def _run_spectro_preview(
    audio_path: Path,
    stream,
    reduction: str = "max",
    *,
    probe_audio_info,
    probe_packet_stats,
    open_pcm_stream,
) -> int:
    """Run one isolated AWSP v6 preview job and keep its raw STFT cache for zoom requests."""
    session = _PreviewSession(stream, audio_path, reduction)
    audio_stream = None
    try:
        _preview_start_control_reader(session)
        if not audio_path.is_file():
            raise FileNotFoundError(f"audio file not found: {audio_path}")
        session.audio_info = probe_audio_info(audio_path, measure_packet_bitrate=False)
        packet_probe = _preview_start_packet_probe(audio_path, session.audio_info, probe_packet_stats)
        session.total_columns = (session.audio_info.total_frames - FFT_N) // HOP + 1

        # Start decoding now: FFmpeg runs while the figure, background and palette
        # below are built. audio_stream is assigned before start() so that any error
        # on the way to the decode loop still reaches the finally block, whose
        # close() terminates FFmpeg. AW_EARLY_FFMPEG=0 keeps the old start time
        # (the stream is then started by the first iteration of the loop).
        audio_stream = open_pcm_stream(audio_path, session.audio_info.sample_rate, PREVIEW_CHUNK_SAMPLES)
        if (os.environ.get("AW_EARLY_FFMPEG") or "").strip() != "0":
            audio_stream.start()
        _preview_build_render(session)

        # Create the optional zoom cache before HEADER so the initial capability
        # flag is accurate.  The store performs a conservative free-space check,
        # then uses ordinary writes; a later ENOSPC is handled the same way.
        zoom_unavailable_reason = ""
        if session.has_control_pipe:
            session.preview_store, zoom_unavailable_reason = _preview_create_store(session.total_columns)
        if packet_probe is not None:
            session.audio_info = _preview_finish_packet_probe(audio_path, session.audio_info, packet_probe)
        _preview_send_opening(session)
        if session.has_control_pipe and session.preview_store is None:
            session.disable_zoom(zoom_unavailable_reason)

        # No _SPECTRO_GATE: one isolated preview process, one track only.
        # Keep every raw FFT bin in the on-disk store for full-resolution zoom.
        session.accumulator = SpectrogramAccumulator(
            total_columns=session.total_columns,
            visual_columns=session.render.visual_columns,
            db_floor=CLIP_DB_MIN,
            full_resolution_store=session.preview_store,
            reduction=reduction,
        )
        _preview_decode(session, audio_stream)
        _preview_send_final(session)
        if session.has_control_pipe:
            _preview_send_alternate_mode(session)
            _preview_start_stale_cleanup()
        # The interactive loop below only needs the accumulator, the raw STFT
        # store and the pixel maps. Drop the base figure so an open preview
        # window does not keep it alive for hours.
        session.render.release_figure()

        # Keep the process and disk-backed raw STFT history alive for interactive
        # zoom requests. Closing the WPF input pipe ends the loop and removes the
        # cache; the decoder itself has already exited.
        if session.has_control_pipe:
            _preview_serve_requests(session)
        return 0

    except _PreviewPipeClosed:
        # Broken pipe is an expected reader lifecycle event. Closing the generator
        # enters _ffmpeg_stream_mono_f32()'s finally block and terminates FFmpeg.
        return 0
    except Exception as exc:
        logger.warning("spectrogram preview failed for %s: %s", audio_path, exc)
        try:
            session.send(6, str(exc).encode("utf-8", errors="replace"))
        except _PreviewPipeClosed:
            pass
        return 1
    finally:
        _preview_close(session, audio_stream)


def run_spectro_preview(args, reduction: str = "max", *, run_preview) -> int:
    """Isolate stdout as binary before emitting the standard AWSP v6 preview protocol."""
    out_stream = None
    try:
        try:
            sys.stdout.flush()
        except Exception:
            logger.debug("Ignored error in run_spectro_preview", exc_info=True)
        out_fd = os.dup(1)
        if os.name == "nt":
            import msvcrt
            msvcrt.setmode(out_fd, os.O_BINARY)
        os.dup2(2, 1)
        out_stream = os.fdopen(out_fd, "wb", buffering=0)
    except Exception as exc:
        try:
            print(f"Unable to initialise binary preview stdout: {exc}", file=sys.stderr)
        except Exception:
            logger.debug("Ignored error in run_spectro_preview", exc_info=True)
        return 2

    try:
        preview_args = list(args)
        unknown_flags = [a for a in preview_args if a.startswith("-")]
        if len(preview_args) != 1 or unknown_flags:
            raise ValueError("usage: AW.py --spectro-preview <audio file>")
        return run_preview(
            Path(os.path.expanduser(preview_args[0])),
            out_stream,
            reduction=reduction,
        )
    except Exception as exc:
        logger.warning("spectrogram preview setup failed: %s", exc)
        try:
            _preview_send_message(out_stream, 6, str(exc).encode("utf-8", errors="replace"))
        except _PreviewPipeClosed:
            pass
        return 2
    finally:
        try:
            out_stream.close()
        except Exception:
            logger.debug("Ignored error in run_spectro_preview", exc_info=True)
