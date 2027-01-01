"""Checks of FFmpeg decoding results."""
from __future__ import annotations

from aw_config import (TARGET_CHANNELS, TARGET_SR, _DECODE_FRAME_TOLERANCE, _FFMPEG_TRAILING_ID3V1_STDERR, _FLAC_AUDIO_ERROR_RE, _FLAC_PCM_MD5_INFO, _FLAC_PICTURE_MISSING_MIME_INFO, _FLAC_PICTURE_MISSING_MIME_RE, _FLAC_TRAILING_ID3V1_INFO, _SF_UNIMPLEMENTED, _SF_UNKNOWN_FRAMES)
from aw_md5_verify import extended_md5_streaminfo
from aw_flac import _has_flac_picture_without_mime, _flac_metadata_chain_is_valid, _id3v1_follows_last_flac_frame, _read_flac_streaminfo
from pathlib import Path
import hashlib
import logging
import re
import soundfile as sf
import threading
import wave

logger = logging.getLogger("aucdtect_wrapper")


_DECODE_WARNINGS_LOCK = threading.Lock()

# Non-fatal decode warnings for successfully converted source FLAC files.
# The warning never changes the auCDtect verdict; it only qualifies its reliability.
_DECODE_WARNINGS = {}
# Information (not a warning) for narrowly validated FLAC diagnostics:
# trailing ID3v1, empty-MIME PICTURE, or exact PCM / STREAMINFO MD5 match.
# See _flac_decode_diagnosis(). task_id -> report text.
_DECODE_INFO = {}
_SOURCE_INFO_WARNINGS = set()
# Tracks whose decode warning may be resolved by the optional full STREAMINFO MD5 check.
_MD5_CANDIDATES = set()


def _get_decode_warning(task_id) -> list:
    with _DECODE_WARNINGS_LOCK:
        return list(_DECODE_WARNINGS.get(task_id, []))


def _get_source_info_warning(task_id) -> bool:
    with _DECODE_WARNINGS_LOCK:
        return task_id in _SOURCE_INFO_WARNINGS


def _get_decode_info(task_id) -> str:
    with _DECODE_WARNINGS_LOCK:
        return _DECODE_INFO.get(task_id, "")


def _pop_decode_warning(task_id) -> list:
    with _DECODE_WARNINGS_LOCK:
        _SOURCE_INFO_WARNINGS.discard(task_id)
        _DECODE_INFO.pop(task_id, None)
        _MD5_CANDIDATES.discard(task_id)
        return _DECODE_WARNINGS.pop(task_id, [])


def _is_known_source_frames(source_frames) -> bool:
    """Whether a source frame count is a real, usable positive sample count."""
    try:
        value = int(source_frames)
    except (TypeError, ValueError, OverflowError):
        return False
    return 0 < value < _SF_UNKNOWN_FRAMES


def _first_ffmpeg_error_line(stderr_text: str) -> str:
    """Return a compact first FFmpeg error line, removing unstable object addresses."""
    for line in (stderr_text or "").splitlines():
        line = line.strip()
        if line:
            line = re.sub(r"\s@\s(?:0x)?[0-9a-fA-F]{6,}", "", line)
            return line[:180]
    return ""


def _expected_resampled_frames(source_frames: int, source_rate: int, target_rate: int | None = None) -> int | None:
    """Expected output frame count, rounded to the nearest frame; None if unknown."""
    try:
        source_frames = int(source_frames)
        source_rate = int(source_rate)
        target_rate = TARGET_SR if target_rate is None else int(target_rate)
        if not _is_known_source_frames(source_frames) or source_rate <= 0 or target_rate <= 0:
            return None
        # Integer half-up rounding avoids Python's ties-to-even behaviour.
        return (source_frames * target_rate + source_rate // 2) // source_rate
    except (TypeError, ValueError, OverflowError):
        return None


def _normalized_ffmpeg_lines(stderr_text: str) -> list:
    """All non-empty stderr lines, stripped, with unstable object addresses removed."""
    lines = []
    for line in (stderr_text or "").splitlines():
        line = line.strip()
        if line:
            lines.append(re.sub(r"\s@\s(?:0x)?[0-9a-fA-F]{6,}", "", line))
    return lines


def _flac_pcm_md5_matches_streaminfo(
    src: Path,
    wav_path: Path,
    source_frames: int,
    source_rate: int,
    source_channels: int,
) -> bool:
    """Verify a converted WAV against FLAC STREAMINFO without decoding again.

    This deliberately supports only FLAC sources that need no PCM transformation:
    16-bit, 44.1 kHz, stereo. The WAV must contain the exact same PCM format and
    sample count. Only the WAV data chunk is hashed; RIFF headers and metadata are
    excluded. Any unknown, transformed, incomplete or unreadable case is unproven.
    """
    streaminfo = _read_flac_streaminfo(src)
    if streaminfo is None:
        return False
    sample_rate, channels, bits_per_sample, total_samples, expected_md5 = streaminfo
    if (
        sample_rate != TARGET_SR
        or sample_rate != source_rate
        or channels != TARGET_CHANNELS
        or channels != source_channels
        or bits_per_sample != 16
        or total_samples <= 0
        or expected_md5 == bytes(16)
        or source_frames != total_samples
    ):
        return False

    try:
        with wave.open(str(wav_path), "rb") as pcm:
            if (
                pcm.getcomptype() != "NONE"
                or pcm.getframerate() != sample_rate
                or pcm.getnchannels() != channels
                or pcm.getsampwidth() != 2
                or pcm.getnframes() != total_samples
            ):
                return False

            digest = hashlib.md5(usedforsecurity=False)
            frames_read = 0
            bytes_per_frame = channels * 2
            while True:
                chunk = pcm.readframes(262144)
                if not chunk:
                    break
                if len(chunk) % bytes_per_frame:
                    return False
                frames_read += len(chunk) // bytes_per_frame
                if frames_read > total_samples:
                    return False
                digest.update(chunk)

            return frames_read == total_samples and digest.digest() == expected_md5
    except (OSError, EOFError, ValueError, wave.Error) as exc:
        logger.debug("FLAC PCM MD5 check could not read %s: %s", wav_path, exc)
        return False


def _flac_decode_diagnosis(src: Path, wav_path: Path, ffmpeg_stderr: str) -> tuple[list, bool, str]:
    """Return (decode warning reasons, source metadata problem, information text).

    This check runs only for FLAC. FFmpeg is invoked with -loglevel error, so
    stderr from an otherwise successful conversion is normally worth surfacing.
    The decoded WAV frame count is also checked against FLAC STREAMINFO, as
    exposed by libsndfile or, for bit depths libsndfile does not implement, read
    directly once the metadata block chain has been checked. Unreadable or
    incomplete source metadata is reported separately from a decode warning.

    FFmpeg stderr is either empty, matches one of the narrowly validated benign
    cases (information, no decode warning), or remains a warning. In addition to
    the existing ID3v1 and empty-MIME cases, the known terminal sync diagnostic can
    be informational when the temporary WAV's raw PCM matches the non-zero
    STREAMINFO MD5. This MD5 path is limited to 16-bit / 44.1 kHz / stereo FLAC
    whose PCM is passed through without resampling, bit-depth conversion or remixing.

    The trailing-ID3v1 case requires the tag at the very end of the file, directly
    after a complete CRC-verified FLAC frame, the exact known stderr lines, and
    a readable STREAMINFO with a known sample count. The missing-MIME PICTURE
    case requires exactly the known picture diagnostic and a structurally
    complete PICTURE block with an empty MIME field and non-empty image data.
    All informational cases require the converted frame count to match the expected
    STREAMINFO count within _DECODE_FRAME_TOLERANCE, with no source metadata
    problem. For the MD5 case, the STREAMINFO sample count must also be exact, its
    MD5 must be non-zero, and every WAV PCM parameter must match the source before
    the raw WAV data is hashed. Unknown or additional diagnostics, a failed or
    unavailable checksum, and any unsupported conversion keep the warning.
    """
    reasons = []
    source_info_problem = False
    stderr_lines = _normalized_ffmpeg_lines(ffmpeg_stderr)
    ffmpeg_message = _first_ffmpeg_error_line(ffmpeg_stderr)

    try:
        source_info = sf.info(str(src))
        source_frames = int(getattr(source_info, "frames", 0) or 0)
        source_rate = int(getattr(source_info, "samplerate", 0) or 0)
        source_channels = int(getattr(source_info, "channels", 0) or 0)
        if source_rate <= 0 or source_channels <= 0:
            source_info_problem = True
            logger.debug(
                "FLAC source metadata is incomplete for %s (frames=%s, rate=%s, channels=%s)",
                src, source_frames, source_rate, source_channels,
            )
    except Exception as exc:
        logger.debug("FLAC decode check: could not read FLAC source metadata for %s: %s", src, exc)
        source_frames = source_rate = source_channels = 0
        # libsndfile implements only 8/16/24-bit FLAC. Only its "unimplemented"
        # answer for another depth is expected; any other failure stays visible.
        streaminfo = _read_flac_streaminfo(src)
        if (getattr(exc, "code", None) == _SF_UNIMPLEMENTED
                and streaminfo is not None and streaminfo[2] not in (8, 16, 24)
                and _flac_metadata_chain_is_valid(src)):
            source_rate, source_channels, _bits, source_frames, _md5 = streaminfo
        else:
            source_info_problem = True

    # A zero STREAMINFO total-samples field can legitimately mean that the
    # exact stream length is unspecified. Do not call that a metadata failure;
    # compare frame counts only when a positive source frame count is available.
    frames_match = False
    expected_frames = _expected_resampled_frames(source_frames, source_rate)
    if expected_frames is not None:
        try:
            actual_frames = int(sf.info(str(wav_path)).frames)
        except Exception as exc:
            logger.debug("FLAC decode check: could not read converted WAV %s: %s", wav_path, exc)
            actual_frames = None
        if actual_frames is not None:
            if abs(actual_frames - expected_frames) > _DECODE_FRAME_TOLERANCE:
                reasons.append(
                    "decoded frame count differs from the source header "
                    f"(expected {expected_frames}, got {actual_frames} at {TARGET_SR} Hz)"
                )
            else:
                frames_match = True

    info = ""
    if stderr_lines:
        picture_mime_only = (
            len(stderr_lines) == 1
            and _FLAC_PICTURE_MISSING_MIME_RE.fullmatch(stderr_lines[0]) is not None
        )
        if (picture_mime_only and frames_match and not source_info_problem
                and _has_flac_picture_without_mime(src)):
            info = _FLAC_PICTURE_MISSING_MIME_INFO
        elif (tuple(stderr_lines) == _FFMPEG_TRAILING_ID3V1_STDERR
                and frames_match and not source_info_problem):
            if _id3v1_follows_last_flac_frame(src):
                info = _FLAC_TRAILING_ID3V1_INFO
            elif _flac_pcm_md5_matches_streaminfo(
                    src, wav_path, source_frames, source_rate, source_channels):
                info = _FLAC_PCM_MD5_INFO
            else:
                reasons.insert(0, "FFmpeg reported a decoding error: " + ffmpeg_message)
        else:
            reasons.insert(0, "FFmpeg reported a decoding error: " + ffmpeg_message)
    return reasons, source_info_problem, info


def _flac_decode_warning_reasons(src: Path, wav_path: Path, ffmpeg_stderr: str) -> tuple[list, bool]:
    """Return (decode warning reasons, source metadata problem); see _flac_decode_diagnosis()."""
    reasons, source_info_problem, _info = _flac_decode_diagnosis(src, wav_path, ffmpeg_stderr)
    return reasons, source_info_problem



def _is_extended_md5_candidate(src: Path, wav_path: Path, ffmpeg_stderr: str, reasons: list) -> bool:
    """Whether to offer the on-demand check. This never decodes anything.

    Only a single recognised FLAC audio-frame diagnostic qualifies. The
    temporary WAV must have the expected number of frames and STREAMINFO must
    carry a non-zero MD5. Metadata and attached-picture warnings do not qualify.
    """
    lines = _normalized_ffmpeg_lines(ffmpeg_stderr)
    if len(reasons) != 1 or not any(_FLAC_AUDIO_ERROR_RE.fullmatch(line) for line in lines):
        return False
    streaminfo = extended_md5_streaminfo(src)
    if streaminfo is None:
        return False
    sample_rate, channels, bits, total_samples, _md5 = streaminfo
    expected = _expected_resampled_frames(total_samples, sample_rate)
    try:
        actual = int(sf.info(str(wav_path)).frames)
    except Exception:
        return False
    if expected is None or abs(actual - expected) > _DECODE_FRAME_TOLERANCE:
        return False
    # The standard 16/44.1/stereo route already has its exact temporary-WAV
    # MD5 check; offer the extended pass only when that fast path is unavailable.
    if (tuple(lines) == _FFMPEG_TRAILING_ID3V1_STDERR
            and (sample_rate, channels, bits) == (TARGET_SR, TARGET_CHANNELS, 16)):
        try:
            return int(sf.info(str(src)).frames) != total_samples
        except Exception:
            return True
    return True


def _record_decode_warning(task_id, src: Path, wav_path: Path, ffmpeg_stderr: str) -> None:
    """Record a FLAC-only warning after a usable temporary WAV has been installed."""
    if task_id is None or src.suffix.lower() != ".flac":
        return
    try:
        reasons, source_info_problem, info = _flac_decode_diagnosis(src, wav_path, ffmpeg_stderr)
        md5_candidate = bool(reasons) and _is_extended_md5_candidate(src, wav_path, ffmpeg_stderr, reasons)
        with _DECODE_WARNINGS_LOCK:
            if reasons:
                _DECODE_WARNINGS[task_id] = reasons
            else:
                _DECODE_WARNINGS.pop(task_id, None)
            if info:
                _DECODE_INFO[task_id] = info
            else:
                _DECODE_INFO.pop(task_id, None)
            if source_info_problem:
                _SOURCE_INFO_WARNINGS.add(task_id)
            else:
                _SOURCE_INFO_WARNINGS.discard(task_id)
            if md5_candidate:
                _MD5_CANDIDATES.add(task_id)
            else:
                _MD5_CANDIDATES.discard(task_id)
    except Exception as exc:
        # The diagnostic itself must never turn a successful conversion into a failure.
        logger.debug("FLAC decode check failed for %s: %s", src, exc)
