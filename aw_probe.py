# SPDX-License-Identifier: GPL-3.0-or-later
"""Audio probing: FFprobe and libsndfile queries, codec names, duration, album tags.

Everything AW can replace at run time arrives in ProbeDeps, which AW builds for
each call.
"""
from __future__ import annotations

import json
import logging
import math
import os
import subprocess
import threading
from collections import OrderedDict
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path

import numpy as np

from aw_config import CODEC_DISPLAY, SUPPORTED_EXT, _DECODED_DURATION_CACHE_LIMIT
from aw_decode_check import _is_known_source_frames
from aw_media import _SpectrogramAudioInfo, _musepack_sv8_stream_info, _source_bit_depth

logger = logging.getLogger("aucdtect_wrapper")


@dataclass(frozen=True)
class ProbeDeps:
    ffprobe_cmd: str
    soundfile: object           # the soundfile module
    run_cmd: Callable          # run_cmd_try_extended
    stream_mono: Callable
    probe_stream: Callable
    read_album_opus: Callable
    packet_stats: Callable
    measure_frames: Callable


# ------------------------------------------------------------------
# Codec names
# ------------------------------------------------------------------


def _is_dts_hd_profile(profile: str | None) -> bool:
    return str(profile or "").strip().upper().startswith("DTS-HD")


def _display_codec_name(raw_codec_name: str | None, profile: str | None = None) -> str | None:
    raw = str(raw_codec_name or "").strip().upper()
    if not raw:
        return None
    profile_text = str(profile or "").strip()
    if raw in {"DCA", "DTS"} and _is_dts_hd_profile(profile_text):
        return profile_text
    return CODEC_DISPLAY.get(raw, raw)


# ------------------------------------------------------------------
# Streams and album tags
# ------------------------------------------------------------------


def read_album_from_opus(path: Path, *, deps: ProbeDeps) -> str | None:
    rc, out, err = deps.run_cmd(
        [
            deps.ffprobe_cmd,
            "-v", "quiet",
            "-show_entries", "format:streams",
            "-of", "json",
            str(path)
        ],
        timeout=5
    )

    if not out:
        return None

    data = json.loads(out)

    tags = data.get("format", {}).get("tags", {})
    for k, v in tags.items():
        if k.lower() == "album" and isinstance(v, str) and v.strip():
            return v.strip()

    for s in data.get("streams", []):
        tags = s.get("tags", {})
        for k, v in tags.items():
            if k.lower() == "album" and isinstance(v, str) and v.strip():
                return v.strip()

    return None


def probe_audio_stream(path: Path, *, deps: ProbeDeps):
    """Probe the first audio stream. For DSD, sample_rate is the bit rate / 8."""
    try:
        rc, out, err = deps.run_cmd(
            [
                deps.ffprobe_cmd,
                "-v", "error",
                "-select_streams", "a:0",
                "-show_entries", "stream=codec_name,profile,sample_rate,channels,sample_fmt,bits_per_raw_sample,bits_per_sample,bits_per_coded_sample",
                "-of", "json",
                str(path)
            ],
            timeout=15,
        )
        if rc != 0 or not out.strip():
            logger.debug(
                "probe_audio_stream: ffprobe failed for %s (rc=%s): %s",
                path, rc, err.strip() if err else "no output",
            )
            return None
        data = json.loads(out)
        streams = data.get("streams", [])
        if not streams:
            return None
        stream = streams[0]
        raw_codec_name = str(stream.get("codec_name") or "").upper()
        profile = str(stream.get("profile") or "").strip() or None
        codec_name = _display_codec_name(raw_codec_name, profile)
        if codec_name and codec_name.startswith("PCM_"):
            codec_name = "PCM"
        bits, is_float, depth_kind = _source_bit_depth(raw_codec_name, profile, stream)
        bit_depth = None
        if depth_kind == "depth":
            bit_depth = f"{bits}-bit Float" if is_float else f"{bits}-bit"
        # DSD: codec_name already identifies DSD; no numeric depth in the Source key.
        # Companded PCM / unknown PCM: no numeric depth here either.

        return {
            "codec_name": codec_name,
            "raw_codec_name": raw_codec_name.lower() or None,
            "profile": profile,
            "sample_rate": (
                int(stream["sample_rate"])
                if stream.get("sample_rate") is not None
                else None
            ),
            "channels": (
                int(stream["channels"])
                if stream.get("channels") is not None
                else None
            ),
            "bit_depth": bit_depth,
        }
    except (subprocess.SubprocessError, json.JSONDecodeError, OSError, ValueError) as e:
        logger.debug("probe_audio_stream: could not probe %s: %s", path, e)
        return None


# ------------------------------------------------------------------
# Metadata and audio duration
# ------------------------------------------------------------------


_DECODED_DURATION_CACHE = OrderedDict()
_DECODED_DURATION_CACHE_LOCK = threading.Lock()


def get_album_name_from_metadata(folder: Path, files: list | None = None, *, deps: ProbeDeps) -> str:
    album_names = {}

    if files is None:
        try:
            files = [
                p for p in sorted(folder.iterdir())
                if p.suffix.lower() in SUPPORTED_EXT and p.is_file()
            ]
        except Exception:
            files = []

    max_check = 5

    def _album_for_file(file_path: Path):
        try:
            if file_path.suffix.lower() == ".opus":
                return deps.read_album_opus(file_path) or None

            rc, out, err = deps.run_cmd(
                [
                    deps.ffprobe_cmd,
                    "-v", "quiet",
                    "-show_entries", "format_tags",
                    "-of", "json",
                    str(file_path)
                ],
                timeout=5
            )
            if rc != 0 or not out:
                return None

            data = json.loads(out)
            tags = data.get("format", {}).get("tags", {})
            tags_norm = {k.lower(): v for k, v in tags.items()}
            album_tag = tags_norm.get("album") or tags_norm.get("talb")
            if isinstance(album_tag, str) and album_tag.strip():
                return album_tag.strip()
        except Exception as e:
            logger.debug("get_album_name_from_metadata: tag read failed for %s: %s", file_path, e)
        return None

    candidates = list(files[:max_check])
    found = [_album_for_file(f) for f in candidates]

    for name in found:
        if name:
            album_names[name] = album_names.get(name, 0) + 1

    if not album_names:
        return folder.name

    if len(album_names) == 1:
        return next(iter(album_names))

    return folder.name

def _measure_decoded_audio_frames(path: Path, sample_rate: int, *, deps: ProbeDeps) -> tuple[int, float]:
    """Count decoded audio frames when the demuxer exposes no usable duration.

    The existing bounded FFmpeg-to-f32 stream is reused: samples are counted
    without creating a large temporary WAV or buffering the decoded track.
    The requested rate is the source rate from FFprobe, so this is a duration
    measurement, not a resampling operation.
    """
    sample_rate = int(sample_rate)
    if sample_rate <= 0:
        raise ValueError(f"invalid sample rate for decoded duration: {sample_rate}")

    stat = path.stat()
    cache_key = (
        os.path.normcase(os.path.abspath(str(path))),
        int(stat.st_size),
        int(getattr(stat, "st_mtime_ns", int(stat.st_mtime * 1_000_000_000))),
        sample_rate,
    )
    with _DECODED_DURATION_CACHE_LOCK:
        cached = _DECODED_DURATION_CACHE.get(cache_key)
        if cached is not None:
            _DECODED_DURATION_CACHE.move_to_end(cache_key)
            return cached

    frame_count = 0
    chunk_frames = max(16384, min(sample_rate * 4, 262144))
    for block in deps.stream_mono(path, sample_rate, chunk_frames):
        frame_count += int(np.asarray(block).size)

    if frame_count <= 0:
        raise RuntimeError(f"FFmpeg produced no decoded audio samples for {path}")

    result = (frame_count, frame_count / float(sample_rate))
    with _DECODED_DURATION_CACHE_LOCK:
        _DECODED_DURATION_CACHE[cache_key] = result
        _DECODED_DURATION_CACHE.move_to_end(cache_key)
        while len(_DECODED_DURATION_CACHE) > _DECODED_DURATION_CACHE_LIMIT:
            _DECODED_DURATION_CACHE.popitem(last=False)

    logger.debug(
        "duration derived from decoded PCM for %s: %d frames at %d Hz = %.6f s",
        path, frame_count, sample_rate, result[1],
    )
    return result


def get_audio_duration_seconds(path: Path, *, deps: ProbeDeps) -> float:
    """Return audio duration from metadata, packet timing, or decoded PCM for Shorten."""
    if path.suffix.lower() == ".mpc":
        sv8_info = _musepack_sv8_stream_info(path)
        if sv8_info is not None:
            return sv8_info[0] / float(sv8_info[1])

    try:
        info = deps.soundfile.info(str(path))
        frames = getattr(info, "frames", None)
        samplerate = getattr(info, "samplerate", None)

        if _is_known_source_frames(frames) and samplerate and samplerate > 0:
            return float(frames) / float(samplerate)

        # When libsndfile reports SF_COUNT_MAX, its derived duration is the same
        # sentinel divided by the sample rate, not a meaningful duration. Continue
        # to FFprobe/packet timing instead of returning an astronomically large value.
        if _is_known_source_frames(frames) and getattr(info, "duration", None) is not None:
            duration = float(info.duration)
            if math.isfinite(duration) and duration > 0.0:
                return duration

    except Exception as e:
        logger.debug("get_audio_duration_seconds: sf.info failed for %s: %s", path, e)

    format_duration_fallback = None
    ffprobe_sample_rate = 0
    try:
        rc, out, err = deps.run_cmd(
            [
                deps.ffprobe_cmd,
                "-v", "quiet",
                "-select_streams", "a:0",
                "-show_entries", "stream=duration,duration_ts,time_base,sample_rate:format=duration",
                "-of", "json",
                str(path)
            ],
            timeout=15
        )
        if rc == 0 and out.strip():
            data = json.loads(out)
            streams = data.get("streams") or []
            if streams:
                stream = streams[0]
                try:
                    ffprobe_sample_rate = int(stream.get("sample_rate") or 0)
                except (TypeError, ValueError, OverflowError):
                    ffprobe_sample_rate = 0
                try:
                    duration = float(stream.get("duration"))
                except (TypeError, ValueError, OverflowError):
                    duration = 0.0
                if not (math.isfinite(duration) and duration > 0.0):
                    try:
                        duration_ts = float(stream.get("duration_ts"))
                        num, den = (int(x) for x in str(stream.get("time_base", "")).split("/", 1))
                        duration = duration_ts * num / den if den else 0.0
                    except (TypeError, ValueError, ZeroDivisionError, OverflowError):
                        duration = 0.0
                if math.isfinite(duration) and duration > 0.0:
                    return duration
            try:
                duration = float(data.get("format", {}).get("duration"))
                if math.isfinite(duration) and duration > 0.0:
                    format_duration_fallback = duration
            except (TypeError, ValueError, OverflowError):
                pass
    except Exception as e:
        logger.debug("get_audio_duration_seconds: ffprobe fallback failed for %s: %s", path, e)

    # Raw MLP/TrueHD/LATM/LOAS streams may have no stream or container
    # duration, while their audio packets still carry usable timestamps.
    try:
        packet_duration, _ = deps.packet_stats(path)
        if packet_duration is not None and math.isfinite(packet_duration) and packet_duration > 0.0:
            return packet_duration
    except Exception as e:
        logger.debug("get_audio_duration_seconds: packet-duration fallback failed for %s: %s", path, e)

    if format_duration_fallback is not None:
        return format_duration_fallback

    # Shorten demuxers commonly expose sample_rate but no stream/container
    # duration or packet timestamps. Count its decoded PCM frames as a precise
    # fallback; this path is only used when all metadata-based methods failed.
    if path.suffix.lower() == ".shn" and ffprobe_sample_rate > 0:
        try:
            _frames, decoded_duration = deps.measure_frames(path, ffprobe_sample_rate)
            if math.isfinite(decoded_duration) and decoded_duration > 0.0:
                return decoded_duration
        except Exception as e:
            logger.debug(
                "get_audio_duration_seconds: decoded-PCM duration fallback failed for %s: %s",
                path, e,
            )

    logger.warning("get_audio_duration_seconds: could not determine duration for %s", path)
    return 0.0


def get_audio_format_for_resample_check(path: Path, *, deps: ProbeDeps):
    """
    Returns (channels, samplerate, is_pcm16) describing a file's native
    audio parameters, used only to decide whether ffmpeg's conversion
    step actually had to resample/convert bit depth for this file, as
    opposed to just decoding a container libsndfile can't parse at all
    (m4a -- ALAC/AAC).

    sf.info() can't open .m4a containers regardless of what's actually
    inside them, so without this fallback every ALAC file was counted
    as "needed resampling" even when it was already 16-bit/44.1kHz/
    stereo and only needed a container decode. Mirrors the sf.info ->
    ffprobe fallback already used in get_audio_duration_seconds().

    Lossy codecs (aac, mp3, opus, vorbis, ...) are deliberately never
    reported as is_pcm16=True here: they're always fully decoded by
    ffmpeg regardless of nominal sample rate, so they
    count toward resample_count.
    """
    try:
        info = deps.soundfile.info(str(path))
        subtype = (info.subtype or "").upper()
        return info.channels, info.samplerate, ("PCM_16" in subtype)
    except Exception as e:
        logger.debug("get_audio_format_for_resample_check: sf.info failed for %s: %s", path, e)

    rc, out, err = deps.run_cmd(
        [
            deps.ffprobe_cmd,
            "-v", "error",
            "-select_streams", "a:0",
            "-show_entries", "stream=sample_rate,channels,codec_name,sample_fmt",
            "-of", "json",
            str(path),
        ],
        timeout=10,
    )
    if rc != 0 or not out.strip():
        raise ValueError(
            f"ffprobe failed for resample check (rc={rc}): "
            f"{(err or '').strip()[:200]}"
        )
    data = json.loads(out)
    streams = data.get("streams", [])
    if not streams:
        raise ValueError("No audio streams found in ffprobe output")
    stream = streams[0]
    sr = int(stream["sample_rate"])
    ch = int(stream["channels"])
    codec = (stream.get("codec_name") or "").lower()
    sample_fmt = (stream.get("sample_fmt") or "").lower()
    # Lossless codecs that decode to plain 16-bit PCM need only a container decode, not a conversion.
    is_pcm16 = (
        codec in ("alac", "pcm_s16le", "pcm_s16be", "ape", "wavpack", "tta", "flac", "tak", "shorten", "mlp", "truehd", "wmalossless")
        and sample_fmt in ("s16", "s16p")
    )
    return ch, sr, is_pcm16


# ------------------------------------------------------------------
# Audio stream probing
# ------------------------------------------------------------------


def _probe_audio_packet_stats(
    src: Path,
    fallback_duration_sec: float | None = None,
    *,
    timeout_sec: float = 180.0,
    deps: ProbeDeps,
) -> tuple[float | None, float | None]:
    """Return (audio duration seconds, measured audio-packet bitrate in kbps).

    Packet timing is used only for the selected first audio stream. It is a
    fallback for raw/elementary formats that omit duration metadata, and avoids
    deriving audio duration from a longer video or other stream in a container.
    """
    cmd = [
        deps.ffprobe_cmd,
        "-v", "error",
        "-select_streams", "a:0",
        "-show_packets",
        "-show_entries", "packet=size,pts_time,dts_time,duration_time",
        "-of", "compact=p=0:nk=0",
        str(src),
    ]
    rc, output, error = deps.run_cmd(cmd, timeout=timeout_sec)
    if rc != 0 or not output.strip():
        logger.debug(
            "audio packet probe failed for %s (rc=%s): %s",
            src, rc, (error or "no packet output").strip()[:240],
        )
        return None, None

    total_packet_bytes = 0
    packet_count = 0
    min_start = None
    max_end = None
    duration_sum = 0.0
    positive_duration_count = 0
    min_timestamp = None
    max_timestamp = None

    for raw_line in output.splitlines():
        fields = {}
        for part in raw_line.strip().split("|"):
            if "=" not in part:
                continue
            key, value = part.split("=", 1)
            fields[key.strip()] = value.strip()

        try:
            packet_size = int(fields.get("size", ""))
        except (TypeError, ValueError, OverflowError):
            packet_size = 0
        if packet_size > 0:
            total_packet_bytes += packet_size
            packet_count += 1

        start = None
        for key in ("pts_time", "dts_time"):
            try:
                candidate = float(fields.get(key, ""))
                if math.isfinite(candidate):
                    start = candidate
                    break
            except (TypeError, ValueError, OverflowError):
                continue

        try:
            packet_duration = float(fields.get("duration_time", ""))
            if not math.isfinite(packet_duration) or packet_duration <= 0.0:
                packet_duration = None
        except (TypeError, ValueError, OverflowError):
            packet_duration = None

        if packet_duration is not None:
            duration_sum += packet_duration
            positive_duration_count += 1

        if start is not None:
            min_timestamp = start if min_timestamp is None else min(min_timestamp, start)
            max_timestamp = start if max_timestamp is None else max(max_timestamp, start)
            min_start = start if min_start is None else min(min_start, start)
            if packet_duration is not None:
                packet_end = start + packet_duration
                max_end = packet_end if max_end is None else max(max_end, packet_end)

    packet_duration_sec = None
    if min_start is not None and max_end is not None and max_end > min_start:
        packet_duration_sec = max_end - min_start
    elif positive_duration_count and duration_sum > 0.0:
        # Some elementary demuxers provide per-packet durations without PTS.
        packet_duration_sec = duration_sum
    elif min_timestamp is not None and max_timestamp is not None and max_timestamp > min_timestamp:
        # Last-resort timestamp span when packet duration_time is omitted.
        packet_duration_sec = max_timestamp - min_timestamp

    duration_for_rate = packet_duration_sec
    if fallback_duration_sec is not None:
        try:
            fallback = float(fallback_duration_sec)
            if math.isfinite(fallback) and fallback > 0.0:
                duration_for_rate = fallback
        except (TypeError, ValueError, OverflowError):
            pass

    rate_kbps = None
    if total_packet_bytes > 0 and packet_count > 0 and duration_for_rate and duration_for_rate > 0.0:
        candidate_rate = total_packet_bytes * 8.0 / duration_for_rate / 1000.0
        if math.isfinite(candidate_rate) and candidate_rate > 0.0:
            rate_kbps = candidate_rate

    if packet_duration_sec is not None or rate_kbps is not None:
        logger.debug(
            "audio packet stats for %s: duration=%s s, bitrate=%s kbps (%d packets, %d bytes)",
            src,
            f"{packet_duration_sec:.6f}" if packet_duration_sec is not None else "n/a",
            f"{rate_kbps:.3f}" if rate_kbps is not None else "n/a",
            packet_count,
            total_packet_bytes,
        )
    return packet_duration_sec, rate_kbps


_SF_INCOMPATIBLE = {
    ".mp4", ".m4a", ".aac", ".mp3", ".opus", ".ogg", ".mpg", ".wma",
    ".tta", ".tak", ".wv", ".alac", ".ape", ".dsf", ".dff",
    ".mka", ".mkv", ".ac3", ".eac3", ".ec3", ".dts", ".dtshd", ".thd", ".truehd", ".mlp",
    ".shn", ".mpc", ".mp1", ".mp2", ".w64", ".caf", ".avi", ".latm", ".loas",
    ".vob", ".m2ts", ".mts", ".ts",
}


@dataclass
class _Probed:
    """What one of the two probe branches learned about the source."""
    sample_rate: int
    channels: int
    duration_sec: float
    total_frames: int
    format_ext: str
    bit_depth: str
    codec_name: str
    stream_bitrate_kbps: float | None
    bitrate_basis: str
    packet_stats: tuple | None = None


def _open_soundfile(src: Path, ext: str, *, deps: ProbeDeps):
    """An open SoundFile with a known length, or None to use FFprobe instead."""
    sf_file = None
    if ext not in _SF_INCOMPATIBLE:
        try:
            sf_file = deps.soundfile.SoundFile(str(src))
        except Exception as e:
            # Some WAV containers carry compressed audio (for example MP2).
            # libsndfile may reject their fmt chunk even though FFmpeg can
            # demux and decode them; fall through to the existing FFprobe path.
            logger.debug(
                "_probe_audio_info: libsndfile could not open %s; falling back to ffprobe: %s",
                src, e,
            )

    if sf_file is not None:
        try:
            if not _is_known_source_frames(sf_file.frames):
                logger.debug(
                    "_probe_audio_info: libsndfile reports unknown total sample count for %s; using ffprobe",
                    src,
                )
                sf_file.close()
                sf_file = None
        except Exception as exc:
            logger.debug("_probe_audio_info: could not inspect libsndfile frame count for %s: %s", src, exc)
            try:
                sf_file.close()
            except Exception:
                logger.debug("Ignored error in _probe_audio_info", exc_info=True)
            sf_file = None
    return sf_file


def _info_from_soundfile(src: Path, ext: str, sf_file, *, deps: ProbeDeps) -> _Probed:
    codec_name = ext.lstrip(".").lower()
    stream_bitrate_kbps = None
    bitrate_basis = "file"
    with sf_file as f:
        sr = f.samplerate
        total_frames = f.frames
        duration_sec = total_frames / sr
        channels = f.channels

        fmt_ext = src.suffix.upper().lstrip(".")
        subtype = f.subtype.upper()
        pcm_bits = 0
        if "PCM_16" in subtype or "16" in subtype:
            bit_depth = "16-bit"
            pcm_bits = 16
        elif "PCM_24" in subtype or "24" in subtype:
            bit_depth = "24-bit"
            pcm_bits = 24
        elif "PCM_32" in subtype or "32" in subtype:
            bit_depth = "32-bit"
            pcm_bits = 32
        elif "FLOAT" in subtype:
            bit_depth = "32-bit Float"
            pcm_bits = 32
        elif "DOUBLE" in subtype:
            bit_depth = "64-bit Float"
            pcm_bits = 64
        elif subtype in ("PCM_U8", "PCM_S8"):
            bit_depth = "8-bit PCM"
            pcm_bits = 8
        else:
            bit_depth = subtype

        if ext == ".flac":
            codec_name = "flac"
        elif "PCM_16" in subtype:
            codec_name = "pcm_s16le"
        elif "PCM_24" in subtype:
            codec_name = "pcm_s24le"
        elif "PCM_32" in subtype:
            codec_name = "pcm_s32le"
        elif "FLOAT" in subtype:
            codec_name = "pcm_f32le"
        elif "DOUBLE" in subtype:
            codec_name = "pcm_f64le"

        if ext in {".aif", ".aiff"}:
            # libsndfile exposes the PCM subtype but not its byte order.
            # Ask FFprobe for AIFF/AIFC codec_name so big-endian AIFF is
            # not mislabeled as little-endian PCM in Preview.
            aiff_probe = deps.probe_stream(src)
            raw_probe_codec = (aiff_probe or {}).get("raw_codec_name")
            if raw_probe_codec and raw_probe_codec.startswith("pcm_"):
                codec_name = raw_probe_codec
            elif not raw_probe_codec:
                codec_name = ""

        if pcm_bits > 0 and ((codec_name or "").startswith("pcm_") or ext in {".wav", ".wave", ".aif", ".aiff", ".w64"}):
            stream_bitrate_kbps = float(sr * channels * pcm_bits) / 1000.0
            bitrate_basis = "pcm"
    return _Probed(
        sample_rate=sr, channels=channels, duration_sec=duration_sec, total_frames=total_frames,
        format_ext=fmt_ext, bit_depth=bit_depth, codec_name=codec_name,
        stream_bitrate_kbps=stream_bitrate_kbps, bitrate_basis=bitrate_basis,
    )


def _ffprobe_source(src: Path, *, deps: ProbeDeps) -> tuple[dict, dict]:
    """FFprobe JSON of the source and its first audio stream."""
    cmd = [
        deps.ffprobe_cmd,
        "-v", "error",
        "-select_streams", "a:0",
        "-show_entries", "stream=sample_rate,channels,duration,duration_ts,time_base,codec_name,profile,bits_per_raw_sample,bits_per_sample,bits_per_coded_sample,sample_fmt,bit_rate:format=duration,size,bit_rate",
        "-of", "json",
        str(src),
    ]

    # Same path fallbacks as other ffprobe calls; UTF-8 decoding; 30 s for cold disks.
    p_rc, p_out, p_err = deps.run_cmd(cmd, timeout=30)

    if p_rc != 0 or not p_out.strip():
        raise RuntimeError(
            f"ffprobe failed for {src.name}: {p_err.strip()[:200]}"
        )

    try:
        probe_data = json.loads(p_out)
    except json.JSONDecodeError as je:
        raise RuntimeError(
            f"ffprobe returned invalid JSON for {src.name}: {je}"
        )

    streams = probe_data.get("streams")
    if not streams:
        raise RuntimeError(
            f"ffprobe found no audio streams in {src.name}"
        )

    stream = streams[0]
    return probe_data, stream


def _ffprobe_duration(src: Path, ext: str, probe_data: dict, stream: dict, sr: int, *, deps: ProbeDeps):
    """(duration, exact frame count or None, packet statistics or None)."""
    raw_duration = stream.get("duration")
    try:
        duration_sec = float(raw_duration) if raw_duration is not None else 0.0
    except (ValueError, TypeError, OverflowError):
        duration_sec = 0.0

    # Some elementary streams expose duration_ts/time_base but omit the
    # decimal duration field. Prefer that exact stream-level value.
    if not (math.isfinite(duration_sec) and duration_sec > 0.0):
        try:
            duration_ts = float(stream.get("duration_ts"))
            num, den = (int(x) for x in str(stream.get("time_base", "")).split("/", 1))
            candidate_duration = duration_ts * num / den if den else 0.0
            if math.isfinite(candidate_duration) and candidate_duration > 0.0:
                duration_sec = candidate_duration
        except (TypeError, ValueError, ZeroDivisionError, OverflowError):
            pass
    packet_stats = None
    if not (math.isfinite(duration_sec) and duration_sec > 0.0):
        # Raw LATM/LOAS, MLP and TrueHD may have neither stream nor format
        # duration. Their audio packet timestamps/durations are the next
        # best source and are independent of any other stream in a mux.
        packet_stats = deps.packet_stats(src)
        packet_duration = packet_stats[0]
        if packet_duration is not None and math.isfinite(packet_duration) and packet_duration > 0.0:
            duration_sec = packet_duration

    if not (math.isfinite(duration_sec) and duration_sec > 0.0):
        try:
            format_duration = float((probe_data.get("format") or {}).get("duration"))
            if math.isfinite(format_duration) and format_duration > 0.0:
                duration_sec = format_duration
        except (TypeError, ValueError, OverflowError):
            pass

    decoded_total_frames = None
    if ext == ".mpc":
        # Exact SV8 sample count (FFprobe rounds the duration down to whole audio blocks).
        sv8_info = _musepack_sv8_stream_info(src)
        if sv8_info is not None and sv8_info[1] == int(sr):
            decoded_total_frames = sv8_info[0]
            duration_sec = sv8_info[0] / float(sv8_info[1])
    if not (math.isfinite(duration_sec) and duration_sec > 0.0) and ext == ".shn":
        try:
            decoded_total_frames, duration_sec = deps.measure_frames(src, sr)
        except Exception as e:
            logger.debug(
                "_probe_audio_info: decoded-PCM duration fallback failed for %s: %s",
                src, e,
            )

    if not (math.isfinite(duration_sec) and duration_sec > 0.0):
        raise RuntimeError(
            f"could not determine duration for {src.name} "
            f"(file may be corrupted, truncated, or use an "
            f"unsupported container) -- refusing to render a "
            f"blank spectrogram"
        )
    return duration_sec, decoded_total_frames, packet_stats


def _ffprobe_stream_bitrate(stream: dict) -> tuple[float | None, str]:
    stream_bitrate_kbps = None
    bitrate_basis = "file"
    raw_stream_rate = stream.get("bit_rate")
    try:
        raw_stream_rate = float(raw_stream_rate)
        if math.isfinite(raw_stream_rate) and raw_stream_rate > 0.0:
            stream_bitrate_kbps = raw_stream_rate / 1000.0
            bitrate_basis = "stream"
    except (TypeError, ValueError, OverflowError):
        stream_bitrate_kbps = None
    return stream_bitrate_kbps, bitrate_basis


def _info_from_ffprobe(src: Path, ext: str, *, deps: ProbeDeps) -> _Probed:
    probe_data, stream = _ffprobe_source(src, deps=deps)

    sr = int(stream["sample_rate"])
    channels = int(stream["channels"])
    duration_sec, decoded_total_frames, packet_stats = _ffprobe_duration(
        src, ext, probe_data, stream, sr, deps=deps)

    raw_codec_name = str(stream.get("codec_name") or ext.lstrip(".")).strip()
    codec_profile = str(stream.get("profile") or "").strip() or None
    codec_name = (_display_codec_name(raw_codec_name, codec_profile) or raw_codec_name).lower()
    total_frames = (
        int(decoded_total_frames)
        if decoded_total_frames is not None
        else int(duration_sec * sr)
    )

    fmt_ext = ext.lstrip(".").upper()
    stream_bitrate_kbps, bitrate_basis = _ffprobe_stream_bitrate(stream)
    codec_label = (_display_codec_name(raw_codec_name, codec_profile) or raw_codec_name).upper()
    if codec_label.startswith("DSD"):
        codec_label = "DSD"
    bit_depth = codec_label if codec_label else "lossy"

    _bits, _is_float, _depth_kind = _source_bit_depth(
        raw_codec_name, codec_profile, stream)
    if _depth_kind == "depth":
        bit_depth = f"{_bits}-bit Float" if _is_float else f"{_bits}-bit"
    elif _depth_kind == "pcm":
        bit_depth = "PCM"
    # "dsd": keep codec_label ("DSD"); "none": keep the codec label
    # (companded PCM shows the codec name, never a numeric depth).
    if (_depth_kind == "depth"
            and (codec_name or "").startswith("pcm_")
            and stream_bitrate_kbps is None):
        stream_bitrate_kbps = float(sr * channels * _bits) / 1000.0
        bitrate_basis = "pcm"
    return _Probed(
        sample_rate=sr, channels=channels, duration_sec=duration_sec, total_frames=total_frames,
        format_ext=fmt_ext, bit_depth=bit_depth, codec_name=codec_name,
        stream_bitrate_kbps=stream_bitrate_kbps, bitrate_basis=bitrate_basis,
        packet_stats=packet_stats,
    )


def _measured_bitrate(src: Path, probed: _Probed, *, deps: ProbeDeps) -> tuple[float | None, str]:
    """Stream bitrate and its basis after the optional packet measurement."""
    codec_name = probed.codec_name
    duration_sec = probed.duration_sec
    stream_bitrate_kbps = probed.stream_bitrate_kbps
    bitrate_basis = probed.bitrate_basis
    packet_stats = probed.packet_stats

    # Vorbis stream.bit_rate is commonly a nominal encoder value, not the
    # measured average. Measure its audio packets even when FFprobe reports a
    # value. For other codecs, packet measurement remains the fallback when
    # stream.bit_rate is absent; PCM uses its exact sample-format calculation.
    is_vorbis = codec_name.lower() == "vorbis"
    if bitrate_basis != "pcm" and (stream_bitrate_kbps is None or is_vorbis):
        packet_rate = packet_stats[1] if packet_stats is not None else None
        # A duration-only packet pass may have had no usable packet timing
        # and therefore could not calculate a rate. Retry with the known
        # audio duration (or the container fallback) instead of silently
        # dropping the stream bitrate.
        if packet_rate is None:
            packet_stats = deps.packet_stats(src, duration_sec)
            packet_rate = packet_stats[1]
        if packet_rate is not None:
            stream_bitrate_kbps = packet_rate
            bitrate_basis = "packets"
        elif is_vorbis:
            # Do not display the nominal Vorbis header value as if it were an
            # average. Let the UI fall back to file average when measurement
            # is unavailable.
            stream_bitrate_kbps = None
            bitrate_basis = "file"
    return stream_bitrate_kbps, bitrate_basis


def _file_bitrate_kbps(src: Path, duration_sec: float) -> float | None:
    try:
        file_size_bytes = int(src.stat().st_size)
        file_bitrate_kbps = (file_size_bytes * 8.0 / duration_sec / 1000.0) if duration_sec > 0.0 else None
        if file_bitrate_kbps is not None and (not math.isfinite(file_bitrate_kbps) or file_bitrate_kbps <= 0.0):
            file_bitrate_kbps = None
    except (OSError, TypeError, ValueError, OverflowError):
        file_bitrate_kbps = None
    return file_bitrate_kbps


def _probe_audio_info(src: Path, *, measure_packet_bitrate: bool = False,
                      deps: ProbeDeps) -> _SpectrogramAudioInfo:
    """Probe the source using the same libsndfile/ffprobe paths as PNG export."""
    ext = src.suffix.lower()
    sf_file = _open_soundfile(src, ext, deps=deps)
    if sf_file is not None:
        probed = _info_from_soundfile(src, ext, sf_file, deps=deps)
    else:
        probed = _info_from_ffprobe(src, ext, deps=deps)

    stream_bitrate_kbps, bitrate_basis = probed.stream_bitrate_kbps, probed.bitrate_basis
    if measure_packet_bitrate:
        stream_bitrate_kbps, bitrate_basis = _measured_bitrate(src, probed, deps=deps)

    return _SpectrogramAudioInfo(
        sample_rate=probed.sample_rate,
        total_frames=probed.total_frames,
        duration_sec=probed.duration_sec,
        channels=probed.channels,
        format_ext=probed.format_ext,
        bit_depth=probed.bit_depth,
        codec_name=probed.codec_name,
        stream_bitrate_kbps=stream_bitrate_kbps,
        file_bitrate_kbps=_file_bitrate_kbps(src, probed.duration_sec),
        bitrate_basis=bitrate_basis if stream_bitrate_kbps is not None else "file",
    )
