"""Spectrogram DSP and preview frame rendering."""
from __future__ import annotations

import numpy as np


def _stft(y: np.ndarray, n_fft: int, hop_length: int, window: str = "hann", center: bool = False) -> np.ndarray:
    y = np.asarray(y, dtype=np.float32)

    if center:
        pad = n_fft // 2
        y = np.pad(y, (pad, pad), mode="reflect")

    if window == "hann":

        win = (0.5 - 0.5 * np.cos(2.0 * np.pi * np.arange(n_fft) / n_fft)).astype(np.float32)
    else:
        win = np.ones(n_fft, dtype=np.float32)

    n_frames = 1 + (len(y) - n_fft) // hop_length
    if n_frames < 1:
        y = np.pad(y, (0, n_fft - len(y)))
        n_frames = 1

    shape = (n_fft, n_frames)
    strides = (y.strides[0], y.strides[0] * hop_length)
    frames = np.lib.stride_tricks.as_strided(y, shape=shape, strides=strides, writeable=False)

    return np.fft.rfft(frames * win[:, None], axis=0)


def _amplitude_to_db(S: np.ndarray, ref=1.0, amin: float = 1e-5, top_db: float = 80.0) -> np.ndarray:
    magnitude = np.abs(S)
    ref_value = np.abs(ref(magnitude)) if callable(ref) else np.abs(ref)

    log_spec = 20.0 * np.log10(np.maximum(amin, magnitude))
    log_spec -= 20.0 * np.log10(np.maximum(amin, ref_value))

    if top_db is not None:
        log_spec = np.maximum(log_spec, log_spec.max() - top_db)

    return log_spec


# STFT: 4096/1024 at 44.1 kHz = ~10.75 Hz/bin, ~23 ms/frame.
FFT_N = 4096


HOP = 1024


CLIP_DB_MIN = -120.0


# Live preview frames are normalised to the loudest column seen so far. Early in a
# track that maximum is far below the final one (measured on a hi-res album: 0-31 dB,
# median 17 dB), so the first column and the noise floor - above all the wide
# ultrasonic band of hi-res files - are drawn too bright and darken as louder audio
# arrives. Live frames therefore never use a reference below this level, in dB
# relative to a full-scale sine (peak magnitude FFT_N / 4 with the Hann window).
# The final loudest bin of those tracks sat between -6.6 and +2.2 dB (median -2.0),
# so -4 dB keeps the live picture within ~6 dB of the final one from the first frame.
# The final frame still normalises to the real maximum of the whole track.
PREVIEW_LIVE_REFERENCE_FLOOR_DB = -4.0


PREVIEW_LIVE_REFERENCE_FLOOR = (FFT_N / 4.0) * (10.0 ** (PREVIEW_LIVE_REFERENCE_FLOOR_DB / 20.0))


class SpectrogramAccumulator:
    """Incremental STFT magnitude accumulator shared by PNG and preview paths."""

    def __init__(
        self,
        total_columns: int,
        visual_columns: int,
        *,
        db_floor: float = CLIP_DB_MIN,
        full_resolution_store=None,
        reduction: str = "max",
    ):
        self.n_fft = FFT_N
        self.hop = HOP
        self.total_columns = int(total_columns)
        self.visual_columns = max(1, int(visual_columns))
        self.db_floor = float(db_floor)
        self.full_resolution_store = full_resolution_store
        self.reduction = "mean" if str(reduction).lower() in ("mean", "average") else "max"
        self.S_vis_accumulator = np.zeros(
            (self.n_fft // 2 + 1, self.visual_columns),
            dtype=np.float32,
        )
        # Average mode stores a sum of per-frame dB values for each display
        # column (Spek-style temporal log-domain averaging). Counts are separate.
        self._visual_counts = np.zeros(self.visual_columns, dtype=np.int32)
        # Second Average-mode sum with a near-zero amplitude floor (1e-12). It is
        # used only when the whole track is so quiet (max magnitude <= 1e-5)
        # that the regular 1e-5 clamp would flatten it. Normal files never read it.
        self._visual_db_sum_lo = (
            np.zeros((self.n_fft // 2 + 1, self.visual_columns), dtype=np.float32)
            if self.reduction == "mean" else None
        )
        self.max_magnitude = 0.0
        self.columns_processed = 0
        self.max_filled_target = 0
        self.prev_tail = np.empty(0, dtype=np.float32)
        # Edge handling: the periodic Hann window is 0 at its first sample, and
        # the ordinary frame grid never covers the EOF remainder. Two extra
        # "edge frames" (head/tail) are peak-merged into the first/last column
        # so an impulse at sample 0 or at the final sample stays visible
        # without shifting any regular frame.
        self._head_done = False
        self._last_samples = np.empty(0, dtype=np.float32)
        self._last_frame_mag = None
        self._finished = False
        # Peak of the raw decoded samples, before any window. Used to tell a
        # genuinely silent file from a very quiet one whose windowed STFT
        # magnitudes happen to be tiny.
        self._input_peak = 0.0

    @staticmethod
    def _edge_window() -> np.ndarray:
        n = FFT_N
        return (0.5 - 0.5 * np.cos(2.0 * np.pi * np.arange(n) / n)).astype(np.float32)

    def feed(self, y_chunk: np.ndarray) -> int:
        """Consume one decoded mono float32 chunk; return total STFT frames consumed."""
        y_chunk = np.asarray(y_chunk, dtype=np.float32)
        half = self.n_fft // 2
        if y_chunk.size:
            self._last_samples = np.concatenate([self._last_samples, y_chunk])[-half:]
            chunk_peak = float(np.max(np.abs(y_chunk)))
            if chunk_peak > self._input_peak:
                self._input_peak = chunk_peak
        head_src = None
        if not self._head_done and y_chunk.size:
            head_src = y_chunk[:half].copy()
            self._head_done = True
        if self.prev_tail.size > 0:
            y_chunk = np.concatenate([self.prev_tail, y_chunk])

        # Pad a short final fragment to a full FFT window.
        if len(y_chunk) < self.n_fft:
            y_chunk = np.pad(y_chunk, (0, self.n_fft - len(y_chunk)))

        n_frames_chunk = 1 + (len(y_chunk) - self.n_fft) // self.hop
        S_chunk = np.abs(
            _stft(
                y_chunk,
                n_fft=self.n_fft,
                hop_length=self.hop,
                window="hann",
                center=False,
            )
        )

        if head_src is not None and S_chunk.shape[1] > 0:
            # Head frame: window starts half a window BEFORE sample 0, so
            # sample 0 sits at the window centre (weight 1.0). Merged into
            # frame 0 by peak; the frame grid is not changed.
            head = np.zeros(self.n_fft, dtype=np.float32)
            head[half:half + head_src.size] = head_src
            head_mag = np.abs(np.fft.rfft(head * self._edge_window()))
            S_chunk = np.array(S_chunk, copy=True)
            S_chunk[:, 0] = np.maximum(S_chunk[:, 0], head_mag.astype(S_chunk.dtype))

        if S_chunk.size:
            self.max_magnitude = max(self.max_magnitude, float(np.max(S_chunk)))

        # The ordinary accumulator still performs its own Peak Hold time
        # reduction. Preview may additionally persist every uncollapsed STFT
        # frame so a zoom request can re-render from source resolution.
        if self.full_resolution_store is not None:
            self.full_resolution_store.append(S_chunk)

        self.prev_tail = y_chunk[n_frames_chunk * self.hop:].copy()

        for i in range(S_chunk.shape[1]):
            if self.total_columns > self.visual_columns:
                target = min(
                    (self.columns_processed * self.visual_columns) // self.total_columns,
                    self.visual_columns - 1,
                )
            else:
                target = min(self.columns_processed, self.visual_columns - 1)

            if self.reduction == "mean":
                frame_db = _amplitude_to_db(S_chunk[:, i], ref=1.0, top_db=None)
                self.S_vis_accumulator[:, target] += frame_db
                self._visual_db_sum_lo[:, target] += _amplitude_to_db(
                    S_chunk[:, i], ref=1.0, amin=1e-12, top_db=None)
                self._visual_counts[target] += 1
            else:
                self.S_vis_accumulator[:, target] = np.maximum(
                    self.S_vis_accumulator[:, target],
                    S_chunk[:, i],
                )

            if target > self.max_filled_target:
                self.max_filled_target = target

            self.columns_processed += 1

        if S_chunk.shape[1] > 0:
            self._last_frame_mag = np.array(S_chunk[:, -1], dtype=np.float32, copy=True)

        return self.columns_processed

    def finish(self) -> None:
        """Merge the EOF remainder into the last column. Call once after the last feed()."""
        if self._finished or self.columns_processed < 1 or self._last_samples.size == 0:
            return
        self._finished = True
        tail = np.zeros(self.n_fft, dtype=np.float32)
        tail[:self._last_samples.size] = self._last_samples
        # Last real sample sits at window centre; zeros follow.
        tail_mag = np.abs(np.fft.rfft(tail * self._edge_window())).astype(np.float32)
        last_mag = self._last_frame_mag
        if last_mag is None:
            return
        merged = np.maximum(last_mag, tail_mag)
        if self.full_resolution_store is not None:
            patch = getattr(self.full_resolution_store, "max_into_last", None)
            if patch is not None and not patch(tail_mag):
                # The zoom cache could not take the last frame. Mark it
                # unavailable so callers fall back to the main accumulator
                # instead of rendering a zoom that silently lacks the last edge.
                if getattr(self.full_resolution_store, "available", False):
                    self.full_resolution_store.available = False
                    self.full_resolution_store.failure_reason = (
                        self.full_resolution_store.failure_reason
                        or "could not update the final preview cache frame")
        self.max_magnitude = max(self.max_magnitude, float(np.max(merged)))
        idx = self.columns_processed - 1
        if self.total_columns > self.visual_columns:
            target = min((idx * self.visual_columns) // self.total_columns,
                         self.visual_columns - 1)
        else:
            target = min(idx, self.visual_columns - 1)
        if self.reduction == "mean":
            self.S_vis_accumulator[:, target] += (
                _amplitude_to_db(merged, ref=1.0, top_db=None)
                - _amplitude_to_db(last_mag, ref=1.0, top_db=None)
            )
            self._visual_db_sum_lo[:, target] += (
                _amplitude_to_db(merged, ref=1.0, amin=1e-12, top_db=None)
                - _amplitude_to_db(last_mag, ref=1.0, amin=1e-12, top_db=None)
            )
        else:
            self.S_vis_accumulator[:, target] = np.maximum(
                self.S_vis_accumulator[:, target], merged)

    def snapshot_db(self, reference_floor: float = 0.0) -> np.ndarray:
        """Return the currently accumulated spectrogram in dB, without mutating state.

        reference_floor > 0 keeps the normalisation reference from dropping below
        that magnitude (used by live preview frames only).
        """
        actual_cols = min(
            self.visual_columns,
            max(1, self.max_filled_target + 1),
        )
        S_vis_accumulator = self.S_vis_accumulator[:, :actual_cols]
        if self.reduction == "mean":
            counts = self._visual_counts[:actual_cols]
            mean_db = S_vis_accumulator.copy()
            valid = counts > 0
            if np.any(valid):
                mean_db[:, valid] /= counts[valid][None, :]
            if np.any(~valid):
                mean_db[:, ~valid] = self.db_floor
            if self._input_peak <= 0.0 or self.max_magnitude <= 0.0:
                S_db = np.full(mean_db.shape, self.db_floor, dtype=np.float32)
            elif reference_floor > 0.0:
                reference_db = 20.0 * np.log10(max(1e-5, self.max_magnitude, reference_floor))
                S_db = np.clip(mean_db - reference_db, self.db_floor, 0.0)
            elif self.max_magnitude <= 1e-5:
                # Non-zero but very quiet track: use the 1e-12-floor sums so it
                # is not flattened by the regular 1e-5 clamp.
                lo = self._visual_db_sum_lo[:, :actual_cols].copy()
                if np.any(valid):
                    lo[:, valid] /= counts[valid][None, :]
                reference_db = 20.0 * np.log10(max(1e-12, self.max_magnitude))
                S_db = np.clip(lo - reference_db, self.db_floor, 0.0)
                if np.any(~valid):
                    S_db[:, ~valid] = self.db_floor
            else:
                reference_db = 20.0 * np.log10(max(1e-5, self.max_magnitude))
                S_db = np.clip(mean_db - reference_db, self.db_floor, 0.0)
            return S_db.astype(np.float32, copy=False)

        acc_max = float(S_vis_accumulator.max())
        if self._input_peak <= 0.0 or acc_max <= 0.0:
            # Digital silence (the decoded PCM itself is all zero): normalising
            # to the (zero) maximum would paint the whole image at 0 dB.
            S_db = np.full(S_vis_accumulator.shape, self.db_floor, dtype=np.float32)
        else:
            # Non-silent input, normally with acc_max > 1e-5. For a non-zero but
            # very quiet file (acc_max <= 1e-5, e.g. a lone low-level impulse, or
            # one the Hann window attenuated) the amplitude floor is lowered so
            # the 1e-5 clamp does not flatten it to a uniform image.
            S_db = _amplitude_to_db(
                S_vis_accumulator,
                ref=max(acc_max, reference_floor) if reference_floor > 0.0 else np.max,
                amin=1e-5 if acc_max > 1e-5 else 1e-12,
                top_db=abs(self.db_floor),
            )
            S_db = np.clip(S_db, self.db_floor, 0.0)

        return S_db


def _preview_db_to_indices(S_db: np.ndarray, db_floor: float) -> np.ndarray:
    """Match Matplotlib Normalize + 256-entry cmap LUT indexing (floor, clamp 255)."""
    from matplotlib.colors import Normalize

    norm = Normalize(vmin=db_floor, vmax=0.0, clip=False)
    normalized = np.asarray(norm(S_db))
    indices = np.floor(normalized * 256.0).astype(np.int64)
    return np.clip(indices, 0, 255).astype(np.uint8)


def _preview_make_frame_pixels(
    accumulator: SpectrogramAccumulator,
    row_map: np.ndarray,
    col_map: np.ndarray,
    db_floor: float,
    *,
    final: bool,
    snapshot: np.ndarray | None = None,
):
    # Final rendering already needs this exact dB matrix for the antialiased
    # plot edge. Reuse it for the Indexed8 frame instead of aggregating twice.
    if snapshot is None:
        snapshot = accumulator.snapshot_db(
            reference_floor=0.0 if final else PREVIEW_LIVE_REFERENCE_FLOOR
        )
    filled_columns = min(snapshot.shape[1], len(col_map))
    if final:
        x_filled = len(col_map)
    else:
        x_filled = int(np.searchsorted(col_map, filled_columns, side="left"))
    if x_filled <= 0:
        return 0, b""

    mapped_columns = col_map[:x_filled]
    if mapped_columns.size and int(mapped_columns.max()) >= snapshot.shape[1]:
        raise RuntimeError("live frame mapping references an unfilled source column")
    indices = _preview_db_to_indices(
        snapshot[row_map[:, None], mapped_columns[None, :]],
        db_floor,
    )
    return x_filled, np.ascontiguousarray(indices).tobytes()
