# FFmpeg n9.1: исходный код и материалы для статической линковки

## Назначение

Каждая распространяемая пара ffmpeg.exe и ffprobe.exe должна сопровождаться отдельным source/relink-архивом, соответствующим именно этим бинарникам. Нельзя повторно использовать архив от предыдущей сборки только потому, что версия FFmpeg осталась n9.1: конфигурация, toolchain, zlib и сами EXE могут отличаться.

Имя Release asset остаётся постоянным:

Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst

Постоянная ссылка для документации:

https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/latest/download/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst

## Подготовка архива без пересборки FFmpeg

Скрипт tools/ffmpeg-build/package_lgpl_materials.sh использует уже существующее дерево исходников/сборки FFmpeg и уже собранные EXE. Он не запускает make, не меняет ffmpeg.exe или ffprobe.exe и не пересобирает Wrapper.

Перед запуском:

1. В каталоге исходников FFmpeg должны сохраниться результаты той сборки, из которой взяты бинарники: объектные файлы .o, статические библиотеки .a, сгенерированные заголовки и конфигурация.
2. Там же должны находиться ffmpeg.exe, ffprobe.exe, AW_FFmpeg_BUILD_INFO.txt и aw_ffmpeg_9_1.sh.
3. В каталоге tools/ проекта Wrapper должны лежать та же пара ffmpeg.exe/ffprobe.exe и tools/TOOLS_SHA256.txt с их действительными SHA-256.
4. В MSYS2 UCRT64 должны быть доступны zstd и pacman. Установите zstd командой pacman -S --needed zstd. Точный установленный пакет mingw-w64-ucrt-x86_64-zlib должен оставаться в кэше pacman.

Запуск из MSYS2 UCRT64 из корня исходников Wrapper:

    bash tools/ffmpeg-build/package_lgpl_materials.sh /путь/к/FFmpeg-9.1-build /путь/к/Aucdtect-Wrapper

Первый аргумент — существующий каталог исходников/сборки FFmpeg n9.1. Второй — корень репозитория Wrapper. Укажите реальные пути в формате MSYS2, например /c/src/project.

Скрипт проверяет точный FFmpeg commit, сравнивает хеши обоих EXE в каталоге сборки и tools/ с манифестом Wrapper, сверяет бинарные хеши с исходным AW_FFmpeg_BUILD_INFO.txt, сохраняет очищенную от имени компьютера запись provenance и создаёт:

- release-assets/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst;
- sidecar с SHA-256 самого архива;
- локальный sidecar с SHA-256 двух EXE, для которых был создан архив;
- tools/AW_FFmpeg_BUILD_INFO.txt — ту же build-specific запись, включаемую в portable ZIP.

Архив содержит снимок исходников FFmpeg, объектные файлы и статические библиотеки, сгенерированную конфигурацию, скрипт сборки, сведения о точном пакете zlib MSYS2, libz.a, заголовки, тексты лицензий и внутренний SHA-256-манифест. Готовые EXE/DLL в архив не включаются. Внутренний манифест позволяет отдельно проверить содержимое архива.

Если точный пакет zlib отсутствует в кэше pacman, скрипт завершится с ошибкой и сообщит, какой пакетный архив нужно вернуть в кэш. Не заменяйте его другой версией zlib: это уже другая сборочная зависимость.

## Включение в релиз

Архив и его .sha256 sidecar загружаются отдельными assets того же GitHub Release, где опубликован portable ZIP. Не помещайте архив внутрь portable ZIP и не коммитьте его в Git. Локальный .binary-sha256 sidecar служит для проверки соответствия пары FFmpeg/FFprobe при сборке и не требуется пользователю.

Полная и быстрая сборки portable-пакета требуют наличие:

- tools/AW_FFmpeg_BUILD_INFO.txt, совпадающего с FFmpeg/FFprobe в tools/;
- архива в release-assets/;
- корректного .sha256 sidecar архива;
- .binary-sha256 sidecar с хешами этой же пары EXE.

При несовпадении любого из этих материалов сборка останавливается до создания portable ZIP. Это предотвращает публикацию EXE с чужим или устаревшим source/relink-архивом.

## Состав и ограничения

Архив сохраняет исходный код и материалы для возможной статической перелинковки. Сам факт наличия исходников, объектных файлов и библиотек не доказывает успешную процедуру relink с изменённой библиотекой. До заявления о полном выполнении LGPL-2.1 §6 проверьте практическую процедуру перелинковки и все статически связанные внешние runtime-компоненты. Этот документ не является юридическим заключением.

Официальные материалы:
- https://ffmpeg.org/legal.html
- https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html
- https://www.gnu.org/licenses/gpl-faq.html#LGPLStaticVsDynamic
- https://zlib.net/zlib_license.html
