# Aucdtect Wrapper

Aucdtect Wrapper — Windows-программа для пакетного анализа аудио через **auCDtect**. Она подготавливает аудио с помощью FFmpeg, запускает auCDtect, при необходимости строит спектрограммы и сохраняет TXT/HTML-отчёты.

**Версия:** см. [Releases](https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases) · Windows x64. Номер версии задаётся только в `aw_version.py`; отчёты, метаданные WPF-сборки, папка релиза, ZIP и оба сценария сборки получают его оттуда. Для повторяющегося процесса подготовки релиза см. [инструкцию](docs/RELEASE_PROCESS_RU.md).

## Возможности

- Пакетный анализ файлов и папок с помощью FFmpeg и auCDtect; TXT/HTML-отчёты и PNG-спектрограммы.
- Real-Time Preview и Frequency Analysis с масштабированием, настройкой FFT и экспортом PNG.
- Навигация по списку треков в окнах Preview и Frequency Analysis: кнопки, Left/Right и переходы Home/End к первому и последнему треку без зацикливания.
- Настраиваемое действие двойного щелчка по треку; Enter выполняет то же действие, правая кнопка мыши открывает контекстное меню.
- Кэш готовых спектрограмм и результатов Frequency Analysis; при удалении трека или очистке списка его кэш сбрасывается.
- Известное ограничение: встроенный FFmpeg n9.1 не декодирует 32-битные Monkey's Audio (APE) и TTA, поэтому такие файлы не анализируются.
- Несколько тем и языков интерфейса, настройки и глобальное управление hover-подсказками.

## Лицензия

Собственный код Wrapper распространяется под **GNU GPL версии 3 или любой более поздней версии** (`GPL-3.0-or-later`). Полный текст — в [`LICENSE`](LICENSE).

GPL разрешает коммерческое использование. Она не запрещает продавать программу, но при распространении изменённых производных сборок сохраняет за пользователями права GPL и требует предоставить соответствующие исходники. Ограничение «только некоммерческое» несовместимо с open-source, поэтому здесь его нет.

Лицензия Wrapper не распространяется автоматически на FFmpeg, auCDtect, Takc.exe и Python/.NET-зависимости. Каждый сторонний компонент сохраняет собственную лицензию. См. [`docs/THIRD_PARTY_NOTICES.md`](docs/THIRD_PARTY_NOTICES.md).

## Состав проекта

- `AW.py` и `aw_*.py` — анализатор и CLI (см. «Модули анализатора»)
- `AWLauncher/` — WPF-лаунчер (.NET Framework 4.7.2); `MainWindow.Core.cs` содержит основную логику окна, а `LauncherShared.cs` — общие типы и компоненты Preview/Frequency Analysis.
- `tests/` — регрессионные тесты
- `docs/` — инструкции сборки и юридические заметки
- `tools/ffmpeg-build/` — скрипт сборки FFmpeg и сведения о происхождении сборки

Готовых EXE и сторонних бинарников в Git-репозитории нет; portable-архив для GitHub Release формируется отдельным шагом сборки.

### Модули анализатора

| Модуль | Содержимое |
| --- | --- |
| `AW.py` | запуск и аргументы, общее состояние и тонкие обёртки, передающие модулям пути и функции |
| `aw_config.py` | настройки и константы |
| `aw_batch.py` | обработка входных путей, папок и треков |
| `aw_warm.py` | тёплый процесс (`--warm`, `--warm-light`) |
| `aw_tools.py` | поиск программ, запасные пути, хеш, имена файлов |
| `aw_process.py`, `aw_winargs.py` | запуск внешних программ, пути и командные строки Windows |
| `aw_console.py` | консольная таблица, строки протокола лаунчера, логи |
| `aw_cleanup.py` | файлы, оставшиеся после аварийного завершения |
| `aw_probe.py`, `aw_media.py`, `aw_flac.py` | сведения о файле, формат источника, метаданные FLAC |
| `aw_decode.py`, `aw_decode_check.py` | временный WAV для auCDtect и проверки декодирования |
| `aw_pcm.py` | потоки PCM из FFmpeg и Takc |
| `aw_aucdtect.py`, `aw_aucdtect_output.py` | запуск auCDtect и разбор его вывода |
| `aw_spectrum.py`, `aw_plot.py`, `aw_png.py`, `aw_mplcache.py` | расчёт спектрограммы, оформление графика, запись PNG, кеш Matplotlib |
| `aw_export.py` | экспорт PNG и ограничение параллельных рендеров |
| `aw_preview.py`, `aw_preview_render.py`, `aw_preview_store.py` | Real-Time preview: протокол, отрисовка, хранение данных |
| `aw_frequency.py` | частотный анализ всего трека |
| `aw_report.py`, `aw_messages.py`, `aw_dates.py`, `aw_textlayout.py` | отчёт TXT / HTML, строки предупреждений, даты, раскладка текста |

Модули не хранят копий путей и подменяемых функций: `AW.py` передаёт их в момент вызова, поэтому значение, заданное в `AW` (так делают тесты), действует.

## Внешние программы

Для сборки из чистого клона сначала соберите пару `ffmpeg.exe` и `ffprobe.exe` по инструкции в [tools/ffmpeg-build](tools/ffmpeg-build/README_RU.txt), затем скопируйте новые EXE в `tools\`. Эта сборка включает encoder `pcm_s32le` и muxer `s32le`, необходимые для полной MD5-проверки FLAC выше 24 бит. Оригинальные `auCDtect.exe` и `Takc.exe` можно взять из опубликованного portable-пакета на [странице Releases](https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/latest) либо из исходных источников. Всегда сверяйте все четыре файла с `tools/TOOLS_SHA256.txt`: именно этот манифест определяет допустимые бинарники. Portable ZIP — готовый пакет приложения, а не архив исходников. Авторы называют Windows-консольную версию [auCDtect freeware](https://aucdtect.narod.ru/index-en.html); оригинальный `auCDtect.exe` включается без изменений как отдельная сторонняя программа. Оригинальный, неизменённый `Takc.exe` также включается в portable-пакет как отдельный сторонний компонент и не распространяется под GPL Wrapper. Справочную информацию о формате см. в [Hydrogenaudio Knowledgebase](https://wiki.hydrogenaudio.org/index.php?title=Tak).

## Установка зависимостей

```powershell
python -m pip install -r requirements.txt
```

Для дополнительного PNG-оптимизатора:

```powershell
python -m pip install -r requirements-optional.txt
```

## Запуск

```powershell
python AW.py "D:\Music\Album" --jobs 4
```

Внешние программы должны находиться в `tools\` рядом с `AW.py` либо в поддерживаемом старом расположении рядом с приложением.

## Сборка

Portable-версия использует `onedir` и штатный предварительно собранный Bootloader PyInstaller. Собственная компиляция Bootloader и C++-компилятор для сборки `AW.exe` не требуются.

Для сборки в один клик скачайте ZIP исходников через GitHub → Code → Download ZIP или выполните `git clone` и распакуйте проект в `C:\src\Aucdtect-Wrapper`. Установите Python 3.13 x64 и .NET desktop build tools с .NET Framework 4.7.2 Targeting Pack. Подготовьте каталог `tools\` по инструкции из раздела «Внешние программы» и `tools/README.md`. Не распаковывайте остальные файлы Portable ZIP поверх исходников. Запустите `Build-Release.cmd`: скрипт сверит SHA-256 всех четырёх файлов с `tools\TOOLS_SHA256.txt`, проверит исходники, зависимости и тесты, соберёт оба EXE и сформирует portable-папку и ZIP для GitHub Release.

Полная структура исходников находится в репозитории — извлекать вложенный архив и накладывать патч не требуется. Вспомогательные модули aw_*.py находятся рядом с AW.py и нужны для запуска и сборки из исходников. Чистый source-only git clone не содержит внешних EXE: FFmpeg/FFprobe собираются отдельно по инструкции выше, а оригинальные auCDtect.exe и Takc.exe берутся из официальных источников или опубликованного portable-пакета на странице Releases. SHA-256 всех четырёх файлов закреплены в tools\\TOOLS_SHA256.txt.

- [Сборка в один клик](Build-Release.cmd)
- [Инструкция Windows-сборки](docs/BUILD_WINDOWS_RU.txt)
- [Сборка FFmpeg](tools/ffmpeg-build/README_RU.txt)
- [Исходники и материалы статической перелинковки FFmpeg n9.1](docs/FFMPEG_LGPL_MATERIALS_RU.md)
- [Юридический чек-лист релиза](docs/LEGAL_RELEASE_CHECKLIST_RU.md)
- [Сторонние компоненты и лицензии](docs/THIRD_PARTY_NOTICES.md)


## Расширенная проверка целостности FLAC

Если FFmpeg сообщил ошибку декодирования аудио FLAC, а проверить MD5 по временному WAV нельзя, лаунчер откладывает отчёт этой папки и предлагает «Проверить целостность» или «Пропустить». Проверка заново декодирует исходный FLAC в отдельном процессе и сравнивает PCM с MD5 из STREAMINFO. Это занимает дополнительное время; проверку можно отменить.

Только совпадение MD5 меняет WARNING на INFO. Пропуск, отмена, несовпадение, неполное декодирование и ошибки оставляют WARNING с причиной. Для источников выше 24 бит нужен FFmpeg с выводом `pcm_s32le` (он добавлен в скрипт сборки; требуется пересборка). Не проверяются FLAC без MD5 и файлы с ID3v2 перед маркером `fLaC`. При запуске из командной строки проверка не предлагается. Штатное закрытие лаунчера во время ожидания выбора считается пропуском: отчёт формируется с WARNING.

## Тесты

Установите зависимости и обеспечьте доступность FFmpeg/FFprobe через `PATH` либо `tools\`. Затем выполните:

```powershell
python -c "import pathlib, py_compile; [py_compile.compile(str(p), doraise=True) for p in [pathlib.Path('AW.py'), *pathlib.Path('.').glob('aw_*.py'), *pathlib.Path('tests').glob('*.py')]]"
$tests = Get-ChildItem -Path tests -Filter 'test_*.py' -File | Sort-Object Name
foreach ($test in $tests) {
    Write-Host "Running $($test.Name)"
    python $test.FullName
    if ($LASTEXITCODE -ne 0) { throw "$($test.Name) failed with exit code $LASTEXITCODE" }
}
```

- `test_flac_streaminfo_md5_info.py` — MD5 из STREAMINFO сверяется с PCM временного WAV только при бит-в-бит совместимых параметрах; повреждённый или преобразованный PCM остаётся WARNING.
- `test_flac_md5_offer.py` — расширенная проверка: предложение, исходы, отмена, отсутствие автоматического повторного декодирования, SHA-256 окончательного отчёта.
- `test_folder_isolation.py` — сбой при обработке одной папки не отменяет обработку следующих, а итоговый код возврата сообщает об ошибке.
- `test_spectrum_display.py` — узкие пики на графике частотного анализа сохраняют высоту при любой ширине окна, остальные столбцы не меняются; нужен .NET SDK.
- `test_spectrum_csv.py` — CSV-экспорт спектра: все бины, частоты, точные значения каналов, Combined по мощности, десятичная точка при любой локали; нужен .NET SDK.
- `test_report_write_failure.py` — ошибка записи отчёта не проглатывается и не портит прежний отчёт, временный `.part` не остаётся; нечитаемый файл списка путей даёт пустой список.
- `test_tool_overrides.py` — пути к FFmpeg, FFprobe и Takc, заданные в `AW`, действительно попадают в запускаемые команды; подмены запуска команд, коротких путей, предупреждения о хеше и папки `tools` доходят до `aw_tools.py`; подмена `emit_protocol` действует на все события трека из `aw_console.py`; подмены проверки аудио (ffprobe-ответы, `sf`, чтение альбома, статистика пакетов, подсчёт кадров, PCM-поток) доходят до `aw_probe.py`; подмены запуска auCDtect (пути программ, FFmpeg, короткие пути, стереоповтор) доходят до `aw_aucdtect.py`; подмены экспорта PNG (проверка источника, PCM-поток, отрисовка, ограничитель) доходят до `aw_export.py`; подмены обработки трека и папки (программы, декодер, auCDtect, отчёт, события трека) доходят до `aw_batch.py`; тёплый процесс из `aw_warm.py` вызывает функции режимов, заданные в `AW`; уведомление о Takc и запуск предпросмотра используют значения из `AW`; внешние программы не запускаются.

`Build-Release.cmd` и CI сами находят все `tests/test_*.py`.

Тесты с реальным декодированием используют доступные `ffmpeg.exe` и `ffprobe.exe`. C#-валидатор дополнительно проверяется тестами контракта исходников, но окончательная проверка требует сборки и запуска на Windows.

Статическая проверка, как в CI (PowerShell, сначала `pip install pyflakes`):

```powershell
python -m pyflakes (Get-Item AW.py, aw_*.py).Name
python -c "import AW"
```

Ручная проверка сборки на Windows: [docs/WINDOWS_TEST_CHECKLIST_RU.md](docs/WINDOWS_TEST_CHECKLIST_RU.md).

## Юридический статус бинарных релизов

Код Wrapper распространяется под GPL-3.0-or-later. `auCDtect.exe` — отдельная freeware-консольная утилита авторов Oleg Berngardt и Alexander Djourik, включаемая без изменений; её собственные права не переходят под GPL Wrapper. FFmpeg/FFprobe также сохраняют собственные условия LGPL/zlib. Оригинальный, неизменённый `Takc.exe` из TAK 2.3.3 включается в portable-пакет как отдельный сторонний компонент. Takc.exe не распространяется под GPL Wrapper. Его SHA-256 закреплён в `tools/TOOLS_SHA256.txt`; см. [`docs/THIRD_PARTY_NOTICES.md`](docs/THIRD_PARTY_NOTICES.md).
