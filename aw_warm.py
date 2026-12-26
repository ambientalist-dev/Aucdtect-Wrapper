# SPDX-License-Identifier: GPL-3.0-or-later
"""Warm worker (--warm / --warm-light): wait for one command on stdin and run it.

The mode functions arrive in WarmDeps: they live in AW, and --warm-light must not
load Matplotlib, so this module imports neither AW nor the plotting modules.
"""
from __future__ import annotations

import logging
import os
import sys
from collections.abc import Callable
from dataclasses import dataclass

import numpy as np

from aw_config import (
    WARM_COMMAND_MAX_BYTES,
    WARM_COMMAND_PREFIX,
    _WARM_FULL_COMMANDS,
    _WARM_LIGHT_COMMANDS,
)
from aw_winargs import _split_windows_command_line

logger = logging.getLogger("aucdtect_wrapper")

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


@dataclass(frozen=True)
class WarmDeps:
    run_frequency_analysis: Callable
    run_encode_png: Callable
    run_spectro_preview: Callable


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


def run_warm_worker(light: bool, *, deps: WarmDeps) -> int:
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
            return deps.run_frequency_analysis(rest)
        if mode == "--encode-png":
            return deps.run_encode_png(rest)
        if mode == "--spectro-preview":
            return deps.run_spectro_preview(rest, reduction="max")
        return deps.run_spectro_preview(rest, reduction="mean")
    except Exception as exc:
        try:
            print("warm worker failed: %s" % exc, file=sys.stderr, flush=True)
        except Exception:
            logger.debug("Ignored error in run_warm_worker", exc_info=True)
        return 2
