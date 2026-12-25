#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
# -*- coding: utf-8 -*-
"""Regression tests for progress reporting in the Takc.exe -> FFmpeg pipeline.

Run from the build-package root:
    python tests/test_takc_progress.py

No real Takc.exe or FFmpeg is needed; both are replaced with small Python processes.
"""
from __future__ import annotations

import importlib.util
import pathlib
import subprocess
import sys
import tempfile

PACKAGE_ROOT = pathlib.Path(__file__).resolve().parents[1]
AW_SOURCE = PACKAGE_ROOT / "AW.py"

spec = importlib.util.spec_from_file_location("aw_takc_progress_test", AW_SOURCE)
aw = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = aw
spec.loader.exec_module(aw)
aw.logger.disabled = True

FAKE_FFMPEG = r"""
import sys, time
mode = sys.argv[1]
args = sys.argv[2:]
if mode == "hang":
    time.sleep(60)
sys.stdin.buffer.read()  # an early exit would break the fake Takc's pipe
if "-progress" in args:
    for sec in (1, 2, 2, 4, 3, 99):  # repeat, step back, then beyond duration
        print("out_time_us=N/A" if sec == 1 else "out_time_us=%d" % (sec * 1000000))
        print("progress=continue")
        sys.stdout.flush()
        time.sleep(0.05)
sys.stderr.write("ffmpeg-warn\n")
"""

FAKE_TAKC = r"""
import sys, time
if sys.argv[1] == "hang":
    time.sleep(60)
sys.stderr.write("takc-warn\n")
sys.stdout.buffer.write(b"RIFF")
sys.stdout.buffer.flush()
"""

failures = []


def check(name: str, condition: bool, detail: str = "") -> None:
    print(("PASS " if condition else "FAIL ") + name + (" " + detail if detail and not condition else ""))
    if not condition:
        failures.append(name)


def run_pipeline(tmp: pathlib.Path, mode: str, *, timeout=20, duration_s=10.0, callback=True):
    """Run the pipeline with fake programs; return results and child processes."""
    takc_placeholder = tmp / "Takc.exe"
    takc_placeholder.write_text("placeholder")
    ffmpeg_script = tmp / "fake_ffmpeg.py"
    ffmpeg_script.write_text(FAKE_FFMPEG)
    takc_script = tmp / "fake_takc.py"
    takc_script.write_text(FAKE_TAKC)

    started = []
    seen_ffmpeg_args = []
    real_popen = subprocess.Popen

    def fake_popen(args, **kwargs):
        if args[0] == str(takc_placeholder):
            proc = real_popen([sys.executable, str(takc_script), mode], **kwargs)
        else:
            seen_ffmpeg_args.append(list(args))
            proc = real_popen([sys.executable, str(ffmpeg_script), mode, *args[1:]], **kwargs)
        started.append(proc)
        return proc

    old_takc_cmd = aw.TAKC_CMD
    aw.TAKC_CMD = str(takc_placeholder)
    aw.subprocess.Popen = fake_popen
    fractions = []
    cmd = ["ffmpeg", "-hide_banner", "-loglevel", "warning", "-y", "-i", "a.tak", "out.wav"]
    try:
        rc, _, err = aw._run_ffmpeg_with_takc_input(
            cmd, pathlib.Path("a.tak"), timeout=timeout,
            duration_s=duration_s, on_progress=fractions.append if callback else None)
    finally:
        aw.subprocess.Popen = real_popen
        aw.TAKC_CMD = old_takc_cmd
    return rc, err, fractions, (seen_ffmpeg_args[0] if seen_ffmpeg_args else []), started


with tempfile.TemporaryDirectory() as tmp_name:
    tmp = pathlib.Path(tmp_name)

    # 1-3. Normal run with a callback.
    rc, err, fractions, ffmpeg_args, procs = run_pipeline(tmp, "ok")
    check("conversion succeeds", rc == 0, f"rc={rc} err={err!r}")
    check("FFmpeg is started with -progress pipe:1",
          "-progress" in ffmpeg_args and ffmpeg_args[ffmpeg_args.index("-progress") + 1] == "pipe:1",
          str(ffmpeg_args))
    check("FFmpeg input is the Takc pipe",
          "-i" in ffmpeg_args and ffmpeg_args[ffmpeg_args.index("-i") + 1] == "pipe:0", str(ffmpeg_args))
    check("progress is reported", len(fractions) > 0, str(fractions))
    check("progress fractions are 0.2, 0.4 then capped at 1.0", fractions == [0.2, 0.4, 1.0], str(fractions))
    check("progress never goes backwards", all(b > a for a, b in zip(fractions, fractions[1:])), str(fractions))
    check("progress never exceeds 1.0", all(0.0 < f <= 1.0 for f in fractions), str(fractions))
    check("FFmpeg stderr is collected", "ffmpeg-warn" in err, repr(err))
    check("Takc stderr is collected", "Takc: takc-warn" in err, repr(err))
    check("both processes have finished", all(p.poll() is not None for p in procs))

    # A failing callback must not break the conversion.
    def bad_callback(_fraction):
        raise RuntimeError("callback failure")

    takc_placeholder = tmp / "Takc.exe"
    old_takc_cmd = aw.TAKC_CMD
    old_popen = aw.subprocess.Popen
    real_popen = subprocess.Popen

    def fake_popen_ok(args, **kwargs):
        if args[0] == str(takc_placeholder):
            return real_popen([sys.executable, str(tmp / "fake_takc.py"), "ok"], **kwargs)
        return real_popen([sys.executable, str(tmp / "fake_ffmpeg.py"), "ok", *args[1:]], **kwargs)

    aw.TAKC_CMD = str(takc_placeholder)
    aw.subprocess.Popen = fake_popen_ok
    try:
        rc_bad, _, err_bad = aw._run_ffmpeg_with_takc_input(
            ["ffmpeg", "-loglevel", "warning", "-i", "a.tak", "out.wav"], pathlib.Path("a.tak"),
            timeout=20, duration_s=10.0, on_progress=bad_callback)
    finally:
        aw.subprocess.Popen = old_popen
        aw.TAKC_CMD = old_takc_cmd
    check("a failing callback does not break the conversion", rc_bad == 0, f"rc={rc_bad} err={err_bad!r}")

    # Verify create_temp_wav forwards its duration and callback to the Takc fallback.
    source = tmp / "source.tak"
    destination = tmp / "prepared.wav"
    takc_placeholder = tmp / "Takc.exe"
    takc_placeholder.write_text("placeholder")
    captured = {}
    forwarded_progress = lambda fraction: None
    old_takc_cmd = aw.TAKC_CMD
    old_temp_gettempdir = aw.tempfile.gettempdir
    old_sf_info = aw.sf.info
    old_run_cmd = aw.run_cmd_try_extended
    old_takc_fallback = aw._run_ffmpeg_with_takc_input

    def fake_takc_fallback(cmd, src, **kwargs):
        captured.update(kwargs)
        pathlib.Path(cmd[-1]).write_bytes(b"RIFF" + b"\0" * 2048)
        return 0, "", ""

    aw.TAKC_CMD = str(takc_placeholder)
    aw.tempfile.gettempdir = lambda: str(tmp)
    aw.sf.info = lambda _src: type("AudioInfo", (), {"channels": 2})()
    aw.run_cmd_try_extended = lambda *args, **kwargs: (
        1, "", "TAK codec type 3 is not implemented")
    aw._run_ffmpeg_with_takc_input = fake_takc_fallback
    try:
        forwarded_ok = aw.create_temp_wav(
            source, destination, duration_s=12.5, on_progress=forwarded_progress)
    finally:
        aw.TAKC_CMD = old_takc_cmd
        aw.tempfile.gettempdir = old_temp_gettempdir
        aw.sf.info = old_sf_info
        aw.run_cmd_try_extended = old_run_cmd
        aw._run_ffmpeg_with_takc_input = old_takc_fallback
    check("create_temp_wav forwards duration and callback to Takc fallback",
          forwarded_ok and captured.get("duration_s") == 12.5
          and captured.get("on_progress") is forwarded_progress,
          repr(captured))

    # Timeout ends both child processes.
    rc, err, fractions, _, procs = run_pipeline(tmp, "hang", timeout=1)
    check("timeout returns RC_TIMEOUT", rc == aw.RC_TIMEOUT, f"rc={rc}")
    check("timeout leaves no process running", len(procs) == 2 and all(p.poll() is not None for p in procs),
          str([p.poll() for p in procs]))

    # Backward-compatible path: no callback or unknown duration.
    rc, err, fractions, ffmpeg_args, procs = run_pipeline(tmp, "ok", callback=False)
    check("no callback: conversion succeeds", rc == 0, f"rc={rc} err={err!r}")
    check("no callback: no -progress argument", "-progress" not in ffmpeg_args, str(ffmpeg_args))
    check("no callback: stderr still collected", "ffmpeg-warn" in err and "Takc: takc-warn" in err, repr(err))

    rc, err, fractions, ffmpeg_args, procs = run_pipeline(tmp, "ok", duration_s=0.0)
    check("unknown duration: conversion succeeds", rc == 0, f"rc={rc} err={err!r}")
    check("unknown duration: no -progress argument and no callback calls",
          "-progress" not in ffmpeg_args and fractions == [], f"{ffmpeg_args} {fractions}")

if failures:
    print(f"\n{len(failures)} check(s) failed: {', '.join(failures)}")
    sys.exit(1)
print("\nAll Takc progress checks passed.")
