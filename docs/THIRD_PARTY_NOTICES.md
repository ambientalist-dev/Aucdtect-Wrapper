# Third-party components and license boundaries

The accompanying `THIRD_PARTY_NOTICES.txt` is prepared for inclusion in the Aucdtect Wrapper 0.7.5 portable package. Before distributing it in a Portable ZIP or MSIX, verify component versions, licenses and hashes against the exact package contents.

## First-party code

The code authored for Aucdtect Wrapper in this repository is licensed under GNU GPL-3.0-or-later. The full license is in the repository-root `LICENSE` file.

## External command-line programs

### FFmpeg / FFprobe

- The Wrapper starts `ffmpeg.exe` and `ffprobe.exe` as separate processes; AW does not link to FFmpeg libraries. The GPL license of the Wrapper does not relicense these independent executables.
- The custom FFmpeg n9.1 build recipe records commit `74e4393595cf2b5857f0da925c4e0dd74ea306e5` and configure flags without `--enable-gpl`, `--enable-nonfree`, or `--enable-version3`. Its build record identifies FFmpeg as LGPL-2.1-or-later and zlib as statically linked.
- The executable binaries are not included in this source-only Git repository. The build recipe, provenance record and LGPL/zlib license texts are tracked under `tools/ffmpeg-build/`.
- **Static FFmpeg redistribution:** this build uses `--enable-static --disable-shared`. The matching source/relink archive has been prepared as `Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst` (SHA-256: `a82e126b135ead7ca6691e98fa499b39564012f3c53e6363fb95b2b11361882d`). It contains the FFmpeg source snapshot at commit `74e4393595cf2b5857f0da925c4e0dd74ea306e5`, the saved 557 `.o` files, six FFmpeg `.a` archives, generated configuration/logs, the build script, zlib 1.4 source and MSYS2 1.4-2 build materials, and internal checksums. All 11,935 entries in its checksum manifest were verified. The archive does not contain the distributed EXEs; their hashes are recorded inside it.
- The source/relink archive is intentionally kept out of Git because it is about 44 MiB. It is published as a separate asset in the [v0.7.5 GitHub Release](https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/tag/v0.7.5), alongside the portable ZIP. [Download the archive](https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/download/v0.7.5/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst). Its exact asset name and SHA-256 are recorded in `tools/ffmpeg-build/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst.sha256`. Keep the matching source/relink materials available with any future binary package that redistributes this same FFmpeg build.
- Every package that contains the static FFmpeg binaries must also include the full `COPYING.LGPLv2.1` text and the zlib license text under `licenses/`, together with `ThirdPartyNotices.txt`. The portable and MSIX build scripts now copy/check these files.
- This is a technical preservation package, not proof that a modified-library relink has been tested. Before declaring LGPL-2.1 §6 compliance, verify the exact relinking procedure and review any additional static toolchain/runtime components used by the final executables. A generic FFmpeg source link is not enough.
- Official information: <https://ffmpeg.org/legal.html>; LGPL text: <https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html>; GNU static-link guidance: <https://www.gnu.org/licenses/gpl-faq.html#LGPLStaticVsDynamic>.

### auCDtect

- `auCDtect.exe` is the Windows x86 console utility by Oleg Berngardt and Alexander Djourik; the authors describe this console version as freeware on their official page.
- The portable and MSIX packages include the supplied executable unchanged as a separate third-party component. It is not part of the Wrapper's own code and is not relicensed under the Wrapper's GPL license. Copyright remains with the auCDtect authors.
- Official author/download page: https://aucdtect.narod.ru/index-en.html
- The source repository keeps the download link and SHA-256 only; `auCDtect.exe` must be supplied under `tools/` and is copied unchanged into the generated portable and MSIX packages.

### Takc.exe

- Component: original, unmodified `Takc.exe` from TAK 2.3.3, used as a fallback decoder for TAK variants that the bundled FFmpeg cannot decode.
- Author: Thomas Becker. The binary is included unchanged as a separate third-party component and is not part of the Wrapper's GPL-3.0-or-later code.
- SHA-256 of the original binary: `a78a96a6fb7c0a83dfa6d2ed9156f11a51a5f1deed97187c18b24def82dbc195`. The build scripts and Store staging gate reject any different file.
- The executable is supplied locally in `tools/Takc.exe`, copied unchanged to the portable and MSIX packages, and not committed to the source repository.
- TAK reference: [Hydrogenaudio Knowledgebase](https://wiki.hydrogenaudio.org/index.php?title=Tak). This is a community reference, not the author's official website.

## Python and native runtime dependencies

The build currently uses the following direct dependencies. Exact wheel versions and all license files must be captured from the environment used for each frozen release. `requirements.txt` pins `wcwidth` but leaves NumPy, SoundFile, Matplotlib and Pillow unpinned, so a later full build can install different versions from those recorded in the accompanying 0.7.5 notice:

| Component | Purpose | License / notice |
|---|---|---|
| CPython | Runtime | Python Software Foundation License |
| NumPy | Numeric processing | BSD-3-Clause |
| SoundFile | Audio I/O | BSD-3-Clause; it uses libsndfile, which is LGPL-2.1-or-later |
| Matplotlib | Spectrograms and plots | Matplotlib license; bundled font licenses must also be retained |
| Pillow | Image processing | HPND / MIT-CMU notices, depending on component |
| wcwidth 0.9.5 | Terminal/report display width | MIT |
| pyoxipng 9.1.1 (optional) | PNG optimization | MIT for the Python package; review the exact wheel's bundled Rust dependency notices separately |
| PyInstaller | Frozen executable | GPL-2.0-or-later with the PyInstaller bootloader exception; include the exact version's notice and exception |
| .NET Framework 4.7.2 | WPF runtime | Microsoft runtime; not part of this source repository |

When preparing a frozen release, copy the license files from the exact installed packages (for example, their `dist-info` license directories) into the release's `ThirdPartyNotices.txt` or a `licenses/` directory. Do not rely on this inventory as a substitute for checking the versions actually bundled.

## Fonts

Optional GNU Unifont is not required for normal operation. If a copy is included in a release, include the license for that exact font file (typically SIL Open Font License 1.1 for current Unifont OpenType releases, but verify the downloaded file).


