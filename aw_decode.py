"""Temporary WAV conversion for auCDtect: FFmpeg, the Takc.exe fallback and temp files.

Tool paths and AW.py helpers arrive as arguments, so this module keeps no copy of them.
"""
from __future__ import annotations

from aw_config import (DECODE_FAST_EXT, DECODE_PROGRESS_SHARE, DECODE_PROGRESS_SHARE_FAST, DECODE_PROGRESS_SHARE_FAST_MIN, DECODE_PROGRESS_SHARE_MIN, DECODE_SHARE_LONG_S, DECODE_SHARE_SHORT_S, FFMPEG_STDERR_MAX_LINES, FFMPEG_TERMINATE_GRACE_SECONDS, RC_TIMEOUT, TARGET_CHANNELS, TARGET_SR, _TAK_UNSUPPORTED_CODEC_RE)
from aw_decode_check import (_DECODE_INFO, _DECODE_WARNINGS, _DECODE_WARNINGS_LOCK, _MD5_CANDIDATES, _SOURCE_INFO_WARNINGS, _record_decode_warning)
import logging
import os
import shutil
import subprocess
import tempfile
import threading
from collections import deque
from pathlib import Path
import soundfile as sf

logger = logging.getLogger("aucdtect_wrapper")


# ------------------------------------------------------------------
# Temporary files and disk-full detection
# ------------------------------------------------------------------


PROCESS_ID = os.getpid()

def get_process_temp_wav_path(task_id=None) -> Path:
    suffix = f"_{task_id}" if task_id is not None else ""
    return Path(tempfile.gettempdir()) / f"__aucdtect_{PROCESS_ID}{suffix}_tmp.wav"


# Task ids whose temp WAV could not be written because the temp drive is full.
_DISK_FULL_TASKS = set()
# Task ids of .tak files that FFmpeg rejected as an unsupported TAK codec type
# while Takc.exe is missing (guarded by _DISK_FULL_LOCK, like the set above).
_TAKC_MISSING_TASKS = set()
_DISK_FULL_LOCK = threading.Lock()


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


# ------------------------------------------------------------------
# Temp disk reservation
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


# ------------------------------------------------------------------
# TAK decode helpers
# ------------------------------------------------------------------


def _ffmpeg_decode_loglevel(src: Path, *, use_takc: bool = False) -> str:
    """Expose FFmpeg's AV_LOG_WARNING TAK capability diagnostic only for native TAK input.

    FFmpeg reports an unimplemented TAK codec type with WARNING severity. The
    normal "error" level suppresses that line, so the caller cannot distinguish
    an unsupported TAK variant from an ordinary decode failure. Other inputs,
    and the WAV stream produced by Takc.exe, keep the quieter error level.
    """
    return "warning" if src.suffix.lower() == ".tak" and not use_takc else "error"


def _is_unsupported_tak_codec_error(error_text: str) -> bool:
    return bool(_TAK_UNSUPPORTED_CODEC_RE.search(error_text or ""))


# ------------------------------------------------------------------
# Optional TAK decoder (Takc.exe) pipeline
# ------------------------------------------------------------------


def _start_stderr_drain(proc, tail: deque, name: str) -> threading.Thread:
    """Drain proc.stderr in a background thread, keeping only the lines that fit in tail."""
    def drain():
        try:
            for raw_line in iter(proc.stderr.readline, b""):
                line = raw_line.decode("utf-8", errors="replace").rstrip()
                if line:
                    tail.append(line)
        except (OSError, ValueError):
            pass

    thread = threading.Thread(target=drain, name=name, daemon=True)
    thread.start()
    return thread


def _takc_ffmpeg_command(cmd, report_progress: bool) -> list:
    """The FFmpeg command rewritten to read Takc's WAV stream from stdin."""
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
    if report_progress:
        ffmpeg_cmd[1:1] = ["-progress", "pipe:1"]
    return ffmpeg_cmd


def _wait_ffmpeg_with_progress(ffmpeg_proc, timeout, duration_s: float, on_progress):
    """Wait for an FFmpeg run with -progress on stdout and report the converted fraction.

    Returns (b"", stderr bytes); raises subprocess.TimeoutExpired.
    """
    err_chunks = []

    def _read_ffmpeg_stderr():
        try:
            err_chunks.append(ffmpeg_proc.stderr.read())
        except Exception:
            logger.debug("Ignored error in _run_ffmpeg_with_takc_input", exc_info=True)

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
    return b"", b"".join(err_chunks)


def _kill_takc_conversion(ffmpeg_proc, takc_proc, stderr_thread) -> None:
    """Kill both processes of a timed-out conversion, FFmpeg first."""
    for proc in (ffmpeg_proc, takc_proc):
        try:
            proc.kill()
        except OSError:
            pass
        try:
            proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
        except subprocess.TimeoutExpired:
            pass
    if stderr_thread is not None:
        stderr_thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)


def _wait_takc_exit(takc_proc) -> int:
    """Takc's exit code; a process that does not exit is terminated, then killed."""
    try:
        return takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
    except subprocess.TimeoutExpired:
        for stop in (takc_proc.terminate, takc_proc.kill):
            try:
                stop()
            except OSError:
                pass
            try:
                return takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            except subprocess.TimeoutExpired:
                pass
        return -1


def _takc_conversion_result(ffmpeg_rc, takc_rc, out: bytes, err_bytes: bytes, takc_stderr_tail):
    """(rc, stdout, stderr) of the pipeline; a failed Takc fails a clean FFmpeg run."""
    ffmpeg_err = err_bytes.decode("utf-8", errors="replace") if err_bytes else ""
    takc_err = " | ".join(takc_stderr_tail)
    combined_err = ffmpeg_err.strip()
    if takc_err:
        combined_err = (combined_err + " | " if combined_err else "") + "Takc: " + takc_err
    rc = ffmpeg_rc
    if rc == 0 and takc_rc != 0:
        rc = takc_rc if takc_rc is not None else -1
    return rc, out.decode("utf-8", errors="replace") if out else "", combined_err


def run_ffmpeg_with_takc_input(cmd, src: Path, timeout: int = 600,
                               duration_s: float = 0.0, on_progress=None, *, takc_cmd: str):
    """Run an FFmpeg conversion with Takc.exe's WAV stdout connected to stdin.

    The original Takc.exe is bundled separately under tools\\. This path
    lets FFmpeg convert its streaming WAV output directly, without creating an
    intermediate WAV file.

    duration_s and on_progress (optional) report the converted fraction, 0..1,
    exactly like _run_ffmpeg_with_progress() does for the plain FFmpeg decode.
    """
    if src.suffix.lower() != ".tak" or not Path(takc_cmd).is_file():
        return -1, "", "Takc.exe not found (restore the bundled tools\\Takc.exe; older portable layouts may keep it next to AW.exe)"

    takc_proc = None
    ffmpeg_proc = None
    takc_stderr_tail = deque(maxlen=FFMPEG_STDERR_MAX_LINES)
    stderr_thread = None
    try:
        takc_proc = subprocess.Popen(
            [takc_cmd, "-d", str(src), "-"],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            bufsize=0,
        )

        stderr_thread = _start_stderr_drain(takc_proc, takc_stderr_tail, "takc-convert-stderr")

        report_progress = on_progress is not None and duration_s > 0
        ffmpeg_cmd = _takc_ffmpeg_command(cmd, report_progress)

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
                out, err_bytes = _wait_ffmpeg_with_progress(ffmpeg_proc, timeout, duration_s, on_progress)
            else:
                out, err_bytes = ffmpeg_proc.communicate(timeout=timeout)
        except subprocess.TimeoutExpired:
            _kill_takc_conversion(ffmpeg_proc, takc_proc, stderr_thread)
            return RC_TIMEOUT, "", "Takc.exe → FFmpeg conversion timed out"

        takc_rc = _wait_takc_exit(takc_proc)

        if stderr_thread is not None:
            stderr_thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)

        return _takc_conversion_result(ffmpeg_proc.returncode, takc_rc, out, err_bytes, takc_stderr_tail)

    except Exception as exc:
        for proc in (ffmpeg_proc, takc_proc):
            if proc is not None and proc.poll() is None:
                try:
                    proc.kill()
                    proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
                except Exception:
                    logger.debug("Ignored error in _run_ffmpeg_with_takc_input", exc_info=True)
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


def _reset_track_state(dst: Path, task_id, hash_warnings: set) -> None:
    """Forget this task's earlier warnings and remove stale temp WAV files."""
    if task_id is not None:
        with _DECODE_WARNINGS_LOCK:
            _DECODE_WARNINGS.pop(task_id, None)
            _DECODE_INFO.pop(task_id, None)
            _MD5_CANDIDATES.discard(task_id)
            _SOURCE_INFO_WARNINGS.discard(task_id)
            hash_warnings.discard(task_id)
    for stale_path in (dst, _ascii_temp_wav_path(dst)):
        try:
            if stale_path.exists():
                stale_path.unlink()
        except Exception as e:
            logger.debug("create_temp_wav: could not remove stale file %s: %s", stale_path, e)


def _source_channel_count(src: Path, probe_audio_stream) -> int:
    try:
        info = sf.info(str(src))
        return max(1, info.channels)
    except Exception as e:
        logger.debug("create_temp_wav: sf.info failed for channel count on %s: %s", src, e)
        # Container/codec support in libsndfile is intentionally narrower than
        # FFmpeg's. Preserve mono/multichannel layouts for every fallback format,
        # not just TAK; otherwise mono M4A/AAC/APE/etc. could be forced to stereo.
        probe = probe_audio_stream(src)
        if probe and probe.get("channels"):
            return max(1, int(probe["channels"]))
        return TARGET_CHANNELS


def _install_temp_wav(src: Path, dst_ascii: Path, dst: Path, task_id, err: str) -> bool:
    """Move the converted WAV to dst; True only when dst really holds it."""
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
    return False


def _report_temp_wav_failure(src: Path, task_id, rc, err: str, valid_output: bool, temp_dir: Path) -> None:
    disk_full = _is_disk_full(rc, err)
    err_tail = ""
    if err and err.strip():
        err_tail = err.strip().splitlines()[-1][:200]
    logger.warning(
        "create_temp_wav: ffmpeg failed to convert %s (rc=%s, output_valid=%s)%s%s",
        src, _signed_rc(rc), valid_output,
        f" - DISK FULL? no space left in temp folder {temp_dir}" if disk_full else "",
        f" | ffmpeg: {err_tail}" if err_tail else "",
    )
    if disk_full and task_id is not None:
        with _DISK_FULL_LOCK:
            _DISK_FULL_TASKS.add(task_id)
    logger.debug("create_temp_wav: ffmpeg stderr: %s", err.strip() if err else "")


def _remove_failed_temp_wav(dst_ascii: Path, dst: Path) -> None:
    try:
        if dst_ascii.exists():
            dst_ascii.unlink()
    except Exception:
        logger.debug("Ignored error in create_temp_wav", exc_info=True)
    try:
        if dst.exists() and dst.stat().st_size <= 1024:
            dst.unlink()
    except Exception:
        logger.debug("Ignored error in create_temp_wav", exc_info=True)


def create_temp_wav(src: Path, dst: Path, task_id=None, duration_s: float = 0.0, on_progress=None,
                    *, ffmpeg_cmd: str, takc_cmd: str, run_cmd, probe_audio_stream,
                    run_takc, notify_takc_required, hash_warnings: set):
    """Create auCDtect input: PCM S16LE, 44.1 kHz, no dither.

    The channel count of the SOURCE is kept (a mono file stays mono): forcing
    stereo changes what auCDtect analyses and so can change its verdict. Stereo is only the second attempt, if
    ffmpeg fails with the original layout.

    duration_s and on_progress (optional) report the decoded fraction, 0..1.
    Without a known duration nothing is reported, as before.

    The keyword-only arguments are the caller's tool paths, command runner,
    stream probe, Takc fallback, missing-Takc notice and hash-warning set."""
    _reset_track_state(dst, task_id, hash_warnings)
    src_channels = _source_channel_count(src, probe_audio_stream)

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
            ffmpeg_cmd,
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

        rc, _, err = run_cmd(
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
        if not valid_output and src.suffix.lower() == ".tak" and Path(takc_cmd).is_file() and rc != RC_TIMEOUT:
            try:
                if dst_ascii.exists():
                    dst_ascii.unlink()
            except OSError:
                pass
            logger.warning("FFmpeg TAK decode failed for %s; retrying via Takc.exe", src)
            rc, _, err = run_takc(
                cmd, src, timeout=600, duration_s=duration_s, on_progress=on_progress)
            try:
                valid_output = rc == 0 and dst_ascii.is_file() and dst_ascii.stat().st_size > 1024
            except OSError as e:
                logger.debug("create_temp_wav: could not inspect Takc-converted WAV %s: %s", dst_ascii, e)

        if valid_output and _install_temp_wav(src, dst_ascii, dst, task_id, err):
            return True

        logger.debug("create_temp_wav: attempt with %d channel(s) failed (rc=%s): %s",
                     channels, rc, err.strip() if err else "")
        if rc == RC_TIMEOUT:
            break

    if (
        unsupported_tak_codec_seen
        and src.suffix.lower() == ".tak"
        and not Path(takc_cmd).is_file()
    ):
        notify_takc_required(src)
        if task_id is not None:
            with _DISK_FULL_LOCK:
                _TAKC_MISSING_TASKS.add(task_id)

    _report_temp_wav_failure(src, task_id, rc, err, valid_output, ascii_tmp_dir)
    _remove_failed_temp_wav(dst_ascii, dst)
    return False
