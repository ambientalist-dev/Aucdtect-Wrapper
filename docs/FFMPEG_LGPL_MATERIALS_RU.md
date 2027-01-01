# FFmpeg n9.1: provenance и LGPL source/relink archive

## Текущая пара FFmpeg

Wrapper использует отдельные ffmpeg.exe и ffprobe.exe. Их лицензия и исходные материалы не зависят от версии Aucdtect Wrapper.

Закреплённая пара FFmpeg n9.1-AW-minimal x64:

- ffmpeg.exe: SHA-256 3a5ba892c754df9e64771cbb92b49c47f453019d6798e14af0aac3eb68b3a518;
- ffprobe.exe: SHA-256 df0b43068003e83b9ae8d3b93343540fcb423dfdc4eb6435312de82445de3fc4;
- исходный commit FFmpeg: 74e4393595cf2b5857f0da925c4e0dd74ea306e5;
- сборка включает encoder pcm_s32le и muxer pcm_s32le (s32le).

Build record находится в tools/ffmpeg-build/AW_FFmpeg_BUILD_INFO.txt. Манифест пары — tools/ffmpeg-build/DISTRIBUTED_BINARY_SHA256.txt. SHA-256 соответствующего source/relink-архива хранится в tools/ffmpeg-build/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst.sha256.

## Уже подготовленный архив

Matching архив уже создан и очищен от локальных имён компьютера, пользовательских каталогов, OneDrive-путей, локального UID и DWARF/debug-секций из копий объектных файлов и статических библиотек.

- Файл: Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst;
- размер: 24 413 344 байта;
- SHA-256: eabb706f70b5c1b61bde7d52b6f50ff24e09d1ed5d41552c70f172794640408d;
- внутренний SHA256-манифест: 12 504 записи, проверены без ошибок;
- FFmpeg object files: 557;
- FFmpeg static archives: 6;
- готовые EXE/DLL в архив не включены.

Внутри находятся полный FFmpeg source snapshot, сгенерированная конфигурация, relink inputs, статическая libz.a, исходники и пакет MSYS2 zlib 1.4-2, заголовки, лицензии, provenance и инструкции. Файл provenance/DISTRIBUTED_BINARY_SHA256.txt указывает точные EXE, к которым относится архив.

## Как использовать при выпуске Wrapper

Этот архив не нужно создавать заново для каждой версии Aucdtect Wrapper. Он повторно используется, пока SHA-256 ffmpeg.exe и ffprobe.exe остаются теми же.

Для локальной полной сборки положите архив в release-assets/ корня репозитория. Отдельные .binary-sha256 или новый build-info из MSYS2 не требуются: актуальные build record, бинарный манифест и checksum sidecar уже закреплены в tools/ffmpeg-build/. Сценарий сборки сверяет реальную пару EXE и SHA-256 архива перед созданием portable ZIP.

В GitHub Release архив загружается отдельным asset рядом с portable ZIP. Его постоянная ссылка:

https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/latest/download/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst

## Когда нужен новый архив

Только при замене ffmpeg.exe или ffprobe.exe, изменении их конфигурации, toolchain или статических библиотек. Тогда создаётся новый matching archive, проверяются приватные данные и внутренние SHA-256, после чего синхронно обновляются TOOLS_SHA256.txt, build record, бинарный манифест и archive checksum. Обычное обновление версии Wrapper этого не требует.

## Лицензирование и ограничения

Конфигурация FFmpeg использует статическую линковку и zlib. LGPL-2.1-or-later и zlib license texts входят в portable-пакет. Архив сохраняет исходники и relink inputs, но сам по себе не доказывает end-to-end проверку перелинковки с изменённой библиотекой. До юридического заявления о полном выполнении LGPL-2.1 §6 нужно отдельно проверить процедуру relink и все статически связанные runtime-компоненты.

Официальные материалы:
- https://ffmpeg.org/legal.html
- https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html
- https://www.gnu.org/licenses/gpl-faq.html#LGPLStaticVsDynamic
- https://zlib.net/zlib_license.html
