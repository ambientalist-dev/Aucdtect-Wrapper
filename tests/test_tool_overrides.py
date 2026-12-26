# SPDX-License-Identifier: GPL-3.0-or-later
"""Tool paths assigned on AW must be the ones that actually get launched.

    python tests/test_tool_overrides.py

Nothing is executed: subprocess is replaced by a recorder, so no FFmpeg,
FFprobe or Takc.exe is needed.
"""
import importlib.util
import pathlib
import subprocess
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[1]


def load_aw():
    spec = importlib.util.spec_from_file_location("aw_tool_overrides_test", ROOT / "AW.py")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def main() -> int:
    aw = load_aw()
    aw.logger.disabled = True
    launched = []
    failures = []

    def record(args, *_a, **_k):
        launched.append(args[0])
        raise OSError("not launched by this test")

    def check(name, call, expected):
        launched.clear()
        try:
            call()
        except Exception:
            pass  # every launch fails on purpose; only the program name matters
        ok = bool(launched) and set(launched) == set(expected)
        print(("PASS " if ok else "FAIL ") + name + ("" if ok else f" launched={launched!r}"))
        if not ok:
            failures.append(name)

    real_popen, real_run = subprocess.Popen, subprocess.run
    subprocess.Popen = subprocess.run = record
    try:
        with tempfile.TemporaryDirectory() as tmp_name:
            tmp = pathlib.Path(tmp_name)
            takc = str(tmp / "Takc.exe")
            pathlib.Path(takc).write_bytes(b"")
            aw.FFMPEG_CMD, aw.FFPROBE_CMD, aw.TAKC_CMD = "test-ffmpeg", "test-ffprobe", takc
            wav = tmp / "a.wav"
            tak = tmp / "a.tak"
            wav.write_bytes(b"junk")
            tak.write_bytes(b"junk")

            check("stream probe uses FFPROBE_CMD",
                  lambda: aw.probe_audio_stream(wav), ["test-ffprobe"])
            check("spectrogram probe uses FFPROBE_CMD",
                  lambda: aw._probe_audio_info(wav), ["test-ffprobe"])
            check("packet statistics use FFPROBE_CMD",
                  lambda: aw._probe_audio_packet_stats(wav), ["test-ffprobe"])
            check("album tag reader uses FFPROBE_CMD",
                  lambda: aw.read_album_from_opus(wav), ["test-ffprobe"])
            check("duration lookup uses FFPROBE_CMD",
                  lambda: aw.get_audio_duration_seconds(wav), ["test-ffprobe"])
            check("resample check uses FFPROBE_CMD",
                  lambda: aw.get_audio_format_for_resample_check(wav), ["test-ffprobe"])
            check("temporary WAV uses FFMPEG_CMD",
                  lambda: aw.create_temp_wav(wav, tmp / "out_tmp.wav"),
                  ["test-ffprobe", "test-ffmpeg"])
            check("mono stream uses FFMPEG_CMD",
                  lambda: list(aw._ffmpeg_stream_mono_f32(wav, 44100, 1024)), ["test-ffmpeg"])
            check("stereo stream uses FFMPEG_CMD",
                  lambda: list(aw._ffmpeg_stream_stereo_f32(wav, 44100, 1024)), ["test-ffmpeg"])
            check("Takc pipeline uses TAKC_CMD",
                  lambda: aw._run_ffmpeg_with_takc_input(["x", "-i", "a"], tak), [takc])
            check("TAK stream falls back to TAKC_CMD",
                  lambda: list(aw._ffmpeg_stream_mono_f32(tak, 44100, 1024)),
                  ["test-ffmpeg", takc])
    finally:
        subprocess.Popen, subprocess.run = real_popen, real_run

    if failures:
        print(f"\n{len(failures)} check(s) failed: {', '.join(failures)}")
        return 1
    print("\nAll tool override checks passed.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
