# SPDX-License-Identifier: GPL-3.0-or-later
"""A failure in one folder must not cancel the folders that follow it.

    python tests/test_folder_isolation.py
"""
import importlib.util
import pathlib
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))


def load_aw():
    spec = importlib.util.spec_from_file_location("aw_folder_isolation_test", ROOT / "AW.py")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def main():
    aw = load_aw()
    aw.logger.disabled = True
    aw._check_required_tools = lambda: True
    seen = []

    def fake_group(root, files, offset=0):
        seen.append((root.name, offset))
        if root.name == "a":
            raise RuntimeError("simulated")
        return 0

    aw._process_group = fake_group
    with tempfile.TemporaryDirectory() as tmp:
        folders = []
        for name in ("a", "b"):
            folder = pathlib.Path(tmp) / name
            folder.mkdir()
            (folder / "track.wav").write_bytes(b"")
            folders.append(str(folder))
        assert aw.process_inputs(folders) == 1
    assert seen == [("a", 0), ("b", 1)], seen
    print("OK")


if __name__ == "__main__":
    main()
