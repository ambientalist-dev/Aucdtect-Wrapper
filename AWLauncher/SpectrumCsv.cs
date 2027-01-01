// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Globalization;
using System.IO;

namespace AWLauncherWpf
{
    // CSV export of the computed spectrum: one row per FFT bin, DC and Nyquist included.
    // No WPF dependency, so that tests/test_spectrum_csv.py can compile and run it.
    internal static class SpectrumCsv
    {
        // The Hann window of aw_frequency.py. Change both together.
        internal const string WindowFunction = "Hann";

        internal const string Header = "Bin Index,Frequency (Hz),Left (dBFS),Right (dBFS),Combined (dBFS)," +
            "Sample Rate (Hz),FFT Size,Window Count,Window Function";

        // "Combined" of the chart: the mean POWER of both channels, not the mean of dB values.
        internal static float CombineDb(float leftDb, float rightDb, double minDb, double maxDb)
        {
            double leftPower = Math.Pow(10.0, leftDb / 10.0);
            double rightPower = Math.Pow(10.0, rightDb / 10.0);
            double power = Math.Max(1e-20, (leftPower + rightPower) * 0.5);
            return (float)Math.Max(minDb, Math.Min(maxDb, 10.0 * Math.Log10(power)));
        }

        // The analysis parameters repeat on every row, so that the file stays one plain
        // rectangular table for Excel, Python and any other CSV reader.
        internal static void Write(TextWriter writer, int sampleRate, int fftSize, int windowCount,
                                   float[] left, float[] right, float[] combined)
        {
            if (left == null || right == null || combined == null ||
                left.Length != right.Length || left.Length != combined.Length)
                throw new ArgumentException("The channel arrays must have the same length.");

            CultureInfo invariant = CultureInfo.InvariantCulture;
            string parameters = string.Format(invariant, ",{0},{1},{2},{3}",
                sampleRate, fftSize, windowCount, WindowFunction);

            writer.NewLine = "\r\n"; // RFC 4180
            writer.WriteLine(Header);
            for (int bin = 0; bin < left.Length; bin++)
            {
                double frequency = bin * (double)sampleRate / fftSize;
                // G17 / G9 restore the exact double / float when read back.
                writer.WriteLine(string.Concat(
                    bin.ToString(invariant), ",",
                    frequency.ToString("G17", invariant), ",",
                    left[bin].ToString("G9", invariant), ",",
                    right[bin].ToString("G9", invariant), ",",
                    combined[bin].ToString("G9", invariant),
                    parameters));
            }
        }
    }
}
