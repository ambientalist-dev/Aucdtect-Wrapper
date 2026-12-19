Aucdtect Wrapper - FFmpeg n9.1 minimal build
==============================================

Included files
--------------
aw_ffmpeg_9_1.sh
  Build script based on the supplied aw_ffmpeg_5.sh, adapted for the exact
  official FFmpeg n9.1 checkout created in ~/FFmpeg-9.1.

Source base
-----------
Official FFmpeg Git repository:
  https://git.ffmpeg.org/ffmpeg.git
Release tag:
  n9.1
Expected commit:
  74e4393595cf2b5857f0da925c4e0dd74ea306e5

The script verifies the exact commit and checks that the AC3 Float correction
is present before starting. It adds --extra-version=AW-minimal, so the custom
build is clearly labelled in `ffmpeg -version` / `ffprobe -version`.

Installation
------------
1. Place aw_ffmpeg_9_1.sh in the root of ~/FFmpeg-9.1, beside configure,
   libavcodec/, and the other FFmpeg source directories.

2. In MSYS2 UCRT64:

   cd ~/FFmpeg-9.1
   chmod +x aw_ffmpeg_9_1.sh
   ./aw_ffmpeg_9_1.sh

3. On success, the script creates:

   ffmpeg.exe
   ffprobe.exe
   AW_FFmpeg_BUILD_INFO.txt

AW_FFmpeg_BUILD_INFO.txt records the UTC build time, Git source identity,
compiler/tool versions, MSYS2 package versions, FFmpeg build configuration,
DLL imports and SHA-256 hashes of the resulting binaries and key source files.
Keep this file beside the EXEs when archiving or distributing the build.

VirusTotal / antivirus false-positive guidance
-----------------------------------------------
No build method can guarantee zero VirusTotal detections. VirusTotal aggregates
independent antivirus vendors; it does not create or directly remove their
verdicts. New, uncommon, self-built binaries can sometimes receive generic
or reputation-based detections even when they are built from legitimate source.

This build uses transparent provenance rather than evasion:
- official FFmpeg n9.1 source and a fixed Git commit;
- a visible AW-minimal version suffix;
- no UPX or other executable packer;
- no obfuscation or anti-analysis tricks;
- networking disabled and only file/pipe protocols enabled;
- static linking as requested for the standalone build;
- a build-info file and SHA-256 hashes for verification.

Do not add a packer, obfuscator, random section names, or other tricks intended
to influence antivirus heuristics. Such measures can make reputation worse and
reduce transparency. The AW-minimal suffix and build-info file help identify
where the binary came from; they do not force antivirus engines to trust it.

For public distribution, consider Authenticode signing FFmpeg and AW binaries
with a genuine certificate issued by a trusted CA. A self-signed certificate
is not an equivalent substitute, and signing still does not guarantee a clean
VirusTotal result.

If a vendor flags a binary:
1. Record the exact detection name, vendor, file SHA-256 and VirusTotal report.
2. Check whether the detection is generic/heuristic or a specific malware family.
3. Submit the file to the detecting vendor's false-positive channel with the
   source commit, build script, build-info file and intended purpose.
4. Reanalyse the same hash after the vendor updates its detection.

VirusTotal's standard submissions may be shared with its security community,
participating vendors and certain premium customers. Only upload the binary if
you are comfortable with that sharing. For false-positive handling, contacting
the detecting vendor directly is the essential step.

Примечание
----------
The existing n9.1-AW-minimal ffmpeg.exe and ffprobe.exe were built with this
script. It preserves the component list from the older aw_ffmpeg_5.sh while
targeting the newer FFmpeg n9.1 source commit.

The script starts with `make distclean`. Do not run it in the preserved
~/FFmpeg-9.1 source/build directory: it deletes generated build products,
object files and static archives before configuring a new build. The current
executables are retained unchanged; no rebuild is required for the source
materials archive.

The matching static-link source/relink archive is distributed separately as:
  Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst
SHA-256:
  51d112458f9099a69670cd34bbf1c7bcc08fcbcf0b5414fad385a6676a04608e

Архив уже опубликован отдельным asset релиза v0.7.5:
  https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/download/v0.7.5/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst
Не добавляйте архив размером около 65 MiB в Git и не помещайте его внутрь Portable ZIP/MSIX. Пакеты приложения содержат
тексты лицензий LGPL и zlib в каталоге `licenses/`.
