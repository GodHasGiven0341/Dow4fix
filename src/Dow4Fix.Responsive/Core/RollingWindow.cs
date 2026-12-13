using System;

namespace Dow4Fix.Responsive.Core
{
    /// <summary>
    /// Fixed-capacity ring of samples with exact percentiles over the current contents.
    /// No allocation after construction. Not thread-safe; callers lock if needed.
    /// Percentile queries sort a preallocated scratch copy (O(n log n), n &lt;= capacity),
    /// so call them at most a few times per second, not per sample.
    /// </summary>
    internal sealed class RollingWindow
    {
        private readonly double[] _ring;
        private readonly double[] _scratch;
        private int _next;
        private int _count;
        private bool _sortedValid;

        public RollingWindow(int capacity)
        {
            if (capacity < 2) throw new ArgumentOutOfRangeException(nameof(capacity));
            _ring = new double[capacity];
            _scratch = new double[capacity];
        }

        public int Count => _count;
        public int Capacity => _ring.Length;

        public void Add(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return;
            _ring[_next] = value;
            _next = (_next + 1) % _ring.Length;
            if (_count < _ring.Length) _count++;
            _sortedValid = false;
        }

        public void Clear()
        {
            _next = 0;
            _count = 0;
            _sortedValid = false;
        }

        /// <summary>Percentile in [0,100] using nearest-rank on the sorted window. NaN if empty.</summary>
        public double Percentile(double p)
        {
            if (_count == 0) return double.NaN;
            EnsureSorted();
            if (p <= 0) return _scratch[0];
            if (p >= 100) return _scratch[_count - 1];
            int rank = (int)Math.Ceiling(p / 100.0 * _count) - 1;
            if (rank < 0) rank = 0;
            if (rank >= _count) rank = _count - 1;
            return _scratch[rank];
        }

        public double Max()
        {
            if (_count == 0) return double.NaN;
            double m = double.MinValue;
            for (int i = 0; i < _count; i++) if (_ring[i] > m) m = _ring[i];
            return m;
        }

        public double Mean()
        {
            if (_count == 0) return double.NaN;
            double s = 0;
            for (int i = 0; i < _count; i++) s += _ring[i];
            return s / _count;
        }

        private void EnsureSorted()
        {
            if (_sortedValid) return;
            Array.Copy(_ring, _scratch, _count);
            Array.Sort(_scratch, 0, _count);
            _sortedValid = true;
        }
    }
}
