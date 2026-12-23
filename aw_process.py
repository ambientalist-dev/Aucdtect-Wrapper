"""Running external programs."""
from __future__ import annotations

from aw_config import (RC_TIMEOUT)
import logging
import subprocess
import threading

logger = logging.getLogger("aucdtect_wrapper")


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
            logger.debug("Ignored error in _kill", exc_info=True)

    timer = threading.Timer(timeout, _kill)
    timer.daemon = True
    timer.start()

    err_chunks = []

    def _drain_stderr():
        try:
            err_chunks.append(p.stderr.read())
        except Exception:
            logger.debug("Ignored error in _run_ffmpeg_with_progress", exc_info=True)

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
            logger.debug("Ignored error in _run_ffmpeg_with_progress", exc_info=True)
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
