# SPDX-License-Identifier: GPL-3.0-or-later
"""Running auCDtect: path fallbacks, watchdog, stereo retry and version lookup.

Everything AW can replace at run time arrives as a parameter or in AucdtectDeps,
which AW builds for each call.
"""
from __future__ import annotations

import logging
import sys
import threading
import time
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path

from aw_aucdtect_output import _clean_aucdtect_output, _parse_aucdtect_output
from aw_config import (
    AUCDTECT_TIMEOUT_SECONDS,
    CFG,
    TARGET_CHANNELS,
    TARGET_SR,
    _AUCDTECT_BANNER_RE,
    _AUCDTECT_PROGRESS_RE,
    _AUCDTECT_RAW_LOG_MAX_CHARS,
    _AUCDTECT_VERSION_RE,
    _PATH_RETRY_MAX_SECONDS,
)
from aw_decode import _signed_rc
from aw_winargs import _rewrite_path_args, _to_extended_windows_path

logger = logging.getLogger("aucdtect_wrapper")


@dataclass(frozen=True)
class AucdtectDeps:
    aucdtect_cmd: str
    ffmpeg_cmd: str
    subprocess: object         # the subprocess module
    run_cmd: Callable          # run_cmd_try_extended
    probe_stream: Callable
    get_short_path: Callable
    run_on_wav: Callable
    stereo_retry: Callable


_aucdtect_version_cache = None
_aucdtect_banner_cache = None

def get_aucdtect_info(default_version: str = "unknown", *, path: Path) -> tuple:
    """Returns (version, full_banner_text), extracted directly from the auCDtect.exe binary.

    Cached after the first call so we only read/scan the binary once per process.
    """
    global _aucdtect_version_cache, _aucdtect_banner_cache
    if _aucdtect_version_cache is not None:
        return _aucdtect_version_cache, _aucdtect_banner_cache

    version = default_version
    banner = f"auCDtect: CD records authenticity detector, version {default_version}"

    try:
        data = path.read_bytes()
        m_banner = _AUCDTECT_BANNER_RE.search(data)
        if m_banner:
            banner = m_banner.group(0).decode("ascii", errors="ignore")
            m_ver = _AUCDTECT_VERSION_RE.search(m_banner.group(0))
            if m_ver:
                version = m_ver.group(1).decode("ascii")
    except Exception as e:
        logger.debug("get_aucdtect_info: could not read %s: %s", path, e)

    _aucdtect_version_cache = version
    _aucdtect_banner_cache = banner
    return version, banner


def _resolve_aucdtect_cmd_variants(cmd_list, *, get_short_path):
    yield list(cmd_list)

    if CFG.skip_path_fallbacks or sys.platform != "win32":
        return

    for build in (_to_extended_windows_path, get_short_path):
        try:
            new_cmd, changed = _rewrite_path_args(cmd_list, build)
            if changed:
                yield new_cmd
        except Exception:
            logger.debug("Ignored error in _resolve_aucdtect_cmd_variants", exc_info=True)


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
    *,
    deps: AucdtectDeps,
):
    """Retry an auCDtect access violation on a temporary stereo downmix.

    The original multichannel WAV remains the primary input. This fallback is
    deliberately restricted to a Windows access-violation exit from auCDtect
    and WAVs with more than two channels. Spectrogram generation continues to
    use the original source file, never this downmix.

    Returns (label, confidence, fallback_was_attempted).
    """
    probe = deps.probe_stream(wav_path)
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
        deps.ffmpeg_cmd,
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
        rc, _out, err = deps.run_cmd(cmd, timeout=600)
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

        label, confidence, _nested_fallback = deps.run_on_wav(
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
    *,
    deps: AucdtectDeps,
):
    """Run auCDtect.exe on a prepared WAV file and parse its verdict.

    A watchdog timer kills the process if it hasn't finished within
    `timeout` seconds, so one hung auCDtect invocation can't stall the batch.
    On Windows only, a STATUS_ACCESS_VIOLATION on multichannel PCM triggers
    one retry using a temporary stereo downmix. The original PCM remains the
    primary analysis input and all spectrograms still use the original source.
    `source_path` is only used to identify diagnostic output in the log.
    """
    cmd_base = [deps.aucdtect_cmd, "-m0", str(wav_path)]

    last_rc = -1
    last_lines = []
    timed_out = False

    for cmd in _resolve_aucdtect_cmd_variants(cmd_base, get_short_path=deps.get_short_path):
        last_lines = []
        t_variant = time.monotonic()
        try:
            proc = deps.subprocess.Popen(
                cmd,
                stdin=deps.subprocess.DEVNULL,
                stdout=deps.subprocess.PIPE,
                stderr=deps.subprocess.STDOUT,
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
                logger.debug("Ignored error in _kill_on_timeout", exc_info=True)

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
                            logger.debug("Ignored error in run_aucdtect_on_wav", exc_info=True)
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
            return deps.stereo_retry(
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
