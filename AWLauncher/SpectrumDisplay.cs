// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;

namespace AWLauncherWpf
{
    // How an FFT spectrum (dB per bin) is reduced to one value per screen column.
    // Display only: the source array is never modified. No WPF dependency, so that
    // tests/test_spectrum_display.py can compile and run this file on its own.
    internal static class SpectrumDisplay
    {
        // A peak must stand this far above the median of BOTH of its flanks.
        // Lower values start to pick up ordinary noise ripple in very short tracks.
        internal const double PeakProminenceDb = 8.0;
        // Flank length: 100 Hz, but at least 16 bins for the small FFT sizes.
        private const double FlankHz = 100.0;
        private const int MinFlankBins = 16;
        // Bins next to the apex belong to the Hann main lobe, not to the background.
        private const int MainLobeBins = 2;

        // Ascending indices of the prominent narrow local maxima.
        internal static int[] FindProminentPeaks(float[] values, double binHz)
        {
            var peaks = new List<int>();
            if (values == null || values.Length < 3 || !(binHz > 0.0)) return peaks.ToArray();

            int flank = Math.Max(MinFlankBins, (int)Math.Round(FlankHz / binHz));
            var scratch = new float[flank];
            // Bin 0 is DC: never a peak and not part of any background.
            for (int i = 2; i < values.Length - 1; i++)
            {
                if (values[i] < values[i - 1] || values[i] <= values[i + 1]) continue;

                double left = Median(values, i - MainLobeBins - flank, i - MainLobeBins - 1, scratch);
                double right = Median(values, i + MainLobeBins + 1, i + MainLobeBins + flank, scratch);
                // Requiring both flanks rejects the edge of a low-pass cutoff. Next to
                // DC or Nyquist only one flank may exist.
                double background = double.IsNaN(left) ? right
                    : (double.IsNaN(right) ? left : Math.Max(left, right));
                if (values[i] - background >= PeakProminenceDb) peaks.Add(i);
            }
            return peaks.ToArray();
        }

        private static double Median(float[] values, int first, int last, float[] scratch)
        {
            first = Math.Max(1, first);
            last = Math.Min(values.Length - 1, last);
            int count = last - first + 1;
            if (count <= 0) return double.NaN;
            Array.Copy(values, first, scratch, 0, count);
            Array.Sort(scratch, 0, count);
            return (scratch[(count - 1) / 2] + (double)scratch[count / 2]) * 0.5;
        }

        // Pixel column under an x offset from the left edge of the plot.
        internal static int PixelColumn(double offset, double plotWidth, int pixelWidth)
        {
            // (k / width) * width can come out just below k, which picked the column to the left.
            int column = (int)Math.Floor(offset / plotWidth * pixelWidth + 1e-9);
            return Math.Max(0, Math.Min(pixelWidth - 1, column));
        }

        // Value of the column covering [bin0, bin1), in fractional bins.
        internal static double ValueForBand(float[] values, int[] peaks, double bin0, double bin1)
        {
            double value = BandAverage(values, bin0, bin1);

            // Each peak bin belongs to exactly one of the adjacent half-open bands.
            int index = Array.BinarySearch(peaks, (int)Math.Ceiling(bin0));
            if (index < 0) index = ~index;
            for (; index < peaks.Length && peaks[index] < bin1; index++)
                value = Math.Max(value, values[peaks[index]]);
            return value;
        }

        // Direct C# equivalent of Audacity's SpectrumAnalyst::GetProcessedValue().
        // A band narrower than one FFT bin uses cubic interpolation at its midpoint.
        // Wider bands average the covered bins, including fractional edge-bin weights.
        internal static double BandAverage(float[] values, double bin0, double bin1)
        {
            double binWidth = bin1 - bin0;
            double value = 0.0;

            if (binWidth < 1.0)
            {
                double binMid = (bin0 + bin1) / 2.0;
                int index = (int)binMid - 1;
                if (index < 1)
                    index = 1;
                if (index >= values.Length - 3)
                    index = Math.Max(0, values.Length - 4);

                value = CubicInterpolate(values[index], values[index + 1],
                    values[index + 2], values[index + 3], binMid - index);
            }
            else
            {
                if (bin0 < 0.0)
                    bin0 = 0.0;
                if (bin1 >= values.Length)
                    bin1 = values.Length - 1.0;

                int first = (int)bin0;
                int last = (int)bin1;
                if (last > first)
                    value += values[first] * (first + 1.0 - bin0);

                bin0 = 1.0 + (int)bin0;
                while (bin0 < (int)bin1)
                {
                    value += values[(int)bin0];
                    bin0 += 1.0;
                }

                value += values[last] * (bin1 - last);
                value /= binWidth;
            }

            return value;
        }

        private static double CubicInterpolate(double y0, double y1, double y2, double y3, double x)
        {
            double a = y0 / -6.0 + y1 / 2.0 - y2 / 2.0 + y3 / 6.0;
            double b = y0 - 5.0 * y1 / 2.0 + 2.0 * y2 - y3 / 2.0;
            double c = -11.0 * y0 / 6.0 + 3.0 * y1 - 1.5 * y2 + y3 / 3.0;
            double d = y0;
            double xx = x * x;
            double xxx = xx * x;
            return a * xxx + b * xx + c * x + d;
        }
    }
}
