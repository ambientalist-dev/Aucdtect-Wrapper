# SPDX-License-Identifier: GPL-3.0-or-later
"""PNG spectrogram export and the CPU/RAM gate that limits parallel exports.

The plotting functions arrive in ExportDeps: AW imports aw_plot only in modes that
need Matplotlib, so this module must not import it.
"""
from __future__ import annotations

import ctypes
import logging
import os
import sys
import threading
import time
import warnings
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path

from aw_config import (
    SPECTRO_CHUNK_SAMPLES,
    _SPECTRO_BYTES_PER_SAMPLE,
    _SPECTRO_FIXED_BYTES,
    _SPECTRO_MAX_AUTO_SLOTS,
    _SPECTRO_RAM_FRACTION,
)
from aw_console import _CONSOLE_LOCK
from aw_png import encode_png_bytes
from aw_spectrum import CLIP_DB_MIN, FFT_N, HOP, SpectrogramAccumulator

logger = logging.getLogger("aucdtect_wrapper")


@dataclass(frozen=True)
class ExportDeps:
    probe_info: Callable
    stream_mono: Callable
    gate: object               # _SpectrogramGate shared by the worker threads
    create_canvas: Callable
    configure_plot: Callable
    crop_bbox: Callable
    raw_rgba: Callable


# ------------------------------------------------------------------
# Adaptive spectrogram concurrency
# ------------------------------------------------------------------
# Spectrogram concurrency is decided at run time:
#   * CPU: a track costs 1 slot up to 192 kHz, 2 above; the slot budget comes from
#     the logical core count (min 2, max _SPECTRO_MAX_AUTO_SLOTS).
#   * RAM: each job reserves its estimated peak; a new job waits while reservations
#     would exceed _SPECTRO_RAM_FRACTION of the currently available RAM.
# --spectro-jobs N sets the slot budget to N (each track weighs 1): an upper bound,
# not a guarantee. Worker threads come from --jobs (raised to the slot budget in
# --spectro-only mode). 0 / unset = automatic.


# Upper bound for --jobs 0 ("one worker per track"): each worker owns a temp
# WAV and an ffmpeg/auCDtect process, so a huge folder must not start them all.
MAX_AUTO_JOBS = max(4, (os.cpu_count() or 4) * 2)


def _spectro_chunk_samples(sr: int) -> int:
    return max(1, min(int(sr) * 60 * 5, SPECTRO_CHUNK_SAMPLES))


def _available_ram_bytes():
    """Currently available physical RAM in bytes, or None if unknown."""
    try:
        if sys.platform == "win32":
            class _MEMSTATUS(ctypes.Structure):
                _fields_ = [
                    ("dwLength", ctypes.c_ulong),
                    ("dwMemoryLoad", ctypes.c_ulong),
                    ("ullTotalPhys", ctypes.c_ulonglong),
                    ("ullAvailPhys", ctypes.c_ulonglong),
                    ("ullTotalPageFile", ctypes.c_ulonglong),
                    ("ullAvailPageFile", ctypes.c_ulonglong),
                    ("ullTotalVirtual", ctypes.c_ulonglong),
                    ("ullAvailVirtual", ctypes.c_ulonglong),
                    ("ullAvailExtendedVirtual", ctypes.c_ulonglong),
                ]
            st = _MEMSTATUS()
            st.dwLength = ctypes.sizeof(_MEMSTATUS)
            if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(st)):
                return int(st.ullAvailPhys)
            return None
        try:
            with open("/proc/meminfo", "r", encoding="ascii", errors="ignore") as fh:
                for line in fh:
                    if line.startswith("MemAvailable:"):
                        return int(line.split()[1]) * 1024
        except OSError:
            pass
        return os.sysconf("SC_AVPHYS_PAGES") * os.sysconf("SC_PAGE_SIZE")
    except Exception:
        return None


class _SpectrogramGate:
    """Weighted (CPU slots) + RAM-reservation gate for spectrogram jobs."""

    def __init__(self):
        self._cond = threading.Condition()
        self._active = 0
        self._slots_used = 0
        self._mem_used = 0
        self._fixed = False
        self._slots_total = self._auto_slots()

    @staticmethod
    def _auto_slots() -> int:
        cores = os.cpu_count() or 2
        return max(2, min(_SPECTRO_MAX_AUTO_SLOTS, cores))

    def configure(self, manual_jobs: int = 0):
        with self._cond:
            if manual_jobs and manual_jobs > 0:
                self._fixed = True
                self._slots_total = int(manual_jobs)
            else:
                self._fixed = False
                self._slots_total = self._auto_slots()
            self._cond.notify_all()

    @property
    def slots_total(self) -> int:
        return self._slots_total

    def _weight(self, sr: int) -> int:
        if self._fixed:
            return 1
        # A job uses ~one core at any rate; its memory is reserved separately.
        # Up to 192 kHz = 1 slot, above (352.8/384 kHz) = 2.
        return max(1, min(self._slots_total, 2 if int(sr) > 192000 else 1))

    def acquire(self, sr: int):
        weight = self._weight(sr)
        cost = _spectro_chunk_samples(sr) * _SPECTRO_BYTES_PER_SAMPLE + _SPECTRO_FIXED_BYTES
        with self._cond:
            while True:
                # The first job is always admitted, otherwise a PC with
                # little RAM could deadlock itself.
                if self._active == 0:
                    break
                if self._slots_used + weight <= self._slots_total:
                    avail = _available_ram_bytes()
                    if avail is None:
                        break
                    # `avail` already excludes what running jobs have
                    # allocated; add our reservations back to compare
                    # like with like.
                    if self._mem_used + cost <= _SPECTRO_RAM_FRACTION * (avail + self._mem_used):
                        break
                # Timeout: free RAM can change because of other programs.
                self._cond.wait(timeout=1.0)
            self._active += 1
            self._slots_used += weight
            self._mem_used += cost
        return (weight, cost)

    def release(self, token):
        weight, cost = token
        with self._cond:
            self._active -= 1
            self._slots_used -= weight
            self._mem_used -= cost
            self._cond.notify_all()


# ------------------------------------------------------------------
# PNG spectrogram export
# ------------------------------------------------------------------

def export_sc_spectrogram(
    src: Path,
    out_png: Path,
    *,
    db_floor: float = CLIP_DB_MIN,
    on_progress=None,
    deps: ExportDeps,
) -> bool:
    fig = None
    _last_pct = -1

    def _report(pct: int):
        # Only forward real changes, and never let a callback error break rendering.
        nonlocal _last_pct
        if on_progress is None or pct <= _last_pct:
            return
        _last_pct = pct
        try:
            on_progress(pct)
        except Exception:
            logger.debug("Ignored error in _report", exc_info=True)

    gate_token = None
    tmp_png = None
    t_begin = time.monotonic()
    try:
        out_png.parent.mkdir(parents=True, exist_ok=True)

        audio_info = deps.probe_info(src)
        sr = audio_info.sample_rate
        total_frames = audio_info.total_frames
        n_fft = FFT_N
        hop = HOP

        # Sample rate is known now (cheap probe above): wait here until
        # enough CPU slots and RAM are free for a track of this weight.
        t_gate0 = time.monotonic()
        gate_token = deps.gate.acquire(sr)
        t_gate = time.monotonic() - t_gate0
        t_stream0 = time.monotonic()

        total_columns = (total_frames - n_fft) // hop + 1

        # Shared canvas geometry for PNG and the standalone live preview.
        # FigureCanvasAgg is used directly: pyplot's global figure registry is
        # not thread-safe when several PNG exports run concurrently.
        fig, canvas, ax, cax, visual_columns = deps.create_canvas()
        accumulator = SpectrogramAccumulator(
            total_columns=total_columns,
            visual_columns=visual_columns,
            db_floor=db_floor,
        )

        chunk_size = _spectro_chunk_samples(sr)
        for y_chunk in deps.stream_mono(src, sr, chunk_size):
            columns_processed = accumulator.feed(y_chunk)

            # Live progress: decode+STFT is the long part, so it maps to 0..98%.
            if total_columns > 0:
                _report(min(98, int(columns_processed * 98 / total_columns)))

        accumulator.finish()
        t_stream = time.monotonic() - t_stream0
        _report(99)
        S_db = accumulator.snapshot_db()
        t_render0 = time.monotonic()

        img, cbar = deps.configure_plot(
            fig, canvas, ax, cax, src, audio_info, S_db, db_floor
        )
        with warnings.catch_warnings():
            warnings.simplefilter("ignore")
            # Write to a sibling and rename so a killed run or full disk can't leave a truncated PNG.
            # A failed export leaves any PNG from an earlier run untouched; the track is still reported as failed.
            tmp_png = out_png.with_name(out_png.name + ".part")
            crop = deps.crop_bbox(fig, canvas, ax, cax, src)
            # Encode with the PNG encoder shared with the Real-Time window
            # (not Matplotlib's built-in PNG writer).
            rgba = deps.raw_rgba(fig, crop, copy=False)
            png_bytes = encode_png_bytes(rgba)
            rgba = None
            with open(tmp_png, "wb") as png_file:
                png_file.write(png_bytes)
            png_bytes = None
        os.replace(tmp_png, out_png)
        tmp_png = None
        logger.debug(
            "spectrogram %s: gate wait %.1fs, decode+STFT %.1fs, render+save %.1fs, total %.1fs",
            src.name, t_gate, t_stream, time.monotonic() - t_render0, time.monotonic() - t_begin,
        )

        # The figure was never registered with pyplot, so nothing global holds it;
        # drop the reference to free the canvas early.
        fig = None
        return True

    except Exception as e:
        logger.warning("Spectrogram failed for %s: %s", src.name, e)
        logger.debug("Spectrogram failure detail for %s", src.name, exc_info=True)
        with _CONSOLE_LOCK:
            print(f"Error processing {src.name}: {e}")
        try:
            if tmp_png is not None and tmp_png.exists():
                tmp_png.unlink()
        except Exception:
            logger.debug("Ignored error in export_sc_spectrogram", exc_info=True)
        # Touch only this thread's figure: plt.close("all") would close figures
        # other worker threads are still drawing into.
        try:
            if fig is not None:
                fig.clf()
        except Exception:
            logger.debug("Ignored error in export_sc_spectrogram", exc_info=True)
        return False
    finally:
        if gate_token is not None:
            deps.gate.release(gate_token)
