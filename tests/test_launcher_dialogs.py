# SPDX-License-Identifier: GPL-3.0-or-later
"""Source-level guards for the launcher-styled dialogs (no Windows or .NET needed).

* Every message/confirmation goes through the launcher window, never the system MessageBox.
* The helper's button captions (OK / Yes / No) exist in every launcher language table.
* The source preflight lists every launcher source file.
"""
import pathlib
import re
import sys

root = pathlib.Path(__file__).resolve().parent.parent
launcher = root / "AWLauncher"
failures = []


def check(ok, name):
    print(("PASS " if ok else "FAIL ") + name)
    if not ok:
        failures.append(name)


def read(path):
    return path.read_text(encoding="utf-8-sig")


sources = sorted(launcher.glob("*.cs"))

# 1. No system message box outside comments.
offenders = []
for path in sources:
    for number, line in enumerate(read(path).splitlines(), 1):
        code = line.split("//", 1)[0]
        if re.search(r"\bMessageBox\.Show\s*\(", code) or "MessageBoxW" in code:
            offenders.append(f"{path.name}:{number}")
check(not offenders, "no system MessageBox.Show / MessageBoxW in the launcher " + ", ".join(offenders))

# 2. Translation tables: same length as the key list, with OK / Yes / No present.
loc = read(launcher / "MainWindow.Localization.cs")
string_line = re.compile(r'^\s+"(?:[^"\\]|\\.)*",\s*$', re.M)
keys_block = loc[loc.index("TranslationKeys = new string[]"):loc.index("TranslationTable = new")]
keys = re.findall(r'^\s+"((?:[^"\\]|\\.)*)",\s*$', keys_block, re.M)
for word in ("OK", "Yes", "No", "Folders"):
    check(word in keys, f"translation key '{word}' exists")
tables = re.findall(r'\{ "(\w\w)", new string\[\] \{(.*?)\n            \}\},', loc, re.S)
check(len(tables) == 10, "ten translated languages found")
for lang, block in tables:
    values = re.findall(r'^\s+"((?:[^"\\]|\\.)*)",\s*$', block, re.M)
    check(len(values) == len(keys), f"{lang}: {len(values)} entries match {len(keys)} keys")
    for word in ("OK", "Yes", "No", "Folders"):
        index = keys.index(word)
        check(index < len(values) and values[index].strip() != "", f"{lang}: '{word}' translated")

# 2b. The dialog keeps Ctrl+C copying, as the system message box did.
dialogs = read(launcher / "MainWindow.Dialogs.cs")
check("Key.C" in dialogs and "Clipboard.SetDataObject" in dialogs, "launcher dialog copies its text on Ctrl+C")

# 3. Source preflight knows every launcher file.
preflight = read(root / "scripts" / "Check-LauncherSource.ps1")
missing = [p.name for p in sources if f"'{p.name}'" not in preflight]
check(not missing, "Check-LauncherSource.ps1 lists all launcher files " + ", ".join(missing))

# 4. The custom Takc picker and obsolete settings hints stay absent.
settings = read(launcher / "MainWindow.Settings.cs")
for token in ("TakcPath", "TakcLocator", "PickTakcFile", "ChooseTakcFromPrompt",
              "takcRow", "reportHint", "foldersToolsHeader"):
    check(token not in settings, f"removed settings UI token '{token}' stays absent")
check('sectionHeader(L("Folders"), 20)' not in settings and
      settings.index("panel.Children.Add(tempDirectoryRow)") > settings.index('sectionHeader(L("Analysis and report"), 20)'),
      "temporary-folder row sits in the Analysis and report section (no separate Folders header)")

obsolete_localization_keys = (
    "Colours of the next HTML report.",
    "optional, defaults are fine",
    "TAK decoder (Takc.exe)",
    "Select Takc.exe",
    "Choose Takc.exe now?",
    "Takc.exe is set. It will be used the next time you start the analysis or the preview.",
    "Folders and tools",
    "Not configured",
    "Built-in",
)
for token in obsolete_localization_keys:
    check(token not in keys, f"obsolete localization key '{token}' stays absent")
for token in ("Цвета следующего HTML-отчёта.", "необязательно, стандартные значения подходят",
              "Папки и инструменты"):
    check(token not in loc, "obsolete localized settings text stays absent")

main_window = read(launcher / "MainWindow.cs")
check("takcPath" not in main_window and "TakcLocator" not in main_window,
      "main window has no custom Takc path state")

process_management = read(launcher / "MainWindow.ProcessManagement.cs")
check("ChooseTakcFromPrompt" not in process_management,
      "missing bundled Takc notice never opens a file picker")

warm_pool = read(launcher / "AwWarmPool.cs")
check("TakcLocator" not in warm_pool and "AW_TAKC_PATH" not in warm_pool and "TakcAtSpawn" not in warm_pool,
      "Takc path is not tracked by the warm pool")

if failures:
    print(f"{len(failures)} check(s) failed")
    sys.exit(1)
print("launcher dialogs: OK")
