# External runtime tools

A clean Git checkout does not contain external executable tools. Executables are ignored by `.gitignore`; the repository keeps only this documentation, the SHA-256 manifest, and the FFmpeg build materials.

For a local build, place these files in this directory:

- `ffmpeg.exe` — FFmpeg n9.1-AW-minimal x64 build; see `ffmpeg-build/` for the build recipe and provenance.
- `ffprobe.exe` — the matching FFprobe build.
- `auCDtect.exe` — the original Windows console version (x86), available from the [authors' official page](https://aucdtect.narod.ru/index-en.html).
- `Takc.exe` — the original, unmodified TAK 2.3.3 decoder; included in the published Portable ZIP and used automatically as a fallback for unsupported TAK variants.

The auCDtect authors describe the Windows console version as freeware. The portable package copies the supplied executable unchanged as a separate component; the Wrapper does not claim authorship or relicense it. The source repository contains the download link and checksum, not the executable itself.

`Build-Release.cmd` checks all four files (`ffmpeg.exe`, `ffprobe.exe`, `auCDtect.exe` and `Takc.exe`) against `TOOLS_SHA256.txt`, builds both applications and includes all four helper tools in the portable output. `Build-Quick-Release.cmd` uses the existing Python environment and rebuilds both applications without reinstalling dependencies.

`Takc.exe` is the original, unmodified decoder from TAK 2.3.3. It is included in the published Portable ZIP under `tools/` and is used automatically as a fallback for TAK variants that FFmpeg cannot decode. It is not committed to the source repository; copy it from the Portable ZIP or obtain the exact original binary separately. Its SHA-256 is pinned in `TOOLS_SHA256.txt`.
