#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
# -*- coding: utf-8 -*-
"""Regression tests for bit-exact FLAC STREAMINFO MD5 classification.

Run from the repository root:
    python tests/test_flac_streaminfo_md5_info.py
"""
from __future__ import annotations

import importlib.util
import pathlib
import sys
import tempfile

import numpy as np
import soundfile as sf

PACKAGE_ROOT = pathlib.Path(__file__).resolve().parents[1]
RATE = 44100
OPAQUE_TAIL = bytes.fromhex(
    "F0 00 FF 0F 47 40 38 40 48 46 3C 36 23 23 25 2A "
    "55 57 69 42 24 61 3D 28 67 2B 0E 55 FF F0"
)

spec = importlib.util.spec_from_file_location("aw_flac_md5_test", PACKAGE_ROOT / "AW.py")
aw = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = aw
spec.loader.exec_module(aw)
aw.logger.disabled = True

from aw_config import _FFMPEG_TRAILING_ID3V1_STDERR, _FLAC_PCM_MD5_INFO  # noqa: E402

KNOWN_STDERR = "\n".join(_FFMPEG_TRAILING_ID3V1_STDERR)
failures = []


def check(name: str, condition: bool, detail: str = "") -> None:
    print(("PASS " if condition else "FAIL ") + name + (" " + detail if detail and not condition else ""))
    if not condition:
        failures.append(name)


def make_case(
    root: pathlib.Path,
    name: str,
    *,
    rate: int = RATE,
    subtype: str = "PCM_16",
    frames: int | None = None,
):
    frames = frames if frames is not None else rate * 3
    channels = 2
    values = (np.arange(frames * channels, dtype=np.int64) * 17 % 60001 - 30000)
    samples = values.astype(np.int16).reshape(frames, channels)
    src = root / f"{name}.flac"
    wav = root / f"{name}.wav"
    sf.write(str(src), samples, rate, format="FLAC", subtype=subtype)

    # Recreate the exact PCM for the supported case. Other cases only need a
    # WAV with the expected post-resample frame count to reach the MD5 gate.
    expected_frames = (frames * RATE + rate // 2) // rate
    if rate == RATE and subtype == "PCM_16":
        output = samples
    else:
        output = np.zeros((expected_frames, channels), dtype=np.int16)
    sf.write(str(wav), output, RATE, format="WAV", subtype="PCM_16")
    src.write_bytes(src.read_bytes() + OPAQUE_TAIL)
    return src, wav, samples


def diagnose(src: pathlib.Path, wav: pathlib.Path, stderr: str = KNOWN_STDERR):
    return aw._flac_decode_diagnosis(src, wav, stderr)


def corrupt_first_pcm_sample(wav: pathlib.Path) -> None:
    data = bytearray(wav.read_bytes())
    chunk = data.find(b"data")
    if chunk < 0:
        raise AssertionError("WAV data chunk not found")
    data[chunk + 8] ^= 0x01
    wav.write_bytes(data)


def part1(root: pathlib.Path) -> None:
    src, wav, _samples = make_case(root, "valid")
    reasons, problem, info = diagnose(src, wav)
    check(
        "opaque tail + exact 16/44.1 stereo PCM MD5: INFO",
        not reasons and not problem and info == _FLAC_PCM_MD5_INFO,
        f"reasons={reasons!r}, metadata_problem={problem}, info={info!r}",
    )

    src_corrupt, wav_corrupt, _ = make_case(root, "corrupt_pcm")
    corrupt_first_pcm_sample(wav_corrupt)
    reasons, _problem, info = diagnose(src_corrupt, wav_corrupt)
    check("one altered PCM bit with matching frame count: WARNING", bool(reasons) and not info, repr(reasons))

    src_short, wav_short, _ = make_case(root, "short_pcm")
    short_info = sf.info(str(src_short))
    expected = aw._expected_resampled_frames(short_info.frames, short_info.samplerate)
    sf.write(str(wav_short), np.zeros((expected - 1, 2), dtype=np.int16), RATE,
             format="WAV", subtype="PCM_16")
    reasons, _problem, info = diagnose(src_short, wav_short)
    check("one missing WAV sample frame (within old tolerance): WARNING", bool(reasons) and not info,
          repr(reasons))

    src_24, wav_24, _ = make_case(root, "source_24bit", subtype="PCM_24")
    reasons, _problem, info = diagnose(src_24, wav_24)
    check("24-bit source is not hashed after conversion to 16-bit: WARNING", bool(reasons) and not info,
          repr(reasons))

    src_48k, wav_48k, _ = make_case(root, "source_48k", rate=48000)
    reasons, _problem, info = diagnose(src_48k, wav_48k)
    check("48 kHz source is not hashed after resampling: WARNING", bool(reasons) and not info,
          repr(reasons))

    src_zero_md5, wav_zero_md5, _ = make_case(root, "zero_md5")
    raw = bytearray(src_zero_md5.read_bytes())
    raw[26:42] = bytes(16)  # STREAMINFO MD5 field
    src_zero_md5.write_bytes(raw)
    reasons, _problem, info = diagnose(src_zero_md5, wav_zero_md5)
    check("zero STREAMINFO MD5: WARNING", bool(reasons) and not info, repr(reasons))

    src_unknown, wav_unknown, _ = make_case(root, "unknown_total")
    raw = bytearray(src_unknown.read_bytes())
    packed = int.from_bytes(raw[18:26], "big")
    raw[18:26] = (packed & ~0xFFFFFFFFF).to_bytes(8, "big")  # total_samples = 0
    src_unknown.write_bytes(raw)
    reasons, _problem, info = diagnose(src_unknown, wav_unknown)
    check("STREAMINFO total_samples=0: WARNING", bool(reasons) and not info, repr(reasons))

    reasons, _problem, info = diagnose(
        src, wav, KNOWN_STDERR + "\n[flac] CRC error at PTS 123456"
    )
    check("additional FFmpeg diagnostic prevents MD5 INFO", bool(reasons) and not info, repr(reasons))

    reasons, _problem, info = diagnose(src, wav, "[flac] invalid sync code")
    check("unknown / incomplete diagnostic sequence remains WARNING", bool(reasons) and not info,
          repr(reasons))


def main() -> int:
    with tempfile.TemporaryDirectory() as directory:
        part1(pathlib.Path(directory))
    print("ALL PASS" if not failures else "FAILED: " + ", ".join(failures))
    return 0 if not failures else 1


if __name__ == "__main__":
    raise SystemExit(main())
