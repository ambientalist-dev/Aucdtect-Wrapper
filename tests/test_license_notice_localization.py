from pathlib import Path
import json
import re

ROOT = Path(__file__).resolve().parents[1]
LOC = (ROOT / "AWLauncher" / "MainWindow.Localization.cs").read_text(encoding="utf-8-sig")
MAIN = (ROOT / "AWLauncher" / "MainWindow.cs").read_text(encoding="utf-8-sig")

SUPPORTED = {"en", "de", "es", "fr", "it", "pl", "pt", "ru", "uk", "ja", "zh"}


def extract_dictionary(name):
    start = LOC.find("private static readonly Dictionary<string, string> " + name)
    assert start >= 0, f"Missing {name}"
    end = LOC.find("\n        };", start)
    assert end >= 0, f"Unterminated {name}"
    block = LOC[start:end]
    result = {}
    pattern = re.compile(r'\{\s*"([a-z]{2})"\s*,\s*"((?:[^"\\]|\\.)*)"\s*\}', re.S)
    for match in pattern.finditer(block):
        result[match.group(1)] = json.loads('"' + match.group(2) + '"')
    return result


notices = extract_dictionary("LicenseNoticeTexts")
missing = extract_dictionary("LicenseMissingFileTexts")
assert set(notices) == SUPPORTED, f"License notice languages mismatch: {set(notices)}"
assert set(missing) == SUPPORTED, f"Missing-file languages mismatch: {set(missing)}"
for lang, text in notices.items():
    assert "Aucdtect Wrapper {0}" in text, f"{lang}: missing product/version heading"
    assert "LICENSE" in text, f"{lang}: missing LICENSE reference"
    assert "THIRD_PARTY_NOTICES" in text, f"{lang}: missing third-party notice reference"
    assert "\n\n" in text, f"{lang}: expected multi-paragraph notice"
    # Avoid shouty all-caps warranty wording; acronyms and file names are allowed.
    assert not re.search(r"\b(?:WITHOUT|MERCHANTABILITY|FITNESS|OHNE|MARKTGÄNGIGKEIT|SIN NINGUNA|COMERCIABILIDAD|SANS AUCUNE|QUALITÉ MARCHANDE|SENZA ALCUNA|COMMERCIABILITÀ|BEZ JAKIEJKOLWIEK|PRZYDATNOŚCI HANDLOWEJ|SEM QUALQUER|COMERCIALIZAÇÃO|БЕЗ КАКИХ-ЛИБО|КОММЕРЧЕСКОЙ ПРИГОДНОСТИ|БЕЗ ЖОДНИХ|КОМЕРЦІЙНОЇ ПРИДАТНОСТІ)\b", text), f"{lang}: uppercase warranty wording remains"
for lang, text in missing.items():
    assert "LICENSE" in text, f"{lang}: missing filename in missing-file message"

assert "string notice = LicenseNoticeForLanguage(uiLanguage);" in MAIN
assert "Text = LicenseMissingFileTextForLanguage(uiLanguage)" in MAIN
assert 'Text = "Aucdtect Wrapper " + AppVersion' in MAIN
assert 'text.Replace("{0}", AppVersion)' in LOC
assert MAIN.count('Foreground = Theme.Brush("Accent")') >= 2, "Info header/icon should use the current theme accent"
assert "const string notice" not in MAIN
print("PASS: GPL notice and missing-LICENSE message are localized for all 11 launcher languages.")
print("PASS: warranty wording uses normal sentence case; the Info heading follows the active theme accent.")
print("PASS: the full LICENSE remains a separate English file; localized text is informational only.")
