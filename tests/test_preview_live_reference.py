#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Live Preview frames must not normalise to a near-silent start.

Run from the package root:
    python tests/test_preview_live_reference.py
"""
import os
import sys
import types

import numpy as np

aw_path = os.path.abspath(sys.argv[1] if len(sys.argv) > 1 else "AW.py")
sys.argv = [aw_path, "--spectro-preview", "x"]
mod = types.ModuleType("aw_t")
mod.__file__ = aw_path
sys.modules["aw_t"] = mod
exec(compile(open(aw_path, encoding="utf-8").read(), aw_path, "exec"), mod.__dict__)

SR = 96_000
CHUNK = mod.PREVIEW_CHUNK_SAMPLES
rng = np.random.default_rng(1)
quiet = rng.normal(0, 1e-7, SR * 2).astype(np.float32)          # 24-bit noise floor
t = np.arange(SR * 6) / SR
loud = (0.9 * np.sin(2 * np.pi * 440 * t) + 0.1 * np.sin(2 * np.pi * 3000 * t)
        + rng.normal(0, 1e-6, t.size)).astype(np.float32)
total = (quiet.size + loud.size - mod.FFT_N) // mod.HOP + 1
floor = mod.PREVIEW_LIVE_REFERENCE_FLOOR

# The floor is -4 dB re a full-scale sine and must sit below a loud track's real maximum.
assert abs(20 * np.log10(floor / (mod.FFT_N / 4.0)) - mod.PREVIEW_LIVE_REFERENCE_FLOOR_DB) < 1e-6


def feed(acc, y):
    for i in range(0, y.size, CHUNK):
        acc.feed(y[i:i + CHUNK])


for reduction in ("max", "mean"):
    # 1. A quiet start must stay dark in live frames (it used to be drawn at ~0 dB).
    acc = mod.SpectrogramAccumulator(total, total, reduction=reduction)
    feed(acc, quiet[:2 * CHUNK])
    old_live = acc.snapshot_db()
    new_live = acc.snapshot_db(reference_floor=floor)
    ultra = slice(int((mod.FFT_N // 2 + 1) * 0.6), None)
    assert old_live[ultra].mean() > -20.0, (reduction, "premise: old live frame is bright")
    assert new_live.max() <= mod.CLIP_DB_MIN + 1e-3, (reduction, new_live.max())

    # 2. Once the track is loud, live == final, and the final frame ignores the floor.
    acc = mod.SpectrogramAccumulator(total, total, reduction=reduction)
    feed(acc, quiet)
    feed(acc, loud)
    final = acc.snapshot_db()
    assert np.array_equal(final, acc.snapshot_db(reference_floor=0.0)), reduction
    assert np.allclose(final, acc.snapshot_db(reference_floor=floor), atol=1e-3), reduction

# 3. _preview_make_frame_pixels: live frames use the floor, the final frame never does.
acc = mod.SpectrogramAccumulator(total, total)
feed(acc, quiet[:2 * CHUNK])
rows = np.arange(mod.FFT_N // 2 + 1)
cols = np.arange(acc.max_filled_target + 1)
_, live_px = mod._preview_make_frame_pixels(acc, rows, cols, mod.CLIP_DB_MIN, final=False)
_, final_px = mod._preview_make_frame_pixels(acc, rows, cols, mod.CLIP_DB_MIN, final=True)
assert len(set(live_px)) == 1, "live frame of a silent start should be one flat level"
assert len(set(final_px)) > 1, "final frame must keep normalising to the real maximum"
print("OK")
