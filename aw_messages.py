"""Per-track warning and information rows in reports."""
from __future__ import annotations

import re
from aw_config import (MSG_INFO, MSG_WARNING)


def _format_decode_warning(reasons: list) -> str:
    """Format FLAC decode diagnostics compactly for the track report."""
    ffmpeg_detail = ""
    frame_detail = ""
    other_details = []

    for raw_reason in reasons or []:
        reason = str(raw_reason or "").strip()
        if not reason:
            continue

        ffmpeg_prefix = "FFmpeg reported a decoding error:"
        if reason.startswith(ffmpeg_prefix):
            ffmpeg_detail = reason[len(ffmpeg_prefix):].strip()
            if ffmpeg_detail.lower().startswith("[flac]"):
                ffmpeg_detail = ffmpeg_detail[6:].strip()
            continue

        frame_match = re.search(
            r"expected\s+(\d+),\s+got\s+(\d+)\s+at\s+(\d+)\s+Hz",
            reason,
            flags=re.IGNORECASE,
        )
        if "decoded frame count differs" in reason.lower() and frame_match:
            expected, actual, sample_rate = map(int, frame_match.groups())
            frame_detail = f"{actual}/{expected} frames ({sample_rate / 1000:g} kHz)"
            continue

        other_details.append(reason)

    details = []
    if ffmpeg_detail:
        details.append(ffmpeg_detail.rstrip(".; "))
    if frame_detail:
        details.append(frame_detail)
    details.extend(other_details)
    if not details:
        details.append("decode problem")

    return "FLAC: " + "; ".join(details) + "; auCDtect may be unreliable."


def _format_track_note(note: str) -> str:
    """Normalize a concise per-track note for TXT/HTML report output."""
    note = str(note or "").strip()
    if not note:
        return ""
    return note if note.endswith((".", "!", "?")) else note + "."


def _track_report_messages(entry: dict) -> list:
    """Return ordered (kind, text) messages for one track, shared by TXT and HTML."""
    messages = []
    if entry.get("decode_warning"):
        messages.append((MSG_WARNING, _format_decode_warning(entry["decode_warning"])))
    if entry.get("decode_info"):
        messages.append((MSG_INFO, str(entry["decode_info"])))
    for note in entry.get("notes", ()):
        formatted_note = _format_track_note(note)
        if formatted_note:
            messages.append((MSG_WARNING, formatted_note))
    return messages
