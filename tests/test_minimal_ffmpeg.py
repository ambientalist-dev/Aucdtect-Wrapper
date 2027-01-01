#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""32-bit smoke test of the project's own minimal FFmpeg build.

Runs only when AW_MINIMAL_FFMPEG_DIR names the folder with ffmpeg and ffprobe.
Source files are generated here, because the minimal build cannot encode them.
"""
import ast
import hashlib
import json
import os
import pathlib
import struct
import subprocess
import sys
import tempfile

folder = os.environ.get("AW_MINIMAL_FFMPEG_DIR")
if not folder:
    print("SKIP: AW_MINIMAL_FFMPEG_DIR is not set")
    sys.exit(0)

import numpy as np

ROOT = pathlib.Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from aw_flac import _crc8_flac, _crc16_flac
from aw_md5_verify import ffmpeg_writes_s32le, verify_flac_md5

for node in ast.parse((ROOT / "tests/test_flac_md5_offer.py").read_text(encoding="utf-8")).body:
    if isinstance(node, ast.FunctionDef) and node.name in ("verbatim_flac", "extreme_samples", "flip_md5"):
        exec(compile(ast.Module([node], []), "generator", "exec"))

suffix = ".exe" if os.name == "nt" else ""
FFMPEG = str(pathlib.Path(folder).resolve() / f"ffmpeg{suffix}")
FFPROBE = str(pathlib.Path(folder).resolve() / f"ffprobe{suffix}")
failed = []


def check(name, ok):
    print(("PASS " if ok else "FAIL ") + name)
    if not ok:
        failed.append(name)


def write_wav(path, data, format_tag):
    """A stereo 96 kHz WAV with 32-bit samples (format_tag 1 = integer, 3 = float)."""
    raw = data.tobytes()
    fmt = struct.pack("<HHIIHH", format_tag, 2, 96000, 96000 * 8, 8, 32)
    path.write_bytes(b"RIFF" + struct.pack("<I", 36 + len(raw)) + b"WAVEfmt "
                     + struct.pack("<I", 16) + fmt + b"data" + struct.pack("<I", len(raw)) + raw)


def run(*args):
    return subprocess.run(args, capture_output=True, timeout=60)


check("s32le output is available", ffmpeg_writes_s32le(FFMPEG))
with tempfile.TemporaryDirectory() as tmp:
    tmp = pathlib.Path(tmp)
    samples = extreme_samples(32, 2).astype("<i4")
    flac = verbatim_flac(tmp / "int32.flac", samples, 32)
    write_wav(tmp / "int32.wav", samples, 1)
    write_wav(tmp / "float32.wav", (samples / 2.0 ** 31).astype("<f4"), 3)

    for name in ("int32.flac", "int32.wav", "float32.wav"):
        src = str(tmp / name)
        probe = run(FFPROBE, "-v", "error", "-select_streams", "a:0", "-show_entries",
                    "stream=sample_rate,channels", "-of", "json", src)
        streams = json.loads(probe.stdout or b"{}").get("streams") or [{}]
        check(f"{name}: probed", probe.returncode == 0 and streams[0].get("channels") == 2)
        decoded = run(FFMPEG, "-v", "error", "-i", src, "-c:a", "pcm_s32le", "-f", "s32le", "pipe:1")
        got = np.frombuffer(decoded.stdout, dtype="<i4")
        tolerance = 128 if name == "float32.wav" else 0  # float32 keeps 24 bits
        matches = (decoded.returncode == 0 and got.size == samples.size
                   and int(np.abs(got.astype(np.int64) - samples.reshape(-1)).max()) <= tolerance)
        check(f"{name}: decoded samples match", matches)
        out = tmp / (name + ".cd.wav")
        converted = run(FFMPEG, "-v", "error", "-i", src, "-ar", "44100", "-ac", "2",
                        "-acodec", "pcm_s16le", str(out))
        check(f"{name}: converted for auCDtect", converted.returncode == 0 and out.stat().st_size > 1024)

    check("32-bit FLAC MD5 matches", verify_flac_md5(flac, FFMPEG) == "match")
    flip_md5(flac)
    check("changed 32-bit FLAC MD5 is a mismatch", verify_flac_md5(flac, FFMPEG) == "mismatch")

sys.exit(1 if failed else 0)
