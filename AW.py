#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Aucdtect Wrapper (CD-Quality Verifier).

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
from pathlib import Path


# Sibling modules are found even when AW.py is loaded by file path.
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import aw_decode as _aw_decode
import aw_pcm as _aw_pcm
import aw_probe as _aw_probe
import aw_spectrum as _aw_spectrum
import aw_tools as _aw_tools
import aw_warm as _aw_warm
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
)
from aw_report import (
    _render_track_message_html,
    _wrap_track_message,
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
    MSG_INFO,
    MSG_WARNING,
    _FLAC_TRAILING_ID3V1_INFO,
    _LIGHT_MODES,
    _PATH_RETRY_MAX_SECONDS,
    _SF_UNKNOWN_FRAMES,
)
from aw_decode import (
    decode_progress_share,
)
from aw_md5_verify import (
    extended_md5_streaminfo, ffmpeg_writes_s32le, run_verify_flac_md5,
)
from aw_decode_check import (
    _MD5_CANDIDATES,
    _DECODE_WARNINGS_LOCK,
    _get_decode_info,
    _get_decode_warning,
    _get_source_info_warning,
    _pop_decode_warning,
    _expected_resampled_frames,
    _flac_decode_diagnosis,
    _flac_decode_warning_reasons,
)
from aw_media import (
    _SpectrogramAudioInfo,
)
from aw_process import (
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
    "_write_report_atomic",
    "_FLAC_TRAILING_ID3V1_INFO",
    "_SF_UNKNOWN_FRAMES",
    "_expected_resampled_frames",
    "_flac_decode_diagnosis",
    "_flac_decode_warning_reasons",
    "_has_flac_picture_without_mime",
    "_id3v1_follows_last_flac_frame",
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
    "np",
]

import numpy as np
import soundfile as sf

# ------------------------------------------------------------------
# Matplotlib font cache and conditional import
# ------------------------------------------------------------------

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
        _run_spectro_preview as _run_preview_loop,
        run_spectro_preview as _run_preview_command,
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
# Console encoding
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
# Hash warnings (decode notes live in aw_decode_check.py)
# ------------------------------------------------------------------

_HASH_WARNINGS = set()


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


def emit_track_verified(index: int):
    """Tell the launcher that a confirmed STREAMINFO MD5 cleared the decode warning."""
    emit_protocol(f"@TRACK_VERIFIED|{index}")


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


if _NEEDS_MPL:
    register_unifont(BASE_PATH / "unifont.otf")


def _notify_takc_required(src: Path) -> None:
    """aw_console.notify_takc_required() with the bundled Takc.exe path."""
    _aw_console.notify_takc_required(src, TAKC_CMD, emit_protocol)


def get_aucdtect_info(default_version: str = "unknown") -> tuple:
    """(version, banner) read from the auCDtect binary of this installation."""
    return _aw_aucdtect.get_aucdtect_info(default_version, path=AUCDTECT_PATH)


# Shared by all worker threads; the entry point sets its slot budget from --spectro-jobs.
_SPECTRO_GATE = _SpectrogramGate()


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
    """aw_preview.run_spectro_preview() with the analyzer's own preview loop."""
    return _run_preview_command(args, reduction, run_preview=_run_spectro_preview)


# ------------------------------------------------------------------
# Warm worker (--warm / --warm-light; the protocol lives in aw_warm.py)
# ------------------------------------------------------------------


def run_warm_worker(light: bool) -> int:
    """aw_warm.run_warm_worker() with the analyzer's own mode functions."""
    deps = _aw_warm.WarmDeps(
        run_frequency_analysis=run_frequency_analysis,
        run_encode_png=run_encode_png,
        run_spectro_preview=run_spectro_preview,
    )
    return _aw_warm.run_warm_worker(light, deps=deps)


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


def _can_verify_md5(path: Path) -> bool:
    """Check only format metadata and FFmpeg capabilities; never decode the source."""
    info = extended_md5_streaminfo(path)
    return info is not None and (info[2] <= 24 or ffmpeg_writes_s32le(str(FFMPEG_CMD)))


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
        emit_track_verified=emit_track_verified,
        emit_md5_offer=lambda index, path: emit_protocol(f"@MD5_OFFER|{index}|{path}"),
        emit_md5_wait=lambda count: emit_protocol(f"@MD5_WAIT|{count}"),
        get_md5_candidate=lambda task_id: task_id in _MD5_CANDIDATES,
        can_verify_md5=_can_verify_md5,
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


def _process_group(root: Path, files: list, index_offset: int = 0, pending=None) -> int:
    """Analyze the files of one folder and write its report."""
    return _aw_batch._process_group(root, files, index_offset, pending=pending, deps=_batch_deps())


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
    parser.add_argument("--md5-offer", action="store_true", help="offer optional FLAC STREAMINFO MD5 verification after confirmed decode errors")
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

    # Service modes are dispatched before normal CLI parsing. They never enter
    # process_inputs(), the @TRACK_* protocol, or _SPECTRO_GATE.
    if raw_args and raw_args[0] in ("--warm", "--warm-light"):
        sys.exit(run_warm_worker(raw_args[0] == "--warm-light"))
    if raw_args and raw_args[0] == "--verify-flac-md5":
        sys.exit(run_verify_flac_md5(raw_args[1:], FFMPEG_CMD))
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
    CFG.md5_offer = args.md5_offer and protocol_on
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
