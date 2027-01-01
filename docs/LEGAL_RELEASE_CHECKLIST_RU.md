# Юридический чек-лист перед публичным релизом

## 1. Лицензия Wrapper

Собственный код проекта опубликован под GNU GPL-3.0-or-later.

- GPL разрешает коммерческое использование и продажу копий.
- При распространении изменённой производной версии под GPL получатели сохраняют права GPL и должны получить соответствующие исходники.
- Запрет коммерческого использования нельзя добавлять к GPL: условие NonCommercial несовместимо с open-source.
- Полный текст находится в LICENSE; лаунчер показывает уведомление в More → Info.

## 2. auCDtect

Официальная страница авторов называет Windows-консольную версию auCDtect freeware. Утилита Oleg Berngardt и Alexander Djourik включается без изменений как отдельный сторонний компонент; она не становится частью GPL-кода Wrapper. Её SHA-256 закреплён в tools/TOOLS_SHA256.txt.

Официальная страница: https://aucdtect.narod.ru/index-en.html

## 3. FFmpeg / FFprobe

Для используемой минимальной статической сборки FFmpeg n9.1 сохраняются точный исходный commit, параметры configure, build script, версии toolchain и SHA-256 фактических ffmpeg.exe/ffprobe.exe в build-specific файле AW_FFmpeg_BUILD_INFO.txt. При сборке портативного пакета этот файл помещается в tools/ и включается в SHA256SUMS.txt.

Поскольку включена статическая линковка (--enable-static --disable-shared), для распространения бинарников требуется корректно подготовленный matching набор исходников/relink-материалов и соответствующие уведомления LGPL/zlib. Набор создаётся скриптом tools/ffmpeg-build/package_lgpl_materials.sh из того же дерева сборки, что и распространяемая пара EXE. Скрипт не пересобирает бинарники; он проверяет оба SHA-256 против tools/TOOLS_SHA256.txt и записывает их в provenance архива.

Архив включает FFmpeg source/build tree, сгенерированную конфигурацию, объектные файлы, статические архивы, точный пакет MSYS2 zlib, статическую libz.a, заголовки, лицензии и внутренний SHA-256-манифест. Сам архив не содержит ffmpeg.exe и ffprobe.exe: их хеши находятся в provenance/DISTRIBUTED_BINARY_SHA256.txt внутри архива. Внешняя контрольная сумма архива и sidecar бинарных хешей создаются при упаковке.

Архив публикуется отдельным asset того же GitHub Release, что и portable ZIP. Постоянная ссылка:
https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/latest/download/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst

В portable-пакет включаются:
- licenses/FFmpeg-COPYING.LGPLv2.1.txt;
- licenses/zlib-LICENSE.txt;
- ThirdPartyNotices.txt;
- tools/AW_FFmpeg_BUILD_INFO.txt.

Наличие архива само по себе не доказывает успешный relink с изменённой библиотекой. До заявления о полном выполнении LGPL-2.1 §6 проверьте точную процедуру relink и все внешние статически связанные компоненты. Ссылка на иной или более новый исходный код не заменяет matching build materials. Этот чек-лист не является юридическим заключением.

Официальные сведения:
https://ffmpeg.org/legal.html
LGPL-2.1: https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html
Пояснение FSF о static linking: https://www.gnu.org/licenses/gpl-faq.html#LGPLStaticVsDynamic

## 4. Takc.exe

В поставку включается оригинальный, неизменённый Takc.exe из TAK 2.3.3 как отдельный сторонний компонент. Он не является частью исходного кода Wrapper и не распространяется под GPL Wrapper. Его SHA-256 закреплён в tools/TOOLS_SHA256.txt. Сведения о компоненте и условиях следует сверять с документацией автора.

## 5. Python и системные компоненты

В portable-пакете используется CPython 3.13 x64 и фактические зависимости из release venv. Build script считывает версии Python, NumPy, SoundFile/libsndfile, Matplotlib, Pillow, wcwidth, pyoxipng и PyInstaller непосредственно из установленного окружения и подставляет их в ThirdPartyNotices.txt. Поэтому версии в уведомлении не требуется вручную переносить в документацию при каждом выпуске.

При изменении requirements или состава wheel-пакетов всё равно проверяйте лицензии и bundled dependency notices. В частности, отдельно учитывайте лицензии libsndfile, Rust-зависимостей pyoxipng и PyInstaller Bootloader Exception. .NET Framework 4.7.2 — системный компонент Microsoft со своими условиями.

## 6. Содержимое каждого portable ZIP

Перед публикацией проверьте наличие:

- LICENSE;
- заполненного ThirdPartyNotices.txt для точных версий и бинарников этой сборки;
- licenses/FFmpeg-COPYING.LGPLv2.1.txt и licenses/zlib-LICENSE.txt;
- tools/AW_FFmpeg_BUILD_INFO.txt, совпадающего с текущими ffmpeg.exe/ffprobe.exe;
- SHA256SUMS.txt со всеми основными EXE, внешними EXE, build record и текстами лицензий.

Отдельным asset того же GitHub Release загрузите matching Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst и его .sha256 sidecar. До запуска Build-Release.cmd скрипт должен успешно проверить этот архив в локальной папке release-assets/.

## 7. Перед публикацией

1. Установите номер только в aw_version.py. Не меняйте вручную версию в csproj, ресурсах AW.exe, отчётах, имени ZIP или ThirdPartyNotices.
2. Добавьте release notes в CHANGELOG.md и переместите готовый список изменений из Unreleased в заголовок новой версии с датой публикации.
3. Сформируйте matching provenance и LGPL-архив из фактической пары FFmpeg/FFprobe, как описано в docs/FFMPEG_LGPL_MATERIALS_RU.md.
4. Запустите полную Build-Release.cmd. Она должна проверить все SHA-256, исходники, тесты, сборку WPF и AW.exe и только затем создать portable ZIP.
5. Выполните ручной чек-лист docs/WINDOWS_TEST_CHECKLIST_RU.md на получившемся пакете.
6. Проверьте SHA-256 ZIP sidecar и SHA256SUMS.txt.
7. Загрузите в один GitHub Release portable ZIP, его .sha256 sidecar, matching LGPL-архив и его .sha256 sidecar. Не публикуйте portable ZIP, если build script остановился на проверке provenance/relink-архива.
8. Сохраните архив и build record именно от бинарников, вошедших в опубликованный пакет. Не заменяйте их результатом CI-сборки с другими хешами.
