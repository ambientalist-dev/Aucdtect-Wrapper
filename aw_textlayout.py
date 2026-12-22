"""Unicode-aware report text layout."""
from __future__ import annotations

import logging
import re
import unicodedata

logger = logging.getLogger("aucdtect_wrapper")

try:
    from wcwidth import wcswidth
    _WCWIDTH_AVAILABLE = True
except Exception:
    _WCWIDTH_AVAILABLE = False
    logger.warning(
        "wcwidth is not available; using the approximate Unicode-width "
        "fallback. Report alignment and the canonical SHA-256 may differ "
        "from a pinned wcwidth==0.9.5 build."
    )



_ANSI_RE = re.compile(r'\x1b\[[0-9;]*[A-Za-z]')


def _strip_ansi(s: str) -> str:
    return _ANSI_RE.sub('', s or '')


def visible_width(s: str) -> int:
    if not s:
        return 0
    s = unicodedata.normalize("NFC", _strip_ansi(s))

    if _WCWIDTH_AVAILABLE:
        w = wcswidth(s)
        return w if w >= 0 else len(s)

    # Approximation of wcwidth, not a replacement; emergency path only.
    # The pinned wcwidth build performs contextual grapheme-width handling
    # that cannot be reproduced by this per-codepoint fallback.
    total = 0
    for ch in s:
        if unicodedata.category(ch) in ("Mn", "Me", "Cf"):
            continue
        total += 2 if unicodedata.east_asian_width(ch) in ("W", "F") else 1
    return total


def pad_unicode(s: str, width: int) -> str:
    if s is None:
        s = ""
    s = unicodedata.normalize("NFC", s)
    cur = visible_width(s)
    if cur >= width:
        return s
    return s + (" " * (width - cur))


def _truncate_visible(s: str, width: int, suffix: str = "...") -> str:
    """Truncate a string to a terminal display width without overrunning it."""
    s = unicodedata.normalize("NFC", s or "")
    if width <= 0:
        return ""
    if visible_width(s) <= width:
        return s

    suffix_width = visible_width(suffix)
    if suffix_width > width:
        suffix = ""
        suffix_width = 0

    limit = width - suffix_width
    pieces = []
    used = 0
    for char in s:
        char_width = visible_width(char)
        if char_width < 0:
            char_width = len(char)
        if used + char_width > limit:
            break
        pieces.append(char)
        used += char_width
    return "".join(pieces) + suffix


def wrap_delimited(text: str, delimiter: str = " | ", max_len: int = 110) -> list:
    """Greedily pack delimiter-separated parts into lines <= max_len.

    Used to wrap the "Source" field in the report header across
    multiple lines when it's too long for one.
    """
    if not text:
        return []

    parts = text.split(delimiter)
    lines = []
    current = ""
    for part in parts:
        candidate = part if not current else current + delimiter + part
        if len(candidate) <= max_len:
            current = candidate
        else:
            # Flush `current` only if it has content.
            if current:
                lines.append(current)
            current = part
    if current:
        lines.append(current)
    return lines


FOLDER_MAX_LINE = 80


def _split_folder_name_primary(folder_name: str):
    """Primary two-line split (spaces only). Returns [part1, part2] or None."""
    MAX_FOLDER_LINE = FOLDER_MAX_LINE
    MIN_SECOND_PART = 15
    MIN_AMPERSAND_FIRST_PART = 35
    MIN_DASH_FIRST_PART = 20
    AMPERSAND_BONUS = 12
    COMMA_BONUS = 6
    SECOND_LINE_IMBALANCE_PENALTY = 8
    MAX_UNUSUAL_UNICODE_RATIO = 0.20

    unusual_unicode_count = sum(
        1
        for char in folder_name
        if not (
            char.isalnum()
            or char.isspace()
            or char in ".,&'’()-+_!?"
        )
    )

    unusual_unicode_ratio = (
        unusual_unicode_count / len(folder_name)
        if folder_name
        else 0
    )

    if not (
        len(folder_name) > MAX_FOLDER_LINE
        and unusual_unicode_ratio <= MAX_UNUSUAL_UNICODE_RATIO
    ):
        return None

    candidates = []

    for split_pos, char in enumerate(folder_name):
        if char != " ":
            continue

        part1 = folder_name[:split_pos].rstrip()
        part2 = folder_name[split_pos + 1:].lstrip()

        if not part1 or not part2:
            continue

        if len(part1) > MAX_FOLDER_LINE or len(part2) > MAX_FOLDER_LINE:
            continue

        if len(part2) < MIN_SECOND_PART:
            continue

        ends_with_dash = part1.endswith("-")
        if ends_with_dash and len(part1) < MIN_DASH_FIRST_PART:
            continue

        starts_with_amp = part2.startswith("&")
        if starts_with_amp and len(part1) < MIN_AMPERSAND_FIRST_PART:
            continue

        score = abs(len(part1) - len(part2))

        if len(part2) > len(part1):
            score += SECOND_LINE_IMBALANCE_PENALTY

        if starts_with_amp:
            score -= AMPERSAND_BONUS

        if part1.endswith(","):
            score -= COMMA_BONUS

        candidates.append((score, split_pos, part1, part2))

    if not candidates:
        return None
    _, _, part1, part2 = min(candidates)
    return [part1, part2]


# Extra break points used only when the primary split found nothing: a space (dropped at the
# break) or the position right after one of these characters (the character stays on line 1).
_FOLDER_SOFT_BREAK_AFTER = "_,)]"


_FOLDER_HYPHEN_BREAK_AFTER = "-"


def _folder_break_points(text: str, allow_hyphen: bool):
    """Yield (cut, resume): text[:cut] ends line 1, text[resume:] starts line 2."""
    after = _FOLDER_SOFT_BREAK_AFTER + (_FOLDER_HYPHEN_BREAK_AFTER if allow_hyphen else "")
    for i, ch in enumerate(text):
        if ch == " ":
            yield i, i + 1
        elif ch in after and i + 1 < len(text) and text[i + 1] != " ":
            yield i + 1, i + 1


def _split_folder_name_extended(folder_name: str):
    """Fallback two-line split with more break points and no unusual-symbol limit."""
    MIN_PART_WIDTH = 8
    for allow_hyphen in (False, True):
        candidates = []
        for cut, resume in _folder_break_points(folder_name, allow_hyphen):
            part1 = folder_name[:cut].rstrip()
            part2 = folder_name[resume:].lstrip()
            if not part1 or not part2:
                continue
            w1, w2 = visible_width(part1), visible_width(part2)
            if w1 > FOLDER_MAX_LINE or w2 > FOLDER_MAX_LINE:
                continue
            if w1 < MIN_PART_WIDTH or w2 < MIN_PART_WIDTH:
                continue
            score = abs(w1 - w2)
            if w2 > w1:
                score += 8
            if part1.endswith(","):
                score -= 6
            # Avoid breaking inside an open bracket group such as "[FLAC 24bit | 96kHz]".
            if sum(part1.count(c) for c in "[({") > sum(part1.count(c) for c in "])}"):
                score += 30
            candidates.append((score, cut, part1, part2))
        if candidates:
            _, _, part1, part2 = min(candidates)
            return [part1, part2]
    return None


def _wrap_folder_name_by_width(text: str, width: int = FOLDER_MAX_LINE):
    """Last resort: any number of lines, each at most `width` display columns.

    Breaks at a space or after _ , ) ] - when one lies in the second half of the line;
    otherwise cuts at a character boundary (never between a base character and its combining
    marks). Nothing is dropped except the space at a break."""
    lines = []
    rest = text.strip()
    while rest and visible_width(rest) > width:
        used = 0
        cut = 0
        for k, ch in enumerate(rest):
            cw = visible_width(ch)
            if used + cw > width:
                break
            used += cw
            cut = k + 1
        if cut <= 0:
            cut = 1
        while cut < len(rest) and unicodedata.combining(rest[cut]):
            cut += 1
        best = None
        for k in range(cut + 1):
            if k >= len(rest):
                break
            ch = rest[k]
            if ch == " " and k > 0:
                best = (k, k + 1)
            elif ch in "_,)]-" and k + 1 <= cut and k + 1 < len(rest) and rest[k + 1] != " ":
                best = (k + 1, k + 1)
        if best is not None and best[0] >= cut // 2:
            line_end, resume = best
        else:
            line_end, resume = cut, cut
        line = rest[:line_end].rstrip()
        if not line:
            line, resume = rest[:cut], cut
        lines.append(line)
        rest = rest[resume:].lstrip()
    if rest:
        lines.append(rest)
    return lines


_FOLDER_DASH_TOKENS = ("-", "\u2013", "\u2014")


def _keep_dash_at_line_end_once(lines):
    """A standalone dash ("Artist - Album") never starts a continuation line: it stays at the end
    of the previous line, so the break falls after the dash, whichever level found it.
    If the dash does not fit there, it goes down together with the last word of the previous line."""
    out = list(lines)
    for i in range(1, len(out)):
        for dash in _FOLDER_DASH_TOKENS:
            if not (out[i].startswith(dash + " ") and len(out[i]) > len(dash) + 1):
                continue
            rest = out[i][len(dash) + 1:].lstrip()
            if not rest:
                break
            moved_prev = out[i - 1] + " " + dash
            if visible_width(moved_prev) <= FOLDER_MAX_LINE:
                out[i - 1], out[i] = moved_prev, rest
            elif " " in out[i - 1].strip():
                head, _, word = out[i - 1].rstrip().rpartition(" ")
                pulled = word + " " + out[i]
                if head.strip() and visible_width(pulled) <= FOLDER_MAX_LINE:
                    out[i - 1], out[i] = head.rstrip(), pulled
            break
    return out


def _keep_dash_at_line_end(lines):
    # Repeated so that several dash tokens in a row ("A - - B") all end up on the upper line.
    current = list(lines)
    for _ in range(4):
        updated = _keep_dash_at_line_end_once(current)
        if updated == current:
            break
        current = updated
    return current


def split_folder_name(folder_name: str):
    """Display lines for the Folder field of the log header (TXT and HTML share the result).

    1. a space-only two-line split;
    2. a two-line split with extra break points (_ , ) ] and, last, -);
    3. width-based wrapping into as many lines as needed.
    Afterwards a standalone dash is moved from the start of a line to the end of the previous one.
    A name that fits FOLDER_MAX_LINE both in characters and in display columns stays on one line."""
    if len(folder_name) <= FOLDER_MAX_LINE and visible_width(folder_name) <= FOLDER_MAX_LINE:
        return [folder_name]
    lines = (
        _split_folder_name_primary(folder_name)
        or _split_folder_name_extended(folder_name)
        or _wrap_folder_name_by_width(folder_name)
        or [folder_name]
    )
    return _keep_dash_at_line_end(lines)
