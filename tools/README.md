# External runtime tools

A clean Git checkout does not contain external executable tools. Executables are ignored by `.gitignore`; the repository keeps the SHA-256 manifest and the FFmpeg build materials, not the binaries themselves.

For a local build, obtain the matching Windows x64 tools and place all four files in this directory. The easiest route is to download the matching Windows x64 Portable ZIP from the project's GitHub Releases and copy only its `tools/` directory into the source checkout. If the 0.7.5 release is not available yet, the [0.7.4 Portable ZIP](https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/download/v0.7.4/Aucdtect-Wrapper-0.7.4-win-x64-portable.zip) supplies `ffmpeg.exe`, `ffprobe.exe` and `auCDtect.exe` with the same hashes recorded in the current manifest; add the original `Takc.exe` from `Applications\Takc.exe` in TAK 2.3.3 separately.

- `ffmpeg.exe` — FFmpeg n9.1-AW-minimal x64 build; see `ffmpeg-build/` for the build recipe and provenance.
- `ffprobe.exe` — the matching FFprobe build.
- `auCDtect.exe` — the original Windows console version (x86), available from the [authors' official page](https://aucdtect.narod.ru/index-en.html).
- `Takc.exe` — the original, unmodified TAK 2.3.3 decoder; its SHA-256 is pinned in `TOOLS_SHA256.txt`.

The auCDtect authors describe the Windows console version as freeware. The portable package copies the supplied executable unchanged as a separate component; the Wrapper does not claim authorship or relicense it. The original Takc.exe is also included unchanged as a separate third-party component and is used automatically as a fallback for TAK variants that FFmpeg cannot decode.

`Build-Release.cmd` checks all four files against `TOOLS_SHA256.txt`, builds both applications and includes all four helper tools in the portable output. `Build-Quick-Release.cmd` uses the existing Python environment and rebuilds both applications without reinstalling dependencies.
