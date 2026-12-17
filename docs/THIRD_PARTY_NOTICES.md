# Third-party components and license boundaries

The accompanying `THIRD_PARTY_NOTICES.txt` is the component notice for the current 0.7.4 portable build. Verify the component versions and hashes against the exact release package before publishing a new build.

## First-party code

The code authored for Aucdtect Wrapper in this repository is licensed under GNU GPL-3.0-or-later. The full license is in the repository-root `LICENSE` file.

## External command-line programs

### FFmpeg / FFprobe

- The Wrapper starts `ffmpeg.exe` and `ffprobe.exe` as separate processes; AW does not link to FFmpeg libraries. The GPL license of the Wrapper does not relicense these independent executables.
- The custom FFmpeg n9.1 build recipe records commit `74e4393595cf2b5857f0da925c4e0dd74ea306e5` and configure flags without `--enable-gpl`, `--enable-nonfree`, or `--enable-version3`. Its build record identifies FFmpeg as LGPL-2.1-or-later and zlib as statically linked.
- The executable binaries are not included in this repository. The build recipe and provenance are in `tools/ffmpeg-build/`.
- **Important for later binary releases:** this particular FFmpeg build uses `--enable-static --disable-shared`. Do not assume that providing only the FFmpeg source archive and configure line closes every LGPL obligation. Review LGPL-2.1 section 6 for the exact executable distribution and provide the complete corresponding source plus the object/relink materials or another compliant method required for a recipient to replace the linked library and rebuild. The GNU LGPL FAQ explains the static-link relinking rule. The current source repository does not distribute these binaries, so no FFmpeg executable is included here.
- Include the LGPL-2.1 license text and the relevant zlib notice in any release that actually redistributes these binaries. Retain the exact source revision and build environment; a generic FFmpeg source link is not enough.
- Official information: <https://ffmpeg.org/legal.html>; LGPL text: <https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html>; GNU static-link guidance: <https://www.gnu.org/licenses/gpl-faq.html#LGPLStaticVsDynamic>.

### auCDtect

- `auCDtect.exe` is the Windows x86 console utility by Oleg Berngardt and Alexander Djourik; the authors describe this console version as freeware on their official page.
- The portable build includes the supplied executable unchanged as a separate third-party component. It is not part of the Wrapper's own code and is not relicensed under the Wrapper's GPL license. Copyright remains with the auCDtect authors.
- Official author/download page: https://aucdtect.narod.ru/index-en.html
- The source repository keeps the download link and SHA-256 only; the executable is supplied in the one-click build bundle and copied into the generated portable package.

### Takc.exe

- Component: original `Takc.exe` from TAK 2.3.3, used only as an optional decoder for TAK variants that the bundled FFmpeg cannot decode.
- Author: Thomas Becker. The binary is included unchanged and remains a separate third-party component; it is not relicensed under the Wrapper's GPL-3.0-or-later license.
- Written permission: Thomas Becker granted permission via Hydrogenaudio private message on 2026-12-12 to redistribute the original, unmodified `Takc.exe` separately as described in the request for the free Aucdtect Wrapper application, including its free Microsoft Store distribution. The request was sent on 2026-12-05 and specified the TAK 2.3.3 executable only, with author credit and a link to the TAK website.
- SHA-256 of the approved original binary: `a78a96a6fb7c0a83dfa6d2ed9156f11a51a5f1deed97187c18b24def82dbc195`. The build scripts and Store staging gate reject any different file.
- The executable is supplied locally in `tools/Takc.exe`, is copied unchanged to the portable and MSIX packages, and is not committed to the source repository.
- Official TAK website: <https://www.thbeck.de/Tak/Tak.html>.

The permission is for the specific use described to the author; it does not change the license of TAK as a whole or grant permission to redistribute the rest of the TAK archive separately. Keep the original permission message with the project's release/legal records.

## Python and native runtime dependencies

The build currently uses the following direct dependencies. Exact wheel versions and all license files must be captured from the environment used for each frozen release:

| Component | Purpose | License / notice |
|---|---|---|
| CPython | Runtime | Python Software Foundation License |
| NumPy | Numeric processing | BSD-3-Clause |
| SoundFile | Audio I/O | BSD-3-Clause; it uses libsndfile, which is LGPL-2.1-or-later |
| Matplotlib | Spectrograms and plots | Matplotlib license; bundled font licenses must also be retained |
| Pillow | Image processing | HPND / MIT-CMU notices, depending on component |
| wcwidth 0.9.5 | Terminal/report display width | MIT |
| pyoxipng 9.1.1 (optional) | PNG optimization | Check and include the exact installed distribution's license notice |
| PyInstaller | Frozen executable | GPL-2.0-or-later with the PyInstaller bootloader exception; include the exact version's notice and exception |
| .NET Framework 4.7.2 | WPF runtime | Microsoft runtime; not part of this source repository |

When preparing a frozen release, copy the license files from the exact installed packages (for example, their `dist-info` license directories) into the release's `ThirdPartyNotices.txt` or a `licenses/` directory. Do not rely on this inventory as a substitute for checking the versions actually bundled.

## Fonts

Optional GNU Unifont is not required for normal operation. If a copy is included in a release, include the license for that exact font file (typically SIL Open Font License 1.1 for current Unifont OpenType releases, but verify the downloaded file).


