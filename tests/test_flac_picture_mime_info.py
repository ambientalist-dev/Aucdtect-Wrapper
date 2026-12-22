#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
# -*- coding: utf-8 -*-
"""Regression tests for FFmpeg's benign diagnostic on FLAC PICTURE blocks with empty MIME."""
from __future__ import annotations

import importlib.util
import pathlib
import shutil
import sys
import tempfile

import numpy as np
import soundfile as sf

PACKAGE_ROOT = pathlib.Path(__file__).resolve().parents[1]
RATE = 44100
FRAMES = RATE * 2
PICTURE_WARNING = "[in#0] Could not read mimetype from an attached picture"
failures = []


def check(name: str, condition: bool, detail: str = "") -> None:
    print(("PASS " if condition else "FAIL ") + name + ((" " + detail) if detail and not condition else ""))
    if not condition:
        failures.append(name)


def load_aw():
    source = PACKAGE_ROOT / "AW.py"
    spec = importlib.util.spec_from_file_location("aw_flac_picture_mime_test", source)
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    module.logger.disabled = True
    return module


def signal(frames: int) -> np.ndarray:
    t = np.arange(frames, dtype=np.float64) / RATE
    return np.stack((
        0.3 * np.sin(2 * np.pi * 440 * t),
        0.3 * np.sin(2 * np.pi * 660 * t),
    ), axis=1).astype("float32")


def make_base_flac(path: pathlib.Path) -> None:
    sf.write(str(path), signal(FRAMES), RATE, format="FLAC", subtype="PCM_16")


def make_wav(path: pathlib.Path, frames: int) -> None:
    sf.write(str(path), signal(frames), RATE, format="WAV", subtype="PCM_16")


def picture_metadata_block(mime: bytes) -> bytes:
    # Metadata parsing is under test here, not JPEG decoding.
    image = b"\xff\xd8\xff\xd9"
    payload = (
        (3).to_bytes(4, "big")  # front cover
        + len(mime).to_bytes(4, "big")
        + mime
        + (0).to_bytes(4, "big")  # empty description
        + (0).to_bytes(4, "big") * 4  # width, height, depth, indexed colors
        + len(image).to_bytes(4, "big")
        + image
    )
    return bytes([0x80 | 6]) + len(payload).to_bytes(3, "big") + payload


def add_picture_block(path: pathlib.Path, mime: bytes) -> None:
    raw = bytearray(path.read_bytes())
    if raw[:4] != b"fLaC":
        raise RuntimeError("Not a native FLAC stream")
    cursor = 4
    while True:
        header = raw[cursor:cursor + 4]
        if len(header) != 4:
            raise RuntimeError("Truncated FLAC metadata chain")
        is_last = bool(header[0] & 0x80)
        block_length = int.from_bytes(header[1:4], "big")
        block_end = cursor + 4 + block_length
        if is_last:
            raw[cursor] &= 0x7F
            audio_start = block_end
            break
        cursor = block_end
    raw = raw[:audio_start] + picture_metadata_block(mime) + raw[audio_start:]
    path.write_bytes(raw)


def find_ffmpeg():
    for base in (PACKAGE_ROOT / "tools", PACKAGE_ROOT):
        ffmpeg, ffprobe = base / "ffmpeg.exe", base / "ffprobe.exe"
        if ffmpeg.is_file() and ffprobe.is_file():
            return ffmpeg, ffprobe
    ffmpeg, ffprobe = shutil.which("ffmpeg"), shutil.which("ffprobe")
    return (pathlib.Path(ffmpeg), pathlib.Path(ffprobe)) if ffmpeg and ffprobe else None


def main() -> int:
    with tempfile.TemporaryDirectory() as directory:
        root = pathlib.Path(directory)
        aw = load_aw()
        base = root / "base.flac"
        good_wav = root / "good.wav"
        short_wav = root / "short.wav"
        make_base_flac(base)
        make_wav(good_wav, FRAMES)
        make_wav(short_wav, FRAMES - 5000)

        missing_mime = root / "missing_mime.flac"
        valid_mime = root / "valid_mime.flac"
        shutil.copy2(base, missing_mime)
        shutil.copy2(base, valid_mime)
        add_picture_block(missing_mime, b"")
        add_picture_block(valid_mime, b"image/jpeg")

        check("1 valid PICTURE block with empty MIME is detected",
              aw._has_flac_picture_without_mime(missing_mime))
        check("2 valid PICTURE block with image/jpeg is not misclassified",
              not aw._has_flac_picture_without_mime(valid_mime))

        reasons, source_problem, info = aw._flac_decode_diagnosis(
            missing_mime, good_wav, PICTURE_WARNING
        )
        check("3 empty MIME + sole FFmpeg picture diagnostic + matching frames is INFO",
              reasons == [] and info.startswith("FLAC contains an attached picture")
              and not source_problem, repr((reasons, info, source_problem)))
        check("3b INFO does not imply unreliable auCDtect results",
              "unreliable" not in info.lower() and "may be" not in info.lower())
        rows = aw._wrap_track_message(info, aw.MSG_INFO)
        check("3c INFO uses the report INFO row, not the warning glyph",
              bool(rows) and rows[0].startswith("    INFO: "))

        reasons2, _, info2 = aw._flac_decode_diagnosis(
            missing_mime, good_wav,
            "[flac @ 000001f3c9a1b2c0] Could not read mimetype from an attached picture.\n",
        )
        check("4 decoder-style FFmpeg prefix is normalized and accepted",
              reasons2 == [] and info2 == info, repr((reasons2, info2)))

        reasons, _, info = aw._flac_decode_diagnosis(
            missing_mime, short_wav, PICTURE_WARNING
        )
        check("5 frame-count mismatch keeps the diagnostic as WARNING",
              info == "" and bool(reasons) and any("frame count differs" in x for x in reasons),
              repr(reasons))

        reasons, _, info = aw._flac_decode_diagnosis(
            valid_mime, good_wav, PICTURE_WARNING
        )
        check("6 FFmpeg message without a matching empty-MIME PICTURE stays WARNING",
              info == "" and bool(reasons), repr(reasons))

        reasons, _, info = aw._flac_decode_diagnosis(
            missing_mime, good_wav, PICTURE_WARNING + "\n[flac] CRC error",
        )
        check("7 an additional FFmpeg diagnostic prevents INFO classification",
              info == "" and bool(reasons), repr(reasons))

        malformed = root / "bad_picture_length.flac"
        shutil.copy2(missing_mime, malformed)
        data = bytearray(malformed.read_bytes())
        pos = 4
        while True:
            header = data[pos:pos + 4]
            block_length = int.from_bytes(header[1:4], "big")
            block_type = header[0] & 0x7F
            if block_type == 6:
                data_length_offset = pos + 4 + 4 + 4 + 4 + 16
                current_length = int.from_bytes(
                    data[data_length_offset:data_length_offset + 4], "big"
                )
                data[data_length_offset:data_length_offset + 4] = (
                    current_length + 1
                ).to_bytes(4, "big")
                break
            pos += 4 + block_length
            if header[0] & 0x80:
                raise RuntimeError("PICTURE block not found")
        malformed.write_bytes(data)
        check("8 PICTURE with inconsistent image-data length is not accepted",
              not aw._has_flac_picture_without_mime(malformed))

        tools = find_ffmpeg()
        if tools is None:
            print("SKIP E2E: FFmpeg/FFprobe not found")
        else:
            aw.FFMPEG_CMD = str(tools[0])
            aw.FFPROBE_CMD = str(tools[1])
            source = root / "ffmpeg_empty_mime.flac"
            shutil.copy2(base, source)
            add_picture_block(source, b"")
            destination = root / "ffmpeg_empty_mime.wav"
            ok = aw.create_temp_wav(source, destination, task_id=987)
            warning = aw._get_decode_warning(987)
            info = aw._get_decode_info(987)
            check("E1 real FFmpeg converts FLAC with the malformed picture",
                  ok and destination.is_file(), repr((ok, warning, info)))
            check("E2 real FFmpeg picture diagnostic is INFO, not WARNING",
                  warning == [] and info.startswith("FLAC contains an attached picture"),
                  repr((warning, info)))
            if destination.is_file():
                check("E3 real FFmpeg output has the full source frame count",
                      int(sf.info(str(destination)).frames) == int(sf.info(str(source)).frames))

    print("ALL PASS" if not failures else "FAILED: " + ", ".join(failures))
    return 0 if not failures else 1


if __name__ == "__main__":
    raise SystemExit(main())
