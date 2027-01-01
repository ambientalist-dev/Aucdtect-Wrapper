# External runtime tools

A clean Git checkout does not contain external executable tools. Executables are ignored by `.gitignore`; the repository keeps the SHA-256 manifest and the FFmpeg build materials, not the binaries themselves.

For a local build, place all four files in this directory:
- Build the matching `ffmpeg.exe` and `ffprobe.exe` pair from this repository's recipe in `ffmpeg-build/README_RU.txt`. The pair must include the `pcm_s32le` encoder and `s32le` muxer for full FLAC STREAMINFO MD5 verification above 24 bits.
- Obtain only the original `auCDtect.exe` and `Takc.exe` from a published portable package on the [Releases page](https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/latest), or from their original sources.
- Do not assume that helper executables from an older package match the current build. The four SHA-256 values in `TOOLS_SHA256.txt` are authoritative.

- `ffmpeg.exe` — FFmpeg n9.1-AW-minimal x64 build with `pcm_s32le` output support; see `ffmpeg-build/` for the build recipe.
- `ffprobe.exe` — the matching FFprobe build.
- `auCDtect.exe` — the original Windows console version (x86), available from the [authors' official page](https://aucdtect.narod.ru/index-en.html).
- `Takc.exe` — the original, unmodified TAK 2.3.3 decoder; its SHA-256 is pinned in `TOOLS_SHA256.txt`.

The auCDtect authors describe the Windows console version as freeware. The portable package copies the supplied executable unchanged as a separate component; the Wrapper does not claim authorship or relicense it. The original Takc.exe is also included unchanged as a separate third-party component and is used automatically as a fallback for TAK variants that FFmpeg cannot decode.

`Build-Release.cmd` and `Build-Quick-Release.cmd` check all four files against `TOOLS_SHA256.txt`. Both build paths additionally verify that FFmpeg exposes the `pcm_s32le` encoder and `s32le` muxer before building the applications.
