# Подготовка и публикация релиза Aucdtect Wrapper

Это единая инструкция для повторяемого выпуска. Номер версии приложения задаётся только в aw_version.py. Сборочные сценарии сами формируют версии EXE и WPF, имя release-папки, имя portable ZIP, BUILD-INFO.txt и ThirdPartyNotices.txt. Постоянные README и инструкции не должны требовать изменения только из-за нового номера версии.

## 1. Подготовка версии

1. Измените только VERSION в aw_version.py.
2. Подготовьте список изменений в CHANGELOG.md. Перед публикацией перенесите готовые записи из Unreleased в заголовок новой версии и укажите фактическую дату выпуска.
3. Проверьте GitHub Actions на коммите, который будет собран.
4. Не прописывайте номер версии вручную в csproj, ресурсах AW.exe, README, имени ZIP или ThirdPartyNotices.

## 2. Matching FFmpeg provenance и LGPL-архив

Для каждой распространяемой пары ffmpeg.exe/ffprobe.exe требуется отдельный matching source/relink архив. Не используйте архив от предыдущей сборки, даже если upstream-версия FFmpeg осталась n9.1.

В tools/ проекта должны находиться четыре EXE: ffmpeg.exe, ffprobe.exe, auCDtect.exe и Takc.exe. Все четыре SHA-256 должны совпадать с tools/TOOLS_SHA256.txt. Оригинальные auCDtect.exe и Takc.exe можно получить из официальных источников или опубликованного portable-пакета.

В существующем каталоге исходников/сборки FFmpeg должны сохраниться объектные файлы .o, статические библиотеки .a, сгенерированные заголовки и конфигурация, а также те самые ffmpeg.exe/ffprobe.exe, AW_FFmpeg_BUILD_INFO.txt и aw_ffmpeg_9_1.sh. В MSYS2 UCRT64 должны быть доступны zstd и pacman. Точный установленный пакет mingw-w64-ucrt-x86_64-zlib должен оставаться в кэше pacman.

Запустите из MSYS2 UCRT64, указав реальные пути:

    bash tools/ffmpeg-build/package_lgpl_materials.sh /путь/к/FFmpeg-9.1-build /путь/к/Aucdtect-Wrapper

Скрипт сверит commit и SHA-256 пары в каталоге FFmpeg и tools/ с tools/TOOLS_SHA256.txt, проверит build record, обезличит строку Host, создаст tools/AW_FFmpeg_BUILD_INFO.txt и соберёт архив с FFmpeg source/build tree, объектными файлами, статическими библиотеками, конфигурацией и точными zlib relink-материалами. Он не запускает make, не пересобирает и не меняет EXE.

Результаты появляются в release-assets/:
- Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst;
- .sha256 sidecar архива;
- .binary-sha256 sidecar с хешами соответствующей пары EXE.

Последний sidecar нужен только локальной сборке и не загружается в GitHub Release. Если дерево сборки или точный архив zlib в кэше pacman отсутствуют, скрипт остановится. Подменять зависимости другой версией нельзя.

## 3. Полная сборка

Запустите Build-Release.cmd из корня репозитория в Windows PowerShell. Перед созданием ZIP сценарий проверит все четыре EXE, FFmpeg build record, LGPL-архив и оба sidecar. Затем он установит зависимости, проверит Python 3.13 x64, исходники WPF, выполнит compile/pyflakes/import и все регрессионные тесты, соберёт AW.exe и лаунчер.

Версии Python, NumPy, SoundFile/libsndfile, Matplotlib, Pillow, wcwidth, pyoxipng и PyInstaller считываются непосредственно из venv. SHA-256 FFmpeg/FFprobe и LGPL-архива берутся из проверенных build record и sidecar. Эти поля автоматически попадают в BUILD-INFO.txt и ThirdPartyNotices.txt. Ручная актуализация этих значений не нужна.

Если provenance или matching LGPL-архив отсутствуют или не совпадают с бинарниками, полная сборка остановится до создания portable ZIP. Не отключайте эту проверку.

Build-Quick-Release.cmd предназначен только для повторной сборки в уже проверенном окружении: он не устанавливает зависимости и не запускает полный набор тестов. Он также проверяет соответствие FFmpeg provenance и LGPL-архива. Для первого выпуска новой версии используйте полную сборку.

## 4. Ручная проверка

Выполните docs/WINDOWS_TEST_CHECKLIST_RU.md на готовом portable-пакете. Проверьте запуск после распаковки, обе темы Integrity check, FLAC MD5 match/mismatch, Float и integer WavPack, отчёты, спектрограммы и Frequency Analysis.

Проверьте SHA-256 ZIP sidecar и внутренний SHA256SUMS.txt. Проведите антивирусную проверку и сохраняйте результаты только для тех хешей, которые войдут в публикацию. После пересборки прежний результат VirusTotal относится к старому хешу.

## 5. Публикация GitHub Release

Загрузите в один Release:
1. Aucdtect-Wrapper-<версия>-win-x64-portable.zip;
2. соответствующий .zip.sha256;
3. Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst;
4. соответствующий .tar.zst.sha256.

Не загружайте локальный .binary-sha256 sidecar. Не изменяйте старые Release assets при подготовке новой версии. Стабильная ссылка на matching LGPL-архив использует releases/latest/download и не требует изменения в документации при каждом выпуске.

## 6. Что не нужно актуализировать вручную

При обычном выпуске не нужно менять номера версий в AWLauncher.csproj, Directory.Build.props, метаданных AW.exe, README, имени ZIP, BUILD-INFO.txt или ThirdPartyNotices.txt. Исторические записи CHANGELOG.md обновляются вручную, как и release notes.

Постоянные документы меняются только при изменении поведения программы, требований, процедуры сборки, лицензий или состава сторонних компонентов.
