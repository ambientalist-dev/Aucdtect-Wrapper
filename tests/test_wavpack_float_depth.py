#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Float WavPack is labelled as float; nothing else takes float from sample_fmt."""
import pathlib
import sys

ROOT = pathlib.Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from aw_media import _source_bit_depth

failed = []


def check(name, ok):
    print(("PASS " if ok else "FAIL ") + name)
    if not ok:
        failed.append(name)


def depth(codec, sample_fmt, bits=32):
    return _source_bit_depth(codec, None, {
        "bits_per_raw_sample": str(bits),
        "sample_fmt": sample_fmt,
    })


for fmt in ("flt", "fltp"):
    check(f"WavPack {fmt} is float", depth("wavpack", fmt) == (32, True, "depth"))
check("integer WavPack is not float", depth("wavpack", "s32p") == (32, False, "depth"))
check("WavPack DSD's float decode is not mislabeled as Float",
      depth("wavpack", "fltp", 8) == (8, False, "depth"))
check("another codec ignores a float sample_fmt", depth("alac", "fltp") == (32, False, "depth"))

probe = (ROOT / "aw_probe.py").read_text(encoding="utf-8")
check("both ffprobe calls ask for sample_fmt",
      probe.count("channels,sample_fmt,bits_per_raw_sample") == 1
      and probe.count("bits_per_coded_sample,sample_fmt,bit_rate") == 1)
ui = (ROOT / "AWLauncher/MainWindow.UiBuilder.cs").read_text(encoding="utf-8-sig")
check("the launcher passes sample_fmt to FormatBitDepth", 'GetUseful("stream.sample_fmt")' in ui)
check("the launcher only treats 32-bit WavPack as float",
      'codec == "wavpack" && bits == 32' in ui)

sys.exit(1 if failed else 0)
