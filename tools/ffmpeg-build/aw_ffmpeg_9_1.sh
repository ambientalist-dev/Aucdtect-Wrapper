#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
# Minimal static FFmpeg/FFprobe build for Aucdtect Wrapper (FFmpeg n9.1).
#
# Purpose:
#   - CD-quality preparation for Aucdtect Wrapper;
#   - decoding of common lossless/lossy audio formats, including TAK, MP1/MP2/MP3 and DSD;
#   - Matroska audio containers (MKA), including zlib-compressed tracks;
#   - AC-3/E-AC-3/DTS/TrueHD/MLP, AAC LATM/LOAS and DVD/Blu-ray LPCM;
#   - Shorten, Musepack, W64, CAF and AVI;
#   - reliable handling of TTA and MPEG audio/program-stream files;
#   - sample-rate/channel/sample-format conversion through aresample;
#   - static ffmpeg.exe and ffprobe.exe for Windows/MSYS2 UCRT64.
#
# Important:
#   This is intentionally NOT a universal FFmpeg build.
#   Only components required by Aucdtect Wrapper and its test files
#   are enabled. Native TAK components are included; unsupported TAK stream
#   variants can optionally be handled by Takc.exe from AW.py.
#
#   MPEG audio fixed-point and float decoders are both enabled.
#   zlib is linked statically for Matroska track compression.
#
# Build environment:
#   MSYS2 UCRT64 shell.
#
# Recommended packages:
#   pacman -S mingw-w64-ucrt-x86_64-gcc mingw-w64-ucrt-x86_64-zlib make nasm pkgconf
#
# Clean rebuild:
#   chmod +x aw_ffmpeg_9_1.sh
#   ./aw_ffmpeg_9_1.sh
#
# Source provenance:
#   Official FFmpeg n9.1 release commit 74e4393595cf2b5857f0da925c4e0dd74ea306e5.
#   The build adds the visible version suffix "AW-minimal" and writes
#   AW_FFmpeg_BUILD_INFO.txt after all build checks pass.

set -euo pipefail

# Always build from the directory containing this script.
SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

EXPECTED_COMMIT="74e4393595cf2b5857f0da925c4e0dd74ea306e5"
BUILD_SUFFIX="AW-minimal"
BUILD_INFO="AW_FFmpeg_BUILD_INFO.txt"

if ! command -v git >/dev/null 2>&1 || ! git rev-parse --is-inside-work-tree >/dev/null 2>&1; then
  echo "ERROR: run this script inside the FFmpeg-9.1 Git source directory."
  exit 1
fi

ACTUAL_COMMIT="$(git rev-parse HEAD)"
if [[ "$ACTUAL_COMMIT" != "$EXPECTED_COMMIT" ]]; then
  echo "ERROR: unexpected FFmpeg source revision."
  echo "Expected n9.1 commit: $EXPECTED_COMMIT"
  echo "Current HEAD:        $ACTUAL_COMMIT"
  echo "No build was started."
  exit 1
fi

# Verify that this checkout contains the AC3 Float decoder correction
# that motivated the move from the older custom FFmpeg revision.
if ! grep -Fq 'return mantissa * scale_factors[exponent];' libavcodec/ac3dec.c; then
  echo "ERROR: expected AC3 Float decoder correction was not found."
  echo "No build was started."
  exit 1
fi

echo
echo "============================================================"
echo " AW FFmpeg n9.1 minimal static rebuild"
echo "============================================================"
echo

echo "==> Cleaning previous build"
make distclean >/dev/null 2>&1 || true

echo
echo "==> Configure"

./configure \
  --target-os=mingw32 \
  --arch=x86_64 \
  --disable-everything \
  --disable-autodetect \
  --disable-avdevice \
  --disable-network \
  --disable-doc \
  --disable-htmlpages \
  --disable-manpages \
  --disable-podpages \
  --disable-ffplay \
  --extra-version="$BUILD_SUFFIX" \
  \
  --enable-ffmpeg \
  --enable-ffprobe \
  --enable-static \
  --disable-shared \
  --enable-swresample \
  --enable-zlib \
  --pkg-config-flags="--static" \
  --extra-ldflags="-static" \
  \
  --enable-decoder=flac,alac,ape,tta,tak,wavpack,shorten \
  --enable-decoder=aac,aac_latm,vorbis,opus \
  --enable-decoder=mp1,mp1float,mp2,mp2float,mp3,mp3float \
  --enable-decoder=mpc7,mpc8 \
  --enable-decoder=wmav1,wmav2,wmapro,wmalossless,wmavoice \
  --enable-decoder=ac3,eac3,dca,truehd,mlp \
  --enable-decoder=dsd_lsbf,dsd_msbf,dsd_lsbf_planar,dsd_msbf_planar,dst \
  \
  --enable-decoder=pcm_s16le,pcm_s16be \
  --enable-decoder=pcm_s24le,pcm_s24be \
  --enable-decoder=pcm_s32le,pcm_s32be \
  --enable-decoder=pcm_u8,pcm_s8 \
  --enable-decoder=pcm_u16le,pcm_u16be \
  --enable-decoder=pcm_u24le,pcm_u24be \
  --enable-decoder=pcm_u32le,pcm_u32be \
  --enable-decoder=pcm_f32le,pcm_f32be \
  --enable-decoder=pcm_f64le,pcm_f64be \
  --enable-decoder=pcm_s64le,pcm_s64be \
  --enable-decoder=pcm_alaw,pcm_mulaw,pcm_dvd,pcm_bluray \
  \
  --enable-encoder=pcm_s16le,pcm_f32le,pcm_s32le \
  \
  --enable-demuxer=flac,wav,mov,mp3,ogg,ape,aiff,wv,tta,matroska \
  --enable-demuxer=asf,mpegps,mpegts,aac,loas,avi \
  --enable-demuxer=ac3,eac3,dts,dtshd,truehd,mlp \
  --enable-demuxer=shorten,mpc,mpc8,w64,caf \
  --enable-demuxer=dsf,iff,tak \
  \
  --enable-muxer=wav,pcm_f32le,pcm_s32le \
  \
  --enable-parser=flac,aac,aac_latm,mpegaudio,vorbis,opus,tta,tak,ac3,dca,mlp \
  \
  --enable-filter=aresample,aformat,asplit,channelmap,amerge \
  \
  --enable-protocol=file,pipe

echo
echo "==> Checking configure result"

missing=0

if ! grep -q "^#define CONFIG_FFMPEG 1" config.h 2>/dev/null; then
  echo "ERROR: ffmpeg was not selected"
  missing=1
fi

if ! grep -q "^#define CONFIG_FFPROBE 1" config.h 2>/dev/null; then
  echo "ERROR: ffprobe was not selected"
  missing=1
fi

if ! grep -q "^#define CONFIG_PCM_F32LE_MUXER 1" config_components.h 2>/dev/null; then
  echo "ERROR: pcm_f32le muxer is NOT enabled by configure"
  missing=1
fi

if ! grep -q "^#define CONFIG_ARESAMPLE_FILTER 1" config_components.h 2>/dev/null; then
  echo "ERROR: aresample filter is NOT enabled by configure"
  missing=1
fi

if ! grep -q "^#define CONFIG_IFF_DEMUXER 1" config_components.h 2>/dev/null; then
  echo "ERROR: IFF demuxer (used for DSDIFF) is NOT enabled by configure"
  missing=1
fi

if ! grep -q "^#define CONFIG_SHORTEN_DEMUXER 1" config_components.h 2>/dev/null; then
  echo "ERROR: Shorten demuxer is NOT enabled by configure"
  echo "       Configure name: shorten; runtime name: shn"
  missing=1
fi

if ! grep -q "^#define CONFIG_ZLIB 1" config.h 2>/dev/null; then
  echo "ERROR: zlib is NOT enabled by configure"
  echo "       Install it with: pacman -S mingw-w64-ucrt-x86_64-zlib"
  missing=1
fi

for component in TAK_DECODER TAK_DEMUXER TAK_PARSER \
                 AFORMAT_FILTER ASPLIT_FILTER CHANNELMAP_FILTER AMERGE_FILTER; do
  if ! grep -q "^#define CONFIG_${component} 1" config_components.h 2>/dev/null; then
    echo "ERROR: ${component} is NOT enabled by configure"
    missing=1
  fi
done

if [ "$missing" -ne 0 ]; then
  echo
  echo "Configure failed. Relevant select/dependency information:"
  grep -E "^(ffmpeg|ffprobe)_(deps|select)=" \
    ffbuild/config.log 2>/dev/null || true
  exit 1
fi

echo "  ffmpeg selected"
echo "  ffprobe selected"
echo "  pcm_f32le muxer selected"
echo "  aresample/aformat/asplit/channelmap/amerge filters selected"
echo "  TAK decoder, demuxer and parser selected"
echo "  zlib selected (Matroska zlib-compressed tracks)"

echo
echo "==> Building"

make -j"$(nproc)"

echo
echo "==> Checking binaries"

test -f ffmpeg.exe
test -f ffprobe.exe

echo "  ffmpeg.exe  OK"
echo "  ffprobe.exe OK"

echo
echo "==> Checking required audio decoders"

decoder_list="$(./ffmpeg.exe -hide_banner -decoders 2>/dev/null)"
for decoder in \
    flac alac ape tta tak wavpack shorten \
    aac aac_latm \
    mp1 mp1float mp2 mp2float mp3 mp3float \
    mpc7 mpc8 \
    vorbis opus \
    wmav1 wmav2 wmapro wmalossless wmavoice \
    ac3 eac3 dca truehd mlp \
    dsd_lsbf dsd_msbf dsd_lsbf_planar dsd_msbf_planar dst \
    pcm_s16le pcm_s16be pcm_s24le pcm_s24be pcm_s32le pcm_s32be \
    pcm_u8 pcm_s8 pcm_u16le pcm_u16be pcm_u24le pcm_u24be \
    pcm_u32le pcm_u32be pcm_f32le pcm_f32be pcm_f64le pcm_f64be \
    pcm_s64le pcm_s64be pcm_alaw pcm_mulaw pcm_dvd pcm_bluray
do
  if ! grep -Eq "^[[:space:]]*A[A-Za-z.]*[[:space:]]+${decoder}[[:space:]]" <<<"$decoder_list"; then
    echo "ERROR: missing decoder: ${decoder}"
    exit 1
  fi
done

echo "  all required audio decoders present (MPEG audio fixed+float, DSD/DST, surround formats)"

echo
echo "==> Checking required demuxers"

demuxer_list="$(./ffmpeg.exe -hide_banner -demuxers 2>/dev/null)"
for demuxer in \
    flac wav mov mp3 ogg ape aiff wv tta matroska \
    asf mpeg mpegts aac loas avi \
    ac3 eac3 dts dtshd truehd mlp \
    shn mpc mpc8 w64 caf \
    dsf iff tak
do
  if ! grep -Eq "^[[:space:]]*D[[:space:]]+${demuxer}(,|[[:space:]])" <<<"$demuxer_list"; then
    echo "ERROR: missing demuxer: ${demuxer}"
    exit 1
  fi
done

echo "  all required demuxers present (Matroska, MPEG, raw audio, Shorten, Musepack, W64/CAF/AVI, DSD)"

echo "  TAK decoder and demuxer present"

echo
echo "==> Checking required parsers"
buildconf="$(./ffmpeg.exe -buildconf 2>/dev/null | tr -d "'")"
parser_config="$(printf '%s\n' "$buildconf" | sed -n 's/.*--enable-parser=\([^ ]*\).*/\1/p')"
parser_config_flat=" ${parser_config//,/ } "
for parser in flac aac aac_latm mpegaudio vorbis opus tta tak ac3 dca mlp; do
  if [[ "$parser_config_flat" != *" ${parser} "* ]]; then
    echo "ERROR: missing parser: ${parser}"
    exit 1
  fi
done
echo "  all required parsers present, including TAK"

echo
echo "==> Checking zlib in final build configuration"
if ! grep -q -- "--enable-zlib" <<<"$buildconf"; then
  echo "ERROR: final ffmpeg.exe buildconf does not report --enable-zlib"
  exit 1
fi
echo "  zlib enabled (Matroska zlib-compressed tracks supported)"

echo "==> Checking pcm_f32le encoder"

encoder_list="$(./ffmpeg.exe -hide_banner -encoders 2>/dev/null)"
if ! grep -q " pcm_f32le " <<<"$encoder_list"; then
  echo "ERROR: pcm_f32le encoder missing"
  exit 1
fi

echo "  pcm_f32le encoder present"

echo
echo "==> Checking pcm_f32le muxer"

# FFmpeg exposes the pcm_f32le muxer under the runtime name f32le.
muxer_list="$(./ffmpeg.exe -hide_banner -muxers 2>/dev/null)"
if ! grep -q " f32le " <<<"$muxer_list"; then
  echo "ERROR: pcm_f32le muxer missing from final ffmpeg.exe"
  echo "CONFIG says it is enabled, but the final executable does not expose it."
  exit 1
fi

echo "  pcm_f32le muxer present"

# Integer 32-bit output: MD5 check of FLAC sources above 24 bits.
echo
echo "==> Checking pcm_s32le encoder and muxer"
if ! grep -q " pcm_s32le " <<<"$encoder_list"; then
  echo "ERROR: pcm_s32le encoder missing"
  exit 1
fi
if ! grep -q " s32le " <<<"$muxer_list"; then
  echo "ERROR: pcm_s32le muxer missing"
  exit 1
fi
echo "  pcm_s32le encoder and muxer present"

echo
echo "==> Checking aresample filter"

filter_list="$(./ffmpeg.exe -hide_banner -filters 2>/dev/null)"
if ! grep -q " aresample " <<<"$filter_list"; then
  echo "ERROR: aresample filter missing from final ffmpeg.exe"
  exit 1
fi

echo "  aresample filter present"

# Filters used by the single-process realtime graph in AW.py
for filt in aformat asplit channelmap amerge; do
  if ! grep -Eq "^[[:space:]]*[A-Z.]+[[:space:]]+${filt}[[:space:]]" <<<"$filter_list"; then
    echo "ERROR: ${filt} filter missing from final ffmpeg.exe"
    exit 1
  fi
done
echo "  aformat/asplit/channelmap/amerge filters present"

echo
echo "==> Checking ffprobe"

./ffprobe.exe -version >/dev/null 2>&1

echo "  ffprobe.exe runs correctly"

echo
echo "==> Checking linked Windows DLL dependencies"

if command -v objdump >/dev/null 2>&1; then

  echo
  echo "--- ffmpeg.exe DLL imports ---"
  objdump -p ffmpeg.exe 2>/dev/null | grep -i "DLL Name" \
    || echo "  none detected"

  echo
  echo "--- ffprobe.exe DLL imports ---"
  objdump -p ffprobe.exe 2>/dev/null | grep -i "DLL Name" \
    || echo "  none detected"

  dll_imports="$(objdump -p ffmpeg.exe ffprobe.exe 2>/dev/null | grep -i "DLL Name" || true)"
  if grep -Eiq "(libwinpthread-1|zlib1|libiconv-2)\.dll" <<<"$dll_imports"; then
    echo "ERROR: unexpected dynamic dependency detected:"
    grep -Ei "(libwinpthread-1|zlib1|libiconv-2)\.dll" <<<"$dll_imports"
    exit 1
  fi
  echo "  no libwinpthread-1.dll, zlib1.dll or libiconv-2.dll imports"

else

  echo "  objdump not found; dependency check skipped"

fi

echo
echo
 echo "==> Writing build provenance: $BUILD_INFO"

BUILD_INFO_TMP="${BUILD_INFO}.tmp"
{
  echo "Aucdtect Wrapper - custom minimal FFmpeg build"
  echo "================================================"
  echo "Build date (UTC): $(date -u '+%Y-%m-%dT%H:%M:%SZ')"
  echo "Product suffix: $BUILD_SUFFIX"
  echo
  echo "SOURCE"
  echo "------"
  echo "Repository: $(git remote get-url origin 2>/dev/null || echo 'unknown')"
  echo "Release tag: $(git describe --tags --exact-match HEAD 2>/dev/null || echo 'tag not resolved locally')"
  echo "Git commit: $(git rev-parse HEAD)"
  echo "Commit date: $(git show -s --format='%cI' HEAD)"
  if git diff --quiet HEAD --; then
    echo "Tracked source modifications: none"
  else
    echo "Tracked source modifications: PRESENT (see git diff before redistributing)"
  fi
  echo "AC3 Float correction: present in libavcodec/ac3dec.c"
  echo
  echo "BUILD ENVIRONMENT"
  echo "-----------------"
  echo "MSYSTEM: ${MSYSTEM:-unknown}"
  echo "Host: Windows x64 (MSYS2 UCRT64; host-specific identifier omitted)"
  echo "Compiler: $(gcc --version 2>/dev/null | head -n 1 || echo 'unavailable')"
  echo "Compiler target: $(gcc -dumpmachine 2>/dev/null || echo 'unknown')"
  echo "Linker: $(ld --version 2>/dev/null | head -n 1 || echo 'unavailable')"
  echo "Make: $(make --version 2>/dev/null | head -n 1 || echo 'unavailable')"
  echo "NASM: $(nasm -v 2>/dev/null || echo 'unavailable')"
  echo "YASM: $(yasm --version 2>/dev/null | head -n 1 || echo 'unavailable')"
  echo "pkg-config: $(pkg-config --version 2>/dev/null || echo 'unavailable')"
  echo "zlib pkg-config: $(pkg-config --modversion zlib 2>/dev/null || echo 'unavailable')"
  echo
  echo "MSYS2 PACKAGES"
  echo "--------------"
  if command -v pacman >/dev/null 2>&1; then
    pacman -Q mingw-w64-ucrt-x86_64-gcc mingw-w64-ucrt-x86_64-zlib make nasm pkgconf 2>&1 || true
  else
    echo "pacman unavailable"
  fi
  echo
  echo "FFMPEG VERSION"
  echo "--------------"
  ./ffmpeg.exe -version 2>&1 | head -n 6
  echo
  echo "FFPROBE VERSION"
  echo "---------------"
  ./ffprobe.exe -version 2>&1 | head -n 4
  echo
  echo "CONFIGURE OPTIONS (from ffmpeg.exe -buildconf)"
  echo "-----------------------------------------------"
  ./ffmpeg.exe -buildconf 2>&1
  echo
  echo "CONFIGURE LOG / SOURCE FILE HASHES"
  echo "----------------------------------"
  sha256sum configure libavcodec/ac3dec.c aw_ffmpeg_9_1.sh 2>&1 || true
  echo
  echo "FINAL BINARY SHA-256"
  echo "--------------------"
  sha256sum ffmpeg.exe ffprobe.exe
  echo
  echo "DLL IMPORTS (for provenance; Windows system DLLs are expected)"
  echo "--------------------------------------------------------------"
  if command -v objdump >/dev/null 2>&1; then
    echo "[ffmpeg.exe]"
    objdump -p ffmpeg.exe 2>/dev/null | grep -i 'DLL Name' || echo '  no DLL imports listed'
    echo "[ffprobe.exe]"
    objdump -p ffprobe.exe 2>/dev/null | grep -i 'DLL Name' || echo '  no DLL imports listed'
  else
    echo "objdump unavailable"
  fi
  echo
  echo "REPRODUCIBILITY NOTE"
  echo "--------------------"
  echo "This file records source, toolchain, configuration and binary hashes."
  echo "It does not by itself guarantee bit-for-bit reproducibility."
  echo "No executable packer or obfuscator is used by this build script."
} > "$BUILD_INFO_TMP"
mv -f "$BUILD_INFO_TMP" "$BUILD_INFO"

echo "============================================================"
echo " BUILD OK"
echo "============================================================"
echo
echo "  Build provenance saved to: $BUILD_INFO"
echo
echo "The DLL list above is the authoritative check for the final EXEs."
echo
echo "If libwinpthread-1.dll, zlib1.dll or libiconv-2.dll still appear,"
echo "those libraries are still linked dynamically."