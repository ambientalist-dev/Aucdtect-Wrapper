"""Bounded float32 PCM streams from FFmpeg, with the Takc.exe fallback for TAK.

Tool paths and the missing-Takc notice arrive as arguments from AW.py.
"""
from __future__ import annotations

from aw_config import (FFMPEG_STDERR_MAX_LINES, FFMPEG_STREAM_TIMEOUT_SECONDS, FFMPEG_TERMINATE_GRACE_SECONDS)
from aw_decode import (_ffmpeg_decode_loglevel, _is_unsupported_tak_codec_error)
import logging
import subprocess
import threading
import time
import queue
from collections import deque
from pathlib import Path
import numpy as np

logger = logging.getLogger("aucdtect_wrapper")


# ------------------------------------------------------------------
# FFmpeg PCM streaming
# ------------------------------------------------------------------


def ffmpeg_stream_mono_f32(src: Path, sr: int, chunk_frames: int, proc_sink=None,
                           *, ffmpeg_cmd: str, takc_cmd: str, notify_takc_required):
    """Stream mono float32 PCM, retrying a failed TAK decode through Takc.exe.

    Retry is allowed only before the first PCM block is yielded, so a partial
    FFmpeg decode can never be restarted at sample zero and duplicated.
    """
    yielded = False
    try:
        for block in _ffmpeg_stream_pcm_f32_impl(
            src, sr, chunk_frames, ffmpeg_cmd=ffmpeg_cmd, takc_cmd=takc_cmd, use_takc=False, output_channels=1,
            proc_sink=proc_sink,
        ):
            yielded = True
            yield block
    except (RuntimeError, OSError, ValueError) as exc:
        if yielded or src.suffix.lower() != ".tak":
            raise
        if not Path(takc_cmd).is_file():
            if _is_unsupported_tak_codec_error(str(exc)):
                notify_takc_required(src)
            raise
        logger.warning(
            "FFmpeg could not decode TAK file %s; retrying through Takc.exe: %s",
            src, exc,
        )
        yield from _ffmpeg_stream_pcm_f32_impl(
            src, sr, chunk_frames, ffmpeg_cmd=ffmpeg_cmd, takc_cmd=takc_cmd, use_takc=True, output_channels=1,
            proc_sink=proc_sink,
        )


def ffmpeg_stream_stereo_f32(src: Path, sr: int, chunk_frames: int,
                             *, ffmpeg_cmd: str, takc_cmd: str, notify_takc_required):
    """Stream stereo float32 PCM, retrying a failed TAK decode through Takc.exe."""
    yielded = False
    try:
        for block in _ffmpeg_stream_pcm_f32_impl(
            src, sr, chunk_frames, ffmpeg_cmd=ffmpeg_cmd, takc_cmd=takc_cmd, use_takc=False, output_channels=2,
        ):
            yielded = True
            yield block
    except (RuntimeError, OSError, ValueError) as exc:
        if yielded or src.suffix.lower() != ".tak":
            raise
        if not Path(takc_cmd).is_file():
            if _is_unsupported_tak_codec_error(str(exc)):
                notify_takc_required(src)
            raise
        logger.warning(
            "FFmpeg could not decode TAK file %s; retrying stereo analysis through Takc.exe: %s",
            src, exc,
        )
        yield from _ffmpeg_stream_pcm_f32_impl(
            src, sr, chunk_frames, ffmpeg_cmd=ffmpeg_cmd, takc_cmd=takc_cmd, use_takc=True, output_channels=2,
        )


def _ffmpeg_stream_pcm_f32_impl(
    src: Path,
    sr: int,
    chunk_frames: int,
    *,
    use_takc: bool = False,
    output_channels: int = 1,
    proc_sink=None,
    ffmpeg_cmd: str,
    takc_cmd: str,
):
    """Stream float32 PCM in bounded frame chunks with a fixed output channel count.

    With use_takc=True, official Takc.exe supplies a streaming WAV on stdin;
    FFmpeg performs resampling and f32le output. No intermediate WAV is created.
    A one-channel result is a 1-D array; multi-channel results are [frames, channels].
    """
    output_channels = max(1, min(2, int(output_channels)))
    input_arg = "pipe:0" if use_takc else str(src)
    takc_proc = None
    takc_stderr_tail = deque(maxlen=FFMPEG_STDERR_MAX_LINES)
    takc_stderr_thread = None
    if use_takc:
        if src.suffix.lower() != ".tak" or not Path(takc_cmd).is_file():
            raise RuntimeError(f"Takc.exe is unavailable for TAK input: {src}")
        try:
            takc_proc = subprocess.Popen(
                [takc_cmd, "-d", str(src), "-"],
                stdin=subprocess.DEVNULL,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                bufsize=0,
            )
        except OSError as exc:
            raise RuntimeError(f"could not start Takc.exe for {src}: {exc}") from exc

        def _drain_takc_stderr():
            try:
                for raw_line in iter(takc_proc.stderr.readline, b""):
                    line = raw_line.decode("utf-8", errors="replace").rstrip()
                    if line:
                        takc_stderr_tail.append(line)
            except (OSError, ValueError):
                pass

        takc_stderr_thread = threading.Thread(
            target=_drain_takc_stderr, name="takc-stderr", daemon=True
        )
        takc_stderr_thread.start()


    cmd = [
        ffmpeg_cmd,
        "-nostdin", "-v", _ffmpeg_decode_loglevel(src, use_takc=use_takc),
        "-i", input_arg,
        "-map", "0:a:0",
        "-vn", "-sn", "-dn",
        "-f", "f32le",
        "-acodec", "pcm_f32le",
        "-ac", str(output_channels),
        "-ar", str(sr),
        "-"
    ]

    try:
        proc = subprocess.Popen(
            cmd,
            stdin=(takc_proc.stdout if takc_proc is not None else subprocess.DEVNULL),
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            # Unbuffered: stdout.read(n) returns as soon as any bytes arrive, so progress stays visible.
            bufsize=0,
        )
        # The child FFmpeg owns the read end now; close the parent's duplicate
        # so Takc receives a broken pipe promptly if FFmpeg exits early.
        if takc_proc is not None and takc_proc.stdout is not None:
            takc_proc.stdout.close()
    except Exception:
        if takc_proc is not None and takc_proc.poll() is None:
            try:
                takc_proc.terminate()
                takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            except Exception:
                try:
                    takc_proc.kill()
                    takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
                except Exception:
                    logger.debug("Ignored error in _ffmpeg_stream_pcm_f32_impl", exc_info=True)
        if takc_stderr_thread is not None:
            takc_stderr_thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
        try:
            if takc_proc is not None and takc_proc.stderr is not None:
                takc_proc.stderr.close()
        except OSError:
            pass
        raise
    if proc_sink is not None:
        # Hand the live Popen to the caller (early-start worker) so that a cancel
        # can terminate FFmpeg even while this generator is blocked in readinto().
        try:
            proc_sink(proc)
        except Exception:
            logger.debug("Ignored error in _ffmpeg_stream_pcm_f32_impl", exc_info=True)
    last_progress = time.monotonic()
    stderr_tail = deque(maxlen=FFMPEG_STDERR_MAX_LINES)
    finished = threading.Event()
    timed_out = threading.Event()

    def _drain_stderr():
        # Always drain stderr, but retain only the last few lines in memory.
        try:
            for raw_line in iter(proc.stderr.readline, b""):
                line = raw_line.decode("utf-8", errors="replace").rstrip()
                if line:
                    stderr_tail.append(line)
        except (OSError, ValueError):
            pass

    def _watchdog():
        timeout = FFMPEG_STREAM_TIMEOUT_SECONDS
        poll = max(0.05, min(1.0, timeout / 4.0))
        while True:
            if finished.wait(poll):
                return
            if time.monotonic() - last_progress > timeout:
                break
        timed_out.set()
        try:
            proc.terminate()
        except OSError:
            pass
        try:
            proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
        except subprocess.TimeoutExpired:
            try:
                proc.kill()
            except OSError:
                pass
            try:
                proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            except subprocess.TimeoutExpired:
                pass

    stderr_thread = threading.Thread(
        target=_drain_stderr, name="ffmpeg-stderr", daemon=True
    )
    watchdog_thread = threading.Thread(
        target=_watchdog, name="ffmpeg-watchdog", daemon=True
    )
    stderr_thread.start()
    watchdog_thread.start()

    chunk_frames = max(1, int(chunk_frames))
    total_values = chunk_frames * output_channels
    total_bytes = total_values * 4
    stream_error = None

    try:
        while True:
            # Read straight into the handed-out array (no bytearray accumulation or copy).
            buf = np.empty(total_values, dtype=np.float32)
            mv = memoryview(buf).cast("B")
            filled = 0
            while filled < total_bytes:
                n = proc.stdout.readinto(mv[filled:])
                if not n:
                    break
                filled += n
                last_progress = time.monotonic()  # progress marker for watchdog
            bytes_per_frame = 4 * output_channels
            if filled % bytes_per_frame:
                raise RuntimeError("FFmpeg returned an incomplete float32 PCM frame")
            frames = filled // bytes_per_frame
            if frames == 0:
                break
            # While the consumer works on the chunk, FFmpeg is idle by our
            # own choice; the inactivity watchdog must not count that time.
            last_progress = float("inf")
            used = buf if frames == chunk_frames else buf[:frames * output_channels]
            yield used if output_channels == 1 else used.reshape(frames, output_channels)
            last_progress = time.monotonic()
            if filled < total_bytes:
                break
    except BaseException as exc:
        stream_error = exc
        raise
    finally:
        # On normal EOF, give FFmpeg a moment to exit so a clean finish is not
        # mistaken for a still-running process and terminated (rc != 0).
        if stream_error is None and proc.poll() is None:
            try:
                proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            except subprocess.TimeoutExpired:
                pass
        # If the consumer abandons the generator early, don't leave FFmpeg
        # running or blocked on a full stdout pipe.
        if proc.poll() is None:
            try:
                proc.terminate()
            except OSError:
                pass
            try:
                proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            except subprocess.TimeoutExpired:
                try:
                    proc.kill()
                except OSError:
                    pass
                try:
                    proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
                except subprocess.TimeoutExpired:
                    pass

        finished.set()
        try:
            if proc.stdout:
                proc.stdout.close()
        except OSError:
            pass
        # Let the drain thread hit EOF on its own (the child is dead, so the
        # pipe closes). Never close proc.stderr while that thread may still be
        # blocked in readline() on it; only close once the thread has exited.
        stderr_thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
        if not stderr_thread.is_alive():
            try:
                if proc.stderr:
                    proc.stderr.close()
            except OSError:
                pass
        watchdog_thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)

        takc_returncode = None
        if takc_proc is not None:
            if stream_error is None and proc.returncode == 0 and takc_proc.poll() is None:
                try:
                    takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
                except subprocess.TimeoutExpired:
                    pass
            if takc_proc.poll() is None:
                try:
                    takc_proc.terminate()
                except OSError:
                    pass
                try:
                    takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
                except subprocess.TimeoutExpired:
                    try:
                        takc_proc.kill()
                    except OSError:
                        pass
                    try:
                        takc_proc.wait(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
                    except subprocess.TimeoutExpired:
                        pass
            takc_returncode = takc_proc.returncode
            if takc_stderr_thread is not None:
                takc_stderr_thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS)
            try:
                if takc_proc.stderr and (takc_stderr_thread is None or not takc_stderr_thread.is_alive()):
                    takc_proc.stderr.close()
            except OSError:
                pass

        if stream_error is None:
            if timed_out.is_set():
                raise RuntimeError(
                    f"ffmpeg timed out after {FFMPEG_STREAM_TIMEOUT_SECONDS}s for {src}"
                    + (f": {' | '.join(stderr_tail)}" if stderr_tail else "")
                )
            if proc.returncode != 0:
                detail = " | ".join(stderr_tail)
                if takc_proc is not None:
                    takc_detail = " | ".join(takc_stderr_tail)
                    if takc_detail:
                        detail = (detail + " | " if detail else "") + "Takc: " + takc_detail
                    if takc_returncode is not None:
                        detail = (detail + " | " if detail else "") + f"Takc exit code {takc_returncode}"
                raise RuntimeError(
                    f"ffmpeg exited with code {proc.returncode} for {src}"
                    + (f": {detail}" if detail else "")
                )
            if takc_proc is not None and takc_returncode != 0:
                detail = " | ".join(takc_stderr_tail)
                raise RuntimeError(
                    f"Takc.exe exited with code {takc_returncode} for {src}"
                    + (f": {detail}" if detail else "")
                )


class EarlyPcmStream:
    """Mono float32 PCM decoded by FFmpeg on a worker thread, started before the
    consumer needs the first block.

    The Real-Time preview builds its figure, background and palette (about a second
    of Matplotlib work) before the first STFT column. Starting FFmpeg first lets the
    decode overlap that work; the bounded queue (depth x PREVIEW_CHUNK_SAMPLES x 4
    bytes, ~2 MB at the default depth) stops the decoder from running far ahead.

    stream_mono is the caller's ffmpeg_stream_mono_f32() with its tool paths bound.

    Iterating yields exactly what stream_mono() would yield and raises
    the same exception from the same place, so the consumer loop can treat both alike.

    close() is the guaranteed cancel: it stops the worker, kills FFmpeg through the
    Popen handed over by the generator and waits (bounded) for the thread. Calling it after a normal EOF is a no-op."""

    _END = object()

    def __init__(self, src: Path, sr: int, chunk_frames: int, depth: int = 8,
                 *, stream_mono):
        self._stream_mono = stream_mono
        self._src = src
        self._sr = int(sr)
        self._chunk_frames = int(chunk_frames)
        self._queue = queue.Queue(maxsize=max(2, int(depth)))
        self._stop = threading.Event()
        self._finished = threading.Event()
        self._lock = threading.Lock()
        self._proc = None
        self._error = None
        self._thread = None
        self._exhausted = False

    def start(self) -> "EarlyPcmStream":
        with self._lock:
            if self._thread is None and not self._stop.is_set():
                self._thread = threading.Thread(
                    target=self._run, name="preview-early-ffmpeg", daemon=True)
                self._thread.start()
        return self

    @staticmethod
    def _signal(proc, hard: bool) -> None:
        try:
            if proc.poll() is None:
                proc.kill() if hard else proc.terminate()
        except Exception:
            logger.debug("Ignored error in _signal", exc_info=True)

    def _on_proc(self, proc) -> None:
        with self._lock:
            self._proc = proc
            cancelled = self._stop.is_set()
        if cancelled:
            # close() ran before FFmpeg existed: do not let it decode anything.
            self._signal(proc, hard=True)

    def _put(self, item) -> bool:
        while not self._stop.is_set():
            try:
                self._queue.put(item, timeout=0.1)
                return True
            except queue.Full:
                continue
        return False

    def _run(self) -> None:
        gen = None
        try:
            gen = self._stream_mono(
                self._src, self._sr, self._chunk_frames, proc_sink=self._on_proc)
            for chunk in gen:
                if not self._put(chunk):
                    break
        except BaseException as exc:            # re-raised in the consumer thread
            if not self._stop.is_set():
                self._error = exc
        finally:
            if gen is not None:
                try:
                    gen.close()                 # runs the generator's own FFmpeg cleanup
                except BaseException:
                    pass
            self._finished.set()
            self._put(self._END)

    def __iter__(self):
        return self

    def __next__(self):
        self.start()
        while True:
            if self._exhausted:
                raise StopIteration
            try:
                item = self._queue.get(timeout=0.25)
            except queue.Empty:
                # Every chunk is queued before _finished is set, so an empty queue
                # after that means the worker ended without a sentinel (cancel path).
                if self._finished.is_set() and self._queue.empty():
                    item = self._END
                else:
                    continue
            if item is self._END:
                self._exhausted = True
                error = self._error
                if error is not None and not self._stop.is_set():
                    raise error
                raise StopIteration
            return item

    def close(self) -> None:
        self._stop.set()
        with self._lock:
            thread = self._thread
            proc = self._proc
        if thread is None:
            return
        if proc is not None:
            # Hard kill at once: the decoded PCM is being discarded, and a polite
            # terminate() is ignored on POSIX while FFmpeg is blocked writing into a
            # full pipe nobody reads any more (Windows terminate() is already hard).
            self._signal(proc, hard=True)
        thread.join(timeout=FFMPEG_TERMINATE_GRACE_SECONDS + 1.0)
        if thread.is_alive():
            with self._lock:
                proc = self._proc
            if proc is not None:
                self._signal(proc, hard=True)
            thread.join(timeout=2.0 * FFMPEG_TERMINATE_GRACE_SECONDS + 1.0)
        try:
            while True:
                self._queue.get_nowait()
        except queue.Empty:
            pass
