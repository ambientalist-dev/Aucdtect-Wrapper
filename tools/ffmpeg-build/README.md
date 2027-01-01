# FFmpeg n9.1 build

This directory contains the source-build recipe, pinned build provenance and license texts for the minimal static FFmpeg/FFprobe pair used by Aucdtect Wrapper.

The source-only Wrapper repository does not contain the upstream FFmpeg source tree or executable files. The pair currently pinned in tools/ is described by AW_FFmpeg_BUILD_INFO.txt and DISTRIBUTED_BINARY_SHA256.txt. The build recipe aw_ffmpeg_9_1.sh is retained so the pair can be reproduced when a deliberate FFmpeg update is needed.

The matching LGPL source/relink archive has already been created, privacy-cleaned and checked against its internal SHA-256 manifest. Its checksum is pinned in Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst.sha256. This archive belongs to the exact FFmpeg/FFprobe pair, not to a Wrapper version. Reuse it for each Wrapper release while those two executable hashes remain unchanged.

For a local portable build, place the archive itself in the repository-root release-assets/ directory. Build-Release.cmd and Build-Quick-Release.cmd verify its SHA-256 against the pinned checksum and verify that the installed FFmpeg/FFprobe match the recorded hashes. No MSYS2 rebuild, repackaging or additional sidecar is needed for an ordinary Wrapper release.

When either FFmpeg executable is intentionally replaced, update the binaries, tools/TOOLS_SHA256.txt, AW_FFmpeg_BUILD_INFO.txt, DISTRIBUTED_BINARY_SHA256.txt, archive checksum and matching source/relink archive as one set. Do not update only one of these files.

The build configuration does not enable --enable-gpl, --enable-nonfree or --enable-version3. FFmpeg is distributed under LGPL-2.1-or-later for this configuration, with zlib licensed separately. The archive preserves relink inputs but is not proof that a modified-library relink has been tested end to end. Review FFmpeg licensing at https://ffmpeg.org/legal.html and the LGPL terms before distribution.

No FFmpeg executable or upstream source tree is included in this repository.
