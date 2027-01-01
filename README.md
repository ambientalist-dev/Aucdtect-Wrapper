# Aucdtect Wrapper

Aucdtect Wrapper is a Windows application for batch audio analysis with **auCDtect**. It prepares audio with FFmpeg, runs auCDtect, can generate spectrograms, and saves TXT or HTML reports.

This repository contains the Wrapper source code, the WPF launcher, tests, build scripts, and documentation. It does **not** contain the external executable tools or prebuilt application binaries.

## Project status

- Version: see [Releases](https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases)
- The version is set only in `aw_version.py`; reports, WPF assembly metadata and both build scripts read it from there.
- Platform: Windows x64
- Python source runtime: Python 3.10 or later; the documented frozen build uses **Python 3.13 x64**
- GUI launcher: WPF, **.NET Framework 4.7.2**
- Packaging: PyInstaller `onedir` with its standard prebuilt bootloader

## Features

- Batch processing of audio files and folders with parallel workers
- Audio preparation through FFmpeg and analysis through auCDtect
- Conservative FLAC decode diagnostics, including recognition of a confirmed trailing ID3v1 tag
- PNG spectrograms, with optional lossless optimization through `pyoxipng`
- Real-Time Preview with zoom and PNG export
- Spectrogram preview with reduced live brightness shifts, a smooth final-frame transition, and optional persistence of Frequency guides and Average mode
- A global setting to show or hide hover tooltips across launcher windows
- Frequency Analysis with multiple FFT sizes, channel selection, linear/logarithmic scales, and PNG export
- TXT and HTML reports with a canonical log and SHA-256 integrity verification
- WPF launcher with multiple themes and languages, track information and settings; the original TAK 2.3.3 decoder is bundled for unsupported TAK variants
- Navigate tracks in Real-Time Preview and Frequency Analysis with toolbar buttons, Left/Right and Home/End; navigation stops at the first and last track.
- Choose what a track double-click does; Enter performs the same action, while right-click keeps the context menu.
- Reuse completed spectrograms and frequency-analysis results from bounded caches; removing tracks or clearing the list invalidates their cached results.

Known limitation: the bundled FFmpeg n9.1 cannot decode 32-bit Monkey's Audio (APE) or TTA files, so they are not analyzed.

auCDtect is a heuristic detector. Its result is an indicator, not proof. Suspect tracks should also be checked using their spectrograms and other suitable tools.

## License

The original Wrapper code in this repository is licensed under the **GNU General Public License v3.0 or later** (`GPL-3.0-or-later`). See [`LICENSE`](LICENSE).

The GPL permits commercial use and does not impose a non-commercial restriction. When distributing a modified or combined work covered by the GPL, distributors must preserve the recipients' GPL rights and provide the corresponding source code as required by the license.

The Wrapper's GPL license applies to the first-party code in this repository. It does not relicense separate third-party programs or libraries. Each external component remains subject to its own license. See [`docs/THIRD_PARTY_NOTICES.md`](docs/THIRD_PARTY_NOTICES.md).

## External tools

The source-only Git repository does not contain or track the four helper executables listed below. For a clean source checkout, build the matching ffmpeg.exe and ffprobe.exe pair using the recipe in tools/ffmpeg-build/ and copy them into tools/. This pair includes the pcm_s32le encoder and s32le muxer required for full FLAC STREAMINFO MD5 verification above 24 bits. Obtain only the original auCDtect.exe and Takc.exe helper binaries from a published portable package on the Releases page (https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/latest), or from their original sources. Always use tools/TOOLS_SHA256.txt as the authority for the exact binaries accepted by the build. A Portable ZIP is an application package, not a source-code archive:

| Tool | Purpose | Notes |
|---|---|---|
| `ffmpeg.exe` | Decode and convert audio | The project records the custom FFmpeg build recipe and provenance under `tools/ffmpeg-build/`. |
| `ffprobe.exe` | Read stream metadata and duration | Use the matching build corresponding to the `tools/TOOLS_SHA256.txt` manifest. |
| `auCDtect.exe` | Analyze prepared PCM audio | The authors describe the Windows console version as freeware; the portable package includes the original executable unchanged. See the [official page](https://aucdtect.narod.ru/index-en.html). |
| `Takc.exe` | Decoder for TAK variants not supported by FFmpeg | Original, unmodified TAK 2.3.3 executable; included unchanged as a separate third-party component. |

Both build scripts check the SHA-256 values of all four external helpers — `ffmpeg.exe`, `ffprobe.exe`, `auCDtect.exe`, and `Takc.exe` — against [`tools/TOOLS_SHA256.txt`](tools/TOOLS_SHA256.txt). They also reject an FFmpeg executable that lacks the `pcm_s32le` encoder or `s32le` muxer. The manifest contains hashes, not the executables themselves. See [`tools/README.md`](tools/README.md) for the correct source of each binary. The Takc.exe hash is pinned to the original TAK 2.3.3 binary.

`auCDtect.exe` and `Takc.exe` are not committed to the source repository; both are included unchanged as separate third-party components in the generated portable Release ZIP. The original, unmodified `Takc.exe` from TAK 2.3.3 remains a separate component and is not relicensed under the Wrapper's GPL-3.0-or-later license.

Official auCDtect page: <https://aucdtect.narod.ru/index-en.html>.

## Python dependencies

Install the base dependencies:

```powershell
python -m pip install -r requirements.txt
```

Optional lossless PNG optimization:

```powershell
python -m pip install -r requirements-optional.txt
```

`wcwidth==0.9.5` is pinned because Unicode display-width calculations affect report alignment and canonical report hashes.

## Run from source

```powershell
python AW.py "D:\Music\Album" --jobs 4
```

Run `python AW.py --help` for the available command-line options. The external tools must be available in `tools/` or in the supported legacy application location.

## Build on Windows

For the full one-click build, use Windows x64 with:

- Python 3.13 x64 and the Python Launcher (`py.exe`)
- .NET SDK / Visual Studio Build Tools
- .NET Framework 4.7.2 Developer Pack or Targeting Pack
- The four external executables listed above, placed in `tools/` and matching `tools/TOOLS_SHA256.txt`. Build `ffmpeg.exe` and `ffprobe.exe` using the repository recipe; obtain only `auCDtect.exe` and `Takc.exe` from a published portable package or their original sources. See [`tools/README.md`](tools/README.md).

Then run:

```text
Build-Release.cmd
```

The script creates or updates `.venv_final`, installs the build dependencies from official binary wheels (packages with explicit version pins in the requirements files use those versions), checks the helper-tool hashes, validates the launcher sources, runs the regression tests, rebuilds both executables, stages the portable folder under `release/Aucdtect-Wrapper-<version>`, and creates `release/Aucdtect-Wrapper-<version>-win-x64-portable.zip` with a `.sha256` sidecar for final release review.

For an already prepared checkout, `Build-Quick-Release.cmd` rebuilds both `AW.exe` and `AWLauncher.exe` using the existing Python environment and restored .NET assets. It skips dependency installation, source validation, runtime probes, and regression tests; use it for iterative development, not as the only verification before publishing a release.

- One-click build entry point: [`Build-Release.cmd`](Build-Release.cmd)
- Quick rebuild entry point: [`Build-Quick-Release.cmd`](Build-Quick-Release.cmd)
- Russian Windows build instructions: [`docs/BUILD_WINDOWS_RU.txt`](docs/BUILD_WINDOWS_RU.txt)
- FFmpeg n9.1 build recipe and provenance: [`tools/ffmpeg-build/README_RU.txt`](tools/ffmpeg-build/README_RU.txt)
- FFmpeg n9.1 static-link source/relink archive and release instructions: [`docs/FFMPEG_LGPL_MATERIALS_RU.md`](docs/FFMPEG_LGPL_MATERIALS_RU.md)
- Russian legal release checklist: [`docs/LEGAL_RELEASE_CHECKLIST_RU.md`](docs/LEGAL_RELEASE_CHECKLIST_RU.md)
- Manual Windows acceptance checklist: [`docs/WINDOWS_TEST_CHECKLIST_RU.md`](docs/WINDOWS_TEST_CHECKLIST_RU.md)

## Extended FLAC integrity check

If FFmpeg reports an FLAC audio decoding error and the temporary WAV cannot be used to verify the audio, the launcher pauses the report for that folder and offers **Verify integrity** or **Skip**. Verification decodes the original FLAC again in a separate process and compares the decoded PCM with the MD5 stored in STREAMINFO. It takes additional time and can be cancelled.

Only a matching MD5 changes the warning from WARNING to INFO. Skipping, cancelling, a mismatch, incomplete decoding or any error keeps the WARNING with its reason. The bundled FFmpeg supports `pcm_s32le`, so files above 24-bit are supported. FLAC files without a STREAMINFO MD5 and files with ID3v2 data before the `fLaC` marker are not checked. The option is not offered in command-line runs. Closing the launcher while it is waiting for a choice is treated as Skip; the report is then generated with WARNING.

## Tests

Install the base Python dependencies and make FFmpeg/FFprobe available on `PATH` or in `tools/`. Then run:

```powershell
python -c "import pathlib, py_compile; [py_compile.compile(str(p), doraise=True) for p in [pathlib.Path('AW.py'), *pathlib.Path('.').glob('aw_*.py'), *pathlib.Path('tests').glob('*.py')]]"
$tests = Get-ChildItem -Path tests -Filter 'test_*.py' -File | Sort-Object Name
foreach ($test in $tests) {
    Write-Host "Running $($test.Name)"
    python $test.FullName
    if ($LASTEXITCODE -ne 0) { throw "$($test.Name) failed with exit code $LASTEXITCODE" }
}
```

The suite includes synthetic and FFmpeg-backed tests. The C# report validator is covered by source-contract tests, but a real Windows build and application run are still required for final verification.

Static check, as in CI (PowerShell, `pip install pyflakes` first):

```powershell
python -m pyflakes (Get-Item AW.py, aw_*.py).Name
python -c "import AW"
```

## Preparing a binary release

The versioned release workflow, including the matching FFmpeg provenance and LGPL source/relink archive, is documented in [docs/RELEASE_PROCESS_RU.md](docs/RELEASE_PROCESS_RU.md). The build scripts derive the application version and package metadata automatically; the release guide describes the few steps that still require local build materials.

A binary release is separate from this source repository. `Build-Release.cmd` and `Build-Quick-Release.cmd` create `release/Aucdtect-Wrapper-<version>-win-x64-portable.zip` and a `.sha256` sidecar. The archive contains `AWLauncher.exe`, `AW.exe`, `runtime/`, `tools/ffmpeg.exe`, `tools/ffprobe.exe`, the unmodified `tools/auCDtect.exe` and `tools/Takc.exe`, `LICENSE`, both READMEs, `ThirdPartyNotices.txt`, `BUILD-INFO.txt` and `SHA256SUMS.txt`. Attach that generated portable ZIP and its checksum file to the GitHub Release after Windows acceptance testing.

A matching FFmpeg source/relink archive has already been prepared and privacy-cleaned for the pinned FFmpeg/FFprobe pair. It is independent of the Wrapper version and is reused for subsequent releases as long as those executable hashes do not change. Place that archive in the local release-assets/ folder before building; its SHA-256 and binary manifest are pinned in tools/ffmpeg-build/. The build scripts verify the archive and binaries before creating the ZIP. The portable package includes the LGPL-2.1 and zlib license texts under licenses/. See docs/FFMPEG_LGPL_MATERIALS_RU.md and docs/RELEASE_PROCESS_RU.md. The authors describe the Windows console version of auCDtect as freeware; the binary is included unmodified as a separate component. The original Takc.exe from TAK 2.3.3, developed by Thomas Becker, is also included unchanged as a separate third-party component. For background on TAK, see https://wiki.hydrogenaudio.org/index.php?title=Tak.

## Repository contents

- `AW.py` and `aw_*.py` — analyzer (see [Analyzer modules](#analyzer-modules))
- `AWLauncher/` — WPF launcher source
- `tests/` — regression tests
- `docs/` — build and licensing documentation
- `tools/ffmpeg-build/` — FFmpeg build script and provenance; helper EXEs are kept out of Git

## Analyzer modules

| Module | Contents |
| --- | --- |
| `AW.py` | command line, shared state and thin wrappers that pass tool paths and helpers to the modules |
| `aw_config.py` | settings and constants |
| `aw_batch.py` | processing of inputs, folders and tracks |
| `aw_warm.py` | warm worker (`--warm`, `--warm-light`) |
| `aw_tools.py` | tool lookup, path fallbacks, hashing, file names |
| `aw_process.py`, `aw_winargs.py` | running external programs, Windows paths and command lines |
| `aw_console.py` | console table, launcher protocol lines, logging |
| `aw_cleanup.py` | files left by crashed runs |
| `aw_probe.py`, `aw_media.py`, `aw_flac.py` | audio probing, source format details, FLAC metadata |
| `aw_decode.py`, `aw_decode_check.py` | temporary WAV for auCDtect and checks of the decoding |
| `aw_pcm.py` | PCM streams from FFmpeg and Takc |
| `aw_aucdtect.py`, `aw_aucdtect_output.py` | running auCDtect and parsing its output |
| `aw_spectrum.py`, `aw_plot.py`, `aw_png.py`, `aw_mplcache.py` | spectrogram DSP, figure layout, PNG writing, Matplotlib cache |
| `aw_export.py` | PNG export and the limit on parallel renders |
| `aw_preview.py`, `aw_preview_render.py`, `aw_preview_store.py` | Real-Time preview: protocol, rendering, data storage |
| `aw_frequency.py` | full-track frequency analysis |
| `aw_report.py`, `aw_messages.py`, `aw_dates.py`, `aw_textlayout.py` | TXT / HTML report, its warning rows, dates, text layout |

Modules keep no copies of tool paths or replaceable functions: `AW.py` passes them at call time, so a value assigned on `AW` (as the tests do) takes effect.
