#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
# Package relink materials for the existing FFmpeg/FFprobe build. No rebuild.

set -euo pipefail
EXPECTED_COMMIT="74e4393595cf2b5857f0da925c4e0dd74ea306e5"
ARCHIVE_NAME="Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst"
if [[ $# -ne 2 ]]; then
  echo "Usage: bash tools/ffmpeg-build/package_lgpl_materials.sh /path/to/FFmpeg-9.1-build /path/to/Aucdtect-Wrapper"
  exit 2
fi
BUILD_DIR="$(cd -- "$1" && pwd)"
REPO_ROOT="$(cd -- "$2" && pwd)"
TOOLS_DIR="$REPO_ROOT/tools"
SCRIPT_DIR="$REPO_ROOT/tools/ffmpeg-build"
BUILD_INFO="$BUILD_DIR/AW_FFmpeg_BUILD_INFO.txt"
ZLIB_LICENSE="$SCRIPT_DIR/licenses/zlib-LICENSE.txt"
ASSET_DIR="$REPO_ROOT/release-assets"

for command in git tar zstd sha256sum pacman pacman-conf pkg-config cygpath; do
  command -v "$command" >/dev/null 2>&1 || { echo "ERROR: required command not found: $command"; exit 1; }
done
git -C "$BUILD_DIR" rev-parse --is-inside-work-tree >/dev/null 2>&1 || { echo "ERROR: supplied FFmpeg directory is not a Git checkout."; exit 1; }
actual_commit="$(git -C "$BUILD_DIR" rev-parse HEAD)"
[[ "$actual_commit" == "$EXPECTED_COMMIT" ]] || { echo "ERROR: unexpected FFmpeg commit: $actual_commit"; exit 1; }

for file in ffmpeg.exe ffprobe.exe; do
  [[ -f "$BUILD_DIR/$file" && -f "$TOOLS_DIR/$file" ]] || { echo "ERROR: $file must exist in both FFmpeg build directory and Wrapper tools/."; exit 1; }
done
[[ -f "$BUILD_INFO" ]] || { echo "ERROR: generated AW_FFmpeg_BUILD_INFO.txt is missing."; exit 1; }
[[ -f "$ZLIB_LICENSE" ]] || { echo "ERROR: zlib license text is missing."; exit 1; }
[[ -f "$TOOLS_DIR/TOOLS_SHA256.txt" ]] || { echo "ERROR: tools/TOOLS_SHA256.txt is missing."; exit 1; }

sha_file() { sha256sum "$1" | awk '{print tolower($1)}'; }
manifest_hash() { awk -v name="$1" 'tolower($2) == tolower(name) { print tolower($1); exit }' "$TOOLS_DIR/TOOLS_SHA256.txt"; }
# Refuse to package an EXE-only or otherwise incomplete build directory.
for required in "$BUILD_DIR/ffbuild/config.mak" "$BUILD_DIR/config.h" "$BUILD_DIR/config_components.h"; do
  [[ -f "$required" ]] || { echo "ERROR: missing generated FFmpeg configuration file: $required"; exit 1; }
done
find "$BUILD_DIR" -type f -name '*.o' -print -quit | grep -q . || {
  echo "ERROR: no FFmpeg object files (.o) remain in the supplied build tree."
  exit 1
}
find "$BUILD_DIR" -type f -name '*.a' -print -quit | grep -q . || {
  echo "ERROR: no FFmpeg static archives (.a) remain in the supplied build tree."
  exit 1
}

for file in ffmpeg.exe ffprobe.exe; do
  build_hash="$(sha_file "$BUILD_DIR/$file")"
  tools_hash="$(sha_file "$TOOLS_DIR/$file")"
  expected_hash="$(manifest_hash "$file")"
  [[ -n "$expected_hash" && "$build_hash" == "$expected_hash" && "$tools_hash" == "$expected_hash" ]] || {
    echo "ERROR: $file does not match tools/TOOLS_SHA256.txt."
    echo "  manifest: $expected_hash"
    echo "  build:    $build_hash"
    echo "  tools:    $tools_hash"
    exit 1
  }
  grep -Eiq "^$build_hash[[:space:]]+\*?$file$" "$BUILD_INFO" || { echo "ERROR: AW_FFmpeg_BUILD_INFO.txt does not record the current $file hash."; exit 1; }
done

# Preserve a sanitized copy; never modify the source build's original record.
mkdir -p "$TOOLS_DIR" "$ASSET_DIR"
SANITIZED_INFO="$TOOLS_DIR/AW_FFmpeg_BUILD_INFO.txt"
sed -E 's/^Host: .*/Host: Windows x64 (MSYS2 UCRT64; host-specific identifier omitted)/' "$BUILD_INFO" > "$SANITIZED_INFO"

zlib_package="mingw-w64-ucrt-x86_64-zlib"
zlib_package_info="$(pacman -Q "$zlib_package")"
zlib_version="$(awk '{print $2}' <<<"$zlib_package_info")"
cache_dir="$(pacman-conf CacheDir | head -n 1 | tr -d '\r')"
cache_dir="$(cygpath -u "$cache_dir" 2>/dev/null || printf '%s' "$cache_dir")"
zlib_package_file="$(find "$cache_dir" -maxdepth 1 -type f -name "$zlib_package-$zlib_version-*.pkg.tar.*" -print -quit)"
[[ -n "$zlib_package_file" ]] || {
  echo "ERROR: exact zlib package archive not found in pacman cache: $cache_dir"
  echo "Restore the installed zlib package archive for $zlib_version to the cache, then rerun."
  exit 1
}

zlib_libdir="$(pkg-config --variable=libdir zlib)"
zlib_includedir="$(pkg-config --variable=includedir zlib)"
for file in "$zlib_libdir/libz.a" "$zlib_includedir/zlib.h" "$zlib_includedir/zconf.h"; do
  [[ -f "$file" ]] || { echo "ERROR: required zlib relink file is missing: $file"; exit 1; }
done

STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT
ROOT_NAME="$(printf '%s' "$ARCHIVE_NAME" | sed 's/\.tar\.zst$//')"
ROOT="$STAGE/$ROOT_NAME"
mkdir -p "$ROOT/ffmpeg-build-tree" "$ROOT/zlib/package" "$ROOT/zlib/lib" "$ROOT/zlib/include" "$ROOT/provenance"

# Keep sources, generated headers/configuration, object files and static archives.
# Exclude Git internals, EXEs/DLLs and config.log (it may contain absolute paths).
tar --exclude='.git' --exclude='*/.git' --exclude='*.exe' --exclude='*.dll' \
  --exclude='config.log' --exclude='ffbuild/config.log' --exclude='AW_FFmpeg_BUILD_INFO.txt' \
  -cf - -C "$BUILD_DIR" . | tar -xf - -C "$ROOT/ffmpeg-build-tree"

cp "$zlib_package_file" "$ROOT/zlib/package/"
cp "$zlib_libdir/libz.a" "$ROOT/zlib/lib/"
cp "$zlib_includedir/zlib.h" "$zlib_includedir/zconf.h" "$ROOT/zlib/include/"
cp "$ZLIB_LICENSE" "$ROOT/zlib/zlib-LICENSE.txt"
pacman -Qi "$zlib_package" > "$ROOT/zlib/MSYS2_PACKAGE_INFO.txt"
{
  echo "pkg-config zlib version: $(pkg-config --modversion zlib)"
  echo "pkg-config --libs --static zlib:"
  pkg-config --libs --static zlib
  echo
  echo "Installed package:"
  echo "$zlib_package_info"
} > "$ROOT/zlib/BUILD_INFO.txt"

cp "$SANITIZED_INFO" "$ROOT/provenance/AW_FFmpeg_BUILD_INFO.txt"
cp "$BUILD_DIR/aw_ffmpeg_9_1.sh" "$ROOT/provenance/aw_ffmpeg_9_1.sh"
cp "$SCRIPT_DIR/package_lgpl_materials.sh" "$ROOT/provenance/package_lgpl_materials.sh"
printf '%s  ffmpeg.exe\n%s  ffprobe.exe\n' "$(sha_file "$BUILD_DIR/ffmpeg.exe")" "$(sha_file "$BUILD_DIR/ffprobe.exe")" \
  > "$ROOT/provenance/DISTRIBUTED_BINARY_SHA256.txt"

cat > "$ROOT/RELINKING.md" <<'EOF'
# FFmpeg n9.1-AW-minimal relink materials

This archive is tied to the exact distributed ffmpeg.exe and ffprobe.exe hashes
in provenance/DISTRIBUTED_BINARY_SHA256.txt. The executables are not included.

ffmpeg-build-tree/ contains the matching FFmpeg source/build tree, generated
configuration, compiled object files and static archives. zlib/ contains the
exact installed MSYS2 zlib package, static libz.a, headers and license.

This is a source and relink-input preservation package, not proof that a
modified-library relink has been tested end to end. Review FFmpeg's LGPL-2.1
terms and verify the actual relink procedure before making a compliance claim.
EOF
(
  cd "$ROOT"
  find . -type f ! -name SHA256SUMS.txt -print0 | sort -z | xargs -0 sha256sum
) > "$ROOT/SHA256SUMS.txt"

ARCHIVE_PATH="$ASSET_DIR/$ARCHIVE_NAME"
ARCHIVE_TMP="$ARCHIVE_PATH.tmp"
tar -I 'zstd -19 --threads=0' -cf "$ARCHIVE_TMP" -C "$STAGE" "$ROOT_NAME"
mv -f "$ARCHIVE_TMP" "$ARCHIVE_PATH"
(
  cd "$ASSET_DIR"
  sha256sum "$ARCHIVE_NAME" > "$ARCHIVE_NAME.sha256"
  cp "$ROOT/provenance/DISTRIBUTED_BINARY_SHA256.txt" "$ARCHIVE_NAME.binary-sha256"
)
ARCHIVE_LIST="$(tar -I zstd -tf "$ARCHIVE_PATH")"
printf '%s\n' "$ARCHIVE_LIST" | grep -Eq '/ffbuild/config\.mak  echo "ERROR: executable or DLL found in LGPL source/relink archive."
  exit 1
fi

echo
echo "LGPL materials created for the exact FFmpeg pair in tools/."
echo "Archive: $ARCHIVE_PATH"
echo "SHA-256: $(sha_file "$ARCHIVE_PATH")"
echo "Build record: $SANITIZED_INFO"
echo "No executable was rebuilt or modified."
 || { echo "ERROR: packaged archive is missing ffbuild/config.mak."; exit 1; }
printf '%s\n' "$ARCHIVE_LIST" | grep -Eq '\.o  echo "ERROR: executable or DLL found in LGPL source/relink archive."
  exit 1
fi

echo
echo "LGPL materials created for the exact FFmpeg pair in tools/."
echo "Archive: $ARCHIVE_PATH"
echo "SHA-256: $(sha_file "$ARCHIVE_PATH")"
echo "Build record: $SANITIZED_INFO"
echo "No executable was rebuilt or modified."
 || { echo "ERROR: packaged archive has no object files."; exit 1; }
printf '%s\n' "$ARCHIVE_LIST" | grep -Eq '\.a  echo "ERROR: executable or DLL found in LGPL source/relink archive."
  exit 1
fi

echo
echo "LGPL materials created for the exact FFmpeg pair in tools/."
echo "Archive: $ARCHIVE_PATH"
echo "SHA-256: $(sha_file "$ARCHIVE_PATH")"
echo "Build record: $SANITIZED_INFO"
echo "No executable was rebuilt or modified."
 || { echo "ERROR: packaged archive has no static libraries."; exit 1; }
if printf '%s\n' "$ARCHIVE_LIST" | grep -Eiq '\.(exe|dll)  echo "ERROR: executable or DLL found in LGPL source/relink archive."
  exit 1
fi

echo
echo "LGPL materials created for the exact FFmpeg pair in tools/."
echo "Archive: $ARCHIVE_PATH"
echo "SHA-256: $(sha_file "$ARCHIVE_PATH")"
echo "Build record: $SANITIZED_INFO"
echo "No executable was rebuilt or modified."
; then
  echo "ERROR: executable or DLL found in LGPL source/relink archive."
  exit 1
fi

echo
echo "LGPL materials created for the exact FFmpeg pair in tools/."
echo "Archive: $ARCHIVE_PATH"
echo "SHA-256: $(sha_file "$ARCHIVE_PATH")"
echo "Build record: $SANITIZED_INFO"
echo "No executable was rebuilt or modified."
