# FFmpeg n9.1: исходный код и материалы для статической линковки

> **Важно для новой сборки с pcm_s32le:** опубликованный архив v0.7.5 и его контрольная сумма относятся к прежним бинарникам FFmpeg/FFprobe и прежней конфигурации без encoder/muxer `pcm_s32le`. Текущий скрипт сборки включает оба компонента. Старый архив нельзя считать matching source/relink materials для новой пары EXE. Он годится как исторический набор для старой сборки; перед распространением новых бинарников требуется создать и проверить обновлённый набор материалов статической перелинковки.

## Файл для GitHub Release

Имя отдельного Release asset:

`Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst`

SHA-256:

`a82e126b135ead7ca6691e98fa499b39564012f3c53e6363fb95b2b11361882d`

Размер загруженного архива: 45 831 552 байт (около 44 MiB). Распакованный комплект занимает около 137 MiB.

Контрольная сумма хранится в [`tools/ffmpeg-build/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst.sha256`](../tools/ffmpeg-build/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst.sha256).

**Архив не добавляется в Git и не помещается внутрь Portable ZIP.** Он опубликован отдельным asset релиза [`v0.7.5`](https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/tag/v0.7.5) под именем `Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst`; [прямая ссылка на архив](https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/download/v0.7.5/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst) доступна. SHA-256 архива зафиксирован в репозитории и проверен перед публикацией. Для будущих бинарных релизов, использующих эту же статическую сборку FFmpeg, сохраняйте доступность соответствующего набора материалов рядом с бинарными пакетами.

## Что входит в архив

Архив собран из сохранённого каталога MSYS2 UCRT64 и содержит:

- полный снимок исходного дерева FFmpeg n9.1 на commit `74e4393595cf2b5857f0da925c4e0dd74ea306e5`;
- 557 сохранённых объектных файлов `.o` и шесть статических библиотек FFmpeg `.a`;
- `ffbuild/config.mak`, `ffbuild/config.log`, `config.h`, `config_components.h` и другие доступные сгенерированные файлы сборки;
- исходный скрипт `aw_ffmpeg_9_1.sh` и запись о происхождении сборки;
- zlib 1.4, точный пакет MSYS2 `mingw-w64-ucrt-x86_64-zlib 1.4-2`, его PKGBUILD и патчи;
- точную статическую `libz.a`, заголовки zlib и тексты лицензий;
- инвентаризацию и SHA-256-манифест.

Внутренний манифест содержит 11 935 записей. Все они проверены командой `sha256sum -c SHA256SUMS.txt` без ошибок. Архив **не содержит** готовые `ffmpeg.exe` и `ffprobe.exe`; их контрольные суммы записаны в `provenance/DISTRIBUTED_BINARY_SHA256.txt`.

## Лицензионные файлы в приложении

Каждый пакет, который включает статические `ffmpeg.exe` и `ffprobe.exe`, должен содержать:

- `licenses/FFmpeg-COPYING.LGPLv2.1.txt`;
- `licenses/zlib-LICENSE.txt`;
- `ThirdPartyNotices.txt`.

Оба текста лицензий хранятся в репозитории под `tools/ffmpeg-build/licenses/`. Полная сборка и быстрая пересборка копируют их в Portable ZIP.

## Ограничения проверки

Архив проверен на целостность и состав. Существующие FFmpeg EXE не пересобирались и не изменялись. Полная перелинковка после изменения библиотеки не выполнялась, поэтому этот архив нельзя описывать как прошедший end-to-end relink test.

Перед заявлением о полном выполнении LGPL 2.1 §6 нужно проверить практическую процедуру relink с изменённой библиотекой и провести отдельную проверку всех внешних статически связанных runtime-компонентов, включая то, что указывает фактическая конфигурация линковки. Само наличие архива и лицензий не является юридическим заключением.

## Ссылки

- FFmpeg legal considerations: https://ffmpeg.org/legal.html
- GNU LGPL 2.1: https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html
- GNU FAQ, static linking: https://www.gnu.org/licenses/gpl-faq.html#LGPLStaticVsDynamic
- zlib 1.4: https://www.zlib.net/
