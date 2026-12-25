#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
# -*- coding: utf-8 -*-
"""Regression test for the FLAC trailing-ID3v1 information level (NORMAL / INFO / WARNING).

Run from the build-package root (needs numpy, soundfile, matplotlib, wcwidth):
    python tests/test_flac_id3v1_info.py

Part 1 feeds _flac_decode_diagnosis() synthetic FLAC files and FFmpeg stderr text (the four lines
recorded from six real files, with the unstable "@ 0x..." addresses in them). The exact known
diagnostic can become INFO when either a trailing ID3v1 tag is structurally confirmed after the
last complete frame, or the unchanged 16-bit / 44.1 kHz / stereo PCM in the temporary WAV matches
the non-zero MD5 in STREAMINFO. Unknown diagnostics, transformed or incomplete PCM, and checksum
mismatches must remain WARNING.

Part 2 (needs ffmpeg.exe/ffprobe.exe in tools\\ beside AW.py, or ffmpeg on PATH) runs the real
conversion on synthetic FLAC files. A foreign tail may be INFO when FFmpeg emits the exact known
diagnostic and the converted PCM matches STREAMINFO MD5; if FFmpeg words its diagnostics
differently, the conservative result is WARNING. INFO and WARNING must never be reported together.
"""
from __future__ import annotations

import importlib.util
import pathlib
import shutil
import struct
import sys
import tempfile

import numpy as np
import soundfile as sf

PACKAGE_ROOT = pathlib.Path(__file__).resolve().parents[1]
RATE = 44100
FRAMES = 3 * RATE

KNOWN_STDERR = (
    "[flac @ 000001f3c9a1b2c0] invalid sync code\n"
    "[flac @ 000001f3c9a1b2c0] invalid frame header\n"
    "[flac @ 000001f3c9a1b2c0] decode_frame() failed\n"
    "[aist#0:0/flac @ 000001f3c9a1b480] [dec:flac @ 000001f3c9a1b6c0] Decoding error: "
    "Invalid data found when processing input\n"
)

ID3V1 = (b"TAG" + b"Title".ljust(30, b"\0") + b"Artist".ljust(30, b"\0") + b"Album".ljust(30, b"\0")
         + b"2026" + b"Comment".ljust(28, b"\0") + b"\0\1" + b"\x11")
assert len(ID3V1) == 128

failures = []


def check(name: str, condition: bool, detail: str = "") -> None:
    print(("PASS " if condition else "FAIL ") + name + (" " + detail if detail and not condition else ""))
    if not condition:
        failures.append(name)


def load_aw(source: pathlib.Path):
    spec = importlib.util.spec_from_file_location("aw_id3v1_test", source)
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    module.logger.disabled = True
    return module


def sine(frames: int) -> np.ndarray:
    t = np.arange(frames) / RATE
    return np.stack((0.3 * np.sin(2 * np.pi * 440 * t), 0.3 * np.sin(2 * np.pi * 660 * t)), axis=1).astype("float32")


def pcm_s16(frames: int) -> np.ndarray:
    """Create one deterministic integer PCM array shared by FLAC and WAV fixtures."""
    return np.rint(sine(frames) * 32768.0).clip(-32768, 32767).astype(np.int16)


def make_flac(path: pathlib.Path, tail: bytes = b"", unknown_total: bool = False) -> None:
    sf.write(str(path), pcm_s16(FRAMES), RATE, format="FLAC", subtype="PCM_16")
    data = bytearray(path.read_bytes())
    if unknown_total:
        # STREAMINFO total samples (36 bits) = 0, as a streamed encoder leaves it.
        value = struct.unpack(">Q", bytes(data[18:26]))[0] & ~0xFFFFFFFFF
        data[18:26] = struct.pack(">Q", value)
    path.write_bytes(bytes(data) + tail)


def make_wav(path: pathlib.Path, frames: int) -> None:
    sf.write(str(path), pcm_s16(frames), RATE, format="WAV", subtype="PCM_16")


def corrupt_first_pcm_sample(path: pathlib.Path) -> None:
    data = bytearray(path.read_bytes())
    chunk = data.find(b"data")
    if chunk < 0:
        raise AssertionError("WAV data chunk not found")
    data[chunk + 8] ^= 0x01
    path.write_bytes(data)


def part1(aw, root: pathlib.Path) -> None:
    wav_ok = root / "ok.wav"
    make_wav(wav_ok, FRAMES)
    wav_short = root / "short.wav"
    make_wav(wav_short, FRAMES - 5000)
    wav_off_by_one = root / "off1.wav"
    make_wav(wav_off_by_one, FRAMES - 1)

    clean = root / "clean.flac"; make_flac(clean)
    tagged = root / "tagged.flac"; make_flac(tagged, ID3V1)
    garbage = root / "garbage.flac"; make_flac(garbage, b"\x00\x11\x22\x33" * 40)
    unknown_total = root / "unknown_total.flac"; make_flac(unknown_total, ID3V1, unknown_total=True)

    def diag(src, wav, stderr):
        return aw._flac_decode_diagnosis(src, wav, stderr)

    reasons, problem, info = diag(clean, wav_ok, "")
    check("1 clean FLAC, no stderr: no reasons, no info", reasons == [] and info == "" and not problem,
          f"{reasons!r} {info!r}")

    reasons, problem, info = diag(tagged, wav_ok, KNOWN_STDERR)
    check("2 ID3v1 + the known stderr + matching frames: INFO, no warning",
          reasons == [] and info.startswith("FLAC contains a trailing ID3v1 tag") and not problem,
          f"{reasons!r} {info!r}")
    check("2b the information text does not talk about unreliable results",
          "unreliable" not in info.lower() and "may be" not in info.lower())

    reasons, _, info = diag(tagged, wav_off_by_one, KNOWN_STDERR)
    check("2c a frame count one frame off (within the tolerance) is still INFO", reasons == [] and info != "")

    reasons, _, info = diag(tagged, wav_short, KNOWN_STDERR)
    check("3 same file, frame count differs: WARNING (decoding error and frame count), no info",
          info == "" and len(reasons) == 2 and reasons[0].startswith("FFmpeg reported a decoding error")
          and "frame count differs" in reasons[1], f"{reasons!r}")

    reasons, _, info = diag(tagged, wav_ok, KNOWN_STDERR + "[flac @ 000001f3c9a1b2c0] CRC error at PTS 123456\n")
    check("4 ID3v1 + the known lines + an extra CRC-style line: WARNING", info == "" and len(reasons) == 1, f"{reasons!r}")

    reasons, _, info = diag(tagged, wav_ok, "[flac @ 000001f3c9a1b2c0] some new diagnostic\n")
    check("5 ID3v1 + an unknown diagnostic: WARNING", info == "" and len(reasons) == 1, f"{reasons!r}")

    reasons, _, info = diag(garbage, wav_ok, KNOWN_STDERR)
    check("6 foreign garbage tail + exact PCM MD5: INFO, no warning",
          reasons == [] and "MD5" in info, f"{reasons!r} {info!r}")

    unknown_frames = int(sf.info(str(unknown_total)).frames)
    check("7a STREAMINFO total-samples=0 is exposed as an unknown-length sentinel",
          unknown_frames in (0, aw._SF_UNKNOWN_FRAMES), str(unknown_frames))
    check("7b zero source frames produce no expected resampled frame count",
          aw._expected_resampled_frames(0, RATE) is None)
    check("7c libsndfile SF_COUNT_MAX sentinel produces no expected resampled frame count",
          aw._expected_resampled_frames(aw._SF_UNKNOWN_FRAMES, RATE) is None)
    check("7d a normal positive source frame count still produces an expected count",
          aw._expected_resampled_frames(FRAMES, RATE) == FRAMES)
    reasons, problem, info = diag(unknown_total, wav_ok, KNOWN_STDERR)
    check("7e STREAMINFO without a sample count: ordinary WARNING only, no false metadata problem",
          info == "" and len(reasons) == 1 and reasons[0].startswith("FFmpeg reported a decoding error")
          and not problem and all(str(aw._SF_UNKNOWN_FRAMES) not in reason for reason in reasons),
          f"{reasons!r} metadata_problem={problem}")

    first_only = "[flac @ 000001f3c9a1b2c0] invalid sync code\n"
    reasons, _, info = diag(tagged, wav_ok, first_only)
    check("8 only the first line (invalid sync code): WARNING, not enough for INFO", info == "" and len(reasons) == 1)

    lines = KNOWN_STDERR.splitlines()
    reordered = "\n".join([lines[1], lines[0]] + lines[2:]) + "\n"
    reasons, _, info = diag(tagged, wav_ok, reordered)
    check("9 the known lines in another order: WARNING", info == "" and len(reasons) == 1)

    reasons, _, info = diag(tagged, wav_ok, KNOWN_STDERR + KNOWN_STDERR)
    check("10 the known block repeated (damage in more than one place): WARNING", info == "" and len(reasons) == 1)

    reasons, _, info = diag(tagged, root / "missing.wav", KNOWN_STDERR)
    check("11 converted WAV unreadable: WARNING", info == "" and len(reasons) == 1)

    reasons, _, _ = aw._flac_decode_warning_reasons(tagged, wav_ok, KNOWN_STDERR)[0], None, None
    check("12 the old _flac_decode_warning_reasons() API reports no warning for the INFO case", reasons == [])

    # Foreign bytes mean the suffix is not classified as ID3v1. Matching PCM MD5 can
    # still prove that the decoded audio is intact, without identifying the suffix.
    junk_tag = root / "junk_then_tag.flac"; make_flac(junk_tag, bytes(range(160)) + ID3V1)
    reasons, _, info = diag(junk_tag, wav_ok, KNOWN_STDERR)
    check("14 foreign bytes + ID3v1: ID3v1 layout rejected, PCM MD5 gives INFO",
          not aw._id3v1_follows_last_flac_frame(junk_tag) and reasons == [] and "MD5" in info,
          f"{reasons!r} {info!r}")

    junk1 = root / "junk1_then_tag.flac"; make_flac(junk1, b"\x00" + ID3V1)
    reasons, _, info = diag(junk1, wav_ok, KNOWN_STDERR)
    check("14b one extra byte before ID3v1: MD5 INFO, not ID3v1 INFO",
          not aw._id3v1_follows_last_flac_frame(junk1) and reasons == [] and "MD5" in info,
          f"{reasons!r} {info!r}")

    junk1x = root / "junk1x_then_tag.flac"; make_flac(junk1x, b"\x5a" + ID3V1)
    reasons, _, info = diag(junk1x, wav_ok, KNOWN_STDERR)
    check("14d one non-zero extra byte before ID3v1: MD5 INFO",
          not aw._id3v1_follows_last_flac_frame(junk1x) and reasons == [] and "MD5" in info,
          f"{reasons!r} {info!r}")

    zeros = root / "zeros_then_tag.flac"; make_flac(zeros, b"\x00" * 512 + ID3V1)
    reasons, _, info = diag(zeros, wav_ok, KNOWN_STDERR)
    check("14e 512 zero bytes before ID3v1: MD5 INFO, not inferred zero-padding",
          not aw._id3v1_follows_last_flac_frame(zeros) and reasons == [] and "MD5" in info,
          f"{reasons!r} {info!r}")

    junk_ff = root / "junk_ffs_then_tag.flac"; make_flac(junk_ff, b"\xff\xf8" * 80 + ID3V1)
    reasons, _, info = diag(junk_ff, wav_ok, KNOWN_STDERR)
    check("14c sync-like foreign bytes + ID3v1: MD5 INFO, not ID3v1 INFO",
          not aw._id3v1_follows_last_flac_frame(junk_ff) and reasons == [] and "MD5" in info,
          f"{reasons!r} {info!r}")

    data = clean.read_bytes()
    cut = root / "cut_then_tag.flac"; cut.write_bytes(data[:-5] + ID3V1)
    wav_cut = root / "wav_cut.wav"; shutil.copyfile(wav_ok, wav_cut); corrupt_first_pcm_sample(wav_cut)
    reasons, _, info = diag(cut, wav_cut, KNOWN_STDERR)
    check("15 truncated last frame with decoded PCM that does not match STREAMINFO: WARNING",
          info == "" and len(reasons) == 1, f"{reasons!r}")

    flipped = bytearray(data); flipped[-40] ^= 0x01
    flip = root / "flipped_then_tag.flac"; flip.write_bytes(bytes(flipped) + ID3V1)
    wav_flip = root / "wav_flip.wav"; shutil.copyfile(wav_ok, wav_flip); corrupt_first_pcm_sample(wav_flip)
    reasons, _, info = diag(flip, wav_flip, KNOWN_STDERR)
    check("15b damaged last frame with changed decoded PCM: WARNING (MD5 mismatch)",
          info == "" and len(reasons) == 1, f"{reasons!r}")

    two_tags = root / "two_tags.flac"; make_flac(two_tags, ID3V1 + ID3V1)
    reasons, _, info = diag(two_tags, wav_ok, KNOWN_STDERR)
    check("15c two ID3v1 tags: MD5 INFO proves PCM but does not identify either tag",
          not aw._id3v1_follows_last_flac_frame(two_tags) and reasons == [] and "MD5" in info,
          f"{reasons!r} {info!r}")

    tiny = root / "tiny.flac"; tiny.write_bytes(ID3V1)
    check("15d file that is just a tag: not recognised", not aw._id3v1_follows_last_flac_frame(tiny))
    check("15e missing file: not recognised", not aw._id3v1_follows_last_flac_frame(root / "nope.flac"))

    # the frame check on other layouts (header codes for rate / channels / depth / block size)
    for rate, channels, frames, name in ((8000, 1, 8000 * 2, "8k mono"), (22050, 2, 22050 * 2, "22.05k"),
                                         (37800, 2, 37800 * 2, "37.8k uncommon rate"), (96000, 2, 96000 * 2, "96k"),
                                         (44100, 2, 4096 + 7, "short, tiny last block"), (44100, 2, 100, "one tiny frame")):
        path = root / f"layout_{rate}_{channels}_{frames}.flac"
        t = np.arange(frames) / rate
        sig = np.stack([0.3 * np.sin(2 * np.pi * (440 + 220 * c) * t) for c in range(channels)], axis=1).astype("float32")
        sf.write(str(path), sig, rate, format="FLAC", subtype="PCM_16")
        plain = path.read_bytes()
        path.write_bytes(plain + ID3V1)
        check(f"16 layout {name}: ID3v1 right after the last frame is recognised", aw._id3v1_follows_last_flac_frame(path))
        path.write_bytes(plain + b"\x00" * 3 + ID3V1)
        check(f"16b layout {name}: 3 foreign bytes before the tag are not", not aw._id3v1_follows_last_flac_frame(path))

    # --- bounded CRC work for trailing-tag diagnostics ---
    import time
    rng = np.random.default_rng(7)
    flac_helpers = sys.modules["aw_flac"]
    original_crc16 = flac_helpers._crc16_flac
    counter = {"bytes": 0, "calls": 0}

    def counting_crc16(data):
        counter["bytes"] += len(data); counter["calls"] += 1
        return original_crc16(data)

    flac_helpers._crc16_flac = counting_crc16
    try:
        for seconds in (5, 15, 30):
            frames = seconds * RATE
            noise = (rng.standard_normal((frames, 2)) * 0.3).clip(-1, 1).astype("float32")
            noisy = root / f"noise_{seconds}.flac"
            sf.write(str(noisy), noise, RATE, format="FLAC", subtype="PCM_16")
            plain = noisy.read_bytes()
            for label, tail, expect in (("junk160", bytes(range(160)) + ID3V1, False), ("clean", ID3V1, None)):
                noisy.write_bytes(plain + tail)
                counter["bytes"] = counter["calls"] = 0
                started = time.perf_counter()
                result = aw._id3v1_follows_last_flac_frame(noisy)
                elapsed = time.perf_counter() - started
                check(f"17 {seconds}s random-PCM FLAC + {label}: CRC-16 work capped ({counter['bytes']} bytes, "
                      f"{counter['calls']} calls, {elapsed:.2f}s)",
                      counter["bytes"] <= flac_helpers._FLAC_CRC_BUDGET and elapsed < 1.0, f"{counter}")
                if expect is False:
                    check(f"17b {seconds}s random-PCM FLAC + junk160: not recognised", result is False)
                else:
                    check(f"17c {seconds}s random-PCM FLAC + ID3v1 right after the last frame: recognised "
                          "(or unproven only when the last byte is 0x00)", result or plain[-1] == 0)
        # adversarial: junk made of valid-looking headers must not blow the cap either
        adversarial = root / "adversarial.flac"
        adversarial.write_bytes(b"fLaC" + b"\xff\xf8\x69\x18\x00\x00" * 200000 + b"\x01" + ID3V1)
        counter["bytes"] = counter["calls"] = 0
        started = time.perf_counter()
        result = aw._id3v1_follows_last_flac_frame(adversarial)
        elapsed = time.perf_counter() - started
        check(f"17d adversarial header-like junk: WARNING within the cap ({counter['bytes']} bytes, {elapsed:.2f}s)",
              result is False and counter["bytes"] <= flac_helpers._FLAC_CRC_BUDGET and elapsed < 1.0, f"{counter}")
    finally:
        flac_helpers._crc16_flac = original_crc16

    info_body = info or aw._FLAC_TRAILING_ID3V1_INFO
    rows = aw._wrap_track_message(info_body, aw.MSG_INFO)
    check("13 the INFO text has its own TXT row prefix ('    INFO: ') without a warning glyph",
          rows and rows[0].startswith("    INFO: ") and not rows[0].startswith("    ! ")
          and all(r.startswith("      ") for r in rows[1:]), repr(rows[:1]))


def find_ffmpeg():
    for base in (PACKAGE_ROOT / "tools", PACKAGE_ROOT):
        ffmpeg, ffprobe = base / "ffmpeg.exe", base / "ffprobe.exe"
        if ffmpeg.is_file() and ffprobe.is_file():
            return ffmpeg, ffprobe
    ffmpeg, ffprobe = shutil.which("ffmpeg"), shutil.which("ffprobe")
    return (pathlib.Path(ffmpeg), pathlib.Path(ffprobe)) if ffmpeg and ffprobe else None


def part2(root: pathlib.Path) -> None:
    tools = find_ffmpeg()
    if tools is None:
        print("SKIP part 2: no ffmpeg/ffprobe found")
        return
    pkg = root / "pkg"
    pkg.mkdir(parents=True)
    shutil.copy2(PACKAGE_ROOT / "AW.py", pkg / "AW.py")
    for module in PACKAGE_ROOT.glob("aw_*.py"):
        shutil.copy2(module, pkg / module.name)
    aw = load_aw(pkg / "AW.py")
    # Keep Chocolatey shims at their original paths.
    # Copying or symlinking them breaks their companion metadata.
    aw.FFMPEG_CMD = str(tools[0])
    aw.FFPROBE_CMD = str(tools[1])

    def convert(name: str, tail: bytes, task_id: int):
        src = root / f"{name}.flac"
        make_flac(src, tail)
        dst = root / f"{name}.wav"
        ok = aw.create_temp_wav(src, dst, task_id=task_id)
        return ok, aw._get_decode_warning(task_id), aw._get_decode_info(task_id)

    ok, warning, info = convert("e2e_clean", b"", 101)
    check("E1 real FFmpeg, clean FLAC: nothing reported", ok and warning == [] and info == "", f"ok={ok}, ffmpeg={aw.FFMPEG_CMD!r}, ffprobe={aw.FFPROBE_CMD!r}, warning={warning!r}, info={info!r}")

    ok, warning, info = convert("e2e_garbage", b"\x00\x11\x22\x33" * 40, 102)
    check("E2 real FFmpeg, opaque tail: never both INFO and WARNING",
          ok and not (info and warning),
          f"ok={ok}, ffmpeg={aw.FFMPEG_CMD!r}, ffprobe={aw.FFPROBE_CMD!r}, warning={warning!r}, info={info!r}")
    print("     -> opaque-tail result:", "INFO" if info else ("WARNING " + "; ".join(warning) if warning else "nothing (FFmpeg emitted no diagnostic)"))

    ok, warning, info = convert("e2e_id3v1", ID3V1, 103)
    check("E3 real FFmpeg, ID3v1 tail: never both INFO and a warning", ok and not (info and warning), f"ok={ok}, ffmpeg={aw.FFMPEG_CMD!r}, ffprobe={aw.FFPROBE_CMD!r}, warning={warning!r}, info={info!r}")
    print("     -> this FFmpeg gives:", "INFO" if info else ("WARNING " + "; ".join(warning) if warning else "nothing (silent)"))

    ok, warning, info = convert("e2e_junk_id3v1", bytes(range(160)) + ID3V1, 104)
    check("E4 real FFmpeg, foreign bytes before ID3v1: never both INFO and WARNING",
          ok and not (info and warning),
          f"ok={ok}, ffmpeg={aw.FFMPEG_CMD!r}, ffprobe={aw.FFPROBE_CMD!r}, warning={warning!r}, info={info!r}")
    print("     -> foreign-bytes-before-ID3v1 result:",
          "INFO" if info else ("WARNING " + "; ".join(warning) if warning else "nothing (FFmpeg emitted no diagnostic)"))


def main() -> int:
    with tempfile.TemporaryDirectory() as directory:
        root = pathlib.Path(directory)
        aw = load_aw(PACKAGE_ROOT / "AW.py")
        part1(aw, root)
        part2(root)
    print("ALL PASS" if not failures else "FAILED: " + ", ".join(failures))
    return 0 if not failures else 1


if __name__ == "__main__":
    raise SystemExit(main())
