# SPDX-License-Identifier: GPL-3.0-or-later
"""Matplotlib font-cache location (must be set before Matplotlib is imported)."""
from __future__ import annotations

import hashlib
import os
import shutil
import sys
import tempfile
import time

from aw_cleanup import _aw_system_temp_dir
from aw_config import (
    _MPL_CACHE_DIR_PREFIX,
    _MPL_CACHE_FONTLIST_MAX_AGE_DAYS,
    _MPL_CACHE_UNUSED_DIR_MAX_AGE_DAYS,
)


def _drop_matplotlib_hook_tmp_dir(previous: str) -> None:
    """Remove the empty tmpXXXXXXXX folder the PyInstaller matplotlib hook has
    just created under TEMP (the custom one, if set). Called in every mode, so
    light runs that never create AW_mpl_<pid> do not leave it behind either."""
    try:
        if (previous and getattr(sys, "frozen", False)
                and os.path.basename(previous).lower().startswith("tmp")
                and os.path.normcase(os.path.dirname(previous)) == os.path.normcase(tempfile.gettempdir())
                and os.path.isdir(previous) and not os.listdir(previous)):
            shutil.rmtree(previous, ignore_errors=True)
    except Exception:
        pass


def _mpl_data_paths_are_stable() -> bool:
    """True when Matplotlib's bundled data sits at the same path on every run: a source
    run, or a PyInstaller onedir build (sys._MEIPASS is the exe folder or its runtime
    subfolder, e.g. _internal). A onefile build unpacks to a fresh _MEI folder each
    time, so a font cache kept between runs would point at bundled fonts that no
    longer exist."""
    if not getattr(sys, "frozen", False):
        return True
    try:
        meipass = os.path.normcase(os.path.realpath(getattr(sys, "_MEIPASS", "") or ""))
        exe_dir = os.path.normcase(os.path.realpath(os.path.dirname(sys.executable)))
        return bool(meipass) and (meipass == exe_dir or meipass.startswith(exe_dir + os.sep))
    except Exception:
        return False


def _prune_unused_mpl_cache_dirs(base: str, keep: str) -> None:
    """Best effort: drop cache folders of other (older) builds that nobody has touched."""
    cutoff = time.time() - _MPL_CACHE_UNUSED_DIR_MAX_AGE_DAYS * 86400.0
    try:
        for name in os.listdir(base):
            path = os.path.join(base, name)
            if (name.startswith(_MPL_CACHE_DIR_PREFIX) and os.path.isdir(path)
                    and os.path.normcase(path) != os.path.normcase(keep)
                    and os.path.getmtime(path) < cutoff):
                shutil.rmtree(path, ignore_errors=True)
    except Exception:
        pass


def _mpl_cache_parent_dirs() -> list:
    """Folders that may hold the persistent cache, best first: %LOCALAPPDATA%\\Aucdtect Wrapper
    (not wiped by temp cleaners), then the real system temp folder as the fallback."""
    parents = []
    local = (os.environ.get("LOCALAPPDATA") or "").strip()
    try:
        if local and os.path.isdir(local):
            parents.append(os.path.join(local, "Aucdtect Wrapper"))
    except Exception:
        pass
    parents.append(_aw_system_temp_dir())
    return parents


def _persistent_mpl_cache_dir() -> str:
    """The shared, writable MPLCONFIGDIR for this build, or "" when a per-run folder
    must be used (onefile build, AW_MPL_CACHE=perrun, no writable folder).

    The cache lives in %LOCALAPPDATA%\\Aucdtect Wrapper\\AW_mplcache_<hash>; if that
    folder is unavailable or not writable, the same folder name is used in the system
    temp folder. The folder name carries a hash of the executable (path, size, mtime),
    so a new build starts with a clean cache. fontlist-*.json older than 14 days is
    deleted so fonts installed later are picked up. Concurrent first runs are safe:
    Matplotlib locks the cache file while it is being written."""
    if (os.environ.get("AW_MPL_CACHE") or "").strip().lower() in ("perrun", "off", "0"):
        return ""
    if not _mpl_data_paths_are_stable():
        return ""
    try:
        override = (os.environ.get("AW_MPL_CACHE_DIR") or "").strip()
        if override:
            candidates = [(override, "")]
        else:
            exe = os.path.realpath(sys.executable if getattr(sys, "frozen", False)
                                   else os.path.join(os.path.dirname(os.path.abspath(__file__)), "AW.py"))
            st = os.stat(exe)
            ident = "%s|%d|%d" % (os.path.normcase(exe), st.st_size, int(st.st_mtime))
            key = hashlib.sha1(ident.encode("utf-8", "replace")).hexdigest()[:12]
            candidates = [(os.path.join(parent, _MPL_CACHE_DIR_PREFIX + key), parent)
                          for parent in _mpl_cache_parent_dirs()]
    except Exception:
        return ""
    for target, base in candidates:
        try:
            fresh = not os.path.isdir(target)
            os.makedirs(target, exist_ok=True)
            probe = os.path.join(target, ".w%d" % os.getpid())
            with open(probe, "wb"):
                pass
            os.remove(probe)
            cutoff = time.time() - _MPL_CACHE_FONTLIST_MAX_AGE_DAYS * 86400.0
            for name in os.listdir(target):
                if name.startswith("fontlist-") and name.endswith(".json"):
                    path = os.path.join(target, name)
                    try:
                        if os.path.getmtime(path) < cutoff:
                            os.remove(path)
                    except OSError:
                        pass
            if fresh and base:
                _prune_unused_mpl_cache_dirs(base, target)
            return target
        except Exception:
            continue
    return ""


def _setup_matplotlib_config_dir() -> None:
    """Point MPLCONFIGDIR at a font-cache folder before Matplotlib is imported.

    Source runs and PyInstaller onedir builds share ONE persistent cache
    (AW_mplcache_<hash> in %LOCALAPPDATA%\\Aucdtect Wrapper, or in the system temp
    folder if that is unavailable): the font list is built once instead of on every
    launch. A onefile build unpacks to a new _MEI folder each run, so it uses a
    per-run folder AW_mpl_<pid>, removed at exit; folders left by killed runs are
    removed by cleanup_stale_mpl_dirs()."""
    try:
        previous = os.environ.get("MPLCONFIGDIR") or ""
        stable = _persistent_mpl_cache_dir()
        if stable:
            os.environ["MPLCONFIGDIR"] = stable
            _drop_matplotlib_hook_tmp_dir(previous)
            return
        import atexit
        target = os.path.join(_aw_system_temp_dir(), "AW_mpl_%d" % os.getpid())
        shutil.rmtree(target, ignore_errors=True)   # a recycled PID must not reuse an old cache
        os.makedirs(target, exist_ok=True)
        os.environ["MPLCONFIGDIR"] = target
        atexit.register(shutil.rmtree, target, ignore_errors=True)
        _drop_matplotlib_hook_tmp_dir(previous)
    except Exception:
        pass
