# SPDX-License-Identifier: GPL-3.0-or-later
"""A failed report write must be reported, and must not damage an older report.

    python tests/test_report_write_failure.py
"""
import importlib.util
import pathlib
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))


def load_aw():
    spec = importlib.util.spec_from_file_location("aw_write_failure_test", ROOT / "AW.py")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def main():
    aw = load_aw()
    with tempfile.TemporaryDirectory() as tmp:
        folder = pathlib.Path(tmp)
        report = folder / "album.html"
        report.write_text("OLD", encoding="utf-8")

        real_replace = aw.os.replace

        def fail(*_args, **_kwargs):
            raise PermissionError("simulated")

        aw.os.replace = fail
        try:
            try:
                aw._write_report_atomic(report, "NEW")
            except PermissionError:
                pass
            else:
                raise AssertionError("write error was swallowed")
            written = aw.write_final_log(folder, [], "album", folder / "spectro", files=[])
        finally:
            aw.os.replace = real_replace

        assert written is False, written
        assert report.read_text(encoding="utf-8") == "OLD"
        assert not list(folder.glob("*.part"))

        assert aw.write_final_log(folder, [], "album", folder / "spectro", files=[]) is True
        assert report.read_text(encoding="utf-8") != "OLD"

        bad_list = folder / "paths.txt"
        bad_list.write_bytes(b"\xff\xfe\xfa")
        assert aw._read_paths_file(str(bad_list)) == []
    print("OK")


if __name__ == "__main__":
    main()
