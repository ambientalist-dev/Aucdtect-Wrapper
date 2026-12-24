#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
# -*- coding: utf-8 -*-
"""Regression test for FA re-planning after an underestimated FFprobe length.

Run from the build-package root:
    python tests/test_fa_abandoned_replan.py

The synthetic stream is 50,000 stereo frames while the mocked FFprobe estimate
is 20,000 frames. The first pass must abandon FFT work after crossing its
threshold, drain to EOF, and plan the second pass from all 50,000 decoded frames.
"""
from __future__ import annotations

import importlib.util
import pathlib
import sys
import types

import numpy as np


def load_aw(source_path: pathlib.Path):
    spec = importlib.util.spec_from_file_location("aw_abandoned_replan_test", source_path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"cannot load AW source: {source_path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def main() -> int:
    package_root = pathlib.Path(__file__).resolve().parents[1]
    aw = load_aw(package_root / "AW.py")
    # Keep the synthetic test from creating an application AW_debug.log.
    aw.logger.disabled = True
    # AW.py put the package root on sys.path, so this is the module it uses.
    import aw_frequency

    estimated_frames = 20_000
    actual_frames = 50_000
    fft_size = 1024
    block_sizes = (16_384, 16_384, 16_384, 848)

    # Deterministic, non-silent stereo signal split into normal FA block sizes.
    blocks = []
    offset = 0
    for count in block_sizes:
        sample_index = np.arange(offset, offset + count, dtype=np.float32)
        block = np.empty((count, 2), dtype=np.float32)
        block[:, 0] = np.sin(sample_index * np.float32(0.013))
        block[:, 1] = np.cos(sample_index * np.float32(0.017))
        blocks.append(block)
        offset += count

    if offset != actual_frames:
        raise AssertionError(f"fixture length mismatch: {offset} != {actual_frames}")

    tolerance = aw._frequency_length_tolerance(estimated_frames)
    abandon_threshold = estimated_frames + tolerance
    if not (block_sizes[0] <= abandon_threshold < block_sizes[0] + block_sizes[1]):
        raise AssertionError("fixture no longer crosses the abandon threshold in block 2")

    # _calculate_frequency_spectrum only needs these three probe fields.
    aw._probe_audio_info = lambda *args, **kwargs: types.SimpleNamespace(
        sample_rate=44_100,
        total_frames=estimated_frames,
        channels=2,
    )

    stream_calls = 0

    def fake_stereo_stream(*args, **kwargs):
        nonlocal stream_calls
        stream_calls += 1
        for block in blocks:
            yield block.copy()

    aw._ffmpeg_stream_stereo_f32 = fake_stereo_stream

    planned_lengths = []
    original_planner = aw_frequency._plan_frequency_starts

    def recording_planner(total_frames: int, selected_fft_size: int):
        planned_lengths.append(int(total_frames))
        return original_planner(total_frames, selected_fft_size)

    aw_frequency._plan_frequency_starts = recording_planner

    sample_path = pathlib.Path("synthetic_underreported_probe_fixture.wav")
    sample_rate, processed_windows, left_dbfs, right_dbfs = aw._calculate_frequency_spectrum(
        sample_path, fft_size,
    )

    expected_plans = [estimated_frames, actual_frames]
    if planned_lengths != expected_plans:
        raise AssertionError(
            f"expected first/second plans {expected_plans}, got {planned_lengths}; "
            "the abandoned pass may not have drained to EOF"
        )
    if stream_calls != 2:
        raise AssertionError(f"expected two decode passes, got {stream_calls}")
    if sample_rate != 44_100 or processed_windows <= 0:
        raise AssertionError("second-pass analysis did not produce valid windows")
    expected_bins = fft_size // 2 + 1
    if len(left_dbfs) != expected_bins or len(right_dbfs) != expected_bins:
        raise AssertionError("unexpected FA output bin count")
    if not (np.isfinite(left_dbfs).all() and np.isfinite(right_dbfs).all()):
        raise AssertionError("FA output contains non-finite values")

    print("PASS: abandoned pass drained to EOF (50,000 frames).")
    print("PASS: second FFT plan used the full decoded length, not the partial count.")
    print(f"PASS: second pass produced {processed_windows} windows at FFT={fft_size}.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
