#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Regression test for the Frequency Analysis CSV export.

Spectra come from the analyzer itself (a long and a very short track), are written
by AWLauncher/SpectrumCsv.cs under a comma-decimal culture and read back with the
standard csv module. Needs the .NET SDK.

    python tests/test_spectrum_csv.py
"""
from __future__ import annotations

import csv
import logging
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
import types

import numpy as np

root = pathlib.Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root))
import aw_frequency  # noqa: E402

HARNESS = r'''
using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using AWLauncherWpf;

static class Program
{
    static float[] Load(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        var values = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
        return values;
    }

    static int Main(string[] args)
    {
        // Decimal comma and ';' list separator, as on a Russian Windows.
        Thread.CurrentThread.CurrentCulture = new CultureInfo("ru-RU");
        if (1.5.ToString() != "1,5") return 2;
        float[] left = Load(args[0]), right = Load(args[1]);
        var combined = new float[left.Length];
        for (int i = 0; i < left.Length; i++)
            combined[i] = SpectrumCsv.CombineDb(left[i], right[i], -160.0, 6.0);
        using (var writer = new StreamWriter(args[5], false, new UTF8Encoding(false)))
            SpectrumCsv.Write(writer, int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]),
                left, right, combined);
        return 0;
    }
}
'''

failures = []


def check(ok, name):
    print(("PASS " if ok else "FAIL ") + name)
    if not ok:
        failures.append(name)


def analyze(frames: int, sr: int, fft_size: int):
    rng = np.random.default_rng(frames)
    pcm = rng.normal(0.0, 0.1, (frames, 2)).astype(np.float32)
    pcm[:, 1] *= 0.05  # unequal channels: a mean of dB values would be far off

    def stereo(*_args):
        for start in range(0, frames, 16_384):
            yield pcm[start:start + 16_384].copy()

    return aw_frequency.calculate_frequency_spectrum(
        pathlib.Path("synthetic.wav"), fft_size,
        probe_audio_info=lambda *a, **k: types.SimpleNamespace(
            sample_rate=sr, total_frames=frames, channels=2),
        stream_mono=None, stream_stereo=stereo)


def main() -> int:
    logging.getLogger("aucdtect_wrapper").disabled = True
    if shutil.which("dotnet") is None:
        print("FAIL the .NET SDK (dotnet) is required")
        return 1
    framework = "net472" if os.name == "nt" else "net8.0"
    with tempfile.TemporaryDirectory(prefix="aw_csv_") as temp:
        work = pathlib.Path(temp)
        shutil.copy(root / "AWLauncher" / "SpectrumCsv.cs", work)
        (work / "Program.cs").write_text(HARNESS, encoding="utf-8")
        (work / "Harness.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
            f"<TargetFramework>{framework}</TargetFramework><LangVersion>latest</LangVersion>"
            "</PropertyGroup></Project>", encoding="utf-8")
        if os.name != "nt":
            # net8.0 needs no packages; stay offline.
            (work / "NuGet.config").write_text(
                "<configuration><packageSources><clear/></packageSources></configuration>", encoding="utf-8")
        build = subprocess.run(["dotnet", "build", "-c", "Release", "--nologo", "-o", "out"],
                               cwd=work, capture_output=True, text=True, errors="replace")
        if build.returncode != 0:
            print(build.stdout + build.stderr)
            return 1
        program = ([str(work / "out" / "Harness.exe")] if os.name == "nt"
                   else ["dotnet", str(work / "out" / "Harness.dll")])

        cases = [("long track", 44_100 * 60, 44_100, 16_384),
                 ("long track, largest FFT", 96_000 * 30, 96_000, 65_536),
                 ("track shorter than one FFT", 3_000, 48_000, 16_384),
                 ("smallest FFT", 20_000, 44_100, 1024)]
        for label, frames, sr, fft_size in cases:
            _sr, windows, left, right = analyze(frames, sr, fft_size)
            left.tofile(work / "left.f32")
            right.tofile(work / "right.f32")
            subprocess.run(program + ["left.f32", "right.f32", str(sr), str(fft_size),
                                      str(windows), "out.csv"], cwd=work, check=True)
            with open(work / "out.csv", newline="", encoding="utf-8") as stream:
                rows = list(csv.reader(stream))
            header, body = rows[0], rows[1:]
            bins = fft_size // 2 + 1
            check(header == ["Bin Index", "Frequency (Hz)", "Left (dBFS)", "Right (dBFS)",
                             "Combined (dBFS)", "Sample Rate (Hz)", "FFT Size",
                             "Window Count", "Window Function"], f"{label}: header")
            check(len(body) == bins and all(len(row) == 9 for row in body),
                  f"{label}: all {bins} bins, DC and Nyquist included")
            check([int(row[0]) for row in body] == list(range(bins)), f"{label}: bin indices")
            check(all(float(row[1]) == i * sr / fft_size for i, row in enumerate(body))
                  and float(body[-1][1]) == sr / 2, f"{label}: frequency = bin * sampleRate / fftSize")
            for column, source, name in ((2, left, "Left"), (3, right, "Right")):
                read = np.array([row[column] for row in body], dtype=np.float32)
                check(np.array_equal(read, source), f"{label}: {name} is bit-exact")
            power = (10.0 ** (left.astype(np.float64) / 10) + 10.0 ** (right.astype(np.float64) / 10)) / 2
            expected = np.clip(10 * np.log10(np.maximum(power, 1e-20)), -160, 6)
            combined = np.array([float(row[4]) for row in body])
            check(np.max(np.abs(combined - expected)) < 1e-4, f"{label}: Combined is the mean power")
            check(all(row[5:] == [str(sr), str(fft_size), str(windows), "Hann"] for row in body),
                  f"{label}: analysis parameters")

    # Source-level guard: the button cannot be used before an analysis has finished.
    window = (root / "AWLauncher" / "FrequencyAnalysisWindow.cs").read_text(encoding="utf-8-sig")
    check("_csvButton.IsEnabled = false;" in window and
          "_csvButton.IsEnabled = _plot != null && _plot.HasSpectrum && !_analysisInProgress && !_exportInProgress;"
          in window and "_csvButton.IsEnabled = true" not in window,
          "CSV button is disabled until the analysis is complete")
    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
