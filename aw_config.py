"""Settings and constants shared by the analyzer modules."""
from __future__ import annotations

from dataclasses import dataclass
import re


_MPL_CACHE_DIR_PREFIX = "AW_mplcache_"
_MPL_CACHE_FONTLIST_MAX_AGE_DAYS = 14.0     # re-scan system fonts at least this often
_MPL_CACHE_UNUSED_DIR_MAX_AGE_DAYS = 30.0   # cache folders of older builds are removed
# Matplotlib is used only by the spectrogram paths (PNG export and the live
# preview). Frequency analysis, the shared PNG encoder and the build probes
# never touch it, so they must not pay its import and font-cache cost.
# Every other mode imports Matplotlib.
_LIGHT_MODES = frozenset((
    "--frequency-analysis", "--encode-png", "--png-encoder-info",
    "--text-width-info", "--warm-light", "--verify-flac-md5",
))
_DECODE_FRAME_TOLERANCE = 2  # output PCM frames at TARGET_SR
# libsndfile uses SF_COUNT_MAX when a FLAC STREAMINFO total-samples field is zero.
# That value is an "unknown length" sentinel, not a real frame count.
_SF_UNKNOWN_FRAMES = (1 << 63) - 1
# LibsndfileError.code for "File contains data in an unimplemented format" (libsndfile 1.2.2).
_SF_UNIMPLEMENTED = 18
# FFmpeg's stderr (-loglevel error, "@ 0x..." addresses removed) when it reaches the 128-byte
# ID3v1 tag that follows the last FLAC frame: the stream decodes completely and then the tag is
# read as if it were another frame. Taken from the six real files of one album (flac_diag.txt,
# FFmpeg n9.1-AW-minimal), all with exit code 0 and a decoded frame count equal to STREAMINFO.
# Exact match only: the first line alone ("invalid sync code") also appears for real damage.
_FFMPEG_TRAILING_ID3V1_STDERR = (
    "[flac] invalid sync code",
    "[flac] invalid frame header",
    "[flac] decode_frame() failed",
    "[aist#0:0/flac] [dec:flac] Decoding error: Invalid data found when processing input",
)
# The report writers add the typed "INFO:" label; this value contains only the message body.
_FLAC_TRAILING_ID3V1_INFO = (
    "FLAC contains a trailing ID3v1 tag. FFmpeg reported an invalid frame sync while reading it; "
    "the decoded sample count matches STREAMINFO. This explains a container quirk and is not a "
    "statement about the integrity of the audio."
)
# FFmpeg's known terminal sync diagnostic is informational only when the exact
# decoded PCM also matches a non-zero STREAMINFO MD5 (restricted to a bit-exact
# 16-bit/44.1 kHz/stereo conversion).
_FLAC_PCM_MD5_INFO = (
    "FFmpeg reported a FLAC decoding error, but the temporary WAV PCM exactly matches "
    "the non-zero MD5 stored in STREAMINFO."
)
# FFmpeg emits this diagnostic when a FLAC PICTURE block has an empty MIME field.
# Treat it as informational only when the source metadata confirms that exact defect
# and the converted audio frame count matches STREAMINFO.
_FLAC_PICTURE_MISSING_MIME_RE = re.compile(
    r"^\[(?:in#\d+(?::\d+)?|flac)\]\s+Could not read mimetype from an attached picture[.;]?$",
    re.IGNORECASE,
)
_FLAC_PICTURE_MISSING_MIME_INFO = (
    "FLAC contains an attached picture with an empty MIME type. "
    "FFmpeg skipped the picture; audio decoding completed successfully."
)

# FFmpeg diagnostics that identify FLAC audio-frame decoding failures. Metadata
# and attached-picture messages deliberately do not qualify for a PCM check.
_FLAC_AUDIO_ERROR_RE = re.compile(
    r"\[flac\] (?:invalid (?:sync code|frame header|header|residual|subframe padding|coding type"
    r"|rice order|predictor order|coeff precision)|illegal (?:residual coding method|pred order)"
    r"|decode_frame\(\) failed|overread:|CRC error|qlevel |blocksize \d+ >|switching bps).*"
    r"|\[aist#\d+:\d+/flac\](?: \[dec:flac\])? (?:Decoding error|Decode error rate"
    r"|Error submitting packet to decoder).*"
)
_FLAC_EXTENDED_MD5_INFO = (
    "FFmpeg reported a decoding diagnostic, but the PCM from a separate full decode "
    "of the source FLAC exactly matches the FLAC STREAMINFO MD5"
)
_FLAC_MD5_STATUS_REASONS = {
    "skipped": "extended FLAC MD5 check was not performed",
    "cancelled": "extended FLAC MD5 check was cancelled",
    "mismatch": "extended FLAC MD5 check: decoded PCM does not match the STREAMINFO MD5",
    "incomplete": "extended FLAC MD5 check: decoded data is incomplete or has a different sample count",
    "decode_error": "extended FLAC MD5 check: FFmpeg could not decode the file",
    "unsupported": "extended FLAC MD5 check: this file cannot be verified by this method",
    "error": "extended FLAC MD5 check could not be run",
    "changed": "extended FLAC MD5 check: the source file changed after analysis",
}
NOTE_SOURCE_INFO_FAILED = "FLAC source metadata could not be read"
NOTE_DURATION_UNKNOWN = "Duration unavailable"
NOTE_SPECTROGRAM_FAILED = "Spectrogram unavailable"
NOTE_HASH_FAILED = "SHA-256 could not be calculated; a placeholder hash was used"
NOTE_CONVERSION_FAILED = "Audio conversion failed; auCDtect analysis was not run"
NOTE_DISK_FULL = "Temporary storage ran out of space; audio conversion was not completed"
NOTE_TAKC_REQUIRED = "TAK stream type is not supported by bundled FFmpeg; Takc.exe is required"
NOTE_ANALYSIS_FAILED = "auCDtect analysis failed or returned no valid result"
NOTE_ANALYSIS_STEREO_FALLBACK = (
    "auCDtect crashed on multichannel PCM; this verdict is from an FFmpeg stereo downmix"
)
NOTE_PROCESSING_FAILED = "Track processing failed unexpectedly"
MSG_WARNING = "warning"
MSG_INFO = "info"


@dataclass
class Config:
    jobs: int = 1
    spectrogram_for_all: bool = False

    # Skip auCDtect entirely: only export spectrograms from the source files.
    # Takes priority over spectrogram_for_all.
    spectro_only_mode: bool = False

    # Run auCDtect only: no spectrogram is rendered at all (neither the
    # automatic ones for MPEG/UNKNOWN tracks nor --spectro-all). The HTML
    # report is still written, without its Spectrograms section.
    aucdtect_only_mode: bool = False

    # Write nothing next to the audio files (no report, no PNGs);
    # console and --protocol output only.
    no_files_mode: bool = False
    # In launcher protocol mode, offer an optional full FLAC STREAMINFO MD5 verification.
    md5_offer: bool = False

    protocol_enabled: bool = False
    verbose: bool = False

    # Colour theme of the HTML report: "dark" (default) or "light". Only the page
    # colours change; the canonical log embedded in the file and its hash do not.
    report_theme: str = "dark"

    # Report format: "html" (default) or "txt". Exactly one file per folder is written; the txt holds the
    # canonical log followed by its SHA-256 line, the same hash the HTML prints at the bottom.
    log_format: str = "html"

    # When True, run_cmd_try_extended() does not retry with extended-length / 8.3 paths.
    skip_path_fallbacks: bool = False

    # Extra lossless PNG optimization with oxipng (CLI: --optimize-png, launcher
    # setting "PNG optimization via oxipng"). Off by default: PNGs are written
    # by Pillow only, which is faster. Pixel data is identical either way.
    optimize_png: bool = False


# All CLI-settable run options live on CFG. It is mutated, never rebound,
# so no function needs a `global` statement.
CFG = Config()
# FFmpeg's native TAK decoder uses avpriv_report_missing_feature() for codec
# types it does not implement. This exact diagnostic distinguishes an
# unsupported TAK stream type from CRC errors, truncation and other damage.
_TAK_UNSUPPORTED_CODEC_RE = re.compile(
    # Upstream FFmpeg uses avpriv_report_missing_feature(); older branches
    # used "unsupported codec: N". The known TAK codec types not handled by
    # the native decoder are 0, 1 and 3. Do not classify reserved values 5-7
    # or generic decode failures as a missing Takc dependency.
    r"(?:\bTAK codec type\s+[013]\s+is not implemented\b"
    r"|\bunsupported codec:\s*[013]\b)",
    re.IGNORECASE,
)
_AUCDTECT_BANNER_RE = re.compile(
    rb"auCDtect:\s*CD records authenticity detector,\s*version\s*[0-9]+(?:\.[0-9]+)*"
)
_AUCDTECT_VERSION_RE = re.compile(rb"version\s*([0-9]+(?:\.[0-9]+)*)")
TARGET_SR = 44100
TARGET_CHANNELS = 2
# Placeholder for the report header; process_folder() overwrites it with real counts.
DEFAULT_CONVERSION_STR = "ffmpeg, PCM S16LE 44.1 kHz, no dither"
SUSPECT_DIR_NAME = "review_spectrograms"
SUPPORTED_EXT = (".flac", ".wav", ".wave", ".m4a", ".mp3", ".aac", ".ogg", ".opus", ".alac", ".ape", ".aiff", ".aif", ".wv", ".tta", ".tak", ".mp4", ".mpg", ".wma", ".dsf", ".dff",
                 ".mka", ".mkv", ".ac3", ".eac3", ".ec3", ".dts", ".dtshd", ".thd", ".truehd", ".mlp",
                 ".shn", ".mpc", ".mp1", ".mp2", ".w64", ".caf", ".avi", ".latm", ".loas",
                 ".vob", ".m2ts", ".mts", ".ts")
# Fixed PNG crop margins (px), so image size and plot position don't depend
# on tick label widths or the title.
SC_CROP_LEFT_PX = 100     # y-axis labels (up to 4 digits + " kHz")
SC_CROP_RIGHT_PX = 90     # past the colorbar: its dB labels
SC_CROP_TOP_PX = 78       # two-line title (~20 px of black above the text)
SC_CROP_BOTTOM_PX = 54    # time labels (image height = 980 with the other margins)
# Y-axis labels are 14 px high; more ticks than this would overlap.
SC_MAX_YTICKS = 48
# Preview uses smaller FFmpeg reads for responsive intermediate frames.
# Keep this divisible by HOP: PNG's 524288-sample chunks are too, so every
# chunk boundary preserves the same STFT hop phase and EOF remainder handling.
# The PNG export path uses _spectro_chunk_samples() instead.
PREVIEW_CHUNK_SAMPLES = 65_536
PREVIEW_FRAME_INTERVAL_SECONDS = 0.15
# Optional packet-bitrate metadata must not hold the first image back. The
# probe gets its own hard ffprobe budget; a small grace period lets the worker
# thread return from run_cmd() and publish the fallback result.
PACKET_PROBE_WAIT_SECONDS = 5.0
PACKET_PROBE_DEADLINE_SECONDS = 3.0
PREVIEW_PROTOCOL_MAGIC = b"AWSP"
PREVIEW_PROTOCOL_VERSION = 6
# Small stagger before each track so --protocol progress events arrive distinctly when JOBS==1.
TRACK_COOLDOWN_SECONDS = 0.05
# Samples per STFT chunk (512K ~ 12 s at 44.1 kHz). Peak memory per job is
# ~_SPECTRO_BYTES_PER_SAMPLE (96) bytes per sample plus _SPECTRO_FIXED_BYTES (~176 MB total).
SPECTRO_CHUNK_SAMPLES = 524_288
_SPECTRO_BYTES_PER_SAMPLE = 96
_SPECTRO_FIXED_BYTES = 128 * 1024 * 1024   # figure canvas, PNG encode, ffmpeg pipe
_SPECTRO_RAM_FRACTION = 0.80
_SPECTRO_MAX_AUTO_SLOTS = 16
# Max seconds for one auCDtect.exe run before it is killed and reported as an error.
AUCDTECT_TIMEOUT_SECONDS = 900
SOURCE_ORDER = {
    "FLAC": 0,
    "WAV": 1,
    "ALAC": 2,
    "APE": 3,
    "AIFF": 4,
    "WV": 5,
    "TTA": 6,
    "TAK": 7,
    "SHORTEN": 8,
    "TRUEHD": 9,
    "MLP": 10,
    "W64": 11,
    "CAF": 12,
    "PCM": 13,
    "DSD": 14,
    "DSF": 15,
    "DFF": 16,
    "AAC": 17,
    "MP3": 18,
    "OPUS": 19,
    "VORBIS": 20,
    "WMA": 21,
    "MPC": 22,
    "AC3": 23,
    "EAC3": 24,
    "DTS": 25,
    "DTS-HD": 26,
    "MP2": 27,
    "MP1": 28,
    "MPG": 29,
    "MP4": 30,
    "M4A": 31,
}
CODEC_DISPLAY = {
    "WMAV2": "WMA",
    "WMAV1": "WMA",
    "MPEG_LAYER_III": "MP3",
    "DSD_LSBF": "DSD",
    "DSD_MSBF": "DSD",
    "DSD_LSBF_PLANAR": "DSD",
    "DSD_MSBF_PLANAR": "DSD",
    "WMAPRO": "WMA",
    "WMALOSSLESS": "WMA",
    "WMAVOICE": "WMA",
    "MUSEPACK7": "MPC",
    "MUSEPACK8": "MPC",
    "DCA": "DTS",
    "DST": "DSD",
    "WAVPACK": "WV",
    "AAC_LATM": "AAC",
}
_LOSSLESS_DEPTH_CODECS = {
    "TAK", "APE", "SHORTEN", "MLP", "TRUEHD", "WAVPACK", "TTA",
    "ALAC", "WMALOSSLESS", "FLAC",
}
_COMPANDED_PCM_CODECS = {"PCM_ALAW", "PCM_MULAW", "PCM_VIDC"}
_PCM_NAME_DEPTH_RE = re.compile(r"^PCM_([SUF])(\d+)")
# Distinct from -1 (could not launch) so callers never retry a timed-out run.
RC_TIMEOUT = -2
# A failed plain-path attempt is only worth retrying with a rewritten path
# when it failed quickly (path problems fail at open time). A decode error
# deep inside a big file takes minutes and would just be repeated 3x.
_PATH_RETRY_MAX_SECONDS = 5.0
_DECODED_DURATION_CACHE_LIMIT = 128
_AUCDTECT_PROGRESS_RE = re.compile(r'data\s+analysis\s*:\s*\[\s*(\d{1,3})\s*%\s*\]', re.IGNORECASE)
_AUCDTECT_RAW_LOG_MAX_CHARS = 4000
# Share of a track's progress bar given to the FFmpeg decode; auCDtect fills the rest.
# Decoding is far quicker than the analysis, so a fixed share made short tracks
# jump to the share at once and then crawl. The share therefore grows with the
# track length: DECODE_PROGRESS_SHARE_MIN up to DECODE_SHARE_SHORT_S seconds,
# DECODE_PROGRESS_SHARE (the maximum) from DECODE_SHARE_LONG_S seconds, linear between.
DECODE_PROGRESS_SHARE = 25
DECODE_PROGRESS_SHARE_MIN = 5
DECODE_SHARE_SHORT_S = 120.0
DECODE_SHARE_LONG_S = 1800.0
# Formats FFmpeg decodes in seconds even for a half-hour file get a much smaller
# share over the same length range. Anything not listed (APE, DSD, video
# containers) keeps the range above.
DECODE_PROGRESS_SHARE_FAST = 8
DECODE_PROGRESS_SHARE_FAST_MIN = 3
DECODE_FAST_EXT = frozenset((
    ".flac", ".wav", ".wave", ".w64", ".aiff", ".aif", ".tak", ".wv", ".tta",
    ".m4a", ".alac", ".mp3", ".aac", ".ogg", ".opus",
))
# Max seconds FFmpeg may produce no stdout (inactivity, not total runtime);
# a watchdog kills stalled children.
FFMPEG_STREAM_TIMEOUT_SECONDS = 600
FFMPEG_STDERR_MAX_LINES = 50
FFMPEG_TERMINATE_GRACE_SECONDS = 3
# ------------------------------------------------------------------
# PNG encoding
# ------------------------------------------------------------------
# Single PNG encoder shared by the normal export and the Real-Time window's
# "Save PNG". Both paths must go through encode_png_bytes() so identical
# pixels always give an identical, equally small file.
#
#   * RGB instead of RGBA when the image is fully opaque (it always is here):
#     the constant alpha channel only costs bytes. A frame with any
#     non-opaque pixel keeps its alpha, so the pixels are never changed.
#   * oxipng is OPTIONAL and used only when the "PNG optimization via oxipng"
#     setting is on (CFG.optimize_png / --optimize-png). It re-picks the
#     per-row filters, which is where almost all of the saving comes from
#     (about 2x smaller than zlib alone on spectrograms). It is lossless and
#     its level-2 run takes well under a second.
#   * By default (setting off), and whenever oxipng is unavailable or fails,
#     the output is written by Pillow at zlib level 9: larger, still lossless,
#     still the same for both paths. An oxipng problem never fails an export.
_PNG_DPI = 100          # written to the pHYs chunk; same as the canvas base DPI
_PNG_OXIPNG_LEVEL = 2   # 0..6; level 4 gains ~0.06% for ~4x the time
_PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"
FREQUENCY_ANALYSIS_MAGIC = b"AWFA"
FREQUENCY_ANALYSIS_VERSION = 1
FREQUENCY_ANALYSIS_MAX_WINDOWS = 2048
FREQUENCY_ANALYSIS_FFT_SIZES = (1024, 2048, 4096, 8192, 16384, 32768, 65536)
# Fixed protocol range for the dBFS curves. The WPF plot uses the same bounds.
# Float decodes of lossy sources (MP3/AAC) can exceed 0 dBFS, so the top is +6.
FREQUENCY_ANALYSIS_DB_MIN = -160.0
FREQUENCY_ANALYSIS_DB_MAX = 6.0
FREQUENCY_ANALYSIS_BLOCK_FRAMES = 16384
# FFprobe reports an estimated frame count. Allow common codec delay/padding
# without another decode, but do not let a large FFT hide a meaningful relative
# error on short files. The fixed allowance covers typical MP3/AAC priming and
# frame padding; the ratio scales for long recordings, with a 10% hard cap.
FREQUENCY_ANALYSIS_PADDING_FRAMES = 2304
FREQUENCY_ANALYSIS_LENGTH_TOLERANCE_RATIO = 0.005
FREQUENCY_ANALYSIS_LENGTH_TOLERANCE_CAP = 0.10
WARM_COMMAND_PREFIX = "AWWARM1 "
WARM_COMMAND_MAX_BYTES = 65536
_WARM_LIGHT_COMMANDS = ("--frequency-analysis", "--encode-png")
_WARM_FULL_COMMANDS = _WARM_LIGHT_COMMANDS + ("--spectro-preview", "--spectro-preview-average")
_PREFIX_PUNCT_SEP = r"(?:\s*[-–—]\s*|\s*[.)]\s*|_+\s*)"
_PREFIX_ANY_SEP = r"(?:\s*[-–—]\s*|\s*[.)]\s*|_+\s*|\s+)"
_PREFIX_BRACKET_RE = re.compile(
    r"^\s*(?:\[\s*\d{1,3}\s*\]|\(\s*\d{1,3}\s*\))"
    r"\s*(?:[-–—._]\s*)?(?P<title>.*)$"
)
_PREFIX_DISC_RE = re.compile(
    r"^\s*(?:CD|Disc|Disk)\s*\d{1,2}\s*[-–—._]\s*\d{1,3}(?P<sep>" + _PREFIX_ANY_SEP + r")(?P<title>.*)$",
    re.IGNORECASE,
)
_PREFIX_VINYL_RE = re.compile(
    r"^\s*[A-Fa-f]\d{1,2}(?P<sep>" + _PREFIX_PUNCT_SEP + r")(?P<title>.*)$"
)
_PREFIX_NUMBER_RE = re.compile(
    r"^\s*(?P<num>\d+)(?P<sep>" + _PREFIX_ANY_SEP + r")(?P<title>.*)$"
)
