"""Locale-aware report dates."""
from __future__ import annotations

import ctypes
import sys


_MONTHS_EN = ("Jan", "Feb", "Mar", "Apr", "May", "Jun",
              "Jul", "Aug", "Sep", "Oct", "Nov", "Dec")


def _system_date_order() -> str:
    """Field order of the OS short date: "MDY", "DMY" or "YMD".

    Follows the user's regional settings; any failure means "YMD"."""
    try:
        if sys.platform == "win32":
            LOCALE_IDATE = 0x00000021   # 0 = M-D-Y, 1 = D-M-Y, 2 = Y-M-D
            buf = ctypes.create_unicode_buffer(8)
            if ctypes.windll.kernel32.GetLocaleInfoEx(None, LOCALE_IDATE, buf, len(buf)):
                return {"0": "MDY", "1": "DMY", "2": "YMD"}.get(buf.value.strip(), "YMD")
            return "YMD"
        import locale
        previous = locale.setlocale(locale.LC_TIME)
        try:
            locale.setlocale(locale.LC_TIME, "")
            fmt = locale.nl_langinfo(locale.D_FMT)
        finally:
            locale.setlocale(locale.LC_TIME, previous)
        pos = {}
        for key, codes in (("D", ("%d", "%e")), ("M", ("%m", "%b", "%B")), ("Y", ("%Y", "%y"))):
            hits = [fmt.find(c) for c in codes if fmt.find(c) >= 0]
            if not hits:
                return "YMD"
            pos[key] = min(hits)
        return "".join(sorted(pos, key=pos.get))
    except Exception:
        return "YMD"


def _format_report_date(d) -> str:
    """Date in the user's regional field order. Numeric month-first/day-first
    dates are ambiguous across regions (03/04/2026), so the month is written
    as an English abbreviation unless the order is year-first (ISO, unambiguous)."""
    order = _system_date_order()
    mon = _MONTHS_EN[d.month - 1]
    if order == "DMY":
        return f"{d.day:02d} {mon} {d.year}"
    if order == "MDY":
        return f"{mon} {d.day:02d}, {d.year}"
    return f"{d:%Y-%m-%d}"
