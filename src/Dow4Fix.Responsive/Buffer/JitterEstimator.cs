using System;
using Dow4Fix.Responsive.Core;

namespace Dow4Fix.Responsive.Buffer
{
    internal struct JitterStats
    {
        public bool Valid;
        public int Samples;
        /// <summary>Estimated seconds per simulation tick (slope of arrival time vs tick). INFERRED from arrivals.</summary>
        public double TickSec;
        /// <summary>Residual arrival lateness percentiles, seconds, relative to the 1st percentile.</summary>
        public double P50, P95, P99;
        /// <summary>P99 - P1 of lateness residuals, seconds. The buffer depth that would have covered 99% of arrivals.</summary>
        public double Span;
        /// <summary>Largest gap between consecutive frame arrivals in the window, ms (MEASURED).</summary>
        public double MaxGapMs;
    }

    /// <summary>
    /// Estimates network/server jitter from frame arrival times and their tick numbers.
    ///
    /// Model: arrival_time(tick) = a + b * tick + lateness. A least-squares fit over a sliding window gives
    /// b (seconds per tick) and absorbs clock offset and drift; the residual distribution is the jitter.
    /// This is the standard playout-buffer approach (same idea as RTP interarrival jitter, but percentile-based).
    ///
    /// Thread-safety: OnArrival may be called from a non-main thread (the thread that calls
    /// AdaptiveVariableDelayPlaybackPolicy.Store is not established). All access is under a lock.
    /// </summary>
    internal sealed class JitterEstimator
    {
        private readonly object _lock = new object();
        private readonly double[] _t;     // arrival, seconds since window origin
        private readonly int[] _tick;
        private readonly double[] _resid;
        private readonly RollingWindow _residWindow;
        private int _next, _count;
        private long _origin;
        private bool _haveOrigin;
        private int _lastTick = int.MinValue;
        private long _lastArrival;
        private double _maxGapMs;
        private long _resetCount;
        private long _tickGaps, _totalArrivals, _lastArrivalTs;

        /// <summary>Frames whose tick was more than one after the previous frame's (MEASURED; whether the server
        /// ever legitimately skips ticks is not established, so read this as a diagnostic, not as proof of loss).</summary>
        public long TickGaps => System.Threading.Interlocked.Read(ref _tickGaps);
        /// <summary>All frames ever recorded (monotonic, never reset).</summary>
        public long TotalArrivals => System.Threading.Interlocked.Read(ref _totalArrivals);
        /// <summary>Clock timestamp of the latest frame arrival (0 = none yet).</summary>
        public long LastArrivalTs => System.Threading.Interlocked.Read(ref _lastArrivalTs);

        public JitterEstimator(int capacity = 512)
        {
            _t = new double[capacity];
            _tick = new int[capacity];
            _resid = new double[capacity];
            _residWindow = new RollingWindow(capacity);
        }

        public long ResetCount { get { lock (_lock) return _resetCount; } }

        public void Reset()
        {
            lock (_lock) ResetNoLock();
        }

        private void ResetNoLock()
        {
            _next = 0; _count = 0; _haveOrigin = false; _lastTick = int.MinValue; _maxGapMs = 0;
            _resetCount++;
        }

        /// <summary>Record a frame arrival. timestamp from Clock.Now.</summary>
        public void OnArrival(long timestamp, int tick)
        {
            lock (_lock)
            {
                // Tick went backwards or jumped absurdly: new match, reconnect, or deserialization. Start over.
                if (_lastTick != int.MinValue && (tick <= _lastTick - 1 || tick - _lastTick > 100000)) ResetNoLock();
                if (_lastTick != int.MinValue && tick == _lastTick) return; // duplicate tick, ignore
                if (_lastTick != int.MinValue && tick > _lastTick + 1) System.Threading.Interlocked.Increment(ref _tickGaps);
                System.Threading.Interlocked.Increment(ref _totalArrivals);
                System.Threading.Interlocked.Exchange(ref _lastArrivalTs, timestamp);

                if (!_haveOrigin) { _origin = timestamp; _haveOrigin = true; }
                else
                {
                    double gap = Clock.ToMs(timestamp - _lastArrival);
                    if (gap > 30000) { ResetNoLock(); _origin = timestamp; _haveOrigin = true; }
                    else if (gap > _maxGapMs) _maxGapMs = gap;
                }
                _lastArrival = timestamp;
                _lastTick = tick;

                _t[_next] = Clock.ToSec(timestamp - _origin);
                _tick[_next] = tick;
                _next = (_next + 1) % _t.Length;
                if (_count < _t.Length) _count++;
            }
        }

        /// <summary>Recompute statistics over the current window. Call at most a few times per second.</summary>
        public JitterStats Compute(int minSamples = 48)
        {
            lock (_lock)
            {
                var s = new JitterStats { Samples = _count, MaxGapMs = _maxGapMs };
                _maxGapMs = 0; // gap is "since last Compute"
                if (_count < minSamples) return s;

                int t0 = int.MaxValue, t1 = int.MinValue;
                for (int i = 0; i < _count; i++) { if (_tick[i] < t0) t0 = _tick[i]; if (_tick[i] > t1) t1 = _tick[i]; }
                if (t1 - t0 < minSamples / 2) return s;

                // Least squares, x relative to t0 for numerical stability.
                double sx = 0, sy = 0, sxx = 0, sxy = 0;
                for (int i = 0; i < _count; i++)
                {
                    double x = _tick[i] - t0, y = _t[i];
                    sx += x; sy += y; sxx += x * x; sxy += x * y;
                }
                double n = _count;
                double den = n * sxx - sx * sx;
                if (den <= 0) return s;
                double b = (n * sxy - sx * sy) / den;
                double a = (sy - b * sx) / n;
                if (!(b > 0.002 && b < 2.0)) return s; // implausible tick duration: refuse to guess

                _residWindow.Clear();
                for (int i = 0; i < _count; i++)
                {
                    double r = _t[i] - (a + b * (_tick[i] - t0));
                    _resid[i] = r;
                    _residWindow.Add(r);
                }
                double p1 = _residWindow.Percentile(1);
                s.TickSec = b;
                s.P50 = _residWindow.Percentile(50) - p1;
                s.P95 = _residWindow.Percentile(95) - p1;
                s.P99 = _residWindow.Percentile(99) - p1;
                s.Span = s.P99;
                s.Valid = true;
                return s;
            }
        }
    }
}
