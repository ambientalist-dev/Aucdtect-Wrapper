# Third-party components and licenses

The Wrapper source code is licensed under GNU GPL-3.0-or-later. This license does not relicense independent executables or runtime components shipped with the Windows portable package.

## auCDtect

The Windows console utility by Oleg Berngardt and Alexander Djourik is described by its authors as freeware. The original executable is included unchanged as a separate component. Its SHA-256 is pinned in tools/TOOLS_SHA256.txt.

Official page: https://aucdtect.narod.ru/index-en.html

## TAK decoder

The package includes the original, unmodified Takc.exe from TAK 2.3.3 by Thomas Becker as a separate component. It is not part of the Wrapper's GPL code. Its SHA-256 is pinned in tools/TOOLS_SHA256.txt.

## FFmpeg and zlib

The minimal FFmpeg n9.1 build is statically linked and configured without the GPL, nonfree or version3 components. It uses zlib statically. The exact source commit, configure flags, toolchain, generated configuration and SHA-256 values for the distributed binaries are recorded in the build-specific AW_FFmpeg_BUILD_INFO.txt file.

The source-only repository contains the build recipe and license texts, but not the built FFmpeg executables or object files. A matching source/relink archive must be prepared from the same FFmpeg build tree as the two distributed executables. The packaging script verifies the binary hashes against tools/TOOLS_SHA256.txt and creates an archive-specific checksum and a binary-hash sidecar. A portable build is blocked when the build record or archive does not match the pinned FFmpeg pair.

The archive is published as a separate asset alongside the portable ZIP, not inside the ZIP and not in Git. Stable download URL for documentation:

https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/latest/download/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst

Each package containing the static FFmpeg binaries must also include the full LGPL-2.1 text and zlib license text under licenses/, together with ThirdPartyNotices.txt. The relink archive preserves source and build inputs; it is not proof that a modified-library relink has been tested end to end.

Official information: https://ffmpeg.org/legal.html
LGPL-2.1 text: https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html
GNU static-link guidance: https://www.gnu.org/licenses/gpl-faq.html#LGPLStaticVsDynamic
zlib license: https://zlib.net/zlib_license.html

## Python and .NET

Python package versions are read from the actual build environment when ThirdPartyNotices.txt is generated. Review licenses and dependency notices whenever requirements or packaged wheels change. The WPF launcher targets .NET Framework 4.7.2, a Microsoft runtime component that retains its own terms.
