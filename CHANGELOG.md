# Changelog

## Unreleased

- Report verification (drop a TXT/HTML report): the wait cursor is released as soon as the check finishes, so the result window no longer shows an endlessly spinning circle.
- Spectrogram window: new "Remember" toggle keeps the Frequency guides and Average choices for the next spectrograms and after a restart (ini keys `SpectroRemember`, `SpectroGuides`, `SpectroAverage`). Average is applied from the first frame.
- Settings: new option to hide or show hover hints (tooltips) in all launcher windows (ini key `ShowTooltips`).
- Language change: the "Restart now?" prompt now shows its Yes/No buttons in the newly selected language as well, not only the text.

## 0.7.4

- The progress bar keeps moving during the auCDtect stereo retry on multichannel files, and a repeated auCDtect run no longer moves it backwards.
- The decode share of the per-track progress bar now depends on the format too: FLAC, WAV and other quickly decoded formats take 3–8% instead of 5–25%, so long tracks no longer reach 25% at once and then crawl. APE, DSD and video containers keep 5–25%.

- Info window: the caption, content frame and footer now use the same insets and frame colours as the report-selection window.
- Track information window: size and position are no longer remembered; it opens centred at the default size each time (like the spectrogram and frequency windows). Old `TrackInfo*` ini keys are ignored and dropped on the next save.
- More (three-dots) menu: View spectrogram and Frequency analysis are greyed out while an analysis is running, exactly as in the track context menu.
- The confirmation shown when a dropped folder contains many music folders is now a themed launcher window (Cancel by default) instead of the standard Windows message box. It stays above other applications only until it is first shown.
- All other launcher messages and questions (errors, "file not found", missing bundled TAK decoder warning, reset settings, language restart, clear list, close while running, report verification, PNG export errors) use the same themed launcher window instead of the standard Windows message box. Added localized OK / Yes / No captions for all 11 languages. Ctrl+C in these windows copies the whole message.
- Info window can be resized (Minimize and Maximize stay hidden); it keeps its original size as the minimum.
- Add `tests/test_launcher_dialogs.py` (no system message boxes, complete OK/Yes/No translations, launcher files listed in the source preflight) to the CI test list.

- Generate a Windows x64 portable Release ZIP and SHA-256 sidecar from both full and quick build scripts.
- Include the original auCDtect console utility unchanged as a separate component in the portable output; keep external executables out of the source repository.

- Add a one-click Windows release build (`Build-Release.cmd`): prepare the Python environment, verify external tools and source completeness, run regression tests, build AW.exe with the standard PyInstaller bootloader and compile AWLauncher.exe, then create the portable folder, SHA-256 manifest, portable ZIP and ZIP checksum. The source repository keeps external executables out of Git; the one-click build bundle supplies FFmpeg, FFprobe and the original auCDtect utility under `tools/`.

- Keep shared WPF types in `AWLauncher/LauncherShared.cs` and the main-window core members, including `StatSeg` and `SpectroExportedRe`, in `AWLauncher/MainWindow.Core.cs`; extend the source preflight to verify these declarations and required imports before compilation.
- Fix WPF localization table initializers; use the standard PyInstaller bootloader from the official binary package and simplify the Windows portable-build requirements. A C++ compiler is no longer needed for the AW.exe build.
- Restart track numbering from 1 inside each folder in batch reports.
- Show FFmpeg decode progress during long audio preparation.
- Retain the `onedir` portable layout and reduce unnecessary temporary-file churn.
- Use the singular “View spectrogram” label consistently in the command and preview window across all 11 languages.
- Rename the More-menu item “Open-source license” to “Info”.
- Localize the short GPL notice and missing-LICENSE message in the Info window across all 11 launcher languages; keep the full LICENSE file in its original English text and identify localized notices as informational translations. Use sentence-case warranty wording and theme-accent colours for the Info heading and icon; add a localization regression test to CI.
- Keep the temporary-folder override as a compact status row with localized Change/Reset actions and hover help; remove the user-selectable Takc.exe path.
- Improve responsiveness of View Spectrogram and Frequency Analysis.
- Fix the per-track progress callback scope so auCDtect analysis progress is correctly offset by the track-specific FFmpeg decode share. Add a regression test for the callback variable scope.
- Balance the per-track progress bar: the FFmpeg decode now takes 5% of the bar for short tracks (up to 2 minutes) growing to 25% for tracks of 30 minutes or more, so short tracks no longer jump to 25% at once and then crawl.
- Colour the native title bar of the Info window with the active theme, as in the spectrogram and frequency windows.
- Include the original, unmodified TAK 2.3.3 Takc.exe in portable and MSIX packages under the author’s written permission; use it automatically for TAK variants not handled by FFmpeg.
- Add conservative FLAC trailing-ID3v1 information diagnostics with CRC-verified frame adjacency and a bounded CRC work budget.
- Add a distinct INFO message type to TXT/HTML reports and extend strict report-integrity validation.
- Improve logging and add Store/MSIX packaging support.
- Clarify the public source repository and one-click build bundle, and copy both English and Russian READMEs into the staged portable folder.

## 0.7.3

- Migrate the portable build to PyInstaller `onedir`.
- Reduce waiting in the View Spectrograms and Frequency Analysis windows.
- Include fixes and general improvements.
