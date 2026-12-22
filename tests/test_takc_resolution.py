#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
# -*- coding: utf-8 -*-
"""Regression tests for the bundled Takc.exe lookup."""
from __future__ import annotations

import os
import pathlib
import shutil
import subprocess
import sys
import tempfile

PACKAGE_ROOT = pathlib.Path(__file__).resolve().parents[1]
AW_SOURCE = PACKAGE_ROOT / "AW.py"
LOADER = r"""
import importlib.util, pathlib, sys
spec = importlib.util.spec_from_file_location("aw_takc_test", sys.argv[1])
aw = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = aw
spec.loader.exec_module(aw)
aw.logger.disabled = True
if sys.argv[2] == "cmd":
    print(aw.TAKC_CMD)
elif sys.argv[2] == "convert":
    ok = aw.create_temp_wav(pathlib.Path(sys.argv[3]), pathlib.Path(sys.argv[4]))
    print("OK" if ok else "FAIL")
"""
failures = []


def check(name: str, condition: bool, detail: str = "") -> None:
    print(("PASS " if condition else "FAIL ") + name + (" " + detail if detail and not condition else ""))
    if not condition:
        failures.append(name)


def run_aw(pkg: pathlib.Path, args: list[str], extra_env=None) -> str:
    env = dict(os.environ)
    env.pop("AW_TAKC_PATH", None)
    if extra_env:
        env.update(extra_env)
    result = subprocess.run(
        [sys.executable, "-c", LOADER, str(pkg / "AW.py")] + args,
        env=env, capture_output=True, text=True, timeout=300,
    )
    if result.returncode != 0:
        raise RuntimeError(result.stderr[-2000:])
    return result.stdout.strip().splitlines()[-1] if result.stdout.strip() else ""


def make_package(root: pathlib.Path, name: str) -> pathlib.Path:
    pkg = root / name
    (pkg / "tools").mkdir(parents=True)
    shutil.copy2(AW_SOURCE, pkg / "AW.py")
    for module in PACKAGE_ROOT.glob("aw_*.py"):
        shutil.copy2(module, pkg / module.name)
    return pkg


def same(a: str, b: pathlib.Path) -> bool:
    return os.path.normcase(os.path.realpath(a)) == os.path.normcase(os.path.realpath(str(b)))


def part1(root: pathlib.Path) -> None:
    pkg = make_package(root, "p_missing")
    got = run_aw(pkg, ["cmd"])
    check("missing bundled file reports the recommended tools path",
          same(got, pkg / "tools" / "Takc.exe"), got)

    pkg = make_package(root, "p_adjacent")
    (pkg / "Takc.exe").write_bytes(b"")
    check("legacy adjacent Takc.exe is accepted when tools copy is absent",
          same(run_aw(pkg, ["cmd"]), pkg / "Takc.exe"))

    pkg = make_package(root, "p_tools")
    (pkg / "Takc.exe").write_bytes(b"legacy")
    bundled = pkg / "tools" / "Takc.exe"
    bundled.write_bytes(b"bundled")
    check("bundled tools\\Takc.exe takes priority over an adjacent legacy copy",
          same(run_aw(pkg, ["cmd"]), bundled))

    custom_dir = root / "custom"
    custom_dir.mkdir()
    custom = custom_dir / "Takc.exe"
    custom.write_bytes(b"custom")
    check("legacy AW_TAKC_PATH no longer overrides the bundled decoder",
          same(run_aw(pkg, ["cmd"], {"AW_TAKC_PATH": str(custom)}), bundled))


def find_ffmpeg() -> tuple[str, str] | None:
    for base in (PACKAGE_ROOT / "tools", PACKAGE_ROOT):
        ffmpeg, ffprobe = base / "ffmpeg.exe", base / "ffprobe.exe"
        if ffmpeg.is_file() and ffprobe.is_file():
            return str(ffmpeg), str(ffprobe)
    ffmpeg, ffprobe = shutil.which("ffmpeg"), shutil.which("ffprobe")
    return (ffmpeg, ffprobe) if ffmpeg and ffprobe else None


def part2(root: pathlib.Path) -> None:
    if os.name == "nt":
        print("SKIP part 2: a shell script cannot act as Takc.exe on Windows")
        return
    tools = find_ffmpeg()
    if tools is None:
        print("SKIP part 2: no ffmpeg/ffprobe found")
        return
    ffmpeg, ffprobe = tools
    pkg = make_package(root, "p_pipeline")
    os.symlink(ffmpeg, pkg / "tools" / "ffmpeg.exe")
    os.symlink(ffprobe, pkg / "tools" / "ffprobe.exe")
    fake = pkg / "tools" / "Takc.exe"
    marker = root / "fake_takc_was_run"
    fake.write_text(
        "#!/bin/sh\n"
        'echo "$@" > "$AW_FAKE_TAKC_MARK"\n'
        'exec "$AW_FAKE_TAKC_FFMPEG" -loglevel error -f lavfi -i "sine=frequency=440:duration=1" '
        "-ac 2 -ar 44100 -f wav -\n",
        encoding="utf-8",
    )
    fake.chmod(0o755)
    source = root / "garbage.tak"
    source.write_bytes(b"this is not a TAK stream" * 50)
    extra = {"AW_FAKE_TAKC_MARK": str(marker), "AW_FAKE_TAKC_FFMPEG": ffmpeg}
    destination = root / "converted.wav"
    result = run_aw(pkg, ["convert", str(source), str(destination)], extra)
    check("unsupported TAK stream is converted through bundled tools\\Takc.exe",
          result == "OK", result)
    check("the bundled fake Takc was actually started", marker.is_file())
    try:
        import soundfile as sf
        info = sf.info(str(destination))
        check("converted WAV is a one-second stereo 44.1 kHz stream",
              info.channels == 2 and info.samplerate == 44100 and 0.9 < info.duration < 1.1,
              f"{info.channels}ch {info.samplerate}Hz {info.duration:.2f}s")
    except Exception as exc:
        check("converted WAV can be read", False, str(exc))
    marker.unlink(missing_ok=True)
    fake.unlink()
    destination2 = root / "converted_without_takc.wav"
    result = run_aw(pkg, ["convert", str(source), str(destination2)], extra)
    check("same unsupported TAK stream fails when the bundled decoder is absent",
          result == "FAIL", result)
    check("missing bundled decoder is not replaced from a custom environment path",
          not marker.exists())


def main() -> int:
    with tempfile.TemporaryDirectory() as directory:
        root = pathlib.Path(directory)
        part1(root)
        part2(root)
    print("ALL PASS" if not failures else "FAILED: " + ", ".join(failures))
    return 0 if not failures else 1


if __name__ == "__main__":
    raise SystemExit(main())
