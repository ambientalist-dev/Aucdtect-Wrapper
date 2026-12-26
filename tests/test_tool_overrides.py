# SPDX-License-Identifier: GPL-3.0-or-later
"""Tool paths and helpers assigned on AW must be the ones that actually get used.

    python tests/test_tool_overrides.py

Nothing is executed: subprocess is replaced by a recorder, so no FFmpeg,
FFprobe or Takc.exe is needed.
"""
import contextlib
import io
import importlib.util
import os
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


def check_helper_overrides(aw, failures) -> None:
    """The aw_tools helpers must receive what is assigned on AW at call time."""
    def check(name, ok, detail=""):
        print(("PASS " if ok else "FAIL ") + name + ("" if ok else f" {detail}"))
        if not ok:
            failures.append(name)

    commands, short_calls, warnings = [], [], []

    def fake_run(cmd, timeout=300, progress=None):
        commands.append(list(cmd))
        return 1, "", "fails on purpose"

    def fake_short(path):
        short_calls.append(path)
        return "SHORT"

    saved = {n: getattr(aw, n) for n in
             ("run_cmd", "_get_short_path", "emit_track_warn", "emit_protocol", "TOOLS_PATH")}
    real_platform = sys.platform
    try:
        with tempfile.TemporaryDirectory() as tmp_name:
            tmp = pathlib.Path(tmp_name)
            source = tmp / "a.wav"
            source.write_bytes(b"x")
            (tmp / "tool.exe").write_bytes(b"")
            aw.run_cmd, aw._get_short_path = fake_run, fake_short
            aw.emit_track_warn = lambda index, code: warnings.append((index, code))
            aw.TOOLS_PATH = tmp
            aw.CFG.skip_path_fallbacks = False

            sys.platform = "win32"  # path fallbacks run on Windows only
            aw.run_cmd_try_extended(["tool", str(source)])
            sys.platform = real_platform
            check("command runner uses AW.run_cmd", bool(commands))
            check("path fallback uses AW._get_short_path",
                  bool(short_calls) and any("SHORT" in c for c in commands),
                  f"calls={short_calls!r} commands={commands!r}")

            digest = aw.sha256_file(tmp / "missing.flac", task_id=7)
            check("hash failure reaches AW.emit_track_warn",
                  digest == "0" * 64 and warnings == [(7, "HASH")], f"warnings={warnings!r}")
            check("hash failure is recorded for the track", aw._pop_hash_warning(7))

            check("tool lookup uses AW.TOOLS_PATH",
                  aw._resolve_tool("tool.exe") == tmp / "tool.exe")

            lines = []
            aw.emit_protocol = lines.append
            aw.emit_track_warn = saved["emit_track_warn"]
            aw.emit_track_start(1, "a.flac")
            aw.emit_track_progress(1, 5)
            aw.emit_track_warn(1, "HASH")
            aw.emit_track_done(1, "CDDA", 99.6)
            aw.emit_track_spectro(1)
            aw.emit_track_report("r.html")
            check("track events go through AW.emit_protocol",
                  lines == ["@TRACK_START|1|a.flac", "@TRACK_PROGRESS|1|5", "@TRACK_WARN|1|HASH",
                            "@TRACK_DONE|1|CDDA|100", "@TRACK_SPECTRO|1", "@TRACK_REPORT|r.html"],
                  f"lines={lines!r}")
    finally:
        sys.platform = real_platform
        for name, value in saved.items():
            setattr(aw, name, value)


def check_probe_overrides(aw, failures, tmp: pathlib.Path) -> None:
    """Functions assigned on AW must be the ones aw_probe calls."""
    def check(name, ok, detail=""):
        print(("PASS " if ok else "FAIL ") + name + ("" if ok else f" {detail}"))
        if not ok:
            failures.append(name)

    source = tmp / "probe.wav"
    source.write_bytes(b"x" * 8)
    names = ("run_cmd_try_extended", "read_album_from_opus", "_probe_audio_packet_stats",
             "_measure_decoded_audio_frames", "_ffmpeg_stream_mono_f32", "probe_audio_stream")
    saved = {n: getattr(aw, n) for n in names}
    real_info, real_soundfile = aw.sf.info, aw.sf.SoundFile
    seen = []

    def no_library(_path):
        raise RuntimeError("no libsndfile in this check")

    try:
        aw.sf.info = aw.sf.SoundFile = no_library
        stream = '{"streams": [{"sample_rate": "8000", "channels": 1, "codec_name": "shorten"}]}'
        aw.run_cmd_try_extended = lambda *a, **k: (0, stream, "")

        aw.read_album_from_opus = lambda path: "from AW"
        check("album lookup uses AW.read_album_from_opus",
              aw.get_album_name_from_metadata(tmp, [tmp / "a.opus"]) == "from AW")

        aw._probe_audio_packet_stats = lambda path, *a: (2.5, 100.0)
        check("duration uses AW._probe_audio_packet_stats",
              aw.get_audio_duration_seconds(source) == 2.5)
        info = aw._probe_audio_info(source, measure_packet_bitrate=True)
        check("spectrogram probe uses AW._probe_audio_packet_stats",
              (info.duration_sec, info.stream_bitrate_kbps) == (2.5, 100.0), f"info={info!r}")

        aw._probe_audio_packet_stats = lambda path, *a: (None, None)
        aw._measure_decoded_audio_frames = lambda path, rate: (8000, 1.0)
        shn = tmp / "a.shn"
        shn.write_bytes(b"x")
        check("duration uses AW._measure_decoded_audio_frames",
              aw.get_audio_duration_seconds(shn) == 1.0)
        check("spectrogram probe uses AW._measure_decoded_audio_frames",
              aw._probe_audio_info(shn).total_frames == 8000)

        aw._measure_decoded_audio_frames = saved["_measure_decoded_audio_frames"]
        aw._ffmpeg_stream_mono_f32 = lambda *a: iter([[0.0] * 4000])
        check("frame count uses AW._ffmpeg_stream_mono_f32",
              aw._measure_decoded_audio_frames(shn, 8000) == (4000, 0.5))

        class Aiff:
            frames, samplerate, channels, subtype = 8, 8000, 1, "PCM_16"

            def __enter__(self):
                return self

            def __exit__(self, *_exc):
                return False

        aw.sf.SoundFile = lambda _path: Aiff()
        aw.probe_audio_stream = lambda path: (seen.append(path), {"raw_codec_name": "pcm_s16be"})[1]
        aiff = tmp / "a.aiff"
        aiff.write_bytes(b"x")
        check("AIFF byte order uses AW.probe_audio_stream",
              aw._probe_audio_info(aiff).codec_name == "pcm_s16be" and seen == [aiff])
    finally:
        aw.sf.info, aw.sf.SoundFile = real_info, real_soundfile
        for name, value in saved.items():
            setattr(aw, name, value)


def check_aucdtect_overrides(aw, failures, tmp: pathlib.Path) -> None:
    """Values and functions assigned on AW must be the ones aw_aucdtect uses."""
    def check(name, ok, detail=""):
        print(("PASS " if ok else "FAIL ") + name + ("" if ok else f" {detail}"))
        if not ok:
            failures.append(name)

    names = ("AUCDTECT_CMD", "AUCDTECT_PATH", "FFMPEG_CMD", "run_cmd_try_extended", "probe_audio_stream",
             "_get_short_path", "run_aucdtect_on_wav", "_retry_aucdtect_with_stereo_downmix")
    saved = {n: getattr(aw, n) for n in names}
    real_popen, real_platform = aw.subprocess.Popen, sys.platform
    launched, commands, nested = [], [], []

    class Crashed:
        stdout = iter(())
        returncode = 0xC0000005

        def wait(self):
            pass

    def crash(cmd, **_kwargs):
        launched.append(list(cmd))
        return Crashed()

    def fake_run(cmd, timeout=300, progress=None):
        commands.append(list(cmd))
        pathlib.Path(cmd[-1]).write_bytes(b"0" * 4096)
        return 0, "", ""

    wav = tmp / "a.wav"
    wav.write_bytes(b"x")
    try:
        aw.subprocess.Popen = crash
        aw.AUCDTECT_CMD, aw.FFMPEG_CMD = "test-aucdtect", "test-ffmpeg"
        aw.CFG.skip_path_fallbacks = False
        aw.run_cmd_try_extended = fake_run
        aw.probe_audio_stream = lambda path: {"channels": 6}
        aw._get_short_path = lambda path: "SHORT"

        sys.platform = "win32"  # path variants and the crash retry are Windows only
        result = aw.run_aucdtect_on_wav(wav)
        sys.platform = real_platform
        check("auCDtect runner uses AW.AUCDTECT_CMD", bool(launched) and launched[0][0] == "test-aucdtect")
        check("auCDtect path fallback uses AW._get_short_path",
              any("SHORT" in c for c in launched), f"launched={launched!r}")
        check("stereo retry uses AW.FFMPEG_CMD and AW.run_cmd_try_extended",
              bool(commands) and commands[0][0] == "test-ffmpeg", f"commands={commands!r} result={result!r}")

        def nested_run(path, **_kwargs):
            nested.append(path.name)
            return "CDDA", 99.0, False

        aw.run_aucdtect_on_wav = nested_run
        check("stereo retry uses AW.run_aucdtect_on_wav",
              aw._retry_aucdtect_with_stereo_downmix(wav, 1.0, None) == ("CDDA", 99.0, True)
              and nested == ["a_stereo_fallback.wav"], f"nested={nested!r}")

        aw.run_aucdtect_on_wav = saved["run_aucdtect_on_wav"]
        aw._retry_aucdtect_with_stereo_downmix = lambda *a, **k: ("MPEG", 1.0, True)
        sys.platform = "win32"
        result = aw.run_aucdtect_on_wav(wav)
        sys.platform = real_platform
        check("runner uses AW._retry_aucdtect_with_stereo_downmix",
              result == ("MPEG", 1.0, True), f"result={result!r}")

        binary = tmp / "auCDtect.exe"
        binary.write_bytes(b"auCDtect: CD records authenticity detector, version 9.9")
        aw.AUCDTECT_PATH = binary
        check("version lookup uses AW.AUCDTECT_PATH", aw.get_aucdtect_info()[0] == "9.9")
    finally:
        aw.subprocess.Popen, sys.platform = real_popen, real_platform
        for name, value in saved.items():
            setattr(aw, name, value)


def check_export_overrides(aw, failures, tmp: pathlib.Path) -> None:
    """Functions and the gate assigned on AW must be the ones aw_export uses."""
    def check(name, ok, detail=""):
        print(("PASS " if ok else "FAIL ") + name + ("" if ok else f" {detail}"))
        if not ok:
            failures.append(name)

    names = ("_probe_audio_info", "_ffmpeg_stream_mono_f32", "_SPECTRO_GATE", "_create_spectrogram_canvas",
             "_configure_spectrogram_plot", "_spectrogram_crop_bbox", "_preview_raw_rgba")
    saved = {n: getattr(aw, n) for n in names}
    calls = []

    class Gate:
        def acquire(self, sr):
            calls.append("acquire")
            return "token"

        def release(self, token):
            calls.append(f"release {token}")

    def record(name, result):
        def fake(*_args, **_kwargs):
            calls.append(name)
            return result
        return fake

    try:
        info = type("Info", (), {"sample_rate": 8000, "total_frames": 8000})()
        aw._SPECTRO_GATE = Gate()
        aw._probe_audio_info = record("probe", info)
        aw._ffmpeg_stream_mono_f32 = record("stream", iter(()))
        aw._create_spectrogram_canvas = record("canvas", (object(), None, None, None, 16))
        aw._configure_spectrogram_plot = record("plot", (None, None))
        aw._spectrogram_crop_bbox = record("crop", None)
        aw._preview_raw_rgba = record("rgba", aw.np.zeros((2, 2, 4), dtype=aw.np.uint8))
        png = tmp / "a.png"
        ok = aw.export_sc_spectrogram(tmp / "a.wav", png)
        check("PNG export uses the functions and the gate assigned on AW",
              ok and png.is_file() and calls == ["probe", "acquire", "canvas", "stream", "plot",
                                                 "crop", "rgba", "release token"],
              f"ok={ok} calls={calls!r}")
    finally:
        for name, value in saved.items():
            setattr(aw, name, value)


def check_batch_overrides(aw, failures, tmp: pathlib.Path) -> None:
    """Functions assigned on AW must be the ones aw_batch calls."""
    def check(name, ok, detail=""):
        print(("PASS " if ok else "FAIL ") + name + ("" if ok else f" {detail}"))
        if not ok:
            failures.append(name)

    calls = set()

    def fake(name, result=None):
        def run(*_args, **_kwargs):
            calls.add(name)
            return result
        return run

    def convert(_src, dst, **_kwargs):
        calls.add("create_temp_wav")
        dst.write_bytes(b"w")
        return True

    replacements = {
        "AUCDTECT_CMD": "test-aucdtect", "FFMPEG_CMD": "test-ffmpeg", "FFPROBE_CMD": "test-ffprobe",
        "check_tool_available": fake("check_tool_available", True),
        "get_album_name_from_metadata": fake("get_album_name_from_metadata", "Album"),
        "get_audio_duration_seconds": fake("get_audio_duration_seconds", 2.0),
        "get_audio_format_for_resample_check": fake("get_audio_format_for_resample_check", (2, 44100, True)),
        "sha256_file": fake("sha256_file", "a" * 64),
        "create_temp_wav": convert,
        "run_aucdtect_on_wav": fake("run_aucdtect_on_wav", ("MPEG", 90.0, False)),
        "export_sc_spectrogram": fake("export_sc_spectrogram", True),
        "write_final_log": fake("write_final_log", True),
        "_SPECTRO_GATE": type("Gate", (), {"slots_total": 1})(),
    }
    for event in ("start", "progress", "warn", "done", "spectro", "report"):
        replacements[f"emit_track_{event}"] = fake(f"emit_track_{event}")
    for getter, value in (("_get_decode_warning", ["bad"]), ("_get_decode_info", ""),
                          ("_get_source_info_warning", False), ("_pop_decode_warning", []),
                          ("_get_hash_warning", False), ("_pop_hash_warning", False)):
        replacements[getter] = fake(getter, value)

    saved = {name: getattr(aw, name) for name in replacements}
    saved_cfg = dict(vars(aw.CFG))
    folder = tmp / "batch"
    folder.mkdir()
    (folder / "a.flac").write_bytes(b"x")
    (folder / "Album.html").write_text("report", encoding="utf-8")
    try:
        for name, value in replacements.items():
            setattr(aw, name, value)
        aw.CFG.spectro_only_mode = aw.CFG.no_files_mode = aw.CFG.aucdtect_only_mode = False
        aw.CFG.protocol_enabled = False
        aw.CFG.jobs, aw.CFG.log_format = 1, "html"
        with contextlib.redirect_stdout(io.StringIO()):
            rc = aw.process_inputs([str(folder)])
        missed = sorted(name for name, value in replacements.items()
                        if callable(value) and name != "_SPECTRO_GATE" and name not in calls)
        check("folder analysis calls the functions assigned on AW", rc == 0 and not missed,
              f"rc={rc} missed={missed}")

        def disk_full(_src, _dst, task_id=None, **_kwargs):
            sys.modules["aw_decode"]._DISK_FULL_TASKS.add(task_id)
            return False

        class Recorder(set):
            def add(self, item):
                calls.add("hash_warning")
                super().add(item)

        real_hashes, real_gettempdir = aw._HASH_WARNINGS, aw.tempfile.gettempdir
        aw._HASH_WARNINGS = Recorder()
        aw.sha256_file = fake("sha256_file", "0" * 64)
        aw.create_temp_wav = disk_full
        aw.tempfile.gettempdir = lambda: "AW-test-temp"
        output = io.StringIO()
        try:
            with contextlib.redirect_stdout(output):
                aw.process_inputs([str(folder)])
        finally:
            aw._HASH_WARNINGS, aw.tempfile.gettempdir = real_hashes, real_gettempdir
        check("failed hash is recorded in AW._HASH_WARNINGS", "hash_warning" in calls)
        check("disk full message uses AW.tempfile.gettempdir", "AW-test-temp" in output.getvalue())

        seen = []
        real_group = aw._process_group
        aw._process_group = lambda root, files, offset: seen.append(root) or 0
        try:
            aw.process_inputs([str(folder)])
        finally:
            aw._process_group = real_group
        check("process_inputs uses AW._process_group", seen == [folder], f"seen={seen}")

        aw.CFG.spectro_only_mode = True
        aw._SPECTRO_GATE = type("Gate", (), {"slots_total": "not a number"})()
        try:
            with contextlib.redirect_stdout(io.StringIO()):
                aw._process_group(folder, [folder / "a.flac"])
            used_gate = False
        except TypeError:
            used_gate = True
        check("worker count uses AW._SPECTRO_GATE", used_gate)
    finally:
        for name, value in saved.items():
            setattr(aw, name, value)
        for name, value in saved_cfg.items():
            setattr(aw.CFG, name, value)


def check_warm_overrides(aw, failures) -> None:
    """The warm worker must call the mode functions assigned on AW at call time."""
    calls = []

    def fake(name):
        def mode(args, **kwargs):
            calls.append((name, list(args), kwargs))
            return 7
        return mode

    def run(light, command):
        read_fd, write_fd = os.pipe()
        os.write(write_fd, ("AWWARM1 " + command + "\n").encode("utf-8"))
        os.close(write_fd)
        saved_argv, saved_in, saved_out = sys.argv, os.dup(0), os.dup(1)
        sys.stdout.flush()
        try:
            with open(os.devnull, "wb") as null:
                os.dup2(read_fd, 0)
                os.dup2(null.fileno(), 1)      # hides the ready preamble
                return aw.run_warm_worker(light)
        finally:
            os.dup2(saved_in, 0)
            os.dup2(saved_out, 1)
            for fd in (read_fd, saved_in, saved_out):
                os.close(fd)
            sys.argv = saved_argv

    names = ("run_frequency_analysis", "run_encode_png", "run_spectro_preview")
    real = {name: getattr(aw, name) for name in names}
    try:
        for name in names:
            setattr(aw, name, fake(name))
        for light, command, expected in (
            (True, "--frequency-analysis a 4096", ("run_frequency_analysis", ["a", "4096"], {})),
            (True, "--encode-png 1 2 b", ("run_encode_png", ["1", "2", "b"], {})),
            (False, "--spectro-preview c", ("run_spectro_preview", ["c"], {"reduction": "max"})),
            (False, "--spectro-preview-average c", ("run_spectro_preview", ["c"], {"reduction": "mean"})),
        ):
            calls.clear()
            code = run(light, command)
            ok = code == 7 and calls == [expected]
            label = f"warm worker runs {command.split()[0]} through AW"
            print(("PASS " if ok else "FAIL ") + label + ("" if ok else f" code={code} calls={calls!r}"))
            if not ok:
                failures.append(label)
    finally:
        for name, value in real.items():
            setattr(aw, name, value)


def check_entry_overrides(aw, failures, tmp: pathlib.Path) -> None:
    """The Takc notice and the preview entry point must use what is assigned on AW."""
    def check(name, ok, detail=""):
        print(("PASS " if ok else "FAIL ") + name + ("" if ok else f" {detail}"))
        if not ok:
            failures.append(name)

    source = tmp / "a.tak"
    lines = []
    real_takc, real_emit, real_protocol = aw.TAKC_CMD, aw.emit_protocol, aw.CFG.protocol_enabled
    try:
        aw.TAKC_CMD = str(tmp / "missing-Takc.exe")
        aw.emit_protocol, aw.CFG.protocol_enabled = lines.append, True
        aw._aw_console._TAKC_REQUIRED_NOTICE_SENT = False
        aw._notify_takc_required(source)
        check("Takc notice uses AW.TAKC_CMD and AW.emit_protocol",
              lines == [f"@TAK_REQUIRED|{source}"], repr(lines))
    finally:
        aw.TAKC_CMD, aw.emit_protocol, aw.CFG.protocol_enabled = real_takc, real_emit, real_protocol

    calls = []

    def fake_preview(path, stream, reduction="max"):
        calls.append((path.name, reduction))
        return 7

    real_preview, saved_out = aw._run_spectro_preview, os.dup(1)
    sys.stdout.flush()
    try:
        aw._run_spectro_preview = fake_preview
        with open(os.devnull, "wb") as null:
            os.dup2(null.fileno(), 1)  # hides an error message if the call fails
            code = aw.run_spectro_preview(["song.flac"], reduction="mean")
    finally:
        aw._run_spectro_preview = real_preview
        os.dup2(saved_out, 1)          # the entry point points fd 1 at stderr
        os.close(saved_out)
    check("preview entry uses AW._run_spectro_preview",
          code == 7 and calls == [("song.flac", "mean")], f"code={code} calls={calls!r}")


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

    check_helper_overrides(aw, failures)
    with tempfile.TemporaryDirectory() as tmp_name:
        check_probe_overrides(aw, failures, pathlib.Path(tmp_name))
    with tempfile.TemporaryDirectory() as tmp_name:
        check_aucdtect_overrides(aw, failures, pathlib.Path(tmp_name))
    with tempfile.TemporaryDirectory() as tmp_name:
        check_export_overrides(aw, failures, pathlib.Path(tmp_name))
    with tempfile.TemporaryDirectory() as tmp_name:
        check_batch_overrides(aw, failures, pathlib.Path(tmp_name))
    check_warm_overrides(aw, failures)
    with tempfile.TemporaryDirectory() as tmp_name:
        check_entry_overrides(aw, failures, pathlib.Path(tmp_name))

    if failures:
        print(f"\n{len(failures)} check(s) failed: {', '.join(failures)}")
        return 1
    print("\nAll tool override checks passed.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
