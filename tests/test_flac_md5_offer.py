#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
# -*- coding: utf-8 -*-
"""On-demand FLAC MD5 check: verification, offer, final report and SHA-256.

Run from the repository root:
    python tests/test_flac_md5_offer.py

FFmpeg does the real decoding. auCDtect is stubbed, and the known sync
diagnostic is injected into the stderr of the (real) WAV conversion.
"""
from __future__ import annotations

import hashlib
import importlib.util
import io
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile

import numpy as np
import soundfile as sf

ROOT = pathlib.Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("aw_md5_offer_test", ROOT / "AW.py")
aw = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = aw
spec.loader.exec_module(aw)
aw.logger.disabled = True

import aw_md5_verify  # noqa: E402
from aw_flac import _crc8_flac, _crc16_flac  # noqa: E402
from aw_config import (CFG, _FFMPEG_TRAILING_ID3V1_STDERR, _FLAC_AUDIO_ERROR_RE, _FLAC_EXTENDED_MD5_INFO,  # noqa: E402
                       _FLAC_MD5_STATUS_REASONS, _FLAC_PCM_MD5_INFO)

FFMPEG = shutil.which("ffmpeg", path=str(ROOT / "tools")) or shutil.which("ffmpeg")
failures = []


def check(name, condition, detail=""):
    print(("PASS " if condition else "FAIL ") + name + (f" {detail}" if detail and not condition else ""))
    if not condition:
        failures.append(name)


def make(path, rate=96000, channels=2, subtype="PCM_24", frames=4000):
    rng = np.random.default_rng(rate + channels)
    data = rng.integers(-2**31, 2**31 - 1, size=(frames, channels), dtype=np.int32)
    sf.write(str(path), data, rate, format="FLAC", subtype=subtype)
    return path


def verbatim_flac(path, samples, bits, rate=96000, block=4096):
    """Minimal independent FLAC writer (verbatim subframes): any depth 4..32, 1..8 channels."""
    frames, channels = samples.shape
    width = (bits + 7) // 8
    mask = (1 << bits) - 1
    md5 = hashlib.md5(b"".join(
        int(v).to_bytes(width, "little", signed=True) for v in samples.reshape(-1))).digest()
    packed = (rate << 44) | ((channels - 1) << 41) | ((bits - 1) << 36) | frames
    size = min(block, frames)
    out = bytearray(b"fLaC\x80\x00\x00\x22" + size.to_bytes(2, "big") * 2 + bytes(6)
                    + packed.to_bytes(8, "big") + md5)
    for number, start in enumerate(range(0, frames, block)):
        chunk = samples[start:start + block]
        header = bytearray(b"\xff\xf8\x70") + bytes([(channels - 1) << 4])
        header += chr(number).encode("utf-8") + (len(chunk) - 1).to_bytes(2, "big")
        header.append(_crc8_flac(bytes(header)))
        text = "".join(
            "00000010" + "".join(format(int(v) & mask, f"0{bits}b") for v in chunk[:, c])
            for c in range(channels))
        text += "0" * (-len(text) % 8)
        frame = bytes(header) + int(text, 2).to_bytes(len(text) // 8, "big")
        out += frame + _crc16_flac(frame).to_bytes(2, "big")
    path.write_bytes(out)
    return path


def extreme_samples(bits, channels, frames=5000):
    low, high = -(1 << (bits - 1)), (1 << (bits - 1)) - 1
    data = np.random.default_rng(bits * 10 + channels).integers(
        low, high, size=(frames, channels), endpoint=True, dtype=np.int64)
    edges = [low, high, -1, 0, 1, low + 1, high - 1]
    for c in range(channels):
        data[:len(edges), c] = np.roll(edges, c)
    return data


def flip_md5(path):
    raw = bytearray(path.read_bytes())
    raw[26] ^= 0xFF  # first byte of the STREAMINFO MD5
    path.write_bytes(raw)


if not FFMPEG:
    print("SKIP: ffmpeg not found")
    sys.exit(0)

with tempfile.TemporaryDirectory() as tmp:
    tmp = pathlib.Path(tmp)
    verify = lambda p, **kw: aw_md5_verify.verify_flac_md5(p, FFMPEG, **kw)

    # --- exact PCM recovery: every depth, 1..8 channels, boundary values -----
    for bits in (8, 12, 16, 20, 24, 32):
        for channels in range(1, 9):
            src = verbatim_flac(tmp / f"x{bits}_{channels}.flac", extreme_samples(bits, channels), bits)
            status = verify(src)
            check(f"match exact {bits}-bit {channels} ch", status == "match", status)
    wide = verbatim_flac(tmp / "wide.flac", extreme_samples(32, 2), 32)
    flip_md5(wide)
    check("32-bit wrong MD5 is a mismatch", verify(wide) == "mismatch")
    flip_md5(wide)
    real_probe = aw_md5_verify.ffmpeg_writes_s32le
    aw_md5_verify.ffmpeg_writes_s32le = lambda _cmd: False
    try:
        check("32-bit without s32le output is unsupported", verify(wide) == "unsupported")
    finally:
        aw_md5_verify.ffmpeg_writes_s32le = real_probe

    # --- which diagnostics are audio decoding errors -------------------------
    for line, expected in (
            ("[flac] invalid sync code", True),
            ("[flac] invalid residual", True),
            ("[flac] overread: 2", True),
            ("[aist#0:0/flac] [dec:flac] Error submitting packet to decoder: Invalid data", True),
            ("[flac] Could not read mimetype from an attached picture.", False),
            ("[vist#0:1/png] [dec:png] Decoding error: Invalid data", False),
            ("[flac] Error parsing attached picture.", False)):
        check(f"audio error = {expected}: {line}",
              bool(_FLAC_AUDIO_ERROR_RE.fullmatch(line)) == expected)

    # --- the verification itself ------------------------------------------
    for subtype in ("PCM_S8", "PCM_16", "PCM_24"):
        for rate in (44100, 48000, 96000, 192000):
            for channels in (1, 2, 6):
                src = make(tmp / f"{subtype}_{rate}_{channels}.flac", rate, channels, subtype)
                status = verify(src)
                check(f"match {subtype} {rate} Hz {channels} ch", status == "match", status)

    good = make(tmp / "good.flac", frames=300000)
    progress = []
    check("progress is reported", verify(good, on_progress=progress.append) == "match"
          and progress and progress == sorted(progress) and progress[-1] <= 99)

    bad = make(tmp / "bad.flac")
    flip_md5(bad)
    check("wrong MD5 is a mismatch", verify(bad) == "mismatch")

    cut = tmp / "cut.flac"
    cut.write_bytes(good.read_bytes()[:len(good.read_bytes()) // 2])
    check("truncated stream is not a match", verify(cut) in ("incomplete", "decode_error"))

    zero = make(tmp / "zero.flac")
    raw = bytearray(zero.read_bytes())
    raw[26:42] = bytes(16)
    zero.write_bytes(raw)
    check("zero MD5 is unsupported", verify(zero) == "unsupported")
    junk = tmp / "junk.flac"
    junk.write_bytes(b"not a flac file")
    check("unreadable STREAMINFO is unsupported", verify(junk) == "unsupported")
    check("missing FFmpeg is an error",
          aw_md5_verify.verify_flac_md5(good, str(tmp / "no-ffmpeg")) == "error")

    real_info = sf.info
    sf.info = lambda *a, **k: (_ for _ in ()).throw(RuntimeError("no libsndfile"))
    try:
        check("verification does not depend on libsndfile", verify(good) == "match")
    finally:
        sf.info = real_info

    # Cancellation: an exception out of the progress callback must stop FFmpeg.
    started = []
    real_popen = subprocess.Popen

    def recording_popen(*args, **kwargs):
        started.append(real_popen(*args, **kwargs))
        return started[-1]

    def interrupt(_percent):
        raise KeyboardInterrupt

    aw_md5_verify.subprocess.Popen = recording_popen
    try:
        try:
            verify(good, on_progress=interrupt)
            interrupted = False
        except KeyboardInterrupt:
            interrupted = True
    finally:
        aw_md5_verify.subprocess.Popen = real_popen
    check("cancel stops FFmpeg", interrupted and started and started[0].poll() is not None)

    old_stdout, sys.stdout = sys.stdout, io.StringIO()
    try:
        code = aw_md5_verify.run_verify_flac_md5([str(good)], FFMPEG)
        lines = sys.stdout.getvalue().splitlines()
    finally:
        sys.stdout = old_stdout
    check("command line mode protocol",
          code == 0 and lines[-1] == "@MD5_RESULT|match" and lines[0].startswith("@MD5_PROGRESS|"), str(lines))

    # --- analysis, offer and report ---------------------------------------
    aw.FFMPEG_CMD = FFMPEG
    aw._check_required_tools = lambda: True
    aw.run_aucdtect_on_wav = lambda *a, **k: ("CDDA", 99.0, False)
    real_run_cmd = aw.run_cmd_try_extended

    injected = ["\n".join(_FFMPEG_TRAILING_ID3V1_STDERR)]

    def noisy_run_cmd(cmd, *args, **kwargs):
        rc, out, err = real_run_cmd(cmd, *args, **kwargs)
        if "-acodec" in cmd:
            err = injected[0]
        return rc, out, err

    aw.run_cmd_try_extended = noisy_run_cmd
    decodes = []
    real_verify_popen = aw_md5_verify.subprocess.Popen

    class Answer(io.StringIO):
        """Fake launcher: records what exists when AW starts waiting."""

        def __init__(self, folder, text):
            super().__init__(text)
            self.folder, self.seen = folder, None

        def readline(self, *args):
            if self.seen is None:
                self.seen = list(self.folder.glob("*.txt"))
                if self.on_wait:
                    self.on_wait()
            return super().readline(*args)

    def analyze(name, status, *, offer=True, sources=None, on_wait=None):
        folder = tmp / name
        folder.mkdir()
        for filename, kwargs in (sources or {"track.flac": {}}).items():
            make(folder / filename, **kwargs)
        CFG.protocol_enabled, CFG.md5_offer = True, offer
        CFG.aucdtect_only_mode, CFG.log_format = True, "txt"
        reply = "" if status is None else f"\ufeffMD5RESULT|1|{status}\nMD5DONE\n"
        stdin, stdout = Answer(folder, reply), io.StringIO()
        stdin.on_wait = on_wait
        old = sys.stdin, sys.stdout
        sys.stdin, sys.stdout = stdin, stdout
        try:
            code = aw.process_inputs([str(folder)])
        finally:
            sys.stdin, sys.stdout = old
        reports = list(folder.glob("*.txt"))
        text = reports[0].read_bytes().decode("utf-8-sig") if len(reports) == 1 else ""
        return code, stdout.getvalue(), stdin, text

    def sha_ok(text):
        footer = aw_report_footer.search(text)
        return bool(footer) and hashlib.sha256(
            text[:footer.start()].encode("utf-8")).hexdigest() == footer.group(1).lower()

    # Same pattern as the launcher uses to verify a .txt report.
    launcher_sources = "".join(p.read_text(encoding="utf-8-sig") for p in (ROOT / "AWLauncher").glob("*.cs"))
    pattern = re.search(r'TxtReportHashRe\s*=\s*new Regex\(\s*@"((?:[^"]|"")*)"', launcher_sources).group(1)
    aw_report_footer = re.compile(pattern.replace('""', '"').replace("(?<", "(?P<"), re.M)

    def flat(text):
        return " ".join(text.split())

    # subprocess is shared: record only the float32 decode of the on-demand check.
    def spy(cmd, *a, **k):
        if "f32le" in cmd or "s32le" in cmd:
            decodes.append(cmd)
        return real_verify_popen(cmd, *a, **k)

    aw_md5_verify.subprocess.Popen = spy

    code, out, stdin, text = analyze("match", "match")
    check("offer is sent", "@MD5_OFFER|1|" in out and "@MD5_WAIT|1" in out, out)
    check("analysis never decodes a second time", not decodes)
    check("report does not exist before the answer", stdin.seen == [], str(stdin.seen))
    check("match gives INFO", flat(_FLAC_EXTENDED_MD5_INFO) in flat(text), text)
    check("match leaves no warning", "invalid sync code" not in text)
    check("match clears the launcher warning", "@TRACK_VERIFIED|1" in out)
    check("report follows the answer", out.index("@MD5_WAIT") < out.index("@TRACK_REPORT"))
    check("SHA-256 covers the final text", sha_ok(text), text[-300:])

    for status in ("skipped", "mismatch", "incomplete", "decode_error", "unsupported",
                   "error", "cancelled", "nonsense", None):
        code, out, stdin, text = analyze(f"s_{status}", status)
        expected = status if status in _FLAC_MD5_STATUS_REASONS else ("skipped" if status is None else "error")
        check(f"{status}: WARNING with its reason",
              "invalid sync code" in text and flat(_FLAC_MD5_STATUS_REASONS[expected]) in flat(text)
              and flat(_FLAC_EXTENDED_MD5_INFO) not in flat(text) and sha_ok(text), text)

    def modify():
        path = tmp / "changed" / "track.flac"
        with path.open("ab") as handle:
            handle.write(b"\0")

    code, out, stdin, text = analyze("changed", "match", on_wait=modify)
    check("source changed after analysis: match is not accepted",
          flat(_FLAC_MD5_STATUS_REASONS["changed"]) in flat(text)
          and flat(_FLAC_EXTENDED_MD5_INFO) not in flat(text)
          and "@TRACK_VERIFIED" not in out and sha_ok(text), text)

    injected[0] = "[flac] invalid residual\n[flac] decode_frame() failed"
    code, out, stdin, text = analyze("other_error", "match")
    check("another audio error is offered and can be cleared",
          "@MD5_WAIT|1" in out and flat(_FLAC_EXTENDED_MD5_INFO) in flat(text), out + text)
    code, out, stdin, text = analyze(
        "other_cd", "match", sources={"track.flac": {"rate": 44100, "subtype": "PCM_16"}})
    check("another audio error on 16/44.1 stereo is offered", "@MD5_WAIT|1" in out, out)
    injected[0] = "[flac] Error parsing something unrelated"
    code, out, stdin, text = analyze("not_audio", "match")
    check("non-audio diagnostic gives no offer", "@MD5_" not in out, out)
    injected[0] = "\n".join(_FFMPEG_TRAILING_ID3V1_STDERR)

    # --- real 30 foreign bytes after the last frame: nothing is injected -------
    aw.run_cmd_try_extended = real_run_cmd
    foreign = bytes(range(0xE0, 0xFE))  # 30 bytes, no ID3v1 "TAG"

    def real_tail(name, rate, subtype):
        folder = tmp / name
        folder.mkdir()
        src = make(folder / "track.flac", rate=rate, subtype=subtype, frames=200000)
        with src.open("ab") as handle:
            handle.write(foreign)

        class Launcher(io.StringIO):
            """Answers with what the real verification mode prints."""

            def readline(self, *args):
                if not self.getvalue():
                    saved, sys.stdout = sys.stdout, io.StringIO()
                    try:
                        aw_md5_verify.run_verify_flac_md5([str(src)], FFMPEG)
                        result = sys.stdout.getvalue().splitlines()[-1].split("|")[1]
                    finally:
                        sys.stdout = saved
                    self.write(f"MD5RESULT|1|{result}\nMD5DONE\n")
                    self.seek(0)
                return super().readline(*args)

        CFG.md5_offer = True
        stdout = io.StringIO()
        saved = sys.stdin, sys.stdout
        sys.stdin, sys.stdout = Launcher(), stdout
        try:
            aw.process_inputs([str(folder)])
        finally:
            sys.stdin, sys.stdout = saved
        text = next(folder.glob("*.txt")).read_bytes().decode("utf-8-sig")
        return len(foreign), stdout.getvalue(), text

    size, out, text = real_tail("tail_hires", 96000, "PCM_24")
    check("real tail, 24/96: offered, verified, INFO",
          size == 30 and "@MD5_WAIT|1" in out and "@TRACK_VERIFIED|1" in out
          and flat(_FLAC_EXTENDED_MD5_INFO) in flat(text) and "invalid sync code" not in text
          and sha_ok(text), out + text)
    # FFmpeg 7+ prints the known diagnostic (temporary-WAV check, no question);
    # older builds word it differently, so the extended check is offered instead.
    size, out, text = real_tail("tail_cd", 44100, "PCM_16")
    expected_info = _FLAC_EXTENDED_MD5_INFO if "@MD5_WAIT" in out else _FLAC_PCM_MD5_INFO
    check("real tail, 16/44.1: INFO",
          flat(expected_info) in flat(text) and "invalid sync code" not in text and sha_ok(text),
          out + text)
    aw.run_cmd_try_extended = noisy_run_cmd

    code, out, stdin, text = analyze("cli", "match", offer=False)
    check("without --md5-offer nothing is asked",
          "@MD5_" not in out and stdin.seen is None and "invalid sync code" in text)

    code, out, stdin, text = analyze(
        "quick", "match", sources={"track.flac": {"rate": 44100, "subtype": "PCM_16"}})
    check("temporary-WAV MD5 check still works, without an offer",
          "@MD5_" not in out and flat(_FLAC_PCM_MD5_INFO) in flat(text), text)

    code, out, stdin, text = analyze(
        "two", "match", sources={"a.flac": {}, "b.flac": {"channels": 1}})
    check("one request lists every problem file",
          out.count("@MD5_OFFER|") == 2 and out.count("@MD5_WAIT|") == 1)
    check("an unanswered file stays a WARNING",
          flat(_FLAC_EXTENDED_MD5_INFO) in flat(text) and flat(_FLAC_MD5_STATUS_REASONS["skipped"]) in flat(text))

if failures:
    print(f"{len(failures)} check(s) failed")
    sys.exit(1)
print("all checks passed")
