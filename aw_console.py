# SPDX-License-Identifier: GPL-3.0-or-later
"""Console table, launcher protocol lines and logging setup."""
from __future__ import annotations

import logging
import os
import sys
import threading
import unicodedata
from logging.handlers import RotatingFileHandler
from pathlib import Path

from aw_config import CFG
from aw_textlayout import _truncate_visible, pad_unicode

# ------------------------------------------------------------------
# Logging
# ------------------------------------------------------------------
# logger.debug() output is silent by default and appears only with --verbose/--debug.

def _resolve_log_dir(base_path: Path) -> Path:
    """Folder for AW_debug.log and AW_crash.log.

    Portable build: next to the program, exactly as before. Microsoft Store
    (MSIX) build: the install folder (...\\WindowsApps\\...) is read-only, so
    the logs go to %LOCALAPPDATA%\\Aucdtect Wrapper\\Logs instead; the same
    fallback applies to any other install folder that is not writable.
    AW_LOG_DIR overrides both (the launcher or a test harness may set it).
    In an MSIX package Windows may virtualize AppData: files the app newly creates
    there can land in a private per-package store
    (%LOCALAPPDATA%\\Packages\\<PFN>\\LocalCache\\Local\\...) that is merged into the
    app's view of AppData. The code below works either way; where the files really
    end up is confirmed only on an installed test package.
    """
    override = os.environ.get("AW_LOG_DIR", "").strip()
    candidates = []
    if override:
        candidates.append(Path(override))
    else:
        packaged = "\\windowsapps\\" in str(base_path).lower().replace("/", "\\") + "\\"
        if not packaged and os.access(str(base_path), os.W_OK):
            return base_path
        local = os.environ.get("LOCALAPPDATA", "").strip()
        if local:
            candidates.append(Path(local) / "Aucdtect Wrapper" / "Logs")
    for cand in candidates:
        try:
            cand.mkdir(parents=True, exist_ok=True)
            return cand
        except Exception:
            continue
    return base_path


logger = logging.getLogger("aucdtect_wrapper")
logger.setLevel(logging.DEBUG)
logger.propagate = False


def configure_logging(verbose: bool, base_path: Path) -> None:
    """(Re)configure the module logger. Safe to call multiple times."""
    logger.handlers.clear()

    console = logging.StreamHandler(sys.stderr)
    console.setLevel(logging.DEBUG if verbose else logging.WARNING)
    console.setFormatter(logging.Formatter("[%(levelname)s] %(message)s"))
    logger.addHandler(console)

    try:
        log_file = base_path / "AW_debug.log"
        file_handler = RotatingFileHandler(
            log_file,
            maxBytes=5 * 1024 * 1024,
            backupCount=3,
            encoding="utf-8",
            delay=True,
        )
        # Without --verbose the file gets INFO and above (the few logger.info() records, such as the
        # FLAC trailing-ID3v1 note, are rare and meant to be kept; debug output stays --verbose only);
        # the console stays at WARNING. delay=True means the file isn't created unless something is logged.
        file_handler.setLevel(logging.DEBUG if verbose else logging.INFO)
        file_handler.setFormatter(
            logging.Formatter("%(asctime)s [%(levelname)s] %(name)s: %(message)s")
        )
        logger.addHandler(file_handler)
    except Exception:
        # Log file not writable (e.g. read-only install dir): console only.
        pass


# ------------------------------------------------------------------
# Console table and launcher protocol
# ------------------------------------------------------------------

# One lock for all stdout writes (table rows, errors, --protocol lines): with separate
# locks a row could land mid-protocol-line and the launcher would drop that line.
_CONSOLE_LOCK = threading.Lock()
_PROTOCOL_LOCK = _CONSOLE_LOCK

_TABLE_HEADER_PRINTED = False

def print_waiting():
    print("\nWaiting...\n")

def reset_table_header() -> None:
    """Print the header again before the next row (a new folder)."""
    global _TABLE_HEADER_PRINTED
    _TABLE_HEADER_PRINTED = False

def print_table_header():
    global _TABLE_HEADER_PRINTED
    if _TABLE_HEADER_PRINTED:
        return

    print("#   Track                           Duration   Result             Processed")
    print("--  ------------------------------  --------   ----------------   ---------------")
    _TABLE_HEADER_PRINTED = True

def print_table_row(idx: int, title: str, dur: str, label: str, conf: int, percent: int,
                    note: str = ""):
    title = unicodedata.normalize("NFC", title or "")

    def safe_console(s: str) -> str:
        try:
            encoding = sys.stdout.encoding or "utf-8"
            return s.encode(encoding, errors="replace").decode(encoding, errors="replace")
        except Exception:
            return s.encode("cp1251", errors="replace").decode("cp1251", errors="replace")

    if label == "error":
        result = f"ERROR: {note}" if note else "ERROR"
    elif label == "UNKNOWN":
        result = "UNKNOWN"
    elif label == "SPECTRUM":
        result = "SPECTRUM"
    else:
        if conf < 100:
            result = f"{label}: {conf:>3}%"
        else:
            result = f"{label}:{conf:>4}%"

    if percent < 100:
        percent_str = f" {percent:>3}%"
    else:
        percent_str = f"{percent:>4}%"

    # Use terminal display-cell width rather than Python character count so
    # CJK/wide Unicode titles do not shift the following columns.
    title_safe = _truncate_visible(safe_console(title), 30, suffix="...")
    title_column = pad_unicode(title_safe, 30)
    result_safe = pad_unicode(safe_console(result), 16)

    print(f"{idx:<3} {title_column}  {dur:<8}   {result_safe}  -{percent_str}")

def emit_protocol(line: str):
    if not CFG.protocol_enabled:
        return
    with _PROTOCOL_LOCK:
        sys.stdout.write(line + "\n")
        sys.stdout.flush()

def emit_track_start(index: int, filename: str, emit):
    emit(f"@TRACK_START|{index}|{filename}")

def emit_track_progress(index: int, percent: int, emit):
    emit(f"@TRACK_PROGRESS|{index}|{percent}")


def emit_track_warn(index: int, code: str, emit):
    """Emit a non-fatal track warning before its DONE event; older launchers ignore it."""
    emit(f"@TRACK_WARN|{index}|{code}")

def emit_track_done(index: int, label: str, confidence: float, emit):
    emit(f"@TRACK_DONE|{index}|{label}|{confidence:.0f}")

def emit_track_spectro(index: int, emit):
    """A PNG for this track has just been written (sent before the track's DONE line)."""
    emit(f"@TRACK_SPECTRO|{index}")

def emit_track_report(path, emit):
    """Full path of the HTML report just written for a folder (the launcher offers one per folder)."""
    emit(f"@TRACK_REPORT|{path}")


# ------------------------------------------------------------------
# Takc.exe notice
# ------------------------------------------------------------------

_TAKC_REQUIRED_NOTICE_LOCK = threading.Lock()
_TAKC_REQUIRED_NOTICE_SENT = False


def notify_takc_required(src: Path, takc_cmd: str, emit) -> None:
    """Notify the launcher once when FFmpeg explicitly rejects a TAK codec type.

    Normal analysis uses the existing line protocol on stdout. The isolated
    binary Preview uses stdout for AWSP, so its notification is sent on stderr.
    """
    global _TAKC_REQUIRED_NOTICE_SENT
    if src.suffix.lower() != ".tak" or Path(takc_cmd).is_file():
        return
    with _TAKC_REQUIRED_NOTICE_LOCK:
        if _TAKC_REQUIRED_NOTICE_SENT:
            return
        _TAKC_REQUIRED_NOTICE_SENT = True

    source_path = str(src)
    if CFG.protocol_enabled:
        emit(f"@TAK_REQUIRED|{source_path}")
    else:
        try:
            sys.stderr.write(f"AW_TAK_REQUIRED|{source_path}\n")
            sys.stderr.flush()
        except Exception:
            logger.debug("Ignored error in _notify_takc_required", exc_info=True)
    logger.warning(
        "FFmpeg does not implement this TAK codec type and Takc.exe is missing: %s",
        src,
    )
