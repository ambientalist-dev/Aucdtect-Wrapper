# Юридический чек-лист перед публичным релизом

## 1. Лицензия Wrapper

Собственный код проекта опубликован под GNU GPL-3.0-or-later. Это полноценная open-source лицензия с сильным copyleft.

- GPL разрешает коммерческое использование и продажу копий.
- Если распространяется изменённая производная версия под GPL, её получатели должны сохранять права GPL и иметь доступ к соответствующим исходникам.
- Запрет коммерческого использования нельзя добавлять к GPL: условие NonCommercial несовместимо с общепринятым определением open-source.
- Полная лицензия находится в `LICENSE`; лаунчер показывает уведомление в меню More → Info.

## 2. auCDtect

Официальная страница авторов называет Windows-консольную версию auCDtect freeware и предоставляет ссылку на загрузку. Утилита Oleg Berngardt и Alexander Djourik включается в portable-пакет без изменений как отдельный сторонний компонент; она не становится частью GPL-кода Wrapper. В исходном Git-репозитории хранится ссылка и SHA-256, а сам `auCDtect.exe` находится в one-click build bundle и попадает в собранный portable ZIP. В `ThirdPartyNotices.txt` указываются авторы, происхождение и официальная страница утилиты.

Официальная страница: https://aucdtect.narod.ru/index-en.html

## 3. FFmpeg / FFprobe

Для `n9.1-AW-minimal` сохранены исходный commit, параметры configure, build script и SHA-256 в `tools/ffmpeg-build/AW_FFmpeg_BUILD_INFO.txt`.

По сохранённой конфигурации не включены GPL, nonfree и version3-компоненты; FFmpeg обозначен как LGPL-2.1-or-later, zlib подключён статически. Wrapper запускает FFmpeg отдельным процессом и не линкуется с его библиотеками.

Сохранены точный commit, параметры configure и скрипт сборки. Но текущая конфигурация FFmpeg использует `--enable-static --disable-shared`. При распространении такого бинарника нельзя автоматически считать, что ссылка на исходники и configure закрывают LGPL: проверьте LGPL-2.1 §6 и предоставьте соответствующий source code и relinkable object/build materials либо другой предусмотренный лицензией способ заменить связанную библиотеку и пересобрать исполняемый файл. См. GNU LGPL FAQ о static linking. Дополнительно включите текст LGPL-2.1 и уведомление zlib. Пока это не сделано, не включайте static FFmpeg binary в публичный пакет. Ссылка только на другой или более новый исходный код не подходит.

Официальные сведения: https://ffmpeg.org/legal.html
LGPL-2.1: https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html
Пояснение FSF о relink при static linking: https://www.gnu.org/licenses/gpl-faq.html#LGPLStaticVsDynamic

## 4. Takc.exe

Takc.exe не распространяется вместе с Wrapper. Пользователь выбирает собственный файл. Условия оригинального TAK (private, non-commercial use) применяются к Takc независимо от GPL Wrapper.

## 5. Python и системные компоненты

Перед каждой сборкой frozen EXE снимите список точных версий из виртуального окружения и сохраните лицензии из поставленных wheel-пакетов и `_internal`. Особенно проверьте NumPy, SoundFile/libsndfile, Matplotlib и шрифты, Pillow, wcwidth, pyoxipng/oxipng и PyInstaller Bootloader Exception.

## 6. Пакеты ZIP и MSIX

Каждый публичный бинарный дистрибутив должен содержать:

- `LICENSE` рядом с исполняемыми файлами;
- заполненный `ThirdPartyNotices.txt` для точных включённых компонентов;
- ссылку на исходный репозиторий/тег, соответствующий опубликованной версии;
- исходники и build information для каждого распространяемого компонента, для которого это требуется лицензией.

Store packaging scripts проверяют наличие `LICENSE` и `ThirdPartyNotices.txt`. Не использовать `-AllowMissingNotices` для публичного Store пакета.

**Текущий статус:** исходный код Wrapper распространяется под GPL-3.0-or-later. `auCDtect.exe` включается в portable-пакет без изменений как отдельная freeware-утилита авторов. Для FFmpeg/FFprobe сохраняются отдельные требования LGPL/zlib для конкретной статической сборки; перед бинарной публикацией приложите точные сведения о компонентах и материалы, требуемые применимыми лицензиями. Для Store-пакета также используйте реальные значения Product identity из Partner Center.


