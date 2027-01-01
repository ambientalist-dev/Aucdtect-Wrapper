# FFmpeg n9.1 build

This directory contains the source-build recipe, build instructions and license texts for the minimal static FFmpeg/FFprobe pair used by Aucdtect Wrapper.

The source-only Wrapper repository does not contain the upstream FFmpeg source tree, built executables, object files or static libraries. Build the pair using aw_ffmpeg_9_1.sh in a dedicated FFmpeg n9.1 checkout. The script verifies the expected upstream commit and enables pcm_s32le encoder/muxer support required for full FLAC STREAMINFO MD5 verification above 24 bits.

The generated AW_FFmpeg_BUILD_INFO.txt beside the executables records the actual build date, upstream commit, toolchain, configure options, source-file hashes, DLL imports and SHA-256 hashes of both executables. Keep that record with the build tree.

Before distributing the binaries, prepare matching source/relink materials from the same build tree using package_lgpl_materials.sh. This packaging step does not rebuild or modify the executables. It verifies their hashes against tools/TOOLS_SHA256.txt, preserves the FFmpeg source/build files and exact zlib relink inputs, and creates an archive with internal and external SHA-256 manifests.

The archive is a separate GitHub Release asset alongside the portable ZIP. It must not be committed to Git or placed inside the portable ZIP. Each release archive is tied to one exact FFmpeg/FFprobe pair; do not reuse an archive from a different build. See docs/FFMPEG_LGPL_MATERIALS_RU.md for the release procedure and limitations.

The build configuration does not enable --enable-gpl, --enable-nonfree or --enable-version3. FFmpeg is distributed under LGPL-2.1-or-later for this configuration, with zlib licensed separately. The archive preserves relink inputs but is not proof that a modified-library relink has been tested end to end. Review FFmpeg licensing at https://ffmpeg.org/legal.html and the LGPL terms before distribution.

No FFmpeg executable or upstream source tree is included in this repository.
