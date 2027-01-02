# Changelog

## Unreleased

- Fix dependency installation on Python 3.10 and 3.11: older Python versions now get compatible NumPy, Matplotlib and Pillow pins.

## 0.7.7

- Fix the false `FLAC source metadata could not be read` note for 12/20/32-bit FLAC when libsndfile cannot read its metadata; use validated STREAMINFO fields so frame-count checks remain available.
- Add the missing top divider to the Integrity check window.
- Label 32-bit float WavPack as float in the analyzer and in Track information.
- CI: build the minimal FFmpeg from `tools/ffmpeg-build/` and run a 32-bit smoke test against it.
- Add an on-demand FLAC integrity check. When a FLAC audio decoding error cannot be resolved from the temporary WAV, the launcher holds back that folder's report and offers to decode the source again (any sample rate, 1–8 channels; above 24 bits only with an FFmpeg build that has `pcm_s32le` output) and compare it with the STREAMINFO MD5. Only a match turns the warning into INFO; skip, cancel, mismatch or any failure keep it, with the reason. Normal analysis and command-line runs never decode twice. A normal launcher close while the question is open counts as Skip, and the time spent choosing is not counted as analysis time.
- FFmpeg build script: add the `pcm_s32le` encoder and muxer (takes effect after FFmpeg is rebuilt).
- Frequency Analysis: prominent narrow peaks keep their height when the window is narrow; the cursor readout is cleared when the chart is resized.
- Frequency Analysis: the peak threshold is now 8 dB (was 10 dB), and a red vertical line marks the frequency shown in the `Peak` readout.
- Frequency Analysis: fixed a rounding error that could make the cursor `Level` read the pixel column to the left.
- Real-Time Preview and Frequency Analysis now share one full-screen mechanism: the window content moves to a separate borderless window, and the normal window keeps its position, size and state.
- Removed the native-client full-screen code (`WM_NCCALCSIZE` hook) that Frequency Analysis still used.
- Frequency Analysis dialogs and messages opened from full screen are owned by the full-screen window.
- Frequency Analysis: added CSV export of the computed spectrum (all FFT bins with analysis parameters).

## 0.7.6

- Changed full-screen entry and exit to apply the native window frame in one transition; in Fit mode the scroll bar no longer flashes.
- Packaged the portable ZIP under a single top-level `Aucdtect Wrapper` folder.
- Removed the Microsoft Store (MSIX) packaging project, its documentation and package-specific code paths; portable behavior is unchanged.
- Centralized the version in `aw_version.py`; the launcher, `AW.exe`, reports, release folder, ZIP, `BUILD-INFO.txt` and third-party notices read it from there.
- Added previous/next track navigation (toolbar buttons, Left/Right keys and a position counter) to the Real-Time Preview and Frequency Analysis windows. Home/End jump to the first/last track; navigation does not wrap around.
- Added a setting for the double-click action on a track: open the file, track information, spectrogram, frequency analysis or show in folder. Enter does the same; right-click still opens the context menu.
- Cached finished Real-Time Preview spectrograms (up to 512 MiB), so returning to a track shows the picture without recomputing it.
- Limited the Frequency Analysis cache by memory (128 MiB) instead of 32 entries; the least recently used results are dropped first.
- Invalidated cached spectrograms and spectra when tracks are removed from the list or the list is cleared.
- Added a short tooltip to the report drop area in the lower status strip.
- Changed `Esc` handling in the launcher: it removes keyboard focus and its frame; while an analysis is running after `Tab` navigation, the first `Esc` only resets focus and the next one stops the run.
- Updated CI to check the analyzer with `pyflakes` and `import AW`; documented the analyzer modules in both READMEs and added a manual Windows checklist (`docs/WINDOWS_TEST_CHECKLIST_RU.md`).
- Split the longest functions in `aw_pcm.py`, `aw_decode.py`, `aw_frequency.py`, `aw_preview_render.py` and `aw_preview_store.py` into smaller ones; behaviour is unchanged.
- Split the Real-Time preview loop in `aw_preview.py` (`_run_spectro_preview`) into a session object and one function per stage; behaviour is unchanged.
- Refactored `AW.py`: moved the decode note getters to `aw_decode_check.py`, the Takc.exe notice to `aw_console.py`, the preview command line entry to `aw_preview.py` and the track prefix comment to `aw_media.py`; removed empty sections and unused re-exports. Behaviour is unchanged. `test_tool_overrides.py` also covers the values passed by the two new wrappers.
- Moved the warm worker (`--warm` / `--warm-light`) from `AW.py` into `aw_warm.py`; behaviour is unchanged. `test_tool_overrides.py` also covers the mode functions passed to the new module.
- Moved the processing of inputs, folders and tracks from `AW.py` into `aw_batch.py`; behaviour is unchanged. `test_decode_share_scope.py` and the INFO check of `test_report_info_contract.py` now read `aw_batch.py`; `test_tool_overrides.py` also covers the functions passed to the new module.
- Moved PNG spectrogram export and the CPU/RAM gate from `AW.py` into `aw_export.py`; behaviour is unchanged. `test_tool_overrides.py` also covers the values passed to the new module.
- Moved the auCDtect runner, stereo retry and version lookup from `AW.py` into `aw_aucdtect.py`; behaviour is unchanged. `test_tool_overrides.py` also covers the values passed to the new module.
- Moved audio probing (FFprobe and libsndfile queries, codec names, duration and album tags) from `AW.py` into `aw_probe.py` and split `_probe_audio_info` into steps; behaviour is unchanged. `test_tool_overrides.py` also covers the functions passed to the new module.
- Moved the console table, launcher protocol lines and logging setup from `AW.py` into `aw_console.py`; behaviour is unchanged. `test_tool_overrides.py` also checks that track events go through `AW.emit_protocol`.
- Moved tool lookup, the path-fallback command runner, short paths, file hashing and file names from `AW.py` into `aw_tools.py`; behaviour is unchanged. `test_tool_overrides.py` also covers the helpers passed to the new module.
- Split the per-folder processing loop in `AW.py` (`_process_group`) into module-level functions; behaviour is unchanged.
- Split the report writer in `aw_report.py` into smaller functions; the TXT and HTML output is unchanged.
- Added `test_tool_overrides.py`; it fails when an FFmpeg, FFprobe or Takc path set on `AW` does not reach the launched command.
- Verified decoded PCM against a non-zero FLAC STREAMINFO MD5 before downgrading the known terminal FFmpeg sync diagnostic to INFO; enabled this only for bit-exact 16-bit / 44.1 kHz / stereo WAV conversion. Unsupported or unproven cases remain WARNING.
- Treated FFmpeg's missing-MIME diagnostic for a structurally valid FLAC PICTURE block as informational when the decoded audio frame count matches STREAMINFO; it remains a warning if other diagnostics are present or the frame count does not match.
- Split FLAC checks, text layout and auCDtect output parsing into sibling Python modules; extended regression coverage and release-build syntax checks for the extracted modules.
- Moved spectrogram DSP, preview storage, report dates, Windows argument handling and stale-file cleanup into modules; previously silent exceptions are now logged at debug level.
- Moved settings and constants into aw_config.py, and moved decode checks, report messages, media details and external process helpers into their own modules.
- Moved temporary WAV conversion with the Takc fallback into `aw_decode.py` and the PCM streams into `aw_pcm.py`; behaviour is unchanged.
- Updated `Build-Release.ps1` to run every `tests/test_*.py`, so new tests are not skipped.
- Fixed an intermittent failure in `test_takc_progress.py`: the fake FFmpeg now reads its input before exiting.

## 0.7.5

- Bundle the original, unmodified TAK 2.3.3 `Takc.exe` as a separate third-party component in portable and MSIX packages, under the author's written permission. Verify its SHA-256 during the build; use it automatically only when FFmpeg cannot decode a TAK variant. Remove the user-selectable decoder path from launcher settings.
- Improve per-track progress reporting: quickly decoded formats such as FLAC and WAV use a 3–8% decode share, while APE, DSD and video containers retain 5–25%. Keep progress moving through auCDtect stereo retries and the Takc fallback, without moving the bar backwards.
- Stabilize live spectrogram brightness with a −4 dB reference floor during analysis. The final spectrogram and PNG export retain the existing track-maximum normalization.
- Add a smooth 180 ms transition from the last live spectrogram frame to the completed image.
- Add a “Remember” option for Frequency guides and Average mode. It is available while either option is enabled and turns itself off when both are disabled. Persist the choice between sessions and apply Average from the first preview frame.
- Show a clear pressed appearance for active Frequency guides, Average and Remember toggles; remove the theme-coloured focus border from shared toolbar buttons in Spectrogram Preview and Frequency Analysis.
- Add a launcher-wide setting to show or hide hover tooltips, including in preview windows.
- Release the wait cursor as soon as report verification finishes.
- When changing the interface language, localize the Yes/No buttons in the “Restart now?” prompt to the newly selected language.
- Align the displayed version across AW.exe, the WPF launcher assembly, the MSIX package and the localized Info-window license notice (0.7.5 / 0.7.5.0).
- Extend regression coverage for live spectrogram normalization, Takc decode progress, launcher dialogs and build-source checks; build the WPF launcher in Windows CI.

## 0.7.4

- Info window: the caption, content frame and footer now use the same insets and frame colours as the report-selection window.
- Track information window: size and position are no longer remembered; it opens centred at the default size each time (like the spectrogram and frequency windows). Old `TrackInfo*` ini keys are ignored and dropped on the next save.
- More (three-dots) menu: View spectrogram and Frequency analysis are greyed out while an analysis is running, exactly as in the track context menu.
- The confirmation shown when a dropped folder contains many music folders is now a themed launcher window (Cancel by default) instead of the standard Windows message box. It stays above other applications only until it is first shown.
- All other launcher messages and questions (errors, "file not found", TAK decoder prompt, reset settings, language restart, clear list, close while running, report verification, PNG export errors) use the same themed launcher window instead of the standard Windows message box. Added localized OK / Yes / No captions for all 11 languages. Ctrl+C in these windows copies the whole message.
- Info window can be resized (Minimize and Maximize stay hidden); it keeps its original size as the minimum.
- Add `tests/test_launcher_dialogs.py` (no system message boxes, complete OK/Yes/No translations, launcher files listed in the source preflight) to the CI test list.

- Generate a Windows x64 portable Release ZIP and SHA-256 sidecar from both full and quick build scripts.
- Include the original auCDtect console utility unchanged as a separate component in the portable output; keep external executables out of the source repository.

- Add a one-click Windows release build (`Build-Release.cmd`): prepare the Python environment, verify external tools and source completeness, run regression tests, build AW.exe with the standard PyInstaller bootloader and compile AWLauncher.exe, then create the portable folder, SHA-256 manifest, portable ZIP and ZIP checksum. The source repository keeps external executables out of Git; the required helper executables must be supplied locally under `tools/`.

- Keep shared WPF types in `AWLauncher/LauncherShared.cs` and the main-window core members, including `StatSeg` and `SpectroExportedRe`, in `AWLauncher/MainWindow.Core.cs`; extend the source preflight to verify these declarations and required imports before compilation.
- Fix WPF localization table initializers; use the standard PyInstaller bootloader from the official binary package and simplify the Windows portable-build requirements. A C++ compiler is no longer needed for the AW.exe build.
- Restart track numbering from 1 inside each folder in batch reports.
- Show FFmpeg decode progress during long audio preparation.
- Retain the `onedir` portable layout and reduce unnecessary temporary-file churn.
- Use the singular “View spectrogram” label consistently in the command and preview window across all 11 languages.
- Rename the More-menu item “Open-source license” to “Info”.
- Localize the short GPL notice and missing-LICENSE message in the Info window across all 11 launcher languages; keep the full LICENSE file in its original English text and identify localized notices as informational translations. Use sentence-case warranty wording and theme-accent colours for the Info heading and icon; add a localization regression test to CI.
- Replace editable temporary-folder and TAK-decoder path fields with compact status rows, localized Change/Reset actions and hover help.
- Improve responsiveness of View Spectrogram and Frequency Analysis.
- Fix the per-track progress callback scope so auCDtect analysis progress is correctly offset by the track-specific FFmpeg decode share. Add a regression test for the callback variable scope.
- Balance the per-track progress bar: the FFmpeg decode now takes 5% of the bar for short tracks (up to 2 minutes) growing to 25% for tracks of 30 minutes or more, so short tracks no longer jump to 25% at once and then crawl.
- Colour the native title bar of the Info window with the active theme, as in the spectrogram and frequency windows.
- Add selectable user-provided Takc.exe support for TAK variants not handled by FFmpeg.
- Add conservative FLAC trailing-ID3v1 information diagnostics with CRC-verified frame adjacency and a bounded CRC work budget.
- Add a distinct INFO message type to TXT/HTML reports and extend strict report-integrity validation.
- Improve logging and add Store/MSIX packaging support.
- Clarify the public source repository and portable build process, and copy both English and Russian READMEs into the staged portable folder.

## 0.7.3

- Migrate the portable build to PyInstaller `onedir`.
- Reduce waiting in the View Spectrograms and Frequency Analysis windows.
- Include fixes and general improvements.
