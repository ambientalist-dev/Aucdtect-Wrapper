"""Storage of spectrogram preview data."""
from __future__ import annotations

import errno
import math
import numpy as np
import os
import shutil
import tempfile
from aw_spectrum import CLIP_DB_MIN
from aw_spectrum import _amplitude_to_db


class SpectrogramPreviewStore:
    """Temporary file-backed raw STFT history for interactive zoom.

    The store is deliberately written with ordinary file I/O rather than a writable
    np.memmap.  A writable mapping can raise an uncatchable SIGBUS on POSIX when the
    backing volume runs out of space.  Normal file writes report ENOSPC as OSError,
    allowing preview to continue without full-resolution zoom.
    """

    MIN_FREE_RESERVE = 32 * 1024 * 1024
    FREE_SPACE_MARGIN = 0.10
    VIEW_CHUNK_COLUMNS = 64
    MAX_VIEW_READ_BYTES = 16 * 1024 * 1024

    def __init__(self, expected_frames: int, n_bins: int):
        self.n_bins = int(n_bins)
        self.capacity = max(1, int(expected_frames) + 4)
        self.frame_count = 0
        self.max_magnitude = 0.0
        self.available = True
        self.failure_reason = ""
        self._row_bytes = self.n_bins * np.dtype(np.float32).itemsize
        self._temp_dir = tempfile.TemporaryDirectory(prefix=f"AW_spectro_preview_{os.getpid()}_")
        self.path = os.path.join(self._temp_dir.name, "stft_f32.bin")
        self._handle = None

        try:
            # This is a conservative preflight, not a reservation.  Space can be
            # consumed by another process after this check, so every subsequent
            # write is still guarded and can disable zoom cleanly.
            expected_bytes = self.capacity * self._row_bytes
            try:
                free_bytes = shutil.disk_usage(self._temp_dir.name).free
            except OSError:
                free_bytes = None
            if free_bytes is not None:
                reserve = max(
                    self.MIN_FREE_RESERVE,
                    int(math.ceil(expected_bytes * self.FREE_SPACE_MARGIN)),
                )
                if expected_bytes + reserve > free_bytes:
                    raise OSError(
                        errno.ENOSPC,
                        "not enough free space for full-resolution spectrogram cache "
                        f"(need about {expected_bytes / (1024 ** 2):.0f} MiB plus reserve; "
                        f"available {free_bytes / (1024 ** 2):.0f} MiB)",
                    )

            # Unbuffered writes make each successful write visible to later reads
            # through this handle and prevent a buffered close/flush from hiding
            # an ENOSPC condition until much later.
            self._handle = open(self.path, "w+b", buffering=0)
        except Exception:
            self._temp_dir.cleanup()
            raise

    def _grow(self, required: int):
        if required <= self.capacity:
            return
        # The regular file grows only as bytes are actually written.  Capacity is
        # bookkeeping, not a sparse pre-allocation, so this operation cannot
        # silently reserve an arbitrarily large temporary file.
        self.capacity = max(required, self.capacity * 2)

    def append(self, spectrum: np.ndarray):
        # Input is [frequency, time]; storage is row-major [time, frequency]
        # so a contiguous time window is cheap to read for viewport rendering.
        if not self.available:
            return False
        block = np.ascontiguousarray(np.asarray(spectrum, dtype=np.float32).T)
        if block.ndim != 2 or block.shape[1] != self.n_bins:
            raise ValueError("unexpected STFT block shape for preview history")
        start = self.frame_count
        end = start + block.shape[0]
        self._grow(end)

        # Write the full chunk before advancing frame_count.  If the disk fills
        # part-way through, the partial tail is ignored and the current preview
        # keeps its already accumulated low-resolution frames.
        try:
            self._handle.seek(start * self._row_bytes, os.SEEK_SET)
            payload = memoryview(block).cast("B")
            offset = 0
            while offset < payload.nbytes:
                written = self._handle.write(payload[offset:])
                if written is None or written <= 0:
                    raise OSError(errno.EIO, "short write while storing preview FFT data")
                offset += written
        except OSError as exc:
            self.available = False
            self.failure_reason = str(exc) or "temporary preview cache write failed"
            return False

        if block.size:
            self.max_magnitude = max(self.max_magnitude, float(np.max(block)))
        self.frame_count = end
        return True

    def max_into_last(self, spectrum_col: np.ndarray) -> bool:
        """Peak-merge one [frequency] magnitude vector into the last stored frame.

        On an I/O failure the cache is marked unavailable (like append()), because
        the last row may be half-written; returns False.
        """
        if not self.available or self._handle is None or self.frame_count < 1:
            return False
        col = np.asarray(spectrum_col, dtype=np.float32).reshape(-1)
        if col.size != self.n_bins:
            return False
        pos = (self.frame_count - 1) * self._row_bytes
        try:
            self._handle.seek(pos, os.SEEK_SET)
            raw = self._handle.read(self._row_bytes)
            if len(raw) != self._row_bytes:
                raise OSError(errno.EIO, "short read while updating last preview frame")
            merged = np.ascontiguousarray(
                np.maximum(np.frombuffer(raw, dtype=np.float32), col), dtype=np.float32)
            self._handle.seek(pos, os.SEEK_SET)
            payload = memoryview(merged).cast("B")
            offset = 0
            while offset < payload.nbytes:
                written = self._handle.write(payload[offset:])
                if written is None or written <= 0:
                    raise OSError(errno.EIO, "short write while updating last preview frame")
                offset += written
        except OSError as exc:
            self.available = False
            self.failure_reason = str(exc) or "temporary preview cache update failed"
            return False
        self.max_magnitude = max(self.max_magnitude, float(np.max(merged)))
        return True

    def flush(self):
        if self._handle is not None:
            self._handle.flush()

    def db_view(
        self,
        output_columns: int,
        expected_total_columns: int,
        reduction: str = "max",
    ):
        """Build a full-FFT view with bounded reads and selectable time reduction.

        ``mean`` averages per-frame spectral levels in dB within each output
        column, following Spek's temporal log-domain aggregation principle.
        ``max`` is Peak Hold.
        """
        reduction = "mean" if str(reduction).lower() in ("mean", "average") else "max"
        if not self.available or self._handle is None:
            raise OSError(errno.ENOSPC, self.failure_reason or "preview cache is unavailable")
        # Very quiet but non-zero track (store peak > 0 means some real sample was
        # non-zero, since edge frames are merged in): lower the amplitude floor so
        # the 1e-5 clamp does not erase it. For every other track amin stays 1e-5.
        quiet_amin = 1e-12 if 0.0 < self.max_magnitude <= 1e-5 else 1e-5
        output_columns = max(1, int(output_columns))
        rows = self.n_bins
        expected = max(1, int(expected_total_columns), self.frame_count)
        out_store = np.empty((output_columns, rows), dtype=np.float32)
        valid_output = np.zeros(output_columns, dtype=bool)
        max_read_frames = max(1, self.MAX_VIEW_READ_BYTES // self._row_bytes)
        max_columns_by_bytes = max(
            1,
            int(max_read_frames * output_columns / expected),
        )
        batch_columns = max(1, min(self.VIEW_CHUNK_COLUMNS, max_columns_by_bytes))

        def read_bin_reduce(first_frame: int, last_frame: int) -> np.ndarray:
            """Read one time interval in bounded pieces and reduce per frequency bin."""
            reduced = None
            for read_first in range(first_frame, last_frame, max_read_frames):
                read_last = min(last_frame, read_first + max_read_frames)
                byte_count = (read_last - read_first) * self._row_bytes
                self._handle.seek(read_first * self._row_bytes, os.SEEK_SET)
                raw = bytearray(byte_count)
                raw_view = memoryview(raw)
                read_offset = 0
                while read_offset < byte_count:
                    chunk = self._handle.read(byte_count - read_offset)
                    if not chunk:
                        raise OSError(errno.EIO, "short read while rendering full-resolution preview")
                    raw_view[read_offset:read_offset + len(chunk)] = chunk
                    read_offset += len(chunk)
                source_frames = np.frombuffer(raw, dtype=np.float32).reshape(-1, rows)
                if reduction == "mean":
                    # Spek accumulates the FFT's log-power values and divides
                    # by the number of time windows; AW expresses the same
                    # level as 20*log10(magnitude) relative to its track peak.
                    frame_db = _amplitude_to_db(source_frames, ref=1.0, amin=quiet_amin, top_db=None)
                    part_reduced = np.sum(frame_db, axis=0, dtype=np.float64)
                else:
                    part_reduced = np.max(source_frames, axis=0)
                if reduced is None:
                    reduced = part_reduced
                elif reduction == "mean":
                    reduced += part_reduced
                else:
                    np.maximum(reduced, part_reduced, out=reduced)
            if reduced is None:
                return np.zeros(rows, dtype=np.float32)
            if reduction == "mean":
                reduced = (reduced / max(1, last_frame - first_frame)).astype(np.float32)
            return reduced

        chunk_start = 0
        while chunk_start < output_columns:
            chunk_end = min(output_columns, chunk_start + batch_columns)
            intervals = []
            valid_intervals = []
            for pixel_x in range(chunk_start, chunk_end):
                if expected > output_columns:
                    # Downsampling: mirror SpectrogramAccumulator.feed(). Frame i
                    # belongs to column floor(i*C/E), so column x owns the frame
                    # interval [ceil(x*E/C), ceil((x+1)*E/C)).
                    first = -((-pixel_x * expected) // output_columns)
                    last = -((-(pixel_x + 1) * expected) // output_columns)
                else:
                    # Upsampling (short tracks): the accumulator keeps one source
                    # frame per column and imshow expands those columns. Sample the
                    # same source column that nearest-neighbour rendering selects.
                    first = (pixel_x * expected) // output_columns
                    last = ((pixel_x + 1) * expected) // output_columns
                if last <= first:
                    last = first + 1
                first = min(first, max(0, expected - 1))
                last = min(max(first + 1, last), expected)
                available_first = min(first, self.frame_count)
                available_last = min(last, self.frame_count)
                intervals.append((available_first, available_last))
                if available_last > available_first:
                    valid_intervals.append((available_first, available_last))

            if not valid_intervals:
                out_store[chunk_start:chunk_end, :] = 0.0
                chunk_start = chunk_end
                continue

            read_first = min(item[0] for item in valid_intervals)
            read_last = max(item[1] for item in valid_intervals)
            read_frames = read_last - read_first

            # Adjacent output intervals share one contiguous source span. If it
            # fits the byte budget, read it once and reduce each output column.
            # Otherwise process this batch one pixel at a time, with read_bin_max
            # splitting even a single very long interval into <=16 MiB pieces.
            if read_frames <= max_read_frames:
                byte_count = read_frames * self._row_bytes
                self._handle.seek(read_first * self._row_bytes, os.SEEK_SET)
                raw = bytearray(byte_count)
                raw_view = memoryview(raw)
                read_offset = 0
                while read_offset < byte_count:
                    chunk = self._handle.read(byte_count - read_offset)
                    if not chunk:
                        raise OSError(errno.EIO, "short read while rendering full-resolution preview")
                    raw_view[read_offset:read_offset + len(chunk)] = chunk
                    read_offset += len(chunk)
                source_frames = np.frombuffer(raw, dtype=np.float32).reshape(-1, rows)
                for offset, (available_first, available_last) in enumerate(intervals):
                    pixel_x = chunk_start + offset
                    if available_last <= available_first:
                        # Store zero magnitude here; the shared dB conversion below
                        # turns it into the configured floor without special-casing
                        # a column after normalization.
                        out_store[pixel_x, :] = 0.0
                        continue
                    source_block = source_frames[
                        available_first - read_first:available_last - read_first, :
                    ]
                    if reduction == "mean":
                        source_db = _amplitude_to_db(source_block, ref=1.0, amin=quiet_amin, top_db=None)
                        out_store[pixel_x, :] = np.mean(source_db, axis=0, dtype=np.float32)
                    else:
                        out_store[pixel_x, :] = np.max(source_block, axis=0)
                    valid_output[pixel_x] = True
            else:
                for offset, (available_first, available_last) in enumerate(intervals):
                    pixel_x = chunk_start + offset
                    if available_last <= available_first:
                        # Store zero magnitude here; the shared dB conversion below
                        # turns it into the configured floor without special-casing
                        # a column after normalization.
                        out_store[pixel_x, :] = 0.0
                        continue
                    out_store[pixel_x, :] = read_bin_reduce(available_first, available_last)
                    valid_output[pixel_x] = True

            chunk_start = chunk_end

        normalization_reference = self.max_magnitude
        if normalization_reference <= 0.0:
            out_store[:, :] = CLIP_DB_MIN
        elif reduction == "mean":
            # out_store already contains the mean of each frame's dB values.
            # Subtract the track-wide peak reference only after temporal averaging.
            reference_db = 20.0 * np.log10(max(quiet_amin, normalization_reference))
            out_store -= reference_db
            np.clip(out_store, CLIP_DB_MIN, 0.0, out=out_store)
            out_store[~valid_output, :] = CLIP_DB_MIN
        else:
            out_store = _amplitude_to_db(
                out_store.T, ref=normalization_reference, amin=quiet_amin, top_db=None
            ).T
            np.clip(out_store, CLIP_DB_MIN, 0.0, out=out_store)
            # When duration probing overestimates the decoded length, output
            # columns beyond frame_count must stay at the explicit display floor.
            out_store[~valid_output, :] = CLIP_DB_MIN

        return out_store.T, ()

    def close(self):
        handle, self._handle = self._handle, None
        if handle is not None:
            try:
                handle.close()
            except Exception:
                pass
        try:
            self._temp_dir.cleanup()
        except Exception:
            pass
