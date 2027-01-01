"""FLAC metadata inspection helpers."""
from __future__ import annotations

from pathlib import Path
import os
import struct


# CRC work is capped: only the last _FLAC_CRC_BUDGET bytes before the tag are examined, and the total
# number of bytes fed to CRC-16 over all candidate frame starts may not exceed that either. A frame
# larger than this (extreme multichannel hi-res) or too many false candidates give "unproven" = WARNING.
_FLAC_CRC_BUDGET = 256 * 1024


def _crc8_flac(data: bytes) -> int:
    crc = 0
    for byte in data:
        crc ^= byte
        for _ in range(8):
            crc = ((crc << 1) ^ 0x07) & 0xFF if crc & 0x80 else (crc << 1) & 0xFF
    return crc


_CRC16_FLAC_TABLE = []
for _i in range(256):
    _c = _i << 8
    for _ in range(8):
        _c = ((_c << 1) ^ 0x8005) & 0xFFFF if _c & 0x8000 else (_c << 1) & 0xFFFF
    _CRC16_FLAC_TABLE.append(_c)


def _crc16_flac(data: bytes) -> int:
    crc = 0
    table = _CRC16_FLAC_TABLE
    for byte in data:
        crc = ((crc << 8) & 0xFFFF) ^ table[(crc >> 8) ^ byte]
    return crc


def _read_flac_streaminfo(path: Path) -> tuple[int, int, int, int, bytes] | None:
    """Read the fixed-size STREAMINFO fields needed for a bit-exact PCM MD5 check.

    Returns (sample_rate, channels, bits_per_sample, total_samples, md5), or None
    when the native FLAC marker / first STREAMINFO block is absent or malformed.
    Only the 42-byte FLAC marker + metadata header + STREAMINFO payload is read.
    """
    try:
        with open(path, "rb") as handle:
            if handle.read(4) != b"fLaC":
                return None
            header = handle.read(4)
            if len(header) != 4 or (header[0] & 0x7F) != 0:
                return None
            if int.from_bytes(header[1:4], "big") != 34:
                return None
            block = handle.read(34)
            if len(block) != 34:
                return None
    except OSError:
        return None

    packed = int.from_bytes(block[10:18], "big")
    sample_rate = packed >> 44
    channels = ((packed >> 41) & 0x07) + 1
    bits_per_sample = ((packed >> 36) & 0x1F) + 1
    total_samples = packed & 0xFFFFFFFFF
    md5 = block[18:34]
    if not (0 < sample_rate <= 655350 and 1 <= channels <= 8 and 4 <= bits_per_sample <= 32):
        return None
    return sample_rate, channels, bits_per_sample, total_samples, md5


def _flac_metadata_chain_is_valid(path: Path) -> bool:
    """True when the metadata blocks fit the file and end with a last-block flag."""
    try:
        with open(path, "rb") as handle:
            size = os.fstat(handle.fileno()).st_size
            if handle.read(4) != b"fLaC":
                return False
            first = True
            while True:
                header = handle.read(4)
                if len(header) != 4:
                    return False
                block_type = header[0] & 0x7F
                # STREAMINFO comes first and only once; type 127 is forbidden.
                if block_type == 127 or (block_type == 0) != first:
                    return False
                end = handle.tell() + int.from_bytes(header[1:4], "big")
                if end > size:
                    return False
                handle.seek(end)
                first = False
                if header[0] & 0x80:
                    return True
    except OSError:
        return False


def _has_flac_picture_without_mime(path: Path) -> bool:
    """Return True for a structurally complete PICTURE block with an empty MIME field.

    Require non-empty image data that occupies the rest of the block. The matching
    FFmpeg diagnostic alone is never sufficient to downgrade a decode warning.
    """
    try:
        with open(path, "rb") as handle:
            if handle.read(4) != b"fLaC":
                return False
            while True:
                header = handle.read(4)
                if len(header) != 4:
                    return False
                is_last = bool(header[0] & 0x80)
                block_type = header[0] & 0x7F
                block_length = int.from_bytes(header[1:4], "big")
                block_end = handle.tell() + block_length

                if block_type == 6 and block_length >= 32:
                    if len(handle.read(4)) == 4:  # picture type
                        mime_length = handle.read(4)
                        if len(mime_length) == 4 and int.from_bytes(mime_length, "big") == 0:
                            description_raw = handle.read(4)
                            if len(description_raw) == 4:
                                description_length = int.from_bytes(description_raw, "big")
                                image_fields_start = handle.tell() + description_length
                                if image_fields_start + 20 <= block_end:
                                    handle.seek(image_fields_start)
                                    fields = handle.read(20)
                                    if len(fields) == 20:
                                        _width, _height, _depth, _colors, image_length = struct.unpack(
                                            ">IIIII", fields
                                        )
                                        if (image_length > 0
                                                and handle.tell() + image_length == block_end):
                                            return True

                handle.seek(block_end)
                if is_last:
                    return False
    except (OSError, ValueError, OverflowError):
        return False


def _flac_frame_header_length(buf: bytes, pos: int) -> int:
    """Length in bytes of a CRC-8-valid FLAC frame header starting at buf[pos], else 0."""
    try:
        if buf[pos] != 0xFF or (buf[pos + 1] & 0xFE) != 0xF8:
            return 0
        block_code = buf[pos + 2] >> 4
        rate_code = buf[pos + 2] & 0x0F
        if block_code == 0 or rate_code == 15 or (buf[pos + 3] & 0x01):
            return 0
        lead = buf[pos + 4]
        if lead < 0x80:
            number_len = 1
        elif 0xC0 <= lead < 0xFE:
            number_len = 2 + (lead >= 0xE0) + (lead >= 0xF0) + (lead >= 0xF8) + (lead >= 0xFC)
        elif lead == 0xFE:
            number_len = 7
        else:
            return 0
        length = 4 + number_len
        length += 1 if block_code == 6 else 2 if block_code == 7 else 0
        length += 1 if rate_code == 12 else 2 if rate_code in (13, 14) else 0
        if _crc8_flac(buf[pos:pos + length]) != buf[pos + length]:
            return 0
        return length + 1
    except IndexError:
        return 0


def _id3v1_follows_last_flac_frame(path: Path) -> bool:
    """True only when the file ends with a 128-byte ID3v1 tag ("TAG") and the bytes right before
    it end with a complete FLAC frame.

    "Complete frame" means: some earlier position holds a frame header with a valid CRC-8 and the
    CRC-16 over everything from that header up to the last two bytes before the tag equals those two
    bytes. Garbage between the last audio frame and the tag fails this (a random block cannot carry
    both CRCs; zero padding is rejected separately, see below), so FFmpeg's sync error is then not attributable to the tag alone. Only this one
    confirmed layout is recognised; ID3v2 and other trailers are not.
    """
    try:
        with open(path, "rb") as handle:
            handle.seek(0, os.SEEK_END)
            size = handle.tell()
            if size < 128 + 12:
                return False
            tag_start = size - 128
            handle.seek(tag_start)
            if handle.read(3) != b"TAG":
                return False
            start = max(0, tag_start - _FLAC_CRC_BUDGET)
            handle.seek(start)
            buf = handle.read(tag_start - start)
    except OSError:
        return False
    end = len(buf)
    if end < 12:
        return False
    if buf[end - 1] == 0:
        # FLAC's CRC-16 starts at 0 and has no final XOR, so zero bytes appended after a complete
        # frame still verify (a frame plus zero padding looks like a frame). A last byte of 0x00 is
        # therefore ambiguous: it is either zero padding or a frame whose CRC ends in 0x00 (1 in
        # 256). Treat it as unproven; the result is the conservative warning.
        return False
    stored_crc = (buf[end - 2] << 8) | buf[end - 1]
    budget = _FLAC_CRC_BUDGET
    pos = buf.rfind(b"\xff", 0, end - 8)
    while pos != -1:
        header_len = _flac_frame_header_length(buf, pos)
        if header_len and pos + header_len + 2 <= end:
            cost = end - 2 - pos
            if cost > budget:
                return False  # would exceed the CRC work cap: unproven, keep the warning
            budget -= cost
            if _crc16_flac(buf[pos:end - 2]) == stored_crc:
                return True
        pos = buf.rfind(b"\xff", 0, pos)
    return False


def _has_trailing_id3v1(path: Path) -> bool:
    """Kept for compatibility: see _id3v1_follows_last_flac_frame()."""
    return _id3v1_follows_last_flac_frame(path)
