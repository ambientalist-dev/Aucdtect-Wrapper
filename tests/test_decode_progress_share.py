#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
# -*- coding: utf-8 -*-
"""Regression test for the duration-dependent decode share of the progress bar.

Run from the build-package root:
    python tests/test_decode_progress_share.py

Short tracks decode almost instantly, so they must not hand a quarter of the
bar to the decode step; long tracks keep the full share.
"""
from __future__ import annotations

import importlib.util
import pathlib
import sys


def load_aw(source_path: pathlib.Path):
    spec = importlib.util.spec_from_file_location("aw_decode_share_test", source_path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"cannot load AW source: {source_path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def main() -> int:
    root = pathlib.Path(__file__).resolve().parents[1]
    aw = load_aw(root / "AW.py")
    aw.logger.disabled = True
    f = aw.decode_progress_share

    assert f(0.0) == aw.DECODE_PROGRESS_SHARE, "unknown length keeps the maximum"
    assert f(float("nan")) == aw.DECODE_PROGRESS_SHARE
    assert f(None) == aw.DECODE_PROGRESS_SHARE
    assert f(-5) == aw.DECODE_PROGRESS_SHARE
    assert f(30) == aw.DECODE_PROGRESS_SHARE_MIN, "very short track: minimum"
    assert f(aw.DECODE_SHARE_SHORT_S) == aw.DECODE_PROGRESS_SHARE_MIN
    assert f(aw.DECODE_SHARE_LONG_S) == aw.DECODE_PROGRESS_SHARE
    assert f(7200) == aw.DECODE_PROGRESS_SHARE, "hour-long track: maximum"
    assert aw.DECODE_PROGRESS_SHARE_MIN < f(300) < 12, "typical 5-minute track stays small"

    prev = 0
    for d in range(0, 4000, 25):
        v = f(d) if d > 0 else aw.DECODE_PROGRESS_SHARE
        if d > 0:
            assert v >= prev, f"share must not shrink as length grows ({d}s)"
            prev = v
        assert 1 <= v <= aw.DECODE_PROGRESS_SHARE
    # Cheap-to-decode formats hand far less of the bar to the decode step.
    for d in (0.0, 30, 300, 1800, 7200):
        assert f(d, ".flac") < f(d, ".ape"), f"FLAC share must be below APE ({d}s)"
        assert f(d, ".ape") == f(d), "APE keeps the default range"
    assert f(1800, ".FLAC") == aw.DECODE_PROGRESS_SHARE_FAST, "suffix is case-insensitive"
    assert f(30, ".flac") == aw.DECODE_PROGRESS_SHARE_FAST_MIN
    print("decode progress share: OK")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
