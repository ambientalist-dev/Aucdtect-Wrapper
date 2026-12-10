# External runtime tools

A clean Git checkout does not contain external executable tools. Executables are ignored by `.gitignore`; the repository keeps only this documentation, the SHA-256 manifest, and the FFmpeg build materials.

For a local build, place these files in this directory:

- `ffmpeg.exe` — FFmpeg n9.1-AW-minimal x64 build; see `ffmpeg-build/` for the build recipe and provenance.
- `ffprobe.exe` — the matching FFprobe build.
- `auCDtect.exe` — the original Windows console version (x86), available from the [authors' official page](https://aucdtect.narod.ru/index-en.html).

The auCDtect authors describe the Windows console version as freeware. The portable package copies the supplied executable unchanged as a separate component; the Wrapper does not claim authorship or relicense it. The source repository contains the download link and checksum, not the executable itself.

`Build-Release.cmd` checks all three files against `TOOLS_SHA256.txt`, builds both applications and includes the helper tools in the portable output. `Build-Quick-Release.cmd` uses the existing Python environment and rebuilds both applications without reinstalling dependencies.

`Takc.exe` is not included. Users select their own copy in launcher settings; TAK's original terms apply independently.
