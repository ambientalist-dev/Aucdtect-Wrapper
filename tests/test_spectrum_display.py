#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Regression test: narrow peaks in Frequency Analysis survive a narrow window.

Compiles AWLauncher/SpectrumDisplay.cs (the code the chart uses) with a small
harness and feeds it spectra made by the analyzer itself. Needs the .NET SDK.

    python tests/test_spectrum_display.py
"""
from __future__ import annotations

import os
import pathlib
import shutil
import subprocess
import sys
import tempfile

import numpy as np

root = pathlib.Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root))
import aw_frequency  # noqa: E402

SR = 44_100
FFT = 16_384

HARNESS = r'''
using System;
using System.IO;
using System.Linq;
using AWLauncherWpf;

static class Program
{
    const int Sr = 44100, Fft = 16384;
    static int failures;
    static void Check(bool ok, string name)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
        if (!ok) failures++;
    }

    static float[] Load(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        var values = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
        return values;
    }

    // Column edges in bins, the same mapping as FrequencySpectrumPlot.XToFrequency.
    static double[] Edges(int width, bool linear)
    {
        double nyquist = Sr * 0.5, binHz = Sr / (double)Fft;
        double min = Math.Ceiling(10.0 / binHz) * binHz;
        var edges = new double[width + 1];
        for (int x = 0; x <= width; x++)
        {
            double t = x / (double)width;
            double f = linear ? t * nyquist : min * Math.Pow(nyquist / min, t);
            edges[x] = f / binHz;
        }
        return edges;
    }

    static int Main(string[] args)
    {
        float[] tone = Load(args[0]), noise = Load(args[1]);
        float[] original = (float[])tone.Clone();
        double binHz = Sr / (double)Fft;
        int[] peaks = SpectrumDisplay.FindProminentPeaks(tone, binHz);
        int apex = (int)Math.Round(16000.0 / binHz);
        Check(peaks.Contains(apex), "the 16 kHz tone is a prominent peak");
        Check(SpectrumDisplay.FindProminentPeaks(noise, binHz).Length == 0,
            "averaged noise has no prominent peaks");

        bool height = true, floor = true, once = true;
        foreach (bool linear in new[] { false, true })
        foreach (int width in new[] { 600, 777, 900, 1200, 1600, 2400, 3840 })
        {
            double[] e = Edges(width, linear);
            int holding = 0;
            for (int x = 0; x < width; x++)
            {
                double shown = SpectrumDisplay.ValueForBand(tone, peaks, e[x], e[x + 1]);
                bool hasPeak = peaks.Any(p => p >= e[x] && p < e[x + 1]);
                if (apex >= e[x] && apex < e[x + 1])
                {
                    holding++;
                    height &= shown == tone[apex];
                }
                if (!hasPeak) floor &= shown.Equals(SpectrumDisplay.BandAverage(tone, e[x], e[x + 1]));
                // Noise only: the display is exactly the previous algorithm.
                floor &= SpectrumDisplay.ValueForBand(noise, new int[0], e[x], e[x + 1])
                    .Equals(SpectrumDisplay.BandAverage(noise, e[x], e[x + 1]));
            }
            once &= holding == 1;
        }
        Check(once, "the peak bin belongs to exactly one column at every width and scale");
        Check(height, "the displayed peak height equals the FFT bin at every width and scale");
        Check(floor, "columns without a prominent peak are unchanged");

        double[] narrow = Edges(900, false);
        int column = Enumerable.Range(0, 900).First(x => apex >= narrow[x] && apex < narrow[x + 1]);
        double before = SpectrumDisplay.BandAverage(tone, narrow[column], narrow[column + 1]);
        Console.WriteLine("900 px column at 16 kHz: average {0:0.0} dB, displayed {1:0.0} dB", before, tone[apex]);
        Check(tone[apex] - before > 20.0, "plain averaging would have hidden the tone");

        // A low-pass cliff is not a peak, even with ripple right below it.
        var cliff = new float[8193];
        var random = new Random(1);
        for (int i = 0; i < cliff.Length; i++)
            cliff[i] = (float)((i < 5944 ? -60.0 : -120.0) + random.NextDouble());
        Check(SpectrumDisplay.FindProminentPeaks(cliff, binHz).Length == 0, "a low-pass edge is not a peak");

        // A peak 7 dB above the background stays averaged, 9 dB is kept.
        var flat = Enumerable.Repeat(-90f, 8193).ToArray();
        flat[3000] = -83f; flat[5000] = -81f;
        Check(SpectrumDisplay.FindProminentPeaks(flat, binHz).SequenceEqual(new[] { 5000 }), "8 dB threshold");

        bool columns = true;
        foreach (double scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
            for (int dips = 200; dips <= 3840; dips++)
            {
                int pixels = (int)Math.Ceiling(dips * scale);
                for (int c = 0; c < pixels; c++)
                {
                    double left = c * ((double)dips / pixels);
                    columns &= SpectrumDisplay.PixelColumn(left, dips, pixels) == c;
                }
            }
        Check(columns, "the left edge of every pixel column maps to that column");

        Check(tone.SequenceEqual(original), "source spectrum is not modified");
        return failures == 0 ? 0 : 1;
    }
}
'''


def analyzer_spectrum(tone_hz: float | None, windows: int = 64) -> np.ndarray:
    """dBFS spectrum of noise (plus a tone), through the analyzer's own FFT code."""
    rng = np.random.default_rng(7)
    total = aw_frequency._SpectrumSum(FFT)
    for index in range(windows):
        signal = rng.normal(0.0, 0.01, FFT).astype(np.float32)
        if tone_hz is not None:
            n = np.arange(FFT) + index * FFT
            bin_hz = SR / FFT
            exact = round(tone_hz / bin_hz) * bin_hz
            signal += (0.05 * np.sin(2 * np.pi * exact * n / SR)).astype(np.float32)
        total.add(np.column_stack((signal, signal)))
    power = total.power_sum[0] / total.processed_windows
    return (10.0 * np.log10(np.maximum(power, 1e-20))).astype("<f4")


def main() -> int:
    if shutil.which("dotnet") is None:
        print("FAIL the .NET SDK (dotnet) is required")
        return 1
    framework = "net472" if os.name == "nt" else "net8.0"
    with tempfile.TemporaryDirectory(prefix="aw_spectrum_") as temp:
        work = pathlib.Path(temp)
        shutil.copy(root / "AWLauncher" / "SpectrumDisplay.cs", work)
        (work / "Program.cs").write_text(HARNESS, encoding="utf-8")
        (work / "Harness.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
            f"<TargetFramework>{framework}</TargetFramework><LangVersion>latest</LangVersion>"
            "</PropertyGroup></Project>", encoding="utf-8")
        if os.name != "nt":
            # net8.0 needs no packages; stay offline.
            (work / "NuGet.config").write_text(
                "<configuration><packageSources><clear/></packageSources></configuration>", encoding="utf-8")
        analyzer_spectrum(16_000.0).tofile(work / "tone.f32")
        analyzer_spectrum(None).tofile(work / "noise.f32")
        build = subprocess.run(["dotnet", "build", "-c", "Release", "--nologo", "-o", "out"],
                               cwd=work, capture_output=True, text=True, errors="replace")
        if build.returncode != 0:
            print(build.stdout + build.stderr)
            return 1
        program = (["out/Harness.exe"] if os.name == "nt" else ["dotnet", "out/Harness.dll"])
        program[-1] = str(work / program[-1])
        return subprocess.run(program + ["tone.f32", "noise.f32"], cwd=work).returncode


if __name__ == "__main__":
    raise SystemExit(main())
