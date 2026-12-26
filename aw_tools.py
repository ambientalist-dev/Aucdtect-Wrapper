"""External tools and files: tool lookup, path fallbacks, hashing and file names."""
from __future__ import annotations

import ctypes
import hashlib
import logging
import os
import re
import shutil
import sys
import time
import unicodedata
from pathlib import Path

from aw_config import CFG, RC_TIMEOUT
from aw_winargs import _rewrite_path_args, _to_extended_windows_path

logger = logging.getLogger("aucdtect_wrapper")


def _resolve_tool(file_name: str, tools_path: Path, base_path: Path) -> Path:
    """Locate one external helper: <tools_path>\\<file_name> first, then <base_path>.
    Every tool is resolved on its own. When it is in neither place, the tools\\ path
    is returned, so a "missing" message names the recommended location."""
    for folder in (tools_path, base_path):
        candidate = folder / file_name
        try:
            if candidate.is_file():
                return candidate
        except OSError:
            pass
    return tools_path / file_name


def check_tool_available(name_or_path):
    try:
        p = Path(name_or_path)
        if p.exists():
            return True
        return shutil.which(str(name_or_path)) is not None
    except Exception:
        return False


def _get_short_path(s: str) -> str:
    """8.3 short path (Windows only). The buffer is sized with a first call, so
    paths longer than 260 chars are converted too."""
    try:
        if not s or os.name != "nt":
            return s
        f = ctypes.windll.kernel32.GetShortPathNameW
        f.argtypes = [ctypes.c_wchar_p, ctypes.c_wchar_p, ctypes.c_uint]
        f.restype = ctypes.c_uint
        src = _to_extended_windows_path(s) if len(s) >= 240 else s
        need = f(src, None, 0)
        if not need:
            return s
        buf = ctypes.create_unicode_buffer(need + 1)
        res = f(src, buf, need + 1)
        if res and res <= need:
            out = buf.value
            if len(out) < 240:
                if out.startswith("\\\\?\\UNC\\"):
                    out = "\\\\" + out[8:]
                elif out.startswith("\\\\?\\"):
                    out = out[4:]
            return out
    except Exception:
        logger.debug("Ignored error in _get_short_path", exc_info=True)
    return s


def run_cmd_try_extended(cmd_list, timeout=300, progress=None, *,
                         run_cmd, get_short_path, retry_max_seconds: float):
    if CFG.skip_path_fallbacks or sys.platform != "win32":
        return run_cmd(cmd_list, timeout=timeout, progress=progress)

    t0 = time.monotonic()
    rc, out, err = run_cmd(cmd_list, timeout=timeout, progress=progress)
    if rc == 0:
        return rc, out, err

    logger.debug("run_cmd_try_extended: plain path failed (rc=%s): %s", rc, cmd_list)

    if rc == RC_TIMEOUT or (time.monotonic() - t0) > retry_max_seconds:
        return rc, out, err

    last = (rc, out, err)
    for name, build in (("extended-length", _to_extended_windows_path),
                        ("8.3 short", get_short_path)):
        try:
            new_cmd, changed = _rewrite_path_args(cmd_list, build)
            if not changed:
                continue
            t1 = time.monotonic()
            rc2, out2, err2 = run_cmd(new_cmd, timeout=timeout, progress=progress)
            if rc2 == 0:
                logger.debug("run_cmd_try_extended: %s path fallback succeeded", name)
                return rc2, out2, err2
            last = (rc2, out2, err2)
            # A timeout, or any attempt that ran for a while, means the
            # failure is not a path problem: stop, and report THIS result
            # (so a timeout is reported as a timeout).
            if rc2 == RC_TIMEOUT or (time.monotonic() - t1) > retry_max_seconds:
                break
        except Exception as e:
            logger.debug("run_cmd_try_extended: %s path fallback errored: %s", name, e)

    return last


def sha256_file(path: Path, task_id=None, *, on_hash_failed) -> str:
    h = hashlib.sha256()
    try:
        with open(path, "rb") as f:
            for chunk in iter(lambda: f.read(1024 * 1024), b""):
                h.update(chunk)
        return h.hexdigest().upper()
    except Exception as e:
        # An unhashable file gets an all-zero digest instead of aborting the batch.
        logger.warning("sha256_file: could not hash %s, using sentinel digest: %s", path, e)
        if task_id is not None:
            on_hash_failed(task_id)
        return "0"*64


def safe_mkdir(p: Path):
    try:
        p.mkdir(parents=True, exist_ok=True)
    except Exception as e:
        logger.debug("safe_mkdir: could not create %s: %s", p, e)


def sanitize_filename(name: str, max_len: int = 240, replace_char: str = "_") -> str:
    # None is treated like an empty name (-> "unnamed").
    if name is None:
        name = ""
    name = unicodedata.normalize("NFKC", str(name))
    name = re.sub(r'[ ]+$', '', name)
    name = re.sub(r'\.+$', replace_char, name)
    name = re.sub(r'[<>:"/\\\\|?*\x00-\x1F]', replace_char, name)
    name = re.sub(r'\s+', ' ', name)
    name = re.sub(rf'{re.escape(replace_char)}+', replace_char, name)
    name = name.strip()
    if not name:
        return "unnamed"
    if len(name) > max_len:
        name = name[:max_len]
    return name


def build_spectrogram_names(files: list) -> dict:
    """Map each source file to a unique PNG file name.

    Files that share a stem but differ in extension (e.g. "01 - Song.flac"
    and "01 - Song.mp3") must not overwrite each other's PNG. A stem that is
    unique within the batch keeps the plain "<stem>.png"; a colliding stem gets
    the source extension appended to every member of the group:
    "<stem> (FLAC).png", "<stem> (MP3).png".
    Comparison is case-insensitive because Windows file names are.
    """
    groups = {}
    for p in files:
        groups.setdefault(p.stem.lower(), []).append(p)

    names = {}
    used = set()
    for group in groups.values():
        for p in group:
            if len(group) == 1:
                name = f"{p.stem}.png"
            else:
                name = f"{p.stem} ({p.suffix.lstrip('.').upper()}).png"
            # Last-resort guard (e.g. "a.FLAC" and "a.flac" in one batch)
            candidate, n = name, 2
            while candidate.lower() in used:
                candidate = f"{Path(name).stem} #{n}.png"
                n += 1
            used.add(candidate.lower())
            names[p] = candidate
    return names