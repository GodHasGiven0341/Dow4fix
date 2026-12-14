using System;
using System.Collections.Generic;
using System.Globalization;

namespace Dow4Fix.Responsive.Trace
{
    /// <summary>
    /// 3.2.5. Percentiles for the pipeline's human-readable summary only. Results equal PipelineRules.Fmt(PipelineRules.Pct(list, p)) once formatted.
    /// Values from 0 to 5000 ms are counted in 0.1 ms bins: a 100-bin block is allocated the first time one of its values arrives.
    /// Negative, NaN and over-5000 values are kept exactly in a small list, sorted only when a percentile is asked for.
    /// Not thread-safe: the owner holds Pipeline._lk for Add, Clear and Pct. Never use the results for CSV, playback or control.
    /// Based on Astra's Study 02 DisplaySeries; the rare out-of-range values use a sorted list instead of its AVL tree.
    /// </summary>
    internal sealed class DisplayQuantiles
    {
        private const int BlockSize = 100, Blocks = 501;     // 501 blocks x 100 bins x 0.1 ms = 0 .. 5000.0 ms
        internal const double MaxBinned = 5000;
        private readonly int[][] _bins = new int[Blocks][];
        private readonly int[] _totals = new int[Blocks];
        private readonly List<double> _other = new List<double>();
        private bool _otherSorted = true;
        private int _otherLow;                               // values in _other that sort before all bins (negative or NaN)

        internal int Count { get; private set; }

        internal void Clear()
        {
            for (int b = 0; b < Blocks; b++)
                if (_totals[b] != 0) { Array.Clear(_bins[b], 0, BlockSize); _totals[b] = 0; }
            _other.Clear(); _otherSorted = true; _otherLow = 0;
            Count = 0;
        }

        internal void Add(double x)
        {
            Count++;
            if (!(x >= 0) || x > MaxBinned) { _other.Add(x); _otherSorted = false; return; }
            int u = Unit(x);
            int b = u / BlockSize;
            var block = _bins[b] ?? (_bins[b] = new int[BlockSize]);
            block[u % BlockSize]++;
            _totals[b]++;
        }

        /// <summary>The value in tenths of a millisecond, rounded exactly as PipelineRules.Fmt rounds it for display.</summary>
        internal static int Unit(double x)
        {
            double s = x * 10.0 + 0.5;
            // Close to a display midpoint: let the runtime's own formatter decide, so ties round exactly as the original summary did.
            if (Math.Abs(s - Math.Round(s)) < 1e-6)
                return (int)Math.Round(double.Parse(PipelineRules.Fmt(x), CultureInfo.InvariantCulture) * 10.0);
            return (int)s;
        }

        /// <summary>Same rank as PipelineRules.Pct: index round(p/100 * (n-1)), clamped.</summary>
        internal double Pct(double p)
        {
            if (Count == 0) return double.NaN;
            int k = (int)Math.Round(p / 100.0 * (Count - 1));
            k = Math.Max(0, Math.Min(Count - 1, k));
            if (!_otherSorted)
            {
                _other.Sort();
                _otherSorted = true;
                _otherLow = 0;
                while (_otherLow < _other.Count && !(_other[_otherLow] >= 0)) _otherLow++;
            }
            if (k < _otherLow) return _other[k];
            int binned = Count - _other.Count;
            if (k >= _otherLow + binned) return _other[k - binned];
            k -= _otherLow;
            for (int b = 0; b < Blocks; b++)
            {
                if (k >= _totals[b]) { k -= _totals[b]; continue; }
                var block = _bins[b];
                for (int j = 0; j < BlockSize; j++)
                {
                    k -= block[j];
                    if (k < 0) return (b * BlockSize + j) / 10.0;
                }
            }
            throw new InvalidOperationException("DisplayQuantiles rank out of range");
        }
    }
}
