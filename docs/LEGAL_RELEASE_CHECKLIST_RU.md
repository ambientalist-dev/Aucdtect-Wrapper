# Юридический чек-лист перед публичным релизом

## 1. Лицензия Wrapper

Собственный код проекта распространяется под GNU GPL-3.0-or-later. Полный текст находится в LICENSE, лаунчер показывает уведомление в More → Info.

- GPL разрешает коммерческое использование и продажу копий.
- При распространении изменённой производной версии под GPL получатели должны получить соответствующие исходники.
- Запрет коммерческого использования нельзя добавлять к GPL.

## 2. auCDtect и Takc

Оригинальный auCDtect.exe авторов Oleg Berngardt и Alexander Djourik включается без изменений как отдельная freeware-утилита согласно описанию на официальной странице. Оригинальный Takc.exe из TAK 2.3.3 также включается без изменений как отдельный сторонний компонент. Их SHA-256 закреплены в tools/TOOLS_SHA256.txt.

Официальная страница auCDtect: https://aucdtect.narod.ru/index-en.html

## 3. FFmpeg / FFprobe и LGPL

В portable-пакет включается закреплённая статическая пара FFmpeg n9.1-AW-minimal. Её commit, конфигурация, toolchain, build record и SHA-256 сохранены в tools/ffmpeg-build/. Matching source/relink archive уже создан, очищен от приватных данных и проверен по внутреннему SHA256-манифесту. Он относится к конкретной паре EXE, а не к номеру версии Wrapper.

Для обычных выпусков Wrapper этот же LGPL-архив переиспользуется. Пересоздавать его для каждой новой версии Wrapper не требуется, если хеши FFmpeg/FFprobe не меняются. Перед полной сборкой архив должен быть доступен локально в release-assets/; сценарий проверяет его SHA-256 по закреплённому sidecar и сверяет бинарники с build record.

Архив публикуется отдельным asset того же GitHub Release, что и portable ZIP. Постоянная ссылка:
https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/latest/download/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst

В portable-пакет включаются:
- licenses/FFmpeg-COPYING.LGPLv2.1.txt;
- licenses/zlib-LICENSE.txt;
- ThirdPartyNotices.txt;
- tools/AW_FFmpeg_BUILD_INFO.txt.

Архив сохраняет source/relink inputs, но не подтверждает end-to-end перелинковку с изменённой библиотекой. До заявления о полном выполнении LGPL-2.1 §6 необходимо проверить практическую процедуру relink и все статически связанные runtime-компоненты. Этот чек-лист не является юридическим заключением.

Официальные сведения:
https://ffmpeg.org/legal.html
LGPL-2.1: https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html
Пояснение FSF о static linking: https://www.gnu.org/licenses/gpl-faq.html#LGPLStaticVsDynamic

## 4. Python и .NET

Версии CPython, NumPy, SoundFile/libsndfile, Matplotlib, Pillow, wcwidth, pyoxipng и PyInstaller считываются из фактического build environment при формировании ThirdPartyNotices.txt. При изменении requirements.txt или состава wheel-пакетов проверьте их лицензии и bundled dependency notices. .NET Framework 4.7.2 — системный компонент Microsoft со своими условиями.

## 5. Содержимое portable ZIP

Перед публикацией проверьте наличие:
- LICENSE;
- заполненного ThirdPartyNotices.txt;
- полных текстов LGPL-2.1 и zlib под licenses/;
- tools/AW_FFmpeg_BUILD_INFO.txt, совпадающего с FFmpeg/FFprobe;
- SHA256SUMS.txt с хешами основных EXE, внешних EXE, build record и файлов лицензий.

Отдельным asset того же GitHub Release загрузите matching Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst. Для неизменной пары FFmpeg/FFprobe можно повторно использовать тот же архив.

## 6. Перед публикацией

1. Установите номер версии только в aw_version.py.
2. Перенесите изменения в CHANGELOG.md под заголовок ## <версия> без даты.
3. Убедитесь, что GitHub Actions прошёл.
4. Запустите полную Build-Release.cmd.
5. Выполните docs/WINDOWS_TEST_CHECKLIST_RU.md.
6. Проверьте ZIP sidecar и SHA256SUMS.txt.
7. Загрузите portable ZIP, его .sha256 и matching FFmpeg LGPL-архив в один GitHub Release.
8. Не меняйте документацию только ради номера новой версии.
