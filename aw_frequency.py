# SPDX-License-Identifier: GPL-3.0-or-later
"""Full-track frequency analysis (--frequency-analysis, AWFA output).

PCM decoding and source probing stay in AW.py and are passed in by the caller.
"""
from __future__ import annotations

import logging
import math
import os
import struct
import sys
from pathlib import Path

import numpy as np

from aw_config import (
    FREQUENCY_ANALYSIS_BLOCK_FRAMES,
    FREQUENCY_ANALYSIS_DB_MAX,
    FREQUENCY_ANALYSIS_DB_MIN,
    FREQUENCY_ANALYSIS_FFT_SIZES,
    FREQUENCY_ANALYSIS_LENGTH_TOLERANCE_CAP,
    FREQUENCY_ANALYSIS_LENGTH_TOLERANCE_RATIO,
    FREQUENCY_ANALYSIS_MAGIC,
    FREQUENCY_ANALYSIS_MAX_WINDOWS,
    FREQUENCY_ANALYSIS_PADDING_FRAMES,
    FREQUENCY_ANALYSIS_VERSION,
)

logger = logging.getLogger("aucdtect_wrapper")


def _frequency_write_all(stream, payload) -> None:
    view = memoryview(payload).cast("B")
    offset = 0
    while offset < view.nbytes:
        written = stream.write(view[offset:])
        if written is None or written <= 0:
            raise BrokenPipeError("frequency-analysis output pipe was closed")
        offset += written


def _frequency_window_limit(fft_size: int) -> int:
    """Maximum number of FFT windows for one analysis at this FFT size."""
    # Keep the amount of FFT input data approximately bounded as larger FFT
    # sizes are selected, while retaining enough windows for a stable
    # full-track average on long recordings.
    max_fft_samples = FREQUENCY_ANALYSIS_MAX_WINDOWS * 16384
    return max(256, min(FREQUENCY_ANALYSIS_MAX_WINDOWS, max_fft_samples // int(fft_size)))


def _plan_frequency_starts(total_frames: int, fft_size: int) -> np.ndarray:
    """Uniformly spaced FFT window start positions for a track of total_frames.

    The first window starts at frame 0 and, when more than one window is used,
    the last one ends exactly at the end of the track. The count never exceeds
    _frequency_window_limit(). For a file only slightly longer than one FFT,
    two heavily overlapping windows are retained so the final audio is covered.
    """
    total_frames = max(1, int(total_frames))
    fft_size = int(fft_size)
    if total_frames <= fft_size:
        return np.asarray([0], dtype=np.int64)
    natural_count = 1 + (total_frames - fft_size) // max(1, fft_size // 2)
    # Any track longer than one FFT needs at least a beginning and an ending
    # window. For a duration only slightly above fft_size these windows overlap
    # heavily, but that is preferable to never examining the final audio.
    window_count = max(2, min(_frequency_window_limit(fft_size), int(natural_count)))
    starts = np.linspace(0, total_frames - fft_size, window_count, dtype=np.int64)
    return np.unique(starts)


def _frequency_length_tolerance(frames: int) -> int:
    """Allowed FFprobe frame-count error for an audio stream of this length."""
    frames = max(1, int(frames))
    tolerance = max(
        FREQUENCY_ANALYSIS_PADDING_FRAMES,
        int(frames * FREQUENCY_ANALYSIS_LENGTH_TOLERANCE_RATIO),
    )
    # The cap prevents the fixed codec-padding allowance from becoming a large
    # relative error on very short sources.
    return min(tolerance, max(1, int(frames * FREQUENCY_ANALYSIS_LENGTH_TOLERANCE_CAP)))


def _frequency_length_mismatch(estimated_frames: int, decoded_frames: int) -> bool:
    """True when FFprobe's frame estimate is materially wrong."""
    return abs(int(decoded_frames) - int(estimated_frames)) > _frequency_length_tolerance(decoded_frames)


class _SpectrumSum:
    """Accumulated L/R power spectrum of Hann-windowed FFT frames."""

    def __init__(self, fft_size: int):
        self.fft_size = fft_size
        # Periodic Hann (same as the spectrogram STFT), the right choice for spectral analysis.
        self.window = (0.5 - 0.5 * np.cos(2.0 * np.pi * np.arange(fft_size) / fft_size)).astype(np.float32)
        window_sum = float(np.sum(self.window, dtype=np.float64))
        if not math.isfinite(window_sum) or window_sum <= 0.0:
            raise RuntimeError("could not construct the Hann window")
        self.amplitude_scale = 2.0 / window_sum
        self.power_sum = np.zeros((2, fft_size // 2 + 1), dtype=np.float64)
        self.processed_windows = 0
        # Reusable C-contiguous channel-first workspace. The decoded PCM remains
        # interleaved as (frames, 2); each selected frame is windowed directly into
        # this buffer so rfft can transform two contiguous channel rows along axis 1.
        self.windowed = np.empty((2, fft_size), dtype=np.float32, order="C")

    def add(self, frame: np.ndarray, frame_window: np.ndarray = None,
            frame_amplitude_scale: float = None) -> None:
        active_window = self.window if frame_window is None else frame_window
        active_scale = self.amplitude_scale if frame_amplitude_scale is None else frame_amplitude_scale
        # frame is interleaved (frames, channels). Write its windowed transpose
        # into reusable C-order (channels, frames) storage before the FFT.
        np.multiply(frame.T, active_window[None, :], out=self.windowed)
        spectrum = np.fft.rfft(self.windowed, axis=1)
        magnitude = np.abs(spectrum).astype(np.float64) * active_scale
        # A real-valued one-sided spectrum does not double DC or Nyquist.
        magnitude[:, 0] *= 0.5
        if self.fft_size % 2 == 0:
            magnitude[:, -1] *= 0.5
        self.power_sum[:, :] += magnitude * magnitude
        self.processed_windows += 1


class _PcmTail:
    """Ring buffer holding the most recent fft_size stereo frames.

    The final analysis window is deliberately added at EOF from this buffer, so
    small tolerated FFprobe padding errors cannot leave real end-of-file samples
    outside the analysis. A fixed-size ring keeps memory and per-block work
    bounded independently of track length (np.concatenate on every 16k PCM block
    becomes expensive for long recordings at FFT=65536).
    """

    def __init__(self, fft_size: int):
        self.size = fft_size
        self.buffer = np.empty((fft_size, 2), dtype=np.float32)
        self.write_pos = 0
        self.count = 0

    def push(self, block: np.ndarray) -> None:
        size = self.size
        block_frames = int(block.shape[0])
        if block_frames >= size:
            self.buffer[:, :] = block[-size:]
            self.write_pos = 0
            self.count = size
        elif block_frames > 0:
            first_count = min(block_frames, size - self.write_pos)
            self.buffer[self.write_pos:self.write_pos + first_count, :] = block[:first_count]
            remaining = block_frames - first_count
            if remaining:
                self.buffer[:remaining, :] = block[first_count:]
            self.write_pos = (self.write_pos + block_frames) % size
            self.count = min(size, self.count + block_frames)

    def ordered(self) -> np.ndarray:
        """The last fft_size frames in time order; valid only once the ring is full."""
        if self.write_pos == 0:
            return self.buffer
        return np.concatenate((self.buffer[self.write_pos:], self.buffer[:self.write_pos]), axis=0)


def _frequency_pcm_blocks(src: Path, sr: int, source_channels: int, stream_mono, stream_stereo):
    """Stereo PCM blocks of src, whatever its channel count."""
    if source_channels == 1:
        # Avoid FFmpeg's default -ac 2 mono upmix attenuation. A mono source
        # is duplicated at unity gain so the displayed dBFS level remains
        # referenced to the original decoded signal.
        return (
            np.column_stack((block, block))
            for block in stream_mono(src, sr, FREQUENCY_ANALYSIS_BLOCK_FRAMES)
        )
    # Stereo is preserved; multichannel sources use FFmpeg's normal
    # stereo downmix before left/right power analysis.
    return stream_stereo(src, sr, FREQUENCY_ANALYSIS_BLOCK_FRAMES)


def _add_final_window(spectrum: _SpectrumSum, tail: _PcmTail, last_processed_start: int,
                      decoded_frames: int) -> None:
    """After EOF, add the window that ends at the real end of the track."""
    fft_size = spectrum.fft_size
    if decoded_frames >= fft_size:
        # Always include a window ending at the actual EOF. This corrects small
        # tolerated codec delay/padding differences in a single decode pass.
        if tail.count != fft_size:
            raise RuntimeError("the final frequency-analysis window is incomplete")
        # If the last already-processed planned window happens to coincide with
        # the actual EOF (for example, a file exactly one FFT long while the
        # probe estimate is a few padding samples longer), do not count it twice.
        if decoded_frames - fft_size != last_processed_start:
            spectrum.add(tail.ordered())
    elif decoded_frames > 0:
        # Short files still get one centered, zero-padded window. Before the
        # ring buffer fills it has not wrapped, so valid samples occupy [0:n].
        frame = np.zeros((fft_size, 2), dtype=np.float32)
        available = tail.buffer[:tail.count]
        if len(available) == 0:
            raise RuntimeError("no decoded audio samples were available")
        offset = max(0, (fft_size - len(available)) // 2)
        short_window = (
            (0.5 - 0.5 * np.cos(2.0 * np.pi * np.arange(len(available)) / len(available))).astype(np.float32)
            if len(available) >= 4 else np.ones(len(available), dtype=np.float32)
        )
        frame[offset:offset + len(available)] = available
        padded_window = np.zeros(fft_size, dtype=np.float32)
        padded_window[offset:offset + len(available)] = short_window
        short_window_sum = float(np.sum(short_window, dtype=np.float64))
        if short_window_sum <= 0.0:
            raise RuntimeError("could not normalize the short audio window")
        spectrum.add(frame, padded_window, 2.0 / short_window_sum)


def _frequency_analysis_pass(
    src: Path,
    sr: int,
    source_channels: int,
    fft_size: int,
    starts: np.ndarray,
    abandon_beyond=None,
    *,
    stream_mono,
    stream_stereo,
):
    """Decode src once and accumulate L/R power spectra at the given starts.

    Returns (power_sum[2, bins], processed_windows, decoded_frames, abandoned).

    Once ``abandon_beyond`` is crossed, FFT accumulation stops but PCM decoding
    continues through EOF. The caller discards this partial spectrum and replans
    the windows from the full decoded-frame count. This deliberately corrects
    the 0.7.3 baseline implementation, which returned immediately after the
    threshold-crossing block despite its docstring describing an EOF drain.
    """

    spectrum = _SpectrumSum(fft_size)
    pending = np.empty((0, 2), dtype=np.float32)
    pending_start = 0
    tail = _PcmTail(fft_size)
    decoded_frames = 0
    next_index = 0
    abandoned = False

    pcm_blocks = _frequency_pcm_blocks(src, sr, source_channels, stream_mono, stream_stereo)
    block_iter = iter(pcm_blocks)
    exhausted = False
    try:
        while True:
            try:
                block = next(block_iter)
            except StopIteration:
                exhausted = True
                break

            if block.ndim != 2 or block.shape[1] != 2:
                raise RuntimeError("FFmpeg returned unexpected stereo PCM shape")
            if abandoned:
                # Keep decoding to EOF so the
                # caller can re-plan from the true decoded length.
                decoded_frames += int(block.shape[0])
                continue
            tail.push(block)
            if pending.size == 0:
                pending = block
                pending_start = decoded_frames
            else:
                pending = np.concatenate((pending, block), axis=0)
            decoded_frames += int(block.shape[0])

            # Reserve the last planned slot for an EOF-aligned window. All earlier
            # windows are processed as the stream arrives; the final slot is always
            # replaced with [decoded_frames - fft_size, decoded_frames) after EOF.
            # Process the first planned window as soon as it is available, even
            # when the probe estimate was shorter than one FFT and therefore only
            # planned a single start. If the actual decode is slightly longer than
            # one FFT but still within codec-padding tolerance, EOF will add a second
            # tail-aligned window without requiring another decode.
            while next_index < max(1, len(starts) - 1):
                frame_start = int(starts[next_index])
                frame_end = frame_start + fft_size
                if frame_end > decoded_frames:
                    break
                offset = frame_start - pending_start
                if offset < 0 or offset + fft_size > len(pending):
                    raise RuntimeError("frequency-analysis frame fell outside the decode buffer")
                spectrum.add(pending[offset:offset + fft_size])
                next_index += 1

            keep_from = int(starts[next_index]) if next_index < max(1, len(starts) - 1) else decoded_frames
            discard = max(0, min(len(pending), keep_from - pending_start))
            if discard:
                pending = pending[discard:]
                pending_start += discard

            if abandon_beyond is not None and decoded_frames > abandon_beyond:
                abandoned = True
                pending = np.empty((0, 2), dtype=np.float32)
                # Stop FFT accumulation but keep consuming subsequent PCM blocks
                # to EOF. The caller uses the complete decoded-frame count to
                # re-plan the second pass.
    finally:
        if not exhausted:
            try:
                close = getattr(block_iter, "close", None)
                if close is not None:
                    close()
            except Exception:
                logger.debug("Ignored error in _frequency_analysis_pass", exc_info=True)

    if not abandoned:
        last_processed_start = int(starts[next_index - 1]) if next_index > 0 else -1
        _add_final_window(spectrum, tail, last_processed_start, decoded_frames)

    return spectrum.power_sum, spectrum.processed_windows, decoded_frames, abandoned


def calculate_frequency_spectrum(src: Path, fft_size: int, *, probe_audio_info, stream_mono, stream_stereo):
    """Return averaged left/right dBFS spectra for one decoded track.

    Uses the contiguous FFT workspace while retaining the existing windowing,
    accumulation precision and AWFA output format.
    """
    if fft_size not in FREQUENCY_ANALYSIS_FFT_SIZES:
        raise ValueError("unsupported FFT size")

    audio_info = probe_audio_info(src, measure_packet_bitrate=False)

    sr = int(audio_info.sample_rate)
    estimated_frames = max(1, int(audio_info.total_frames))
    source_channels = max(1, int(audio_info.channels))
    if sr <= 0:
        raise ValueError("invalid sample rate")

    starts = _plan_frequency_starts(estimated_frames, fft_size)
    abandon_beyond = estimated_frames + _frequency_length_tolerance(estimated_frames)
    power_sum, processed_windows, decoded_frames, abandoned = _frequency_analysis_pass(
        src, sr, source_channels, fft_size, starts, abandon_beyond=abandon_beyond,
        stream_mono=stream_mono, stream_stereo=stream_stereo,
    )

    if abandoned or _frequency_length_mismatch(estimated_frames, decoded_frames):
        if decoded_frames <= 0:
            raise RuntimeError("no decoded audio samples were available")
        replan = "abandoned" if abandoned else "length-mismatch"
        logger.warning(
            "frequency analysis: FFprobe estimated %d frames but %d were decoded; "
            "re-planning FFT windows from the decoded length (reason=%s)",
            estimated_frames, decoded_frames, replan,
        )
        starts = _plan_frequency_starts(decoded_frames, fft_size)
        power_sum, processed_windows, _decoded_again, _ = _frequency_analysis_pass(
            src, sr, source_channels, fft_size, starts, abandon_beyond=None,
            stream_mono=stream_mono, stream_stereo=stream_stereo,
        )

    if processed_windows <= 0:
        raise RuntimeError("no audio windows were available for frequency analysis")

    mean_power = power_sum / float(processed_windows)
    amplitude = np.sqrt(np.maximum(mean_power, 1e-20))
    dbfs = 20.0 * np.log10(np.maximum(amplitude, 1e-8))
    dbfs = np.clip(dbfs, FREQUENCY_ANALYSIS_DB_MIN, FREQUENCY_ANALYSIS_DB_MAX).astype("<f4")

    return sr, processed_windows, dbfs[0], dbfs[1]


def run_frequency_analysis(args, *, calculate) -> int:
    """Decode one audio file and emit AWFA v1 metadata plus two dBFS curves."""
    out_stream = None
    try:
        try:
            sys.stdout.flush()
        except Exception:
            logger.debug("Ignored error in run_frequency_analysis", exc_info=True)
        out_fd = os.dup(1)
        if os.name == "nt":
            import msvcrt
            msvcrt.setmode(out_fd, os.O_BINARY)
        os.dup2(2, 1)
        out_stream = os.fdopen(out_fd, "wb", buffering=0)
    except Exception as exc:
        print(f"Unable to initialise binary frequency-analysis stdout: {exc}", file=sys.stderr)
        return 2

    try:
        values = list(args)
        unknown_flags = [value for value in values if str(value).startswith("-")]
        if len(values) != 2 or unknown_flags:
            raise ValueError("usage: AW.exe --frequency-analysis <audio file> <fft-size>")
        src = Path(os.path.expanduser(values[0]))
        try:
            fft_size = int(values[1])
        except (TypeError, ValueError, OverflowError):
            raise ValueError("FFT size must be one of 1024, 2048, 4096, 8192, 16384, 32768 or 65536")
        sr, window_count, left_db, right_db = calculate(src, fft_size)
        bins = int(len(left_db))
        header = struct.pack(
            "<4sHIIIII",
            FREQUENCY_ANALYSIS_MAGIC,
            FREQUENCY_ANALYSIS_VERSION,
            int(sr),
            int(fft_size),
            2,
            bins,
            int(window_count),
        )
        _frequency_write_all(out_stream, header)
        _frequency_write_all(out_stream, left_db.tobytes(order="C"))
        _frequency_write_all(out_stream, right_db.tobytes(order="C"))
        return 0
    except Exception as exc:
        logger.warning("frequency analysis failed: %s", exc)
        try:
            print(str(exc), file=sys.stderr, flush=True)
        except Exception:
            logger.debug("Ignored error in run_frequency_analysis", exc_info=True)
        return 2
    finally:
        try:
            out_stream.close()
        except Exception:
            logger.debug("Ignored error in run_frequency_analysis", exc_info=True)
