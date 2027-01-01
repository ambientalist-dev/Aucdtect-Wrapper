# Подготовка и публикация релиза Aucdtect Wrapper

Цель этой инструкции — чтобы при обычном обновлении Wrapper не приходилось править номера версий, даты, хеши и ссылки в нескольких файлах.

## Для каждой новой версии Wrapper

1. Измените только VERSION в aw_version.py.
2. Перенесите готовые пункты из Unreleased в новый раздел CHANGELOG.md, например ## X.Y.Z. Даты в заголовках changelog не используются.
3. Убедитесь, что GitHub Actions прошёл на нужном коммите.
4. Запустите Build-Release.cmd.
5. Проверьте готовый portable ZIP по docs/WINDOWS_TEST_CHECKLIST_RU.md.
6. Опубликуйте ZIP и его .sha256 sidecar в GitHub Release.

Номер версии автоматически используется в AW.exe, WPF-лаунчере, отчётах, имени release-папки, portable ZIP, BUILD-INFO.txt и ThirdPartyNotices.txt. Не меняйте эти значения вручную в других файлах.

Год авторского уведомления отображается только в информации «О приложении» внутри лаунчера. Он не является частью номера версии или заголовка changelog и не меняется при каждом выпуске.

## FFmpeg и LGPL-архив: один раз на пару бинарников

Matching LGPL-архив относится к конкретной паре ffmpeg.exe/ffprobe.exe, а не к версии Aucdtect Wrapper. Текущая пара не меняется при обычном выпуске Wrapper, поэтому уже подготовленный архив повторно используется во всех следующих версиях. Пересобирать FFmpeg, очищать архив от приватных данных и пересчитывать его при каждом выпуске Wrapper не нужно.

Для текущей пары закреплены:

- ffmpeg.exe: 3a5ba892c754df9e64771cbb92b49c47f453019d6798e14af0aac3eb68b3a518;
- ffprobe.exe: df0b43068003e83b9ae8d3b93343540fcb423dfdc4eb6435312de82445de3fc4;
- LGPL-архив: Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst;
- SHA-256 архива закреплён в tools/ffmpeg-build/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst.sha256.

В source ZIP сам архив не включается: он хранится отдельно от Git. Перед полной сборкой положите его в release-assets/ в корне проекта. Контрольная сумма и манифест бинарников уже находятся в репозитории; дополнительные sidecar-файлы рядом с архивом не нужны. Build-Release проверит файл и остановится, если он отсутствует, повреждён или не соответствует закреплённой паре FFmpeg/FFprobe.

После публикации LGPL-архив загружается отдельным asset того же GitHub Release, что и portable ZIP. Для следующих выпусков Wrapper с неизменной парой FFmpeg можно повторно прикладывать тот же архив. Постоянная ссылка для документации:

https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/latest/download/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst

### Когда нужно обновлять FFmpeg-материалы

Только когда заменяется ffmpeg.exe или ffprobe.exe:

1. Соберите и проверьте новую пару.
2. Обновите хеши в tools/TOOLS_SHA256.txt.
3. Вместе с бинарниками обновите tools/ffmpeg-build/AW_FFmpeg_BUILD_INFO.txt, DISTRIBUTED_BINARY_SHA256.txt, SHA-256 sidecar архива и сам matching LGPL-архив.
4. Проверьте содержимое нового архива и приватные данные до публикации.

Эти изменения относятся к обновлению FFmpeg, а не к обычной смене версии Wrapper.

## Сборка и публикация

Полная сборка проверяет хеши четырёх внешних EXE, наличие FFmpeg encoder/muxer для MD5 FLAC, build record и matching LGPL-архив. Затем она проверяет исходники, зависимости, WPF и AW.exe, запускает регрессионные тесты и создаёт portable ZIP с SHA256SUMS.txt.

Версии Python, NumPy, SoundFile/libsndfile, Matplotlib, Pillow, wcwidth, pyoxipng и PyInstaller считываются из фактического .venv_final. BUILD-INFO.txt и ThirdPartyNotices.txt формируются автоматически. Их не нужно редактировать вручную.

Build-Quick-Release.cmd предназначен только для повторной сборки уже проверенного окружения. Он не заменяет полную проверку новой версии.

В один GitHub Release загрузите:
- Aucdtect-Wrapper-<версия>-win-x64-portable.zip и его .sha256;
- Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst и его .sha256.

Не меняйте старые Release assets и не редактируйте постоянную документацию только из-за нового номера версии.
