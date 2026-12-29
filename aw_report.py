# SPDX-License-Identifier: GPL-3.0-or-later
"""The TXT / HTML report: formatting helpers and the writer itself."""
from __future__ import annotations

import base64
import ctypes
import datetime
import hashlib
import html
import logging
import os
import re
import sys
import textwrap
import unicodedata
from pathlib import Path

import soundfile as sf

from aw_version import VERSION
from aw_config import (
    CFG,
    DEFAULT_CONVERSION_STR,
    MSG_INFO,
    MSG_WARNING,
    SOURCE_ORDER,
    SUPPORTED_EXT,
    SUSPECT_DIR_NAME,
)
from aw_dates import _format_report_date
from aw_messages import _track_report_messages
from aw_textlayout import pad_unicode, split_folder_name, visible_width, wrap_delimited

logger = logging.getLogger("aucdtect_wrapper")


def _wrap_track_message(text: str, kind: str = MSG_WARNING, width: int = 100) -> list:
    """Wrap a typed per-track message with a hanging indent."""
    text = str(text or "").strip()
    if not text:
        return []
    if kind == MSG_INFO:
        first_prefix = "    INFO: "
    elif kind == MSG_WARNING:
        first_prefix = "    ! "
    else:
        raise ValueError(f"Unsupported track message kind: {kind!r}")
    continuation_prefix = "      "
    content_width = max(40, int(width) - len(first_prefix))
    wrapped = textwrap.wrap(
        text,
        width=content_width,
        break_long_words=False,
        break_on_hyphens=False,
    ) or [text]
    return [first_prefix + wrapped[0]] + [continuation_prefix + line for line in wrapped[1:]]


def _wrap_track_warning(text: str, width: int = 100) -> list:
    """Backward-compatible warning formatter; new code uses _wrap_track_message()."""
    return _wrap_track_message(text, MSG_WARNING, width)


def _render_track_message_html(kind: str, text: str) -> str:
    """Render one typed HTML report row. INFO deliberately has no warning class or glyph."""
    if kind == MSG_INFO:
        return (
            "<tr><td class='track-info' colspan='4'><div class='track-info-text'>"
            f"INFO: {html.escape(str(text))}</div></td></tr>"
        )
    if kind == MSG_WARNING:
        return (
            "<tr><td class='track-warning' colspan='4'><div class='track-warning-text'>"
            f"! {html.escape(str(text))}</div></td></tr>"
        )
    raise ValueError(f"Unsupported track message kind: {kind!r}")


def sort_source_types(detected: dict) -> list:
    return sorted(
        detected.keys(),
        key=lambda k: (
            SOURCE_ORDER.get(k.split()[0], 999),
            -detected[k],
            k,
        )
    )


def sha256_text(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest().upper()


def _system_uses_12h_clock() -> bool:
    """True when the OS time format uses AM/PM (e.g. Windows "h:mm:ss tt").

    Follows the user's regional settings; any failure means 24-hour."""
    try:
        if sys.platform == "win32":
            LOCALE_STIMEFORMAT = 0x00001003
            buf = ctypes.create_unicode_buffer(80)
            if not ctypes.windll.kernel32.GetLocaleInfoEx(None, LOCALE_STIMEFORMAT, buf, len(buf)):
                return False
            # Quoted literals can contain any letter; a lowercase "h" outside
            # them is the 12-hour field ("H" is 24-hour).
            fmt = re.sub(r"'[^']*'", "", buf.value)
            return "h" in fmt
        import locale
        previous = locale.setlocale(locale.LC_TIME)
        try:
            locale.setlocale(locale.LC_TIME, "")
            fmt = locale.nl_langinfo(locale.T_FMT)
        finally:
            locale.setlocale(locale.LC_TIME, previous)
        return any(code in fmt for code in ("%I", "%l", "%r"))
    except Exception:
        return False


def _write_report_atomic(path: Path, text: str, newline=None) -> None:
    """Write next to the target and rename, so a failed write never leaves a
    torn report and never damages the one from an earlier run."""
    tmp = path.with_name(path.name + ".part")
    try:
        with open(tmp, "w", encoding="utf-8", newline=newline) as fh:
            fh.write(text)
        os.replace(tmp, path)
    except BaseException:
        try:
            tmp.unlink()
        except OSError:
            pass
        raise


WRAPPER_TITLE = f"Aucdtect Wrapper {VERSION} (CD-Quality Verifier)"
SEP_LONG = "————————————————————————————————————————————————————————————————————————"
SEP_SHORT = "——————————————————————————"
FIELD_LABEL_WIDTH = 17
# What the per-track kbps figure means (file size / duration, so tags and cover art count).
BITRATE_NOTE = "file size / duration (incl. tags and cover art)"
TRACKLIST_HEADER = ("TRACK LIST", SEP_SHORT)


def _report_timestamp() -> str:
    """Local date, time (12h or 24h as the OS shows it) and UTC offset."""
    now = datetime.datetime.now(datetime.timezone.utc).astimezone()
    tz_offset = now.strftime('%z')
    tz_str = f"UTC{tz_offset[:3]}:{tz_offset[3:]}"
    if _system_uses_12h_clock():
        hour12 = now.hour % 12 or 12
        meridiem = "AM" if now.hour < 12 else "PM"
        time_str = f"{hour12:02d}:{now:%M:%S} {meridiem}"
    else:
        time_str = now.strftime("%H:%M:%S")
    return f"{_format_report_date(now)} {time_str} {tz_str}"


def _describe_sources(folder: Path, results: list, files: list | None, probe_stream) -> str:
    """The "Source" header field: formats found on disk, with their shares."""
    types = {}
    for r in results:
        t = r.get("src", "FLAC")
        types[t] = types.get(t, 0) + 1
    src_list = " | ".join(sorted(types.keys())) if types else "n/a"

    detected = {}
    try:
        if files is not None:
            files_for_probe = list(files)
        else:
            files_for_probe = [
                p for p in sorted(folder.iterdir())
                if p.suffix.lower() in SUPPORTED_EXT and p.is_file()
            ]
        for p in files_for_probe:
            try:
                info = sf.info(str(p))
                fmt = info.format or p.suffix.lstrip(".").upper()
                subtype = getattr(info, "subtype", "") or ""
                sr = getattr(info, "samplerate", None)
                sr_s = f"{int(sr)} Hz" if sr else "unknown Hz"

                if fmt.upper() == "OGG" and subtype:
                    fmt = subtype.upper()
                elif fmt.upper() == "WAVEX":
                    # WAV with an extensible header (24-bit/multichannel): still a WAV file.
                    fmt = "WAV"
                elif fmt.upper() == "MP3":
                    # libsndfile reports every MPEG audio layer as "MP3" and keeps the layer in subtype.
                    fmt = {"MPEG_LAYER_I": "MP1", "MPEG_LAYER_II": "MP2"}.get(subtype.upper(), "MP3")

                if subtype.upper() == "FLOAT":
                    key = f"{fmt} 32-bit Float / {sr_s}"
                elif subtype.upper() == "DOUBLE":
                    key = f"{fmt} 64-bit Float / {sr_s}"
                elif subtype.upper() in ("PCM_U8", "PCM_S8"):
                    key = f"{fmt} 8-bit / {sr_s}"
                elif subtype.startswith("PCM_"):
                    bit = subtype.replace("PCM_", "")
                    key = f"{fmt} {bit}-bit / {sr_s}"
                else:
                    key = f"{fmt} / {sr_s}"
                detected[key] = detected.get(key, 0) + 1
            except Exception:
                probe = probe_stream(p)
                if probe:
                    codec = probe.get("codec_name")
                    sr = probe.get("sample_rate")
                    sr_s = f"{int(sr)} Hz" if sr else "unknown Hz"
                    if sr and p.suffix.lower() in (".dsf", ".dff"):
                        # ffprobe gives the DSD bit rate / 8 (352800 for DSD64); show the real rate.
                        sr_s = f"{int(sr) * 8 / 1_000_000:g} MHz"
                    bit_depth = probe.get("bit_depth")
                    if bit_depth:
                        key = f"{codec} {bit_depth} / {sr_s}"
                    else:
                        key = f"{codec} / {sr_s}" if codec else p.suffix.lstrip(".").upper()
                else:
                    key = p.suffix.lstrip(".").upper()
                detected[key] = detected.get(key, 0) + 1
    except Exception as e:
        logger.debug("write_final_log: format detection scan failed: %s", e)

    if detected:
        total_detected = sum(detected.values()) or 1
        if len(detected) > 1:
            detailed_src_list = " | ".join(
                f"{key} ({detected[key] / total_detected * 100:.1f}%)"
                for key in sort_source_types(detected)
            )
        else:
            detailed_src_list = " | ".join(sort_source_types(detected))
    else:
        detailed_src_list = src_list
    return detailed_src_list


def _has_rtl(s: str) -> bool:
    return any(
        unicodedata.bidirectional(ch) in ("R", "AL", "AN")
        for ch in s
    )


def _track_entries(results: list) -> list:
    """Normalise the analysis results into the rows both report formats print."""
    track_entries = []
    for r in results:
        idx = r.get("index", 0)
        title = unicodedata.normalize(
            "NFC",
            r.get("title_display", f"File {idx:02d}")
        )
        label = r.get("label", "UNKNOWN")
        raw_conf = r.get("confidence", 0.0)
        conf = int(round(raw_conf)) if raw_conf is not None else 0
        dur = r.get("duration", "00:00")
        kbps = int(r.get("kbps", 0) or 0)
        track_entries.append({
            "idx": idx,
            "title": title,
            "label": label,
            "conf": conf,
            "dur": dur,
            "kbps": kbps,
            "ok": bool(r.get("spectro_created", False)),
            "decode_warning": list(r.get("decode_warning") or []),
            "decode_info": str(r.get("decode_info") or ""),
            "notes": list(r.get("notes") or []),
        })
    return track_entries


def _column_widths(track_entries: list) -> tuple[int, int, int, int]:
    """Widths of the title, duration, kbps and file-number columns."""
    max_title_len = 0
    max_dur_len = 0
    max_kbps_len = 1
    for e in track_entries:
        title_width = visible_width(e["title"])
        if title_width > max_title_len:
            max_title_len = title_width
        dur_width = visible_width(e["dur"])
        if dur_width > max_dur_len:
            max_dur_len = dur_width
        kbps_width = len(str(e["kbps"]))
        if kbps_width > max_kbps_len:
            max_kbps_len = kbps_width

    # Index width follows the largest file number (File 01 ... File 99, File 001 ... File 111),
    # so the title column stays aligned with more than 99 tracks. No minimum title width:
    # the dash follows the longest actual title.
    max_idx_width = max(2, max((len(str(int(e["idx"] or 0))) for e in track_entries), default=2))
    return max_title_len, max_dur_len, max_kbps_len, max_idx_width


def _text_header_lines(intro_lines: list, folder_display: list, source_lines: list,
                       timestamp: str, conversion_str: str) -> list:
    """Everything above the track list in the canonical text log."""
    FOLDER_PREFIX = f"{'Folder':<{FIELD_LABEL_WIDTH}}: "

    header_lines = list(intro_lines) + [
        "",
        f"{FOLDER_PREFIX}{folder_display[0]}",
    ]

    for folder_line in folder_display[1:]:
        header_lines.append(
            f"{' ' * len(FOLDER_PREFIX)}{folder_line}"
        )
    SOURCE_PREFIX = f"{'Source':<{FIELD_LABEL_WIDTH}}: "
    SOURCE_INDENT = " " * len(SOURCE_PREFIX)
    header_lines.append(f"{SOURCE_PREFIX}{source_lines[0]}")

    for line in source_lines[1:]:
        header_lines.append(f"{SOURCE_INDENT}{line}")

    header_lines.append(
        f"{'Generated':<{FIELD_LABEL_WIDTH}}: {timestamp}"
    )

    header_lines.append(
        f"{'Conversion':<{FIELD_LABEL_WIDTH}}: {conversion_str}"
    )
    header_lines.append(
        f"{'Bitrate':<{FIELD_LABEL_WIDTH}}: {BITRATE_NOTE}"
    )

    header_lines.extend(
        ["", *TRACKLIST_HEADER, ""]
    )
    return header_lines


def _text_track_lines(track_entries: list, max_title_len: int, max_dur_len: int,
                      max_kbps_len: int, max_idx_width: int) -> list:
    """Track rows of the text log, each followed by its warnings and notes."""
    lines = []
    for e in track_entries:
        idx = e["idx"]
        label = e["label"]
        conf = e["conf"]
        dur = e["dur"].rjust(max_dur_len)
        title_padded = pad_unicode(e["title"], max_title_len)
        if _has_rtl(e["title"]):
            # LRI/PDI isolate an RTL title from the ASCII result column.
            # Apply after padding so the padding spaces remain inside the isolate.
            title_padded = "\u2066" + title_padded + "\u2069"
        kbps_str = str(e["kbps"]).rjust(max_kbps_len)

        if label == "error":
            lines.append(f"File {idx:0{max_idx_width}d}. {title_padded} -     error [{dur}] {kbps_str} kbps")
        elif label == "UNKNOWN":
            lines.append(f"File {idx:0{max_idx_width}d}. {title_padded} -   {label} [{dur}] {kbps_str} kbps")
        else:
            lines.append(f"File {idx:0{max_idx_width}d}. {title_padded} - {conf:3d}% {label} [{dur}] {kbps_str} kbps")

        # Warning and information rows have distinct prefixes. The launcher validates their
        # type, visible text, and order against the HTML track table.
        for kind, message_text in _track_report_messages(e):
            lines.extend(_wrap_track_message(message_text, kind))

    lines.append("")
    return lines


def _fmt_frequency(hz: float) -> str:
    if hz >= 1_000_000:
        return f"{hz / 1_000_000:g} MHz"
    if hz >= 1000:
        return f"{hz / 1000:g} kHz"
    return f"{hz:g} Hz"


def _nyquist_text(pcm_sr_values: list, dsd_bit_rates: list) -> str:
    """The "Nyquist" report line for the sample rates found by the scan."""
    nyq_label = "Nyquist"
    nyq_parts = []

    if pcm_sr_values:
        min_pcm_nyq = min(pcm_sr_values) / 2.0
        max_pcm_nyq = max(pcm_sr_values) / 2.0
        src_word = "source" if len(pcm_sr_values) == 1 else "sources"
        if min_pcm_nyq == max_pcm_nyq:
            if dsd_bit_rates:
                pcm_part = f"{_fmt_frequency(max_pcm_nyq)} (PCM; from {src_word})"
            else:
                pcm_part = f"{_fmt_frequency(max_pcm_nyq)} (from {src_word})"
        else:
            pcm_range = f"{_fmt_frequency(min_pcm_nyq)} – {_fmt_frequency(max_pcm_nyq)}"
            if dsd_bit_rates:
                pcm_part = f"{pcm_range} (PCM Nyquist range)"
            else:
                nyq_label = "Nyquist range"
                pcm_part = f"{pcm_range} (from sources)"
        nyq_parts.append(pcm_part)

    if dsd_bit_rates:
        # Nyquist of the 1-bit stream, not a usable audio bandwidth
        min_dsd_rate = min(dsd_bit_rates)
        max_dsd_rate = max(dsd_bit_rates)
        if min_dsd_rate == max_dsd_rate:
            dsd_part = (
                f"{_fmt_frequency(max_dsd_rate / 2.0)} "
                f"(DSD bitstream Nyquist; bit rate {_fmt_frequency(max_dsd_rate)})"
            )
        else:
            dsd_part = (
                f"{_fmt_frequency(min_dsd_rate / 2.0)} – {_fmt_frequency(max_dsd_rate / 2.0)} "
                f"(DSD bitstream Nyquist range; bit-rate range "
                f"{_fmt_frequency(min_dsd_rate)} – {_fmt_frequency(max_dsd_rate)})"
            )
        nyq_parts.append(dsd_part)

    if nyq_parts:
        return f"    • {nyq_label}: " + " | ".join(nyq_parts)
    else:
        return "    • Nyquist: unknown (no readable sources)"


def _nyquist_line(folder: Path, files: list | None, probe_stream) -> str:
    """Scan the sources' sample rates and describe their Nyquist frequencies."""
    try:
        pcm_sr_values = []
        dsd_bit_rates = []
        _nyq_sources = list(files) if files is not None else sorted(folder.iterdir())

        for p in _nyq_sources:
            if p.suffix.lower() not in SUPPORTED_EXT or not p.is_file():
                continue

            is_dsd = p.suffix.lower() in (".dsf", ".dff")
            sample_rate = None

            try:
                if is_dsd:
                    # libsndfile can't open DSD
                    probe = probe_stream(p)
                    sample_rate = probe.get("sample_rate") if probe else None
                else:
                    try:
                        info = sf.info(str(p))
                        if info.samplerate:
                            sample_rate = int(info.samplerate)
                    except Exception as e:
                        logger.debug(
                            "Nyquist scan: soundfile could not read %s; trying ffprobe: %s",
                            p, e,
                        )

                    if not sample_rate:
                        probe = probe_stream(p)
                        sample_rate = probe.get("sample_rate") if probe else None

                if not sample_rate:
                    logger.debug("Nyquist scan: could not read sample rate for %s", p)
                    continue

                sample_rate = int(sample_rate)
                if is_dsd:
                    # ffprobe gives bytes/s; DSD64: 352800 * 8 = 2.8224 MHz
                    dsd_bit_rates.append(sample_rate * 8)
                else:
                    pcm_sr_values.append(sample_rate)
            except Exception as e:
                logger.debug("Nyquist scan: could not read sample rate for %s: %s", p, e)

        return _nyquist_text(pcm_sr_values, dsd_bit_rates)

    except Exception as e:
        logger.debug("Nyquist source scan failed: %s", e)
        return "    • Nyquist: unknown (source scan failed)"


def _summary_and_analyzer_lines(cdda: int, mpeg: int, unknown: int, errors: int,
                                aucdtect_version: str, aucdtect_only: bool, spectro_all: bool,
                                nyq_line: str, new_spectrograms_count: int) -> tuple[list, list]:
    """The TRACK SUMMARY and ANALYZER blocks under the track list."""
    num_spec = int(new_spectrograms_count)

    if num_spec == 0:
        spectro_line = "    • Exported: None (no suspect results)"
    else:
        file_word = "file" if num_spec == 1 else "files"
        spectro_line = f"    • Exported: {num_spec} PNG {file_word} to ./{SUSPECT_DIR_NAME}"

    track_summary_lines = [
        "TRACK SUMMARY",
        SEP_SHORT,
        "",
        f"     CDDA        : {cdda}",
        f"     MPEG        : {mpeg}",
        f"     UNKNOWN     : {unknown}",
    ]
    # ERROR line only when there actually were errors.
    if errors > 0:
        track_summary_lines.append(f"     ERROR       : {errors}")

    analyzer_lines = [
        "ANALYZER",
        SEP_SHORT,
        "",
    ]

    analyzer_lines.extend([
        f"  auCDtect {aucdtect_version}",
        "    • Authors: O. Berngardt, A. Djourik",
        "    • Accuracy: Precision (-m0)",
    ])
    if aucdtect_only:
        analyzer_lines.append("    • Mode: auCDtect only, no spectrograms")

    # --aucdtect-only: no spectrograms exist in this mode, so the whole
    # Spectrograms block (aggregation, Nyquist, export count) is left out.
    if not aucdtect_only:
        analyzer_lines.append("")
        analyzer_lines.extend([
            "  Spectrograms",
            "    • Aggregation: Peak Hold",
            nyq_line,
        ])
        # Normal mode has no extra Mode line; this one identifies the all-tracks export.
        if spectro_all:
            analyzer_lines.append("    • Mode: All tracks")

        analyzer_lines.append(spectro_line)
    return track_summary_lines, analyzer_lines


def _html_palette(theme: str) -> tuple[str, str, str, str, str]:
    """Page, selection and color-scheme values of the HTML report theme."""
    # Light: plain white page with near-black ink (like a printed log).
    if theme == "light":
        page_bg, page_fg = "#ffffff", "#1a1a1a"
        sel_bg, sel_fg = "#cfe0f5", "#1a1a1a"
        color_scheme = "light"
    else:
        page_bg, page_fg = "#111111", "#e7e7e7"
        sel_bg, sel_fg = "#33485a", "#ffffff"
        color_scheme = "dark"
    return page_bg, page_fg, sel_bg, sel_fg, color_scheme


def _html_style(sel_bg: str, sel_fg: str, page_bg: str, page_fg: str, color_scheme: str) -> str:
    """The style sheet of the HTML report."""
    return f"""html {{
  color-scheme: {color_scheme};
}}
::selection {{
  background: {sel_bg};
  color: {sel_fg};
}}
body {{
  background: {page_bg};
  color: {page_fg};
  padding: 20px;
  font-family:
    "Noto Sans Mono",
    "Noto Sans Mono CJK JP",
    "Noto Sans CJK JP",
    monospace;
  font-size: 14px;
  line-height: 1.35;
}}
pre {{
  margin: 0;
  white-space: pre;
}}
pre.log-intro {{
  margin-bottom: 1.35em;
}}
pre.log-section-header {{
  margin-bottom: 1.35em;
}}
pre.log-footer {{
  margin-bottom: 1.35em;
}}
pre.log-hash {{
  margin: 0;
}}
.log-block {{
  max-width: 100%;
  overflow-x: auto;
}}
table.meta {{
  border-collapse: collapse;
  margin: 0 0 1.35em 0;
}}
table.meta td {{
  padding: 0;
  vertical-align: top;
}}
table.meta td.meta-key {{
  width: {FIELD_LABEL_WIDTH}ch;
  white-space: normal;
  overflow-wrap: break-word;
}}
table.meta td.meta-colon {{
  white-space: nowrap;
}}
table.meta td.meta-value {{
  padding-left: 1ch;
  white-space: normal;
  overflow-wrap: break-word;
}}
table.summary {{
  border-collapse: collapse;
  margin: 0 0 1.35em 0;
}}
table.summary td {{
  padding: 0;
  vertical-align: top;
}}
table.summary td.summary-key {{
  padding-left: 5ch;
  width: 12ch;
  white-space: nowrap;
}}
table.summary td.summary-colon {{
  white-space: nowrap;
}}
table.summary td.summary-value {{
  padding-left: 1ch;
  white-space: nowrap;
  font-variant-numeric: tabular-nums;
}}
.track-table {{
  border-collapse: collapse;
  margin: 0 0 1.35em 0;
}}
.track-left {{
  white-space: nowrap;
  padding-right: 0;
}}
.track-dash {{
  padding: 0 1ch;
  white-space: nowrap;
}}
.track-right {{
  text-align: right;
  white-space: nowrap;
  font-variant-numeric: tabular-nums;
}}
.track-kbps {{
  text-align: right;
  white-space: nowrap;
  padding-left: 1ch;
  font-variant-numeric: tabular-nums;
}}
.track-warning {{
  padding: 2px 0 6px 4ch;
  vertical-align: top;
  font-size: 0.92em;
}}
.track-warning-text {{
  width: 100ch;
  margin-right: -100ch;
  white-space: normal;
  overflow-wrap: anywhere;
}}
.track-info {{
  padding: 2px 0 6px 4ch;
  vertical-align: top;
  font-size: 0.92em;
}}
.track-info-text {{
  width: 100ch;
  margin-right: -100ch;
  white-space: normal;
  overflow-wrap: anywhere;
}}
@media print {{
  body {{
    background: #ffffff;
    color: #000000;
    padding: 0;
  }}
}}"""


def _render_html(*, album_name: str, intro_lines: list, folder_display: list, source_lines: list,
                 timestamp: str, conversion_str: str,
                 track_entries: list, max_dur_len: int, max_kbps_len: int, max_idx_width: int,
                 cdda: int, mpeg: int, unknown: int, errors: int,
                 track_summary_lines: list, analyzer_lines: list,
                 final_hash: str, canonical_b64: str) -> str:
    """The HTML report, with the canonical text log embedded as Base64."""
    pre_track_summary_header = "\n".join(track_summary_lines[:2])
    pre_analyzer_footer = "\n".join(analyzer_lines)
    pre_intro_text = "\n".join(intro_lines)

    def meta_value_html(first_line, extra_lines):
        parts = [html.escape(first_line)]
        parts.extend(html.escape(x) for x in extra_lines)
        return "<br>".join(parts)

    folder_first = folder_display[0]
    folder_extra = folder_display[1:]

    source_first = source_lines[0]
    source_extra = source_lines[1:]

    meta_rows = [
        ("Folder", meta_value_html(folder_first, folder_extra)),
        ("Source", meta_value_html(source_first, source_extra)),
        ("Generated", html.escape(timestamp)),
    ]

    meta_rows.append(("Conversion", html.escape(conversion_str)))
    meta_rows.append(("Bitrate", html.escape(BITRATE_NOTE)))

    meta_rows_html = "\n".join(
        f"<tr><td class='meta-key'>{html.escape(k)}</td>"
        f"<td class='meta-colon'>:</td>"
        f"<td class='meta-value'>{v}</td></tr>"
        for k, v in meta_rows
    )

    track_summary_rows = [
        ("CDDA", str(cdda)),
        ("MPEG", str(mpeg)),
        ("UNKNOWN", str(unknown)),
    ]
    # ERROR row is shown in the HTML report only when there actually were errors.
    if errors > 0:
        track_summary_rows.append(("ERROR", str(errors)))

    track_summary_rows_html = "\n".join(
        f"<tr><td class='summary-key'>{html.escape(k)}</td>"
        f"<td class='summary-colon'>:</td>"
        f"<td class='summary-value'>{html.escape(v)}</td></tr>"
        for k, v in track_summary_rows
    )

    pre_tracklist_header = "\n".join(TRACKLIST_HEADER)

    track_rows_html = []
    for e in track_entries:
        idx = e["idx"]
        title = e["title"]
        label = e["label"]
        conf = e["conf"]
        dur = e["dur"].rjust(max_dur_len)
        kbps_str = f"{str(e['kbps']).rjust(max_kbps_len)} kbps"

        left = f"File {idx:0{max_idx_width}d}. {title}"

        if label == "error":
            right = f"error [{dur}]"
        elif label == "UNKNOWN":
            right = f"{label} [{dur}]"
        else:
            right = f"{conf:3d}% {label} [{dur}]"

        track_rows_html.append((left, right, kbps_str, _track_report_messages(e)))

    rows_html = "\n".join(
        f"<tr>"
        f"<td class='track-left'>{html.escape(l)}</td>"
        f"<td class='track-dash'>-</td>"
        f"<td class='track-right'>{html.escape(r)}</td>"
        f"<td class='track-kbps'>{html.escape(k)}</td>"
        f"</tr>"
        + "".join(
            _render_track_message_html(kind, message_text)
            for kind, message_text in messages
        )
        for l, r, k, messages in track_rows_html
    )

    track_summary_block = (
        f'<pre class="log-section-header">{html.escape(pre_track_summary_header)}</pre>\n'
        f"\n"
        f'<table class="summary">\n'
        f"{track_summary_rows_html}\n"
        f"</table>\n"
        f"\n"
    )

    page_bg, page_fg, sel_bg, sel_fg, color_scheme = _html_palette(CFG.report_theme)

    html_doc = f"""<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="color-scheme" content="{color_scheme}">
<title>{html.escape(album_name)}</title>
<style>
{_html_style(sel_bg, sel_fg, page_bg, page_fg, color_scheme)}
</style>
</head>
<body>

<div class="log-block">

<pre class="log-intro">{html.escape(pre_intro_text)}</pre>

<table class="meta">
{meta_rows_html}
</table>

<pre class="log-section-header">{html.escape(pre_tracklist_header)}</pre>

<table class="track-table">
{rows_html}
</table>

{track_summary_block}<pre class="log-footer">{html.escape(pre_analyzer_footer)}</pre>

<pre class="log-hash">— / {final_hash}
{SEP_LONG}</pre>

</div>

<!--
# Canonical log is embedded below as Base64.
# SHA-256 is a checksum over this plain text, not the HTML page.

----- BEGIN CANONICAL LOG (BASE64) -----
{canonical_b64}
----- END CANONICAL LOG (BASE64) -----
-->

</body>
</html>
"""

    return html_doc


def _save_report(folder: Path, safe_album: str, log_body: str, final_hash: str, html_doc: str) -> bool:
    """Write the TXT or HTML report atomically; False when it could not be written."""
    if CFG.log_format == "txt":
        # Plain-text canonical log. The hash line at the bottom is the same SHA-256 (over the
        # log body above it) that the HTML report prints.
        try:
            txt_doc = log_body + f"— / {final_hash}\n{SEP_LONG}\n"
            _write_report_atomic(folder / f"{safe_album}.txt", txt_doc, newline="\n")
        except Exception as e:
            print(f"Failed to write text log: {e}", file=sys.stderr)
            return False
        return True

    try:
        _write_report_atomic(folder / f"{safe_album}.html", html_doc)
    except Exception as e:
        print(f"Failed to write HTML log: {e}", file=sys.stderr)
        return False
    return True


def write_final_log(
    folder: Path,
    results: list,
    album_name: str,
    spectro_dir: Path,
    new_spectrograms_count: int = 0,
    conversion_str: str = DEFAULT_CONVERSION_STR,
    files: list | None = None,
    *,
    aucdtect_info,
    probe_stream,
    sanitize,
):
    # --no-files: skip the whole report (including its heavy format probing).
    # --spectro-only: spectrograms are the only output, there is no report.
    if CFG.no_files_mode or CFG.spectro_only_mode:
        return

    aucdtect_only = bool(CFG.aucdtect_only_mode)

    # The report header has no Mode field. Mode is documented in ANALYZER for
    # auCDtect-only runs, or inside Spectrograms when all tracks get PNG exports.
    spectro_all = bool(CFG.spectrogram_for_all) and not aucdtect_only

    timestamp = _report_timestamp()
    aucdtect_version, _ = aucdtect_info()

    # ------------------------------------------------------------------
    # Header
    # ------------------------------------------------------------------
    detailed_src_list = _describe_sources(folder, results, files, probe_stream)

    folder_name = folder.name
    folder_display = split_folder_name(folder_name)

    intro_lines = [
        WRAPPER_TITLE,
        SEP_LONG,
        f"— / {album_name}",
    ]

    MAX_SOURCE_LINE_LEN = 110

    source_lines = wrap_delimited(
        detailed_src_list,
        delimiter=" | ",
        max_len=MAX_SOURCE_LINE_LEN
    )

    # ------------------------------------------------------------------
    # Canonical text log
    # ------------------------------------------------------------------
    track_entries = _track_entries(results)
    max_title_len, max_dur_len, max_kbps_len, max_idx_width = _column_widths(track_entries)

    lines = _text_header_lines(
        intro_lines, folder_display, source_lines, timestamp, conversion_str)
    lines.extend(_text_track_lines(
        track_entries, max_title_len, max_dur_len, max_kbps_len, max_idx_width))

    cdda    = sum(1 for e in track_entries if e["label"] == "CDDA")
    mpeg    = sum(1 for e in track_entries if e["label"] == "MPEG")
    unknown = sum(1 for e in track_entries if e["label"] == "UNKNOWN")
    errors  = sum(1 for e in track_entries if e["label"] == "error")

    nyq_line = _nyquist_line(folder, files, probe_stream)
    track_summary_lines, analyzer_lines = _summary_and_analyzer_lines(
        cdda, mpeg, unknown, errors, aucdtect_version, aucdtect_only, spectro_all,
        nyq_line, new_spectrograms_count)
    lines.extend(track_summary_lines + [""] + analyzer_lines + [""])

    log_body = "\n".join(lines) + "\n"
    final_hash = sha256_text(log_body)

    canonical_b64 = base64.b64encode(
        log_body.encode("utf-8")
    ).decode("ascii")

    html_doc = _render_html(
        album_name=album_name, intro_lines=intro_lines, folder_display=folder_display,
        source_lines=source_lines, timestamp=timestamp, conversion_str=conversion_str,
        track_entries=track_entries,
        max_dur_len=max_dur_len, max_kbps_len=max_kbps_len, max_idx_width=max_idx_width,
        cdda=cdda, mpeg=mpeg, unknown=unknown, errors=errors,
        track_summary_lines=track_summary_lines, analyzer_lines=analyzer_lines,
        final_hash=final_hash, canonical_b64=canonical_b64)

    # --no-files: the report is simply never written.
    if CFG.no_files_mode:
        return

    return _save_report(folder, sanitize(album_name), log_body, final_hash, html_doc)
