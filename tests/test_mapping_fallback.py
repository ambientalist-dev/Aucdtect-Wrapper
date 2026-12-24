#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Checks the one-pass Preview mapper and its two-pass fallback.

Run from the package root with ffmpeg/ffprobe in tools/ or on PATH:
    python tests/test_mapping_fallback.py
"""
import hashlib
import io
import os
import shutil
import struct
import sys
import tempfile
import types

import numpy as np
import soundfile as sf

aw_path = os.path.abspath(sys.argv[1] if len(sys.argv) > 1 else "AW.py")
sys.argv = [aw_path, "--spectro-preview", "x"]
mod = types.ModuleType("aw_t")
mod.__file__ = aw_path
sys.modules["aw_t"] = mod
exec(compile(open(aw_path, encoding="utf-8").read(), aw_path, "exec"), mod.__dict__)
# The production resolver deliberately looks in tools\ and next to AW.exe, not PATH.
# GitHub Actions installs FFmpeg on PATH, while a source-only checkout has no bundled
# helpers. Resolve the CI tools explicitly for this integration test.
root = os.path.dirname(os.path.abspath(aw_path))
def test_tool(exe_name, command_name):
    local = os.path.join(root, "tools", exe_name)
    if os.path.isfile(local):
        return local
    resolved = shutil.which(command_name)
    if resolved:
        return resolved
    raise SystemExit(f"Required test tool not found: {exe_name} (looked in tools\\ and PATH)")

mod.FFMPEG_CMD = test_tool("ffmpeg.exe", "ffmpeg")
mod.FFPROBE_CMD = test_tool("ffprobe.exe", "ffprobe")
# This is a regression test, not a normal application run; do not write AW_debug.log.
mod.logger.disabled = True
# AW.py put the package root on sys.path, so this is the module it uses.
import aw_preview_render as render

ok = True
def check(name, cond, extra=""):
    global ok
    ok &= bool(cond)
    print(("PASS " if cond else "FAIL ") + name, extra)

trim = getattr(render, "_trim_isolated_ends", None)
check("helper _trim_isolated_ends exists", trim is not None)
if trim is not None:
    a = np.arange(10, 400)
    check("contiguous run untouched", np.array_equal(trim(a), a))
    check("stray pixel 4 rows below the end is dropped", trim(np.append(a, 404)).max() == 399)
    check("stray pixel before the start is dropped", trim(np.insert(a, 0, 3)).min() == 10)


def final_frame(patch_decoder, wav):
    original_decoder = render._preview_decode_sentinel
    original_isatty = mod.os.isatty
    calls = []

    def decoder(raw, count):
        decoded, valid = original_decoder(raw, count)
        calls.append(count)
        # Force the combined one-pass mapper to reject its marker data. The
        # smaller row/column marker arrays used by the two-pass fallback remain intact.
        return (decoded, valid & False) if (patch_decoder and count > 5000) else (decoded, valid)

    render._preview_decode_sentinel = decoder
    # The test has no WPF control pipe. Force the one-shot path even when Python
    # is launched with stdin redirected (CI, an IDE, or a build script).
    mod.os.isatty = lambda _fd: True
    output = io.BytesIO()
    error = ""
    try:
        return_code = mod._run_spectro_preview(mod.Path(wav), output)
    finally:
        render._preview_decode_sentinel = original_decoder
        mod.os.isatty = original_isatty

    data = output.getvalue()
    header = struct.Struct("<4sBBHI")
    pos = 0
    final = None
    while pos < len(data):
        magic, version, message_type, _flags, payload_length = header.unpack_from(data, pos)
        if magic != b"AWSP" or version != mod.PREVIEW_PROTOCOL_VERSION:
            error = "invalid Preview protocol header"
            break
        payload_start = pos + header.size
        packet_end = payload_start + payload_length
        if packet_end > len(data):
            error = "truncated Preview protocol packet"
            break
        payload = data[payload_start:packet_end]
        pos = packet_end
        if message_type == 6:
            error = payload.decode("utf-8", errors="replace")
        elif message_type == 4 and len(payload) >= 12:
            _sequence, _percent, is_final, _reserved, _width = struct.unpack_from("<IBBHI", payload)
            if is_final:
                final = hashlib.sha256(payload[12:]).hexdigest()

    if return_code != 0 and not error:
        error = "Preview returned exit code %d" % return_code
    if not data and not error:
        error = "Preview produced no protocol messages"
    return (final if return_code == 0 and not error else None), calls, error


with tempfile.TemporaryDirectory() as directory:
    wav = os.path.join(directory, "t.wav")
    sample_rate = 44100
    time_axis = np.arange(sample_rate * 12) / sample_rate
    samples = np.stack((
        0.3 * np.sin(2 * np.pi * 440 * time_axis),
        0.3 * np.sin(2 * np.pi * 1500 * time_axis),
    ), axis=1).astype("float32")
    sf.write(wav, samples, sample_rate)

    normal, normal_calls, normal_error = final_frame(False, wav)
    forced, fallback_calls, fallback_error = final_frame(True, wav)
    check("normal run produces a final frame", normal is not None,
          f"calls={normal_calls}" + (f" error={normal_error}" if normal_error else ""))
    check("forced single-pass failure still produces a frame", forced is not None,
          f"calls={fallback_calls}" + (f" error={fallback_error}" if fallback_error else ""))
    check("fallback used the two-pass method",
          any(count > 5000 for count in fallback_calls) and any(count < 5000 for count in fallback_calls))
    check("final frame identical with and without fallback",
          normal is not None and forced is not None and normal == forced)

print("ALL PASS" if ok else "SOME FAILED")
sys.exit(0 if ok else 1)
