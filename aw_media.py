"""Source format details and display titles."""
from __future__ import annotations

from dataclasses import dataclass
from aw_config import (_COMPANDED_PCM_CODECS, _LOSSLESS_DEPTH_CODECS, _PCM_NAME_DEPTH_RE, _PREFIX_BRACKET_RE, _PREFIX_DISC_RE, _PREFIX_NUMBER_RE, _PREFIX_VINYL_RE)
from pathlib import Path
import logging

logger = logging.getLogger("aucdtect_wrapper")


def _is_dts_hd_ma_profile(profile: str | None) -> bool:
    value = str(profile or "").strip().upper().replace("_", " ")
    return ("DTS-HD MA" in value or "MASTER AUDIO" in value or "XLL" in value)


def _ffprobe_depth_field(stream: dict, key: str) -> int:
    try:
        bits = int(stream.get(key) or 0)
    except (TypeError, ValueError, OverflowError):
        return 0
    return bits if bits > 0 else 0


def _source_bit_depth(raw_codec_name, profile, stream):
    """Return a trustworthy source bit depth using the shared AW/C# policy.

    Returns (bits, is_float, kind):
        "depth" - trustworthy source depth (bits > 0)
        "pcm"   - linear PCM whose depth is unknown
        "dsd"   - DSD (no linear depth)
        "none"  - nothing trustworthy (lossy, companded PCM, unknown codec)

    Never infers source depth from the decoded sample_fmt. The one use of
    sample_fmt is to distinguish 32-bit float WavPack from integer WavPack.
    """
    codec = str(raw_codec_name or "").strip().upper()
    if codec.startswith("DSD_") or codec == "DST":
        return 0, False, "dsd"

    raw = _ffprobe_depth_field(stream, "bits_per_raw_sample")
    sample = _ffprobe_depth_field(stream, "bits_per_sample")
    coded = _ffprobe_depth_field(stream, "bits_per_coded_sample")

    if codec.startswith("PCM_"):
        if codec in _COMPANDED_PCM_CODECS:
            return 0, False, "none"

        name_bits = 0
        is_float = False
        match = _PCM_NAME_DEPTH_RE.match(codec)
        if match:
            name_bits = int(match.group(2))
            is_float = match.group(1) == "F" and name_bits > 0

        # Floating-point PCM: the codec name is authoritative (matches the C# launcher).
        if is_float:
            return name_bits, True, "depth"

        # Integer PCM: raw -> sample -> codec name -> coded (same order as the C# launcher).
        for bits in (raw, sample, name_bits, coded):
            if bits > 0:
                return bits, False, "depth"
        return 0, False, "pcm"

    if codec in _LOSSLESS_DEPTH_CODECS:
        for bits in (raw, sample, coded):
            if bits > 0:
                is_float = (
                    codec == "WAVPACK"
                    and bits == 32
                    and str(stream.get("sample_fmt") or "").lower() in ("flt", "fltp")
                )
                return bits, is_float, "depth"
        return 0, False, "none"

    if codec in {"DCA", "DTS"} and _is_dts_hd_ma_profile(profile):
        # Only the XLL extension's raw depth is trustworthy; sample/coded
        # can describe the lossy core rather than the MA extension.
        return (raw, False, "depth") if raw > 0 else (0, False, "none")

    return 0, False, "none"


def _musepack_sv8_stream_info(path: Path):
    """Return (total_samples, sample_rate) from a Musepack SV8 stream header, or None.

    FFmpeg's mpc8 demuxer divides the sample count by the audio block length
    (1, 4, 16 or 64 frames of 1152 samples, chosen by the encoder), so FFprobe
    truncates the duration to whole blocks; with the common 64-frame block it
    can be up to about 1.7 s short. The exact count is stored in the SH packet.
    A missing or unreadable SH packet (SV7, a file cut before the header,
    unknown layout) returns None and the FFprobe duration is used unchanged.
    This is a duration lookup only, not an integrity check of the whole stream.
    """
    rates = (44100, 48000, 37800, 32000)

    def read_varint(fh):
        value = 0
        for _ in range(9):
            raw = fh.read(1)
            if not raw:
                raise EOFError
            value = (value << 7) | (raw[0] & 0x7F)
            if not raw[0] & 0x80:
                return value
        raise ValueError("varint too long")

    try:
        with open(path, "rb") as fh:
            head = fh.read(10)
            skip = 0
            if head[:3] == b"ID3" and len(head) == 10:
                skip = 10 + ((head[6] & 0x7F) << 21 | (head[7] & 0x7F) << 14
                             | (head[8] & 0x7F) << 7 | (head[9] & 0x7F))
                if head[5] & 0x10:
                    skip += 10
            fh.seek(skip)
            if fh.read(4) != b"MPCK":
                return None
            for _ in range(8):
                key = fh.read(2)
                if len(key) != 2:
                    return None
                start = fh.tell()
                size = read_varint(fh)
                size_len = fh.tell() - start
                payload_len = size - 2 - size_len
                if payload_len < 0 or payload_len > 1024:
                    return None
                if key != b"SH":
                    if key in (b"AP", b"SE"):
                        return None
                    fh.seek(payload_len, 1)
                    continue
                payload = fh.read(payload_len)
                if len(payload) != payload_len or payload_len < 9:
                    return None
                if payload[4] != 8:
                    return None
                pos = 5

                def take_varint():
                    nonlocal pos
                    value = 0
                    for _ in range(9):
                        byte = payload[pos]
                        pos += 1
                        value = (value << 7) | (byte & 0x7F)
                        if not byte & 0x80:
                            return value
                    raise ValueError("varint too long")

                samples = take_varint()
                take_varint()  # silence samples at the beginning
                rate = rates[payload[pos] >> 5]
                if samples <= 0:
                    return None
                return int(samples), int(rate)
    except Exception as exc:
        logger.debug("_musepack_sv8_stream_info: %s: %s", path, exc)
    return None


# ------------------------------------------------------------------
# Track title: filename prefix stripping
# ------------------------------------------------------------------
# Removes a leading track-numbering prefix from a filename stem to get the
# display title. Only the very beginning of the name is ever examined; digits
# inside the title are never touched. The file itself is never renamed.
#
# Recognised prefixes (case-insensitive where letters are involved):
#   plain number    01 - Song | 01. Song | 01) Song | 01_Song | 01-Song | 01 Song
#   bracketed       [01] Song | (01) Song | [01] - Song
#   disc + track    CD2-05 Track | CD 1-05 Song | cd1-05 Song | Disc 2 - 05. Song
#   vinyl           A1. Intro | B2 - Song  (side A-F; needs a punctuation separator)
#
# Ambiguity rules (a number can also be the first word of a real title):
#   * 4+ digit numbers are never a track number ("2001 A Space Odyssey").
#   * With punctuation after it, up to 3 digits are a track number ("100. Song").
#   * With only whitespace after it, 1-2 digits, or 3 digits with a leading zero
#     ("001 Song"), are a track number; "100 Days of Silence" is kept intact.
#   * A tight separator followed directly by a digit is not a prefix
#     ("3.14 Pi", "1-800 Song").
#   * Exactly one separator is removed, so "01--Song" -> "-Song" (the second
#     dash is assumed to belong to the title). "01-Song", "01 - Song" and
#     "01 -Song" all give "Song".
#   * If nothing would be left, the original name is returned.


def _prefix_title_if_valid(sep: str, title: str):
    """Common guard: nothing left, or a tight separator glued to a digit."""
    title = title.strip()
    if not title:
        return None
    if not sep[-1:].isspace() and title[:1].isdigit():
        return None
    return title


def _strip_track_prefix(raw_title: str):
    """Return the title without its numbering prefix, or None if there is none."""
    m = _PREFIX_BRACKET_RE.match(raw_title)
    if m:
        return m.group("title").strip() or None

    for pattern in (_PREFIX_DISC_RE, _PREFIX_VINYL_RE):
        m = pattern.match(raw_title)
        if m:
            return _prefix_title_if_valid(m.group("sep"), m.group("title"))

    m = _PREFIX_NUMBER_RE.match(raw_title)
    if m:
        num, sep = m.group("num"), m.group("sep")
        if sep.strip():                      # punctuation separator
            allowed = len(num) <= 3
        else:                                # whitespace only
            allowed = len(num) <= 2 or (len(num) == 3 and num.startswith("0"))
        if allowed:
            return _prefix_title_if_valid(sep, m.group("title"))
    return None


def derive_display_title(raw_title: str) -> str:
    """Display title for a filename stem, without a leading track number.

    Examples: "01 - Song" -> "Song", "[01] Song" -> "Song",
    "A1. Intro" -> "Intro", "CD2-05 Track" -> "Track",
    "100 Days of Silence" -> unchanged. Never returns an empty string for a
    non-empty input. Used for normal results and for error rows alike.
    """
    raw_title = raw_title or ""
    try:
        stripped = _strip_track_prefix(raw_title)
    except Exception as e:
        logger.debug("derive_display_title: failed for %r: %s", raw_title, e)
        stripped = None
    return stripped if stripped else raw_title


@dataclass(frozen=True)
class _SpectrogramAudioInfo:
    """Audio metadata shared by PNG export and the live preview."""
    sample_rate: int
    total_frames: int
    duration_sec: float
    channels: int
    format_ext: str
    bit_depth: str
    codec_name: str = ""
    stream_bitrate_kbps: float | None = None
    file_bitrate_kbps: float | None = None
    bitrate_basis: str = "file"
