#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""FLAC depths libsndfile cannot open must not report unreadable source metadata.

Needs no FFmpeg. Run from the repository root:
    python tests/test_flac_32bit_source_info.py
"""
import ast
import hashlib
import pathlib
import sys
import tempfile

import numpy as np
import soundfile as sf

ROOT = pathlib.Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
import aw_decode_check as dc
from aw_flac import _crc8_flac, _crc16_flac

# Reuse the verbatim FLAC generator of the MD5 test without running that test.
for node in ast.parse((ROOT / "tests/test_flac_md5_offer.py").read_text(encoding="utf-8")).body:
    if isinstance(node, ast.FunctionDef) and node.name in ("verbatim_flac", "extreme_samples"):
        exec(compile(ast.Module([node], []), "generator", "exec"))

failed = []


def check(name, ok):
    print(("PASS " if ok else "FAIL ") + name)
    if not ok:
        failed.append(name)


def set_total(path, total):
    raw = bytearray(path.read_bytes())
    packed = int.from_bytes(raw[18:26], "big")
    raw[18:26] = ((packed & ~0xFFFFFFFFF) | total).to_bytes(8, "big")
    path.write_bytes(raw)


with tempfile.TemporaryDirectory() as tmp:
    tmp = pathlib.Path(tmp)
    wav = tmp / "out.wav"
    sf.write(wav, np.zeros((5000, 2), dtype=np.int16), 44100, subtype="PCM_16")
    short = tmp / "short.wav"
    sf.write(short, np.zeros((3000, 2), dtype=np.int16), 44100, subtype="PCM_16")

    def flac(name, bits=32):
        return verbatim_flac(tmp / name, extreme_samples(bits, 2), bits, rate=44100)

    def diagnose(src, out=wav, stderr=""):
        return dc._flac_decode_diagnosis(src, out, stderr)

    for bits in (12, 20, 32):
        reasons, problem, _ = diagnose(flac(f"ok{bits}.flac", bits))
        check(f"{bits}-bit: no warnings", not problem and not reasons)

    good = flac("good.flac")
    dc._record_decode_warning(1, good, wav, "")
    check("32-bit: no SOURCE_INFO for the task", not dc._get_source_info_warning(1))

    reasons, problem, _ = diagnose(good, short)
    check("32-bit: frame count is compared", not problem and len(reasons) == 1
          and "frame count" in reasons[0])

    tagged = flac("tagged.flac")
    tagged.write_bytes(tagged.read_bytes() + b"TAG" + b" " * 125)
    reasons, problem, info = diagnose(tagged, stderr="\n".join(dc._FFMPEG_TRAILING_ID3V1_STDERR))
    check("32-bit: trailing ID3v1 is information", not problem and not reasons and bool(info))

    unknown = flac("unknown.flac")
    set_total(unknown, 0)
    reasons, problem, _ = diagnose(unknown, short)
    check("unknown total: no warning, no invented frame count", not problem and not reasons)

    broken = flac("broken.flac")
    raw = bytearray(broken.read_bytes())
    raw[4] &= 0x7F  # STREAMINFO no longer marked as the last block
    broken.write_bytes(raw)
    set_total(broken, 0)
    check("broken metadata chain still warns", diagnose(broken)[1])

    overrun = flac("overrun.flac")
    raw = bytearray(overrun.read_bytes())
    raw[4] &= 0x7F
    raw[42:42] = b"\x81\xff\xff\xff"  # PADDING longer than the file
    overrun.write_bytes(raw)
    check("overlong metadata block still warns", diagnose(overrun)[1])

    junk = tmp / "junk.flac"
    junk.write_bytes(b"not a flac file")
    check("unreadable STREAMINFO still warns", diagnose(junk)[1])

    # libsndfile answers "unimplemented" here, so only our own chain check can object.
    def edited(name, edit):
        path = flac(name)
        raw = bytearray(path.read_bytes())
        edit(raw)
        path.write_bytes(raw)
        return path

    def type_127(raw):
        raw[4] = 0x00
        raw[42:42] = b"\xff\x00\x00\x00"

    def second_streaminfo(raw):
        raw[4] = 0x00
        raw[42:42] = b"\x80" + raw[5:42]

    check("block type 127 warns", diagnose(edited("t127.flac", type_127))[1])
    check("second STREAMINFO warns", diagnose(edited("twice.flac", second_streaminfo))[1])

    # Simulated libsndfile failures for the source file only.
    real_info = sf.info

    def diagnose_failing(src, error):
        def failing(path, *a, **k):
            if str(path).endswith(".flac"):
                raise error
            return real_info(path, *a, **k)

        sf.info = failing
        try:
            return diagnose(src)
        finally:
            sf.info = real_info

    for label, error in (("another libsndfile error", sf.LibsndfileError(161)),
                         ("a system error", OSError("read failed"))):
        check(f"32-bit: {label} still warns", diagnose_failing(good, error)[1])
    for bits in (8, 16, 24):
        check(f"{bits}-bit: 'unimplemented' still warns",
              diagnose_failing(flac(f"fail{bits}.flac", bits), sf.LibsndfileError(18))[1])

print("ALL PASS" if not failed else f"{len(failed)} FAILED")
sys.exit(1 if failed else 0)
