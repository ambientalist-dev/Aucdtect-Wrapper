"""Windows path and command-line helpers."""
from __future__ import annotations

from pathlib import Path
import os


def _to_extended_windows_path(s: str) -> str:
    if not s:
        return s
    if not isinstance(s, str):
        s = str(s)
    if s.startswith('\\\\?\\'):
        return s
    if s.startswith('\\\\'):
        return '\\\\?\\UNC\\' + s.lstrip('\\')
    return '\\\\?\\' + s


def _looks_like_path(s: str) -> bool:
    return ("\\" in s) or ("/" in s) or (len(s) > 1 and s[1] == ":")


def _arg_exists(s: str) -> bool:
    try:
        if os.path.exists(s):
            return True
        ab = os.path.abspath(s)
        # Without LongPathsEnabled os.path.exists() is False for >259 chars
        # even though the file is there, so test the extended form too.
        return len(ab) >= 248 and os.path.exists(_to_extended_windows_path(ab))
    except Exception:
        return False


def _rewrite_path_args(cmd_list, build):
    """Rewrite existing file arguments (never argv[0], never plain options)
    with `build(abs_path)`. Returns (new_cmd, changed)."""
    new_cmd = list(cmd_list)
    changed = False
    for i, a in enumerate(cmd_list):
        if i == 0 or not isinstance(a, (str, Path)):
            continue
        s = str(a)
        if not _looks_like_path(s) or not _arg_exists(s):
            continue
        conv = build(os.path.abspath(s))
        if conv and conv != s:
            new_cmd[i] = conv
            changed = True
    return new_cmd, changed


def _split_windows_command_line(text: str) -> list:
    """Split a Windows command-line string with the CommandLineToArgvW / MSVC CRT
    rules (2n backslashes + quote -> n backslashes and a quote delimiter;
    2n+1 -> n backslashes and a literal quote; a doubled quote inside quotes is a
    literal quote), i.e. exactly how a cold launch of AW.exe would see its argv."""
    args = []
    cur = []
    in_quotes = False
    has_arg = False
    i = 0
    n = len(text)
    while i < n:
        ch = text[i]
        if ch == "\\":
            j = i
            while j < n and text[j] == "\\":
                j += 1
            run = j - i
            if j < n and text[j] == '"':
                cur.append("\\" * (run // 2))
                if run % 2:
                    cur.append('"')
                    i = j + 1
                else:
                    i = j
            else:
                cur.append("\\" * run)
                i = j
            has_arg = True
        elif ch == '"':
            if in_quotes and i + 1 < n and text[i + 1] == '"':
                cur.append('"')
                i += 2
            else:
                in_quotes = not in_quotes
                i += 1
            has_arg = True
        elif ch in " \t" and not in_quotes:
            if has_arg:
                args.append("".join(cur))
                cur = []
                has_arg = False
            i += 1
        else:
            cur.append(ch)
            has_arg = True
            i += 1
    if has_arg:
        args.append("".join(cur))
    return args
