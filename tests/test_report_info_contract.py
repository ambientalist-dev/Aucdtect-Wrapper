#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
# -*- coding: utf-8 -*-
"""Regression tests for typed track INFO rows, report integrity and diagnostic logging.

Run from the package root:
    python tests/test_report_info_contract.py

The generated TXT and HTML are real outputs from AW.write_final_log(). C# is not built by this
portable test, so the final section also checks that the launcher source contains the matching
strict TXT/HTML type-and-order validation contract.
"""
from __future__ import annotations

import base64
import contextlib
import hashlib
import importlib.util
import io
import pathlib
import re
import sys
import tempfile

import numpy as np
import soundfile as sf

PACKAGE_ROOT = pathlib.Path(__file__).resolve().parents[1]
failures: list[str] = []


def check(name: str, condition: bool, detail: str = "") -> None:
    print(("PASS " if condition else "FAIL ") + name + (" " + detail if detail and not condition else ""))
    if not condition:
        failures.append(name)


def load_aw():
    source = PACKAGE_ROOT / "AW.py"
    spec = importlib.util.spec_from_file_location("aw_report_info_test", source)
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    module.logger.disabled = True
    return module


def make_flac(path: pathlib.Path, frames: int = 44100) -> None:
    t = np.arange(frames, dtype=np.float64) / 44100.0
    audio = np.column_stack((0.2 * np.sin(2 * np.pi * 440 * t),
                             0.2 * np.sin(2 * np.pi * 660 * t))).astype(np.float32)
    sf.write(str(path), audio, 44100, format="FLAC", subtype="PCM_16")


def test_real_reports(aw, root: pathlib.Path) -> None:
    input_dir = root / "input"
    input_dir.mkdir()
    source1 = input_dir / "01 - Info.flac"
    source2 = input_dir / "02 - Warning and info.flac"
    make_flac(source1, 44100)
    make_flac(source2, 88200)

    long_info = (
        "FLAC contains a trailing ID3v1 tag. This is informational only; it does not change the "
        "auCDtect result. Additional context follows for wrapping. " * 5
        + "Literal HTML-sensitive text: A & B <tail> must be escaped in HTML."
    )
    warning_reason = ["FFmpeg reported a decoding error: [flac] invalid sync code"]
    results = [
        {
            "index": 1, "title_display": "Info only", "label": "CDDA", "confidence": 100,
            "duration": "00:01", "kbps": 1000, "src": "FLAC", "decode_warning": [],
            "decode_info": "A standalone informational message.", "notes": [],
        },
        {
            "index": 2, "title_display": "Warning and info", "label": "MPEG", "confidence": 91,
            "duration": "00:02", "kbps": 900, "src": "FLAC", "decode_warning": warning_reason,
            "decode_info": long_info, "notes": ["Duration unavailable"],
        },
    ]

    saved = {
        "no_files_mode": aw.CFG.no_files_mode,
        "spectro_only_mode": aw.CFG.spectro_only_mode,
        "aucdtect_only_mode": aw.CFG.aucdtect_only_mode,
        "spectrogram_for_all": aw.CFG.spectrogram_for_all,
        "log_format": aw.CFG.log_format,
        "report_theme": aw.CFG.report_theme,
        "get_aucdtect_info": aw.get_aucdtect_info,
    }
    aw.get_aucdtect_info = lambda: ("test-version", "test-banner")
    aw.CFG.no_files_mode = False
    aw.CFG.spectro_only_mode = False
    aw.CFG.aucdtect_only_mode = False
    aw.CFG.spectrogram_for_all = False
    aw.CFG.report_theme = "dark"
    try:
        txt_dir = root / "report_txt"
        html_dir = root / "report_html"
        txt_dir.mkdir()
        html_dir.mkdir()
        aw.CFG.log_format = "txt"
        aw.write_final_log(txt_dir, results, "Report Test", root / "suspect",
                           conversion_str="Test conversion", files=[source1, source2])
        txt_path = txt_dir / "Report Test.txt"
        txt_doc = txt_path.read_text(encoding="utf-8")

        hash_match = re.search(r"(?m)^— / ([0-9A-F]{64})$", txt_doc)
        canonical_body = txt_doc[:hash_match.start()] if hash_match else ""
        check("R1 TXT report is written with a valid SHA-256", bool(hash_match) and
              hashlib.sha256(canonical_body.encode("utf-8")).hexdigest().upper() == hash_match.group(1))
        check("R2 standalone TXT INFO has INFO prefix and no warning glyph",
              "    INFO: A standalone informational message." in txt_doc and
              "    ! INFO:" not in txt_doc)
        check("R3 TXT keeps Warning then INFO then the following note on the same track",
              (txt_doc.find("    ! FLAC:") < txt_doc.find("    INFO: FLAC contains") <
               txt_doc.find("    ! Duration unavailable")))
        info_lines = [line for line in txt_doc.splitlines() if line.startswith("    INFO: ") or line.startswith("      ")]
        check("R4 long TXT INFO uses continuation indentation", 
              any(line.startswith("    INFO: ") for line in info_lines) and
              any(line.startswith("      ") for line in info_lines))
        check("R5 TXT wraps the full long INFO text without a warning prefix",
              "Literal HTML-sensitive text: A & B <tail>" in txt_doc and "! INFO:" not in txt_doc)

        aw.CFG.log_format = "html"
        aw.write_final_log(html_dir, results, "Report Test", root / "suspect",
                           conversion_str="Test conversion", files=[source1, source2])
        html_doc = (html_dir / "Report Test.html").read_text(encoding="utf-8")
        check("R6 HTML INFO uses track-info / track-info-text and visible INFO label",
              "<td class='track-info' colspan='4'><div class='track-info-text'>INFO: " in html_doc and
              "track-warning-text'>! INFO:" not in html_doc)
        check("R7 HTML escapes message text while retaining the INFO row type",
              "A &amp; B &lt;tail&gt;" in html_doc)

        table_match = re.search(r"<table class=\"track-table\">(.*?)</table>", html_doc, re.S)
        check("R8 HTML has one track table", table_match is not None)
        if table_match:
            table = table_match.group(1)
            row_positions = [
                table.find("<td class='track-left'>File 01."),
                table.find("<td class='track-info'"),
                table.find("<td class='track-left'>File 02."),
                table.find("<td class='track-warning'"),
                table.find("<td class='track-info'", table.find("<td class='track-left'>File 02.")),
                table.find("<td class='track-warning'", table.find("<td class='track-warning'") + 1),
            ]
            check("R9 HTML preserves track and message order (Info; Warning → Info → note)",
                  all(pos >= 0 for pos in row_positions) and row_positions == sorted(row_positions),
                  repr(row_positions))

        canonical_match = re.search(
            r"----- BEGIN CANONICAL LOG \(BASE64\) -----\s*(.*?)\s*----- END CANONICAL LOG \(BASE64\) -----",
            html_doc, re.S,
        )
        canonical_html = base64.b64decode(re.sub(r"\s+", "", canonical_match.group(1))).decode("utf-8") if canonical_match else ""
        html_hash = re.search(r'<pre class="log-hash">— / ([0-9A-F]{64})\n', html_doc)
        def track_section(body: str) -> str:
            start = body.find("TRACK LIST\n")
            end = body.find("TRACK SUMMARY\n", start + 1)
            return body[start:end] if start >= 0 and end > start else ""

        check("R10 HTML embedded canonical track section matches the TXT track section",
              bool(canonical_match) and bool(track_section(canonical_body)) and
              track_section(canonical_html) == track_section(canonical_body))
        check("R11 HTML SHA-256 matches the embedded canonical log",
              bool(html_hash) and hashlib.sha256(canonical_html.encode("utf-8")).hexdigest().upper() == html_hash.group(1))

        # A plain TXT edit without recomputing its footer must fail the stored-hash check.
        changed_txt = txt_doc.replace("A standalone informational message.", "A changed informational message.")
        changed_body = changed_txt.split("— / ", 1)[0]
        check("R12 changing INFO text in TXT invalidates the unchanged SHA-256",
              bool(hash_match) and hashlib.sha256(changed_body.encode("utf-8")).hexdigest().upper() != hash_match.group(1))

        # The HTML rows must continue to be tied to the canonical TXT messages. These mutations
        # model the mismatches the launcher's strict typed-row comparison is required to reject.
        info_html_row = re.search(
            r"<tr><td class='track-info' colspan='4'><div class='track-info-text'>INFO: .*?</div></td></tr>",
            html_doc, re.S,
        )
        changed_html = html_doc.replace(info_html_row.group(0), info_html_row.group(0).replace("INFO:", "INFO: altered", 1), 1) if info_html_row else html_doc
        removed_html = html_doc.replace(info_html_row.group(0), "", 1) if info_html_row else html_doc
        extra_html = html_doc.replace("</table>", info_html_row.group(0) + "</table>", 1) if info_html_row else html_doc
        check("R13 changed HTML INFO row no longer matches canonical TXT message",
              bool(info_html_row) and info_html_row.group(0) not in changed_html)
        check("R14 deleting an HTML INFO row creates a row-count mismatch",
              bool(info_html_row) and html_doc.count("class='track-info'") == removed_html.count("class='track-info'") + 1)
        check("R15 adding an extra HTML INFO row creates a row-count mismatch",
              bool(info_html_row) and extra_html.count("class='track-info'") == html_doc.count("class='track-info'") + 1)

        # Model the ordered row-kind contract used by the C# validator. The second track has
        # Warning -> Info -> Warning (the last row is its ordinary duration note).
        second_track = table[table.find("<td class='track-left'>File 02."):] if table_match else ""
        message_kinds = re.findall(r"<td class='(track-warning|track-info)'", second_track)
        warning_row = re.search(
            r"<tr><td class='track-warning' colspan='4'><div class='track-warning-text'>.*?</tr>",
            second_track, re.S,
        )
        info_row_second = re.search(
            r"<tr><td class='track-info' colspan='4'><div class='track-info-text'>.*?</tr>",
            second_track, re.S,
        )
        swapped_kinds = list(message_kinds)
        if warning_row and info_row_second:
            adjacent_rows = warning_row.group(0) + info_row_second.group(0)
            reversed_rows = info_row_second.group(0) + warning_row.group(0)
            swapped_track = second_track.replace(adjacent_rows, reversed_rows, 1)
            swapped_kinds = re.findall(r"<td class='(track-warning|track-info)'", swapped_track)
        check("R16 reordering Warning and Info changes the expected message sequence",
              message_kinds[:3] == ["track-warning", "track-info", "track-warning"] and
              swapped_kinds[:3] != ["track-warning", "track-info", "track-warning"])
        changed_type = info_html_row.group(0).replace("track-info", "track-warning", 1) if info_html_row else ""
        check("R17 changing an INFO row to the warning class changes its message type",
              bool(info_html_row) and "class='track-warning'" in changed_type and
              "class='track-info'" not in changed_type)
    finally:
        for name, value in saved.items():
            if name == "get_aucdtect_info":
                aw.get_aucdtect_info = value
            else:
                setattr(aw.CFG, name, value)


def test_message_helpers(aw) -> None:
    info = "An information-only message " * 12
    warning = ["FFmpeg reported a decoding error: [flac] invalid sync code"]
    entry = {"decode_warning": warning, "decode_info": info, "notes": ["Duration unavailable"]}
    messages = aw._track_report_messages(entry)
    check("H1 one entry returns Warning, Info, Warning in order",
          [kind for kind, _ in messages] == [aw.MSG_WARNING, aw.MSG_INFO, aw.MSG_WARNING])
    info_txt = aw._wrap_track_message(info, aw.MSG_INFO, width=70)
    check("H2 long INFO uses its own prefix and hanging continuation",
          len(info_txt) > 1 and info_txt[0].startswith("    INFO: ") and
          all(line.startswith("      ") for line in info_txt[1:]))
    info_html = aw._render_track_message_html(aw.MSG_INFO, "A & B <tail>")
    check("H3 HTML renderer emits only the info class and escapes text",
          "track-info" in info_html and "track-warning" not in info_html and
          "INFO: A &amp; B &lt;tail&gt;" in info_html and "! INFO:" not in info_html)
    warning_html = aw._render_track_message_html(aw.MSG_WARNING, "A warning")
    check("H4 warning renderer retains the previous warning row format",
          "track-warning" in warning_html and "! A warning" in warning_html and "track-info" not in warning_html)


def test_unknown_length_fallbacks(aw, root: pathlib.Path) -> None:
    source = root / "unknown-length.flac"
    make_flac(source, 44100)
    unknown = aw._SF_UNKNOWN_FRAMES

    class FakeSoundFile:
        frames = unknown
        samplerate = 44100
        channels = 2
        subtype = "PCM_16"

        def __init__(self):
            self.closed = False

        def close(self):
            self.closed = True

        def __enter__(self):
            return self

        def __exit__(self, *_args):
            self.close()

    fake = FakeSoundFile()
    original_soundfile = aw.sf.SoundFile
    original_runner = aw.run_cmd_try_extended
    original_info = aw.sf.info
    probe_json = (
        '{"streams":[{"sample_rate":"44100","channels":2,"duration":"3.0",'
        '"codec_name":"flac","bit_rate":"900000"}],"format":{"duration":"3.0"}}'
    )
    try:
        aw.sf.SoundFile = lambda _path: fake
        aw.run_cmd_try_extended = lambda *_args, **_kwargs: (0, probe_json, "")
        audio_info = aw._probe_audio_info(source)
        check("U1 spectrogram metadata rejects SF_COUNT_MAX and uses the FFprobe duration",
              fake.closed and audio_info.total_frames == 132300 and audio_info.duration_sec == 3.0,
              f"closed={fake.closed}, frames={audio_info.total_frames}, duration={audio_info.duration_sec}")

        class UnknownInfo:
            frames = unknown
            samplerate = 44100
            duration = unknown / 44100.0

        aw.sf.info = lambda _path: UnknownInfo()
        duration = aw.get_audio_duration_seconds(source)
        check("U2 audio duration ignores the sentinel-derived libsndfile duration and uses FFprobe",
              duration == 3.0, str(duration))
    finally:
        aw.sf.SoundFile = original_soundfile
        aw.run_cmd_try_extended = original_runner
        aw.sf.info = original_info


def test_logging(aw, root: pathlib.Path) -> None:
    old_handlers = list(aw.logger.handlers)
    old_disabled = aw.logger.disabled
    aw.logger.disabled = False
    try:
        normal_dir = root / "log-normal"
        normal_dir.mkdir()
        stream = io.StringIO()
        with contextlib.redirect_stderr(stream):
            aw.configure_logging(False, normal_dir)
            aw.logger.info("V12_INFO_SENTINEL")
            aw.logger.debug("V12_DEBUG_SENTINEL")
            aw.logger.warning("V12_WARNING_SENTINEL")
            for handler in aw.logger.handlers:
                handler.flush()
        file_text = (normal_dir / "AW_debug.log").read_text(encoding="utf-8")
        console_text = stream.getvalue()
        check("L1 INFO is recorded in AW_debug.log without --verbose", "V12_INFO_SENTINEL" in file_text)
        check("L2 DEBUG stays out of AW_debug.log without --verbose", "V12_DEBUG_SENTINEL" not in file_text)
        check("L3 WARNING is recorded in AW_debug.log without --verbose", "V12_WARNING_SENTINEL" in file_text)
        check("L4 console without --verbose shows WARNING but not INFO/DEBUG",
              "V12_WARNING_SENTINEL" in console_text and "V12_INFO_SENTINEL" not in console_text
              and "V12_DEBUG_SENTINEL" not in console_text)

        verbose_dir = root / "log-verbose"
        verbose_dir.mkdir()
        verbose_stream = io.StringIO()
        with contextlib.redirect_stderr(verbose_stream):
            aw.configure_logging(True, verbose_dir)
            aw.logger.debug("V12_VERBOSE_DEBUG_SENTINEL")
            for handler in aw.logger.handlers:
                handler.flush()
        verbose_file = (verbose_dir / "AW_debug.log").read_text(encoding="utf-8")
        check("L5 --verbose keeps DEBUG in AW_debug.log", "V12_VERBOSE_DEBUG_SENTINEL" in verbose_file)
        check("L6 --verbose keeps DEBUG on the console", "V12_VERBOSE_DEBUG_SENTINEL" in verbose_stream.getvalue())
    finally:
        for handler in aw.logger.handlers:
            try:
                handler.close()
            except Exception:
                pass
        aw.logger.handlers[:] = old_handlers
        aw.logger.disabled = old_disabled


def test_launcher_source_contract() -> None:
    main_cs = (PACKAGE_ROOT / "AWLauncher" / "MainWindow.cs").read_text(encoding="utf-8-sig")
    pm_cs = (PACKAGE_ROOT / "AWLauncher" / "MainWindow.ProcessManagement.cs").read_text(encoding="utf-8-sig")
    check("C1 C# has a dedicated strict track-info HTML row regex",
          "HtmlReportTrackInfoRowStrictRe" in main_cs and "class='track-info'" in main_cs
          and "class='track-info-text'" in main_cs)
    check("C2 C# models Warning and Info as distinct message types",
          "enum ReportMessageKind" in main_cs and "ReportMessageKind.Warning" in pm_cs
          and "ReportMessageKind.Info" in pm_cs and "List<CanonicalReportMessage> Messages" in main_cs)
    check("C3 C# parses standalone INFO rows from canonical TXT",
          'line.StartsWith("    INFO: "' in pm_cs and 'Text = "INFO: " + line.Substring(10)' in pm_cs)
    check("C4 C# compares HTML row type and text against the ordered canonical messages",
          "actualKind != expectedMessage.Kind" in pm_cs and
          "expectedMessage.Text" in pm_cs and "activeTrack.Messages.Count" in pm_cs)
    check("C5 C# rejects unrecognized, missing, reordered or extra message rows",
          "(!warning.Success && (info == null || !info.Success))" in pm_cs and
          "messageIndex >= activeTrack.Messages.Count" in pm_cs and
          "messageIndex != activeTrack.Messages.Count" in pm_cs)
    check("C6 the old warning-only message collection is no longer used",
          ".Warnings" not in main_cs and ".Warnings" not in pm_cs)

    aw_source = (PACKAGE_ROOT / "aw_batch.py").read_text(encoding="utf-8")
    info_branch_start = aw_source.find("elif decode_info:")
    info_branch_end = aw_source.find("source_info_warning =", info_branch_start)
    info_branch = aw_source[info_branch_start:info_branch_end] if info_branch_start >= 0 and info_branch_end > info_branch_start else ""
    check("P1 INFO is logged without emitting the track-warning protocol",
          'logger.info("FLAC info for %s: %s"' in info_branch and
          "emit_track_warn" not in info_branch)


def main() -> int:
    with tempfile.TemporaryDirectory() as directory:
        root = pathlib.Path(directory)
        aw = load_aw()
        test_message_helpers(aw)
        test_real_reports(aw, root)
        test_unknown_length_fallbacks(aw, root)
        test_logging(aw, root)
        test_launcher_source_contract()
    print("ALL PASS" if not failures else "FAILED: " + ", ".join(failures))
    return 0 if not failures else 1


if __name__ == "__main__":
    raise SystemExit(main())
