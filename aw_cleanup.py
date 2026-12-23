"""Removal of files left by crashed runs."""
from __future__ import annotations

from pathlib import Path
import ctypes
import os
import re
import shutil
import sys
import tempfile


def _aw_system_temp_dir() -> str:
    """The real system temp folder. When the launcher redirects TEMP/TMP to a custom
    folder it passes the original one in AW_SYSTEM_TEMP."""
    base = os.environ.get("AW_SYSTEM_TEMP") or ""
    try:
        if base and os.path.isdir(base):
            return base
    except Exception:
        pass
    return tempfile.gettempdir()


def _pid_alive(pid: int) -> bool:
    """True if a process with this PID is running (or cannot be told apart)."""
    if pid == os.getpid():
        return True
    try:
        if sys.platform == "win32":
            k32 = ctypes.WinDLL("kernel32", use_last_error=True)
            k32.OpenProcess.restype = ctypes.c_void_p
            k32.OpenProcess.argtypes = [ctypes.c_ulong, ctypes.c_int, ctypes.c_ulong]
            k32.GetExitCodeProcess.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_ulong)]
            k32.CloseHandle.argtypes = [ctypes.c_void_p]
            handle = k32.OpenProcess(0x1000, 0, pid)   # PROCESS_QUERY_LIMITED_INFORMATION
            if not handle:
                # ERROR_ACCESS_DENIED: the process exists, we just may not open it.
                return ctypes.get_last_error() == 5
            code = ctypes.c_ulong(0)
            ok = k32.GetExitCodeProcess(handle, ctypes.byref(code))
            k32.CloseHandle(handle)
            return (not ok) or code.value == 259        # STILL_ACTIVE
        os.kill(pid, 0)
        return True
    except ProcessLookupError:
        return False
    except Exception:
        return True   # unsure: treat as alive so nothing is deleted by mistake


_STALE_TEMP_WAV_RE = re.compile(r"^__aucdtect_(\d+)(?:_\d+)?_tmp(?:_ascii)?\.wav$")


def cleanup_stale_temp_wavs() -> int:
    """Delete temp WAVs left in the temp folder by runs that were killed
    (launcher Stop, closed window, crash, power loss) and so never reached
    their own cleanup. Only files whose owning PID is no longer running are
    removed, so a concurrently running instance is never touched."""
    removed = 0
    try:
        candidates = list(Path(tempfile.gettempdir()).glob("__aucdtect_*.wav"))
    except Exception:
        return 0
    for f in candidates:
        m = _STALE_TEMP_WAV_RE.match(f.name)
        if not m:
            continue
        try:
            pid = int(m.group(1))
        except ValueError:
            continue
        if _pid_alive(pid):
            continue
        try:
            f.unlink()
            removed += 1
        except Exception:
            pass
    return removed


_STALE_PREVIEW_DIR_RE = re.compile(r"^AW_spectro_preview_(\d+)_")


def cleanup_stale_preview_stores() -> int:
    """Remove raw-STFT cache folders left by preview processes that were killed
    (the launcher hard-kills the process tree when the preview window closes, so
    the process never reaches its own cleanup). Only folders whose owning PID is
    no longer running are removed."""
    removed = 0
    try:
        candidates = [d for d in Path(tempfile.gettempdir()).glob("AW_spectro_preview_*") if d.is_dir()]
    except Exception:
        return 0
    for d in candidates:
        m = _STALE_PREVIEW_DIR_RE.match(d.name)
        if not m or _pid_alive(int(m.group(1))):
            continue
        shutil.rmtree(d, ignore_errors=True)
        if not d.exists():
            removed += 1
    return removed


_STALE_MPL_DIR_RE = re.compile(r"^AW_mpl_(\d+)$")


def cleanup_stale_mpl_dirs() -> int:
    """Remove matplotlib cache folders left in the system temp folder by runs that
    were killed. Only folders whose owning PID is no longer running are removed."""
    removed = 0
    try:
        candidates = [d for d in Path(_aw_system_temp_dir()).glob("AW_mpl_*") if d.is_dir()]
    except Exception:
        return 0
    for d in candidates:
        m = _STALE_MPL_DIR_RE.match(d.name)
        if not m or _pid_alive(int(m.group(1))):
            continue
        shutil.rmtree(d, ignore_errors=True)
        if not d.exists():
            removed += 1
    return removed
