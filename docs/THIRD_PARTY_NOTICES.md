# Third-party components and licenses

The Wrapper source code is licensed under GNU GPL-3.0-or-later. This license does not relicense independent executables or runtime components shipped with the Windows portable package.

## auCDtect

The Windows console utility by Oleg Berngardt and Alexander Djourik is described by its authors as freeware. The original executable is included unchanged as a separate component. Its SHA-256 is pinned in tools/TOOLS_SHA256.txt.

Official page: https://aucdtect.narod.ru/index-en.html

## TAK decoder

The package includes the original, unmodified Takc.exe from TAK 2.3.3 by Thomas Becker as a separate component. It is not part of the Wrapper's GPL code. Its SHA-256 is pinned in tools/TOOLS_SHA256.txt.

## FFmpeg and zlib

The Wrapper uses a pinned FFmpeg n9.1-AW-minimal pair. The exact commit, configure options, toolchain, package inputs, DLL imports and binary SHA-256 values are recorded in tools/ffmpeg-build/AW_FFmpeg_BUILD_INFO.txt and tools/ffmpeg-build/DISTRIBUTED_BINARY_SHA256.txt.

The matching LGPL source/relink archive is tied to that FFmpeg pair, not to an Aucdtect Wrapper version. It is prepared once and reused with subsequent Wrapper releases while the two executable hashes remain unchanged. Its SHA-256 is pinned in tools/ffmpeg-build/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst.sha256. The archive includes the FFmpeg source/build snapshot, object files, static archives, generated configuration, zlib source and static relink inputs, licenses, provenance and an internal SHA-256 manifest. It does not include the executable files.

The archive is published as a separate GitHub Release asset alongside each portable package that redistributes this same FFmpeg pair. Stable download URL:

https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/latest/download/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst

Each portable package includes the full LGPL-2.1 and zlib license texts under licenses/, together with ThirdPartyNotices.txt and the build-specific FFmpeg record. The archive preserves source and relink inputs; a modified-library relink has not been tested end to end.

Official information: https://ffmpeg.org/legal.html
LGPL-2.1 text: https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html
GNU static-link guidance: https://www.gnu.org/licenses/gpl-faq.html#LGPLStaticVsDynamic
zlib license: https://zlib.net/zlib_license.html

## Python and .NET

Python package versions are read from the actual build environment when ThirdPartyNotices.txt is generated. Review licenses and dependency notices whenever requirements or packaged wheels change. The WPF launcher targets .NET Framework 4.7.2, a Microsoft runtime component that retains its own terms.
