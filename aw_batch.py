# SPDX-License-Identifier: GPL-3.0-or-later
"""Analysis of tracks and folders: inputs, worker pool, track results, console summary.

Everything AW can replace at run time arrives in BatchDeps, which AW builds for
each call.
"""
from __future__ import annotations

import logging
import math
import os
import sys
import threading
import time
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor, as_completed
from dataclasses import dataclass
from pathlib import Path

from aw_aucdtect import _forward_only
from aw_config import (
    CFG,
    _FLAC_EXTENDED_MD5_INFO,
    _FLAC_MD5_STATUS_REASONS,
    NOTE_ANALYSIS_FAILED,
    NOTE_ANALYSIS_STEREO_FALLBACK,
    NOTE_CONVERSION_FAILED,
    NOTE_DISK_FULL,
    NOTE_DURATION_UNKNOWN,
    NOTE_HASH_FAILED,
    NOTE_PROCESSING_FAILED,
    NOTE_SOURCE_INFO_FAILED,
    NOTE_SPECTROGRAM_FAILED,
    NOTE_TAKC_REQUIRED,
    SUPPORTED_EXT,
    SUSPECT_DIR_NAME,
    TARGET_SR,
    TRACK_COOLDOWN_SECONDS,
)
from aw_console import (
    print_table_header,
    print_table_row,
    print_waiting,
    reset_table_header,
    _CONSOLE_LOCK,
)
from aw_decode import (
    decode_progress_share,
    get_process_temp_wav_path,
    _DISK_FULL_LOCK,
    _DISK_FULL_TASKS,
    _estimate_temp_wav_bytes,
    _remove_track_temp_files,
    _TAKC_MISSING_TASKS,
    _TEMP_DISK_GATE,
)
from aw_decode_check import _DECODE_WARNINGS_LOCK
from aw_md5_verify import VERIFY_MATCH, read_md5_decisions
from aw_export import MAX_AUTO_JOBS
from aw_media import derive_display_title
from aw_tools import build_spectrogram_names, safe_mkdir, sanitize_filename

logger = logging.getLogger("aucdtect_wrapper")


@dataclass(frozen=True)
class BatchDeps:
    check_required_tools: Callable
    process_group: Callable
    album_name: Callable
    duration: Callable
    resample_format: Callable
    sha256_file: Callable
    create_temp_wav: Callable
    run_aucdtect: Callable
    export_spectrogram: Callable
    write_report: Callable
    spectro_gate: object
    emit_track_start: Callable
    emit_track_progress: Callable
    emit_track_warn: Callable
    emit_track_done: Callable
    emit_track_spectro: Callable
    emit_track_report: Callable
    get_decode_warning: Callable
    get_decode_info: Callable
    get_source_info_warning: Callable
    pop_decode_warning: Callable
    get_hash_warning: Callable
    pop_hash_warning: Callable
    hash_warnings: set
    temp_dir: Callable         # tempfile.gettempdir
    emit_track_verified: Callable | None = None
    emit_md5_offer: Callable | None = None
    emit_md5_wait: Callable | None = None
    get_md5_candidate: Callable | None = None
    can_verify_md5: Callable | None = None


# ------------------------------------------------------------------
# Batch processing
# ------------------------------------------------------------------

def process_inputs(paths: list, *, deps: BatchDeps) -> int:
    """Analyze any mix of folders and individual audio files.

    - A folder is scanned non-recursively.
    - A file is analyzed on its own; unsupported extensions are skipped.
    - Everything that lives in the same folder forms one batch (one report,
      one review_spectrograms directory). Inputs from different folders are
      processed as consecutive batches, with track numbers continuing
      across batches so --protocol indices stay unique.
    """
    if CFG.no_files_mode and CFG.spectro_only_mode:
        print(
            "Error: --spectro-only and --no-files cannot be combined "
            "(spectrograms are the only output of that mode)",
            file=sys.stderr,
        )
        return 2

    if CFG.aucdtect_only_mode and CFG.spectro_only_mode:
        print(
            "Error: --aucdtect-only and --spectro-only cannot be combined "
            "(one skips spectrograms, the other skips auCDtect)",
            file=sys.stderr,
        )
        return 2

    if not deps.check_required_tools():
        return 2

    groups = {}   # root Path -> list[Path]   (insertion-ordered)
    seen = set()
    skipped = []
    input_failed = False

    for raw in paths:
        p = Path(raw)
        if p.is_dir():
            try:
                found = [
                    f for f in sorted(p.iterdir())
                    if f.suffix.lower() in SUPPORTED_EXT and f.is_file()
                ]
            except Exception as e:
                print(f"Error: cannot read folder {p}: {e}", file=sys.stderr)
                input_failed = True
                continue
            root = p
        elif p.is_file():
            if p.suffix.lower() not in SUPPORTED_EXT:
                skipped.append(p.name)
                continue
            found = [p]
            root = p.parent
        else:
            print(f"Error: path not found: {raw}", file=sys.stderr)
            input_failed = True
            continue

        bucket = groups.setdefault(root, [])
        for f in found:
            key = os.path.normcase(str(f.resolve()))
            if key in seen:
                continue
            seen.add(key)
            bucket.append(f)

    for name in skipped:
        print(f"Skipped (unsupported format): {name}", file=sys.stderr)

    # Individually dropped files arrive in whatever order the shell chose;
    # sort within each batch so numbering is stable and matches folder mode.
    for root in groups:
        groups[root].sort(key=lambda f: f.name.lower())

    groups = {r: fl for r, fl in groups.items() if fl}
    if not groups:
        print("No supported audio files found", file=sys.stderr)
        return 1

    exit_code = 1 if input_failed else 0
    offset = 0
    pending_reports = []
    for root, files in groups.items():
        try:
            if CFG.md5_offer:
                rc = deps.process_group(root, files, offset, pending_reports)
            else:
                rc = deps.process_group(root, files, offset)
        except Exception as e:
            logger.exception("Folder failed: %s", root)
            print(f"Error: analysis failed for folder {root}: {e}", file=sys.stderr)
            rc = 1
        offset += len(files)
        exit_code = max(exit_code, rc)
    if pending_reports:
        exit_code = max(exit_code, _finish_pending_reports(pending_reports, deps))
    return exit_code


def _source_stamp(path: Path):
    try:
        st = path.stat()
        return st.st_size, st.st_mtime_ns
    except OSError:
        return None


def _finish_pending_reports(pending: list, deps: BatchDeps) -> int:
    """Ask once for every candidate, then finalize the affected folder reports."""
    count = 0
    for candidates, _finalize in pending:
        for result, src, _stamp in candidates:
            deps.emit_md5_offer(result["global_index"], str(src.resolve()))
            count += 1
    deps.emit_md5_wait(count)
    decisions = read_md5_decisions(sys.stdin) if sys.stdin is not None else {}

    exit_code = 0
    for candidates, finalize in pending:
        for result, src, stamp in candidates:
            index = result["global_index"]
            status = decisions.get(index, "skipped")
            if status == VERIFY_MATCH and (stamp is None or _source_stamp(src) != stamp):
                status = "changed"
            if status == VERIFY_MATCH:
                result["decode_warning"] = []
                result["decode_info"] = _FLAC_EXTENDED_MD5_INFO
                if deps.emit_track_verified is not None:
                    deps.emit_track_verified(index)
            else:
                result["decode_warning"] = list(result["decode_warning"]) + [_FLAC_MD5_STATUS_REASONS[status]]
        try:
            exit_code = max(exit_code, finalize())
        except Exception as exc:
            logger.exception("Could not finish a report")
            print(f"Error: could not finish a report: {exc}", file=sys.stderr)
            exit_code = 1
    return exit_code


@dataclass(frozen=True)
class _Batch:
    """What every track of one folder shares."""
    suspect_dir: Path
    spectro_names: dict
    duration_lookup: dict
    use_hours: bool
    deps: BatchDeps


def _safe_duration(p: Path, deps: BatchDeps) -> float:
    """Duration in seconds, 0.0 when it cannot be determined."""
    try:
        return deps.duration(p)
    except Exception:
        return 0.0


def _convert_and_hash(batch: _Batch, idx: int, p: Path) -> tuple[bool, str]:
    """Slow, auCDtect-independent prep work for one track: the ffmpeg
    WAV conversion and the SHA-256 of the source. Returns (ok, sha)."""
    deps = batch.deps
    ok = True
    if CFG.spectro_only_mode:
        return ok, deps.sha256_file(p, task_id=idx)

    # Hash the source while FFmpeg decodes it. Done one after the other,
    # a long lossless file (an hour-long APE, say) sat at 0% for the
    # decode time plus the hash time. The thread passes no task_id:
    # create_temp_wav() clears this task's warning flags when it starts,
    # so a failed hash is reported below, after the conversion.
    hash_box = {}
    # One high-water mark for every FFmpeg run of this track: create_temp_wav()
    # may start FFmpeg again (other channel layout, extended path) and each run
    # counts from 0%, which would move the bar backwards.
    decode_sent = [0]
    decode_share = decode_progress_share(batch.duration_lookup.get(p, 0.0), p.suffix)

    def _decode_progress(fraction):
        # Rounded up once, from the exact fraction: the first positive
        # FFmpeg report already moves the bar to 1%, however long the track.
        share = min(decode_share,
                    max(1, math.ceil(fraction * decode_share)))
        if share > decode_sent[0]:
            decode_sent[0] = share
            deps.emit_track_progress(idx, share)

    def _hash_worker():
        hash_box["sha"] = deps.sha256_file(p)

    hash_thread = threading.Thread(
        target=_hash_worker, name=f"sha256-{idx}", daemon=True)
    hash_thread.start()
    try:
        track_tmp_wav = get_process_temp_wav_path(task_id=idx)
        try:
            if track_tmp_wav.exists():
                track_tmp_wav.unlink()
        except Exception:
            logger.debug("Ignored error in prepare_track", exc_info=True)
        try:
            ok = deps.create_temp_wav(
                p, track_tmp_wav, task_id=idx,
                duration_s=batch.duration_lookup.get(p, 0.0),
                on_progress=_decode_progress)
        except Exception as e:
            logger.warning("prepare_track: conversion crashed for %s: %s", p, e)
            ok = False
    finally:
        hash_thread.join()

    file_sha = hash_box.get("sha") or "0" * 64
    if file_sha == "0" * 64:
        with _DECODE_WARNINGS_LOCK:
            deps.hash_warnings.add(idx)
        deps.emit_track_warn(idx, "HASH")
    return ok, file_sha


def _log_decode_diagnostics(idx: int, p: Path, deps: BatchDeps) -> tuple[list, str, bool]:
    """Log and announce what the conversion found out about the source.
    Returns (decode_warning, decode_info, source_info_warning)."""
    # A decode warning is non-fatal: keep the converted WAV and let auCDtect run.
    # Spectrograms-only mode does not create a temporary WAV and is never checked here.
    if CFG.spectro_only_mode:
        deps.pop_decode_warning(idx)
        decode_warning = []
        decode_info = ""
    else:
        # Keep the stored copy until this track has fully completed so the exception
        # fallback can still attach the warning to its ERROR result if needed.
        decode_warning = deps.get_decode_warning(idx)
        decode_info = deps.get_decode_info(idx)
    if decode_warning:
        logger.warning("FLAC decode warning for %s: %s", p, "; ".join(decode_warning))
        deps.emit_track_warn(idx, "DECODE")
    elif decode_info:
        # Information only: no @TRACK_WARN, the auCDtect result is not qualified.
        logger.info("FLAC info for %s: %s", p, decode_info)

    source_info_warning = deps.get_source_info_warning(idx)
    if source_info_warning:
        logger.warning("Could not read FLAC source metadata for %s", p)
        deps.emit_track_warn(idx, "SOURCE_INFO")
    return decode_warning, decode_info, source_info_warning


def _format_track_duration(duration_value: float, duration_valid: bool, use_hours: bool) -> str:
    """The track list duration: MM:SS, or HH:MM:SS when the folder has an hour-long track."""
    try:
        rounded = int(duration_value + 0.5) if duration_valid else 0
    except Exception:
        rounded = 0
    _dur_h, _dur_rem = divmod(rounded, 3600)
    _dur_m, _dur_s = divmod(_dur_rem, 60)
    if use_hours:
        dur = f"{_dur_h:02d}:{_dur_m:02d}:{_dur_s:02d}"
    else:
        dur = f"{_dur_m:02d}:{_dur_s:02d}"
    return dur


def _source_kbps(p: Path, duration_value: float, duration_valid: bool) -> int:
    """Effective bitrate of the source file (size / duration), shown in the track list."""
    try:
        file_size_bytes = p.stat().st_size
        kbps = int(round((file_size_bytes * 8) / duration_value / 1000)) if duration_valid else 0
    except Exception:
        kbps = 0
    return kbps


def _export_only_spectrogram(batch: _Batch, idx: int, p: Path, notes: list) -> tuple[str, bool]:
    """--spectro-only: the PNG is the whole job. Returns (label, spectro_created)."""
    deps = batch.deps
    spectro_created = False
    # --no-files is rejected together with --spectro-only by
    # process_inputs(); keep this guard as a second line of defence.
    if not CFG.no_files_mode:
        try:
            safe_mkdir(batch.suspect_dir)
        except Exception as e:
            logger.debug("Could not create spectrogram directory %s: %s", batch.suspect_dir, e)

        out_png = batch.suspect_dir / batch.spectro_names[p]
        spectro_created = bool(deps.export_spectrogram(
            p, out_png,
            on_progress=lambda pct: deps.emit_track_progress(idx, pct),
        ))
        if spectro_created:
            deps.emit_track_spectro(idx)
        else:
            notes.append(NOTE_SPECTROGRAM_FAILED)
            deps.emit_track_warn(idx, "SPECTROGRAM")

    # In this mode creating the PNG is the entire job. Do not show
    # SPECTRUM as a success when the export failed or was skipped.
    final_label = "SPECTRUM" if spectro_created else "error"
    return final_label, spectro_created


def _note_failed_conversion(idx: int, notes: list, deps: BatchDeps) -> bool:
    """Explain why there is no WAV to analyze. Returns True for a full disk."""
    with _DISK_FULL_LOCK:
        disk_full = idx in _DISK_FULL_TASKS
        _DISK_FULL_TASKS.discard(idx)
        takc_missing = idx in _TAKC_MISSING_TASKS
        _TAKC_MISSING_TASKS.discard(idx)
    if disk_full:
        notes.append(NOTE_DISK_FULL)
        deps.emit_track_warn(idx, "DISK_FULL")
    elif takc_missing:
        notes.append(NOTE_TAKC_REQUIRED)
        deps.emit_track_warn(idx, "CONVERSION_FAILED")
    else:
        notes.append(NOTE_CONVERSION_FAILED)
        deps.emit_track_warn(idx, "CONVERSION_FAILED")
    return disk_full


def _analyze_wav(batch: _Batch, idx: int, p: Path, track_tmp_wav: Path,
                 decode_share: int, notes: list) -> tuple[str, float, bool]:
    """Run auCDtect on the prepared WAV and render the spectrogram if wanted.
    Returns (label, confidence, spectro_created)."""
    deps = batch.deps
    spectro_created = False
    final_label, conf, stereo_fallback_used = deps.run_aucdtect(
        track_tmp_wav,
        on_progress=_forward_only(lambda pct: deps.emit_track_progress(
            idx, min(99, decode_share
                     + pct * (99 - decode_share) // 100))),
        source_path=p,
    )
    if stereo_fallback_used:
        notes.append(NOTE_ANALYSIS_STEREO_FALLBACK)
    if final_label == "error":
        notes.append(NOTE_ANALYSIS_FAILED)
        deps.emit_track_warn(idx, "ANALYSIS_FAILED")

    # The WAV is no longer needed. Free it now: a worker that then
    # waits in the spectrogram gate must not sit on ~50 MB of temp disk.
    try:
        if track_tmp_wav.exists():
            track_tmp_wav.unlink()
    except Exception:
        logger.debug("Ignored error in process_single_track", exc_info=True)
    _TEMP_DISK_GATE.release(idx)

    # --no-files: neither "all tracks" nor the automatic suspect
    # (MPEG/UNKNOWN) spectrograms are rendered, and the
    # review_spectrograms folder is never created.
    # --aucdtect-only: no spectrogram of any kind.
    if not CFG.no_files_mode and not CFG.aucdtect_only_mode and (
        CFG.spectrogram_for_all or final_label in ("MPEG", "UNKNOWN")
    ):
        try:
            safe_mkdir(batch.suspect_dir)
        except Exception:
            logger.debug("Ignored error in process_single_track", exc_info=True)

        out_png = batch.suspect_dir / batch.spectro_names[p]
        spectro_created = bool(deps.export_spectrogram(p, out_png))
        if spectro_created:
            deps.emit_track_spectro(idx)
        else:
            notes.append(NOTE_SPECTROGRAM_FAILED)
            deps.emit_track_warn(idx, "SPECTROGRAM")
    return final_label, conf, spectro_created


def process_single_track(batch: _Batch, idx: int, p: Path) -> dict:
    """Convert, analyze and announce one track; returns its result row."""
    deps = batch.deps
    if CFG.protocol_enabled:
        time.sleep(TRACK_COOLDOWN_SECONDS)

    # --- Title handling ---
    raw_title = p.stem or ""
    display_title = derive_display_title(raw_title)

    # (emit_track_start for every track is sent up front, before the
    # worker pool starts - see _run_tracks() - so the whole list appears at once.)

    # --- WAV preparation ---
    # Not needed in spectro-only mode: spectrograms are read from the source file.
    track_tmp_wav = get_process_temp_wav_path(task_id=idx)
    ok, file_sha = _convert_and_hash(batch, idx, p)
    decode_share = decode_progress_share(batch.duration_lookup.get(p, 0.0), p.suffix)

    decode_warning, decode_info, source_info_warning = _log_decode_diagnostics(idx, p, deps)

    md5_candidate = False
    md5_stamp = None
    if (CFG.md5_offer and decode_warning and deps.get_md5_candidate is not None
            and deps.can_verify_md5 is not None):
        try:
            md5_candidate = bool(deps.get_md5_candidate(idx) and deps.can_verify_md5(p))
            if md5_candidate:
                md5_stamp = _source_stamp(p)
                md5_candidate = md5_stamp is not None
        except Exception as exc:
            logger.debug("Could not prepare FLAC MD5 offer for %s: %s", p, exc)
            md5_candidate = False

    hash_warning = deps.get_hash_warning(idx)

    dur_s = batch.duration_lookup.get(p, 0.0)
    try:
        duration_value = float(dur_s)
        duration_valid = math.isfinite(duration_value) and duration_value > 0.0
    except (TypeError, ValueError, OverflowError):
        duration_value = 0.0
        duration_valid = False

    notes = []
    if source_info_warning:
        notes.append(NOTE_SOURCE_INFO_FAILED)
    if hash_warning:
        notes.append(NOTE_HASH_FAILED)
    if not duration_valid:
        notes.append(NOTE_DURATION_UNKNOWN)
        logger.warning("Could not determine source duration for %s", p)
        deps.emit_track_warn(idx, "DURATION")

    dur = _format_track_duration(duration_value, duration_valid, batch.use_hours)
    kbps = _source_kbps(p, duration_value, duration_valid)

    spectro_created = False
    disk_full = False

    if CFG.spectro_only_mode:
        conf = 0.0
        final_label, spectro_created = _export_only_spectrogram(batch, idx, p, notes)
    elif not ok:
        final_label = "error"
        conf = 0.0
        disk_full = _note_failed_conversion(idx, notes, deps)
    else:
        final_label, conf, spectro_created = _analyze_wav(
            batch, idx, p, track_tmp_wav, decode_share, notes)

    try:
        if track_tmp_wav.exists():
            track_tmp_wav.unlink()
    except Exception:
        logger.debug("Ignored error in process_single_track", exc_info=True)

    deps.emit_track_progress(idx, 100)
    deps.emit_track_done(idx, final_label, conf)
    deps.pop_decode_warning(idx)
    deps.pop_hash_warning(idx)

    return {
        "index": idx,
        "title_raw": raw_title,
        "title_display": display_title,
        "label": final_label,
        "confidence": conf,
        "duration": dur,
        "kbps": kbps,
        "src": p.suffix.lstrip(".").upper(),
        "sha": file_sha,
        "spectro_created": spectro_created,
        "disk_full": disk_full,
        "decode_warning": decode_warning,
        "decode_info": decode_info,
        "md5_candidate": md5_candidate,
        "md5_stamp": md5_stamp,
        "notes": notes,
    }


def _gated_track(batch: _Batch, idx: int, p: Path) -> dict:
    """Parallel path: reserve temp-disk space for the WAV before converting."""
    if not CFG.spectro_only_mode:
        _TEMP_DISK_GATE.acquire(
            idx, _estimate_temp_wav_bytes(p, batch.duration_lookup.get(p, 0.0)))
    try:
        return process_single_track(batch, idx, p)
    finally:
        _TEMP_DISK_GATE.release(idx)


def _error_result(idx: int, p: Path, exc: BaseException, deps: BatchDeps) -> dict:
    """Result row for a track whose processing raised. The launcher is told
    too (DONE with "error"): without that it keeps showing "..." for it."""
    logger.warning("process_single_track failed for %s: %s", p, exc)
    logger.debug("process_single_track failure detail for %s", p, exc_info=True)
    _remove_track_temp_files(idx)
    decode_warning = deps.get_decode_warning(idx)
    source_info_warning = deps.get_source_info_warning(idx)
    if decode_warning:
        deps.emit_track_warn(idx, "DECODE")
    if source_info_warning:
        deps.emit_track_warn(idx, "SOURCE_INFO")
    try:
        deps.emit_track_warn(idx, "PROCESSING_FAILED")
        deps.emit_track_progress(idx, 100)
        deps.emit_track_done(idx, "error", 0.0)
    except Exception:
        logger.debug("Ignored error in _error_result", exc_info=True)
    hash_warning = deps.get_hash_warning(idx)
    notes = [NOTE_PROCESSING_FAILED]
    if source_info_warning:
        notes.append(NOTE_SOURCE_INFO_FAILED)
    if hash_warning:
        notes.append(NOTE_HASH_FAILED)
    result = {
        "index": idx,
        "title_raw": p.stem,
        "title_display": derive_display_title(p.stem),
        "label": "error",
        "confidence": 0.0,
        "duration": "00:00",
        "kbps": 0,
        "src": p.suffix.lstrip(".").upper(),
        "sha": "",
        "spectro_created": False,
        "decode_warning": deps.pop_decode_warning(idx),
        "notes": notes,
    }
    deps.pop_hash_warning(idx)
    return result


def _run_tracks(batch: _Batch, files: list, index_offset: int) -> list:
    """Process every track, printing table rows as they finish. Returns the
    result rows in track order, still numbered with the batch-wide index."""
    deps = batch.deps
    results = []
    total_files = len(files)
    completed_count = 0
    print_lock = _CONSOLE_LOCK

    def report_result(r: dict):
        nonlocal completed_count
        with print_lock:
            completed_count += 1
            if completed_count == 1:
                print_table_header()
            percent = int((completed_count / total_files) * 100)
            print_table_row(
                # Console numbering is per folder; r["index"] stays global
                # (protocol / temp-file id) until the results are collected.
                r["index"] - index_offset,
                r["title_display"],
                r["duration"],
                r["label"],
                int(round(r["confidence"])),
                percent,
                note="disk full" if r.get("disk_full") else "",
            )

    # --jobs 0 = one worker per track (capped), so the whole folder is
    # processed at once; otherwise exactly the requested number.
    jobs_n = min(len(files), MAX_AUTO_JOBS) if CFG.jobs == 0 else CFG.jobs
    jobs_n = max(1, jobs_n)
    # Note: outside --spectro-only the worker count comes from --jobs alone;
    # --spectro-jobs only caps how many spectrograms may render at once.
    if CFG.spectro_only_mode:
        # In this mode a spectrogram *is* the job, so a single worker made
        # --spectro-jobs meaningless (the gate never saw more than one job).
        jobs_n = max(jobs_n, min(len(files), deps.spectro_gate.slots_total))

    # Announce all tracks immediately: a frontend (the launcher) can then show
    # the full list from the start, with queued tracks sitting at 0%.
    for _idx, _p in enumerate(files, start=1 + index_offset):
        deps.emit_track_start(_idx, _p.name)

    if jobs_n <= 1:
        for idx, p in enumerate(files, start=1 + index_offset):
            try:
                r = process_single_track(batch, idx, p)
            except Exception as exc:
                # One failing track becomes an "error" row instead of
                # aborting the batch.
                r = _error_result(idx, p, exc, deps)
            results.append(r)
            report_result(r)
    else:
        with ThreadPoolExecutor(max_workers=jobs_n) as pool:
            futures = {
                pool.submit(_gated_track, batch, idx, p): idx
                for idx, p in enumerate(files, start=1 + index_offset)
            }
            for fut in as_completed(futures):
                try:
                    r = fut.result()
                except Exception as exc:
                    idx = futures[fut]
                    r = _error_result(idx, files[idx - 1 - index_offset], exc, deps)
                results.append(r)
                report_result(r)

        results.sort(key=lambda r: r["index"])
    return results


def _conversion_summary(results: list, files: list, deps: BatchDeps) -> str:
    """The "Conversion" field of the report header."""
    total_files = len(files)
    # total_files == len(results): one result per input file, even on error.
    resample_count = 0

    for r in results:
        try:
            _channels, sr, is_pcm16 = deps.resample_format(files[r["index"] - 1])
            # create_temp_wav() preserves the source channel count, so mono or
            # multichannel input does not by itself require a resample/channel conversion.
            if sr != TARGET_SR or not is_pcm16:
                resample_count += 1
        except Exception as e:
            logger.debug("process_folder: could not determine format for resample check: %s", e)
            resample_count += 1

    # conversion_str: "ffmpeg" (no file resampled), "ffmpeg / swr" (all files),
    # "ffmpeg / swr (N files)" (some files).
    if resample_count == 0:
        conversion_str = "ffmpeg, PCM S16LE 44.1 kHz, no resampling, no dither"
    elif resample_count == total_files:
        conversion_str = "ffmpeg / swr, PCM S16LE 44.1 kHz, no dither"
    else:
        nlabel = "file" if resample_count == 1 else "files"
        conversion_str = f"ffmpeg / swr ({resample_count} {nlabel}), PCM S16LE 44.1 kHz, no dither"
    return conversion_str


def _print_batch_summary(results: list, total_files: int, deps: BatchDeps) -> None:
    """The totals block under the console table."""
    if CFG.spectro_only_mode:
        # Count actual PNG exports, not merely rows whose label is not ERROR.
        # This also guards against any future path that leaves a non-error
        # classification behind after an unsuccessful export.
        ok_count = sum(1 for r in results if r.get("spectro_created"))
        err = total_files - ok_count

        print()
        print("---------------------------------------------------------------------------------")
        print(f" === [ SPECTROGRAMS: {ok_count:>3} ] === [ ERROR: {err:>3} ] ===")
        print("---------------------------------------------------------------------------------")
        print()
    else:
        cdda = sum(1 for r in results if r["label"] == "CDDA")
        mpeg = sum(1 for r in results if r["label"] == "MPEG")
        unknown = sum(1 for r in results if r["label"] == "UNKNOWN")
        err = sum(1 for r in results if r["label"] == "error")

        print()
        print("---------------------------------------------------------------------------------")
        print(f" === [ CDDA: {cdda:>3} ] === [ MPEG: {mpeg:>3} ] === [ UNKNOWN: {unknown:>3} ] === [ ERROR: {err:>3} ] ===")
        print("---------------------------------------------------------------------------------")
        print()
        if any(r.get("disk_full") for r in results):
            print(f"Not enough free space in the temp folder ({deps.temp_dir()}).")
            print("Free up space on that drive (or lower --jobs) and run these tracks again.")
            print()


def _announce_report(root: Path, album: str, report_ok, deps: BatchDeps) -> None:
    """Tell the console and the launcher where the report went."""
    # Never announce a report in --no-files mode: an HTML left over from an
    # earlier run would otherwise be reported as if it were just written.
    if not CFG.no_files_mode and not CFG.spectro_only_mode and report_ok is not False:
        log_path = root / f"{sanitize_filename(album)}.{'txt' if CFG.log_format == 'txt' else 'html'}"
        if log_path.exists():
            deps.emit_track_report(log_path)
            print(f"Detailed report saved to: {log_path.name}")
            print()


def _process_group(root: Path, files: list, index_offset: int = 0,
                   pending: list | None = None, *, deps: BatchDeps) -> int:
    # Every batch (folder) gets its own table header, not only the first one.
    reset_table_header()

    # Path fallbacks stay enabled: they only run after a failure.
    CFG.skip_path_fallbacks = False

    album = deps.album_name(root, files)
    suspect_dir = root / SUSPECT_DIR_NAME
    spectro_names = build_spectrogram_names(files)

    durations_seconds = [_safe_duration(p, deps) for p in files]
    use_hours = any(d >= 3600 for d in durations_seconds)
    duration_lookup = dict(zip(files, durations_seconds))

    total_files = len(files)

    track_label = "track" if total_files == 1 else "tracks"
    print(f"\nProcessing folder: {root.name} ({total_files} {track_label})")
    print_waiting()

    batch = _Batch(suspect_dir, spectro_names, duration_lookup, use_hours, deps)
    results = _run_tracks(batch, files, index_offset)

    # Reports number tracks from 1 within each folder. The global index was
    # only needed to keep protocol / temp-file ids unique across a batch.
    for r in results:
        r["global_index"] = r["index"]
        r["index"] -= index_offset

    new_spectrograms_count = sum(1 for r in results if r.get("spectro_created"))
    conversion_str = _conversion_summary(results, files, deps)
    _print_batch_summary(results, total_files, deps)

    if not CFG.no_files_mode and suspect_dir and suspect_dir.exists():
        if new_spectrograms_count > 0:
            label = "file" if new_spectrograms_count == 1 else "files"
            print(f"Spectrograms: {new_spectrograms_count} {label} saved to ./{SUSPECT_DIR_NAME}")
            print()

    def finalize_report() -> int:
        report_ok = deps.write_report(root, results, album, suspect_dir, new_spectrograms_count,
                                      conversion_str=conversion_str, files=files)
        _announce_report(root, album, report_ok, deps)
        print("Analysis Complete!")
        print()
        return 1 if report_ok is False else 0

    candidates = []
    if (pending is not None and CFG.md5_offer
            and not CFG.no_files_mode and not CFG.spectro_only_mode):
        candidates = [(r, files[r["index"] - 1], r["md5_stamp"])
                      for r in results if r.get("md5_candidate")]
    if candidates:
        print("Report is waiting for the FLAC integrity check decision.")
        pending.append((candidates, finalize_report))
        return 0
    return finalize_report()
