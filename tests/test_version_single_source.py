"""The application version is written only in aw_version.py."""
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from aw_report import WRAPPER_TITLE
from aw_version import VERSION


def read(name):
    return (ROOT / name).read_text(encoding="utf-8-sig")


assert re.fullmatch(r"\d+\.\d+\.\d+", VERSION)
# Directory.Build.props takes the first x.y.z of the file.
assert re.findall(r"\d+\.\d+\.\d+", read("aw_version.py")) == [VERSION]
assert WRAPPER_TITLE == f"Aucdtect Wrapper {VERSION} (CD-Quality Verifier)"
assert "aw_version.py" in read("Directory.Build.props")
assert not re.search(r"<(Version|AssemblyVersion|FileVersion|InformationalVersion)>",
                     read("AWLauncher/AWLauncher.csproj"))
for script in ("scripts/Build-Release.ps1", "scripts/Build-Quick-Release.ps1"):
    text = read(script)
    assert "aw_version.py" in text, script
    assert "$fileVersionTuple = $versionParts -join ', '" in text, script
    assert 'filevers=($fileVersionTuple)' in text, script
    assert 'prodvers=($fileVersionTuple)' in text, script
    assert '"    filevers=($fileVersionTuple),"' in text, script
    assert '"    prodvers=($fileVersionTuple),"' in text, script
    assert not re.search(r"filevers=\(0,\s*\d+,\s*\d+,\s*0\)", text), script
    assert not re.search(r"prodvers=\(0,\s*\d+,\s*\d+,\s*0\)", text), script
    assert not re.search(r"(Aucdtect.Wrapper.|Version', ')\d+\.\d+", text), script
assert "Wrapper {VERSION}" in read("docs/THIRD_PARTY_NOTICES.txt")
print("PASS: the version has a single source.")
