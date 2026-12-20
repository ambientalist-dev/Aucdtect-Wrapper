#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Aucdtect Wrapper 0.7.5 (CD-Quality Verifier).

Batch front end for auCDtect: converts audio files to 16-bit/44.1 kHz PCM with
FFmpeg, runs auCDtect on each track, renders spectrograms and writes an HTML or
TXT report. A GUI launcher can drive it through the --protocol output and the
binary preview / frequency-analysis modes.

Usage:
    python AW.py <folder|file> [<folder|file> ...] [options]

Main options:
    -a, --spectro-all         export a spectrogram for every track
    -s, --spectro-only        export spectrograms only (no auCDtect, no report)
    -c, --aucdtect-only       run auCDtect only (no spectrograms)
    -n, --no-files            console output only, write nothing
    -j, --jobs N              parallel tracks (0 = all tracks at once)
        --spectro-jobs N      limit for concurrent spectrogram renders
        --paths-file FILE     read input paths from a file
        --log-format FMT      report format: html (default) or txt
        --report-theme NAME   HTML report theme: dark (default) or light
        --optimize-png        extra lossless PNG optimization via oxipng
    -p, --protocol            emit machine-readable progress lines
    -v, --verbose             enable debug logging

External tools (looked up in the tools folder next to the program):
auCDtect, FFmpeg, FFprobe and, optionally, Takc.exe for some TAK files.
"""
from __future__ import annotations

import os

# Limit native math libraries to one thread each: parallelism is handled per
# track. Must be set before NumPy is imported.
os.environ["OMP_NUM_THREADS"] = "1"
os.environ["OPENBLAS_NUM_THREADS"] = "1"
os.environ["MKL_NUM_THREADS"] = "1"
os.environ["NUMEXPR_NUM_THREADS"] = "1"

import base64
import ctypes
import dataclasses
import datetime
import errno
import hashlib
import html
import json
import logging
import math
import queue
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import textwrap
import threading
import time
import unicodedata
import warnings
from collections import OrderedDict, deque
from concurrent.futures import ThreadPoolExecutor, as_completed
from dataclasses import dataclass
from logging.handlers import RotatingFileHandler
from pathlib import Path


# ------------------------------------------------------------------
# Matplotlib font cache and conditional import
# ------------------------------------------------------------------

def _aw_system_temp_dir() -> str:
    """The real system temp folder. When the launcher redirects TEMP/TMP to a custom
    folder it passes the original one in AW_SYSTEM_TEMP."""
    base = os.environ.get("AW_SYSTEM_TEMP") or ""
    try:
        if base and os.path.isdir(base):
            return base
    except Exception:
        pass
    return tempfile.gettempdir()


def _drop_matplotlib_hook_tmp_dir(previous: str) -> None:
    """Remove the empty tmpXXXXXXXX folder the PyInstaller matplotlib hook has
    just created under TEMP (the custom one, if set). Called in every mode, so
    light runs that never create AW_mpl_<pid> do not leave it behind either."""
    try:
        if (previous and getattr(sys, "frozen", False)
                and os.path.basename(previous).lower().startswith("tmp")
                and os.path.normcase(os.path.dirname(previous)) == os.path.normcase(tempfile.gettempdir())
                and os.path.isdir(previous) and not os.listdir(previous)):
            shutil.rmtree(previous, ignore_errors=True)
    except Exception:
        pass


_MPL_CACHE_DIR_PREFIX = "AW_mplcache_"
_MPL_CACHE_FONTLIST_MAX_AGE_DAYS = 14.0     # re-scan system fonts at least this often
_MPL_CACHE_UNUSED_DIR_MAX_AGE_DAYS = 30.0   # cache folders of older builds are removed


def _mpl_data_paths_are_stable() -> bool:
    """True when Matplotlib's bundled data sits at the same path on every run: a source
    run, or a PyInstaller onedir build (sys._MEIPASS is the exe folder or its runtime
    subfolder, e.g. _internal). A onefile build unpacks to a fresh _MEI folder each
    time, so a font cache kept between runs would point at bundled fonts that no
    longer exist."""
    if not getattr(sys, "frozen", False):
        return True
    try:
        meipass = os.path.normcase(os.path.realpath(getattr(sys, "_MEIPASS", "") or ""))
        exe_dir = os.path.normcase(os.path.realpath(os.path.dirname(sys.executable)))
        return bool(meipass) and (meipass == exe_dir or meipass.startswith(exe_dir + os.sep))
    except Exception:
        return False


def _prune_unused_mpl_cache_dirs(base: str, keep: str) -> None:
    """Best effort: drop cache folders of other (older) builds that nobody has touched."""
    cutoff = time.time() - _MPL_CACHE_UNUSED_DIR_MAX_AGE_DAYS * 86400.0
    try:
        for name in os.listdir(base):
            path = os.path.join(base, name)
            if (name.startswith(_MPL_CACHE_DIR_PREFIX) and os.path.isdir(path)
                    and os.path.normcase(path) != os.path.normcase(keep)
                    and os.path.getmtime(path) < cutoff):
                shutil.rmtree(path, ignore_errors=True)
    except Exception:
        pass


def _mpl_cache_parent_dirs() -> list:
    """Folders that may hold the persistent cache, best first: %LOCALAPPDATA%\\Aucdtect Wrapper
    (not wiped by temp cleaners), then the real system temp folder as the fallback."""
    parents = []
    local = (os.environ.get("LOCALAPPDATA") or "").strip()
    try:
        if local and os.path.isdir(local):
            parents.append(os.path.join(local, "Aucdtect Wrapper"))
    except Exception:
        pass
    parents.append(_aw_system_temp_dir())
    return parents


def _persistent_mpl_cache_dir() -> str:
    """The shared, writable MPLCONFIGDIR for this build, or "" when a per-run folder
    must be used (onefile build, AW_MPL_CACHE=perrun, no writable folder).

    The cache lives in %LOCALAPPDATA%\\Aucdtect Wrapper\\AW_mplcache_<hash>; if that
    folder is unavailable or not writable, the same folder name is used in the system
    temp folder. The folder name carries a hash of the executable (path, size, mtime),
    so a new build starts with a clean cache. fontlist-*.json older than 14 days is
    deleted so fonts installed later are picked up. Concurrent first runs are safe:
    Matplotlib locks the cache file while it is being written."""
    if (os.environ.get("AW_MPL_CACHE") or "").strip().lower() in ("perrun", "off", "0"):
        return ""
    if not _mpl_data_paths_are_stable():
        return ""
    try:
        override = (os.environ.get("AW_MPL_CACHE_DIR") or "").strip()
        if override:
            candidates = [(override, "")]
        else:
            exe = os.path.realpath(sys.executable if getattr(sys, "frozen", False)
                                   else os.path.abspath(__file__))
            st = os.stat(exe)
            ident = "%s|%d|%d" % (os.path.normcase(exe), st.st_size, int(st.st_mtime))
            key = hashlib.sha1(ident.encode("utf-8", "replace")).hexdigest()[:12]
            candidates = [(os.path.join(parent, _MPL_CACHE_DIR_PREFIX + key), parent)
                          for parent in _mpl_cache_parent_dirs()]
    except Exception:
        return ""
    for target, base in candidates:
        try:
            fresh = not os.path.isdir(target)
            os.makedirs(target, exist_ok=True)
            probe = os.path.join(target, ".w%d" % os.getpid())
            with open(probe, "wb"):
                pass
            os.remove(probe)
            cutoff = time.time() - _MPL_CACHE_FONTLIST_MAX_AGE_DAYS * 86400.0
            for name in os.listdir(target):
                if name.startswith("fontlist-") and name.endswith(".json"):
                    path = os.path.join(target, name)
                    try:
                        if os.path.getmtime(path) < cutoff:
                            os.remove(path)
                    except OSError:
                        pass
            if fresh and base:
                _prune_unused_mpl_cache_dirs(base, target)
            return target
        except Exception:
            continue
    return ""


def _setup_matplotlib_config_dir() -> None:
    """Point MPLCONFIGDIR at a font-cache folder before Matplotlib is imported.

    Source runs and PyInstaller onedir builds share ONE persistent cache
    (AW_mplcache_<hash> in %LOCALAPPDATA%\\Aucdtect Wrapper, or in the system temp
    folder if that is unavailable): the font list is built once instead of on every
    launch. A onefile build unpacks to a new _MEI folder each run, so it uses a
    per-run folder AW_mpl_<pid>, removed at exit; folders left by killed runs are
    removed by cleanup_stale_mpl_dirs()."""
    try:
        previous = os.environ.get("MPLCONFIGDIR") or ""
        stable = _persistent_mpl_cache_dir()
        if stable:
            os.environ["MPLCONFIGDIR"] = stable
            _drop_matplotlib_hook_tmp_dir(previous)
            return
        import atexit
        target = os.path.join(_aw_system_temp_dir(), "AW_mpl_%d" % os.getpid())
        shutil.rmtree(target, ignore_errors=True)   # a recycled PID must not reuse an old cache
        os.makedirs(target, exist_ok=True)
        os.environ["MPLCONFIGDIR"] = target
        atexit.register(shutil.rmtree, target, ignore_errors=True)
        _drop_matplotlib_hook_tmp_dir(previous)
    except Exception:
        pass


import numpy as np
import soundfile as sf

# Matplotlib is used only by the spectrogram paths (PNG export and the live
# preview). Frequency analysis, the shared PNG encoder and the build probes
# never touch it, so they must not pay its import and font-cache cost.
# Every other mode imports Matplotlib.
_LIGHT_MODES = frozenset((
    "--frequency-analysis", "--encode-png", "--png-encoder-info",
    "--text-width-info", "--warm-light",
))
_NEEDS_MPL = not (len(sys.argv) > 1 and sys.argv[1] in _LIGHT_MODES)

if _NEEDS_MPL:
    _setup_matplotlib_config_dir()
    import matplotlib
    matplotlib.use("Agg")
    import matplotlib.ticker as ticker
    from matplotlib.figure import Figure
    from matplotlib.transforms import Bbox
    from matplotlib.colors import BoundaryNorm, ListedColormap, Normalize
    from matplotlib.backends.backend_agg import FigureCanvasAgg
    from mpl_toolkits.axes_grid1 import make_axes_locatable
    try:
        _MPL_VERSION = tuple(int(x) for x in matplotlib.__version__.split(".")[:2])
        if _MPL_VERSION < (3, 6):
            print(
                f"[warning] matplotlib {matplotlib.__version__} detected; "
                f"per-character font fallback in spectrogram titles requires "
                f"matplotlib >= 3.6, otherwise only the first font in the "
                f"fallback list will be used.",
                file=sys.stderr if ("--spectro-preview" in sys.argv or "--warm" in sys.argv) else sys.stdout,
            )
    except Exception:
        pass
else:
    _drop_matplotlib_hook_tmp_dir(os.environ.get("MPLCONFIGDIR") or "")


# ------------------------------------------------------------------
# STFT helpers (NumPy replacement for librosa)
# ------------------------------------------------------------------

def _stft(y: np.ndarray, n_fft: int, hop_length: int, window: str = "hann", center: bool = False) -> np.ndarray:
    y = np.asarray(y, dtype=np.float32)

    if center:
        pad = n_fft // 2
        y = np.pad(y, (pad, pad), mode="reflect")

    if window == "hann":

        win = (0.5 - 0.5 * np.cos(2.0 * np.pi * np.arange(n_fft) / n_fft)).astype(np.float32)
    else:
        win = np.ones(n_fft, dtype=np.float32)

    n_frames = 1 + (len(y) - n_fft) // hop_length
    if n_frames < 1:
        y = np.pad(y, (0, n_fft - len(y)))
        n_frames = 1

    shape = (n_fft, n_frames)
    strides = (y.strides[0], y.strides[0] * hop_length)
    frames = np.lib.stride_tricks.as_strided(y, shape=shape, strides=strides, writeable=False)

    return np.fft.rfft(frames * win[:, None], axis=0)

def _amplitude_to_db(S: np.ndarray, ref=1.0, amin: float = 1e-5, top_db: float = 80.0) -> np.ndarray:
    magnitude = np.abs(S)
    ref_value = np.abs(ref(magnitude)) if callable(ref) else np.abs(ref)

    log_spec = 20.0 * np.log10(np.maximum(amin, magnitude))
    log_spec -= 20.0 * np.log10(np.maximum(amin, ref_value))

    if top_db is not None:
        log_spec = np.maximum(log_spec, log_spec.max() - top_db)

    return log_spec

import sys, io
try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace", line_buffering=True, write_through=True)
    sys.stderr.reconfigure(encoding="utf-8", errors="replace", line_buffering=True, write_through=True)
except Exception:
    try:
        sys.stdout = open(sys.stdout.fileno(), mode="w", encoding="utf-8", buffering=1, errors="replace", newline="\n", closefd=False)
        sys.stderr = open(sys.stderr.fileno(), mode="w", encoding="utf-8", buffering=1, errors="replace", newline="\n", closefd=False)
    except Exception:
        os.environ.setdefault("PYTHONIOENCODING", "utf-8")


# ------------------------------------------------------------------
# Temporary files and disk-full detection
# ------------------------------------------------------------------

PROCESS_ID = os.getpid()

def get_process_temp_wav_path(task_id=None) -> Path:
    suffix = f"_{task_id}" if task_id is not None else ""
    return Path(tempfile.gettempdir()) / f"__aucdtect_{PROCESS_ID}{suffix}_tmp.wav"


def _ascii_temp_wav_path(wav_path: Path) -> Path:
    """Sibling name create_temp_wav() converts into before renaming."""
    return wav_path.with_name(wav_path.name.replace("_tmp.wav", "_tmp_ascii.wav"))


def _remove_track_temp_files(task_id) -> None:
    """Best-effort removal of one track's temp WAV (and its ascii twin)."""
    wav = get_process_temp_wav_path(task_id=task_id)
    for f in (wav, _ascii_temp_wav_path(wav)):
        try:
            if f.exists():
                f.unlink()
        except Exception:
            pass


def _signed_rc(rc):
    """Windows reports a negative exit code (ffmpeg's -28) as an unsigned
    32-bit number (4294967268); show it the way ffmpeg means it."""
    try:
        rc = int(rc)
    except (TypeError, ValueError):
        return rc
    return rc - 2**32 if rc > 2**31 - 1 else rc


def _is_disk_full(rc, err: str = "") -> bool:
    """True when an ffmpeg failure means 'no space left on device' (-28 = ENOSPC)."""
    if _signed_rc(rc) == -28:
        return True
    return "no space left on device" in (err or "").lower()


# Task ids whose temp WAV could not be written because the temp drive is full.
_DISK_FULL_TASKS = set()
_DISK_FULL_LOCK = threading.Lock()
# Task ids of .tak files that FFmpeg rejected as an unsupported TAK codec type
# while Takc.exe is missing (guarded by _DISK_FULL_LOCK, like the set above).
_TAKC_MISSING_TASKS = set()


# ------------------------------------------------------------------
# Decode diagnostics and track notes
# ------------------------------------------------------------------

# Non-fatal decode warnings for successfully converted source FLAC files.
# The warning never changes the auCDtect verdict; it only qualifies its reliability.
_DECODE_WARNINGS = {}
# Information (not a warning) for a FLAC whose only FFmpeg diagnostics are the known
# trailing-ID3v1 ones; see _flac_decode_diagnosis(). task_id -> report text.
_DECODE_INFO = {}
_SOURCE_INFO_WARNINGS = set()
_HASH_WARNINGS = set()
_DECODE_WARNINGS_LOCK = threading.Lock()
_DECODE_FRAME_TOLERANCE = 2  # output PCM frames at TARGET_SR

# libsndfile uses SF_COUNT_MAX when a FLAC STREAMINFO total-samples field is zero.
# That value is an "unknown length" sentinel, not a real frame count.
_SF_UNKNOWN_FRAMES = (1 << 63) - 1


def _is_known_source_frames(source_frames) -> bool:
    """Whether libsndfile's frame count is a real, usable positive sample count."""
    try:
        value = int(source_frames)
    except (TypeError, ValueError, OverflowError):
        return False
    return 0 < value < _SF_UNKNOWN_FRAMES


def _first_ffmpeg_error_line(stderr_text: str) -> str:
    """Return a compact first FFmpeg error line, removing unstable object addresses."""
    for line in (stderr_text or "").splitlines():
        line = line.strip()
        if line:
            line = re.sub(r"\s@\s(?:0x)?[0-9a-fA-F]{6,}", "", line)
            return line[:180]
    return ""


def _expected_resampled_frames(source_frames: int, source_rate: int, target_rate: int | None = None) -> int | None:
    """Expected output frame count, rounded to the nearest frame; None if unknown."""
    try:
        source_frames = int(source_frames)
        source_rate = int(source_rate)
        target_rate = TARGET_SR if target_rate is None else int(target_rate)
        if not _is_known_source_frames(source_frames) or source_rate <= 0 or target_rate <= 0:
            return None
        # Integer half-up rounding avoids Python's ties-to-even behaviour.
        return (source_frames * target_rate + source_rate // 2) // source_rate
    except (TypeError, ValueError, OverflowError):
        return None


# FFmpeg's stderr (-loglevel error, "@ 0x..." addresses removed) when it reaches the 128-byte
# ID3v1 tag that follows the last FLAC frame: the stream decodes completely and then the tag is
# read as if it were another frame. Taken from the six real files of one album (flac_diag.txt,
# FFmpeg n9.1-AW-minimal), all with exit code 0 and a decoded frame count equal to STREAMINFO.
# Exact match only: the first line alone ("invalid sync code") also appears for real damage.
_FFMPEG_TRAILING_ID3V1_STDERR = (
    "[flac] invalid sync code",
    "[flac] invalid frame header",
    "[flac] decode_frame() failed",
    "[aist#0:0/flac] [dec:flac] Decoding error: Invalid data found when processing input",
)

# The report writers add the typed "INFO:" label; this value contains only the message body.
_FLAC_TRAILING_ID3V1_INFO = (
    "FLAC contains a trailing ID3v1 tag. FFmpeg reported an invalid frame sync while reading it; "
    "the decoded sample count matches STREAMINFO. This explains a container quirk and is not a "
    "statement about the integrity of the audio."
)


def _normalized_ffmpeg_lines(stderr_text: str) -> list:
    """All non-empty stderr lines, stripped, with unstable object addresses removed."""
    lines = []
    for line in (stderr_text or "").splitlines():
        line = line.strip()
        if line:
            lines.append(re.sub(r"\s@\s(?:0x)?[0-9a-fA-F]{6,}", "", line))
    return lines


# CRC work is capped: only the last _FLAC_CRC_BUDGET bytes before the tag are examined, and the total
# number of bytes fed to CRC-16 over all candidate frame starts may not exceed that either. A frame
# larger than this (extreme multichannel hi-res) or too many false candidates give "unproven" = WARNING.
_FLAC_CRC_BUDGET = 256 * 1024


def _crc8_flac(data: bytes) -> int:
    crc = 0
    for byte in data:
        crc ^= byte
        for _ in range(8):
            crc = ((crc << 1) ^ 0x07) & 0xFF if crc & 0x80 else (crc << 1) & 0xFF
    return crc


_CRC16_FLAC_TABLE = []
for _i in range(256):
    _c = _i << 8
    for _ in range(8):
        _c = ((_c << 1) ^ 0x8005) & 0xFFFF if _c & 0x8000 else (_c << 1) & 0xFFFF
    _CRC16_FLAC_TABLE.append(_c)


def _crc16_flac(data: bytes) -> int:
    crc = 0
    table = _CRC16_FLAC_TABLE
    for byte in data:
        crc = ((crc << 8) & 0xFFFF) ^ table[(crc >> 8) ^ byte]
    return crc


def _flac_frame_header_length(buf: bytes, pos: int) -> int:
    """Length in bytes of a CRC-8-valid FLAC frame header starting at buf[pos], else 0."""
    try:
        if buf[pos] != 0xFF or (buf[pos + 1] & 0xFE) != 0xF8:
            return 0
        block_code = buf[pos + 2] >> 4
        rate_code = buf[pos + 2] & 0x0F
        if block_code == 0 or rate_code == 15 or (buf[pos + 3] & 0x01):
            return 0
        lead = buf[pos + 4]
        if lead < 0x80:
            number_len = 1
        elif 0xC0 <= lead < 0xFE:
            number_len = 2 + (lead >= 0xE0) + (lead >= 0xF0) + (lead >= 0xF8) + (lead >= 0xFC)
        elif lead == 0xFE:
            number_len = 7
        else:
            return 0
        length = 4 + number_len
        length += 1 if block_code == 6 else 2 if block_code == 7 else 0
        length += 1 if rate_code == 12 else 2 if rate_code in (13, 14) else 0
        if _crc8_flac(buf[pos:pos + length]) != buf[pos + length]:
            return 0
        return length + 1
    except IndexError:
        return 0


def _id3v1_follows_last_flac_frame(path: Path) -> bool:
    """True only when the file ends with a 128-byte ID3v1 tag ("TAG") and the bytes right before
    it end with a complete FLAC frame.

    "Complete frame" means: some earlier position holds a frame header with a valid CRC-8 and the
    CRC-16 over everything from that header up to the last two bytes before the tag equals those two
    bytes. Garbage between the last audio frame and the tag fails this (a random block cannot carry
    both CRCs; zero padding is rejected separately, see below), so FFmpeg's sync error is then not attributable to the tag alone. Only this one
    confirmed layout is recognised; ID3v2 and other trailers are not.
    """
    try:
        with open(path, "rb") as handle:
            handle.seek(0, os.SEEK_END)
            size = handle.tell()
            if size < 128 + 12:
                return False
            tag_start = size - 128
            handle.seek(tag_start)
            if handle.read(3) != b"TAG":
                return False
            start = max(0, tag_start - _FLAC_CRC_BUDGET)
            handle.seek(start)
            buf = handle.read(tag_start - start)
    except OSError:
        return False
    end = len(buf)
    if end < 12:
        return False
    if buf[end - 1] == 0:
        # FLAC's CRC-16 starts at 0 and has no final XOR, so zero bytes appended after a complete
        # frame still verify (a frame plus zero padding looks like a frame). A last byte of 0x00 is
        # therefore ambiguous: it is either zero padding or a frame whose CRC ends in 0x00 (1 in
        # 256). Treat it as unproven; the result is the conservative warning.
        return False
    stored_crc = (buf[end - 2] << 8) | buf[end - 1]
    budget = _FLAC_CRC_BUDGET
    pos = buf.rfind(b"\xff", 0, end - 8)
    while pos != -1:
        header_len = _flac_frame_header_length(buf, pos)
        if header_len and pos + header_len + 2 <= end:
            cost = end - 2 - pos
            if cost > budget:
                return False  # would exceed the CRC work cap: unproven, keep the warning
            budget -= cost
            if _crc16_flac(buf[pos:end - 2]) == stored_crc:
                return True
        pos = buf.rfind(b"\xff", 0, pos)
    return False


def _has_trailing_id3v1(path: Path) -> bool:
    """Kept for compatibility: see _id3v1_follows_last_flac_frame()."""
    return _id3v1_follows_last_flac_frame(path)


def _flac_decode_diagnosis(src: Path, wav_path: Path, ffmpeg_stderr: str) -> tuple[list, bool, str]:
    """Return (decode warning reasons, source metadata problem, information text).

    This deliberately runs only for FLAC. FFmpeg is invoked with -loglevel error,
    so any stderr line on an otherwise successful conversion is worth surfacing.
    Independently, the decoded WAV frame count is checked against FLAC STREAMINFO
    as exposed by libsndfile. An unreadable/incomplete STREAMINFO is reported as a
    separate source-info warning, not mislabeled as a decode warning.

    Three outcomes for FFmpeg's stderr: empty (nothing to report), exactly the known
    trailing-ID3v1 diagnostics (information, no warning) or anything else (warning, as
    before). The information case needs ALL of: an ID3v1 tag at the very end of the file that directly
    follows a complete CRC-verified FLAC frame (foreign bytes in between rule it out; the CRC work is capped, see _FLAC_CRC_BUDGET), exactly the
    known stderr lines, a readable STREAMINFO with a known sample count, and a
    decoded frame count within _DECODE_FRAME_TOLERANCE of it. Any other combination, an
    unknown line or a CRC-style message included, keeps the warning.
    """
    reasons = []
    source_info_problem = False
    stderr_lines = _normalized_ffmpeg_lines(ffmpeg_stderr)
    ffmpeg_message = _first_ffmpeg_error_line(ffmpeg_stderr)

    try:
        source_info = sf.info(str(src))
        source_frames = int(getattr(source_info, "frames", 0) or 0)
        source_rate = int(getattr(source_info, "samplerate", 0) or 0)
        source_channels = int(getattr(source_info, "channels", 0) or 0)
        if source_rate <= 0 or source_channels <= 0:
            source_info_problem = True
            logger.debug(
                "FLAC source metadata is incomplete for %s (frames=%s, rate=%s, channels=%s)",
                src, source_frames, source_rate, source_channels,
            )
    except Exception as exc:
        logger.debug("FLAC decode check: could not read FLAC source metadata for %s: %s", src, exc)
        source_frames = source_rate = 0
        source_info_problem = True

    # A zero STREAMINFO total-samples field can legitimately mean that the
    # exact stream length is unspecified. Do not call that a metadata failure;
    # compare frame counts only when a positive source frame count is available.
    frames_match = False
    expected_frames = _expected_resampled_frames(source_frames, source_rate)
    if expected_frames is not None:
        try:
            actual_frames = int(sf.info(str(wav_path)).frames)
        except Exception as exc:
            logger.debug("FLAC decode check: could not read converted WAV %s: %s", wav_path, exc)
            actual_frames = None
        if actual_frames is not None:
            if abs(actual_frames - expected_frames) > _DECODE_FRAME_TOLERANCE:
                reasons.append(
                    "decoded frame count differs from the source header "
                    f"(expected {expected_frames}, got {actual_frames} at {TARGET_SR} Hz)"
                )
            else:
                frames_match = True

    info = ""
    if stderr_lines:
        if (tuple(stderr_lines) == _FFMPEG_TRAILING_ID3V1_STDERR
                and frames_match and not source_info_problem
                and _id3v1_follows_last_flac_frame(src)):
            info = _FLAC_TRAILING_ID3V1_INFO
        else:
            reasons.insert(0, "FFmpeg reported a decoding error: " + ffmpeg_message)
    return reasons, source_info_problem, info


def _flac_decode_warning_reasons(src: Path, wav_path: Path, ffmpeg_stderr: str) -> tuple[list, bool]:
    """Return (decode warning reasons, source metadata problem); see _flac_decode_diagnosis()."""
    reasons, source_info_problem, _info = _flac_decode_diagnosis(src, wav_path, ffmpeg_stderr)
    return reasons, source_info_problem


def _record_decode_warning(task_id, src: Path, wav_path: Path, ffmpeg_stderr: str) -> None:
    """Record a FLAC-only warning after a usable temporary WAV has been installed."""
    if task_id is None or src.suffix.lower() != ".flac":
        return
    try:
        reasons, source_info_problem, info = _flac_decode_diagnosis(src, wav_path, ffmpeg_stderr)
        with _DECODE_WARNINGS_LOCK:
            if reasons:
                _DECODE_WARNINGS[task_id] = reasons
            else:
                _DECODE_WARNINGS.pop(task_id, None)
            if info:
                _DECODE_INFO[task_id] = info
            else:
                _DECODE_INFO.pop(task_id, None)
            if source_info_problem:
                _SOURCE_INFO_WARNINGS.add(task_id)
            else:
                _SOURCE_INFO_WARNINGS.discard(task_id)
    except Exception as exc:
        # The diagnostic itself must never turn a successful conversion into a failure.
        logger.debug("FLAC decode check failed for %s: %s", src, exc)


def _get_decode_warning(task_id) -> list:
    with _DECODE_WARNINGS_LOCK:
        return list(_DECODE_WARNINGS.get(task_id, []))


def _get_source_info_warning(task_id) -> bool:
    with _DECODE_WARNINGS_LOCK:
        return task_id in _SOURCE_INFO_WARNINGS


def _get_decode_info(task_id) -> str:
    with _DECODE_WARNINGS_LOCK:
        return _DECODE_INFO.get(task_id, "")


def _pop_decode_warning(task_id) -> list:
    with _DECODE_WARNINGS_LOCK:
        _SOURCE_INFO_WARNINGS.discard(task_id)
        _DECODE_INFO.pop(task_id, None)
        return _DECODE_WARNINGS.pop(task_id, [])


def _get_hash_warning(task_id) -> bool:
    with _DECODE_WARNINGS_LOCK:
        return task_id in _HASH_WARNINGS


def _pop_hash_warning(task_id) -> bool:
    with _DECODE_WARNINGS_LOCK:
        had_warning = task_id in _HASH_WARNINGS
        _HASH_WARNINGS.discard(task_id)
        return had_warning


def _format_decode_warning(reasons: list) -> str:
    """Format FLAC decode diagnostics compactly for the track report."""
    ffmpeg_detail = ""
    frame_detail = ""
    other_details = []

    for raw_reason in reasons or []:
        reason = str(raw_reason or "").strip()
        if not reason:
            continue

        ffmpeg_prefix = "FFmpeg reported a decoding error:"
        if reason.startswith(ffmpeg_prefix):
            ffmpeg_detail = reason[len(ffmpeg_prefix):].strip()
            if ffmpeg_detail.lower().startswith("[flac]"):
                ffmpeg_detail = ffmpeg_detail[6:].strip()
            continue

        frame_match = re.search(
            r"expected\s+(\d+),\s+got\s+(\d+)\s+at\s+(\d+)\s+Hz",
            reason,
            flags=re.IGNORECASE,
        )
        if "decoded frame count differs" in reason.lower() and frame_match:
            expected, actual, sample_rate = map(int, frame_match.groups())
            frame_detail = f"{actual}/{expected} frames ({sample_rate / 1000:g} kHz)"
            continue

        other_details.append(reason)

    details = []
    if ffmpeg_detail:
        details.append(ffmpeg_detail.rstrip(".; "))
    if frame_detail:
        details.append(frame_detail)
    details.extend(other_details)
    if not details:
        details.append("decode problem")

    return "FLAC: " + "; ".join(details) + "; auCDtect may be unreliable."


NOTE_SOURCE_INFO_FAILED = "FLAC source metadata could not be read"
NOTE_DURATION_UNKNOWN = "Duration unavailable"
NOTE_SPECTROGRAM_FAILED = "Spectrogram unavailable"
NOTE_HASH_FAILED = "SHA-256 could not be calculated; a placeholder hash was used"
NOTE_CONVERSION_FAILED = "Audio conversion failed; auCDtect analysis was not run"
NOTE_DISK_FULL = "Temporary storage ran out of space; audio conversion was not completed"
NOTE_TAKC_REQUIRED = "TAK stream type is not supported by bundled FFmpeg; Takc.exe is required"
NOTE_ANALYSIS_FAILED = "auCDtect analysis failed or returned no valid result"
NOTE_ANALYSIS_STEREO_FALLBACK = (
    "auCDtect crashed on multichannel PCM; this verdict is from an FFmpeg stereo downmix"
)
NOTE_PROCESSING_FAILED = "Track processing failed unexpectedly"


def _format_track_note(note: str) -> str:
    """Normalize a concise per-track note for TXT/HTML report output."""
    note = str(note or "").strip()
    if not note:
        return ""
    return note if note.endswith((".", "!", "?")) else note + "."


MSG_WARNING = "warning"
MSG_INFO = "info"


def _wrap_track_message(text: str, kind: str = MSG_WARNING, width: int = 100) -> list:
    """Wrap a typed per-track message with a hanging indent."""
    text = str(text or "").strip()
    if not text:
        return []
    if kind == MSG_INFO:
        first_prefix = "    INFO: "
    elif kind == MSG_WARNING:
        first_prefix = "    ! "
    else:
        raise ValueError(f"Unsupported track message kind: {kind!r}")
    continuation_prefix = "      "
    content_width = max(40, int(width) - len(first_prefix))
    wrapped = textwrap.wrap(
        text,
        width=content_width,
        break_long_words=False,
        break_on_hyphens=False,
    ) or [text]
    return [first_prefix + wrapped[0]] + [continuation_prefix + line for line in wrapped[1:]]


def _wrap_track_warning(text: str, width: int = 100) -> list:
    """Backward-compatible warning formatter; new code uses _wrap_track_message()."""
    return _wrap_track_message(text, MSG_WARNING, width)


def _track_report_messages(entry: dict) -> list:
    """Return ordered (kind, text) messages for one track, shared by TXT and HTML."""
    messages = []
    if entry.get("decode_warning"):
        messages.append((MSG_WARNING, _format_decode_warning(entry["decode_warning"])))
    if entry.get("decode_info"):
        messages.append((MSG_INFO, str(entry["decode_info"])))
    for note in entry.get("notes", ()):
        formatted_note = _format_track_note(note)
        if formatted_note:
            messages.append((MSG_WARNING, formatted_note))
    return messages


def _render_track_message_html(kind: str, text: str) -> str:
    """Render one typed HTML report row. INFO deliberately has no warning class or glyph."""
    if kind == MSG_INFO:
        return (
            "<tr><td class='track-info' colspan='4'><div class='track-info-text'>"
            f"INFO: {html.escape(str(text))}</div></td></tr>"
        )
    if kind == MSG_WARNING:
        return (
            "<tr><td class='track-warning' colspan='4'><div class='track-warning-text'>"
            f"! {html.escape(str(text))}</div></td></tr>"
        )
    raise ValueError(f"Unsupported track message kind: {kind!r}")


# ------------------------------------------------------------------
# Temp disk reservation and stale file cleanup
# ------------------------------------------------------------------

class _TempDiskGate:
    """Keeps parallel workers from filling the temp drive.

    Every worker converts its track to a temp WAV (about 10 MB per minute of
    audio) in the system temp folder. With --jobs 0 a whole folder converts at
    once, and a long or large folder can use up the free space on that drive:
    ffmpeg then fails with -28 (no space left on device). A worker therefore
    reserves the estimated WAV size first and waits while the free space,
    minus what the running workers still have to write, would not cover it.
    A lone worker is never held back, so this can slow a run down but never
    stop it."""

    MARGIN = 256 * 1024 * 1024   # always keep this much free on top of the estimate

    def __init__(self):
        self._cond = threading.Condition()
        self._reserved = {}      # task id -> estimated WAV bytes

    def _outstanding(self) -> int:
        """Bytes the reserving workers have still to write (estimate minus
        what is already on disk for them)."""
        total = 0
        for idx, est in self._reserved.items():
            wav = get_process_temp_wav_path(task_id=idx)
            written = 0
            for f in (wav, _ascii_temp_wav_path(wav)):
                try:
                    written = max(written, f.stat().st_size)
                except OSError:
                    pass
            total += max(0, est - written)
        return total

    def acquire(self, idx, est_bytes: int) -> None:
        if est_bytes <= 0:
            return
        with self._cond:
            waited = False
            while self._reserved:
                try:
                    free = shutil.disk_usage(tempfile.gettempdir()).free
                except OSError:
                    break
                if free - self._outstanding() >= est_bytes + self.MARGIN:
                    break
                if not waited:
                    waited = True
                    logger.info(
                        "temp disk gate: track %s waits for free space in %s "
                        "(free %d MB, needs about %d MB)",
                        idx, tempfile.gettempdir(), free // (1024 * 1024),
                        est_bytes // (1024 * 1024),
                    )
                self._cond.wait(timeout=1.0)
            self._reserved[idx] = int(est_bytes)

    def release(self, idx) -> None:
        with self._cond:
            if self._reserved.pop(idx, None) is not None:
                self._cond.notify_all()


_TEMP_DISK_GATE = _TempDiskGate()


def _estimate_temp_wav_bytes(src: Path, duration_s: float) -> int:
    """Rough size of the temp WAV for one track (PCM S16LE, 44.1 kHz, stereo)."""
    try:
        if duration_s and duration_s > 0:
            return int(duration_s * TARGET_SR * TARGET_CHANNELS * 2 * 1.05)
        return int(src.stat().st_size * 3)
    except Exception:
        return 0


def _pid_alive(pid: int) -> bool:
    """True if a process with this PID is running (or cannot be told apart)."""
    if pid == os.getpid():
        return True
    try:
        if sys.platform == "win32":
            k32 = ctypes.WinDLL("kernel32", use_last_error=True)
            k32.OpenProcess.restype = ctypes.c_void_p
            k32.OpenProcess.argtypes = [ctypes.c_ulong, ctypes.c_int, ctypes.c_ulong]
            k32.GetExitCodeProcess.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_ulong)]
            k32.CloseHandle.argtypes = [ctypes.c_void_p]
            handle = k32.OpenProcess(0x1000, 0, pid)   # PROCESS_QUERY_LIMITED_INFORMATION
            if not handle:
                # ERROR_ACCESS_DENIED: the process exists, we just may not open it.
                return ctypes.get_last_error() == 5
            code = ctypes.c_ulong(0)
            ok = k32.GetExitCodeProcess(handle, ctypes.byref(code))
            k32.CloseHandle(handle)
            return (not ok) or code.value == 259        # STILL_ACTIVE
        os.kill(pid, 0)
        return True
    except ProcessLookupError:
        return False
    except Exception:
        return True   # unsure: treat as alive so nothing is deleted by mistake


_STALE_TEMP_WAV_RE = re.compile(r"^__aucdtect_(\d+)(?:_\d+)?_tmp(?:_ascii)?\.wav$")


def cleanup_stale_temp_wavs() -> int:
    """Delete temp WAVs left in the temp folder by runs that were killed
    (launcher Stop, closed window, crash, power loss) and so never reached
    their own cleanup. Only files whose owning PID is no longer running are
    removed, so a concurrently running instance is never touched."""
    removed = 0
    try:
        candidates = list(Path(tempfile.gettempdir()).glob("__aucdtect_*.wav"))
    except Exception:
        return 0
    for f in candidates:
        m = _STALE_TEMP_WAV_RE.match(f.name)
        if not m:
            continue
        try:
            pid = int(m.group(1))
        except ValueError:
            continue
        if _pid_alive(pid):
            continue
        try:
            f.unlink()
            removed += 1
        except Exception:
            pass
    return removed


_STALE_PREVIEW_DIR_RE = re.compile(r"^AW_spectro_preview_(\d+)_")


def cleanup_stale_preview_stores() -> int:
    """Remove raw-STFT cache folders left by preview processes that were killed
    (the launcher hard-kills the process tree when the preview window closes, so
    the process never reaches its own cleanup). Only folders whose owning PID is
    no longer running are removed."""
    removed = 0
    try:
        candidates = [d for d in Path(tempfile.gettempdir()).glob("AW_spectro_preview_*") if d.is_dir()]
    except Exception:
        return 0
    for d in candidates:
        m = _STALE_PREVIEW_DIR_RE.match(d.name)
        if not m or _pid_alive(int(m.group(1))):
            continue
        shutil.rmtree(d, ignore_errors=True)
        if not d.exists():
            removed += 1
    return removed


_STALE_MPL_DIR_RE = re.compile(r"^AW_mpl_(\d+)$")


def cleanup_stale_mpl_dirs() -> int:
    """Remove matplotlib cache folders left in the system temp folder by runs that
    were killed. Only folders whose owning PID is no longer running are removed."""
    removed = 0
    try:
        candidates = [d for d in Path(_aw_system_temp_dir()).glob("AW_mpl_*") if d.is_dir()]
    except Exception:
        return 0
    for d in candidates:
        m = _STALE_MPL_DIR_RE.match(d.name)
        if not m or _pid_alive(int(m.group(1))):
            continue
        shutil.rmtree(d, ignore_errors=True)
        if not d.exists():
            removed += 1
    return removed


# ------------------------------------------------------------------
# Application base path
# ------------------------------------------------------------------

if getattr(sys, "frozen", False):
    BASE_PATH = Path(sys.executable).parent
else:
    BASE_PATH = Path(__file__).parent.resolve()


def _resolve_log_dir(base_path: Path) -> Path:
    """Folder for AW_debug.log and AW_crash.log.

    Portable build: next to the program, exactly as before. Microsoft Store
    (MSIX) build: the install folder (...\\WindowsApps\\...) is read-only, so
    the logs go to %LOCALAPPDATA%\\Aucdtect Wrapper\\Logs instead; the same
    fallback applies to any other install folder that is not writable.
    AW_LOG_DIR overrides both (the launcher or a test harness may set it).
    In an MSIX package Windows may virtualize AppData: files the app newly creates
    there can land in a private per-package store
    (%LOCALAPPDATA%\\Packages\\<PFN>\\LocalCache\\Local\\...) that is merged into the
    app's view of AppData. The code below works either way; where the files really
    end up is confirmed only on an installed test package.
    """
    override = os.environ.get("AW_LOG_DIR", "").strip()
    candidates = []
    if override:
        candidates.append(Path(override))
    else:
        packaged = "\\windowsapps\\" in str(base_path).lower().replace("/", "\\") + "\\"
        if not packaged and os.access(str(base_path), os.W_OK):
            return base_path
        local = os.environ.get("LOCALAPPDATA", "").strip()
        if local:
            candidates.append(Path(local) / "Aucdtect Wrapper" / "Logs")
    for cand in candidates:
        try:
            cand.mkdir(parents=True, exist_ok=True)
            return cand
        except Exception:
            continue
    return base_path


LOG_DIR = _resolve_log_dir(BASE_PATH)


# ------------------------------------------------------------------
# Runtime configuration
# ------------------------------------------------------------------
# All CLI-settable run options live on CFG. It is mutated, never rebound,
# so no function needs a `global` statement.

@dataclass
class Config:
    jobs: int = 1
    spectrogram_for_all: bool = False

    # Skip auCDtect entirely: only export spectrograms from the source files.
    # Takes priority over spectrogram_for_all.
    spectro_only_mode: bool = False

    # Run auCDtect only: no spectrogram is rendered at all (neither the
    # automatic ones for MPEG/UNKNOWN tracks nor --spectro-all). The HTML
    # report is still written, without its Spectrograms section.
    aucdtect_only_mode: bool = False

    # Write nothing next to the audio files (no report, no PNGs);
    # console and --protocol output only.
    no_files_mode: bool = False

    protocol_enabled: bool = False
    verbose: bool = False

    # Colour theme of the HTML report: "dark" (default) or "light". Only the page
    # colours change; the canonical log embedded in the file and its hash do not.
    report_theme: str = "dark"

    # Report format: "html" (default) or "txt". Exactly one file per folder is written; the txt holds the
    # canonical log followed by its SHA-256 line, the same hash the HTML prints at the bottom.
    log_format: str = "html"

    # When True, run_cmd_try_extended() does not retry with extended-length / 8.3 paths.
    skip_path_fallbacks: bool = False

    # Extra lossless PNG optimization with oxipng (CLI: --optimize-png, launcher
    # setting "PNG optimization via oxipng"). Off by default: PNGs are written
    # by Pillow only, which is faster. Pixel data is identical either way.
    optimize_png: bool = False


CFG = Config()


# ------------------------------------------------------------------
# Logging
# ------------------------------------------------------------------
# logger.debug() output is silent by default and appears only with --verbose/--debug.

logger = logging.getLogger("aucdtect_wrapper")
logger.setLevel(logging.DEBUG)
logger.propagate = False


def configure_logging(verbose: bool, base_path: Path = LOG_DIR) -> None:
    """(Re)configure the module logger. Safe to call multiple times."""
    logger.handlers.clear()

    console = logging.StreamHandler(sys.stderr)
    console.setLevel(logging.DEBUG if verbose else logging.WARNING)
    console.setFormatter(logging.Formatter("[%(levelname)s] %(message)s"))
    logger.addHandler(console)

    try:
        log_file = base_path / "AW_debug.log"
        file_handler = RotatingFileHandler(
            log_file,
            maxBytes=5 * 1024 * 1024,
            backupCount=3,
            encoding="utf-8",
            delay=True,
        )
        # Without --verbose the file gets INFO and above (the few logger.info() records, such as the
        # FLAC trailing-ID3v1 note, are rare and meant to be kept; debug output stays --verbose only);
        # the console stays at WARNING. delay=True means the file isn't created unless something is logged.
        file_handler.setLevel(logging.DEBUG if verbose else logging.INFO)
        file_handler.setFormatter(
            logging.Formatter("%(asctime)s [%(levelname)s] %(name)s: %(message)s")
        )
        logger.addHandler(file_handler)
    except Exception:
        # Log file not writable (e.g. read-only install dir): console only.
        pass


configure_logging(verbose=False)


# ------------------------------------------------------------------
# Console table and launcher protocol
# ------------------------------------------------------------------


_TABLE_HEADER_PRINTED = False

def print_waiting():
    print("\nWaiting...\n")

def print_table_header():
    global _TABLE_HEADER_PRINTED
    if _TABLE_HEADER_PRINTED:
        return

    print("#   Track                           Duration   Result             Processed")
    print("--  ------------------------------  --------   ----------------   ---------------")
    _TABLE_HEADER_PRINTED = True

def print_table_row(idx: int, title: str, dur: str, label: str, conf: int, percent: int,
                    note: str = ""):
    title = unicodedata.normalize("NFC", title or "")

    def safe_console(s: str) -> str:
        try:
            encoding = sys.stdout.encoding or "utf-8"
            return s.encode(encoding, errors="replace").decode(encoding, errors="replace")
        except Exception:
            return s.encode("cp1251", errors="replace").decode("cp1251", errors="replace")

    if label == "error":
        result = f"ERROR: {note}" if note else "ERROR"
    elif label == "UNKNOWN":
        result = "UNKNOWN"
    elif label == "SPECTRUM":
        result = "SPECTRUM"
    else:
        if conf < 100:
            result = f"{label}: {conf:>3}%"
        else:
            result = f"{label}:{conf:>4}%"

    if percent < 100:
        percent_str = f" {percent:>3}%"
    else:
        percent_str = f"{percent:>4}%"

    # Use terminal display-cell width rather than Python character count so
    # CJK/wide Unicode titles do not shift the following columns.
    title_safe = _truncate_visible(safe_console(title), 30, suffix="...")
    title_column = pad_unicode(title_safe, 30)
    result_safe = pad_unicode(safe_console(result), 16)

    print(f"{idx:<3} {title_column}  {dur:<8}   {result_safe}  -{percent_str}")

def emit_protocol(line: str):
    if not CFG.protocol_enabled:
        return
    with _PROTOCOL_LOCK:
        sys.stdout.write(line + "\n")
        sys.stdout.flush()

def emit_track_start(index: int, filename: str):
    emit_protocol(f"@TRACK_START|{index}|{filename}")

def emit_track_progress(index: int, percent: int):
    emit_protocol(f"@TRACK_PROGRESS|{index}|{percent}")


def emit_track_warn(index: int, code: str):
    """Emit a non-fatal track warning before its DONE event; older launchers ignore it."""
    emit_protocol(f"@TRACK_WARN|{index}|{code}")

def emit_track_done(index: int, label: str, confidence: float):
    emit_protocol(f"@TRACK_DONE|{index}|{label}|{confidence:.0f}")

def emit_track_spectro(index: int):
    """A PNG for this track has just been written (sent before the track's DONE line)."""
    emit_protocol(f"@TRACK_SPECTRO|{index}")

def emit_track_report(path):
    """Full path of the HTML report just written for a folder (the launcher offers one per folder)."""
    emit_protocol(f"@TRACK_REPORT|{path}")


# ------------------------------------------------------------------
# External tools and global constants
# ------------------------------------------------------------------

# External helper executables live in the tools folder next to AW.exe. For backward
# compatibility each one is also accepted directly next to AW.exe (old layout).
TOOLS_PATH = BASE_PATH / "tools"


def _resolve_tool(file_name: str) -> Path:
    """Locate one external helper: tools\\<file_name> first, then next to AW.exe.
    Every tool is resolved on its own. When it is in neither place, the tools\\ path
    is returned, so a "missing" message names the recommended location."""
    for folder in (TOOLS_PATH, BASE_PATH):
        candidate = folder / file_name
        try:
            if candidate.is_file():
                return candidate
        except OSError:
            pass
    return TOOLS_PATH / file_name


AUCDTECT_PATH = _resolve_tool("auCDtect.exe")
AUCDTECT_CMD  = str(AUCDTECT_PATH)

FFMPEG_CMD  = str(_resolve_tool("ffmpeg.exe"))
FFPROBE_CMD = str(_resolve_tool("ffprobe.exe"))
# Original Takc.exe is supplied as a separate third-party component in tools/.
# FFmpeg handles supported TAK streams first; Takc is used only when the bundled
# FFmpeg cannot decode a TAK variant. The adjacent-file fallback preserves older
# portable layouts, but there is no user-selectable decoder path.
TAKC_CMD = str(_resolve_tool("Takc.exe"))


def _ffmpeg_decode_loglevel(src: Path, *, use_takc: bool = False) -> str:
    """Expose FFmpeg's AV_LOG_WARNING TAK capability diagnostic only for native TAK input.

    FFmpeg reports an unimplemented TAK codec type with WARNING severity. The
    normal "error" level suppresses that line, so the caller cannot distinguish
    an unsupported TAK variant from an ordinary decode failure. Other inputs,
    and the WAV stream produced by Takc.exe, keep the quieter error level.
    """
    return "warning" if src.suffix.lower() == ".tak" and not use_takc else "error"


# FFmpeg's native TAK decoder uses avpriv_report_missing_feature() for codec
# types it does not implement. This exact diagnostic distinguishes an
# unsupported TAK stream type from CRC errors, truncation and other damage.
_TAK_UNSUPPORTED_CODEC_RE = re.compile(
    # Upstream FFmpeg uses avpriv_report_missing_feature(); older branches
    # used "unsupported codec: N". The known TAK codec types not handled by
    # the native decoder are 0, 1 and 3. Do not classify reserved values 5-7
    # or generic decode failures as a missing Takc dependency.
    r"(?:\bTAK codec type\s+[013]\s+is not implemented\b"
    r"|\bunsupported codec:\s*[013]\b)",
    re.IGNORECASE,
)
_TAKC_REQUIRED_NOTICE_LOCK = threading.Lock()
_TAKC_REQUIRED_NOTICE_SENT = False


def _is_unsupported_tak_codec_error(error_text: str) -> bool:
    return bool(_TAK_UNSUPPORTED_CODEC_RE.search(error_text or ""))


def _notify_takc_required(src: Path) -> None:
    """Notify the launcher once when FFmpeg explicitly rejects a TAK codec type.

    Normal analysis uses the existing line protocol on stdout. The isolated
    binary Preview uses stdout for AWSP, so its notification is sent on stderr.
    """
    global _TAKC_REQUIRED_NOTICE_SENT
    if src.suffix.lower() != ".tak" or Path(TAKC_CMD).is_file():
        return
    with _TAKC_REQUIRED_NOTICE_LOCK:
        if _TAKC_REQUIRED_NOTICE_SENT:
            return
        _TAKC_REQUIRED_NOTICE_SENT = True

    source_path = str(src)
    if CFG.protocol_enabled:
        emit_protocol(f"@TAK_REQUIRED|{source_path}")
    else:
        try:
            sys.stderr.write(f"AW_TAK_REQUIRED|{source_path}\n")
            sys.stderr.flush()
        except Exception:
            pass
    logger.warning(
        "FFmpeg does not implement this TAK codec type and Takc.exe is missing: %s",
        src,
    )

UNIFONT_PATH = BASE_PATH / "unifont.otf"
UNIFONT_AVAILABLE = False
if _NEEDS_MPL:
    try:
        if UNIFONT_PATH.exists():
            import matplotlib.font_manager as _fm
            _fm.fontManager.addfont(str(UNIFONT_PATH))
            UNIFONT_AVAILABLE = True
    except Exception:
        UNIFONT_AVAILABLE = False

_AUCDTECT_BANNER_RE = re.compile(
    rb"auCDtect:\s*CD records authenticity detector,\s*version\s*[0-9]+(?:\.[0-9]+)*"
)
_AUCDTECT_VERSION_RE = re.compile(rb"version\s*([0-9]+(?:\.[0-9]+)*)")

_aucdtect_version_cache = None
_aucdtect_banner_cache = None

def get_aucdtect_info(default_version: str = "unknown") -> tuple:
    """Returns (version, full_banner_text), extracted directly from the auCDtect.exe binary.

    Cached after the first call so we only read/scan the binary once per process.
    """
    global _aucdtect_version_cache, _aucdtect_banner_cache
    if _aucdtect_version_cache is not None:
        return _aucdtect_version_cache, _aucdtect_banner_cache

    version = default_version
    banner = f"auCDtect: CD records authenticity detector, version {default_version}"

    try:
        data = AUCDTECT_PATH.read_bytes()
        m_banner = _AUCDTECT_BANNER_RE.search(data)
        if m_banner:
            banner = m_banner.group(0).decode("ascii", errors="ignore")
            m_ver = _AUCDTECT_VERSION_RE.search(m_banner.group(0))
            if m_ver:
                version = m_ver.group(1).decode("ascii")
    except Exception as e:
        logger.debug("get_aucdtect_info: could not read %s: %s", AUCDTECT_PATH, e)

    _aucdtect_version_cache = version
    _aucdtect_banner_cache = banner
    return version, banner


TARGET_SR = 44100
TARGET_CHANNELS = 2

# Placeholder for the report header; process_folder() overwrites it with real counts.
DEFAULT_CONVERSION_STR = "ffmpeg, PCM S16LE 44.1 kHz, no dither"

SUSPECT_DIR_NAME = "review_spectrograms"

SUPPORTED_EXT = (".flac", ".wav", ".wave", ".m4a", ".mp3", ".aac", ".ogg", ".opus", ".alac", ".ape", ".aiff", ".aif", ".wv", ".tta", ".tak", ".mp4", ".mpg", ".wma", ".dsf", ".dff",
                 ".mka", ".mkv", ".ac3", ".eac3", ".ec3", ".dts", ".dtshd", ".thd", ".truehd", ".mlp",
                 ".shn", ".mpc", ".mp1", ".mp2", ".w64", ".caf", ".avi", ".latm", ".loas",
                 ".vob", ".m2ts", ".mts", ".ts")

# STFT: 4096/1024 at 44.1 kHz = ~10.75 Hz/bin, ~23 ms/frame.
FFT_N = 4096
HOP = 1024

CLIP_DB_MIN = -120.0

# Live preview frames are normalised to the loudest column seen so far. Early in a
# track that maximum is far below the final one (measured on a hi-res album: 0-31 dB,
# median 17 dB), so the first column and the noise floor - above all the wide
# ultrasonic band of hi-res files - are drawn too bright and darken as louder audio
# arrives. Live frames therefore never use a reference below this level, in dB
# relative to a full-scale sine (peak magnitude FFT_N / 4 with the Hann window).
# The final loudest bin of those tracks sat between -6.6 and +2.2 dB (median -2.0),
# so -4 dB keeps the live picture within ~6 dB of the final one from the first frame.
# The final frame still normalises to the real maximum of the whole track.
PREVIEW_LIVE_REFERENCE_FLOOR_DB = -4.0
PREVIEW_LIVE_REFERENCE_FLOOR = (FFT_N / 4.0) * (10.0 ** (PREVIEW_LIVE_REFERENCE_FLOOR_DB / 20.0))

# Fixed PNG crop margins (px), so image size and plot position don't depend
# on tick label widths or the title.
SC_CROP_LEFT_PX = 100     # y-axis labels (up to 4 digits + " kHz")
SC_CROP_RIGHT_PX = 90     # past the colorbar: its dB labels
SC_CROP_TOP_PX = 78       # two-line title (~20 px of black above the text)
SC_CROP_BOTTOM_PX = 54    # time labels (image height = 980 with the other margins)
# Y-axis labels are 14 px high; more ticks than this would overlap.
SC_MAX_YTICKS = 48

# Preview uses smaller FFmpeg reads for responsive intermediate frames.
# Keep this divisible by HOP: PNG's 524288-sample chunks are too, so every
# chunk boundary preserves the same STFT hop phase and EOF remainder handling.
# The PNG export path uses _spectro_chunk_samples() instead.
PREVIEW_CHUNK_SAMPLES = 65_536
PREVIEW_FRAME_INTERVAL_SECONDS = 0.15
# Optional packet-bitrate metadata must not hold the first image back. The
# probe gets its own hard ffprobe budget; a small grace period lets the worker
# thread return from run_cmd() and publish the fallback result.
PACKET_PROBE_WAIT_SECONDS = 5.0
PACKET_PROBE_DEADLINE_SECONDS = 3.0
PREVIEW_PROTOCOL_MAGIC = b"AWSP"
PREVIEW_PROTOCOL_VERSION = 6
PREVIEW_MESSAGE_HEADER = struct.Struct("<4sBBHI")

# Small stagger before each track so --protocol progress events arrive distinctly when JOBS==1.
TRACK_COOLDOWN_SECONDS = 0.05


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

# Samples per STFT chunk (512K ~ 12 s at 44.1 kHz). Peak memory per job is
# ~_SPECTRO_BYTES_PER_SAMPLE (96) bytes per sample plus _SPECTRO_FIXED_BYTES (~176 MB total).
SPECTRO_CHUNK_SAMPLES = 524_288
_SPECTRO_BYTES_PER_SAMPLE = 96
_SPECTRO_FIXED_BYTES = 128 * 1024 * 1024   # figure canvas, PNG encode, ffmpeg pipe
_SPECTRO_RAM_FRACTION = 0.80
_SPECTRO_MAX_AUTO_SLOTS = 16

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


_SPECTRO_GATE = _SpectrogramGate()

# One lock for all stdout writes (table rows, errors, --protocol lines): with separate
# locks a row could land mid-protocol-line and the launcher would drop that line.
_CONSOLE_LOCK = threading.Lock()
_PROTOCOL_LOCK = _CONSOLE_LOCK

# Max seconds for one auCDtect.exe run before it is killed and reported as an error.
AUCDTECT_TIMEOUT_SECONDS = 900


# ------------------------------------------------------------------
# Codec names and source bit depth
# ------------------------------------------------------------------

SOURCE_ORDER = {
    "FLAC": 0,
    "WAV": 1,
    "ALAC": 2,
    "APE": 3,
    "AIFF": 4,
    "WV": 5,
    "TTA": 6,
    "TAK": 7,
    "SHORTEN": 8,
    "TRUEHD": 9,
    "MLP": 10,
    "W64": 11,
    "CAF": 12,
    "PCM": 13,
    "DSD": 14,
    "DSF": 15,
    "DFF": 16,
    "AAC": 17,
    "MP3": 18,
    "OPUS": 19,
    "VORBIS": 20,
    "WMA": 21,
    "MPC": 22,
    "AC3": 23,
    "EAC3": 24,
    "DTS": 25,
    "DTS-HD": 26,
    "MP2": 27,
    "MP1": 28,
    "MPG": 29,
    "MP4": 30,
    "M4A": 31,
}

CODEC_DISPLAY = {
    "WMAV2": "WMA",
    "WMAV1": "WMA",
    "MPEG_LAYER_III": "MP3",
    "DSD_LSBF": "DSD",
    "DSD_MSBF": "DSD",
    "DSD_LSBF_PLANAR": "DSD",
    "DSD_MSBF_PLANAR": "DSD",
    "WMAPRO": "WMA",
    "WMALOSSLESS": "WMA",
    "WMAVOICE": "WMA",
    "MUSEPACK7": "MPC",
    "MUSEPACK8": "MPC",
    "DCA": "DTS",
    "DST": "DSD",
    "WAVPACK": "WV",
    "AAC_LATM": "AAC",
}

def _is_dts_hd_profile(profile: str | None) -> bool:
    return str(profile or "").strip().upper().startswith("DTS-HD")


def _is_dts_hd_ma_profile(profile: str | None) -> bool:
    value = str(profile or "").strip().upper().replace("_", " ")
    return ("DTS-HD MA" in value or "MASTER AUDIO" in value or "XLL" in value)


_LOSSLESS_DEPTH_CODECS = {
    "TAK", "APE", "SHORTEN", "MLP", "TRUEHD", "WAVPACK", "TTA",
    "ALAC", "WMALOSSLESS", "FLAC",
}
_COMPANDED_PCM_CODECS = {"PCM_ALAW", "PCM_MULAW", "PCM_VIDC"}
_PCM_NAME_DEPTH_RE = re.compile(r"^PCM_([SUF])(\d+)")


def _ffprobe_depth_field(stream: dict, key: str) -> int:
    try:
        bits = int(stream.get(key) or 0)
    except (TypeError, ValueError, OverflowError):
        return 0
    return bits if bits > 0 else 0


def _source_bit_depth(raw_codec_name, profile, stream):
    """Return a trustworthy source bit depth using the shared AW/C# policy.

    Returns (bits, is_float, kind):
        "depth" - trustworthy source depth (bits > 0)
        "pcm"   - linear PCM whose depth is unknown
        "dsd"   - DSD (no linear depth)
        "none"  - nothing trustworthy (lossy, companded PCM, unknown codec)

    Never infers source depth from the decoded sample_fmt.
    """
    codec = str(raw_codec_name or "").strip().upper()
    if codec.startswith("DSD_") or codec == "DST":
        return 0, False, "dsd"

    raw = _ffprobe_depth_field(stream, "bits_per_raw_sample")
    sample = _ffprobe_depth_field(stream, "bits_per_sample")
    coded = _ffprobe_depth_field(stream, "bits_per_coded_sample")

    if codec.startswith("PCM_"):
        if codec in _COMPANDED_PCM_CODECS:
            return 0, False, "none"

        name_bits = 0
        is_float = False
        match = _PCM_NAME_DEPTH_RE.match(codec)
        if match:
            name_bits = int(match.group(2))
            is_float = match.group(1) == "F" and name_bits > 0

        # Floating-point PCM: the codec name is authoritative (matches the C# launcher).
        if is_float:
            return name_bits, True, "depth"

        # Integer PCM: raw -> sample -> codec name -> coded (same order as the C# launcher).
        for bits in (raw, sample, name_bits, coded):
            if bits > 0:
                return bits, False, "depth"
        return 0, False, "pcm"

    if codec in _LOSSLESS_DEPTH_CODECS:
        for bits in (raw, sample, coded):
            if bits > 0:
                return bits, False, "depth"
        return 0, False, "none"

    if codec in {"DCA", "DTS"} and _is_dts_hd_ma_profile(profile):
        # Only the XLL extension's raw depth is trustworthy; sample/coded
        # can describe the lossy core rather than the MA extension.
        return (raw, False, "depth") if raw > 0 else (0, False, "none")

    return 0, False, "none"


def _display_codec_name(raw_codec_name: str | None, profile: str | None = None) -> str | None:
    raw = str(raw_codec_name or "").strip().upper()
    if not raw:
        return None
    profile_text = str(profile or "").strip()
    if raw in {"DCA", "DTS"} and _is_dts_hd_profile(profile_text):
        return profile_text
    return CODEC_DISPLAY.get(raw, raw)


def sort_source_types(detected: dict) -> list:
    return sorted(
        detected.keys(),
        key=lambda k: (
            SOURCE_ORDER.get(k.split()[0], 999),
            -detected[k],
            k,
        )
    )


# ------------------------------------------------------------------
# Text formatting utilities
# ------------------------------------------------------------------

try:
    from wcwidth import wcswidth
    _WCWIDTH_AVAILABLE = True
except Exception:
    _WCWIDTH_AVAILABLE = False
    logger.warning(
        "wcwidth is not available; using the approximate Unicode-width "
        "fallback. Report alignment and the canonical SHA-256 may differ "
        "from a pinned wcwidth==0.9.5 build."
    )

_ANSI_RE = re.compile(r'\x1b\[[0-9;]*[A-Za-z]')

def _strip_ansi(s: str) -> str:
    return _ANSI_RE.sub('', s or '')

def visible_width(s: str) -> int:
    if not s:
        return 0
    s = unicodedata.normalize("NFC", _strip_ansi(s))

    if _WCWIDTH_AVAILABLE:
        w = wcswidth(s)
        return w if w >= 0 else len(s)

    # Approximation of wcwidth, not a replacement; emergency path only.
    # The pinned wcwidth build performs contextual grapheme-width handling
    # that cannot be reproduced by this per-codepoint fallback.
    total = 0
    for ch in s:
        if unicodedata.category(ch) in ("Mn", "Me", "Cf"):
            continue
        total += 2 if unicodedata.east_asian_width(ch) in ("W", "F") else 1
    return total

def pad_unicode(s: str, width: int) -> str:
    if s is None:
        s = ""
    s = unicodedata.normalize("NFC", s)
    cur = visible_width(s)
    if cur >= width:
        return s
    return s + (" " * (width - cur))


def _truncate_visible(s: str, width: int, suffix: str = "...") -> str:
    """Truncate a string to a terminal display width without overrunning it."""
    s = unicodedata.normalize("NFC", s or "")
    if width <= 0:
        return ""
    if visible_width(s) <= width:
        return s

    suffix_width = visible_width(suffix)
    if suffix_width > width:
        suffix = ""
        suffix_width = 0

    limit = width - suffix_width
    pieces = []
    used = 0
    for char in s:
        char_width = visible_width(char)
        if char_width < 0:
            char_width = len(char)
        if used + char_width > limit:
            break
        pieces.append(char)
        used += char_width
    return "".join(pieces) + suffix

def wrap_delimited(text: str, delimiter: str = " | ", max_len: int = 110) -> list:
    """Greedily pack delimiter-separated parts into lines <= max_len.

    Used to wrap the "Source" field in the report header across
    multiple lines when it's too long for one.
    """
    if not text:
        return []

    parts = text.split(delimiter)
    lines = []
    current = ""
    for part in parts:
        candidate = part if not current else current + delimiter + part
        if len(candidate) <= max_len:
            current = candidate
        else:
            # Flush `current` only if it has content.
            if current:
                lines.append(current)
            current = part
    if current:
        lines.append(current)
    return lines


# ------------------------------------------------------------------
# Subprocess helpers and Windows path fallbacks
# ------------------------------------------------------------------

# Distinct from -1 (could not launch) so callers never retry a timed-out run.
RC_TIMEOUT = -2


def _run_ffmpeg_with_progress(cmd, timeout, duration_s, on_progress):
    """run_cmd() for an FFmpeg decode that reports how far it has got.

    FFmpeg's machine-readable `-progress pipe:1` stream is read while it runs;
    on_progress(fraction) gets the decoded share as a float in (0, 1], every time
    FFmpeg reports further progress (never going backwards). Same return
    values as run_cmd(): (returncode, stdout, stderr), RC_TIMEOUT on timeout.
    """
    cmd = list(cmd)
    cmd[1:1] = ["-progress", "pipe:1"]
    try:
        p = subprocess.Popen(cmd, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                             stderr=subprocess.PIPE, shell=False)
    except Exception as e:
        logger.debug("progress run failed to start: %s (%s)", cmd, e)
        return -1, "", str(e)

    timed_out = threading.Event()

    def _kill():
        timed_out.set()
        try:
            p.kill()
        except Exception:
            pass

    timer = threading.Timer(timeout, _kill)
    timer.daemon = True
    timer.start()

    err_chunks = []

    def _drain_stderr():
        try:
            err_chunks.append(p.stderr.read())
        except Exception:
            pass

    err_thread = threading.Thread(target=_drain_stderr, daemon=True)
    err_thread.start()

    last_us = 0
    try:
        for raw in p.stdout:
            line = raw.decode("ascii", errors="ignore").strip()
            if not line.startswith("out_time_us="):
                continue
            try:
                done_us = int(line.split("=", 1)[1])
            except ValueError:
                continue  # "N/A" before the first frame
            if done_us <= last_us or duration_s <= 0:
                continue
            last_us = done_us
            fraction = min(1.0, done_us / 1e6 / duration_s)
            try:
                on_progress(fraction)
            except Exception:
                logger.debug("decode progress callback failed", exc_info=True)
    except Exception as e:
        logger.debug("reading FFmpeg progress failed: %s", e)
    finally:
        try:
            p.wait()
        except Exception:
            pass
        timer.cancel()
        err_thread.join(5)

    if timed_out.is_set():
        logger.debug("progress run timed out after %ss: %s", timeout, cmd)
        return RC_TIMEOUT, "", "timeout"
    err = b"".join(err_chunks).decode("utf-8", errors="ignore")
    return p.returncode, "", err


def run_cmd(cmd, timeout=300, progress=None):
    """Run an external command and capture its output.

    progress=(duration_seconds, callback) is for FFmpeg decodes only; see
    _run_ffmpeg_with_progress().

    `cmd` must always be a list/tuple of arguments. We intentionally do
    NOT support shell=True here: a path or filename containing shell
    metacharacters (which is common with real-world music filenames --
    quotes, ampersands, backticks, `$()`, etc.) would otherwise be
    interpreted by the shell instead of passed through verbatim, which is
    both a correctness bug and a command-injection risk.
    """
    if not isinstance(cmd, (list, tuple)):
        raise TypeError(
            f"run_cmd() requires a list/tuple of arguments, got {type(cmd).__name__}. "
            f"shell=True is not supported (see docstring)."
        )
    if progress is not None and progress[0] > 0 and progress[1] is not None:
        return _run_ffmpeg_with_progress(cmd, timeout, progress[0], progress[1])
    try:
        # stdin=DEVNULL: ffmpeg otherwise inherits the console's stdin and
        # parallel instances can block on / steal keyboard input.
        p = subprocess.run(cmd, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                           stderr=subprocess.PIPE, timeout=timeout, shell=False)
        out = p.stdout.decode("utf-8", errors="ignore") if p.stdout else ""
        err = p.stderr.decode("utf-8", errors="ignore") if p.stderr else ""
        return p.returncode, out, err
    except subprocess.TimeoutExpired as e:
        logger.debug("run_cmd timed out after %ss: %s", timeout, cmd)
        return RC_TIMEOUT, "", str(e)
    except Exception as e:
        logger.debug("run_cmd failed: %s (%s)", cmd, e)
        return -1, "", str(e)

def _to_extended_windows_path(s: str) -> str:
    if not s:
        return s
    if not isinstance(s, str):
        s = str(s)
    if s.startswith('\\\\?\\'):
        return s
    if s.startswith('\\\\'):
        return '\\\\?\\UNC\\' + s.lstrip('\\')
    return '\\\\?\\' + s

def _get_short_path(s: str) -> str:
    """8.3 short path (Windows only). The buffer is sized with a first call, so
    paths longer than 260 chars are converted too."""
    try:
        if not s or os.name != "nt":
            return s
        f = ctypes.windll.kernel32.GetShortPathNameW
        f.argtypes = [ctypes.c_wchar_p, ctypes.c_wchar_p, ctypes.c_uint]
        f.restype = ctypes.c_uint
        src = _to_extended_windows_path(s) if len(s) >= 240 else s
        need = f(src, None, 0)
        if not need:
            return s
        buf = ctypes.create_unicode_buffer(need + 1)
        res = f(src, buf, need + 1)
        if res and res <= need:
            out = buf.value
            if len(out) < 240:
                if out.startswith("\\\\?\\UNC\\"):
                    out = "\\\\" + out[8:]
                elif out.startswith("\\\\?\\"):
                    out = out[4:]
            return out
    except Exception:
        pass
    return s


# A failed plain-path attempt is only worth retrying with a rewritten path
# when it failed quickly (path problems fail at open time). A decode error
# deep inside a big file takes minutes and would just be repeated 3x.
_PATH_RETRY_MAX_SECONDS = 5.0


def _looks_like_path(s: str) -> bool:
    return ("\\" in s) or ("/" in s) or (len(s) > 1 and s[1] == ":")


def _arg_exists(s: str) -> bool:
    try:
        if os.path.exists(s):
            return True
        ab = os.path.abspath(s)
        # Without LongPathsEnabled os.path.exists() is False for >259 chars
        # even though the file is there, so test the extended form too.
        return len(ab) >= 248 and os.path.exists(_to_extended_windows_path(ab))
    except Exception:
        return False


def _rewrite_path_args(cmd_list, build):
    """Rewrite existing file arguments (never argv[0], never plain options)
    with `build(abs_path)`. Returns (new_cmd, changed)."""
    new_cmd = list(cmd_list)
    changed = False
    for i, a in enumerate(cmd_list):
        if i == 0 or not isinstance(a, (str, Path)):
            continue
        s = str(a)
        if not _looks_like_path(s) or not _arg_exists(s):
            continue
        conv = build(os.path.abspath(s))
        if conv and conv != s:
            new_cmd[i] = conv
            changed = True
    return new_cmd, changed


def run_cmd_try_extended(cmd_list, timeout=300, progress=None):
    if CFG.skip_path_fallbacks or sys.platform != "win32":
        return run_cmd(cmd_list, timeout=timeout, progress=progress)

    t0 = time.monotonic()
    rc, out, err = run_cmd(cmd_list, timeout=timeout, progress=progress)
    if rc == 0:
        return rc, out, err

    logger.debug("run_cmd_try_extended: plain path failed (rc=%s): %s", rc, cmd_list)

    if rc == RC_TIMEOUT or (time.monotonic() - t0) > _PATH_RETRY_MAX_SECONDS:
        return rc, out, err

    last = (rc, out, err)
    for name, build in (("extended-length", _to_extended_windows_path),
                        ("8.3 short", _get_short_path)):
        try:
            new_cmd, changed = _rewrite_path_args(cmd_list, build)
            if not changed:
                continue
            t1 = time.monotonic()
            rc2, out2, err2 = run_cmd(new_cmd, timeout=timeout, progress=progress)
            if rc2 == 0:
                logger.debug("run_cmd_try_extended: %s path fallback succeeded", name)
                return rc2, out2, err2
            last = (rc2, out2, err2)
            # A timeout, or any attempt that ran for a while, means the
            # failure is not a path problem: stop, and report THIS result
            # (so a timeout is reported as a timeout).
            if rc2 == RC_TIMEOUT or (time.monotonic() - t1) > _PATH_RETRY_MAX_SECONDS:
                break
        except Exception as e:
            logger.debug("run_cmd_try_extended: %s path fallback errored: %s", name, e)

    return last

def read_album_from_opus(path: Path) -> str | None:
    rc, out, err = run_cmd_try_extended(
        [
            FFPROBE_CMD,
            "-v", "quiet",
            "-show_entries", "format:streams",
            "-of", "json",
            str(path)
        ],
        timeout=5
    )

    if not out:
        return None

    data = json.loads(out)

    tags = data.get("format", {}).get("tags", {})
    for k, v in tags.items():
        if k.lower() == "album" and isinstance(v, str) and v.strip():
            return v.strip()

    for s in data.get("streams", []):
        tags = s.get("tags", {})
        for k, v in tags.items():
            if k.lower() == "album" and isinstance(v, str) and v.strip():
                return v.strip()

    return None

def check_tool_available(name_or_path):
    try:
        p = Path(name_or_path)
        if p.exists():
            return True
        return shutil.which(str(name_or_path)) is not None
    except Exception:
        return False

def probe_audio_stream(path: Path):
    """Probe the first audio stream. For DSD, sample_rate is the bit rate / 8."""
    try:
        rc, out, err = run_cmd_try_extended(
            [
                FFPROBE_CMD,
                "-v", "error",
                "-select_streams", "a:0",
                "-show_entries", "stream=codec_name,profile,sample_rate,channels,bits_per_raw_sample,bits_per_sample,bits_per_coded_sample",
                "-of", "json",
                str(path)
            ],
            timeout=15,
        )
        if rc != 0 or not out.strip():
            logger.debug(
                "probe_audio_stream: ffprobe failed for %s (rc=%s): %s",
                path, rc, err.strip() if err else "no output",
            )
            return None
        data = json.loads(out)
        streams = data.get("streams", [])
        if not streams:
            return None
        stream = streams[0]
        raw_codec_name = str(stream.get("codec_name") or "").upper()
        profile = str(stream.get("profile") or "").strip() or None
        codec_name = _display_codec_name(raw_codec_name, profile)
        if codec_name and codec_name.startswith("PCM_"):
            codec_name = "PCM"
        bits, is_float, depth_kind = _source_bit_depth(raw_codec_name, profile, stream)
        bit_depth = None
        if depth_kind == "depth":
            bit_depth = f"{bits}-bit Float" if is_float else f"{bits}-bit"
        # DSD: codec_name already identifies DSD; no numeric depth in the Source key.
        # Companded PCM / unknown PCM: no numeric depth here either.

        return {
            "codec_name": codec_name,
            "raw_codec_name": raw_codec_name.lower() or None,
            "profile": profile,
            "sample_rate": (
                int(stream["sample_rate"])
                if stream.get("sample_rate") is not None
                else None
            ),
            "channels": (
                int(stream["channels"])
                if stream.get("channels") is not None
                else None
            ),
            "bit_depth": bit_depth,
        }
    except (subprocess.SubprocessError, json.JSONDecodeError, OSError, ValueError) as e:
        logger.debug("probe_audio_stream: could not probe %s: %s", path, e)
        return None


# ------------------------------------------------------------------
# Hashing, dates and file names
# ------------------------------------------------------------------

def sha256_text(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest().upper()


def _system_uses_12h_clock() -> bool:
    """True when the OS time format uses AM/PM (e.g. Windows "h:mm:ss tt").

    Follows the user's regional settings; any failure means 24-hour."""
    try:
        if sys.platform == "win32":
            LOCALE_STIMEFORMAT = 0x00001003
            buf = ctypes.create_unicode_buffer(80)
            if not ctypes.windll.kernel32.GetLocaleInfoEx(None, LOCALE_STIMEFORMAT, buf, len(buf)):
                return False
            # Quoted literals can contain any letter; a lowercase "h" outside
            # them is the 12-hour field ("H" is 24-hour).
            fmt = re.sub(r"'[^']*'", "", buf.value)
            return "h" in fmt
        import locale
        previous = locale.setlocale(locale.LC_TIME)
        try:
            locale.setlocale(locale.LC_TIME, "")
            fmt = locale.nl_langinfo(locale.T_FMT)
        finally:
            locale.setlocale(locale.LC_TIME, previous)
        return any(code in fmt for code in ("%I", "%l", "%r"))
    except Exception:
        return False


_MONTHS_EN = ("Jan", "Feb", "Mar", "Apr", "May", "Jun",
              "Jul", "Aug", "Sep", "Oct", "Nov", "Dec")


def _system_date_order() -> str:
    """Field order of the OS short date: "MDY", "DMY" or "YMD".

    Follows the user's regional settings; any failure means "YMD"."""
    try:
        if sys.platform == "win32":
            LOCALE_IDATE = 0x00000021   # 0 = M-D-Y, 1 = D-M-Y, 2 = Y-M-D
            buf = ctypes.create_unicode_buffer(8)
            if ctypes.windll.kernel32.GetLocaleInfoEx(None, LOCALE_IDATE, buf, len(buf)):
                return {"0": "MDY", "1": "DMY", "2": "YMD"}.get(buf.value.strip(), "YMD")
            return "YMD"
        import locale
        previous = locale.setlocale(locale.LC_TIME)
        try:
            locale.setlocale(locale.LC_TIME, "")
            fmt = locale.nl_langinfo(locale.D_FMT)
        finally:
            locale.setlocale(locale.LC_TIME, previous)
        pos = {}
        for key, codes in (("D", ("%d", "%e")), ("M", ("%m", "%b", "%B")), ("Y", ("%Y", "%y"))):
            hits = [fmt.find(c) for c in codes if fmt.find(c) >= 0]
            if not hits:
                return "YMD"
            pos[key] = min(hits)
        return "".join(sorted(pos, key=pos.get))
    except Exception:
        return "YMD"


def _format_report_date(d) -> str:
    """Date in the user's regional field order. Numeric month-first/day-first
    dates are ambiguous across regions (03/04/2026), so the month is written
    as an English abbreviation unless the order is year-first (ISO, unambiguous)."""
    order = _system_date_order()
    mon = _MONTHS_EN[d.month - 1]
    if order == "DMY":
        return f"{d.day:02d} {mon} {d.year}"
    if order == "MDY":
        return f"{mon} {d.day:02d}, {d.year}"
    return f"{d:%Y-%m-%d}"

def sha256_file(path: Path, task_id=None) -> str:
    h = hashlib.sha256()
    try:
        with open(path, "rb") as f:
            for chunk in iter(lambda: f.read(1024 * 1024), b""):
                h.update(chunk)
        return h.hexdigest().upper()
    except Exception as e:
        # An unhashable file gets an all-zero digest instead of aborting the batch.
        logger.warning("sha256_file: could not hash %s, using sentinel digest: %s", path, e)
        if task_id is not None:
            with _DECODE_WARNINGS_LOCK:
                _HASH_WARNINGS.add(task_id)
            emit_track_warn(task_id, "HASH")
        return "0"*64

def safe_mkdir(p: Path):
    try:
        p.mkdir(parents=True, exist_ok=True)
    except Exception as e:
        logger.debug("safe_mkdir: could not create %s: %s", p, e)

def sanitize_filename(name: str, max_len: int = 240, replace_char: str = "_") -> str:
    # None is treated like an empty name (-> "unnamed").
    if name is None:
        name = ""
    name = unicodedata.normalize("NFKC", str(name))
    name = re.sub(r'[ ]+$', '', name)
    name = re.sub(r'\.+$', replace_char, name)
    name = re.sub(r'[<>:"/\\\\|?*\x00-\x1F]', replace_char, name)
    name = re.sub(r'\s+', ' ', name)
    name = re.sub(rf'{re.escape(replace_char)}+', replace_char, name)
    name = name.strip()
    if not name:
        return "unnamed"
    if len(name) > max_len:
        name = name[:max_len]
    return name


def build_spectrogram_names(files: list) -> dict:
    """Map each source file to a unique PNG file name.

    Files that share a stem but differ in extension (e.g. "01 - Song.flac"
    and "01 - Song.mp3") must not overwrite each other's PNG. A stem that is
    unique within the batch keeps the plain "<stem>.png"; a colliding stem gets
    the source extension appended to every member of the group:
    "<stem> (FLAC).png", "<stem> (MP3).png".
    Comparison is case-insensitive because Windows file names are.
    """
    groups = {}
    for p in files:
        groups.setdefault(p.stem.lower(), []).append(p)

    names = {}
    used = set()
    for group in groups.values():
        for p in group:
            if len(group) == 1:
                name = f"{p.stem}.png"
            else:
                name = f"{p.stem} ({p.suffix.lstrip('.').upper()}).png"
            # Last-resort guard (e.g. "a.FLAC" and "a.flac" in one batch)
            candidate, n = name, 2
            while candidate.lower() in used:
                candidate = f"{Path(name).stem} #{n}.png"
                n += 1
            used.add(candidate.lower())
            names[p] = candidate
    return names


# ------------------------------------------------------------------
# Metadata and audio duration
# ------------------------------------------------------------------

def get_album_name_from_metadata(folder: Path, files: list | None = None) -> str:
    album_names = {}

    if files is None:
        try:
            files = [
                p for p in sorted(folder.iterdir())
                if p.suffix.lower() in SUPPORTED_EXT and p.is_file()
            ]
        except Exception:
            files = []

    max_check = 5

    def _album_for_file(file_path: Path):
        try:
            if file_path.suffix.lower() == ".opus":
                return read_album_from_opus(file_path) or None

            rc, out, err = run_cmd_try_extended(
                [
                    FFPROBE_CMD,
                    "-v", "quiet",
                    "-show_entries", "format_tags",
                    "-of", "json",
                    str(file_path)
                ],
                timeout=5
            )
            if rc != 0 or not out:
                return None

            data = json.loads(out)
            tags = data.get("format", {}).get("tags", {})
            tags_norm = {k.lower(): v for k, v in tags.items()}
            album_tag = tags_norm.get("album") or tags_norm.get("talb")
            if isinstance(album_tag, str) and album_tag.strip():
                return album_tag.strip()
        except Exception as e:
            logger.debug("get_album_name_from_metadata: tag read failed for %s: %s", file_path, e)
        return None

    candidates = list(files[:max_check])
    found = [_album_for_file(f) for f in candidates]

    for name in found:
        if name:
            album_names[name] = album_names.get(name, 0) + 1

    if not album_names:
        return folder.name

    if len(album_names) == 1:
        return next(iter(album_names))

    return folder.name

_DECODED_DURATION_CACHE = OrderedDict()
_DECODED_DURATION_CACHE_LOCK = threading.Lock()
_DECODED_DURATION_CACHE_LIMIT = 128


def _measure_decoded_audio_frames(path: Path, sample_rate: int) -> tuple[int, float]:
    """Count decoded audio frames when the demuxer exposes no usable duration.

    The existing bounded FFmpeg-to-f32 stream is reused: samples are counted
    without creating a large temporary WAV or buffering the decoded track.
    The requested rate is the source rate from FFprobe, so this is a duration
    measurement, not a resampling operation.
    """
    sample_rate = int(sample_rate)
    if sample_rate <= 0:
        raise ValueError(f"invalid sample rate for decoded duration: {sample_rate}")

    stat = path.stat()
    cache_key = (
        os.path.normcase(os.path.abspath(str(path))),
        int(stat.st_size),
        int(getattr(stat, "st_mtime_ns", int(stat.st_mtime * 1_000_000_000))),
        sample_rate,
    )
    with _DECODED_DURATION_CACHE_LOCK:
        cached = _DECODED_DURATION_CACHE.get(cache_key)
        if cached is not None:
            _DECODED_DURATION_CACHE.move_to_end(cache_key)
            return cached

    frame_count = 0
    chunk_frames = max(16384, min(sample_rate * 4, 262144))
    for block in _ffmpeg_stream_mono_f32(path, sample_rate, chunk_frames):
        frame_count += int(np.asarray(block).size)

    if frame_count <= 0:
        raise RuntimeError(f"FFmpeg produced no decoded audio samples for {path}")

    result = (frame_count, frame_count / float(sample_rate))
    with _DECODED_DURATION_CACHE_LOCK:
        _DECODED_DURATION_CACHE[cache_key] = result
        _DECODED_DURATION_CACHE.move_to_end(cache_key)
        while len(_DECODED_DURATION_CACHE) > _DECODED_DURATION_CACHE_LIMIT:
            _DECODED_DURATION_CACHE.popitem(last=False)

    logger.debug(
        "duration derived from decoded PCM for %s: %d frames at %d Hz = %.6f s",
        path, frame_count, sample_rate, result[1],
    )
    return result


def _musepack_sv8_stream_info(path: Path):
    """Return (total_samples, sample_rate) from a Musepack SV8 stream header, or None.

    FFmpeg's mpc8 demuxer divides the sample count by the audio block length
    (1, 4, 16 or 64 frames of 1152 samples, chosen by the encoder), so FFprobe
    truncates the duration to whole blocks; with the common 64-frame block it
    can be up to about 1.7 s short. The exact count is stored in the SH packet.
    A missing or unreadable SH packet (SV7, a file cut before the header,
    unknown layout) returns None and the FFprobe duration is used unchanged.
    This is a duration lookup only, not an integrity check of the whole stream.
    """
    rates = (44100, 48000, 37800, 32000)

    def read_varint(fh):
        value = 0
        for _ in range(9):
            raw = fh.read(1)
            if not raw:
                raise EOFError
            value = (value << 7) | (raw[0] & 0x7F)
            if not raw[0] & 0x80:
                return value
        raise ValueError("varint too long")

    try:
        with open(path, "rb") as fh:
            head = fh.read(10)
            skip = 0
            if head[:3] == b"ID3" and len(head) == 10:
                skip = 10 + ((head[6] & 0x7F) << 21 | (head[7] & 0x7F) << 14
                             | (head[8] & 0x7F) << 7 | (head[9] & 0x7F))
                if head[5] & 0x10:
                    skip += 10
            fh.seek(skip)
            if fh.read(4) != b"MPCK":
                return None
            for _ in range(8):
                key = fh.read(2)
                if len(key) != 2:
                    return None
                start = fh.tell()
                size = read_varint(fh)
                size_len = fh.tell() - start
                payload_len = size - 2 - size_len
                if payload_len < 0 or payload_len > 1024:
                    return None
                if key != b"SH":
                    if key in (b"AP", b"SE"):
                        return None
                    fh.seek(payload_len, 1)
                    continue
                payload = fh.read(payload_len)
                if len(payload) != payload_len or payload_len < 9:
                    return None
                if payload[4] != 8:
                    return None
                pos = 5

                def take_varint():
                    nonlocal pos
                    value = 0
                    for _ in range(9):
                        byte = payload[pos]
                        pos += 1
                        value = (value << 7) | (byte & 0x7F)
                        if not byte & 0x80:
                            return value
                    raise ValueError("varint too long")

                samples = take_varint()
                take_varint()  # silence samples at the beginning
                rate = rates[payload[pos] >> 5]
                if samples <= 0:
                    return None
                return int(samples), int(rate)
    except Exception as exc:
        logger.debug("_musepack_sv8_stream_info: %s: %s", path, exc)
    return None


def get_audio_duration_seconds(path: Path) -> float:
    """Return audio duration from metadata, packet timing, or decoded PCM for Shorten."""
    if path.suffix.lower() == ".mpc":
        sv8_info = _musepack_sv8_stream_info(path)
        if sv8_info is not None:
            return sv8_info[0] / float(sv8_info[1])

    try:
        info = sf.info(str(path))
        frames = getattr(info, "frames", None)
        samplerate = getattr(info, "samplerate", None)

        if _is_known_source_frames(frames) and samplerate and samplerate > 0:
            return float(frames) / float(samplerate)

        # When libsndfile reports SF_COUNT_MAX, its derived duration is the same
        # sentinel divided by the sample rate, not a meaningful duration. Continue
        # to FFprobe/packet timing instead of returning an astronomically large value.
        if _is_known_source_frames(frames) and getattr(info, "duration", None) is not None:
            duration = float(info.duration)
            if math.isfinite(duration) and duration > 0.0:
                return duration

    except Exception as e:
        logger.debug("get_audio_duration_seconds: sf.info failed for %s: %s", path, e)

    format_duration_fallback = None
    ffprobe_sample_rate = 0
    try:
        rc, out, err = run_cmd_try_extended(
            [
                FFPROBE_CMD,
                "-v", "quiet",
                "-select_streams", "a:0",
                "-show_entries", "stream=duration,duration_ts,time_base,sample_rate:format=duration",
                "-of", "json",
                str(path)
            ],
            timeout=15
        )
        if rc == 0 and out.strip():
            data = json.loads(out)
            streams = data.get("streams") or []
            if streams:
                stream = streams[0]
                try:
                    ffprobe_sample_rate = int(stream.get("sample_rate") or 0)
                except (TypeError, ValueError, OverflowError):
                    ffprobe_sample_rate = 0
                try:
                    duration = float(stream.get("duration"))
                except (TypeError, ValueError, OverflowError):
                    duration = 0.0
                if not (math.isfinite(duration) and duration > 0.0):
                    try:
                        duration_ts = float(stream.get("duration_ts"))
                        num, den = (int(x) for x in str(stream.get("time_base", "")).split("/", 1))
                        duration = duration_ts * num / den if den else 0.0
                    except (TypeError, ValueError, ZeroDivisionError, OverflowError):
                        duration = 0.0
                if math.isfinite(duration) and duration > 0.0:
                    return duration
            try:
                duration = float(data.get("format", {}).get("duration"))
                if math.isfinite(duration) and duration > 0.0:
                    format_duration_fallback = duration
            except (TypeError, ValueError, OverflowError):
                pass
    except Exception as e:
        logger.debug("get_audio_duration_seconds: ffprobe fallback failed for %s: %s", path, e)

    # Raw MLP/TrueHD/LATM/LOAS streams may have no stream or container
    # duration, while their audio packets still carry usable timestamps.
    try:
        packet_duration, _ = _probe_audio_packet_stats(path)
        if packet_duration is not None and math.isfinite(packet_duration) and packet_duration > 0.0:
            return packet_duration
    except Exception as e:
        logger.debug("get_audio_duration_seconds: packet-duration fallback failed for %s: %s", path, e)

    if format_duration_fallback is not None:
        return format_duration_fallback

    # Shorten demuxers commonly expose sample_rate but no stream/container
    # duration or packet timestamps. Count its decoded PCM frames as a precise
    # fallback; this path is only used when all metadata-based methods failed.
    if path.suffix.lower() == ".shn" and ffprobe_sample_rate > 0:
        try:
            _frames, decoded_duration = _measure_decoded_audio_frames(path, ffprobe_sample_rate)
            if math.isfinite(decoded_duration) and decoded_duration > 0.0:
                return decoded_duration
        except Exception as e:
            logger.debug(
                "get_audio_duration_seconds: decoded-PCM duration fallback failed for %s: %s",
                path, e,
            )

    logger.warning("get_audio_duration_seconds: could not determine duration for %s", path)
    return 0.0


def get_audio_format_for_resample_check(path: Path):
    """
    Returns (channels, samplerate, is_pcm16) describing a file's native
    audio parameters, used only to decide whether ffmpeg's conversion
    step actually had to resample/convert bit depth for this file, as
    opposed to just decoding a container libsndfile can't parse at all
    (m4a -- ALAC/AAC).

    sf.info() can't open .m4a containers regardless of what's actually
    inside them, so without this fallback every ALAC file was counted
    as "needed resampling" even when it was already 16-bit/44.1kHz/
    stereo and only needed a container decode. Mirrors the sf.info ->
    ffprobe fallback already used in get_audio_duration_seconds().

    Lossy codecs (aac, mp3, opus, vorbis, ...) are deliberately never
    reported as is_pcm16=True here: they're always fully decoded by
    ffmpeg regardless of nominal sample rate, so they
    count toward resample_count.
    """
    try:
        info = sf.info(str(path))
        subtype = (info.subtype or "").upper()
        return info.channels, info.samplerate, ("PCM_16" in subtype)
    except Exception as e:
        logger.debug("get_audio_format_for_resample_check: sf.info failed for %s: %s", path, e)

    rc, out, err = run_cmd_try_extended(
        [
            FFPROBE_CMD,
            "-v", "error",
            "-select_streams", "a:0",
            "-show_entries", "stream=sample_rate,channels,codec_name,sample_fmt",
            "-of", "json",
            str(path),
        ],
        timeout=10,
    )
    if rc != 0 or not out.strip():
        raise ValueError(
            f"ffprobe failed for resample check (rc={rc}): "
            f"{(err or '').strip()[:200]}"
        )
    data = json.loads(out)
    streams = data.get("streams", [])
    if not streams:
        raise ValueError("No audio streams found in ffprobe output")
    stream = streams[0]
    sr = int(stream["sample_rate"])
    ch = int(stream["channels"])
    codec = (stream.get("codec_name") or "").lower()
    sample_fmt = (stream.get("sample_fmt") or "").lower()
    # Lossless codecs that decode to plain 16-bit PCM need only a container decode, not a conversion.
    is_pcm16 = (
        codec in ("alac", "pcm_s16le", "pcm_s16be", "ape", "wavpack", "tta", "flac", "tak", "shorten", "mlp", "truehd", "wmalossless")
        and sample_fmt in ("s16", "s16p")
    )
    return ch, sr, is_pcm16


# ------------------------------------------------------------------
# auCDtect runner and output parser
# ------------------------------------------------------------------

def _extract_nums(s: str):
    return re.findall(r'(\d+(?:\.\d+)?)', s)


_AUCDTECT_PROGRESS_RE = re.compile(r'data\s+analysis\s*:\s*\[\s*(\d{1,3})\s*%\s*\]', re.IGNORECASE)


def _resolve_aucdtect_cmd_variants(cmd_list):
    yield list(cmd_list)

    if CFG.skip_path_fallbacks or sys.platform != "win32":
        return

    for build in (_to_extended_windows_path, _get_short_path):
        try:
            new_cmd, changed = _rewrite_path_args(cmd_list, build)
            if changed:
                yield new_cmd
        except Exception:
            pass


def _parse_aucdtect_output(text: str):
    """Parse auCDtect text using the wrapper's existing verdict rules.

    Returns ("CDDA"|"MPEG"|"UNKNOWN", confidence). The last line containing
    either verdict token wins, and its last numeric value is the confidence.
    """
    txt = (text or "").lower()
    label = None
    confidence = 0.0
    confidence_found = False
    for line in txt.splitlines():
        line_text = line.strip()
        hit = None
        if "cdda" in line_text:
            hit = "CDDA"
        if "mpeg" in line_text:
            hit = "MPEG"
        if hit is None:
            continue
        numbers = _extract_nums(line_text)
        label = hit
        if numbers:
            confidence = float(numbers[-1])
            confidence_found = True
        else:
            confidence, confidence_found = 0.0, False

    if label is None or not confidence_found:
        return "UNKNOWN", 0.0
    return label, min(100.0, max(0.0, confidence))


_AUCDTECT_RAW_LOG_MAX_CHARS = 4000
_AUCDTECT_LOG_PROGRESS_RE = re.compile(
    r"data\s+analysis\s*:\s*\[\s*\d{1,3}\s*%\s*\]?", re.IGNORECASE
)
_AUCDTECT_LOG_STANDALONE_PROGRESS_RE = re.compile(
    r"^\s*\[\s*\d{1,3}\s*%\s*\]\s*$"
)


def _clean_aucdtect_output(raw_text: str) -> str:
    """Remove repetitive auCDtect progress counters from diagnostic output.

    Some auCDtect builds write progress with carriage returns rather than
    newlines. Normalize those first so progress updates cannot crowd out the
    useful final diagnostic when the log is capped.
    """
    text = (raw_text or "").replace("\r\n", "\n").replace("\r", "\n")
    text = _AUCDTECT_LOG_PROGRESS_RE.sub("", text)

    cleaned = []
    for line in text.splitlines():
        if _AUCDTECT_LOG_STANDALONE_PROGRESS_RE.match(line):
            continue
        if line.strip() == "]":
            continue
        line = line.rstrip()
        if not line.strip():
            if cleaned and cleaned[-1] != "":
                cleaned.append("")
            continue
        cleaned.append(line)

    return "\n".join(cleaned).strip()


def _log_aucdtect_raw(reason: str, source_path: Path, rc, raw_text: str) -> None:
    """Persist useful auCDtect output for UNKNOWN/ERROR tracks in AW_debug.log."""
    raw = _clean_aucdtect_output(raw_text)
    if len(raw) > _AUCDTECT_RAW_LOG_MAX_CHARS:
        raw = "[earlier output omitted]\n" + raw[-_AUCDTECT_RAW_LOG_MAX_CHARS:]
    logger.warning(
        "auCDtect %s for %s (exit code %s); raw output follows:\n%s",
        reason, source_path, rc, raw if raw else "<empty>",
    )


def _is_aucdtect_access_violation(return_code) -> bool:
    """Return True for the Windows STATUS_ACCESS_VIOLATION exit status."""
    if sys.platform != "win32":
        return False
    try:
        return (int(return_code) & 0xFFFFFFFF) == 0xC0000005
    except (TypeError, ValueError, OverflowError):
        return False


def _retry_aucdtect_with_stereo_downmix(
    wav_path: Path,
    timeout: float,
    source_path: Path | None,
    on_progress=None,
):
    """Retry an auCDtect access violation on a temporary stereo downmix.

    The original multichannel WAV remains the primary input. This fallback is
    deliberately restricted to a Windows access-violation exit from auCDtect
    and WAVs with more than two channels. Spectrogram generation continues to
    use the original source file, never this downmix.

    Returns (label, confidence, fallback_was_attempted).
    """
    probe = probe_audio_stream(wav_path)
    try:
        channels = int(probe.get("channels") or 0) if probe else 0
    except (TypeError, ValueError, OverflowError):
        channels = 0

    if channels <= 2:
        return "error", 0.0, False

    stereo_path = wav_path.with_name(f"{wav_path.stem}_stereo_fallback.wav")
    try:
        if stereo_path.exists():
            stereo_path.unlink()
    except OSError as exc:
        logger.warning("auCDtect stereo fallback: could not remove stale file %s: %s", stereo_path, exc)
        return "error", 0.0, False

    logger.warning(
        "auCDtect crashed with Windows access violation on %d-channel PCM for %s; "
        "retrying analysis on an FFmpeg stereo downmix",
        channels, source_path or wav_path,
    )

    cmd = [
        FFMPEG_CMD,
        "-hide_banner", "-nostdin", "-nostats", "-loglevel", "error",
        "-y",
        "-i", str(wav_path),
        "-map", "0:a:0",
        "-vn",
        "-map_metadata", "-1",
        "-ac", str(TARGET_CHANNELS),
        "-ar", str(TARGET_SR),
        "-acodec", "pcm_s16le",
        str(stereo_path),
    ]

    try:
        rc, _out, err = run_cmd_try_extended(cmd, timeout=600)
        try:
            valid_output = (
                rc == 0
                and stereo_path.is_file()
                and stereo_path.stat().st_size > 1024
            )
        except OSError:
            valid_output = False

        if not valid_output:
            err_tail = err.strip().splitlines()[-1][:300] if err and err.strip() else "no FFmpeg diagnostic"
            logger.warning(
                "auCDtect stereo fallback: FFmpeg could not create the downmix for %s "
                "(rc=%s): %s",
                source_path or wav_path, _signed_rc(rc), err_tail,
            )
            return "error", 0.0, True

        label, confidence, _nested_fallback = run_aucdtect_on_wav(
            stereo_path,
            on_progress=on_progress,
            timeout=timeout,
            source_path=source_path or wav_path,
            _allow_stereo_fallback=False,
        )
        logger.warning(
            "auCDtect stereo fallback completed for %s: %s (%.1f%%)",
            source_path or wav_path, label, confidence,
        )
        return label, confidence, True
    except Exception as exc:
        logger.warning(
            "auCDtect stereo fallback failed for %s: %s",
            source_path or wav_path, exc,
        )
        return "error", 0.0, True
    finally:
        try:
            if stereo_path.exists():
                stereo_path.unlink()
        except OSError as exc:
            logger.debug("auCDtect stereo fallback: could not remove %s: %s", stereo_path, exc)


def _forward_only(callback):
    """Wrap a progress callback so a repeated auCDtect run cannot move it back."""
    highest = -1

    def _report(pct):
        nonlocal highest
        if pct > highest:
            highest = pct
            callback(pct)

    return _report


def run_aucdtect_on_wav(
    wav_path: Path,
    on_progress=None,
    timeout: float = AUCDTECT_TIMEOUT_SECONDS,
    source_path: Path | None = None,
    _allow_stereo_fallback: bool = True,
):
    """Run auCDtect.exe on a prepared WAV file and parse its verdict.

    A watchdog timer kills the process if it hasn't finished within
    `timeout` seconds, so one hung auCDtect invocation can't stall the batch.
    On Windows only, a STATUS_ACCESS_VIOLATION on multichannel PCM triggers
    one retry using a temporary stereo downmix. The original PCM remains the
    primary analysis input and all spectrograms still use the original source.
    `source_path` is only used to identify diagnostic output in the log.
    """
    cmd_base = [AUCDTECT_CMD, "-m0", str(wav_path)]

    last_rc = -1
    last_lines = []
    timed_out = False

    for cmd in _resolve_aucdtect_cmd_variants(cmd_base):
        last_lines = []
        t_variant = time.monotonic()
        try:
            proc = subprocess.Popen(
                cmd,
                stdin=subprocess.DEVNULL,
                stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,
                text=True,
                encoding="utf-8",
                errors="ignore",
                bufsize=1,
            )
        except Exception as e:
            logger.debug("run_aucdtect_on_wav: failed to launch %s: %s", cmd, e)
            last_rc = -1
            continue

        watchdog_fired = threading.Event()

        def _kill_on_timeout(p=proc, fired=watchdog_fired):
            fired.set()
            try:
                p.kill()
            except Exception:
                pass

        watchdog = threading.Timer(timeout, _kill_on_timeout)
        watchdog.daemon = True
        watchdog.start()

        try:
            try:
                for raw_line in proc.stdout:
                    last_lines.append(raw_line)
                    m = _AUCDTECT_PROGRESS_RE.search(raw_line)
                    if m and on_progress:
                        try:
                            on_progress(min(100, max(0, int(m.group(1)))))
                        except Exception:
                            pass
            finally:
                proc.wait()
                last_rc = proc.returncode
        finally:
            watchdog.cancel()

        if watchdog_fired.is_set():
            timed_out = True
            logger.debug("run_aucdtect_on_wav: killed after %ss timeout on %s", timeout, wav_path)
            break

        if last_rc == 0:
            break

        # Path-rewrite retries only make sense for a failure at launch/open
        # time; a failure after real analysis work would just be repeated.
        if time.monotonic() - t_variant > _PATH_RETRY_MAX_SECONDS:
            break

    raw_text = "".join(last_lines)

    if timed_out:
        _log_aucdtect_raw("process timed out", source_path or wav_path, last_rc, raw_text)
        return "error", 0.0, False

    if last_rc != 0:
        logger.debug("run_aucdtect_on_wav: non-zero exit (rc=%s) for %s", last_rc, source_path or wav_path)
        _log_aucdtect_raw("non-zero exit code", source_path or wav_path, last_rc, raw_text)
        if _allow_stereo_fallback and _is_aucdtect_access_violation(last_rc):
            return _retry_aucdtect_with_stereo_downmix(
                wav_path, timeout, source_path, on_progress=on_progress
            )
        return "error", 0.0, False

    if not raw_text.strip():
        logger.debug("run_aucdtect_on_wav: empty output for %s", source_path or wav_path)
        _log_aucdtect_raw("empty output", source_path or wav_path, last_rc, raw_text)
        return "error", 0.0, False

    label, confidence = _parse_aucdtect_output(raw_text)
    if label == "UNKNOWN":
        diagnostic_text = _clean_aucdtect_output(raw_text)
        if "could not qualify the source of this track" not in diagnostic_text.casefold():
            # Unexpected/unrecognized output is still useful for diagnostics.
            # The ordinary auCDtect UNKNOWN outcome is intentionally silent:
            # it remains in the result/report, but is not repeated in AW_debug.log.
            _log_aucdtect_raw(
                "no recognized CDDA/MPEG verdict", source_path or wav_path, last_rc, raw_text
            )
    return label, confidence, False


# ------------------------------------------------------------------
# Optional TAK decoder (Takc.exe) pipeline
# ------------------------------------------------------------------

def _run_ffmpeg_with_takc_input(cmd, src: Path, timeout: int = 600,
                                duration_s: float = 0.0, on_progress=None):
    """Run an FFmpeg conversion with Takc.exe's WAV stdout connected to stdin.

    The original Takc.exe is bundled separately under tools\\. This path
    lets FFmpeg convert its streaming WAV output directly, without creating an
    intermediate WAV file.

    duration_s and on_progress (optional) report the converted fraction, 0..1,
    exactly like _run_ffmpeg_with_progress() does for the plain FFmpeg decode.
    """
    if src.suffix.lower() != ".tak" or not Path(TAKC_CMD).is_file():
        return -1, "", "Takc.exe not found (restore the bundled tools\\Takc.exe; older portable layouts may keep it next to AW.exe)"

    takc_proc = None
    ffmpeg_proc = None
    takc_stderr_tail = deque(maxlen=FFMPEG_STDERR_MAX_LINES)
    stderr_thread = None
    try:
        takc_proc = subprocess.Popen(
            [TAKC_CMD, "-d", str(src), "-"],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            bufsize=0,
        )

        def _drain_takc_stderr():
            try:
                for raw_line in iter(takc_proc.stderr.readline, b""):
                    line = raw_line.decode("utf-8", errors="replace").rstrip()
                    if line:
                        takc_stderr_tail.append(line)
            except (OSError, ValueError):
                pass

        stderr_thread = threading.Thread(
            target=_drain_takc_stderr, name="takc-convert-stderr", daemon=True
        )
        stderr_thread.start()

        ffmpeg_cmd = list(cmd)
        # The native TAK warning level is needed only for the first decode
        # attempt. Takc has already decoded the TAK input, so this FFmpeg stage
        # reads WAV from stdin and should retain the ordinary error-only level.
        try:
            loglevel_index = ffmpeg_cmd.index("-loglevel")
            if loglevel_index + 1 < len(ffmpeg_cmd):
                ffmpeg_cmd[loglevel_index + 1] = "error"
        except ValueError:
            pass
        try:
            input_index = ffmpeg_cmd.index("-i")
        except ValueError:
            raise ValueError("FFmpeg command has no -i input argument")
        if input_index + 1 >= len(ffmpeg_cmd):
            raise ValueError("FFmpeg command has an incomplete -i input argument")
        ffmpeg_cmd[input_index + 1] = "pipe:0"
        report_progress = on_progress is not None and duration_s > 0
        if report_progress:
            ffmpeg_cmd[1:1] = ["-progress", "pipe:1"]

        ffmpeg_proc = subprocess.Popen(
            ffmpeg_cmd,
            stdin=takc_proc.stdout,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            bufsize=0,
        )
        if takc_proc.stdout is not None:
            takc_proc.stdout.close()

        try:
            if report_progress:
                err_chunks = []

                def _read_ffmpeg_stderr():
                    try:
                        err_chunks.append(ffmpeg_proc.stderr.read())
                    except Exception:
                        pass

                def _read_ffmpeg_progress():
                    last_us = 0
                    try:
                        for raw in ffmpeg_proc.stdout:
                            line = raw.decode("ascii", errors="ignore").strip()
                            if not line.startswith("out_time_us="):
                                continue
                            try:
                                done_us = int(line.split("=", 1)[1])
                            except ValueError:
                                continue  # "N/A" before the first frame
                            if done_us <= last_us:
                                continue
                            last_us = done_us
                            try:
                                on_progress(min(1.0, done_us / 1e6 / duration_s))
                            except Exception:
                                logger.debug("decode progress callback failed", exc_info=True)
                    except Exception as e:
                        logger.debug("reading FFmpeg progress failed: %s", e)

                progress_threads = [
                    threading.Thread(target=_read_ffmpeg_stderr,
                                     name="takc-ffmpeg-stderr", daemon=True),
                    threading.Thread(target=_read_ffmpeg_progress,
                                     name="takc-ffmpeg-progress", daemon=True),
                ]
                for t in progress_threads:
                    t.start()
                ffmpeg_proc.wait(timeout=timeout)
                for t in progress_threads:
                    t.join(FFMPEG_TERMINATE_GRACE_SECONDS)
                out, err_bytes = b"", b"".join(err_chunks)
            else:
                out, err_bytes = ffmpeg_proc.communicate(timeout=timeout)
        except subprocess.TimeoutExpired:
            try:
                ffmpeg_proc.kill()
            except OSError:
                pass
            try:
                ffmpeg_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            except subprocess.TimeoutExpired:
                pass
            try:
                takc_proc.kill()
            except OSError:
                pass
            try:
                takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            except subprocess.TimeoutExpired:
                pass
            if stderr_thread is not None:
                stderr_thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            return RC_TIMEOUT, "", "Takc.exe → FFmpeg conversion timed out"

        try:
            takc_rc = takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
        except subprocess.TimeoutExpired:
            try:
                takc_proc.terminate()
            except OSError:
                pass
            try:
                takc_rc = takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            except subprocess.TimeoutExpired:
                try:
                    takc_proc.kill()
                except OSError:
                    pass
                try:
                    takc_rc = takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
                except subprocess.TimeoutExpired:
                    takc_rc = -1

        if stderr_thread is not None:
            stderr_thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)

        ffmpeg_err = err_bytes.decode("utf-8", errors="replace") if err_bytes else ""
        takc_err = " | ".join(takc_stderr_tail)
        combined_err = ffmpeg_err.strip()
        if takc_err:
            combined_err = (combined_err + " | " if combined_err else "") + "Takc: " + takc_err
        rc = ffmpeg_proc.returncode
        if rc == 0 and takc_rc != 0:
            rc = takc_rc if takc_rc is not None else -1
        return rc, out.decode("utf-8", errors="replace") if out else "", combined_err

    except Exception as exc:
        for proc in (ffmpeg_proc, takc_proc):
            if proc is not None and proc.poll() is None:
                try:
                    proc.kill()
                    proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
                except Exception:
                    pass
        if stderr_thread is not None:
            stderr_thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
        detail = " | ".join(takc_stderr_tail)
        return -1, "", str(exc) + (f" | Takc: {detail}" if detail else "")
    finally:
        for proc in (ffmpeg_proc, takc_proc):
            if proc is not None:
                for pipe in (proc.stdout, proc.stderr):
                    try:
                        if pipe is not None and (stderr_thread is None or not stderr_thread.is_alive() or pipe is not takc_proc.stderr):
                            pipe.close()
                    except OSError:
                        pass


# ------------------------------------------------------------------
# Temporary WAV conversion (FFmpeg)
# ------------------------------------------------------------------

# Share of a track's progress bar given to the FFmpeg decode; auCDtect fills the rest.
# Decoding is far quicker than the analysis, so a fixed share made short tracks
# jump to the share at once and then crawl. The share therefore grows with the
# track length: DECODE_PROGRESS_SHARE_MIN up to DECODE_SHARE_SHORT_S seconds,
# DECODE_PROGRESS_SHARE (the maximum) from DECODE_SHARE_LONG_S seconds, linear between.
DECODE_PROGRESS_SHARE = 25
DECODE_PROGRESS_SHARE_MIN = 5
DECODE_SHARE_SHORT_S = 120.0
DECODE_SHARE_LONG_S = 1800.0
# Formats FFmpeg decodes in seconds even for a half-hour file get a much smaller
# share over the same length range. Anything not listed (APE, DSD, video
# containers) keeps the range above.
DECODE_PROGRESS_SHARE_FAST = 8
DECODE_PROGRESS_SHARE_FAST_MIN = 3
DECODE_FAST_EXT = frozenset((
    ".flac", ".wav", ".wave", ".w64", ".aiff", ".aif", ".tak", ".wv", ".tta",
    ".m4a", ".alac", ".mp3", ".aac", ".ogg", ".opus",
))


def decode_progress_share(duration_s: float, suffix: str = "") -> int:
    """Return this track's decode share of the progress bar, in percent."""
    if suffix.lower() in DECODE_FAST_EXT:
        low, high = DECODE_PROGRESS_SHARE_FAST_MIN, DECODE_PROGRESS_SHARE_FAST
    else:
        low, high = DECODE_PROGRESS_SHARE_MIN, DECODE_PROGRESS_SHARE
    try:
        d = float(duration_s)
    except (TypeError, ValueError):
        return high
    if not (d > 0.0):  # unknown length (also NaN): keep the long-track default
        return high
    span = DECODE_SHARE_LONG_S - DECODE_SHARE_SHORT_S
    t = min(1.0, max(0.0, (d - DECODE_SHARE_SHORT_S) / span))
    share = low + t * (high - low)
    return int(round(share))


def create_temp_wav(src: Path, dst: Path, task_id=None, duration_s: float = 0.0, on_progress=None):
    """Create auCDtect input: PCM S16LE, 44.1 kHz, no dither.

    The channel count of the SOURCE is kept (a mono file stays mono): forcing
    stereo changes what auCDtect analyses and so can change its verdict. Stereo is only the second attempt, if
    ffmpeg fails with the original layout.

    duration_s and on_progress (optional) report the decoded fraction, 0..1.
    Without a known duration nothing is reported, as before."""
    if task_id is not None:
        with _DECODE_WARNINGS_LOCK:
            _DECODE_WARNINGS.pop(task_id, None)
            _DECODE_INFO.pop(task_id, None)
            _SOURCE_INFO_WARNINGS.discard(task_id)
            _HASH_WARNINGS.discard(task_id)
    for stale_path in (dst, _ascii_temp_wav_path(dst)):
        try:
            if stale_path.exists():
                stale_path.unlink()
        except Exception as e:
            logger.debug("create_temp_wav: could not remove stale file %s: %s", stale_path, e)

    try:
        info = sf.info(str(src))
        src_channels = max(1, info.channels)
    except Exception as e:
        logger.debug("create_temp_wav: sf.info failed for channel count on %s: %s", src, e)
        # Container/codec support in libsndfile is intentionally narrower than
        # FFmpeg's. Preserve mono/multichannel layouts for every fallback format,
        # not just TAK; otherwise mono M4A/AAC/APE/etc. could be forced to stereo.
        probe = probe_audio_stream(src)
        if probe and probe.get("channels"):
            src_channels = max(1, int(probe["channels"]))
        else:
            src_channels = TARGET_CHANNELS

    suffix = f"_{task_id}" if task_id is not None else ""
    ascii_tmp_dir = Path(tempfile.gettempdir())
    try:
        ascii_tmp_dir.mkdir(parents=True, exist_ok=True)
    except Exception as e:
        logger.warning("create_temp_wav: could not prepare temp directory %s: %s", ascii_tmp_dir, e)
        return False

    dst_ascii = ascii_tmp_dir / f"__aucdtect_{PROCESS_ID}{suffix}_tmp_ascii.wav"

    attempts = [src_channels]
    if src_channels != TARGET_CHANNELS:
        attempts.append(TARGET_CHANNELS)

    rc = None
    valid_output = False
    err = ""
    unsupported_tak_codec_seen = False
    for channels in attempts:
        cmd = [
            FFMPEG_CMD,
            "-hide_banner", "-nostdin", "-nostats", "-loglevel", _ffmpeg_decode_loglevel(src),
            "-y",
            "-i", str(src),
            "-map", "0:a:0",
            "-vn",
            "-map_metadata", "-1",
            "-ac", str(channels),
            "-ar", str(TARGET_SR),
            "-acodec", "pcm_s16le",
            str(dst_ascii),
        ]

        rc, _, err = run_cmd_try_extended(
            cmd, timeout=600,
            progress=(duration_s, on_progress) if on_progress is not None else None)
        if src.suffix.lower() == ".tak" and _is_unsupported_tak_codec_error(err):
            unsupported_tak_codec_seen = True
        valid_output = False
        try:
            valid_output = rc == 0 and dst_ascii.is_file() and dst_ascii.stat().st_size > 1024
        except OSError as e:
            logger.debug("create_temp_wav: could not inspect FFmpeg output %s: %s", dst_ascii, e)

        # FFmpeg's native TAK decoder covers common stream types. If it rejects
        # the stream, optionally retry through the official Takc CLI, piping its
        # WAV output directly into the same conversion command.
        if not valid_output and src.suffix.lower() == ".tak" and Path(TAKC_CMD).is_file() and rc != RC_TIMEOUT:
            try:
                if dst_ascii.exists():
                    dst_ascii.unlink()
            except OSError:
                pass
            logger.warning("FFmpeg TAK decode failed for %s; retrying via Takc.exe", src)
            rc, _, err = _run_ffmpeg_with_takc_input(
                cmd, src, timeout=600, duration_s=duration_s, on_progress=on_progress)
            try:
                valid_output = rc == 0 and dst_ascii.is_file() and dst_ascii.stat().st_size > 1024
            except OSError as e:
                logger.debug("create_temp_wav: could not inspect Takc-converted WAV %s: %s", dst_ascii, e)

        if valid_output:
            try:
                if dst_ascii.resolve() != dst.resolve():
                    try:
                        dst_ascii.replace(dst)
                    except OSError:
                        # Fallback for unusual filesystems/permissions. Do not
                        # report success unless the destination really exists.
                        shutil.copyfile(dst_ascii, dst)
                        dst_ascii.unlink()
                if dst.is_file() and dst.stat().st_size > 1024:
                    # Read-only FLAC diagnostics; the conversion command and PCM stay unchanged.
                    _record_decode_warning(task_id, src, dst, err)
                    return True
                logger.warning("create_temp_wav: output was not installed at destination %s", dst)
            except Exception as e:
                logger.warning("create_temp_wav: could not install converted WAV for %s: %s", src, e)

        logger.debug("create_temp_wav: attempt with %d channel(s) failed (rc=%s): %s",
                     channels, rc, err.strip() if err else "")
        if rc == RC_TIMEOUT:
            break

    if (
        unsupported_tak_codec_seen
        and src.suffix.lower() == ".tak"
        and not Path(TAKC_CMD).is_file()
    ):
        _notify_takc_required(src)
        if task_id is not None:
            with _DISK_FULL_LOCK:
                _TAKC_MISSING_TASKS.add(task_id)

    disk_full = _is_disk_full(rc, err)
    err_tail = ""
    if err and err.strip():
        err_tail = err.strip().splitlines()[-1][:200]
    logger.warning(
        "create_temp_wav: ffmpeg failed to convert %s (rc=%s, output_valid=%s)%s%s",
        src, _signed_rc(rc), valid_output,
        f" - DISK FULL? no space left in temp folder {ascii_tmp_dir}" if disk_full else "",
        f" | ffmpeg: {err_tail}" if err_tail else "",
    )
    if disk_full and task_id is not None:
        with _DISK_FULL_LOCK:
            _DISK_FULL_TASKS.add(task_id)
    logger.debug("create_temp_wav: ffmpeg stderr: %s", err.strip() if err else "")
    try:
        if dst_ascii.exists():
            dst_ascii.unlink()
    except Exception:
        pass
    try:
        if dst.exists() and dst.stat().st_size <= 1024:
            dst.unlink()
    except Exception:
        pass
    return False


# ------------------------------------------------------------------
# FFmpeg PCM streaming
# ------------------------------------------------------------------

# Max seconds FFmpeg may produce no stdout (inactivity, not total runtime);
# a watchdog kills stalled children.
FFMPEG_STREAM_TIMEOUT_SECONDS = 600
FFMPEG_STDERR_MAX_LINES = 50
FFMPEG_TERMINATE_GRACE_SECONDS = 3


def _ffmpeg_stream_mono_f32(src: Path, sr: int, chunk_frames: int, proc_sink=None):
    """Stream mono float32 PCM, retrying a failed TAK decode through Takc.exe.

    Retry is allowed only before the first PCM block is yielded, so a partial
    FFmpeg decode can never be restarted at sample zero and duplicated.
    """
    yielded = False
    try:
        for block in _ffmpeg_stream_pcm_f32_impl(
            src, sr, chunk_frames, use_takc=False, output_channels=1,
            proc_sink=proc_sink,
        ):
            yielded = True
            yield block
    except (RuntimeError, OSError, ValueError) as exc:
        if yielded or src.suffix.lower() != ".tak":
            raise
        if not Path(TAKC_CMD).is_file():
            if _is_unsupported_tak_codec_error(str(exc)):
                _notify_takc_required(src)
            raise
        logger.warning(
            "FFmpeg could not decode TAK file %s; retrying through Takc.exe: %s",
            src, exc,
        )
        yield from _ffmpeg_stream_pcm_f32_impl(
            src, sr, chunk_frames, use_takc=True, output_channels=1,
            proc_sink=proc_sink,
        )


def _ffmpeg_stream_stereo_f32(src: Path, sr: int, chunk_frames: int):
    """Stream stereo float32 PCM, retrying a failed TAK decode through Takc.exe."""
    yielded = False
    try:
        for block in _ffmpeg_stream_pcm_f32_impl(
            src, sr, chunk_frames, use_takc=False, output_channels=2,
        ):
            yielded = True
            yield block
    except (RuntimeError, OSError, ValueError) as exc:
        if yielded or src.suffix.lower() != ".tak":
            raise
        if not Path(TAKC_CMD).is_file():
            if _is_unsupported_tak_codec_error(str(exc)):
                _notify_takc_required(src)
            raise
        logger.warning(
            "FFmpeg could not decode TAK file %s; retrying stereo analysis through Takc.exe: %s",
            src, exc,
        )
        yield from _ffmpeg_stream_pcm_f32_impl(
            src, sr, chunk_frames, use_takc=True, output_channels=2,
        )


def _ffmpeg_stream_pcm_f32_impl(
    src: Path,
    sr: int,
    chunk_frames: int,
    *,
    use_takc: bool = False,
    output_channels: int = 1,
    proc_sink=None,
):
    """Stream float32 PCM in bounded frame chunks with a fixed output channel count.

    With use_takc=True, official Takc.exe supplies a streaming WAV on stdin;
    FFmpeg performs resampling and f32le output. No intermediate WAV is created.
    A one-channel result is a 1-D array; multi-channel results are [frames, channels].
    """
    output_channels = max(1, min(2, int(output_channels)))
    input_arg = "pipe:0" if use_takc else str(src)
    takc_proc = None
    takc_stderr_tail = deque(maxlen=FFMPEG_STDERR_MAX_LINES)
    takc_stderr_thread = None
    if use_takc:
        if src.suffix.lower() != ".tak" or not Path(TAKC_CMD).is_file():
            raise RuntimeError(f"Takc.exe is unavailable for TAK input: {src}")
        try:
            takc_proc = subprocess.Popen(
                [TAKC_CMD, "-d", str(src), "-"],
                stdin=subprocess.DEVNULL,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                bufsize=0,
            )
        except OSError as exc:
            raise RuntimeError(f"could not start Takc.exe for {src}: {exc}") from exc

        def _drain_takc_stderr():
            try:
                for raw_line in iter(takc_proc.stderr.readline, b""):
                    line = raw_line.decode("utf-8", errors="replace").rstrip()
                    if line:
                        takc_stderr_tail.append(line)
            except (OSError, ValueError):
                pass

        takc_stderr_thread = threading.Thread(
            target=_drain_takc_stderr, name="takc-stderr", daemon=True
        )
        takc_stderr_thread.start()


    cmd = [
        FFMPEG_CMD,
        "-nostdin", "-v", _ffmpeg_decode_loglevel(src, use_takc=use_takc),
        "-i", input_arg,
        "-map", "0:a:0",
        "-vn", "-sn", "-dn",
        "-f", "f32le",
        "-acodec", "pcm_f32le",
        "-ac", str(output_channels),
        "-ar", str(sr),
        "-"
    ]

    try:
        proc = subprocess.Popen(
            cmd,
            stdin=(takc_proc.stdout if takc_proc is not None else subprocess.DEVNULL),
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            # Unbuffered: stdout.read(n) returns as soon as any bytes arrive, so progress stays visible.
            bufsize=0,
        )
        # The child FFmpeg owns the read end now; close the parent's duplicate
        # so Takc receives a broken pipe promptly if FFmpeg exits early.
        if takc_proc is not None and takc_proc.stdout is not None:
            takc_proc.stdout.close()
    except Exception:
        if takc_proc is not None and takc_proc.poll() is None:
            try:
                takc_proc.terminate()
                takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            except Exception:
                try:
                    takc_proc.kill()
                    takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
                except Exception:
                    pass
        if takc_stderr_thread is not None:
            takc_stderr_thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
        try:
            if takc_proc is not None and takc_proc.stderr is not None:
                takc_proc.stderr.close()
        except OSError:
            pass
        raise
    if proc_sink is not None:
        # Hand the live Popen to the caller (early-start worker) so that a cancel
        # can terminate FFmpeg even while this generator is blocked in readinto().
        try:
            proc_sink(proc)
        except Exception:
            pass
    last_progress = time.monotonic()
    stderr_tail = deque(maxlen=FFMPEG_STDERR_MAX_LINES)
    finished = threading.Event()
    timed_out = threading.Event()

    def _drain_stderr():
        # Always drain stderr, but retain only the last few lines in memory.
        try:
            for raw_line in iter(proc.stderr.readline, b""):
                line = raw_line.decode("utf-8", errors="replace").rstrip()
                if line:
                    stderr_tail.append(line)
        except (OSError, ValueError):
            pass

    def _watchdog():
        timeout = FFMPEG_STREAM_TIMEOUT_SECONDS
        poll = max(0.05, min(1.0, timeout / 4.0))
        while True:
            if finished.wait(poll):
                return
            if time.monotonic() - last_progress > timeout:
                break
        timed_out.set()
        try:
            proc.terminate()
        except OSError:
            pass
        try:
            proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
        except subprocess.TimeoutExpired:
            try:
                proc.kill()
            except OSError:
                pass
            try:
                proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            except subprocess.TimeoutExpired:
                pass

    stderr_thread = threading.Thread(
        target=_drain_stderr, name="ffmpeg-stderr", daemon=True
    )
    watchdog_thread = threading.Thread(
        target=_watchdog, name="ffmpeg-watchdog", daemon=True
    )
    stderr_thread.start()
    watchdog_thread.start()

    chunk_frames = max(1, int(chunk_frames))
    total_values = chunk_frames * output_channels
    total_bytes = total_values * 4
    stream_error = None

    try:
        while True:
            # Read straight into the handed-out array (no bytearray accumulation or copy).
            buf = np.empty(total_values, dtype=np.float32)
            mv = memoryview(buf).cast("B")
            filled = 0
            while filled < total_bytes:
                n = proc.stdout.readinto(mv[filled:])
                if not n:
                    break
                filled += n
                last_progress = time.monotonic()  # progress marker for watchdog
            bytes_per_frame = 4 * output_channels
            if filled % bytes_per_frame:
                raise RuntimeError("FFmpeg returned an incomplete float32 PCM frame")
            frames = filled // bytes_per_frame
            if frames == 0:
                break
            # While the consumer works on the chunk, FFmpeg is idle by our
            # own choice; the inactivity watchdog must not count that time.
            last_progress = float("inf")
            used = buf if frames == chunk_frames else buf[:frames * output_channels]
            yield used if output_channels == 1 else used.reshape(frames, output_channels)
            last_progress = time.monotonic()
            if filled < total_bytes:
                break
    except BaseException as exc:
        stream_error = exc
        raise
    finally:
        # On normal EOF, give FFmpeg a moment to exit so a clean finish is not
        # mistaken for a still-running process and terminated (rc != 0).
        if stream_error is None and proc.poll() is None:
            try:
                proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            except subprocess.TimeoutExpired:
                pass
        # If the consumer abandons the generator early, don't leave FFmpeg
        # running or blocked on a full stdout pipe.
        if proc.poll() is None:
            try:
                proc.terminate()
            except OSError:
                pass
            try:
                proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            except subprocess.TimeoutExpired:
                try:
                    proc.kill()
                except OSError:
                    pass
                try:
                    proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
                except subprocess.TimeoutExpired:
                    pass

        finished.set()
        try:
            if proc.stdout:
                proc.stdout.close()
        except OSError:
            pass
        # Let the drain thread hit EOF on its own (the child is dead, so the
        # pipe closes). Never close proc.stderr while that thread may still be
        # blocked in readline() on it; only close once the thread has exited.
        stderr_thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
        if not stderr_thread.is_alive():
            try:
                if proc.stderr:
                    proc.stderr.close()
            except OSError:
                pass
        watchdog_thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)

        takc_returncode = None
        if takc_proc is not None:
            if stream_error is None and proc.returncode == 0 and takc_proc.poll() is None:
                try:
                    takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
                except subprocess.TimeoutExpired:
                    pass
            if takc_proc.poll() is None:
                try:
                    takc_proc.terminate()
                except OSError:
                    pass
                try:
                    takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
                except subprocess.TimeoutExpired:
                    try:
                        takc_proc.kill()
                    except OSError:
                        pass
                    try:
                        takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
                    except subprocess.TimeoutExpired:
                        pass
            takc_returncode = takc_proc.returncode
            if takc_stderr_thread is not None:
                takc_stderr_thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            try:
                if takc_proc.stderr and (takc_stderr_thread is None or not takc_stderr_thread.is_alive()):
                    takc_proc.stderr.close()
            except OSError:
                pass

        if stream_error is None:
            if timed_out.is_set():
                raise RuntimeError(
                    f"ffmpeg timed out after {FFMPEG_STREAM_TIMEOUT_SECONDS}s for {src}"
                    + (f": {' | '.join(stderr_tail)}" if stderr_tail else "")
                )
            if proc.returncode != 0:
                detail = " | ".join(stderr_tail)
                if takc_proc is not None:
                    takc_detail = " | ".join(takc_stderr_tail)
                    if takc_detail:
                        detail = (detail + " | " if detail else "") + "Takc: " + takc_detail
                    if takc_returncode is not None:
                        detail = (detail + " | " if detail else "") + f"Takc exit code {takc_returncode}"
                raise RuntimeError(
                    f"ffmpeg exited with code {proc.returncode} for {src}"
                    + (f": {detail}" if detail else "")
                )
            if takc_proc is not None and takc_returncode != 0:
                detail = " | ".join(takc_stderr_tail)
                raise RuntimeError(
                    f"Takc.exe exited with code {takc_returncode} for {src}"
                    + (f": {detail}" if detail else "")
                )


class _EarlyPcmStream:
    """Mono float32 PCM decoded by FFmpeg on a worker thread, started before the
    consumer needs the first block.

    The Real-Time preview builds its figure, background and palette (about a second
    of Matplotlib work) before the first STFT column. Starting FFmpeg first lets the
    decode overlap that work; the bounded queue (depth x PREVIEW_CHUNK_SAMPLES x 4
    bytes, ~2 MB at the default depth) stops the decoder from running far ahead.

    Iterating yields exactly what _ffmpeg_stream_mono_f32() would yield and raises
    the same exception from the same place, so the consumer loop can treat both alike.

    close() is the guaranteed cancel: it stops the worker, kills FFmpeg through the
    Popen handed over by the generator and waits (bounded) for the thread. Calling it after a normal EOF is a no-op."""

    _END = object()

    def __init__(self, src: Path, sr: int, chunk_frames: int, depth: int = 8):
        self._src = src
        self._sr = int(sr)
        self._chunk_frames = int(chunk_frames)
        self._queue = queue.Queue(maxsize=max(2, int(depth)))
        self._stop = threading.Event()
        self._finished = threading.Event()
        self._lock = threading.Lock()
        self._proc = None
        self._error = None
        self._thread = None
        self._exhausted = False

    def start(self) -> "_EarlyPcmStream":
        with self._lock:
            if self._thread is None and not self._stop.is_set():
                self._thread = threading.Thread(
                    target=self._run, name="preview-early-ffmpeg", daemon=True)
                self._thread.start()
        return self

    @staticmethod
    def _signal(proc, hard: bool) -> None:
        try:
            if proc.poll() is None:
                proc.kill() if hard else proc.terminate()
        except Exception:
            pass

    def _on_proc(self, proc) -> None:
        with self._lock:
            self._proc = proc
            cancelled = self._stop.is_set()
        if cancelled:
            # close() ran before FFmpeg existed: do not let it decode anything.
            self._signal(proc, hard=True)

    def _put(self, item) -> bool:
        while not self._stop.is_set():
            try:
                self._queue.put(item, timeout=0.1)
                return True
            except queue.Full:
                continue
        return False

    def _run(self) -> None:
        gen = None
        try:
            gen = _ffmpeg_stream_mono_f32(
                self._src, self._sr, self._chunk_frames, proc_sink=self._on_proc)
            for chunk in gen:
                if not self._put(chunk):
                    break
        except BaseException as exc:            # re-raised in the consumer thread
            if not self._stop.is_set():
                self._error = exc
        finally:
            if gen is not None:
                try:
                    gen.close()                 # runs the generator's own FFmpeg cleanup
                except BaseException:
                    pass
            self._finished.set()
            self._put(self._END)

    def __iter__(self):
        return self

    def __next__(self):
        self.start()
        while True:
            if self._exhausted:
                raise StopIteration
            try:
                item = self._queue.get(timeout=0.25)
            except queue.Empty:
                # Every chunk is queued before _finished is set, so an empty queue
                # after that means the worker ended without a sentinel (cancel path).
                if self._finished.is_set() and self._queue.empty():
                    item = self._END
                else:
                    continue
            if item is self._END:
                self._exhausted = True
                error = self._error
                if error is not None and not self._stop.is_set():
                    raise error
                raise StopIteration
            return item

    def close(self) -> None:
        self._stop.set()
        with self._lock:
            thread = self._thread
            proc = self._proc
        if thread is None:
            return
        if proc is not None:
            # Hard kill at once: the decoded PCM is being discarded, and a polite
            # terminate() is ignored on POSIX while FFmpeg is blocked writing into a
            # full pipe nobody reads any more (Windows terminate() is already hard).
            self._signal(proc, hard=True)
        thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS + 1.0)
        if thread.is_alive():
            with self._lock:
                proc = self._proc
            if proc is not None:
                self._signal(proc, hard=True)
            thread.join(timeout=2.0 * FFMPEG_TERMINATE_GRACE_SECONDS + 1.0)
        try:
            while True:
                self._queue.get_nowait()
        except queue.Empty:
            pass


# ------------------------------------------------------------------
# Audio stream probing
# ------------------------------------------------------------------

def _probe_audio_packet_stats(
    src: Path,
    fallback_duration_sec: float | None = None,
    *,
    timeout_sec: float = 180.0,
) -> tuple[float | None, float | None]:
    """Return (audio duration seconds, measured audio-packet bitrate in kbps).

    Packet timing is used only for the selected first audio stream. It is a
    fallback for raw/elementary formats that omit duration metadata, and avoids
    deriving audio duration from a longer video or other stream in a container.
    """
    cmd = [
        FFPROBE_CMD,
        "-v", "error",
        "-select_streams", "a:0",
        "-show_packets",
        "-show_entries", "packet=size,pts_time,dts_time,duration_time",
        "-of", "compact=p=0:nk=0",
        str(src),
    ]
    rc, output, error = run_cmd_try_extended(cmd, timeout=timeout_sec)
    if rc != 0 or not output.strip():
        logger.debug(
            "audio packet probe failed for %s (rc=%s): %s",
            src, rc, (error or "no packet output").strip()[:240],
        )
        return None, None

    total_packet_bytes = 0
    packet_count = 0
    min_start = None
    max_end = None
    duration_sum = 0.0
    positive_duration_count = 0
    min_timestamp = None
    max_timestamp = None

    for raw_line in output.splitlines():
        fields = {}
        for part in raw_line.strip().split("|"):
            if "=" not in part:
                continue
            key, value = part.split("=", 1)
            fields[key.strip()] = value.strip()

        try:
            packet_size = int(fields.get("size", ""))
        except (TypeError, ValueError, OverflowError):
            packet_size = 0
        if packet_size > 0:
            total_packet_bytes += packet_size
            packet_count += 1

        start = None
        for key in ("pts_time", "dts_time"):
            try:
                candidate = float(fields.get(key, ""))
                if math.isfinite(candidate):
                    start = candidate
                    break
            except (TypeError, ValueError, OverflowError):
                continue

        try:
            packet_duration = float(fields.get("duration_time", ""))
            if not math.isfinite(packet_duration) or packet_duration <= 0.0:
                packet_duration = None
        except (TypeError, ValueError, OverflowError):
            packet_duration = None

        if packet_duration is not None:
            duration_sum += packet_duration
            positive_duration_count += 1

        if start is not None:
            min_timestamp = start if min_timestamp is None else min(min_timestamp, start)
            max_timestamp = start if max_timestamp is None else max(max_timestamp, start)
            min_start = start if min_start is None else min(min_start, start)
            if packet_duration is not None:
                packet_end = start + packet_duration
                max_end = packet_end if max_end is None else max(max_end, packet_end)

    packet_duration_sec = None
    if min_start is not None and max_end is not None and max_end > min_start:
        packet_duration_sec = max_end - min_start
    elif positive_duration_count and duration_sum > 0.0:
        # Some elementary demuxers provide per-packet durations without PTS.
        packet_duration_sec = duration_sum
    elif min_timestamp is not None and max_timestamp is not None and max_timestamp > min_timestamp:
        # Last-resort timestamp span when packet duration_time is omitted.
        packet_duration_sec = max_timestamp - min_timestamp

    duration_for_rate = packet_duration_sec
    if fallback_duration_sec is not None:
        try:
            fallback = float(fallback_duration_sec)
            if math.isfinite(fallback) and fallback > 0.0:
                duration_for_rate = fallback
        except (TypeError, ValueError, OverflowError):
            pass

    rate_kbps = None
    if total_packet_bytes > 0 and packet_count > 0 and duration_for_rate and duration_for_rate > 0.0:
        candidate_rate = total_packet_bytes * 8.0 / duration_for_rate / 1000.0
        if math.isfinite(candidate_rate) and candidate_rate > 0.0:
            rate_kbps = candidate_rate

    if packet_duration_sec is not None or rate_kbps is not None:
        logger.debug(
            "audio packet stats for %s: duration=%s s, bitrate=%s kbps (%d packets, %d bytes)",
            src,
            f"{packet_duration_sec:.6f}" if packet_duration_sec is not None else "n/a",
            f"{rate_kbps:.3f}" if rate_kbps is not None else "n/a",
            packet_count,
            total_packet_bytes,
        )
    return packet_duration_sec, rate_kbps


@dataclass(frozen=True)
class _SpectrogramAudioInfo:
    """Audio metadata shared by PNG export and the live preview."""
    sample_rate: int
    total_frames: int
    duration_sec: float
    channels: int
    format_ext: str
    bit_depth: str
    codec_name: str = ""
    stream_bitrate_kbps: float | None = None
    file_bitrate_kbps: float | None = None
    bitrate_basis: str = "file"


def _probe_audio_info(src: Path, *, measure_packet_bitrate: bool = False) -> _SpectrogramAudioInfo:
    """Probe the source using the same libsndfile/ffprobe paths as PNG export."""
    ext = src.suffix.lower()
    # "Does libsndfile choke on this container/codec", not "is it lossy": .tta/.wv/.alac are
    # lossless but unreadable by sf.SoundFile(), so they use the ffprobe/ffmpeg branch.
    sf_incompatible = {
        ".mp4", ".m4a", ".aac", ".mp3", ".opus", ".ogg", ".mpg", ".wma",
        ".tta", ".tak", ".wv", ".alac", ".ape", ".dsf", ".dff",
        ".mka", ".mkv", ".ac3", ".eac3", ".ec3", ".dts", ".dtshd", ".thd", ".truehd", ".mlp",
        ".shn", ".mpc", ".mp1", ".mp2", ".w64", ".caf", ".avi", ".latm", ".loas",
        ".vob", ".m2ts", ".mts", ".ts",
    }

    codec_name = ext.lstrip(".").lower()
    stream_bitrate_kbps = None
    bitrate_basis = "file"
    packet_stats = None

    sf_file = None
    if ext not in sf_incompatible:
        try:
            sf_file = sf.SoundFile(str(src))
        except Exception as e:
            # Some WAV containers carry compressed audio (for example MP2).
            # libsndfile may reject their fmt chunk even though FFmpeg can
            # demux and decode them; fall through to the existing FFprobe path.
            logger.debug(
                "_probe_audio_info: libsndfile could not open %s; falling back to ffprobe: %s",
                src, e,
            )

    if sf_file is not None:
        try:
            if not _is_known_source_frames(sf_file.frames):
                logger.debug(
                    "_probe_audio_info: libsndfile reports unknown total sample count for %s; using ffprobe",
                    src,
                )
                sf_file.close()
                sf_file = None
        except Exception as exc:
            logger.debug("_probe_audio_info: could not inspect libsndfile frame count for %s: %s", src, exc)
            try:
                sf_file.close()
            except Exception:
                pass
            sf_file = None

    if sf_file is not None:
        with sf_file as f:
            sr = f.samplerate
            total_frames = f.frames
            duration_sec = total_frames / sr
            channels = f.channels

            fmt_ext = src.suffix.upper().lstrip(".")
            subtype = f.subtype.upper()
            pcm_bits = 0
            if "PCM_16" in subtype or "16" in subtype:
                bit_depth = "16-bit"
                pcm_bits = 16
            elif "PCM_24" in subtype or "24" in subtype:
                bit_depth = "24-bit"
                pcm_bits = 24
            elif "PCM_32" in subtype or "32" in subtype:
                bit_depth = "32-bit"
                pcm_bits = 32
            elif "FLOAT" in subtype:
                bit_depth = "32-bit Float"
                pcm_bits = 32
            elif "DOUBLE" in subtype:
                bit_depth = "64-bit Float"
                pcm_bits = 64
            elif subtype in ("PCM_U8", "PCM_S8"):
                bit_depth = "8-bit PCM"
                pcm_bits = 8
            else:
                bit_depth = subtype

            if ext == ".flac":
                codec_name = "flac"
            elif "PCM_16" in subtype:
                codec_name = "pcm_s16le"
            elif "PCM_24" in subtype:
                codec_name = "pcm_s24le"
            elif "PCM_32" in subtype:
                codec_name = "pcm_s32le"
            elif "FLOAT" in subtype:
                codec_name = "pcm_f32le"
            elif "DOUBLE" in subtype:
                codec_name = "pcm_f64le"

            if ext in {".aif", ".aiff"}:
                # libsndfile exposes the PCM subtype but not its byte order.
                # Ask FFprobe for AIFF/AIFC codec_name so big-endian AIFF is
                # not mislabeled as little-endian PCM in Preview.
                aiff_probe = probe_audio_stream(src)
                raw_probe_codec = (aiff_probe or {}).get("raw_codec_name")
                if raw_probe_codec and raw_probe_codec.startswith("pcm_"):
                    codec_name = raw_probe_codec
                elif not raw_probe_codec:
                    codec_name = ""

            if pcm_bits > 0 and ((codec_name or "").startswith("pcm_") or ext in {".wav", ".wave", ".aif", ".aiff", ".w64"}):
                stream_bitrate_kbps = float(sr * channels * pcm_bits) / 1000.0
                bitrate_basis = "pcm"
    if sf_file is None:
        cmd = [
            FFPROBE_CMD,
            "-v", "error",
            "-select_streams", "a:0",
            "-show_entries", "stream=sample_rate,channels,duration,duration_ts,time_base,codec_name,profile,bits_per_raw_sample,bits_per_sample,bits_per_coded_sample,bit_rate:format=duration,size,bit_rate",
            "-of", "json",
            str(src),
        ]

        # Same path fallbacks as other ffprobe calls; UTF-8 decoding; 30 s for cold disks.
        p_rc, p_out, p_err = run_cmd_try_extended(cmd, timeout=30)

        if p_rc != 0 or not p_out.strip():
            raise RuntimeError(
                f"ffprobe failed for {src.name}: {p_err.strip()[:200]}"
            )

        try:
            probe_data = json.loads(p_out)
        except json.JSONDecodeError as je:
            raise RuntimeError(
                f"ffprobe returned invalid JSON for {src.name}: {je}"
            )

        streams = probe_data.get("streams")
        if not streams:
            raise RuntimeError(
                f"ffprobe found no audio streams in {src.name}"
            )

        stream = streams[0]

        sr = int(stream["sample_rate"])
        channels = int(stream["channels"])

        raw_duration = stream.get("duration")
        try:
            duration_sec = float(raw_duration) if raw_duration is not None else 0.0
        except (ValueError, TypeError, OverflowError):
            duration_sec = 0.0

        # Some elementary streams expose duration_ts/time_base but omit the
        # decimal duration field. Prefer that exact stream-level value.
        if not (math.isfinite(duration_sec) and duration_sec > 0.0):
            try:
                duration_ts = float(stream.get("duration_ts"))
                num, den = (int(x) for x in str(stream.get("time_base", "")).split("/", 1))
                candidate_duration = duration_ts * num / den if den else 0.0
                if math.isfinite(candidate_duration) and candidate_duration > 0.0:
                    duration_sec = candidate_duration
            except (TypeError, ValueError, ZeroDivisionError, OverflowError):
                pass

        raw_codec_name = str(stream.get("codec_name") or ext.lstrip(".")).strip()
        codec_profile = str(stream.get("profile") or "").strip() or None
        codec_name = (_display_codec_name(raw_codec_name, codec_profile) or raw_codec_name).lower()
        packet_stats = None
        if not (math.isfinite(duration_sec) and duration_sec > 0.0):
            # Raw LATM/LOAS, MLP and TrueHD may have neither stream nor format
            # duration. Their audio packet timestamps/durations are the next
            # best source and are independent of any other stream in a mux.
            packet_stats = _probe_audio_packet_stats(src)
            packet_duration = packet_stats[0]
            if packet_duration is not None and math.isfinite(packet_duration) and packet_duration > 0.0:
                duration_sec = packet_duration

        if not (math.isfinite(duration_sec) and duration_sec > 0.0):
            try:
                format_duration = float((probe_data.get("format") or {}).get("duration"))
                if math.isfinite(format_duration) and format_duration > 0.0:
                    duration_sec = format_duration
            except (TypeError, ValueError, OverflowError):
                pass

        decoded_total_frames = None
        if ext == ".mpc":
            # Exact SV8 sample count (FFprobe rounds the duration down to whole audio blocks).
            sv8_info = _musepack_sv8_stream_info(src)
            if sv8_info is not None and sv8_info[1] == int(sr):
                decoded_total_frames = sv8_info[0]
                duration_sec = sv8_info[0] / float(sv8_info[1])
        if not (math.isfinite(duration_sec) and duration_sec > 0.0) and ext == ".shn":
            try:
                decoded_total_frames, duration_sec = _measure_decoded_audio_frames(src, sr)
            except Exception as e:
                logger.debug(
                    "_probe_audio_info: decoded-PCM duration fallback failed for %s: %s",
                    src, e,
                )

        if not (math.isfinite(duration_sec) and duration_sec > 0.0):
            raise RuntimeError(
                f"could not determine duration for {src.name} "
                f"(file may be corrupted, truncated, or use an "
                f"unsupported container) -- refusing to render a "
                f"blank spectrogram"
            )

        total_frames = (
            int(decoded_total_frames)
            if decoded_total_frames is not None
            else int(duration_sec * sr)
        )

        fmt_ext = ext.lstrip(".").upper()
        raw_stream_rate = stream.get("bit_rate")
        try:
            raw_stream_rate = float(raw_stream_rate)
            if math.isfinite(raw_stream_rate) and raw_stream_rate > 0.0:
                stream_bitrate_kbps = raw_stream_rate / 1000.0
                bitrate_basis = "stream"
        except (TypeError, ValueError, OverflowError):
            stream_bitrate_kbps = None
        codec_label = (_display_codec_name(raw_codec_name, codec_profile) or raw_codec_name).upper()
        if codec_label.startswith("DSD"):
            codec_label = "DSD"
        bit_depth = codec_label if codec_label else "lossy"

        _bits, _is_float, _depth_kind = _source_bit_depth(
            raw_codec_name, codec_profile, stream)
        if _depth_kind == "depth":
            bit_depth = f"{_bits}-bit Float" if _is_float else f"{_bits}-bit"
        elif _depth_kind == "pcm":
            bit_depth = "PCM"
        # "dsd": keep codec_label ("DSD"); "none": keep the codec label
        # (companded PCM shows the codec name, never a numeric depth).
        if (_depth_kind == "depth"
                and (codec_name or "").startswith("pcm_")
                and stream_bitrate_kbps is None):
            stream_bitrate_kbps = float(sr * channels * _bits) / 1000.0
            bitrate_basis = "pcm"

    # Vorbis stream.bit_rate is commonly a nominal encoder value, not the
    # measured average. Measure its audio packets even when FFprobe reports a
    # value. For other codecs, packet measurement remains the fallback when
    # stream.bit_rate is absent; PCM uses its exact sample-format calculation.
    is_vorbis = codec_name.lower() == "vorbis"
    if measure_packet_bitrate and bitrate_basis != "pcm" and (stream_bitrate_kbps is None or is_vorbis):
        packet_rate = packet_stats[1] if packet_stats is not None else None
        # A duration-only packet pass may have had no usable packet timing
        # and therefore could not calculate a rate. Retry with the known
        # audio duration (or the container fallback) instead of silently
        # dropping the stream bitrate.
        if packet_rate is None:
            packet_stats = _probe_audio_packet_stats(src, duration_sec)
            packet_rate = packet_stats[1]
        if packet_rate is not None:
            stream_bitrate_kbps = packet_rate
            bitrate_basis = "packets"
        elif is_vorbis:
            # Do not display the nominal Vorbis header value as if it were an
            # average. Let the UI fall back to file average when measurement
            # is unavailable.
            stream_bitrate_kbps = None
            bitrate_basis = "file"

    try:
        file_size_bytes = int(src.stat().st_size)
        file_bitrate_kbps = (file_size_bytes * 8.0 / duration_sec / 1000.0) if duration_sec > 0.0 else None
        if file_bitrate_kbps is not None and (not math.isfinite(file_bitrate_kbps) or file_bitrate_kbps <= 0.0):
            file_bitrate_kbps = None
    except (OSError, TypeError, ValueError, OverflowError):
        file_bitrate_kbps = None

    return _SpectrogramAudioInfo(
        sample_rate=sr,
        total_frames=total_frames,
        duration_sec=duration_sec,
        channels=channels,
        format_ext=fmt_ext,
        bit_depth=bit_depth,
        codec_name=codec_name,
        stream_bitrate_kbps=stream_bitrate_kbps,
        file_bitrate_kbps=file_bitrate_kbps,
        bitrate_basis=bitrate_basis if stream_bitrate_kbps is not None else "file",
    )


# ------------------------------------------------------------------
# Spectrogram accumulation and zoom cache
# ------------------------------------------------------------------

class SpectrogramAccumulator:
    """Incremental STFT magnitude accumulator shared by PNG and preview paths."""

    def __init__(
        self,
        total_columns: int,
        visual_columns: int,
        *,
        db_floor: float = CLIP_DB_MIN,
        full_resolution_store=None,
        reduction: str = "max",
    ):
        self.n_fft = FFT_N
        self.hop = HOP
        self.total_columns = int(total_columns)
        self.visual_columns = max(1, int(visual_columns))
        self.db_floor = float(db_floor)
        self.full_resolution_store = full_resolution_store
        self.reduction = "mean" if str(reduction).lower() in ("mean", "average") else "max"
        self.S_vis_accumulator = np.zeros(
            (self.n_fft // 2 + 1, self.visual_columns),
            dtype=np.float32,
        )
        # Average mode stores a sum of per-frame dB values for each display
        # column (Spek-style temporal log-domain averaging). Counts are separate.
        self._visual_counts = np.zeros(self.visual_columns, dtype=np.int32)
        # Second Average-mode sum with a near-zero amplitude floor (1e-12). It is
        # used only when the whole track is so quiet (max magnitude <= 1e-5)
        # that the regular 1e-5 clamp would flatten it. Normal files never read it.
        self._visual_db_sum_lo = (
            np.zeros((self.n_fft // 2 + 1, self.visual_columns), dtype=np.float32)
            if self.reduction == "mean" else None
        )
        self.max_magnitude = 0.0
        self.columns_processed = 0
        self.max_filled_target = 0
        self.prev_tail = np.empty(0, dtype=np.float32)
        # Edge handling: the periodic Hann window is 0 at its first sample, and
        # the ordinary frame grid never covers the EOF remainder. Two extra
        # "edge frames" (head/tail) are peak-merged into the first/last column
        # so an impulse at sample 0 or at the final sample stays visible
        # without shifting any regular frame.
        self._head_done = False
        self._last_samples = np.empty(0, dtype=np.float32)
        self._last_frame_mag = None
        self._finished = False
        # Peak of the raw decoded samples, before any window. Used to tell a
        # genuinely silent file from a very quiet one whose windowed STFT
        # magnitudes happen to be tiny.
        self._input_peak = 0.0

    @staticmethod
    def _edge_window() -> np.ndarray:
        n = FFT_N
        return (0.5 - 0.5 * np.cos(2.0 * np.pi * np.arange(n) / n)).astype(np.float32)

    def feed(self, y_chunk: np.ndarray) -> int:
        """Consume one decoded mono float32 chunk; return total STFT frames consumed."""
        y_chunk = np.asarray(y_chunk, dtype=np.float32)
        half = self.n_fft // 2
        if y_chunk.size:
            self._last_samples = np.concatenate([self._last_samples, y_chunk])[-half:]
            chunk_peak = float(np.max(np.abs(y_chunk)))
            if chunk_peak > self._input_peak:
                self._input_peak = chunk_peak
        head_src = None
        if not self._head_done and y_chunk.size:
            head_src = y_chunk[:half].copy()
            self._head_done = True
        if self.prev_tail.size > 0:
            y_chunk = np.concatenate([self.prev_tail, y_chunk])

        # Pad a short final fragment to a full FFT window.
        if len(y_chunk) < self.n_fft:
            y_chunk = np.pad(y_chunk, (0, self.n_fft - len(y_chunk)))

        n_frames_chunk = 1 + (len(y_chunk) - self.n_fft) // self.hop
        S_chunk = np.abs(
            _stft(
                y_chunk,
                n_fft=self.n_fft,
                hop_length=self.hop,
                window="hann",
                center=False,
            )
        )

        if head_src is not None and S_chunk.shape[1] > 0:
            # Head frame: window starts half a window BEFORE sample 0, so
            # sample 0 sits at the window centre (weight 1.0). Merged into
            # frame 0 by peak; the frame grid is not changed.
            head = np.zeros(self.n_fft, dtype=np.float32)
            head[half:half + head_src.size] = head_src
            head_mag = np.abs(np.fft.rfft(head * self._edge_window()))
            S_chunk = np.array(S_chunk, copy=True)
            S_chunk[:, 0] = np.maximum(S_chunk[:, 0], head_mag.astype(S_chunk.dtype))

        if S_chunk.size:
            self.max_magnitude = max(self.max_magnitude, float(np.max(S_chunk)))

        # The ordinary accumulator still performs its own Peak Hold time
        # reduction. Preview may additionally persist every uncollapsed STFT
        # frame so a zoom request can re-render from source resolution.
        if self.full_resolution_store is not None:
            self.full_resolution_store.append(S_chunk)

        self.prev_tail = y_chunk[n_frames_chunk * self.hop:].copy()

        for i in range(S_chunk.shape[1]):
            if self.total_columns > self.visual_columns:
                target = min(
                    (self.columns_processed * self.visual_columns) // self.total_columns,
                    self.visual_columns - 1,
                )
            else:
                target = min(self.columns_processed, self.visual_columns - 1)

            if self.reduction == "mean":
                frame_db = _amplitude_to_db(S_chunk[:, i], ref=1.0, top_db=None)
                self.S_vis_accumulator[:, target] += frame_db
                self._visual_db_sum_lo[:, target] += _amplitude_to_db(
                    S_chunk[:, i], ref=1.0, amin=1e-12, top_db=None)
                self._visual_counts[target] += 1
            else:
                self.S_vis_accumulator[:, target] = np.maximum(
                    self.S_vis_accumulator[:, target],
                    S_chunk[:, i],
                )

            if target > self.max_filled_target:
                self.max_filled_target = target

            self.columns_processed += 1

        if S_chunk.shape[1] > 0:
            self._last_frame_mag = np.array(S_chunk[:, -1], dtype=np.float32, copy=True)

        return self.columns_processed

    def finish(self) -> None:
        """Merge the EOF remainder into the last column. Call once after the last feed()."""
        if self._finished or self.columns_processed < 1 or self._last_samples.size == 0:
            return
        self._finished = True
        tail = np.zeros(self.n_fft, dtype=np.float32)
        tail[:self._last_samples.size] = self._last_samples
        # Last real sample sits at window centre; zeros follow.
        tail_mag = np.abs(np.fft.rfft(tail * self._edge_window())).astype(np.float32)
        last_mag = self._last_frame_mag
        if last_mag is None:
            return
        merged = np.maximum(last_mag, tail_mag)
        if self.full_resolution_store is not None:
            patch = getattr(self.full_resolution_store, "max_into_last", None)
            if patch is not None and not patch(tail_mag):
                # The zoom cache could not take the last frame. Mark it
                # unavailable so callers fall back to the main accumulator
                # instead of rendering a zoom that silently lacks the last edge.
                if getattr(self.full_resolution_store, "available", False):
                    self.full_resolution_store.available = False
                    self.full_resolution_store.failure_reason = (
                        self.full_resolution_store.failure_reason
                        or "could not update the final preview cache frame")
        self.max_magnitude = max(self.max_magnitude, float(np.max(merged)))
        idx = self.columns_processed - 1
        if self.total_columns > self.visual_columns:
            target = min((idx * self.visual_columns) // self.total_columns,
                         self.visual_columns - 1)
        else:
            target = min(idx, self.visual_columns - 1)
        if self.reduction == "mean":
            self.S_vis_accumulator[:, target] += (
                _amplitude_to_db(merged, ref=1.0, top_db=None)
                - _amplitude_to_db(last_mag, ref=1.0, top_db=None)
            )
            self._visual_db_sum_lo[:, target] += (
                _amplitude_to_db(merged, ref=1.0, amin=1e-12, top_db=None)
                - _amplitude_to_db(last_mag, ref=1.0, amin=1e-12, top_db=None)
            )
        else:
            self.S_vis_accumulator[:, target] = np.maximum(
                self.S_vis_accumulator[:, target], merged)

    def snapshot_db(self, reference_floor: float = 0.0) -> np.ndarray:
        """Return the currently accumulated spectrogram in dB, without mutating state.

        reference_floor > 0 keeps the normalisation reference from dropping below
        that magnitude (used by live preview frames only).
        """
        actual_cols = min(
            self.visual_columns,
            max(1, self.max_filled_target + 1),
        )
        S_vis_accumulator = self.S_vis_accumulator[:, :actual_cols]
        if self.reduction == "mean":
            counts = self._visual_counts[:actual_cols]
            mean_db = S_vis_accumulator.copy()
            valid = counts > 0
            if np.any(valid):
                mean_db[:, valid] /= counts[valid][None, :]
            if np.any(~valid):
                mean_db[:, ~valid] = self.db_floor
            if self._input_peak <= 0.0 or self.max_magnitude <= 0.0:
                S_db = np.full(mean_db.shape, self.db_floor, dtype=np.float32)
            elif reference_floor > 0.0:
                reference_db = 20.0 * np.log10(max(1e-5, self.max_magnitude, reference_floor))
                S_db = np.clip(mean_db - reference_db, self.db_floor, 0.0)
            elif self.max_magnitude <= 1e-5:
                # Non-zero but very quiet track: use the 1e-12-floor sums so it
                # is not flattened by the regular 1e-5 clamp.
                lo = self._visual_db_sum_lo[:, :actual_cols].copy()
                if np.any(valid):
                    lo[:, valid] /= counts[valid][None, :]
                reference_db = 20.0 * np.log10(max(1e-12, self.max_magnitude))
                S_db = np.clip(lo - reference_db, self.db_floor, 0.0)
                if np.any(~valid):
                    S_db[:, ~valid] = self.db_floor
            else:
                reference_db = 20.0 * np.log10(max(1e-5, self.max_magnitude))
                S_db = np.clip(mean_db - reference_db, self.db_floor, 0.0)
            return S_db.astype(np.float32, copy=False)

        acc_max = float(S_vis_accumulator.max())
        if self._input_peak <= 0.0 or acc_max <= 0.0:
            # Digital silence (the decoded PCM itself is all zero): normalising
            # to the (zero) maximum would paint the whole image at 0 dB.
            S_db = np.full(S_vis_accumulator.shape, self.db_floor, dtype=np.float32)
        else:
            # Non-silent input, normally with acc_max > 1e-5. For a non-zero but
            # very quiet file (acc_max <= 1e-5, e.g. a lone low-level impulse, or
            # one the Hann window attenuated) the amplitude floor is lowered so
            # the 1e-5 clamp does not flatten it to a uniform image.
            S_db = _amplitude_to_db(
                S_vis_accumulator,
                ref=max(acc_max, reference_floor) if reference_floor > 0.0 else np.max,
                amin=1e-5 if acc_max > 1e-5 else 1e-12,
                top_db=abs(self.db_floor),
            )
            S_db = np.clip(S_db, self.db_floor, 0.0)

        return S_db


class SpectrogramPreviewStore:
    """Temporary file-backed raw STFT history for interactive zoom.

    The store is deliberately written with ordinary file I/O rather than a writable
    np.memmap.  A writable mapping can raise an uncatchable SIGBUS on POSIX when the
    backing volume runs out of space.  Normal file writes report ENOSPC as OSError,
    allowing preview to continue without full-resolution zoom.
    """

    MIN_FREE_RESERVE = 32 * 1024 * 1024
    FREE_SPACE_MARGIN = 0.10
    VIEW_CHUNK_COLUMNS = 64
    MAX_VIEW_READ_BYTES = 16 * 1024 * 1024

    def __init__(self, expected_frames: int, n_bins: int):
        self.n_bins = int(n_bins)
        self.capacity = max(1, int(expected_frames) + 4)
        self.frame_count = 0
        self.max_magnitude = 0.0
        self.available = True
        self.failure_reason = ""
        self._row_bytes = self.n_bins * np.dtype(np.float32).itemsize
        self._temp_dir = tempfile.TemporaryDirectory(prefix=f"AW_spectro_preview_{os.getpid()}_")
        self.path = os.path.join(self._temp_dir.name, "stft_f32.bin")
        self._handle = None

        try:
            # This is a conservative preflight, not a reservation.  Space can be
            # consumed by another process after this check, so every subsequent
            # write is still guarded and can disable zoom cleanly.
            expected_bytes = self.capacity * self._row_bytes
            try:
                free_bytes = shutil.disk_usage(self._temp_dir.name).free
            except OSError:
                free_bytes = None
            if free_bytes is not None:
                reserve = max(
                    self.MIN_FREE_RESERVE,
                    int(math.ceil(expected_bytes * self.FREE_SPACE_MARGIN)),
                )
                if expected_bytes + reserve > free_bytes:
                    raise OSError(
                        errno.ENOSPC,
                        "not enough free space for full-resolution spectrogram cache "
                        f"(need about {expected_bytes / (1024 ** 2):.0f} MiB plus reserve; "
                        f"available {free_bytes / (1024 ** 2):.0f} MiB)",
                    )

            # Unbuffered writes make each successful write visible to later reads
            # through this handle and prevent a buffered close/flush from hiding
            # an ENOSPC condition until much later.
            self._handle = open(self.path, "w+b", buffering=0)
        except Exception:
            self._temp_dir.cleanup()
            raise

    def _grow(self, required: int):
        if required <= self.capacity:
            return
        # The regular file grows only as bytes are actually written.  Capacity is
        # bookkeeping, not a sparse pre-allocation, so this operation cannot
        # silently reserve an arbitrarily large temporary file.
        self.capacity = max(required, self.capacity * 2)

    def append(self, spectrum: np.ndarray):
        # Input is [frequency, time]; storage is row-major [time, frequency]
        # so a contiguous time window is cheap to read for viewport rendering.
        if not self.available:
            return False
        block = np.ascontiguousarray(np.asarray(spectrum, dtype=np.float32).T)
        if block.ndim != 2 or block.shape[1] != self.n_bins:
            raise ValueError("unexpected STFT block shape for preview history")
        start = self.frame_count
        end = start + block.shape[0]
        self._grow(end)

        # Write the full chunk before advancing frame_count.  If the disk fills
        # part-way through, the partial tail is ignored and the current preview
        # keeps its already accumulated low-resolution frames.
        try:
            self._handle.seek(start * self._row_bytes, os.SEEK_SET)
            payload = memoryview(block).cast("B")
            offset = 0
            while offset < payload.nbytes:
                written = self._handle.write(payload[offset:])
                if written is None or written <= 0:
                    raise OSError(errno.EIO, "short write while storing preview FFT data")
                offset += written
        except OSError as exc:
            self.available = False
            self.failure_reason = str(exc) or "temporary preview cache write failed"
            return False

        if block.size:
            self.max_magnitude = max(self.max_magnitude, float(np.max(block)))
        self.frame_count = end
        return True

    def max_into_last(self, spectrum_col: np.ndarray) -> bool:
        """Peak-merge one [frequency] magnitude vector into the last stored frame.

        On an I/O failure the cache is marked unavailable (like append()), because
        the last row may be half-written; returns False.
        """
        if not self.available or self._handle is None or self.frame_count < 1:
            return False
        col = np.asarray(spectrum_col, dtype=np.float32).reshape(-1)
        if col.size != self.n_bins:
            return False
        pos = (self.frame_count - 1) * self._row_bytes
        try:
            self._handle.seek(pos, os.SEEK_SET)
            raw = self._handle.read(self._row_bytes)
            if len(raw) != self._row_bytes:
                raise OSError(errno.EIO, "short read while updating last preview frame")
            merged = np.ascontiguousarray(
                np.maximum(np.frombuffer(raw, dtype=np.float32), col), dtype=np.float32)
            self._handle.seek(pos, os.SEEK_SET)
            payload = memoryview(merged).cast("B")
            offset = 0
            while offset < payload.nbytes:
                written = self._handle.write(payload[offset:])
                if written is None or written <= 0:
                    raise OSError(errno.EIO, "short write while updating last preview frame")
                offset += written
        except OSError as exc:
            self.available = False
            self.failure_reason = str(exc) or "temporary preview cache update failed"
            return False
        self.max_magnitude = max(self.max_magnitude, float(np.max(merged)))
        return True

    def flush(self):
        if self._handle is not None:
            self._handle.flush()

    def db_view(
        self,
        output_columns: int,
        expected_total_columns: int,
        reduction: str = "max",
    ):
        """Build a full-FFT view with bounded reads and selectable time reduction.

        ``mean`` averages per-frame spectral levels in dB within each output
        column, following Spek's temporal log-domain aggregation principle.
        ``max`` is Peak Hold.
        """
        reduction = "mean" if str(reduction).lower() in ("mean", "average") else "max"
        if not self.available or self._handle is None:
            raise OSError(errno.ENOSPC, self.failure_reason or "preview cache is unavailable")
        # Very quiet but non-zero track (store peak > 0 means some real sample was
        # non-zero, since edge frames are merged in): lower the amplitude floor so
        # the 1e-5 clamp does not erase it. For every other track amin stays 1e-5.
        quiet_amin = 1e-12 if 0.0 < self.max_magnitude <= 1e-5 else 1e-5
        output_columns = max(1, int(output_columns))
        rows = self.n_bins
        expected = max(1, int(expected_total_columns), self.frame_count)
        out_store = np.empty((output_columns, rows), dtype=np.float32)
        valid_output = np.zeros(output_columns, dtype=bool)
        max_read_frames = max(1, self.MAX_VIEW_READ_BYTES // self._row_bytes)
        max_columns_by_bytes = max(
            1,
            int(max_read_frames * output_columns / expected),
        )
        batch_columns = max(1, min(self.VIEW_CHUNK_COLUMNS, max_columns_by_bytes))

        def read_bin_reduce(first_frame: int, last_frame: int) -> np.ndarray:
            """Read one time interval in bounded pieces and reduce per frequency bin."""
            reduced = None
            for read_first in range(first_frame, last_frame, max_read_frames):
                read_last = min(last_frame, read_first + max_read_frames)
                byte_count = (read_last - read_first) * self._row_bytes
                self._handle.seek(read_first * self._row_bytes, os.SEEK_SET)
                raw = bytearray(byte_count)
                raw_view = memoryview(raw)
                read_offset = 0
                while read_offset < byte_count:
                    chunk = self._handle.read(byte_count - read_offset)
                    if not chunk:
                        raise OSError(errno.EIO, "short read while rendering full-resolution preview")
                    raw_view[read_offset:read_offset + len(chunk)] = chunk
                    read_offset += len(chunk)
                source_frames = np.frombuffer(raw, dtype=np.float32).reshape(-1, rows)
                if reduction == "mean":
                    # Spek accumulates the FFT's log-power values and divides
                    # by the number of time windows; AW expresses the same
                    # level as 20*log10(magnitude) relative to its track peak.
                    frame_db = _amplitude_to_db(source_frames, ref=1.0, amin=quiet_amin, top_db=None)
                    part_reduced = np.sum(frame_db, axis=0, dtype=np.float64)
                else:
                    part_reduced = np.max(source_frames, axis=0)
                if reduced is None:
                    reduced = part_reduced
                elif reduction == "mean":
                    reduced += part_reduced
                else:
                    np.maximum(reduced, part_reduced, out=reduced)
            if reduced is None:
                return np.zeros(rows, dtype=np.float32)
            if reduction == "mean":
                reduced = (reduced / max(1, last_frame - first_frame)).astype(np.float32)
            return reduced

        chunk_start = 0
        while chunk_start < output_columns:
            chunk_end = min(output_columns, chunk_start + batch_columns)
            intervals = []
            valid_intervals = []
            for pixel_x in range(chunk_start, chunk_end):
                if expected > output_columns:
                    # Downsampling: mirror SpectrogramAccumulator.feed(). Frame i
                    # belongs to column floor(i*C/E), so column x owns the frame
                    # interval [ceil(x*E/C), ceil((x+1)*E/C)).
                    first = -((-pixel_x * expected) // output_columns)
                    last = -((-(pixel_x + 1) * expected) // output_columns)
                else:
                    # Upsampling (short tracks): the accumulator keeps one source
                    # frame per column and imshow expands those columns. Sample the
                    # same source column that nearest-neighbour rendering selects.
                    first = (pixel_x * expected) // output_columns
                    last = ((pixel_x + 1) * expected) // output_columns
                if last <= first:
                    last = first + 1
                first = min(first, max(0, expected - 1))
                last = min(max(first + 1, last), expected)
                available_first = min(first, self.frame_count)
                available_last = min(last, self.frame_count)
                intervals.append((available_first, available_last))
                if available_last > available_first:
                    valid_intervals.append((available_first, available_last))

            if not valid_intervals:
                out_store[chunk_start:chunk_end, :] = 0.0
                chunk_start = chunk_end
                continue

            read_first = min(item[0] for item in valid_intervals)
            read_last = max(item[1] for item in valid_intervals)
            read_frames = read_last - read_first

            # Adjacent output intervals share one contiguous source span. If it
            # fits the byte budget, read it once and reduce each output column.
            # Otherwise process this batch one pixel at a time, with read_bin_max
            # splitting even a single very long interval into <=16 MiB pieces.
            if read_frames <= max_read_frames:
                byte_count = read_frames * self._row_bytes
                self._handle.seek(read_first * self._row_bytes, os.SEEK_SET)
                raw = bytearray(byte_count)
                raw_view = memoryview(raw)
                read_offset = 0
                while read_offset < byte_count:
                    chunk = self._handle.read(byte_count - read_offset)
                    if not chunk:
                        raise OSError(errno.EIO, "short read while rendering full-resolution preview")
                    raw_view[read_offset:read_offset + len(chunk)] = chunk
                    read_offset += len(chunk)
                source_frames = np.frombuffer(raw, dtype=np.float32).reshape(-1, rows)
                for offset, (available_first, available_last) in enumerate(intervals):
                    pixel_x = chunk_start + offset
                    if available_last <= available_first:
                        # Store zero magnitude here; the shared dB conversion below
                        # turns it into the configured floor without special-casing
                        # a column after normalization.
                        out_store[pixel_x, :] = 0.0
                        continue
                    source_block = source_frames[
                        available_first - read_first:available_last - read_first, :
                    ]
                    if reduction == "mean":
                        source_db = _amplitude_to_db(source_block, ref=1.0, amin=quiet_amin, top_db=None)
                        out_store[pixel_x, :] = np.mean(source_db, axis=0, dtype=np.float32)
                    else:
                        out_store[pixel_x, :] = np.max(source_block, axis=0)
                    valid_output[pixel_x] = True
            else:
                for offset, (available_first, available_last) in enumerate(intervals):
                    pixel_x = chunk_start + offset
                    if available_last <= available_first:
                        # Store zero magnitude here; the shared dB conversion below
                        # turns it into the configured floor without special-casing
                        # a column after normalization.
                        out_store[pixel_x, :] = 0.0
                        continue
                    out_store[pixel_x, :] = read_bin_reduce(available_first, available_last)
                    valid_output[pixel_x] = True

            chunk_start = chunk_end

        normalization_reference = self.max_magnitude
        if normalization_reference <= 0.0:
            out_store[:, :] = CLIP_DB_MIN
        elif reduction == "mean":
            # out_store already contains the mean of each frame's dB values.
            # Subtract the track-wide peak reference only after temporal averaging.
            reference_db = 20.0 * np.log10(max(quiet_amin, normalization_reference))
            out_store -= reference_db
            np.clip(out_store, CLIP_DB_MIN, 0.0, out=out_store)
            out_store[~valid_output, :] = CLIP_DB_MIN
        else:
            out_store = _amplitude_to_db(
                out_store.T, ref=normalization_reference, amin=quiet_amin, top_db=None
            ).T
            np.clip(out_store, CLIP_DB_MIN, 0.0, out=out_store)
            # When duration probing overestimates the decoded length, output
            # columns beyond frame_count must stay at the explicit display floor.
            out_store[~valid_output, :] = CLIP_DB_MIN

        return out_store.T, ()

    def close(self):
        handle, self._handle = self._handle, None
        if handle is not None:
            try:
                handle.close()
            except Exception:
                pass
        try:
            self._temp_dir.cleanup()
        except Exception:
            pass


# ------------------------------------------------------------------
# Spectrogram plot layout
# ------------------------------------------------------------------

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


# ------------------------------------------------------------------
# Real-Time preview: binary protocol
# ------------------------------------------------------------------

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


# ------------------------------------------------------------------
# PNG encoding
# ------------------------------------------------------------------
# Single PNG encoder shared by the normal export and the Real-Time window's
# "Save PNG". Both paths must go through encode_png_bytes() so identical
# pixels always give an identical, equally small file.
#
#   * RGB instead of RGBA when the image is fully opaque (it always is here):
#     the constant alpha channel only costs bytes. A frame with any
#     non-opaque pixel keeps its alpha, so the pixels are never changed.
#   * oxipng is OPTIONAL and used only when the "PNG optimization via oxipng"
#     setting is on (CFG.optimize_png / --optimize-png). It re-picks the
#     per-row filters, which is where almost all of the saving comes from
#     (about 2x smaller than zlib alone on spectrograms). It is lossless and
#     its level-2 run takes well under a second.
#   * By default (setting off), and whenever oxipng is unavailable or fails,
#     the output is written by Pillow at zlib level 9: larger, still lossless,
#     still the same for both paths. An oxipng problem never fails an export.
_PNG_DPI = 100          # written to the pHYs chunk; same as the canvas base DPI
_PNG_OXIPNG_LEVEL = 2   # 0..6; level 4 gains ~0.06% for ~4x the time

try:
    import oxipng as _oxipng
except Exception:       # missing or broken native module: Pillow-only fallback
    _oxipng = None


_PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"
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


# ------------------------------------------------------------------
# Real-Time preview: rendering and main loop
# ------------------------------------------------------------------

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
    db_owners = ()
    try:
        fig, canvas, ax, cax, _ = _create_spectrogram_canvas(scale=scale)
        canvas.draw()
        renderer = canvas.get_renderer()
        target_columns = max(1, int(round(ax.get_window_extent(renderer).width)))
        db_matrix, db_owners = store.db_view(
            output_columns=target_columns,
            expected_total_columns=expected_total_columns,
            reduction=reduction,
        )
        img, _cbar = _configure_spectrogram_plot(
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
            pass
        fig = None
        canvas = ax = cax = img = _cbar = crop = None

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
        db_owners = ()
        if fig is not None:
            try:
                fig.clear()
            except Exception:
                pass
        # Drop every Matplotlib reference to the temporary view before returning.
        img = _cbar = canvas = ax = cax = crop = None
        # The rendered view is an in-memory array; only the raw STFT cache remains
        # on disk and is removed when the preview closes.
        try:
            import gc
            gc.collect()
        except Exception:
            pass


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

    def locate_plot(decoded, valid):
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

    try:
        # Sentinel passes inspect only the image axes. Hiding the colorbar avoids
        # rebuilding its ticks while the image temporarily contains marker data.
        cbar.ax.set_visible(False)

        pair_count = int(source_rows) * int(source_columns)
        combined_ok = False
        if source_rows <= 2049 and pair_count < 0xFFFFFF:
            try:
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

                combined_ok = True
            except RuntimeError as exc:
                # Never turn a faster-path failure into a failed preview: fall back to the
                # two-pass sentinel method below.
                logger.warning("single-pass sentinel mapping failed (%s); using two-pass mapping", exc)
        if not combined_ok:
            # Two-pass method: used when the dimensions do not fit in the
            # 24-bit combined marker, or when the single pass failed.
            def draw_sentinel(test_values, count):
                sentinel_cmap, sentinel_norm = _preview_sentinel_cmap(count)
                img.set_data(test_values)
                img.set_cmap(sentinel_cmap)
                img.set_norm(sentinel_norm)
                raw = _preview_raw_rgba(fig, crop)
                decoded, valid = _preview_decode_sentinel(raw, count)
                plot_rect, rx0, ry0, rx1, ry1 = locate_plot(decoded, valid)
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
        # The next raw render (background or final edge) redraws the restored image.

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


def _preview_build_palette():
    cmap = matplotlib.colormaps["magma"]
    rgba = np.asarray(cmap(np.arange(256), bytes=True), dtype=np.uint8)
    palette_bgra = np.ascontiguousarray(rgba[:, [2, 1, 0, 3]])
    return cmap, rgba, palette_bgra


def _preview_db_to_indices(S_db: np.ndarray, db_floor: float) -> np.ndarray:
    """Match Matplotlib Normalize + 256-entry cmap LUT indexing (floor, clamp 255)."""
    norm = Normalize(vmin=db_floor, vmax=0.0, clip=False)
    normalized = np.asarray(norm(S_db))
    indices = np.floor(normalized * 256.0).astype(np.int64)
    return np.clip(indices, 0, 255).astype(np.uint8)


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


def _preview_make_frame_pixels(
    accumulator: SpectrogramAccumulator,
    row_map: np.ndarray,
    col_map: np.ndarray,
    db_floor: float,
    *,
    final: bool,
    snapshot: np.ndarray | None = None,
):
    # Final rendering already needs this exact dB matrix for the antialiased
    # plot edge. Reuse it for the Indexed8 frame instead of aggregating twice.
    if snapshot is None:
        snapshot = accumulator.snapshot_db(
            reference_floor=0.0 if final else PREVIEW_LIVE_REFERENCE_FLOOR
        )
    filled_columns = min(snapshot.shape[1], len(col_map))
    if final:
        x_filled = len(col_map)
    else:
        x_filled = int(np.searchsorted(col_map, filled_columns, side="left"))
    if x_filled <= 0:
        return 0, b""

    mapped_columns = col_map[:x_filled]
    if mapped_columns.size and int(mapped_columns.max()) >= snapshot.shape[1]:
        raise RuntimeError("live frame mapping references an unfilled source column")
    indices = _preview_db_to_indices(
        snapshot[row_map[:, None], mapped_columns[None, :]],
        db_floor,
    )
    return x_filled, np.ascontiguousarray(indices).tobytes()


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


def _run_spectro_preview(
    audio_path: Path,
    stream,
    reduction: str = "max",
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
                pass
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
        audio_info = _probe_audio_info(audio_path, measure_packet_bitrate=False)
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
                    packet_result["stats"] = _probe_audio_packet_stats(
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
        audio_stream = _EarlyPcmStream(audio_path, sr, PREVIEW_CHUNK_SAMPLES)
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
                        pass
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
                    pass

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
            pass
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
                pass
        if fig is not None:
            try:
                fig.clear()
            except Exception:
                pass
        if preview_store is not None:
            try:
                preview_store.close()
            except Exception:
                pass


# ------------------------------------------------------------------
# Frequency analysis
# ------------------------------------------------------------------

FREQUENCY_ANALYSIS_MAGIC = b"AWFA"
FREQUENCY_ANALYSIS_VERSION = 1
FREQUENCY_ANALYSIS_MAX_WINDOWS = 2048
FREQUENCY_ANALYSIS_FFT_SIZES = (1024, 2048, 4096, 8192, 16384, 32768, 65536)
# Fixed protocol range for the dBFS curves. The WPF plot uses the same bounds.
# Float decodes of lossy sources (MP3/AAC) can exceed 0 dBFS, so the top is +6.
FREQUENCY_ANALYSIS_DB_MIN = -160.0
FREQUENCY_ANALYSIS_DB_MAX = 6.0
FREQUENCY_ANALYSIS_BLOCK_FRAMES = 16384
# FFprobe reports an estimated frame count. Allow common codec delay/padding
# without another decode, but do not let a large FFT hide a meaningful relative
# error on short files. The fixed allowance covers typical MP3/AAC priming and
# frame padding; the ratio scales for long recordings, with a 10% hard cap.
FREQUENCY_ANALYSIS_PADDING_FRAMES = 2304
FREQUENCY_ANALYSIS_LENGTH_TOLERANCE_RATIO = 0.005
FREQUENCY_ANALYSIS_LENGTH_TOLERANCE_CAP = 0.10


def _frequency_write_all(stream, payload) -> None:
    view = memoryview(payload).cast("B")
    offset = 0
    while offset < view.nbytes:
        written = stream.write(view[offset:])
        if written is None or written <= 0:
            raise BrokenPipeError("frequency-analysis output pipe was closed")
        offset += written


def _frequency_window_limit(fft_size: int) -> int:
    """Maximum number of FFT windows for one analysis at this FFT size."""
    # Keep the amount of FFT input data approximately bounded as larger FFT
    # sizes are selected, while retaining enough windows for a stable
    # full-track average on long recordings.
    max_fft_samples = FREQUENCY_ANALYSIS_MAX_WINDOWS * 16384
    return max(256, min(FREQUENCY_ANALYSIS_MAX_WINDOWS, max_fft_samples // int(fft_size)))


def _plan_frequency_starts(total_frames: int, fft_size: int) -> np.ndarray:
    """Uniformly spaced FFT window start positions for a track of total_frames.

    The first window starts at frame 0 and, when more than one window is used,
    the last one ends exactly at the end of the track. The count never exceeds
    _frequency_window_limit(). For a file only slightly longer than one FFT,
    two heavily overlapping windows are retained so the final audio is covered.
    """
    total_frames = max(1, int(total_frames))
    fft_size = int(fft_size)
    if total_frames <= fft_size:
        return np.asarray([0], dtype=np.int64)
    natural_count = 1 + (total_frames - fft_size) // max(1, fft_size // 2)
    # Any track longer than one FFT needs at least a beginning and an ending
    # window. For a duration only slightly above fft_size these windows overlap
    # heavily, but that is preferable to never examining the final audio.
    window_count = max(2, min(_frequency_window_limit(fft_size), int(natural_count)))
    starts = np.linspace(0, total_frames - fft_size, window_count, dtype=np.int64)
    return np.unique(starts)


def _frequency_length_tolerance(frames: int) -> int:
    """Allowed FFprobe frame-count error for an audio stream of this length."""
    frames = max(1, int(frames))
    tolerance = max(
        FREQUENCY_ANALYSIS_PADDING_FRAMES,
        int(frames * FREQUENCY_ANALYSIS_LENGTH_TOLERANCE_RATIO),
    )
    # The cap prevents the fixed codec-padding allowance from becoming a large
    # relative error on very short sources.
    return min(tolerance, max(1, int(frames * FREQUENCY_ANALYSIS_LENGTH_TOLERANCE_CAP)))


def _frequency_length_mismatch(estimated_frames: int, decoded_frames: int) -> bool:
    """True when FFprobe's frame estimate is materially wrong."""
    return abs(int(decoded_frames) - int(estimated_frames)) > _frequency_length_tolerance(decoded_frames)


def _frequency_analysis_pass(
    src: Path,
    sr: int,
    source_channels: int,
    fft_size: int,
    starts: np.ndarray,
    abandon_beyond=None,
):
    """Decode src once and accumulate L/R power spectra at the given starts.

    Returns (power_sum[2, bins], processed_windows, decoded_frames, abandoned).

    Once ``abandon_beyond`` is crossed, FFT accumulation stops but PCM decoding
    continues through EOF. The caller discards this partial spectrum and replans
    the windows from the full decoded-frame count. This deliberately corrects
    the 0.7.3 baseline implementation, which returned immediately after the
    threshold-crossing block despite its docstring describing an EOF drain.
    """

    bins = fft_size // 2 + 1
    # Periodic Hann (same as the spectrogram STFT), the right choice for spectral analysis.
    window = (0.5 - 0.5 * np.cos(2.0 * np.pi * np.arange(fft_size) / fft_size)).astype(np.float32)
    window_sum = float(np.sum(window, dtype=np.float64))
    if not math.isfinite(window_sum) or window_sum <= 0.0:
        raise RuntimeError("could not construct the Hann window")
    amplitude_scale = 2.0 / window_sum
    power_sum = np.zeros((2, bins), dtype=np.float64)
    processed_windows = 0
    # Reusable C-contiguous channel-first workspace. The decoded PCM remains
    # interleaved as (frames, 2); each selected frame is windowed directly into
    # this buffer so rfft can transform two contiguous channel rows along axis 1.
    windowed = np.empty((2, fft_size), dtype=np.float32, order="C")

    pending = np.empty((0, 2), dtype=np.float32)
    pending_start = 0
    # Keep only the most recent FFT-sized tail. The final analysis window is
    # deliberately added at EOF from this buffer, so small tolerated FFprobe
    # padding errors cannot leave real end-of-file samples outside the analysis.
    # Fixed-size ring buffer: copying the rolling tail with np.concatenate on
    # every 16k PCM block becomes expensive for long recordings at FFT=65536.
    # This keeps memory and per-block work bounded independently of track length.
    tail_buffer = np.empty((fft_size, 2), dtype=np.float32)
    tail_write_pos = 0
    tail_count = 0
    decoded_frames = 0
    next_index = 0
    abandoned = False

    def add_frame(
        frame: np.ndarray,
        frame_window: np.ndarray = None,
        frame_amplitude_scale: float = None,
    ):
        nonlocal processed_windows
        active_window = window if frame_window is None else frame_window
        active_scale = amplitude_scale if frame_amplitude_scale is None else frame_amplitude_scale
        # frame is interleaved (frames, channels). Write its windowed transpose
        # into reusable C-order (channels, frames) storage before the FFT.
        np.multiply(frame.T, active_window[None, :], out=windowed)
        spectrum = np.fft.rfft(windowed, axis=1)
        magnitude = np.abs(spectrum).astype(np.float64) * active_scale
        # A real-valued one-sided spectrum does not double DC or Nyquist.
        magnitude[:, 0] *= 0.5
        if fft_size % 2 == 0:
            magnitude[:, -1] *= 0.5
        power_sum[:, :] += magnitude * magnitude
        processed_windows += 1

    if source_channels == 1:
        # Avoid FFmpeg's default -ac 2 mono upmix attenuation. A mono source
        # is duplicated at unity gain so the displayed dBFS level remains
        # referenced to the original decoded signal.
        pcm_blocks = (
            np.column_stack((block, block))
            for block in _ffmpeg_stream_mono_f32(src, sr, FREQUENCY_ANALYSIS_BLOCK_FRAMES)
        )
    else:
        # Stereo is preserved; multichannel sources use FFmpeg's normal
        # stereo downmix before left/right power analysis.
        pcm_blocks = _ffmpeg_stream_stereo_f32(src, sr, FREQUENCY_ANALYSIS_BLOCK_FRAMES)

    block_iter = iter(pcm_blocks)
    exhausted = False
    try:
        while True:
            try:
                block = next(block_iter)
            except StopIteration:
                exhausted = True
                break

            if block.ndim != 2 or block.shape[1] != 2:
                raise RuntimeError("FFmpeg returned unexpected stereo PCM shape")
            if abandoned:
                # Keep decoding to EOF so the
                # caller can re-plan from the true decoded length.
                decoded_frames += int(block.shape[0])
                continue
            block_frames = int(block.shape[0])
            if block_frames >= fft_size:
                tail_buffer[:, :] = block[-fft_size:]
                tail_write_pos = 0
                tail_count = fft_size
            elif block_frames > 0:
                first_count = min(block_frames, fft_size - tail_write_pos)
                tail_buffer[tail_write_pos:tail_write_pos + first_count, :] = block[:first_count]
                remaining = block_frames - first_count
                if remaining:
                    tail_buffer[:remaining, :] = block[first_count:]
                tail_write_pos = (tail_write_pos + block_frames) % fft_size
                tail_count = min(fft_size, tail_count + block_frames)
            if pending.size == 0:
                pending = block
                pending_start = decoded_frames
            else:
                pending = np.concatenate((pending, block), axis=0)
            decoded_frames += int(block.shape[0])

            # Reserve the last planned slot for an EOF-aligned window. All earlier
            # windows are processed as the stream arrives; the final slot is always
            # replaced with [decoded_frames - fft_size, decoded_frames) after EOF.
            # Process the first planned window as soon as it is available, even
            # when the probe estimate was shorter than one FFT and therefore only
            # planned a single start. If the actual decode is slightly longer than
            # one FFT but still within codec-padding tolerance, EOF will add a second
            # tail-aligned window without requiring another decode.
            while next_index < max(1, len(starts) - 1):
                frame_start = int(starts[next_index])
                frame_end = frame_start + fft_size
                if frame_end > decoded_frames:
                    break
                offset = frame_start - pending_start
                if offset < 0 or offset + fft_size > len(pending):
                    raise RuntimeError("frequency-analysis frame fell outside the decode buffer")
                add_frame(pending[offset:offset + fft_size])
                next_index += 1

            keep_from = int(starts[next_index]) if next_index < max(1, len(starts) - 1) else decoded_frames
            discard = max(0, min(len(pending), keep_from - pending_start))
            if discard:
                pending = pending[discard:]
                pending_start += discard

            if abandon_beyond is not None and decoded_frames > abandon_beyond:
                abandoned = True
                pending = np.empty((0, 2), dtype=np.float32)
                # Stop FFT accumulation but keep consuming subsequent PCM blocks
                # to EOF. The caller uses the complete decoded-frame count to
                # re-plan the second pass.
    finally:
        if not exhausted:
            try:
                close = getattr(block_iter, "close", None)
                if close is not None:
                    close()
            except Exception:
                pass

    if abandoned:
        return power_sum, processed_windows, decoded_frames, True

    if decoded_frames >= fft_size:
        # Always include a window ending at the actual EOF. This corrects small
        # tolerated codec delay/padding differences in a single decode pass.
        if tail_count != fft_size:
            raise RuntimeError("the final frequency-analysis window is incomplete")
        final_start = decoded_frames - fft_size
        # If the last already-processed planned window happens to coincide with
        # the actual EOF (for example, a file exactly one FFT long while the
        # probe estimate is a few padding samples longer), do not count it twice.
        last_processed_start = int(starts[next_index - 1]) if next_index > 0 else -1
        if final_start != last_processed_start:
            if tail_write_pos == 0:
                final_tail = tail_buffer
            else:
                final_tail = np.concatenate((tail_buffer[tail_write_pos:], tail_buffer[:tail_write_pos]), axis=0)
            add_frame(final_tail)
    elif decoded_frames > 0:
        # Short files still get one centered, zero-padded window. Before the
        # ring buffer fills it has not wrapped, so valid samples occupy [0:n].
        frame = np.zeros((fft_size, 2), dtype=np.float32)
        available = tail_buffer[:tail_count]
        if len(available) == 0:
            raise RuntimeError("no decoded audio samples were available")
        offset = max(0, (fft_size - len(available)) // 2)
        short_window = (
            (0.5 - 0.5 * np.cos(2.0 * np.pi * np.arange(len(available)) / len(available))).astype(np.float32)
            if len(available) >= 4 else np.ones(len(available), dtype=np.float32)
        )
        frame[offset:offset + len(available)] = available
        padded_window = np.zeros(fft_size, dtype=np.float32)
        padded_window[offset:offset + len(available)] = short_window
        short_window_sum = float(np.sum(short_window, dtype=np.float64))
        if short_window_sum <= 0.0:
            raise RuntimeError("could not normalize the short audio window")
        add_frame(frame, padded_window, 2.0 / short_window_sum)

    return power_sum, processed_windows, decoded_frames, False


def _calculate_frequency_spectrum(src: Path, fft_size: int):
    """Return averaged left/right dBFS spectra for one decoded track.

    Uses the contiguous FFT workspace while retaining the existing windowing,
    accumulation precision and AWFA output format.
    """
    if fft_size not in FREQUENCY_ANALYSIS_FFT_SIZES:
        raise ValueError("unsupported FFT size")

    audio_info = _probe_audio_info(src, measure_packet_bitrate=False)

    sr = int(audio_info.sample_rate)
    estimated_frames = max(1, int(audio_info.total_frames))
    source_channels = max(1, int(audio_info.channels))
    if sr <= 0:
        raise ValueError("invalid sample rate")

    starts = _plan_frequency_starts(estimated_frames, fft_size)
    abandon_beyond = estimated_frames + _frequency_length_tolerance(estimated_frames)
    power_sum, processed_windows, decoded_frames, abandoned = _frequency_analysis_pass(
        src, sr, source_channels, fft_size, starts, abandon_beyond=abandon_beyond,
    )

    if abandoned or _frequency_length_mismatch(estimated_frames, decoded_frames):
        if decoded_frames <= 0:
            raise RuntimeError("no decoded audio samples were available")
        replan = "abandoned" if abandoned else "length-mismatch"
        logger.warning(
            "frequency analysis: FFprobe estimated %d frames but %d were decoded; "
            "re-planning FFT windows from the decoded length (reason=%s)",
            estimated_frames, decoded_frames, replan,
        )
        starts = _plan_frequency_starts(decoded_frames, fft_size)
        power_sum, processed_windows, _decoded_again, _ = _frequency_analysis_pass(
            src, sr, source_channels, fft_size, starts, abandon_beyond=None,
        )

    if processed_windows <= 0:
        raise RuntimeError("no audio windows were available for frequency analysis")

    mean_power = power_sum / float(processed_windows)
    amplitude = np.sqrt(np.maximum(mean_power, 1e-20))
    dbfs = 20.0 * np.log10(np.maximum(amplitude, 1e-8))
    dbfs = np.clip(dbfs, FREQUENCY_ANALYSIS_DB_MIN, FREQUENCY_ANALYSIS_DB_MAX).astype("<f4")

    return sr, processed_windows, dbfs[0], dbfs[1]


def run_frequency_analysis(args) -> int:
    """Decode one audio file and emit AWFA v1 metadata plus two dBFS curves."""
    out_stream = None
    try:
        try:
            sys.stdout.flush()
        except Exception:
            pass
        out_fd = os.dup(1)
        if os.name == "nt":
            import msvcrt
            msvcrt.setmode(out_fd, os.O_BINARY)
        os.dup2(2, 1)
        out_stream = os.fdopen(out_fd, "wb", buffering=0)
    except Exception as exc:
        print(f"Unable to initialise binary frequency-analysis stdout: {exc}", file=sys.stderr)
        return 2

    try:
        values = list(args)
        unknown_flags = [value for value in values if str(value).startswith("-")]
        if len(values) != 2 or unknown_flags:
            raise ValueError("usage: AW.exe --frequency-analysis <audio file> <fft-size>")
        src = Path(os.path.expanduser(values[0]))
        try:
            fft_size = int(values[1])
        except (TypeError, ValueError, OverflowError):
            raise ValueError("FFT size must be one of 1024, 2048, 4096, 8192, 16384, 32768 or 65536")
        sr, window_count, left_db, right_db = _calculate_frequency_spectrum(src, fft_size)
        bins = int(len(left_db))
        header = struct.pack(
            "<4sHIIIII",
            FREQUENCY_ANALYSIS_MAGIC,
            FREQUENCY_ANALYSIS_VERSION,
            int(sr),
            int(fft_size),
            2,
            bins,
            int(window_count),
        )
        _frequency_write_all(out_stream, header)
        _frequency_write_all(out_stream, left_db.tobytes(order="C"))
        _frequency_write_all(out_stream, right_db.tobytes(order="C"))
        return 0
    except Exception as exc:
        logger.warning("frequency analysis failed: %s", exc)
        try:
            print(str(exc), file=sys.stderr, flush=True)
        except Exception:
            pass
        return 2
    finally:
        try:
            out_stream.close()
        except Exception:
            pass


def run_spectro_preview(args, reduction: str = "max") -> int:
    """Isolate stdout as binary before emitting the standard AWSP v6 preview protocol."""
    out_stream = None
    try:
        try:
            sys.stdout.flush()
        except Exception:
            pass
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
            pass
        return 2

    try:
        preview_args = list(args)
        unknown_flags = [a for a in preview_args if a.startswith("-")]
        if len(preview_args) != 1 or unknown_flags:
            raise ValueError("usage: AW.py --spectro-preview <audio file>")
        return _run_spectro_preview(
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
            pass


# ------------------------------------------------------------------
# Warm worker (--warm / --warm-light)
# ------------------------------------------------------------------
# The launcher keeps one idle, already-imported AW process per kind and hands it
# the work of the next window: the first stdin line is
#     AWWARM1 <the same argument string a cold launch would get>\n
# (UTF-8, Windows command-line quoting). Everything after that line is the normal
# stdin of the requested mode (VIEW=/AVG= control lines for the preview, raw BGRA
# pixels for --encode-png). stdout carries only the mode's own binary protocol and
# stderr only its own messages: while idle the worker writes to neither (stderr is
# parked on the null device so a full pipe can never block it). The worker serves
# exactly one command and exits; EOF on stdin before a command (launcher closed
# the pipe on idle expiry or exit) is a clean exit with code 0.

WARM_COMMAND_PREFIX = "AWWARM1 "
WARM_COMMAND_MAX_BYTES = 65536
_WARM_LIGHT_COMMANDS = ("--frequency-analysis", "--encode-png")
_WARM_FULL_COMMANDS = _WARM_LIGHT_COMMANDS + ("--spectro-preview", "--spectro-preview-average")


def _split_windows_command_line(text: str) -> list:
    """Split a Windows command-line string with the CommandLineToArgvW / MSVC CRT
    rules (2n backslashes + quote -> n backslashes and a quote delimiter;
    2n+1 -> n backslashes and a literal quote; a doubled quote inside quotes is a
    literal quote), i.e. exactly how a cold launch of AW.exe would see its argv."""
    args = []
    cur = []
    in_quotes = False
    has_arg = False
    i = 0
    n = len(text)
    while i < n:
        ch = text[i]
        if ch == "\\":
            j = i
            while j < n and text[j] == "\\":
                j += 1
            run = j - i
            if j < n and text[j] == '"':
                cur.append("\\" * (run // 2))
                if run % 2:
                    cur.append('"')
                    i = j + 1
                else:
                    i = j
            else:
                cur.append("\\" * run)
                i = j
            has_arg = True
        elif ch == '"':
            if in_quotes and i + 1 < n and text[i + 1] == '"':
                cur.append('"')
                i += 2
            else:
                in_quotes = not in_quotes
                i += 1
            has_arg = True
        elif ch in " \t" and not in_quotes:
            if has_arg:
                args.append("".join(cur))
                cur = []
                has_arg = False
            i += 1
        else:
            cur.append(ch)
            has_arg = True
            i += 1
    if has_arg:
        args.append("".join(cur))
    return args


def _warm_read_command_line():
    """Read the first stdin line byte by byte straight from fd 0, so nothing after
    it is consumed (the preview control reader and --encode-png read the rest).
    Returns None on EOF before a complete line."""
    buf = bytearray()
    while True:
        b = os.read(0, 1)
        if not b:
            return None
        if b == b"\n":
            return bytes(buf).decode("utf-8", errors="replace").rstrip("\r")
        buf.extend(b)
        if len(buf) > WARM_COMMAND_MAX_BYTES:
            raise ValueError("warm command line is too long")


def _warm_prime(light: bool) -> None:
    """Idle-time preparation: import what the first request would otherwise import
    lazily. (Drawing a throw-away figure here was measured and gave nothing: the
    first request cost the same with and without it, so it is not done.)"""
    try:
        from PIL import Image  # noqa: F401  (used by encode_png_bytes)
    except Exception:
        pass
    try:
        np.fft.rfft(np.zeros((1024, 2), dtype=np.float32), axis=0)
    except Exception:
        pass


def run_warm_worker(light: bool) -> int:
    """Wait for one AWWARM1 command, then run that mode exactly as a cold launch."""
    parked_stderr = None
    try:
        try:
            parked_stderr = os.dup(2)
            null_fd = os.open(os.devnull, os.O_WRONLY)
            os.dup2(null_fd, 2)
            os.close(null_fd)
        except OSError:
            parked_stderr = None
        try:
            _warm_prime(light)
            # The preamble is a byte-level handshake. Windows stdout is text-mode
            # by default; switch fd 1 to binary so its LF is not expanded to CRLF.
            if os.name == "nt":
                import msvcrt
                msvcrt.setmode(1, os.O_BINARY)
            # The pool must not lease this process until imports and priming are done.
            os.write(1, b"AWWARMREADY1\n")
            line = _warm_read_command_line()
        finally:
            if parked_stderr is not None:
                try:
                    os.dup2(parked_stderr, 2)
                    os.close(parked_stderr)
                except OSError:
                    pass
                parked_stderr = None
        if line is None:
            return 0                                   # launcher closed the pipe: idle expiry / exit
        if not line.startswith(WARM_COMMAND_PREFIX):
            raise ValueError("unrecognised warm command")
        argv = _split_windows_command_line(line[len(WARM_COMMAND_PREFIX):])
        if not argv:
            raise ValueError("empty warm command")
        mode, rest = argv[0], argv[1:]
        allowed = _WARM_LIGHT_COMMANDS if light else _WARM_FULL_COMMANDS
        if mode not in allowed:
            raise ValueError("warm worker (%s) cannot run %s" % ("light" if light else "full", mode))
        sys.argv = [sys.argv[0], mode] + rest          # code that inspects argv sees a cold launch
        if mode == "--frequency-analysis":
            return run_frequency_analysis(rest)
        if mode == "--encode-png":
            return run_encode_png(rest)
        if mode == "--spectro-preview":
            return run_spectro_preview(rest, reduction="max")
        return run_spectro_preview(rest, reduction="mean")
    except Exception as exc:
        try:
            print("warm worker failed: %s" % exc, file=sys.stderr, flush=True)
        except Exception:
            pass
        return 2


# ------------------------------------------------------------------
# PNG spectrogram export
# ------------------------------------------------------------------

def export_sc_spectrogram(
    src: Path,
    out_png: Path,
    *,
    db_floor: float = CLIP_DB_MIN,
    on_progress=None,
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
            pass

    gate_token = None
    tmp_png = None
    t_begin = time.monotonic()
    try:
        out_png.parent.mkdir(parents=True, exist_ok=True)

        audio_info = _probe_audio_info(src)
        sr = audio_info.sample_rate
        total_frames = audio_info.total_frames
        n_fft = FFT_N
        hop = HOP

        # Sample rate is known now (cheap probe above): wait here until
        # enough CPU slots and RAM are free for a track of this weight.
        t_gate0 = time.monotonic()
        gate_token = _SPECTRO_GATE.acquire(sr)
        t_gate = time.monotonic() - t_gate0
        t_stream0 = time.monotonic()

        total_columns = (total_frames - n_fft) // hop + 1

        # Shared canvas geometry for PNG and the standalone live preview.
        # FigureCanvasAgg is used directly: pyplot's global figure registry is
        # not thread-safe when several PNG exports run concurrently.
        fig, canvas, ax, cax, visual_columns = _create_spectrogram_canvas()
        accumulator = SpectrogramAccumulator(
            total_columns=total_columns,
            visual_columns=visual_columns,
            db_floor=db_floor,
        )

        chunk_size = _spectro_chunk_samples(sr)
        for y_chunk in _ffmpeg_stream_mono_f32(src, sr, chunk_size):
            columns_processed = accumulator.feed(y_chunk)

            # Live progress: decode+STFT is the long part, so it maps to 0..98%.
            if total_columns > 0:
                _report(min(98, int(columns_processed * 98 / total_columns)))

        accumulator.finish()
        t_stream = time.monotonic() - t_stream0
        _report(99)
        S_db = accumulator.snapshot_db()
        t_render0 = time.monotonic()

        img, cbar = _configure_spectrogram_plot(
            fig, canvas, ax, cax, src, audio_info, S_db, db_floor
        )
        with warnings.catch_warnings():
            warnings.simplefilter("ignore")
            # Write to a sibling and rename so a killed run or full disk can't leave a truncated PNG.
            # A failed export leaves any PNG from an earlier run untouched; the track is still reported as failed.
            tmp_png = out_png.with_name(out_png.name + ".part")
            crop = _spectrogram_crop_bbox(fig, canvas, ax, cax, src)
            # Encode with the PNG encoder shared with the Real-Time window
            # (not Matplotlib's built-in PNG writer).
            rgba = _preview_raw_rgba(fig, crop, copy=False)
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
            pass
        # Touch only this thread's figure: plt.close("all") would close figures
        # other worker threads are still drawing into.
        try:
            if fig is not None:
                fig.clf()
        except Exception:
            pass
        return False
    finally:
        if gate_token is not None:
            _SPECTRO_GATE.release(gate_token)


# ------------------------------------------------------------------
# Folder name wrapping (shared by the TXT and HTML headers)
# ------------------------------------------------------------------

FOLDER_MAX_LINE = 80


def _split_folder_name_primary(folder_name: str):
    """Primary two-line split (spaces only). Returns [part1, part2] or None."""
    MAX_FOLDER_LINE = FOLDER_MAX_LINE
    MIN_SECOND_PART = 15
    MIN_AMPERSAND_FIRST_PART = 35
    MIN_DASH_FIRST_PART = 20
    AMPERSAND_BONUS = 12
    COMMA_BONUS = 6
    SECOND_LINE_IMBALANCE_PENALTY = 8
    MAX_UNUSUAL_UNICODE_RATIO = 0.20

    unusual_unicode_count = sum(
        1
        for char in folder_name
        if not (
            char.isalnum()
            or char.isspace()
            or char in ".,&'’()-+_!?"
        )
    )

    unusual_unicode_ratio = (
        unusual_unicode_count / len(folder_name)
        if folder_name
        else 0
    )

    if not (
        len(folder_name) > MAX_FOLDER_LINE
        and unusual_unicode_ratio <= MAX_UNUSUAL_UNICODE_RATIO
    ):
        return None

    candidates = []

    for split_pos, char in enumerate(folder_name):
        if char != " ":
            continue

        part1 = folder_name[:split_pos].rstrip()
        part2 = folder_name[split_pos + 1:].lstrip()

        if not part1 or not part2:
            continue

        if len(part1) > MAX_FOLDER_LINE or len(part2) > MAX_FOLDER_LINE:
            continue

        if len(part2) < MIN_SECOND_PART:
            continue

        ends_with_dash = part1.endswith("-")
        if ends_with_dash and len(part1) < MIN_DASH_FIRST_PART:
            continue

        starts_with_amp = part2.startswith("&")
        if starts_with_amp and len(part1) < MIN_AMPERSAND_FIRST_PART:
            continue

        score = abs(len(part1) - len(part2))

        if len(part2) > len(part1):
            score += SECOND_LINE_IMBALANCE_PENALTY

        if starts_with_amp:
            score -= AMPERSAND_BONUS

        if part1.endswith(","):
            score -= COMMA_BONUS

        candidates.append((score, split_pos, part1, part2))

    if not candidates:
        return None
    _, _, part1, part2 = min(candidates)
    return [part1, part2]


# Extra break points used only when the primary split found nothing: a space (dropped at the
# break) or the position right after one of these characters (the character stays on line 1).
_FOLDER_SOFT_BREAK_AFTER = "_,)]"
_FOLDER_HYPHEN_BREAK_AFTER = "-"


def _folder_break_points(text: str, allow_hyphen: bool):
    """Yield (cut, resume): text[:cut] ends line 1, text[resume:] starts line 2."""
    after = _FOLDER_SOFT_BREAK_AFTER + (_FOLDER_HYPHEN_BREAK_AFTER if allow_hyphen else "")
    for i, ch in enumerate(text):
        if ch == " ":
            yield i, i + 1
        elif ch in after and i + 1 < len(text) and text[i + 1] != " ":
            yield i + 1, i + 1


def _split_folder_name_extended(folder_name: str):
    """Fallback two-line split with more break points and no unusual-symbol limit."""
    MIN_PART_WIDTH = 8
    for allow_hyphen in (False, True):
        candidates = []
        for cut, resume in _folder_break_points(folder_name, allow_hyphen):
            part1 = folder_name[:cut].rstrip()
            part2 = folder_name[resume:].lstrip()
            if not part1 or not part2:
                continue
            w1, w2 = visible_width(part1), visible_width(part2)
            if w1 > FOLDER_MAX_LINE or w2 > FOLDER_MAX_LINE:
                continue
            if w1 < MIN_PART_WIDTH or w2 < MIN_PART_WIDTH:
                continue
            score = abs(w1 - w2)
            if w2 > w1:
                score += 8
            if part1.endswith(","):
                score -= 6
            # Avoid breaking inside an open bracket group such as "[FLAC 24bit | 96kHz]".
            if sum(part1.count(c) for c in "[({") > sum(part1.count(c) for c in "])}"):
                score += 30
            candidates.append((score, cut, part1, part2))
        if candidates:
            _, _, part1, part2 = min(candidates)
            return [part1, part2]
    return None


def _wrap_folder_name_by_width(text: str, width: int = FOLDER_MAX_LINE):
    """Last resort: any number of lines, each at most `width` display columns.

    Breaks at a space or after _ , ) ] - when one lies in the second half of the line;
    otherwise cuts at a character boundary (never between a base character and its combining
    marks). Nothing is dropped except the space at a break."""
    lines = []
    rest = text.strip()
    while rest and visible_width(rest) > width:
        used = 0
        cut = 0
        for k, ch in enumerate(rest):
            cw = visible_width(ch)
            if used + cw > width:
                break
            used += cw
            cut = k + 1
        if cut <= 0:
            cut = 1
        while cut < len(rest) and unicodedata.combining(rest[cut]):
            cut += 1
        best = None
        for k in range(cut + 1):
            if k >= len(rest):
                break
            ch = rest[k]
            if ch == " " and k > 0:
                best = (k, k + 1)
            elif ch in "_,)]-" and k + 1 <= cut and k + 1 < len(rest) and rest[k + 1] != " ":
                best = (k + 1, k + 1)
        if best is not None and best[0] >= cut // 2:
            line_end, resume = best
        else:
            line_end, resume = cut, cut
        line = rest[:line_end].rstrip()
        if not line:
            line, resume = rest[:cut], cut
        lines.append(line)
        rest = rest[resume:].lstrip()
    if rest:
        lines.append(rest)
    return lines


_FOLDER_DASH_TOKENS = ("-", "\u2013", "\u2014")


def _keep_dash_at_line_end_once(lines):
    """A standalone dash ("Artist - Album") never starts a continuation line: it stays at the end
    of the previous line, so the break falls after the dash, whichever level found it.
    If the dash does not fit there, it goes down together with the last word of the previous line."""
    out = list(lines)
    for i in range(1, len(out)):
        for dash in _FOLDER_DASH_TOKENS:
            if not (out[i].startswith(dash + " ") and len(out[i]) > len(dash) + 1):
                continue
            rest = out[i][len(dash) + 1:].lstrip()
            if not rest:
                break
            moved_prev = out[i - 1] + " " + dash
            if visible_width(moved_prev) <= FOLDER_MAX_LINE:
                out[i - 1], out[i] = moved_prev, rest
            elif " " in out[i - 1].strip():
                head, _, word = out[i - 1].rstrip().rpartition(" ")
                pulled = word + " " + out[i]
                if head.strip() and visible_width(pulled) <= FOLDER_MAX_LINE:
                    out[i - 1], out[i] = head.rstrip(), pulled
            break
    return out


def _keep_dash_at_line_end(lines):
    # Repeated so that several dash tokens in a row ("A - - B") all end up on the upper line.
    current = list(lines)
    for _ in range(4):
        updated = _keep_dash_at_line_end_once(current)
        if updated == current:
            break
        current = updated
    return current


def split_folder_name(folder_name: str):
    """Display lines for the Folder field of the log header (TXT and HTML share the result).

    1. a space-only two-line split;
    2. a two-line split with extra break points (_ , ) ] and, last, -);
    3. width-based wrapping into as many lines as needed.
    Afterwards a standalone dash is moved from the start of a line to the end of the previous one.
    A name that fits FOLDER_MAX_LINE both in characters and in display columns stays on one line."""
    if len(folder_name) <= FOLDER_MAX_LINE and visible_width(folder_name) <= FOLDER_MAX_LINE:
        return [folder_name]
    lines = (
        _split_folder_name_primary(folder_name)
        or _split_folder_name_extended(folder_name)
        or _wrap_folder_name_by_width(folder_name)
        or [folder_name]
    )
    return _keep_dash_at_line_end(lines)


# ------------------------------------------------------------------
# Report writer (HTML / TXT)
# ------------------------------------------------------------------

def write_final_log(
    folder: Path,
    results: list,
    album_name: str,
    spectro_dir: Path,
    new_spectrograms_count: int = 0,
    conversion_str: str = DEFAULT_CONVERSION_STR,
    files: list | None = None,
):
    # --no-files: skip the whole report (including its heavy format probing).
    # --spectro-only: spectrograms are the only output, there is no report.
    if CFG.no_files_mode or CFG.spectro_only_mode:
        return

    aucdtect_only = bool(CFG.aucdtect_only_mode)

    # The report header has no Mode field. Mode is documented in ANALYZER for
    # auCDtect-only runs, or inside Spectrograms when all tracks get PNG exports.
    spectro_all = bool(CFG.spectrogram_for_all) and not aucdtect_only

    WRAPPER_TITLE = "Aucdtect Wrapper 0.7.5 (CD-Quality Verifier)"
    SEP_LONG = "————————————————————————————————————————————————————————————————————————"
    SEP_SHORT = "——————————————————————————"
    FIELD_LABEL_WIDTH = 17
    # What the per-track kbps figure means (file size / duration, so tags and cover art count).
    BITRATE_NOTE = "file size / duration (incl. tags and cover art)"

    now = datetime.datetime.now(datetime.timezone.utc).astimezone()
    tz_offset = now.strftime('%z')
    tz_str = f"UTC{tz_offset[:3]}:{tz_offset[3:]}"
    if _system_uses_12h_clock():
        hour12 = now.hour % 12 or 12
        meridiem = "AM" if now.hour < 12 else "PM"
        time_str = f"{hour12:02d}:{now:%M:%S} {meridiem}"
    else:
        time_str = now.strftime("%H:%M:%S")
    timestamp = f"{_format_report_date(now)} {time_str} {tz_str}"

    aucdtect_version, aucdtect_banner = get_aucdtect_info()

    # ------------------------------------------------------------------
    # Source detection
    # ------------------------------------------------------------------
    types = {}
    for r in results:
        t = r.get("src", "FLAC")
        types[t] = types.get(t, 0) + 1
    src_list = " | ".join(sorted(types.keys())) if types else "n/a"

    detected = {}
    try:
        if files is not None:
            files_for_probe = list(files)
        else:
            files_for_probe = [
                p for p in sorted(folder.iterdir())
                if p.suffix.lower() in SUPPORTED_EXT and p.is_file()
            ]
        for p in files_for_probe:
            try:
                info = sf.info(str(p))
                fmt = info.format or p.suffix.lstrip(".").upper()
                subtype = getattr(info, "subtype", "") or ""
                sr = getattr(info, "samplerate", None)
                sr_s = f"{int(sr)} Hz" if sr else "unknown Hz"

                if fmt.upper() == "OGG" and subtype:
                    fmt = subtype.upper()
                elif fmt.upper() == "WAVEX":
                    # WAV with an extensible header (24-bit/multichannel): still a WAV file.
                    fmt = "WAV"
                elif fmt.upper() == "MP3":
                    # libsndfile reports every MPEG audio layer as "MP3" and keeps the layer in subtype.
                    fmt = {"MPEG_LAYER_I": "MP1", "MPEG_LAYER_II": "MP2"}.get(subtype.upper(), "MP3")

                if subtype.upper() == "FLOAT":
                    key = f"{fmt} 32-bit Float / {sr_s}"
                elif subtype.upper() == "DOUBLE":
                    key = f"{fmt} 64-bit Float / {sr_s}"
                elif subtype.upper() in ("PCM_U8", "PCM_S8"):
                    key = f"{fmt} 8-bit / {sr_s}"
                elif subtype.startswith("PCM_"):
                    bit = subtype.replace("PCM_", "")
                    key = f"{fmt} {bit}-bit / {sr_s}"
                else:
                    key = f"{fmt} / {sr_s}"
                detected[key] = detected.get(key, 0) + 1
            except Exception:
                probe = probe_audio_stream(p)
                if probe:
                    codec = probe.get("codec_name")
                    sr = probe.get("sample_rate")
                    sr_s = f"{int(sr)} Hz" if sr else "unknown Hz"
                    if sr and p.suffix.lower() in (".dsf", ".dff"):
                        # ffprobe gives the DSD bit rate / 8 (352800 for DSD64); show the real rate.
                        sr_s = f"{int(sr) * 8 / 1_000_000:g} MHz"
                    bit_depth = probe.get("bit_depth")
                    if bit_depth:
                        key = f"{codec} {bit_depth} / {sr_s}"
                    else:
                        key = f"{codec} / {sr_s}" if codec else p.suffix.lstrip(".").upper()
                else:
                    key = p.suffix.lstrip(".").upper()
                detected[key] = detected.get(key, 0) + 1
    except Exception as e:
        logger.debug("write_final_log: format detection scan failed: %s", e)

    if detected:
        total_detected = sum(detected.values()) or 1
        if len(detected) > 1:
            detailed_src_list = " | ".join(
                f"{key} ({detected[key] / total_detected * 100:.1f}%)"
                for key in sort_source_types(detected)
            )
        else:
            detailed_src_list = " | ".join(sort_source_types(detected))
    else:
        detailed_src_list = src_list

    # ------------------------------------------------------------------
    # Header
    # ------------------------------------------------------------------
    folder_name = folder.name
    folder_display = split_folder_name(folder_name)

    intro_lines = [
        WRAPPER_TITLE,
        SEP_LONG,
        f"— / {album_name}",
    ]

    FOLDER_PREFIX = f"{'Folder':<{FIELD_LABEL_WIDTH}}: "

    header_lines = list(intro_lines) + [
        "",
        f"{FOLDER_PREFIX}{folder_display[0]}",
    ]

    for folder_line in folder_display[1:]:
        header_lines.append(
            f"{' ' * len(FOLDER_PREFIX)}{folder_line}"
        )

    SOURCE_PREFIX = f"{'Source':<{FIELD_LABEL_WIDTH}}: "
    SOURCE_INDENT = " " * len(SOURCE_PREFIX)
    MAX_SOURCE_LINE_LEN = 110

    source_lines = wrap_delimited(
        detailed_src_list,
        delimiter=" | ",
        max_len=MAX_SOURCE_LINE_LEN
    )

    header_lines.append(f"{SOURCE_PREFIX}{source_lines[0]}")

    for line in source_lines[1:]:
        header_lines.append(f"{SOURCE_INDENT}{line}")

    header_lines.append(
        f"{'Generated':<{FIELD_LABEL_WIDTH}}: {timestamp}"
    )

    header_lines.append(
        f"{'Conversion':<{FIELD_LABEL_WIDTH}}: {conversion_str}"
    )
    header_lines.append(
        f"{'Bitrate':<{FIELD_LABEL_WIDTH}}: {BITRATE_NOTE}"
    )

    tracklist_header_lines = [
        "TRACK LIST",
        SEP_SHORT,
    ]

    header_lines.extend(
        [""] + tracklist_header_lines + [""]
    )

    # ------------------------------------------------------------------
    # Track list data
    # ------------------------------------------------------------------
    track_entries = []
    for r in results:
        idx = r.get("index", 0)
        title = unicodedata.normalize(
            "NFC",
            r.get("title_display", f"File {idx:02d}")
        )
        label = r.get("label", "UNKNOWN")
        raw_conf = r.get("confidence", 0.0)
        conf = int(round(raw_conf)) if raw_conf is not None else 0
        dur = r.get("duration", "00:00")
        kbps = int(r.get("kbps", 0) or 0)
        track_entries.append({
            "idx": idx,
            "title": title,
            "label": label,
            "conf": conf,
            "dur": dur,
            "kbps": kbps,
            "ok": bool(r.get("spectro_created", False)),
            "decode_warning": list(r.get("decode_warning") or []),
            "decode_info": str(r.get("decode_info") or ""),
            "notes": list(r.get("notes") or []),
        })

    max_title_len = 0
    max_dur_len = 0
    max_kbps_len = 1
    for e in track_entries:
        title_width = visible_width(e["title"])
        if title_width > max_title_len:
            max_title_len = title_width
        dur_width = visible_width(e["dur"])
        if dur_width > max_dur_len:
            max_dur_len = dur_width
        kbps_width = len(str(e["kbps"]))
        if kbps_width > max_kbps_len:
            max_kbps_len = kbps_width

    # Index width follows the largest file number (File 01 ... File 99, File 001 ... File 111),
    # so the title column stays aligned with more than 99 tracks. No minimum title width:
    # the dash follows the longest actual title.
    max_idx_width = max(2, max((len(str(int(e["idx"] or 0))) for e in track_entries), default=2))

    lines = []
    lines.extend(header_lines)

    def _has_rtl(s: str) -> bool:
        return any(
            unicodedata.bidirectional(ch) in ("R", "AL", "AN")
            for ch in s
        )

    for e in track_entries:
        idx = e["idx"]
        label = e["label"]
        conf = e["conf"]
        dur = e["dur"].rjust(max_dur_len)
        title_padded = pad_unicode(e["title"], max_title_len)
        if _has_rtl(e["title"]):
            # LRI/PDI isolate an RTL title from the ASCII result column.
            # Apply after padding so the padding spaces remain inside the isolate.
            title_padded = "\u2066" + title_padded + "\u2069"
        kbps_str = str(e["kbps"]).rjust(max_kbps_len)

        if label == "error":
            lines.append(f"File {idx:0{max_idx_width}d}. {title_padded} -     error [{dur}] {kbps_str} kbps")
        elif label == "UNKNOWN":
            lines.append(f"File {idx:0{max_idx_width}d}. {title_padded} -   {label} [{dur}] {kbps_str} kbps")
        else:
            lines.append(f"File {idx:0{max_idx_width}d}. {title_padded} - {conf:3d}% {label} [{dur}] {kbps_str} kbps")

        # Warning and information rows have distinct prefixes. The launcher validates their
        # type, visible text, and order against the HTML track table.
        for kind, message_text in _track_report_messages(e):
            lines.extend(_wrap_track_message(message_text, kind))

    lines.append("")

    # ------------------------------------------------------------------
    # Footer
    # ------------------------------------------------------------------
    cdda    = sum(1 for e in track_entries if e["label"] == "CDDA")
    mpeg    = sum(1 for e in track_entries if e["label"] == "MPEG")
    unknown = sum(1 for e in track_entries if e["label"] == "UNKNOWN")
    errors  = sum(1 for e in track_entries if e["label"] == "error")

    try:
        pcm_sr_values = []
        dsd_bit_rates = []
        _nyq_sources = list(files) if files is not None else sorted(folder.iterdir())

        def _fmt_frequency(hz: float) -> str:
            if hz >= 1_000_000:
                return f"{hz / 1_000_000:g} MHz"
            if hz >= 1000:
                return f"{hz / 1000:g} kHz"
            return f"{hz:g} Hz"

        for p in _nyq_sources:
            if p.suffix.lower() not in SUPPORTED_EXT or not p.is_file():
                continue

            is_dsd = p.suffix.lower() in (".dsf", ".dff")
            sample_rate = None

            try:
                if is_dsd:
                    # libsndfile can't open DSD
                    probe = probe_audio_stream(p)
                    sample_rate = probe.get("sample_rate") if probe else None
                else:
                    try:
                        info = sf.info(str(p))
                        if info.samplerate:
                            sample_rate = int(info.samplerate)
                    except Exception as e:
                        logger.debug(
                            "Nyquist scan: soundfile could not read %s; trying ffprobe: %s",
                            p, e,
                        )

                    if not sample_rate:
                        probe = probe_audio_stream(p)
                        sample_rate = probe.get("sample_rate") if probe else None

                if not sample_rate:
                    logger.debug("Nyquist scan: could not read sample rate for %s", p)
                    continue

                sample_rate = int(sample_rate)
                if is_dsd:
                    # ffprobe gives bytes/s; DSD64: 352800 * 8 = 2.8224 MHz
                    dsd_bit_rates.append(sample_rate * 8)
                else:
                    pcm_sr_values.append(sample_rate)
            except Exception as e:
                logger.debug("Nyquist scan: could not read sample rate for %s: %s", p, e)

        nyq_label = "Nyquist"
        nyq_parts = []

        if pcm_sr_values:
            min_pcm_nyq = min(pcm_sr_values) / 2.0
            max_pcm_nyq = max(pcm_sr_values) / 2.0
            src_word = "source" if len(pcm_sr_values) == 1 else "sources"
            if min_pcm_nyq == max_pcm_nyq:
                if dsd_bit_rates:
                    pcm_part = f"{_fmt_frequency(max_pcm_nyq)} (PCM; from {src_word})"
                else:
                    pcm_part = f"{_fmt_frequency(max_pcm_nyq)} (from {src_word})"
            else:
                pcm_range = f"{_fmt_frequency(min_pcm_nyq)} – {_fmt_frequency(max_pcm_nyq)}"
                if dsd_bit_rates:
                    pcm_part = f"{pcm_range} (PCM Nyquist range)"
                else:
                    nyq_label = "Nyquist range"
                    pcm_part = f"{pcm_range} (from sources)"
            nyq_parts.append(pcm_part)

        if dsd_bit_rates:
            # Nyquist of the 1-bit stream, not a usable audio bandwidth
            min_dsd_rate = min(dsd_bit_rates)
            max_dsd_rate = max(dsd_bit_rates)
            if min_dsd_rate == max_dsd_rate:
                dsd_part = (
                    f"{_fmt_frequency(max_dsd_rate / 2.0)} "
                    f"(DSD bitstream Nyquist; bit rate {_fmt_frequency(max_dsd_rate)})"
                )
            else:
                dsd_part = (
                    f"{_fmt_frequency(min_dsd_rate / 2.0)} – {_fmt_frequency(max_dsd_rate / 2.0)} "
                    f"(DSD bitstream Nyquist range; bit-rate range "
                    f"{_fmt_frequency(min_dsd_rate)} – {_fmt_frequency(max_dsd_rate)})"
                )
            nyq_parts.append(dsd_part)

        if nyq_parts:
            nyq_line = f"    • {nyq_label}: " + " | ".join(nyq_parts)
        else:
            nyq_line = "    • Nyquist: unknown (no readable sources)"

    except Exception as e:
        logger.debug("Nyquist source scan failed: %s", e)
        nyq_line = "    • Nyquist: unknown (source scan failed)"

    num_spec = int(new_spectrograms_count)

    if num_spec == 0:
        spectro_line = "    • Exported: None (no suspect results)"
    else:
        file_word = "file" if num_spec == 1 else "files"
        spectro_line = f"    • Exported: {num_spec} PNG {file_word} to ./{SUSPECT_DIR_NAME}"

    track_summary_lines = [
        "TRACK SUMMARY",
        SEP_SHORT,
        "",
        f"     CDDA        : {cdda}",
        f"     MPEG        : {mpeg}",
        f"     UNKNOWN     : {unknown}",
    ]
    # ERROR line only when there actually were errors.
    if errors > 0:
        track_summary_lines.append(f"     ERROR       : {errors}")

    analyzer_lines = [
        "ANALYZER",
        SEP_SHORT,
        "",
    ]

    analyzer_lines.extend([
        f"  auCDtect {aucdtect_version}",
        "    • Authors: O. Berngardt, A. Djourik",
        "    • Accuracy: Precision (-m0)",
    ])
    if aucdtect_only:
        analyzer_lines.append("    • Mode: auCDtect only, no spectrograms")

    # --aucdtect-only: no spectrograms exist in this mode, so the whole
    # Spectrograms block (aggregation, Nyquist, export count) is left out.
    if not aucdtect_only:
        analyzer_lines.append("")
        analyzer_lines.extend([
            "  Spectrograms",
            "    • Aggregation: Peak Hold",
            nyq_line,
        ])
        # Normal mode has no extra Mode line; this one identifies the all-tracks export.
        if spectro_all:
            analyzer_lines.append("    • Mode: All tracks")

        analyzer_lines.append(spectro_line)

    footer_lines = track_summary_lines + [""] + analyzer_lines + [""]

    lines.extend(footer_lines)

    pre_track_summary_header = "\n".join(track_summary_lines[:2])
    pre_analyzer_footer = "\n".join(analyzer_lines)

    log_body = "\n".join(lines) + "\n"
    final_hash = sha256_text(log_body)

    canonical_b64 = base64.b64encode(
        log_body.encode("utf-8")
    ).decode("ascii")

    # ------------------------------------------------------------------
    # HTML output
    # ------------------------------------------------------------------
    pre_intro_text = "\n".join(intro_lines)

    def meta_value_html(first_line, extra_lines):
        parts = [html.escape(first_line)]
        parts.extend(html.escape(x) for x in extra_lines)
        return "<br>".join(parts)

    folder_first = folder_display[0]
    folder_extra = folder_display[1:]

    source_first = source_lines[0]
    source_extra = source_lines[1:]

    meta_rows = [
        ("Folder", meta_value_html(folder_first, folder_extra)),
        ("Source", meta_value_html(source_first, source_extra)),
        ("Generated", html.escape(timestamp)),
    ]

    meta_rows.append(("Conversion", html.escape(conversion_str)))
    meta_rows.append(("Bitrate", html.escape(BITRATE_NOTE)))

    meta_rows_html = "\n".join(
        f"<tr><td class='meta-key'>{html.escape(k)}</td>"
        f"<td class='meta-colon'>:</td>"
        f"<td class='meta-value'>{v}</td></tr>"
        for k, v in meta_rows
    )

    track_summary_rows = [
        ("CDDA", str(cdda)),
        ("MPEG", str(mpeg)),
        ("UNKNOWN", str(unknown)),
    ]
    # ERROR row is shown in the HTML report only when there actually were errors.
    if errors > 0:
        track_summary_rows.append(("ERROR", str(errors)))

    track_summary_rows_html = "\n".join(
        f"<tr><td class='summary-key'>{html.escape(k)}</td>"
        f"<td class='summary-colon'>:</td>"
        f"<td class='summary-value'>{html.escape(v)}</td></tr>"
        for k, v in track_summary_rows
    )

    pre_tracklist_header = "\n".join(tracklist_header_lines)

    track_rows_html = []
    for e in track_entries:
        idx = e["idx"]
        title = e["title"]
        label = e["label"]
        conf = e["conf"]
        dur = e["dur"].rjust(max_dur_len)
        kbps_str = f"{str(e['kbps']).rjust(max_kbps_len)} kbps"

        left = f"File {idx:0{max_idx_width}d}. {title}"

        if label == "error":
            right = f"error [{dur}]"
        elif label == "UNKNOWN":
            right = f"{label} [{dur}]"
        else:
            right = f"{conf:3d}% {label} [{dur}]"

        track_rows_html.append((left, right, kbps_str, _track_report_messages(e)))

    rows_html = "\n".join(
        f"<tr>"
        f"<td class='track-left'>{html.escape(l)}</td>"
        f"<td class='track-dash'>-</td>"
        f"<td class='track-right'>{html.escape(r)}</td>"
        f"<td class='track-kbps'>{html.escape(k)}</td>"
        f"</tr>"
        + "".join(
            _render_track_message_html(kind, message_text)
            for kind, message_text in messages
        )
        for l, r, k, messages in track_rows_html
    )

    track_summary_block = (
        f'<pre class="log-section-header">{html.escape(pre_track_summary_header)}</pre>\n'
        f"\n"
        f'<table class="summary">\n'
        f"{track_summary_rows_html}\n"
        f"</table>\n"
        f"\n"
    )

    # Light: plain white page with near-black ink (like a printed log).
    if CFG.report_theme == "light":
        page_bg, page_fg = "#ffffff", "#1a1a1a"
        sel_bg, sel_fg = "#cfe0f5", "#1a1a1a"
        color_scheme = "light"
    else:
        page_bg, page_fg = "#111111", "#e7e7e7"
        sel_bg, sel_fg = "#33485a", "#ffffff"
        color_scheme = "dark"

    html_doc = f"""<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="color-scheme" content="{color_scheme}">
<title>{html.escape(album_name)}</title>
<style>
html {{
  color-scheme: {color_scheme};
}}
::selection {{
  background: {sel_bg};
  color: {sel_fg};
}}
body {{
  background: {page_bg};
  color: {page_fg};
  padding: 20px;
  font-family:
    "Noto Sans Mono",
    "Noto Sans Mono CJK JP",
    "Noto Sans CJK JP",
    monospace;
  font-size: 14px;
  line-height: 1.35;
}}
pre {{
  margin: 0;
  white-space: pre;
}}
pre.log-intro {{
  margin-bottom: 1.35em;
}}
pre.log-section-header {{
  margin-bottom: 1.35em;
}}
pre.log-footer {{
  margin-bottom: 1.35em;
}}
pre.log-hash {{
  margin: 0;
}}
.log-block {{
  max-width: 100%;
  overflow-x: auto;
}}
table.meta {{
  border-collapse: collapse;
  margin: 0 0 1.35em 0;
}}
table.meta td {{
  padding: 0;
  vertical-align: top;
}}
table.meta td.meta-key {{
  width: {FIELD_LABEL_WIDTH}ch;
  white-space: normal;
  overflow-wrap: break-word;
}}
table.meta td.meta-colon {{
  white-space: nowrap;
}}
table.meta td.meta-value {{
  padding-left: 1ch;
  white-space: normal;
  overflow-wrap: break-word;
}}
table.summary {{
  border-collapse: collapse;
  margin: 0 0 1.35em 0;
}}
table.summary td {{
  padding: 0;
  vertical-align: top;
}}
table.summary td.summary-key {{
  padding-left: 5ch;
  width: 12ch;
  white-space: nowrap;
}}
table.summary td.summary-colon {{
  white-space: nowrap;
}}
table.summary td.summary-value {{
  padding-left: 1ch;
  white-space: nowrap;
  font-variant-numeric: tabular-nums;
}}
.track-table {{
  border-collapse: collapse;
  margin: 0 0 1.35em 0;
}}
.track-left {{
  white-space: nowrap;
  padding-right: 0;
}}
.track-dash {{
  padding: 0 1ch;
  white-space: nowrap;
}}
.track-right {{
  text-align: right;
  white-space: nowrap;
  font-variant-numeric: tabular-nums;
}}
.track-kbps {{
  text-align: right;
  white-space: nowrap;
  padding-left: 1ch;
  font-variant-numeric: tabular-nums;
}}
.track-warning {{
  padding: 2px 0 6px 4ch;
  vertical-align: top;
  font-size: 0.92em;
}}
.track-warning-text {{
  width: 100ch;
  margin-right: -100ch;
  white-space: normal;
  overflow-wrap: anywhere;
}}
.track-info {{
  padding: 2px 0 6px 4ch;
  vertical-align: top;
  font-size: 0.92em;
}}
.track-info-text {{
  width: 100ch;
  margin-right: -100ch;
  white-space: normal;
  overflow-wrap: anywhere;
}}
@media print {{
  body {{
    background: #ffffff;
    color: #000000;
    padding: 0;
  }}
}}
</style>
</head>
<body>

<div class="log-block">

<pre class="log-intro">{html.escape(pre_intro_text)}</pre>

<table class="meta">
{meta_rows_html}
</table>

<pre class="log-section-header">{html.escape(pre_tracklist_header)}</pre>

<table class="track-table">
{rows_html}
</table>

{track_summary_block}<pre class="log-footer">{html.escape(pre_analyzer_footer)}</pre>

<pre class="log-hash">— / {final_hash}
{SEP_LONG}</pre>

</div>

<!--
# Canonical log is embedded below as Base64.
# SHA-256 is a checksum over this plain text, not the HTML page.

----- BEGIN CANONICAL LOG (BASE64) -----
{canonical_b64}
----- END CANONICAL LOG (BASE64) -----
-->

</body>
</html>
"""

    # --no-files: the report is simply never written.
    if CFG.no_files_mode:
        return

    safe_album = sanitize_filename(album_name)
    if CFG.log_format == "txt":
        # Plain-text canonical log. The hash line at the bottom is the same SHA-256 (over the
        # log body above it) that the HTML report prints.
        try:
            txt_doc = log_body + f"— / {final_hash}\n{SEP_LONG}\n"
            with open(folder / f"{safe_album}.txt", "w", encoding="utf-8", newline="\n") as fh:
                fh.write(txt_doc)
        except Exception as e:
            print(f"Failed to write text log: {e}", file=sys.stderr)
        return

    try:
        with open(folder / f"{safe_album}.html", "w", encoding="utf-8") as fh:
            fh.write(html_doc)
    except Exception as e:
        print(f"Failed to write HTML log: {e}", file=sys.stderr)


# ------------------------------------------------------------------
# Track title: filename prefix stripping
# ------------------------------------------------------------------
# Removes a leading track-numbering prefix from a filename stem to get the
# display title. Only the very beginning of the name is ever examined; digits
# inside the title are never touched. The file itself is never renamed.
#
# Recognised prefixes (case-insensitive where letters are involved):
#   plain number    01 - Song | 01. Song | 01) Song | 01_Song | 01-Song | 01 Song
#   bracketed       [01] Song | (01) Song | [01] - Song
#   disc + track    CD2-05 Track | CD 1-05 Song | cd1-05 Song | Disc 2 - 05. Song
#   vinyl           A1. Intro | B2 - Song  (side A-F; needs a punctuation separator)
#
# Ambiguity rules (a number can also be the first word of a real title):
#   * 4+ digit numbers are never a track number ("2001 A Space Odyssey").
#   * With punctuation after it, up to 3 digits are a track number ("100. Song").
#   * With only whitespace after it, 1-2 digits, or 3 digits with a leading zero
#     ("001 Song"), are a track number; "100 Days of Silence" is kept intact.
#   * A tight separator followed directly by a digit is not a prefix
#     ("3.14 Pi", "1-800 Song").
#   * Exactly one separator is removed, so "01--Song" -> "-Song" (the second
#     dash is assumed to belong to the title). "01-Song", "01 - Song" and
#     "01 -Song" all give "Song".
#   * If nothing would be left, the original name is returned.

_PREFIX_PUNCT_SEP = r"(?:\s*[-–—]\s*|\s*[.)]\s*|_+\s*)"
_PREFIX_ANY_SEP = r"(?:\s*[-–—]\s*|\s*[.)]\s*|_+\s*|\s+)"

_PREFIX_BRACKET_RE = re.compile(
    r"^\s*(?:\[\s*\d{1,3}\s*\]|\(\s*\d{1,3}\s*\))"
    r"\s*(?:[-–—._]\s*)?(?P<title>.*)$"
)
_PREFIX_DISC_RE = re.compile(
    r"^\s*(?:CD|Disc|Disk)\s*\d{1,2}\s*[-–—._]\s*\d{1,3}(?P<sep>" + _PREFIX_ANY_SEP + r")(?P<title>.*)$",
    re.IGNORECASE,
)
_PREFIX_VINYL_RE = re.compile(
    r"^\s*[A-Fa-f]\d{1,2}(?P<sep>" + _PREFIX_PUNCT_SEP + r")(?P<title>.*)$"
)
_PREFIX_NUMBER_RE = re.compile(
    r"^\s*(?P<num>\d+)(?P<sep>" + _PREFIX_ANY_SEP + r")(?P<title>.*)$"
)


def _prefix_title_if_valid(sep: str, title: str):
    """Common guard: nothing left, or a tight separator glued to a digit."""
    title = title.strip()
    if not title:
        return None
    if not sep[-1:].isspace() and title[:1].isdigit():
        return None
    return title


def _strip_track_prefix(raw_title: str):
    """Return the title without its numbering prefix, or None if there is none."""
    m = _PREFIX_BRACKET_RE.match(raw_title)
    if m:
        return m.group("title").strip() or None

    for pattern in (_PREFIX_DISC_RE, _PREFIX_VINYL_RE):
        m = pattern.match(raw_title)
        if m:
            return _prefix_title_if_valid(m.group("sep"), m.group("title"))

    m = _PREFIX_NUMBER_RE.match(raw_title)
    if m:
        num, sep = m.group("num"), m.group("sep")
        if sep.strip():                      # punctuation separator
            allowed = len(num) <= 3
        else:                                # whitespace only
            allowed = len(num) <= 2 or (len(num) == 3 and num.startswith("0"))
        if allowed:
            return _prefix_title_if_valid(sep, m.group("title"))
    return None


def derive_display_title(raw_title: str) -> str:
    """Display title for a filename stem, without a leading track number.

    Examples: "01 - Song" -> "Song", "[01] Song" -> "Song",
    "A1. Intro" -> "Intro", "CD2-05 Track" -> "Track",
    "100 Days of Silence" -> unchanged. Never returns an empty string for a
    non-empty input. Used for normal results and for error rows alike.
    """
    raw_title = raw_title or ""
    try:
        stripped = _strip_track_prefix(raw_title)
    except Exception as e:
        logger.debug("derive_display_title: failed for %r: %s", raw_title, e)
        stripped = None
    return stripped if stripped else raw_title


# ------------------------------------------------------------------
# Batch processing
# ------------------------------------------------------------------

def _check_required_tools() -> bool:
    missing = []
    for tool in (AUCDTECT_CMD, FFMPEG_CMD, FFPROBE_CMD):
        if not check_tool_available(tool):
            missing.append(str(tool))
    if missing:
        print(
            "Error: required tools missing or not found in PATH:",
            ", ".join(missing),
            file=sys.stderr
        )
        return False
    return True


def process_inputs(paths: list) -> int:
    """Analyze any mix of folders and individual audio files.

    - A folder is scanned non-recursively.
    - A file is analyzed on its own; unsupported extensions are skipped.
    - Everything that lives in the same folder forms one batch (one report,
      one review_spectrograms directory). Inputs from different folders are
      processed as consecutive batches, with track numbers continuing
      across batches so --protocol indices stay unique.
    """
    if CFG.no_files_mode and CFG.spectro_only_mode:
        print(
            "Error: --spectro-only and --no-files cannot be combined "
            "(spectrograms are the only output of that mode)",
            file=sys.stderr,
        )
        return 2

    if CFG.aucdtect_only_mode and CFG.spectro_only_mode:
        print(
            "Error: --aucdtect-only and --spectro-only cannot be combined "
            "(one skips spectrograms, the other skips auCDtect)",
            file=sys.stderr,
        )
        return 2

    if not _check_required_tools():
        return 2

    groups = {}   # root Path -> list[Path]   (insertion-ordered)
    seen = set()
    skipped = []

    for raw in paths:
        p = Path(raw)
        if p.is_dir():
            try:
                found = [
                    f for f in sorted(p.iterdir())
                    if f.suffix.lower() in SUPPORTED_EXT and f.is_file()
                ]
            except Exception as e:
                print(f"Error: cannot read folder {p}: {e}", file=sys.stderr)
                continue
            root = p
        elif p.is_file():
            if p.suffix.lower() not in SUPPORTED_EXT:
                skipped.append(p.name)
                continue
            found = [p]
            root = p.parent
        else:
            print(f"Error: path not found: {raw}", file=sys.stderr)
            continue

        bucket = groups.setdefault(root, [])
        for f in found:
            key = os.path.normcase(str(f.resolve()))
            if key in seen:
                continue
            seen.add(key)
            bucket.append(f)

    for name in skipped:
        print(f"Skipped (unsupported format): {name}", file=sys.stderr)

    # Individually dropped files arrive in whatever order the shell chose;
    # sort within each batch so numbering is stable and matches folder mode.
    for root in groups:
        groups[root].sort(key=lambda f: f.name.lower())

    groups = {r: fl for r, fl in groups.items() if fl}
    if not groups:
        print("No supported audio files found", file=sys.stderr)
        return 1

    exit_code = 0
    offset = 0
    for root, files in groups.items():
        rc = _process_group(root, files, offset)
        offset += len(files)
        exit_code = max(exit_code, rc)
    return exit_code


def process_folder(folder_path: str) -> int:
    """Backward-compatible single-folder entry point."""
    root = Path(folder_path)
    if not root.exists() or not root.is_dir():
        print(f"Error: folder not found: {folder_path}", file=sys.stderr)
        return 1
    return process_inputs([folder_path])


def _process_group(root: Path, files: list, index_offset: int = 0) -> int:
    # Every batch (folder) gets its own table header, not only the first one.
    global _TABLE_HEADER_PRINTED
    _TABLE_HEADER_PRINTED = False

    # Path fallbacks stay enabled: they only run after a failure.
    CFG.skip_path_fallbacks = False

    album = get_album_name_from_metadata(root, files)
    suspect_dir = root / SUSPECT_DIR_NAME
    spectro_names = build_spectrogram_names(files)

    def _safe_duration(p: Path) -> float:
        try:
            return get_audio_duration_seconds(p)
        except Exception:
            return 0.0

    durations_seconds = [_safe_duration(p) for p in files]
    use_hours = any(d >= 3600 for d in durations_seconds)
    duration_lookup = dict(zip(files, durations_seconds))

    results = []
    total_files = len(files)

    track_label = "track" if total_files == 1 else "tracks"
    print(f"\nProcessing folder: {root.name} ({total_files} {track_label})")
    print_waiting()

    # ------------------------------------------------------------------
    # Track processing
    # ------------------------------------------------------------------

    def prepare_track(idx: int, p: Path):
        """Slow, auCDtect-independent prep work for one track: the ffmpeg
        WAV conversion and the SHA-256 of the source. Returns (ok, sha)."""
        ok = True
        if CFG.spectro_only_mode:
            return ok, sha256_file(p, task_id=idx)

        # Hash the source while FFmpeg decodes it. Done one after the other,
        # a long lossless file (an hour-long APE, say) sat at 0% for the
        # decode time plus the hash time. The thread passes no task_id:
        # create_temp_wav() clears this task's warning flags when it starts,
        # so a failed hash is reported below, after the conversion.
        hash_box = {}
        # One high-water mark for every FFmpeg run of this track: create_temp_wav()
        # may start FFmpeg again (other channel layout, extended path) and each run
        # counts from 0%, which would move the bar backwards.
        decode_sent = [0]
        decode_share = decode_progress_share(duration_lookup.get(p, 0.0), p.suffix)

        def _decode_progress(fraction):
            # Rounded up once, from the exact fraction: the first positive
            # FFmpeg report already moves the bar to 1%, however long the track.
            share = min(decode_share,
                        max(1, math.ceil(fraction * decode_share)))
            if share > decode_sent[0]:
                decode_sent[0] = share
                emit_track_progress(idx, share)

        def _hash_worker():
            hash_box["sha"] = sha256_file(p)

        hash_thread = threading.Thread(
            target=_hash_worker, name=f"sha256-{idx}", daemon=True)
        hash_thread.start()
        try:
            track_tmp_wav = get_process_temp_wav_path(task_id=idx)
            try:
                if track_tmp_wav.exists():
                    track_tmp_wav.unlink()
            except Exception:
                pass
            try:
                ok = create_temp_wav(
                    p, track_tmp_wav, task_id=idx,
                    duration_s=duration_lookup.get(p, 0.0),
                    on_progress=_decode_progress)
            except Exception as e:
                logger.warning("prepare_track: conversion crashed for %s: %s", p, e)
                ok = False
        finally:
            hash_thread.join()

        file_sha = hash_box.get("sha") or "0" * 64
        if file_sha == "0" * 64:
            with _DECODE_WARNINGS_LOCK:
                _HASH_WARNINGS.add(idx)
            emit_track_warn(idx, "HASH")
        return ok, file_sha

    def process_single_track(idx: int, p: Path) -> dict:
        if CFG.protocol_enabled:
            time.sleep(TRACK_COOLDOWN_SECONDS)

        # --- Title handling ---
        raw_title = p.stem or ""
        display_title = derive_display_title(raw_title)

        # (emit_track_start for every track is sent up front, before the
        # worker pool starts - see below - so the whole list appears at once.)

        # --- WAV preparation ---
        # Not needed in spectro-only mode: spectrograms are read from the source file.
        track_tmp_wav = get_process_temp_wav_path(task_id=idx)
        ok, file_sha = prepare_track(idx, p)
        decode_share = decode_progress_share(duration_lookup.get(p, 0.0), p.suffix)

        # A decode warning is non-fatal: keep the converted WAV and let auCDtect run.
        # Spectrograms-only mode does not create a temporary WAV and is never checked here.
        if CFG.spectro_only_mode:
            _pop_decode_warning(idx)
            decode_warning = []
            decode_info = ""
        else:
            # Keep the stored copy until this track has fully completed so the exception
            # fallback can still attach the warning to its ERROR result if needed.
            decode_warning = _get_decode_warning(idx)
            decode_info = _get_decode_info(idx)
        if decode_warning:
            logger.warning("FLAC decode warning for %s: %s", p, "; ".join(decode_warning))
            emit_track_warn(idx, "DECODE")
        elif decode_info:
            # Information only: no @TRACK_WARN, the auCDtect result is not qualified.
            logger.info("FLAC info for %s: %s", p, decode_info)

        source_info_warning = _get_source_info_warning(idx)
        if source_info_warning:
            logger.warning("Could not read FLAC source metadata for %s", p)
            emit_track_warn(idx, "SOURCE_INFO")

        hash_warning = _get_hash_warning(idx)

        dur_s = duration_lookup.get(p, 0.0)
        try:
            duration_value = float(dur_s)
            duration_valid = math.isfinite(duration_value) and duration_value > 0.0
        except (TypeError, ValueError, OverflowError):
            duration_value = 0.0
            duration_valid = False

        notes = []
        if source_info_warning:
            notes.append(NOTE_SOURCE_INFO_FAILED)
        if hash_warning:
            notes.append(NOTE_HASH_FAILED)
        if not duration_valid:
            notes.append(NOTE_DURATION_UNKNOWN)
            logger.warning("Could not determine source duration for %s", p)
            emit_track_warn(idx, "DURATION")

        try:
            rounded = int(duration_value + 0.5) if duration_valid else 0
        except Exception:
            rounded = 0
        _dur_h, _dur_rem = divmod(rounded, 3600)
        _dur_m, _dur_s = divmod(_dur_rem, 60)
        if use_hours:
            dur = f"{_dur_h:02d}:{_dur_m:02d}:{_dur_s:02d}"
        else:
            dur = f"{_dur_m:02d}:{_dur_s:02d}"

        # Effective bitrate of the source file (size / duration), shown in the track list.
        try:
            file_size_bytes = p.stat().st_size
            kbps = int(round((file_size_bytes * 8) / duration_value / 1000)) if duration_valid else 0
        except Exception:
            kbps = 0

        spectro_created = False
        disk_full = False

        if CFG.spectro_only_mode:
            conf = 0.0

            # --no-files is rejected together with --spectro-only by
            # process_inputs(); keep this guard as a second line of defence.
            if not CFG.no_files_mode:
                try:
                    safe_mkdir(suspect_dir)
                except Exception as e:
                    logger.debug("Could not create spectrogram directory %s: %s", suspect_dir, e)

                out_png = suspect_dir / spectro_names[p]
                spectro_created = bool(export_sc_spectrogram(
                    p, out_png,
                    on_progress=lambda pct: emit_track_progress(idx, pct),
                ))
                if spectro_created:
                    emit_track_spectro(idx)
                else:
                    notes.append(NOTE_SPECTROGRAM_FAILED)
                    emit_track_warn(idx, "SPECTROGRAM")

            # In this mode creating the PNG is the entire job. Do not show
            # SPECTRUM as a success when the export failed or was skipped.
            final_label = "SPECTRUM" if spectro_created else "error"
        elif not ok:
            final_label = "error"
            conf = 0.0
            with _DISK_FULL_LOCK:
                disk_full = idx in _DISK_FULL_TASKS
                _DISK_FULL_TASKS.discard(idx)
                takc_missing = idx in _TAKC_MISSING_TASKS
                _TAKC_MISSING_TASKS.discard(idx)
            if disk_full:
                notes.append(NOTE_DISK_FULL)
                emit_track_warn(idx, "DISK_FULL")
            elif takc_missing:
                notes.append(NOTE_TAKC_REQUIRED)
                emit_track_warn(idx, "CONVERSION_FAILED")
            else:
                notes.append(NOTE_CONVERSION_FAILED)
                emit_track_warn(idx, "CONVERSION_FAILED")
        else:
            final_label, conf, stereo_fallback_used = run_aucdtect_on_wav(
                track_tmp_wav,
                on_progress=_forward_only(lambda pct: emit_track_progress(
                    idx, min(99, decode_share
                             + pct * (99 - decode_share) // 100))),
                source_path=p,
            )
            if stereo_fallback_used:
                notes.append(NOTE_ANALYSIS_STEREO_FALLBACK)
            if final_label == "error":
                notes.append(NOTE_ANALYSIS_FAILED)
                emit_track_warn(idx, "ANALYSIS_FAILED")

            # The WAV is no longer needed. Free it now: a worker that then
            # waits in the spectrogram gate must not sit on ~50 MB of temp disk.
            try:
                if track_tmp_wav.exists():
                    track_tmp_wav.unlink()
            except Exception:
                pass
            _TEMP_DISK_GATE.release(idx)

            # --no-files: neither "all tracks" nor the automatic suspect
            # (MPEG/UNKNOWN) spectrograms are rendered, and the
            # review_spectrograms folder is never created.
            # --aucdtect-only: no spectrogram of any kind.
            if not CFG.no_files_mode and not CFG.aucdtect_only_mode and (
                CFG.spectrogram_for_all or final_label in ("MPEG", "UNKNOWN")
            ):
                try:
                    safe_mkdir(suspect_dir)
                except Exception:
                    pass

                out_png = suspect_dir / spectro_names[p]
                spectro_created = bool(export_sc_spectrogram(p, out_png))
                if spectro_created:
                    emit_track_spectro(idx)
                else:
                    notes.append(NOTE_SPECTROGRAM_FAILED)
                    emit_track_warn(idx, "SPECTROGRAM")

        try:
            if track_tmp_wav.exists():
                track_tmp_wav.unlink()
        except Exception:
            pass

        emit_track_progress(idx, 100)
        emit_track_done(idx, final_label, conf)
        _pop_decode_warning(idx)
        _pop_hash_warning(idx)

        return {
            "index": idx,
            "title_raw": raw_title,
            "title_display": display_title,
            "label": final_label,
            "confidence": conf,
            "duration": dur,
            "kbps": kbps,
            "src": p.suffix.lstrip(".").upper(),
            "sha": file_sha,
            "spectro_created": spectro_created,
            "disk_full": disk_full,
            "decode_warning": decode_warning,
            "decode_info": decode_info,
            "notes": notes,
        }

    def _gated_track(idx: int, p: Path) -> dict:
        """Parallel path: reserve temp-disk space for the WAV before converting."""
        if not CFG.spectro_only_mode:
            _TEMP_DISK_GATE.acquire(
                idx, _estimate_temp_wav_bytes(p, duration_lookup.get(p, 0.0)))
        try:
            return process_single_track(idx, p)
        finally:
            _TEMP_DISK_GATE.release(idx)

    def _error_result(idx: int, p: Path, exc: BaseException) -> dict:
        """Result row for a track whose processing raised. The launcher is told
        too (DONE with "error"): without that it keeps showing "..." for it."""
        logger.warning("process_single_track failed for %s: %s", p, exc)
        logger.debug("process_single_track failure detail for %s", p, exc_info=True)
        _remove_track_temp_files(idx)
        decode_warning = _get_decode_warning(idx)
        source_info_warning = _get_source_info_warning(idx)
        if decode_warning:
            emit_track_warn(idx, "DECODE")
        if source_info_warning:
            emit_track_warn(idx, "SOURCE_INFO")
        try:
            emit_track_warn(idx, "PROCESSING_FAILED")
            emit_track_progress(idx, 100)
            emit_track_done(idx, "error", 0.0)
        except Exception:
            pass
        hash_warning = _get_hash_warning(idx)
        notes = [NOTE_PROCESSING_FAILED]
        if source_info_warning:
            notes.append(NOTE_SOURCE_INFO_FAILED)
        if hash_warning:
            notes.append(NOTE_HASH_FAILED)
        result = {
            "index": idx,
            "title_raw": p.stem,
            "title_display": derive_display_title(p.stem),
            "label": "error",
            "confidence": 0.0,
            "duration": "00:00",
            "kbps": 0,
            "src": p.suffix.lstrip(".").upper(),
            "sha": "",
            "spectro_created": False,
            "decode_warning": _pop_decode_warning(idx),
            "notes": notes,
        }
        _pop_hash_warning(idx)
        return result

    completed_count = 0
    print_lock = _CONSOLE_LOCK

    def report_result(r: dict):
        nonlocal completed_count
        with print_lock:
            completed_count += 1
            if completed_count == 1:
                print_table_header()
            percent = int((completed_count / total_files) * 100)
            print_table_row(
                # Console numbering is per folder; r["index"] stays global
                # (protocol / temp-file id) until the results are collected.
                r["index"] - index_offset,
                r["title_display"],
                r["duration"],
                r["label"],
                int(round(r["confidence"])),
                percent,
                note="disk full" if r.get("disk_full") else "",
            )

    # --jobs 0 = one worker per track (capped), so the whole folder is
    # processed at once; otherwise exactly the requested number.
    jobs_n = min(len(files), MAX_AUTO_JOBS) if CFG.jobs == 0 else CFG.jobs
    jobs_n = max(1, jobs_n)
    # Note: outside --spectro-only the worker count comes from --jobs alone;
    # --spectro-jobs only caps how many spectrograms may render at once.
    if CFG.spectro_only_mode:
        # In this mode a spectrogram *is* the job, so a single worker made
        # --spectro-jobs meaningless (the gate never saw more than one job).
        jobs_n = max(jobs_n, min(len(files), _SPECTRO_GATE.slots_total))

    # Announce all tracks immediately: a frontend (the launcher) can then show
    # the full list from the start, with queued tracks sitting at 0%.
    for _idx, _p in enumerate(files, start=1 + index_offset):
        emit_track_start(_idx, _p.name)

    if jobs_n <= 1:
        for idx, p in enumerate(files, start=1 + index_offset):
            try:
                r = process_single_track(idx, p)
            except Exception as exc:
                # One failing track becomes an "error" row instead of
                # aborting the batch.
                r = _error_result(idx, p, exc)
            results.append(r)
            report_result(r)
    else:
        with ThreadPoolExecutor(max_workers=jobs_n) as pool:
            futures = {
                pool.submit(_gated_track, idx, p): idx
                for idx, p in enumerate(files, start=1 + index_offset)
            }
            for fut in as_completed(futures):
                try:
                    r = fut.result()
                except Exception as exc:
                    idx = futures[fut]
                    r = _error_result(idx, files[idx - 1 - index_offset], exc)
                results.append(r)
                report_result(r)

        results.sort(key=lambda r: r["index"])

    # Reports number tracks from 1 within each folder. The global index was
    # only needed to keep protocol / temp-file ids unique across a batch.
    for r in results:
        r["index"] -= index_offset

    new_spectrograms_count = sum(1 for r in results if r.get("spectro_created"))

    # ------------------------------------------------------------------
    # Conversion summary for header
    # ------------------------------------------------------------------
    # total_files == len(results): one result per input file, even on error.
    resample_count = 0

    for r in results:
        try:
            _channels, sr, is_pcm16 = get_audio_format_for_resample_check(files[r["index"] - 1])
            # create_temp_wav() preserves the source channel count, so mono or
            # multichannel input does not by itself require a resample/channel conversion.
            if sr != TARGET_SR or not is_pcm16:
                resample_count += 1
        except Exception as e:
            logger.debug("process_folder: could not determine format for resample check: %s", e)
            resample_count += 1

    # conversion_str: "ffmpeg" (no file resampled), "ffmpeg / swr" (all files),
    # "ffmpeg / swr (N files)" (some files).
    if resample_count == 0:
        conversion_str = "ffmpeg, PCM S16LE 44.1 kHz, no resampling, no dither"
    elif resample_count == total_files:
        conversion_str = "ffmpeg / swr, PCM S16LE 44.1 kHz, no dither"
    else:
        nlabel = "file" if resample_count == 1 else "files"
        conversion_str = f"ffmpeg / swr ({resample_count} {nlabel}), PCM S16LE 44.1 kHz, no dither"

    if CFG.spectro_only_mode:
        # Count actual PNG exports, not merely rows whose label is not ERROR.
        # This also guards against any future path that leaves a non-error
        # classification behind after an unsuccessful export.
        ok_count = sum(1 for r in results if r.get("spectro_created"))
        err = total_files - ok_count

        print()
        print("---------------------------------------------------------------------------------")
        print(f" === [ SPECTROGRAMS: {ok_count:>3} ] === [ ERROR: {err:>3} ] ===")
        print("---------------------------------------------------------------------------------")
        print()
    else:
        cdda = sum(1 for r in results if r["label"] == "CDDA")
        mpeg = sum(1 for r in results if r["label"] == "MPEG")
        unknown = sum(1 for r in results if r["label"] == "UNKNOWN")
        err = sum(1 for r in results if r["label"] == "error")

        print()
        print("---------------------------------------------------------------------------------")
        print(f" === [ CDDA: {cdda:>3} ] === [ MPEG: {mpeg:>3} ] === [ UNKNOWN: {unknown:>3} ] === [ ERROR: {err:>3} ] ===")
        print("---------------------------------------------------------------------------------")
        print()
        if any(r.get("disk_full") for r in results):
            print(f"Not enough free space in the temp folder ({tempfile.gettempdir()}).")
            print("Free up space on that drive (or lower --jobs) and run these tracks again.")
            print()

    if not CFG.no_files_mode and suspect_dir and suspect_dir.exists():
        if new_spectrograms_count > 0:
            label = "file" if new_spectrograms_count == 1 else "files"
            print(f"Spectrograms: {new_spectrograms_count} {label} saved to ./{SUSPECT_DIR_NAME}")
            print()

    write_final_log(root, results, album, suspect_dir, new_spectrograms_count, conversion_str=conversion_str, files=files)
    # Never announce a report in --no-files mode: an HTML left over from an
    # earlier run would otherwise be reported as if it were just written.
    if not CFG.no_files_mode and not CFG.spectro_only_mode:
        log_path = root / f"{sanitize_filename(album)}.{'txt' if CFG.log_format == 'txt' else 'html'}"
        if log_path.exists():
            emit_track_report(log_path)
            print(f"Detailed report saved to: {log_path.name}")
            print()

    print("Analysis Complete!")
    print()

    return 0


def _read_paths_file(path: str) -> list:
    """One input path per line (UTF-8). The launcher uses this when a long list
    of folders would not fit on the command line."""
    out = []
    try:
        with open(path, "r", encoding="utf-8-sig") as fh:
            for line in fh:
                line = line.strip()
                if line:
                    out.append(line)
    except OSError as e:
        print(f"Error: cannot read paths file {path}: {e}", file=sys.stderr)
    return out


# ------------------------------------------------------------------
# Command-line entry point
# ------------------------------------------------------------------

if __name__ == "__main__":
    # Every non-flag argument is an input: a folder or an individual audio
    # file. Dropping several files on AW.exe makes Windows pass them all as
    # separate arguments, so this has to be a list, not "last one wins".
    input_args = []
    spectro_all = False
    spectro_only = False
    aucdtect_only = False
    no_files = False
    protocol_on = False
    jobs = 1
    spectro_jobs = 0
    verbose = False
    optimize_png = False
    report_theme = "dark"
    log_format = "html"

    raw_args = sys.argv[1:]

    # Standalone binary preview mode is dispatched before all normal CLI parsing.
    # It never enters process_inputs(), the @TRACK_* protocol, or _SPECTRO_GATE.
    if raw_args and raw_args[0] in ("--warm", "--warm-light"):
        sys.exit(run_warm_worker(raw_args[0] == "--warm-light"))
    if raw_args and raw_args[0] == "--frequency-analysis":
        sys.exit(run_frequency_analysis(raw_args[1:]))
    if raw_args and raw_args[0] == "--spectro-preview":
        sys.exit(run_spectro_preview(raw_args[1:], reduction="max"))
    if raw_args and raw_args[0] == "--spectro-preview-average":
        sys.exit(run_spectro_preview(raw_args[1:], reduction="mean"))
    if raw_args and raw_args[0] == "--png-encoder-info":
        sys.exit(run_png_encoder_info(raw_args[1:]))
    if raw_args and raw_args[0] == "--text-width-info":
        sys.exit(run_text_width_info(raw_args[1:]))
    if raw_args and raw_args[0] == "--encode-png":
        sys.exit(run_encode_png(raw_args[1:]))

    i = 0
    while i < len(raw_args):
        arg = raw_args[i]
        if arg == "--spectro-all" or arg == "-a":
            spectro_all = True
        elif arg == "--spectro-only" or arg == "-s":
            spectro_only = True
        elif arg == "--aucdtect-only" or arg == "-c":
            aucdtect_only = True
        elif arg == "--protocol" or arg == "-p":
            protocol_on = True
        elif arg == "--no-files" or arg == "-n":
            no_files = True
        elif arg in ("--verbose", "--debug", "-v"):
            verbose = True
        elif arg == "--optimize-png":
            optimize_png = True
        elif arg == "--log-format":
            if i + 1 < len(raw_args):
                log_format = "txt" if raw_args[i + 1].strip().lower() == "txt" else "html"
                i += 1
        elif arg.startswith("--log-format="):
            log_format = "txt" if arg.split("=", 1)[1].strip().lower() == "txt" else "html"
        elif arg == "--report-theme":
            if i + 1 < len(raw_args):
                report_theme = "light" if raw_args[i + 1].strip().lower() == "light" else "dark"
                i += 1
        elif arg.startswith("--report-theme="):
            report_theme = "light" if arg.split("=", 1)[1].strip().lower() == "light" else "dark"
        elif arg == "--paths-file":
            if i + 1 < len(raw_args):
                input_args.extend(_read_paths_file(raw_args[i + 1]))
                i += 1
        elif arg.startswith("--paths-file="):
            input_args.extend(_read_paths_file(arg.split("=", 1)[1]))
        elif arg in ("--jobs", "-j"):
            if i + 1 < len(raw_args):
                try:
                    jobs = max(0, int(raw_args[i + 1]))
                except ValueError:
                    jobs = 1
                i += 1
        elif arg == "--spectro-jobs":
            if i + 1 < len(raw_args):
                try:
                    spectro_jobs = max(0, int(raw_args[i + 1]))
                except ValueError:
                    spectro_jobs = 0
                i += 1
        elif arg.startswith("--spectro-jobs="):
            try:
                spectro_jobs = max(0, int(arg.split("=", 1)[1]))
            except ValueError:
                spectro_jobs = 0
        elif arg.startswith("--jobs="):
            try:
                jobs = max(0, int(arg.split("=", 1)[1]))
            except ValueError:
                jobs = 1
        elif not arg.startswith("-"):
            input_args.append(arg)
        i += 1

    if aucdtect_only and spectro_all:
        print("[warning] --aucdtect-only and --spectro-all are both set. "
              "--aucdtect-only takes priority (no spectrograms).")

    if spectro_only and spectro_all:
        print("[warning] --spectro-only and --spectro-all are both set. "
              "--spectro-only takes priority.")

    CFG.spectrogram_for_all = spectro_all
    CFG.spectro_only_mode = spectro_only
    CFG.aucdtect_only_mode = aucdtect_only
    CFG.protocol_enabled = protocol_on
    CFG.no_files_mode = no_files
    CFG.jobs = jobs
    _SPECTRO_GATE.configure(spectro_jobs)
    CFG.verbose = verbose
    CFG.optimize_png = optimize_png
    CFG.report_theme = report_theme
    CFG.log_format = log_format
    configure_logging(verbose=verbose)

    try:
        _stale = cleanup_stale_temp_wavs()
        cleanup_stale_preview_stores()
        cleanup_stale_mpl_dirs()
        if _stale:
            logger.debug("Removed %d stale temp WAV file(s) from earlier runs", _stale)
    except Exception:
        pass

    folder_arg = None
    if not input_args:
        try:
            import tkinter as tk
            from tkinter import filedialog
            root = tk.Tk()
            root.withdraw()
            sel = filedialog.askdirectory(title="Select folder with audio files")
            if sel:
                folder_arg = sel
        except Exception:
            try:
                prompt = input("Enter folder path (or press Enter to cancel): ").strip()
                if prompt:
                    folder_arg = prompt
            except Exception:
                folder_arg = None

    if folder_arg:
        input_args = [folder_arg]

    if not input_args:
        print("Usage: python AW.py <folder|file> [<folder|file> ...] [--spectro-preview <audio file>] [--spectro-all] [--spectro-only] [--aucdtect-only] [--no-files] [--jobs N (0 = all tracks at once)] [--spectro-jobs N] [--paths-file FILE] [--report-theme dark|light] [--log-format html|txt] [--protocol] [--optimize-png] [--verbose]")
        sys.exit(1)

    input_args = [os.path.expanduser(a) for a in input_args]
    folder_arg = "; ".join(input_args)   # used only in the crash log below

    try:
        sys.exit(process_inputs(input_args))
    except SystemExit:
        raise
    except Exception:
        import traceback
        crash_log = LOG_DIR / "AW_crash.log"
        logger.exception("Fatal error while processing folder: %s", folder_arg)
        try:
            with open(crash_log, "a", encoding="utf-8") as f:
                f.write(f"\n=== {datetime.datetime.now().isoformat()} ===\n")
                f.write(f"Folder: {folder_arg}\n")
                traceback.print_exc(file=f)
        except Exception:
            pass
        print(f"Fatal error. Details saved to: {crash_log}")
        sys.exit(1)
