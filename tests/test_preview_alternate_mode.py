#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Regression tests for the optional alternate-mode preview frame (AWSP type 14).

Run from the build-package root:
    python tests/test_preview_alternate_mode.py
"""
from __future__ import annotations

import pathlib
import struct
import sys
import types

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
import aw_preview  # noqa: E402

aw_preview.logger.disabled = True
WIDTH, HEIGHT = 4, 3


def make_session(average: bool, fail: bool = False):
    sent = []

    def stored_db():
        if fail:
            raise OSError("disk")
        return "alternate"

    initial = "mean" if average else "max"
    session = types.SimpleNamespace(
        preview_store=types.SimpleNamespace(available=True),
        render=types.SimpleNamespace(row_map=None, final_col_map=None,
                                     plot_rect={"width": WIDTH, "height": HEIGHT}),
        accumulator=None, sequence=7, average_mode_enabled=average,
        initial_reduction=initial, active_reduction=initial, stored_db=stored_db,
        send=lambda kind, payload: sent.append((kind, payload)),
    )
    return session, sent


def run(session, pixel_count: int) -> None:
    original = aw_preview._preview_make_frame_pixels
    aw_preview._preview_make_frame_pixels = lambda *a, **k: (WIDTH, bytes(pixel_count))
    try:
        aw_preview._preview_send_alternate_mode(session)
    finally:
        aw_preview._preview_make_frame_pixels = original


for average in (False, True):
    session, sent = make_session(average)
    run(session, WIDTH * HEIGHT)
    kind, payload = sent[0]
    assert kind == 14
    assert struct.unpack("<IBBHI", payload[:12]) == (7, 100, 1, int(not average), WIDTH)
    assert len(payload) == 12 + WIDTH * HEIGHT
    assert session.sequence == 8
    assert session.active_reduction == session.initial_reduction

# A failure of this optional step sends nothing and leaves the session usable.
for fail, pixel_count in ((True, WIDTH * HEIGHT), (False, 1)):
    session, sent = make_session(False, fail)
    run(session, pixel_count)
    assert not sent and session.sequence == 7 and session.active_reduction == "max"

print("PASS preview alternate mode")
