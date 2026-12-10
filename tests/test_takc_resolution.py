#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
# -*- coding: utf-8 -*-
"""Regression test for the user-chosen Takc.exe (AW_TAKC_PATH).

Run from the build-package root (needs numpy, soundfile, matplotlib, wcwidth):
    python tests/test_takc_resolution.py

Part 1 (any OS): TAKC_CMD priority. A valid AW_TAKC_PATH beats tools\\Takc.exe, which beats a
Takc.exe next to AW.py; a wrong file name or a missing file is ignored. Only file names matter
here, so the "Takc.exe" files are empty placeholders.

Part 2 (POSIX only, needs an ffmpeg): a fake Takc.exe (a shell script that ignores its arguments
and writes a one-second WAV to stdout) stands in for the real decoder. A garbage ".tak" file that
FFmpeg cannot read must be converted through the fake decoder when AW_TAKC_PATH points at it, and
must fail when no Takc.exe can be found. Windows cannot run a script as Takc.exe, so Part 2 is
skipped there; the real decoder is covered by the manual TAK check in docs/BUILD_WINDOWS_RU.txt.

The real Takc.exe is never needed and nothing is written next to AW.py.
"""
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
action = sys.argv[2]
if action == "cmd":
    print(aw.TAKC_CMD)
elif action == "convert":
    ok = aw.create_temp_wav(pathlib.Path(sys.argv[3]), pathlib.Path(sys.argv[4]))
    print("OK" if ok else "FAIL")
"""

failures = []


def check(name: str, condition: bool, detail: str = "") -> None:
    print(("PASS " if condition else "FAIL ") + name + (" " + detail if detail and not condition else ""))
    if not condition:
        failures.append(name)


def run_aw(pkg: pathlib.Path, args: list[str], takc_env: str | None, extra_env=None) -> str:
    env = dict(os.environ)
    env.pop("AW_TAKC_PATH", None)
    if takc_env is not None:
        env["AW_TAKC_PATH"] = takc_env
    env.update(extra_env or {})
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
    return pkg


def same(a: str, b: pathlib.Path) -> bool:
    return os.path.normcase(os.path.realpath(a)) == os.path.normcase(os.path.realpath(str(b)))


def part1(root: pathlib.Path) -> None:
    chosen_dir = root / "elsewhere"
    chosen_dir.mkdir()
    chosen = chosen_dir / "Takc.exe"
    chosen.write_bytes(b"")
    wrong_name = chosen_dir / "OtherTool.exe"
    wrong_name.write_bytes(b"")

    pkg = make_package(root, "p_none")
    got = run_aw(pkg, ["cmd"], None)
    check("nothing found: the recommended tools path is reported", same(got, pkg / "tools" / "Takc.exe"), got)

    pkg = make_package(root, "p_base")
    (pkg / "Takc.exe").write_bytes(b"")
    check("Takc.exe next to AW.py is found",
          same(run_aw(pkg, ["cmd"], None), pkg / "Takc.exe"))

    pkg = make_package(root, "p_tools")
    (pkg / "Takc.exe").write_bytes(b"")
    (pkg / "tools" / "Takc.exe").write_bytes(b"")
    check("tools\\Takc.exe beats a Takc.exe next to AW.py",
          same(run_aw(pkg, ["cmd"], None), pkg / "tools" / "Takc.exe"))

    check("AW_TAKC_PATH beats tools\\Takc.exe",
          same(run_aw(pkg, ["cmd"], str(chosen)), chosen))
    check("AW_TAKC_PATH with surrounding quotes is accepted",
          same(run_aw(pkg, ["cmd"], '"%s"' % chosen), chosen))
    check("AW_TAKC_PATH to a file with another name is ignored",
          same(run_aw(pkg, ["cmd"], str(wrong_name)), pkg / "tools" / "Takc.exe"))
    check("AW_TAKC_PATH to a missing file is ignored",
          same(run_aw(pkg, ["cmd"], str(chosen_dir / "gone" / "Takc.exe")), pkg / "tools" / "Takc.exe"))
    check("empty AW_TAKC_PATH is ignored",
          same(run_aw(pkg, ["cmd"], ""), pkg / "tools" / "Takc.exe"))


def find_ffmpeg() -> tuple[str, str] | None:
    for base in (PACKAGE_ROOT / "tools", PACKAGE_ROOT):
        ffmpeg, ffprobe = base / "ffmpeg.exe", base / "ffprobe.exe"
        if ffmpeg.is_file() and ffprobe.is_file():
            return str(ffmpeg), str(ffprobe)
    ffmpeg, ffprobe = shutil.which("ffmpeg"), shutil.which("ffprobe")
    return (ffmpeg, ffprobe) if ffmpeg and ffprobe else None


def part2(root: pathlib.Path) -> None:
    if os.name == "nt":
        print("SKIP part 2: a script cannot act as Takc.exe on Windows")
        return
    tools = find_ffmpeg()
    if tools is None:
        print("SKIP part 2: no ffmpeg/ffprobe found")
        return
    ffmpeg, ffprobe = tools

    pkg = make_package(root, "p_pipeline")
    os.symlink(ffmpeg, pkg / "tools" / "ffmpeg.exe")
    os.symlink(ffprobe, pkg / "tools" / "ffprobe.exe")

    fake_dir = root / "user_choice"
    fake_dir.mkdir()
    fake = fake_dir / "Takc.exe"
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
    result = run_aw(pkg, ["convert", str(source), str(destination)], str(fake), extra)
    check("garbage .tak is converted through the user-chosen fake Takc", result == "OK", result)
    check("the fake Takc was actually started", marker.is_file())
    try:
        import soundfile as sf
        info = sf.info(str(destination))
        check("converted WAV is the fake decoder's one-second stereo 44.1 kHz stream",
              info.channels == 2 and info.samplerate == 44100 and 0.9 < info.duration < 1.1,
              f"{info.channels}ch {info.samplerate}Hz {info.duration:.2f}s")
    except Exception as exc:
        check("converted WAV can be read", False, str(exc))

    marker.unlink(missing_ok=True)
    destination2 = root / "converted_without_takc.wav"
    result = run_aw(pkg, ["convert", str(source), str(destination2)], None, extra)
    check("without any Takc.exe the same garbage .tak fails", result == "FAIL", result)
    check("and the fake Takc was not started", not marker.exists())


def main() -> int:
    with tempfile.TemporaryDirectory() as directory:
        root = pathlib.Path(directory)
        part1(root)
        part2(root)
    print("ALL PASS" if not failures else "FAILED: " + ", ".join(failures))
    return 0 if not failures else 1


if __name__ == "__main__":
    raise SystemExit(main())
