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

import datetime
import subprocess
import sys
import tempfile
import threading
from pathlib import Path


# ------------------------------------------------------------------
# Matplotlib font cache and conditional import
# ------------------------------------------------------------------


# Sibling modules are found even when AW.py is loaded by file path.
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import aw_decode as _aw_decode
import aw_pcm as _aw_pcm
import aw_probe as _aw_probe
import aw_spectrum as _aw_spectrum
import aw_tools as _aw_tools
import aw_console as _aw_console
import aw_batch as _aw_batch
import aw_export as _aw_export
from aw_export import _SpectrogramGate
import aw_aucdtect as _aw_aucdtect
from aw_aucdtect import _forward_only
from aw_console import (
    _resolve_log_dir,
    emit_protocol,
    logger,
)
from aw_config import MSG_INFO, MSG_WARNING
from aw_frequency import (
    _frequency_length_tolerance,
    calculate_frequency_spectrum,
    run_frequency_analysis as _run_frequency_analysis,
)
from aw_messages import _track_report_messages
from aw_mplcache import _drop_matplotlib_hook_tmp_dir, _setup_matplotlib_config_dir
from aw_png import (
    run_encode_png,
    run_png_encoder_info,
    run_text_width_info,
    write_png_atomic,
)
from aw_report import (
    _render_track_message_html,
    _wrap_track_message,
    _wrap_track_warning,
    _write_report_atomic,
    write_final_log as _write_report,
)
from aw_config import (
    AUCDTECT_TIMEOUT_SECONDS,
    CFG,
    DECODE_PROGRESS_SHARE,
    DECODE_PROGRESS_SHARE_FAST,
    DECODE_PROGRESS_SHARE_FAST_MIN,
    DECODE_PROGRESS_SHARE_MIN,
    DECODE_SHARE_LONG_S,
    DECODE_SHARE_SHORT_S,
    PREVIEW_CHUNK_SAMPLES,
    PREVIEW_PROTOCOL_VERSION,
    RC_TIMEOUT,
    DEFAULT_CONVERSION_STR,
    WARM_COMMAND_MAX_BYTES,
    WARM_COMMAND_PREFIX,
    _FLAC_TRAILING_ID3V1_INFO,
    _LIGHT_MODES,
    _PATH_RETRY_MAX_SECONDS,
    _SF_UNKNOWN_FRAMES,
    _WARM_FULL_COMMANDS,
    _WARM_LIGHT_COMMANDS,
)
from aw_decode import (
    decode_progress_share,
)
from aw_decode_check import (
    _DECODE_WARNINGS,
    _DECODE_INFO,
    _SOURCE_INFO_WARNINGS,
    _DECODE_WARNINGS_LOCK,
    _expected_resampled_frames,
    _flac_decode_diagnosis,
    _flac_decode_warning_reasons,
)
from aw_media import (
    _SpectrogramAudioInfo,
)
from aw_process import (
    _run_ffmpeg_with_progress,
    run_cmd,
)
from aw_spectrum import (
    CLIP_DB_MIN,
    _preview_make_frame_pixels,
    FFT_N,
    HOP,
    SpectrogramAccumulator,
)
# Preserve these module-level aliases for callers importing AW.py in tests.
PREVIEW_LIVE_REFERENCE_FLOOR = _aw_spectrum.PREVIEW_LIVE_REFERENCE_FLOOR
PREVIEW_LIVE_REFERENCE_FLOOR_DB = _aw_spectrum.PREVIEW_LIVE_REFERENCE_FLOOR_DB
from aw_winargs import (
    _split_windows_command_line,
)
from aw_cleanup import (
    cleanup_stale_mpl_dirs,
    cleanup_stale_preview_stores,
    cleanup_stale_temp_wavs,
)
from aw_flac import (
    _has_flac_picture_without_mime,
    _id3v1_follows_last_flac_frame,
)
from aw_tools import (
    _get_short_path,
    check_tool_available,
    sanitize_filename,
)

# Names re-exported from the helper modules: tests and callers reach them through AW.
__all__ = [
    "MSG_INFO",
    "MSG_WARNING",
    "_track_report_messages",
    "_render_track_message_html",
    "_wrap_track_message",
    "_wrap_track_warning",
    "_write_report_atomic",
    "write_png_atomic",
    "_FLAC_TRAILING_ID3V1_INFO",
    "_SF_UNKNOWN_FRAMES",
    "_expected_resampled_frames",
    "_flac_decode_diagnosis",
    "_flac_decode_warning_reasons",
    "_has_flac_picture_without_mime",
    "_id3v1_follows_last_flac_frame",
    "_run_ffmpeg_with_progress",
    "_frequency_length_tolerance",
    "PREVIEW_CHUNK_SAMPLES",
    "PREVIEW_PROTOCOL_VERSION",
    "_preview_make_frame_pixels",
    "DECODE_PROGRESS_SHARE",
    "DECODE_PROGRESS_SHARE_FAST",
    "DECODE_PROGRESS_SHARE_FAST_MIN",
    "DECODE_PROGRESS_SHARE_MIN",
    "DECODE_SHARE_LONG_S",
    "DECODE_SHARE_SHORT_S",
    "RC_TIMEOUT",
    "FFT_N",
    "HOP",
    "SpectrogramAccumulator",
    "_forward_only",
    "decode_progress_share",
]

import numpy as np
import soundfile as sf

_NEEDS_MPL = not (len(sys.argv) > 1 and sys.argv[1] in _LIGHT_MODES)

if _NEEDS_MPL:
    _setup_matplotlib_config_dir()
    import matplotlib
    matplotlib.use("Agg")
    from aw_plot import (
        _configure_spectrogram_plot,
        _create_spectrogram_canvas,
        _preview_raw_rgba,
        _spectrogram_crop_bbox,
        register_unifont,
    )
    from aw_preview import (
        _PreviewPipeClosed,
        _preview_send_message,
        _run_spectro_preview as _run_preview_loop,
    )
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
# Decode diagnostics and track notes
# ------------------------------------------------------------------

_HASH_WARNINGS = set()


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


# ------------------------------------------------------------------
# Application base path
# ------------------------------------------------------------------

if getattr(sys, "frozen", False):
    BASE_PATH = Path(sys.executable).parent
else:
    BASE_PATH = Path(__file__).parent.resolve()


LOG_DIR = _resolve_log_dir(BASE_PATH)


# ------------------------------------------------------------------
# Runtime configuration
# ------------------------------------------------------------------
# All CLI-settable run options live on CFG. It is mutated, never rebound,
# so no function needs a `global` statement.


# ------------------------------------------------------------------
# Logging
# ------------------------------------------------------------------
# The logger and its handlers are set up in aw_console.


def configure_logging(verbose: bool, base_path: Path = LOG_DIR) -> None:
    """aw_console.configure_logging() with the log folder of this installation."""
    _aw_console.configure_logging(verbose, base_path)


configure_logging(verbose=False)


# ------------------------------------------------------------------
# Console table and launcher protocol
# ------------------------------------------------------------------


def emit_track_start(index: int, filename: str):
    _aw_console.emit_track_start(index, filename, emit_protocol)


def emit_track_progress(index: int, percent: int):
    _aw_console.emit_track_progress(index, percent, emit_protocol)


def emit_track_warn(index: int, code: str):
    """Emit a non-fatal track warning before its DONE event; older launchers ignore it."""
    _aw_console.emit_track_warn(index, code, emit_protocol)


def emit_track_done(index: int, label: str, confidence: float):
    _aw_console.emit_track_done(index, label, confidence, emit_protocol)


def emit_track_spectro(index: int):
    """A PNG for this track has just been written (sent before the track's DONE line)."""
    _aw_console.emit_track_spectro(index, emit_protocol)


def emit_track_report(path):
    """Full path of the HTML report just written for a folder (the launcher offers one per folder)."""
    _aw_console.emit_track_report(path, emit_protocol)


# ------------------------------------------------------------------
# External tools and global constants
# ------------------------------------------------------------------

# External helper executables live in the tools folder next to AW.exe. For backward
# compatibility each one is also accepted directly next to AW.exe (old layout).
TOOLS_PATH = BASE_PATH / "tools"


def _resolve_tool(file_name: str) -> Path:
    """aw_tools._resolve_tool() for the folders of this installation."""
    return _aw_tools._resolve_tool(file_name, TOOLS_PATH, BASE_PATH)


AUCDTECT_PATH = _resolve_tool("auCDtect.exe")
AUCDTECT_CMD  = str(AUCDTECT_PATH)

FFMPEG_CMD  = str(_resolve_tool("ffmpeg.exe"))
FFPROBE_CMD = str(_resolve_tool("ffprobe.exe"))
# Original Takc.exe is supplied as a separate third-party component in tools/.
# FFmpeg handles supported TAK streams first; Takc is used only when the bundled
# FFmpeg cannot decode a TAK variant. The adjacent-file fallback preserves older
# portable layouts, but there is no user-selectable decoder path.
TAKC_CMD = str(_resolve_tool("Takc.exe"))


_TAKC_REQUIRED_NOTICE_LOCK = threading.Lock()
_TAKC_REQUIRED_NOTICE_SENT = False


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
            logger.debug("Ignored error in _notify_takc_required", exc_info=True)
    logger.warning(
        "FFmpeg does not implement this TAK codec type and Takc.exe is missing: %s",
        src,
    )

if _NEEDS_MPL:
    register_unifont(BASE_PATH / "unifont.otf")


def get_aucdtect_info(default_version: str = "unknown") -> tuple:
    """(version, banner) read from the auCDtect binary of this installation."""
    return _aw_aucdtect.get_aucdtect_info(default_version, path=AUCDTECT_PATH)


# Shared by all worker threads; main() sets its slot budget from --spectro-jobs.
_SPECTRO_GATE = _SpectrogramGate()


# ------------------------------------------------------------------
# Text formatting utilities
# ------------------------------------------------------------------

# ------------------------------------------------------------------
# Subprocess helpers and Windows path fallbacks
# ------------------------------------------------------------------


def run_cmd_try_extended(cmd_list, timeout=300, progress=None):
    """aw_tools.run_cmd_try_extended() with the analyzer's own runner and short paths."""
    return _aw_tools.run_cmd_try_extended(
        cmd_list, timeout=timeout, progress=progress,
        run_cmd=run_cmd,
        get_short_path=_get_short_path,
        retry_max_seconds=_PATH_RETRY_MAX_SECONDS,
    )


def _probe_deps() -> _aw_probe.ProbeDeps:
    """What aw_probe needs from AW, read at call time so that replacements apply."""
    return _aw_probe.ProbeDeps(
        ffprobe_cmd=FFPROBE_CMD,
        soundfile=sf,
        run_cmd=run_cmd_try_extended,
        stream_mono=_ffmpeg_stream_mono_f32,
        probe_stream=probe_audio_stream,
        read_album_opus=read_album_from_opus,
        packet_stats=_probe_audio_packet_stats,
        measure_frames=_measure_decoded_audio_frames,
    )


def read_album_from_opus(path: Path) -> str | None:
    return _aw_probe.read_album_from_opus(path, deps=_probe_deps())


def probe_audio_stream(path: Path):
    """Probe the first audio stream. For DSD, sample_rate is the bit rate / 8."""
    return _aw_probe.probe_audio_stream(path, deps=_probe_deps())


# ------------------------------------------------------------------
# File hashing
# ------------------------------------------------------------------


def _note_hash_failure(task_id) -> None:
    with _DECODE_WARNINGS_LOCK:
        _HASH_WARNINGS.add(task_id)
    emit_track_warn(task_id, "HASH")


def sha256_file(path: Path, task_id=None) -> str:
    """aw_tools.sha256_file() that records a failure as the track's hash warning."""
    return _aw_tools.sha256_file(path, task_id=task_id, on_hash_failed=_note_hash_failure)


# ------------------------------------------------------------------
# Metadata and audio duration
# ------------------------------------------------------------------

def get_album_name_from_metadata(folder: Path, files: list | None = None) -> str:
    return _aw_probe.get_album_name_from_metadata(folder, files, deps=_probe_deps())


def _measure_decoded_audio_frames(path: Path, sample_rate: int) -> tuple[int, float]:
    return _aw_probe._measure_decoded_audio_frames(path, sample_rate, deps=_probe_deps())


def get_audio_duration_seconds(path: Path) -> float:
    """Return audio duration from metadata, packet timing, or decoded PCM for Shorten."""
    return _aw_probe.get_audio_duration_seconds(path, deps=_probe_deps())


def get_audio_format_for_resample_check(path: Path):
    """(channels, samplerate, is_pcm16) of the source file."""
    return _aw_probe.get_audio_format_for_resample_check(path, deps=_probe_deps())


# ------------------------------------------------------------------
# auCDtect runner and output parser
# ------------------------------------------------------------------


def _aucdtect_deps() -> _aw_aucdtect.AucdtectDeps:
    """What aw_aucdtect needs from AW, read at call time so that replacements apply."""
    return _aw_aucdtect.AucdtectDeps(
        aucdtect_cmd=AUCDTECT_CMD,
        ffmpeg_cmd=FFMPEG_CMD,
        subprocess=subprocess,
        run_cmd=run_cmd_try_extended,
        probe_stream=probe_audio_stream,
        get_short_path=_get_short_path,
        run_on_wav=run_aucdtect_on_wav,
        stereo_retry=_retry_aucdtect_with_stereo_downmix,
    )


def _retry_aucdtect_with_stereo_downmix(
    wav_path: Path,
    timeout: float,
    source_path: Path | None,
    on_progress=None,
):
    """Retry an auCDtect access violation on a temporary stereo downmix."""
    return _aw_aucdtect._retry_aucdtect_with_stereo_downmix(
        wav_path, timeout, source_path, on_progress, deps=_aucdtect_deps())


def run_aucdtect_on_wav(
    wav_path: Path,
    on_progress=None,
    timeout: float = AUCDTECT_TIMEOUT_SECONDS,
    source_path: Path | None = None,
    _allow_stereo_fallback: bool = True,
):
    """Run auCDtect on a prepared WAV; returns (label, confidence, fallback_attempted)."""
    return _aw_aucdtect.run_aucdtect_on_wav(
        wav_path, on_progress, timeout, source_path, _allow_stereo_fallback,
        deps=_aucdtect_deps())


# ------------------------------------------------------------------
# Optional TAK decoder (Takc.exe) pipeline
# ------------------------------------------------------------------

def _run_ffmpeg_with_takc_input(cmd, src: Path, timeout: int = 600,
                                duration_s: float = 0.0, on_progress=None):
    """aw_decode.run_ffmpeg_with_takc_input() with the bundled Takc.exe."""
    return _aw_decode.run_ffmpeg_with_takc_input(
        cmd, src, timeout=timeout, duration_s=duration_s, on_progress=on_progress,
        takc_cmd=TAKC_CMD,
    )


# ------------------------------------------------------------------
# Temporary WAV conversion (FFmpeg)
# ------------------------------------------------------------------


def create_temp_wav(src: Path, dst: Path, task_id=None, duration_s: float = 0.0, on_progress=None):
    """aw_decode.create_temp_wav() with the analyzer's own tools and probes."""
    return _aw_decode.create_temp_wav(
        src, dst, task_id=task_id, duration_s=duration_s, on_progress=on_progress,
        ffmpeg_cmd=FFMPEG_CMD,
        takc_cmd=TAKC_CMD,
        run_cmd=run_cmd_try_extended,
        probe_audio_stream=probe_audio_stream,
        run_takc=_run_ffmpeg_with_takc_input,
        notify_takc_required=_notify_takc_required,
        hash_warnings=_HASH_WARNINGS,
    )


# ------------------------------------------------------------------
# FFmpeg PCM streaming
# ------------------------------------------------------------------


def _ffmpeg_stream_mono_f32(src: Path, sr: int, chunk_frames: int, proc_sink=None):
    """aw_pcm.ffmpeg_stream_mono_f32() with the analyzer's own tools."""
    yield from _aw_pcm.ffmpeg_stream_mono_f32(
        src, sr, chunk_frames, proc_sink=proc_sink,
        ffmpeg_cmd=FFMPEG_CMD, takc_cmd=TAKC_CMD,
        notify_takc_required=_notify_takc_required,
    )


def _ffmpeg_stream_stereo_f32(src: Path, sr: int, chunk_frames: int):
    """aw_pcm.ffmpeg_stream_stereo_f32() with the analyzer's own tools."""
    yield from _aw_pcm.ffmpeg_stream_stereo_f32(
        src, sr, chunk_frames,
        ffmpeg_cmd=FFMPEG_CMD, takc_cmd=TAKC_CMD,
        notify_takc_required=_notify_takc_required,
    )


def _EarlyPcmStream(src: Path, sr: int, chunk_frames: int, depth: int = 8):
    """aw_pcm.EarlyPcmStream() reading through the analyzer's own mono decoder."""
    return _aw_pcm.EarlyPcmStream(
        src, sr, chunk_frames, depth=depth, stream_mono=_ffmpeg_stream_mono_f32)


# ------------------------------------------------------------------
# Audio stream probing
# ------------------------------------------------------------------

def _probe_audio_packet_stats(
    src: Path,
    fallback_duration_sec: float | None = None,
    *,
    timeout_sec: float = 180.0,
) -> tuple[float | None, float | None]:
    """(audio duration seconds, measured audio-packet bitrate in kbps)."""
    return _aw_probe._probe_audio_packet_stats(
        src, fallback_duration_sec, timeout_sec=timeout_sec, deps=_probe_deps())


def _probe_audio_info(src: Path, *, measure_packet_bitrate: bool = False) -> _SpectrogramAudioInfo:
    """Probe the source using the same libsndfile/ffprobe paths as PNG export."""
    return _aw_probe._probe_audio_info(
        src, measure_packet_bitrate=measure_packet_bitrate, deps=_probe_deps())


# ------------------------------------------------------------------
# Spectrogram accumulation and zoom cache
# ------------------------------------------------------------------


# ------------------------------------------------------------------
# Spectrogram plot layout
# ------------------------------------------------------------------

# ------------------------------------------------------------------
# Real-Time preview (protocol and main loop live in aw_preview.py)
# ------------------------------------------------------------------


def _run_spectro_preview(audio_path: Path, stream, reduction: str = "max") -> int:
    """aw_preview._run_spectro_preview() with the analyzer's own decoder and probes."""
    return _run_preview_loop(
        audio_path, stream, reduction,
        probe_audio_info=_probe_audio_info,
        probe_packet_stats=_probe_audio_packet_stats,
        open_pcm_stream=_EarlyPcmStream,
    )


def _calculate_frequency_spectrum(src: Path, fft_size: int):
    """aw_frequency.calculate_frequency_spectrum() with the analyzer's own decoders."""
    return calculate_frequency_spectrum(
        src, fft_size,
        probe_audio_info=_probe_audio_info,
        stream_mono=_ffmpeg_stream_mono_f32,
        stream_stereo=_ffmpeg_stream_stereo_f32,
    )


def run_frequency_analysis(args) -> int:
    return _run_frequency_analysis(args, calculate=_calculate_frequency_spectrum)


def run_spectro_preview(args, reduction: str = "max") -> int:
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
            logger.debug("Ignored error in run_spectro_preview", exc_info=True)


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
        import importlib
        importlib.import_module("PIL.Image")
    except Exception:
        logger.debug("Ignored error in _warm_prime", exc_info=True)
    try:
        np.fft.rfft(np.zeros((1024, 2), dtype=np.float32), axis=0)
    except Exception:
        logger.debug("Ignored error in _warm_prime", exc_info=True)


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
            logger.debug("Ignored error in run_warm_worker", exc_info=True)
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
    """Write the spectrogram PNG of one track; False if it could not be made."""
    deps = _aw_export.ExportDeps(
        probe_info=_probe_audio_info,
        stream_mono=_ffmpeg_stream_mono_f32,
        gate=_SPECTRO_GATE,
        create_canvas=_create_spectrogram_canvas,
        configure_plot=_configure_spectrogram_plot,
        crop_bbox=_spectrogram_crop_bbox,
        raw_rgba=_preview_raw_rgba,
    )
    return _aw_export.export_sc_spectrogram(
        src, out_png, db_floor=db_floor, on_progress=on_progress, deps=deps)


# ------------------------------------------------------------------
# Folder name wrapping (shared by the TXT and HTML headers)
# ------------------------------------------------------------------


# ------------------------------------------------------------------
# Report writer (HTML / TXT)
# ------------------------------------------------------------------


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


def _batch_deps() -> _aw_batch.BatchDeps:
    """What aw_batch needs from AW, read at call time so that replacements apply."""
    return _aw_batch.BatchDeps(
        check_required_tools=_check_required_tools,
        process_group=_process_group,
        album_name=get_album_name_from_metadata,
        duration=get_audio_duration_seconds,
        resample_format=get_audio_format_for_resample_check,
        sha256_file=sha256_file,
        create_temp_wav=create_temp_wav,
        run_aucdtect=run_aucdtect_on_wav,
        export_spectrogram=export_sc_spectrogram,
        write_report=write_final_log,
        spectro_gate=_SPECTRO_GATE,
        emit_track_start=emit_track_start,
        emit_track_progress=emit_track_progress,
        emit_track_warn=emit_track_warn,
        emit_track_done=emit_track_done,
        emit_track_spectro=emit_track_spectro,
        emit_track_report=emit_track_report,
        get_decode_warning=_get_decode_warning,
        get_decode_info=_get_decode_info,
        get_source_info_warning=_get_source_info_warning,
        pop_decode_warning=_pop_decode_warning,
        get_hash_warning=_get_hash_warning,
        pop_hash_warning=_pop_hash_warning,
        hash_warnings=_HASH_WARNINGS,
        temp_dir=tempfile.gettempdir,
    )


def process_inputs(paths: list) -> int:
    """Analyze any mix of folders and individual audio files; returns the exit code."""
    return _aw_batch.process_inputs(paths, deps=_batch_deps())


def _process_group(root: Path, files: list, index_offset: int = 0) -> int:
    """Analyze the files of one folder and write its report."""
    return _aw_batch._process_group(root, files, index_offset, deps=_batch_deps())


def process_folder(folder_path: str) -> int:
    """Backward-compatible single-folder entry point."""
    root = Path(folder_path)
    if not root.exists() or not root.is_dir():
        print(f"Error: folder not found: {folder_path}", file=sys.stderr)
        return 1
    return process_inputs([folder_path])


def write_final_log(
    folder: Path,
    results: list,
    album_name: str,
    spectro_dir: Path,
    new_spectrograms_count: int = 0,
    conversion_str: str = DEFAULT_CONVERSION_STR,
    files: list | None = None,
):
    """aw_report.write_final_log() with the analyzer's own probing helpers."""
    return _write_report(
        folder, results, album_name, spectro_dir, new_spectrograms_count, conversion_str, files,
        aucdtect_info=get_aucdtect_info,
        probe_stream=probe_audio_stream,
        sanitize=sanitize_filename,
    )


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
    except (OSError, UnicodeError) as e:
        print(f"Error: cannot read paths file {path}: {e}", file=sys.stderr)
    return out


def _build_arg_parser():
    """Command line of a normal analysis run. Unknown options and bad values
    are errors, so that a typo never silently changes what gets analyzed."""
    import argparse

    def count(value: str) -> int:
        return max(0, int(value))

    parser = argparse.ArgumentParser(prog="AW", allow_abbrev=False)
    parser.add_argument("inputs", nargs="*", help="folders or audio files")
    parser.add_argument("-a", "--spectro-all", action="store_true")
    parser.add_argument("-s", "--spectro-only", action="store_true")
    parser.add_argument("-c", "--aucdtect-only", action="store_true")
    parser.add_argument("-p", "--protocol", action="store_true")
    parser.add_argument("-n", "--no-files", action="store_true")
    parser.add_argument("-v", "--verbose", "--debug", action="store_true")
    parser.add_argument("--optimize-png", action="store_true")
    parser.add_argument("-j", "--jobs", type=count, default=1, help="0 = all tracks at once")
    parser.add_argument("--spectro-jobs", type=count, default=0)
    parser.add_argument("--paths-file", action="append", default=[])
    parser.add_argument("--report-theme", type=str.lower, choices=("dark", "light"), default="dark")
    parser.add_argument("--log-format", type=str.lower, choices=("html", "txt"), default="html")
    return parser


# ------------------------------------------------------------------
# Command-line entry point
# ------------------------------------------------------------------

if __name__ == "__main__":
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

    args = _build_arg_parser().parse_intermixed_args(raw_args)
    input_args = []
    for path_file in args.paths_file:
        input_args.extend(_read_paths_file(path_file))
    input_args.extend(args.inputs)
    spectro_all = args.spectro_all
    spectro_only = args.spectro_only
    aucdtect_only = args.aucdtect_only
    no_files = args.no_files
    protocol_on = args.protocol
    jobs = args.jobs
    spectro_jobs = args.spectro_jobs
    verbose = args.verbose
    optimize_png = args.optimize_png
    report_theme = args.report_theme
    log_format = args.log_format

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
