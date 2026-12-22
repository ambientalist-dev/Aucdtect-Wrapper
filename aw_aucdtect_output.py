"""Parsing of auCDtect console output."""
from __future__ import annotations

import re


def _extract_nums(s: str):
    return re.findall(r'(\d+(?:\.\d+)?)', s)


def _parse_aucdtect_output(text: str):
    """Parse auCDtect text using the wrapper's existing verdict rules.

    Returns ("CDDA"|"MPEG"|"UNKNOWN", confidence). The last line containing
    either verdict token wins, and its last numeric value is the confidence.
    """
    txt = (text or "").lower()
    label = None
    confidence = 0.0
    confidence_found = False
    for line in txt.splitlines():
        line_text = line.strip()
        hit = None
        if "cdda" in line_text:
            hit = "CDDA"
        if "mpeg" in line_text:
            hit = "MPEG"
        if hit is None:
            continue
        numbers = _extract_nums(line_text)
        label = hit
        if numbers:
            confidence = float(numbers[-1])
            confidence_found = True
        else:
            confidence, confidence_found = 0.0, False

    if label is None or not confidence_found:
        return "UNKNOWN", 0.0
    return label, min(100.0, max(0.0, confidence))


_AUCDTECT_LOG_PROGRESS_RE = re.compile(
    r"data\s+analysis\s*:\s*\[\s*\d{1,3}\s*%\s*\]?", re.IGNORECASE
)


_AUCDTECT_LOG_STANDALONE_PROGRESS_RE = re.compile(
    r"^\s*\[\s*\d{1,3}\s*%\s*\]\s*$"
)


def _clean_aucdtect_output(raw_text: str) -> str:
    """Remove repetitive auCDtect progress counters from diagnostic output.

    Some auCDtect builds write progress with carriage returns rather than
    newlines. Normalize those first so progress updates cannot crowd out the
    useful final diagnostic when the log is capped.
    """
    text = (raw_text or "").replace("\r\n", "\n").replace("\r", "\n")
    text = _AUCDTECT_LOG_PROGRESS_RE.sub("", text)

    cleaned = []
    for line in text.splitlines():
        if _AUCDTECT_LOG_STANDALONE_PROGRESS_RE.match(line):
            continue
        if line.strip() == "]":
            continue
        line = line.rstrip()
        if not line.strip():
            if cleaned and cleaned[-1] != "":
                cleaned.append("")
            continue
        cleaned.append(line)

    return "\n".join(cleaned).strip()
