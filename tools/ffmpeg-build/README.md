# Build AW-minimal FFmpeg n9.1

The script in this directory is designed to be copied into the root of an FFmpeg source checkout. It verifies the expected upstream commit, configures the minimal feature set used by Aucdtect Wrapper, and builds static Windows `ffmpeg.exe` and `ffprobe.exe` executables with MSYS2 UCRT64.

The recorded source commit is `74e4393595cf2b5857f0da925c4e0dd74ea306e5` (FFmpeg n9.1). The build enables the `pcm_s32le` encoder and `s32le` muxer so Aucdtect Wrapper can verify FLAC STREAMINFO MD5 values for sources above 24 bits. The script checks both components in the resulting executable. The expected build environment, configuration, library versions, hashes, and DLL imports are recorded in `AW_FFmpeg_BUILD_INFO.txt`.

The script is not a copy of FFmpeg source. Get the exact source revision from the official FFmpeg Git repository:

```bash
git clone https://git.ffmpeg.org/ffmpeg.git ffmpeg-aw
cd ffmpeg-aw
git checkout 74e4393595cf2b5857f0da925c4e0dd74ea306e5
cp /path/to/Aucdtect-Wrapper/tools/ffmpeg-build/aw_ffmpeg_9_1.sh .
chmod +x aw_ffmpeg_9_1.sh
./aw_ffmpeg_9_1.sh
```

The build configuration does not enable `--enable-gpl`, `--enable-nonfree`, or `--enable-version3`. The recorded binary identifies FFmpeg as LGPL-2.1-or-later and statically links zlib. If you distribute the resulting binaries, publish matching FFmpeg source/relink materials and required LGPL/zlib notices with the binaries. The v0.7.5 source/relink archive documents the earlier binary configuration without the `pcm_s32le` encoder/muxer and must not be presented as matching materials for binaries rebuilt with the current script. See <https://ffmpeg.org/legal.html> and `docs/THIRD_PARTY_NOTICES.md`.

No FFmpeg executable or upstream FFmpeg source tree is included in this repository.
