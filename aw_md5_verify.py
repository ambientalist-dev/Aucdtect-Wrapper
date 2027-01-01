"""On-demand FLAC integrity check against the STREAMINFO MD5.

Normal analysis never decodes a source twice. When a file qualifies, the analyzer
offers the check to the launcher, which runs it in a separate process
(AW.exe --verify-flac-md5 <file>) and reports the outcome back on stdin.
"""
from __future__ import annotations

from aw_flac import _read_flac_streaminfo
from aw_winargs import _to_extended_windows_path
from pathlib import Path
import functools
import hashlib
import logging
import os
import subprocess
import sys
import tempfile

import numpy as np

logger = logging.getLogger("aucdtect_wrapper")

VERIFY_MATCH = "match"
# Every other status leaves the decode warning in the report.
VERIFY_STATUSES = (
    VERIFY_MATCH, "mismatch", "incomplete", "decode_error",
    "unsupported", "error", "cancelled", "skipped", "changed",
)


def extended_md5_streaminfo(src: Path):
    """STREAMINFO of a FLAC this method can verify, otherwise None."""
    info = _read_flac_streaminfo(Path(src))
    if info is None:
        return None
    _rate, _channels, bits, total_samples, md5 = info
    if total_samples <= 0 or md5 == bytes(16):
        return None
    return info


@functools.lru_cache(maxsize=None)
def ffmpeg_writes_s32le(ffmpeg_cmd: str) -> bool:
    """Whether this FFmpeg build can output 32-bit integer PCM (needed above 24 bits)."""
    try:
        def listing(option):
            return subprocess.run(
                [ffmpeg_cmd, "-hide_banner", option], stdin=subprocess.DEVNULL,
                capture_output=True, timeout=60).stdout
        return b" pcm_s32le " in listing("-encoders") and b" s32le " in listing("-muxers")
    except (OSError, subprocess.SubprocessError) as exc:
        logger.warning("Could not query FFmpeg capabilities: %s", exc)
        return False


def verify_flac_md5(src: Path, ffmpeg_cmd: str, on_progress=None) -> str:
    """Decode the whole source and compare its PCM with the STREAMINFO MD5.

    There is deliberately no time or sample limit: the user chose to run the
    check and can cancel it. FFmpeg is always stopped before this returns.
    """
    src = Path(src)
    info = extended_md5_streaminfo(src)
    if info is None:
        return "unsupported"
    _rate, channels, bits, total_samples, expected_md5 = info

    # float32 holds integer PCM exactly up to 24 bits; wider samples need s32.
    wide = bits > 24
    if wide and not ffmpeg_writes_s32le(str(ffmpeg_cmd)):
        return "unsupported"
    codec, muxer = ("pcm_s32le", "s32le") if wide else ("pcm_f32le", "f32le")

    source = str(src)
    if os.name == "nt" and len(source) >= 240:
        source = _to_extended_windows_path(source)
    # No -ar / -ac: the source sample rate and channel layout are preserved.
    # The bundled FFmpeg has no 24-bit PCM encoder, hence 32-bit output.
    command = [
        str(ffmpeg_cmd), "-hide_banner", "-nostdin", "-nostats", "-v", "error",
        "-i", source, "-map", "0:a:0", "-vn",
        "-c:a", codec, "-f", muxer, "pipe:1",
    ]
    width = (bits + 7) // 8
    scale = float(1 << (bits - 1))
    frame_bytes = channels * 4
    digest = hashlib.md5(usedforsecurity=False)
    frames_read = 0
    last_percent = -1
    process = None
    try:
        with tempfile.TemporaryFile() as errors:
            process = subprocess.Popen(
                command, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=errors)
            while True:
                chunk = process.stdout.read(65536 * frame_bytes)
                if not chunk:
                    break
                if len(chunk) % frame_bytes:
                    return "incomplete"
                frames_read += len(chunk) // frame_bytes
                if frames_read > total_samples:
                    return "incomplete"
                if wide:
                    # FFmpeg left-aligns samples in 32 bits.
                    integers = (np.frombuffer(chunk, dtype="<i4") >> (32 - bits)).astype("<i4")
                else:
                    values = np.rint(np.frombuffer(chunk, dtype="<f4").astype(np.float64) * scale)
                    integers = values.astype("<i4")
                if width == 4:
                    pcm = integers.tobytes()
                elif width == 3:
                    pcm = integers.view(np.uint8).reshape(-1, 4)[:, :3].tobytes()
                else:
                    pcm = integers.astype("<i1" if width == 1 else "<i2").tobytes()
                digest.update(pcm)
                if on_progress is not None:
                    percent = min(99, frames_read * 100 // total_samples)
                    if percent != last_percent:
                        last_percent = percent
                        on_progress(percent)
            return_code = process.wait()
            if return_code != 0:
                errors.seek(0)
                logger.warning("MD5 check: FFmpeg failed for %s (rc=%s): %s", src, return_code,
                               errors.read()[-500:].decode("utf-8", "replace"))
                return "decode_error"
    except (OSError, ValueError, subprocess.SubprocessError) as exc:
        logger.warning("MD5 check could not run for %s: %s", src, exc)
        return "error"
    finally:
        if process is not None:
            if process.poll() is None:
                process.kill()
                process.wait()
            process.stdout.close()

    if frames_read != total_samples:
        return "incomplete"
    return VERIFY_MATCH if digest.digest() == expected_md5 else "mismatch"


def run_verify_flac_md5(args, ffmpeg_cmd) -> int:
    """The --verify-flac-md5 mode: @MD5_PROGRESS|<percent> lines, then @MD5_RESULT|<status>."""
    def emit(line: str) -> None:
        sys.stdout.write(line + "\n")
        sys.stdout.flush()

    if len(args) != 1:
        print("usage: AW.exe --verify-flac-md5 <file.flac>", file=sys.stderr)
        return 2
    try:
        status = verify_flac_md5(
            Path(os.path.expanduser(args[0])), ffmpeg_cmd,
            on_progress=lambda percent: emit(f"@MD5_PROGRESS|{percent}"))
    except KeyboardInterrupt:
        status = "cancelled"
    except Exception as exc:
        logger.warning("MD5 check failed: %s", exc)
        status = "error"
    emit(f"@MD5_RESULT|{status}")
    return 0


def read_md5_decisions(stream) -> dict:
    """Read "MD5RESULT|<index>|<status>" lines up to "MD5DONE" (or EOF).

    A track without an answer is treated as skipped by the caller.
    """
    decisions = {}
    try:
        for line in iter(stream.readline, ""):
            # A frontend's text writer may prefix a byte order mark.
            start = line.find("MD5")
            if start < 0:
                continue
            parts = line[start:].strip().split("|")
            if parts[0] == "MD5DONE":
                break
            if parts[0] == "MD5RESULT" and len(parts) == 3:
                try:
                    index = int(parts[1])
                except ValueError:
                    continue
                decisions[index] = parts[2] if parts[2] in VERIFY_STATUSES else "error"
    except (OSError, ValueError) as exc:
        logger.warning("Could not read the MD5 check results: %s", exc)
    return decisions
