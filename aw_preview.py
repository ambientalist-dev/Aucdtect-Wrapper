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
    def _send_message(message_type: int, payload: bytes = b"") -> None:
        _preview_send_message(stream, message_type, payload)

    def _send_message_parts(message_type: int, payload_parts) -> None:
        _preview_send_message_parts(stream, message_type, payload_parts)
    audio_stream = None
    fig = None
    control_queue = queue.Queue()
    control_closed = threading.Event()
    control_thread = None
    preview_store = None
    accumulator = None
    active_view_request = None
    last_view_render_time = 0.0
    average_mode_enabled = str(reduction).lower() in ("mean", "average")
    active_reduction = "mean" if average_mode_enabled else "max"
    initial_reduction = active_reduction
    zoom_unavailable_notified = False

    def disable_preview_zoom(reason: str):
        """Drop the optional raw cache but keep the ordinary live preview running."""
        nonlocal preview_store, active_view_request, zoom_unavailable_notified
        nonlocal average_mode_enabled, active_reduction
        if accumulator is not None:
            accumulator.full_resolution_store = None
        if preview_store is not None:
            try:
                preview_store.close()
            except Exception:
                logger.debug("Ignored error in disable_preview_zoom", exc_info=True)
            preview_store = None
        active_view_request = None
        # Average mode and native zoom both depend on the same raw STFT cache.
        # Without that cache, retain the accumulator's initial reduction; it
        # cannot be changed retroactively from its already-rendered columns.
        average_mode_enabled = initial_reduction == "mean"
        active_reduction = initial_reduction
        if not zoom_unavailable_notified:
            detail = (reason or "temporary storage is unavailable").strip()
            logger.warning(
                "full-resolution preview zoom disabled for %s: %s",
                audio_path,
                detail,
            )
            _send_message(
                12, detail.encode("utf-8", errors="replace")[:4096],
            )
            zoom_unavailable_notified = True

    try:
        # The launcher redirects stdin to a control pipe. Do not consume an
        # interactive user's console input when preview is run manually.
        try:
            has_control_pipe = not os.isatty(0)
        except OSError:
            has_control_pipe = False
        if has_control_pipe:
            control_thread = threading.Thread(
                target=_preview_read_control_commands,
                args=(control_queue, control_closed, 0),
                name="spectrogram-preview-control",
                daemon=True,
            )
            control_thread.start()

        if not audio_path.is_file():
            raise FileNotFoundError(f"audio file not found: {audio_path}")
        # The packet pass (FLAC, Vorbis and streams without bit_rate) reads every
        # audio packet of the file. Run it beside the canvas/sentinel renders.
        # It is optional metadata: neither a failure nor a timeout may stop the
        # preview or leave a nominal Vorbis header rate looking measured.
        audio_info = probe_audio_info(audio_path, measure_packet_bitrate=False)
        packet_thread = None
        packet_result = {}
        if audio_info.bitrate_basis != "pcm" and (
            audio_info.stream_bitrate_kbps is None
            or audio_info.codec_name.lower() == "vorbis"
        ):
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
        sr = audio_info.sample_rate
        total_frames = audio_info.total_frames
        duration_sec = audio_info.duration_sec
        total_columns = (total_frames - FFT_N) // HOP + 1

        # Start decoding now: FFmpeg runs while the figure, background and palette
        # below are built. audio_stream is assigned before start() so that any error
        # on the way to the decode loop still reaches the finally block, whose
        # close() terminates FFmpeg. AW_EARLY_FFMPEG=0 keeps the old start time
        # (the stream is then started by the first iteration of the loop).
        audio_stream = open_pcm_stream(audio_path, sr, PREVIEW_CHUNK_SAMPLES)
        if (os.environ.get("AW_EARLY_FFMPEG") or "").strip() != "0":
            audio_stream.start()

        # One empirical map is sufficient: the preview and final image use
        # the same full-resolution FFT rows.
        fig, canvas, ax, cax, visual_columns = _create_spectrogram_canvas()
        source_columns = max(1, min(total_columns, visual_columns)) if total_columns <= visual_columns else visual_columns
        initial_db = np.full((FFT_N // 2 + 1, source_columns), CLIP_DB_MIN, dtype=np.float32)
        img, cbar = _configure_spectrogram_plot(
            fig, canvas, ax, cax, audio_path, audio_info, initial_db, CLIP_DB_MIN
        )
        crop = _spectrogram_crop_bbox(fig, canvas, ax, cax, audio_path)
        raw_source_rows = FFT_N // 2 + 1
        plot_rect, row_map, col_map = _preview_empirical_plot_mapping(
            fig, canvas, ax, img, cbar, crop,
            raw_source_rows,
            source_columns,
        )
        if plot_rect["width"] != len(col_map) or plot_rect["height"] != len(row_map):
            raise RuntimeError("empirical plot map dimensions do not match the plot rectangle")

        # Reuse the same figure for the background. _preview_empirical_plot_mapping
        # restores the original data/cmap/norm; savefig performs the necessary draw.
        background_rgba = _preview_raw_rgba(fig, crop)
        bg_h, bg_w = background_rgba.shape[:2]
        x0, y0 = plot_rect["x"], plot_rect["y"]
        pw, ph = plot_rect["width"], plot_rect["height"]
        if x0 < 0 or y0 < 0 or x0 + pw > bg_w or y0 + ph > bg_h:
            raise RuntimeError(f"plot rect is outside background bitmap: {plot_rect}, background={bg_w}x{bg_h}")
        background_rgba[y0:y0 + ph, x0:x0 + pw, :3] = 0
        background_rgba[y0:y0 + ph, x0:x0 + pw, 3] = 255
        background_bgra = np.ascontiguousarray(background_rgba[:, :, [2, 1, 0, 3]])

        cmap, palette_rgba, palette_bgra = _preview_build_palette()
        _preview_verify_lut_mapping(cmap, palette_rgba, CLIP_DB_MIN)

        # Create the optional zoom cache before HEADER so the initial capability
        # flag is accurate.  The store performs a conservative free-space check,
        # then uses ordinary writes; a later ENOSPC is handled the same way.
        zoom_unavailable_reason = ""
        if has_control_pipe:
            def _make_preview_store():
                return SpectrogramPreviewStore(
                    expected_frames=max(1, total_columns),
                    n_bins=FFT_N // 2 + 1,
                )
            try:
                preview_store = _make_preview_store()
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
                        preview_store = _make_preview_store()
                    except (OSError, MemoryError) as exc2:
                        preview_store = None
                        zoom_unavailable_reason = str(exc2) or "temporary preview cache could not be created"
                else:
                    preview_store = None
                    zoom_unavailable_reason = str(exc) or "temporary preview cache could not be created"

        if packet_thread is not None:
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
                audio_info = dataclasses.replace(
                    audio_info,
                    stream_bitrate_kbps=rate,
                    bitrate_basis="packets",
                )
            else:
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
        header = {
            "protocol_version": PREVIEW_PROTOCOL_VERSION,
            "file_name": audio_path.name,
            "sample_rate": sr,
            "duration_sec": duration_sec,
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
            "total_columns": total_columns,
            "background_width": bg_w,
            "background_height": bg_h,
            "plot_rect": plot_rect,
            "guide_rect": _preview_guide_rect(ax, crop),
            "plot_mapping": "pixel",
            "palette_format": "BGRA32",
            "frame_format": "Indexed8",
            "frame_edge_required": True,
            "frame_edge_format": "BGRA32",
            "frame_edge_thickness_px": 1,
            "full_resolution_zoom": bool(preview_store is not None),
            "full_resolution_max_scale": 4.0,
            "full_resolution_format": "BGRA32",
        }
        _send_message(1, json.dumps(header, ensure_ascii=False, separators=(",", ":")).encode("utf-8"))
        _send_message(2, palette_bgra.tobytes())
        background_payload = struct.pack("<II", bg_w, bg_h) + background_bgra.tobytes()
        _send_message(3, background_payload)

        if has_control_pipe and preview_store is None:
            disable_preview_zoom(zoom_unavailable_reason)

        # No _SPECTRO_GATE: one isolated preview process, one track only.
        # Keep every raw FFT bin in the on-disk store for full-resolution zoom.
        accumulator = SpectrogramAccumulator(
            total_columns=total_columns,
            visual_columns=visual_columns,
            db_floor=CLIP_DB_MIN,
            full_resolution_store=preview_store,
            reduction=reduction,
        )
        last_frame_time = 0.0
        sequence = 0

        # This protocol can render full-resolution VIEW requests during the decode loop,
        # but the WPF launcher intentionally gates CanInteractWithZoom() until the
        # initial analysis completes. Keep that gate: live frames below use
        # PREVIEW_LIVE_REFERENCE_FLOOR, while preview_store.db_view() normalizes a
        # full-resolution VIEW against the currently decoded maximum. If live zoom
        # is ever enabled, pass the same live reference floor into that render path
        # before relaxing the WPF gate, or the two views can differ in brightness.
        if preview_store is not None:
            estimated_store_bytes = max(1, total_columns) * (FFT_N // 2 + 1) * 4
            live_view_refresh_interval = min(
                12.0, max(0.75, estimated_store_bytes / (128 * 1024 * 1024))
            )
        else:
            live_view_refresh_interval = 0.75
        for y_chunk in audio_stream:
            columns_processed = accumulator.feed(y_chunk)
            if preview_store is not None and not preview_store.available:
                disable_preview_zoom(preview_store.failure_reason)

            view_request, average_request = _preview_drain_control_commands(control_queue)
            if view_request is not None:
                active_view_request = view_request
            if average_request is not None:
                average_mode_enabled = average_request
                active_reduction = "mean" if average_mode_enabled else "max"
            now = time.monotonic()
            if (active_view_request is not None and preview_store is not None and
                    (view_request is not None or now - last_view_render_time >= live_view_refresh_interval)):
                view_id, view_scale = active_view_request
                _send_message(11, struct.pack("<If", int(view_id), float(view_scale)))
                try:
                    view_prefix, view_pixels = _preview_render_full_resolution(
                        audio_path, audio_info, preview_store,
                        request_id=view_id, scale=view_scale,
                        expected_total_columns=max(1, total_columns),
                        reduction=active_reduction,
                    )
                except (OSError, MemoryError) as exc:
                    disable_preview_zoom(str(exc))
                else:
                    _send_message_parts(10, (view_prefix, view_pixels))
                    last_view_render_time = time.monotonic()
            if now - last_frame_time >= PREVIEW_FRAME_INTERVAL_SECONDS:
                x_filled, pixels = _preview_make_frame_pixels(
                    accumulator, row_map, col_map, CLIP_DB_MIN, final=False
                )
                if x_filled > 0:
                    if total_columns > 0:
                        percent = min(98, int(columns_processed * 98 / total_columns))
                    else:
                        percent = 98
                    frame_prefix = struct.pack("<IBBHI", sequence, percent, 0, 0, x_filled)
                    _send_message(4, frame_prefix + pixels)
                    sequence += 1
                    last_frame_time = now

        accumulator.finish()
        if preview_store is not None and not preview_store.available:
            disable_preview_zoom(preview_store.failure_reason)

        # Honour one last queued zoom request before the final frame.
        view_request, average_request = _preview_drain_control_commands(control_queue)
        if view_request is not None:
            active_view_request = view_request
        if average_request is not None:
            average_mode_enabled = average_request
            active_reduction = "mean" if average_mode_enabled else "max"

        if active_reduction == initial_reduction:
            # The accumulator has been maintaining this reduction from the
            # beginning. For Peak Hold this is the same final dB matrix used by
            # ordinary export. Reading the raw preview store for the same mode
            # can introduce tiny dtype and normalization differences.
            final_db = accumulator.snapshot_db()
        elif preview_store is not None and preview_store.available:
            # Only a reduction changed during preview needs to be reconstructed
            # from the raw STFT store (for example Peak Hold -> Average).
            final_db, _db_owners = preview_store.db_view(
                output_columns=source_columns,
                expected_total_columns=max(1, total_columns),
                reduction=active_reduction,
            )
        else:
            # Without the raw cache, the alternate reduction cannot be rebuilt.
            # Keep the UI state aligned with the accumulator's initial mode.
            average_mode_enabled = initial_reduction == "mean"
            active_reduction = initial_reduction
            final_db = accumulator.snapshot_db()
        final_columns = max(1, final_db.shape[1])
        if final_columns != source_columns:
            plot_rect2, row_map2, col_map2 = _preview_empirical_plot_mapping(
                fig, canvas, ax, img, cbar, crop,
                raw_source_rows,
                final_columns,
            )
            if plot_rect2 != plot_rect or not np.array_equal(row_map2, row_map):
                raise RuntimeError("final empirical plot geometry differs from initial mapping")
            final_col_map = col_map2
        else:
            final_col_map = col_map
        x_filled, pixels = _preview_make_frame_pixels(
            accumulator, row_map, final_col_map, CLIP_DB_MIN,
            final=True, snapshot=final_db
        )
        if x_filled != pw or len(pixels) != ph * pw:
            raise RuntimeError(
                f"final frame dimensions are invalid: x={x_filled}, bytes={len(pixels)}, expected={pw}x{ph}"
            )
        frame_prefix = struct.pack("<IBBHI", sequence, 100, 1, 0, pw)
        # Publish the complete spectrogram immediately. The antialiased 1-px
        # plot rim requires a separate Matplotlib render; do not make the user
        # wait for that cosmetic step before the final image columns appear.
        _send_message(4, frame_prefix + pixels)
        edge_payload = _preview_final_edge_payload(
            fig, img, crop, final_db, plot_rect, sequence
        )
        _send_message(7, edge_payload)
        sequence += 1
        _send_message(5, b"")
        if has_control_pipe:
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
        # The interactive loop below only needs the accumulator, the raw STFT
        # store and the pixel maps. Drop the render buffers and the base figure
        # so an open preview window does not keep them alive for hours;
        # full-resolution zoom renders its own figure.
        try:
            if fig is not None:
                fig.clear()
        except Exception:
            logger.debug("Ignored error in _run_spectro_preview", exc_info=True)
        fig = canvas = ax = cax = img = cbar = crop = None
        background_rgba = background_bgra = background_payload = None
        initial_db = final_db = edge_payload = pixels = None
        view_prefix = view_pixels = None
        replacement_db = replacement_pixels = None

        # Keep the process and disk-backed raw STFT history alive for interactive
        # zoom requests. Closing the WPF input pipe ends the loop and removes the
        # cache; the decoder itself has already exited.
        if has_control_pipe:
            while not control_closed.is_set():
                control_closed.wait(0.10)
                view_request, average_request = _preview_drain_control_commands(control_queue)
                if view_request is not None:
                    active_view_request = view_request

                mode_changed = False
                if average_request is not None and average_request != average_mode_enabled:
                    average_mode_enabled = average_request
                    active_reduction = "mean" if average_mode_enabled else "max"
                    mode_changed = True

                if mode_changed:
                    if preview_store is not None and preview_store.available:
                        try:
                            if active_reduction == initial_reduction:
                                replacement_db = accumulator.snapshot_db()
                            else:
                                replacement_db, _db_owners = preview_store.db_view(
                                    output_columns=source_columns,
                                    expected_total_columns=max(1, total_columns),
                                    reduction=active_reduction,
                                )
                            replacement_x, replacement_pixels = _preview_make_frame_pixels(
                                accumulator, row_map, final_col_map, CLIP_DB_MIN,
                                final=True, snapshot=replacement_db,
                            )
                            if replacement_x != pw or len(replacement_pixels) != ph * pw:
                                raise RuntimeError("preview-mode replacement frame has invalid dimensions")
                            replacement_prefix = struct.pack("<IBBHI", sequence, 100, 1, 0, pw)
                            _send_message(13, replacement_prefix + replacement_pixels)
                            sequence += 1
                        except (OSError, MemoryError) as exc:
                            disable_preview_zoom(str(exc))
                    else:
                        # No raw cache: the accumulator is locked to its startup
                        # reduction. Do not report a mode that the pixels cannot show.
                        average_mode_enabled = initial_reduction == "mean"
                        active_reduction = initial_reduction

                if (preview_store is not None and active_view_request is not None and
                        preview_store.frame_count > 0):
                    view_id, view_scale = active_view_request
                    _send_message(11, struct.pack("<If", int(view_id), float(view_scale)))
                    try:
                        view_prefix, view_pixels = _preview_render_full_resolution(
                            audio_path, audio_info, preview_store,
                            request_id=view_id, scale=view_scale,
                            expected_total_columns=max(1, total_columns),
                            reduction=active_reduction,
                        )
                    except (OSError, MemoryError) as exc:
                        disable_preview_zoom(str(exc))
                    else:
                        _send_message_parts(10, (view_prefix, view_pixels))
                        active_view_request = None
        return 0

    except _PreviewPipeClosed:
        # Broken pipe is an expected reader lifecycle event. Closing the generator
        # enters _ffmpeg_stream_mono_f32()'s finally block and terminates FFmpeg.
        return 0
    except Exception as exc:
        logger.warning("spectrogram preview failed for %s: %s", audio_path, exc)
        try:
            _send_message(6, str(exc).encode("utf-8", errors="replace"))
        except _PreviewPipeClosed:
            pass
        return 1
    finally:
        if audio_stream is not None:
            try:
                audio_stream.close()
            except Exception:
                logger.debug("Ignored error in _run_spectro_preview", exc_info=True)
        if fig is not None:
            try:
                fig.clear()
            except Exception:
                logger.debug("Ignored error in _run_spectro_preview", exc_info=True)
        if preview_store is not None:
            try:
                preview_store.close()
            except Exception:
                logger.debug("Ignored error in _run_spectro_preview", exc_info=True)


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
