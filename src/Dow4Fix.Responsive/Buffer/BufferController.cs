using System;

namespace Dow4Fix.Responsive.Buffer
{
    internal enum ControllerState
    {
        /// <summary>Collecting data. Native parameters are in force.</summary>
        Warmup,
        /// <summary>Floor at or below LowLatencyFloor: steady connection.</summary>
        LowLatency,
        /// <summary>Floor above LowLatencyFloor: some jitter, still adapting.</summary>
        Balanced,
        /// <summary>Frames were available but the simulation did not advance (client/simulation load). Ceiling off.</summary>
        HighLoad,
        /// <summary>Playback ran out of frames. Floor raised, ceiling off, native reduce period.</summary>
        Recovery,
        /// <summary>Gave control back to the game for the rest of this match.</summary>
        Native,
    }

    internal sealed class ControllerSettings
    {
        public double FloorMinSec = 0.04;
        public double FloorMaxSec = 0.30;
        public double SafetyMarginSec = 0.015;
        public double FrameAllowanceMaxSec = 0.05;
        public double HoldSec = 8.0;
        public double ReleaseRateSecPerSec = 0.010;   // floor comes down at most 10 ms per second
        public double HysteresisSec = 0.005;
        public double StarvationStepSec = 0.020;
        public double RecoverySec = 15.0;
        public double HighLoadSec = 10.0;
        public double StablePeriodSec = 1.5;
        public double ThresholdMinSec = 0.02;
        public double LowLatencyFloorSec = 0.08;
        /// <summary>Which arrival-lateness percentile the floor must cover: 99 (fewer pauses) or 95 (lower delay).</summary>
        public int CoverPercentile = 99;
        public bool CeilingEnabled = false;
        public double CeilingHeadroomSec = 0.06;
        public double WarmupSec = 15.0;
        public int WarmupSamples = 96;
        public int FallbackStarvationsPerMinute = 8;
        public int MaxTransitionsPerMinute = 20;
    }

    /// <summary>Native values captured from the live policy before the mod writes anything.</summary>
    internal struct NativeParams
    {
        public float MinDelay, ReducePeriod, ReduceThreshold;
        public bool Captured;
    }

    /// <summary>What the controller wants written to the native policy.</summary>
    internal struct ControllerOutput
    {
        public double Floor;          // -> _minDelay
        public double ReducePeriod;   // -> _delayReducePeriod
        public double ReduceThreshold;// -> _delayReduceThreshold
        public double Ceiling;        // upper bound for _targetDelay; +inf = none
        public ControllerState State;
        public bool WriteParams;      // false = leave native values in place
    }

    /// <summary>
    /// Supervisory controller for the game's own adaptive playback buffer.
    ///
    /// Design choice: the game's controller (AdaptiveVariableDelayPlaybackPolicy) stays in charge of the target
    /// delay from frame to frame. This controller only moves its *inputs* (minimum delay and the shrink rules),
    /// based on measured jitter. It never pushes the target down below what the game asked for, unless the optional
    /// ceiling is enabled, and even then only while conditions are measured as stable.
    /// That removes the repeated "native raises / mod clamps" fight of the 1.0 plugin.
    ///
    /// Attack/release: the floor rises at once when jitter or starvation demands it, and falls slowly
    /// (rate-limited, after a hold time, with hysteresis), so it cannot oscillate faster than the release rate allows.
    ///
    /// Pure logic: no game types. Time is passed in (seconds, monotonic) so it can be simulated offline.
    /// </summary>
    internal sealed class BufferController
    {
        private readonly ControllerSettings _s;
        private NativeParams _native;
        private double _start = double.NaN;
        private double _lastUpdate = double.NaN;
        private double _floor;
        private double _holdUntil;
        private double _recoveryUntil;
        private double _highLoadUntil;
        private ControllerState _state = ControllerState.Warmup;
        private string _nativeReason = "";

        private readonly double[] _starvations = new double[64];
        private int _starvationNext, _starvationCount;
        private readonly double[] _transitions = new double[64];
        private int _transitionNext, _transitionCount;

        public BufferController(ControllerSettings settings) { _s = settings; }

        public ControllerState State => _state;
        public double Floor => _floor;
        public string NativeReason => _nativeReason;
        public NativeParams Native => _native;
        public long TransitionsTotal { get; private set; }

        public void Reset(NativeParams native)
        {
            _native = native;
            _start = double.NaN;
            _lastUpdate = double.NaN;
            _floor = native.Captured ? native.MinDelay : 0.15;
            _holdUntil = _recoveryUntil = _highLoadUntil = 0;
            _state = ControllerState.Warmup;
            _nativeReason = "";
            _starvationCount = _starvationNext = 0;
            _transitionCount = _transitionNext = 0;
        }

        /// <summary>Force native control for the rest of this match (errors, verification failure, user request).</summary>
        public void GiveUp(double now, string reason)
        {
            if (_state == ControllerState.Native) return;
            _nativeReason = reason;
            SetState(now, ControllerState.Native);
        }

        /// <summary>Playback stalled with an empty buffer (MEASURED: tick did not advance, no frames queued).</summary>
        public void OnNetworkStarvation(double now)
        {
            if (_state == ControllerState.Native) return;
            _starvations[_starvationNext] = now;
            _starvationNext = (_starvationNext + 1) % _starvations.Length;
            if (_starvationCount < _starvations.Length) _starvationCount++;

            if (CountSince(_starvations, _starvationCount, now - 60.0) >= _s.FallbackStarvationsPerMinute)
            {
                GiveUp(now, "starved " + _s.FallbackStarvationsPerMinute + "+ times in 60 s even with adaptive floor");
                return;
            }
            if (_state == ControllerState.Warmup) return; // native is in charge during warmup

            _floor = Math.Min(_s.FloorMaxSec, _floor + _s.StarvationStepSec);
            _recoveryUntil = now + _s.RecoverySec;
            _holdUntil = _recoveryUntil + _s.HoldSec;
            SetState(now, ControllerState.Recovery);
        }

        /// <summary>Playback stalled while frames were queued (MEASURED): simulation or client could not keep up.</summary>
        public void OnSimulationStall(double now)
        {
            if (_state == ControllerState.Native || _state == ControllerState.Warmup) return;
            _highLoadUntil = now + _s.HighLoadSec;
            if (_state != ControllerState.Recovery) SetState(now, ControllerState.HighLoad);
        }

        public ControllerOutput Update(double now, in JitterStats jitter, double frameTimeP95Sec)
        {
            if (double.IsNaN(_start)) _start = now;
            double dt = double.IsNaN(_lastUpdate) ? 0 : Math.Max(0, now - _lastUpdate);
            _lastUpdate = now;

            if (_state == ControllerState.Native || !_native.Captured)
                return NativeOutput();

            if (_state == ControllerState.Warmup)
            {
                if (now - _start < _s.WarmupSec || !jitter.Valid || jitter.Samples < _s.WarmupSamples)
                    return NativeOutput();
                // Leave warmup at the native floor; the release logic brings it down gradually.
                _floor = _native.MinDelay;
                _holdUntil = now + _s.HoldSec;
                SetState(now, ControllerState.Balanced);
            }

            if (CountSince(_transitions, _transitionCount, now - 60.0) > _s.MaxTransitionsPerMinute)
            {
                GiveUp(now, "more than " + _s.MaxTransitionsPerMinute + " state changes in 60 s");
                return NativeOutput();
            }

            // Desired floor: measured jitter span + margin + one client frame of slack (playback drains per frame).
            double frameAllowance = double.IsNaN(frameTimeP95Sec) ? 0.017 : Math.Min(_s.FrameAllowanceMaxSec, Math.Max(0, frameTimeP95Sec));
            double desired = _floor;
            if (jitter.Valid)
                desired = Clamp((_s.CoverPercentile <= 95 ? jitter.P95 : jitter.P99) + _s.SafetyMarginSec + frameAllowance, _s.FloorMinSec, _s.FloorMaxSec);

            if (desired > _floor + _s.HysteresisSec)
            {
                _floor = desired;                 // attack: immediately
                _holdUntil = now + _s.HoldSec;
            }
            else if (desired < _floor - _s.HysteresisSec && now >= _holdUntil)
            {
                _floor = Math.Max(desired, _floor - _s.ReleaseRateSecPerSec * dt); // release: rate-limited
            }

            // State bookkeeping.
            if (_state == ControllerState.Recovery && now >= _recoveryUntil) SetState(now, Label());
            else if (_state == ControllerState.HighLoad && now >= _highLoadUntil) SetState(now, Label());
            else if (_state == ControllerState.LowLatency || _state == ControllerState.Balanced)
            {
                var l = Label();
                if (l != _state) SetState(now, l);
            }

            bool cautious = _state == ControllerState.Recovery || _state == ControllerState.HighLoad;
            double threshold = jitter.Valid
                ? Clamp(0.5 * jitter.Span, _s.ThresholdMinSec, Math.Max(_s.ThresholdMinSec, _native.ReduceThreshold))
                : _native.ReduceThreshold;

            return new ControllerOutput
            {
                WriteParams = true,
                State = _state,
                Floor = _floor,
                ReducePeriod = cautious ? Math.Max(_native.ReducePeriod, _s.StablePeriodSec) : _s.StablePeriodSec,
                ReduceThreshold = cautious ? _native.ReduceThreshold : threshold,
                Ceiling = (_s.CeilingEnabled && !cautious) ? _floor + _s.CeilingHeadroomSec : double.PositiveInfinity,
            };
        }

        private ControllerState Label() =>
            _floor <= _s.LowLatencyFloorSec ? ControllerState.LowLatency : ControllerState.Balanced;

        private ControllerOutput NativeOutput() => new ControllerOutput
        {
            WriteParams = false,
            State = _state,
            Floor = _native.MinDelay,
            ReducePeriod = _native.ReducePeriod,
            ReduceThreshold = _native.ReduceThreshold,
            Ceiling = double.PositiveInfinity,
        };

        private void SetState(double now, ControllerState next)
        {
            if (next == _state) return;
            _state = next;
            TransitionsTotal++;
            _transitions[_transitionNext] = now;
            _transitionNext = (_transitionNext + 1) % _transitions.Length;
            if (_transitionCount < _transitions.Length) _transitionCount++;
        }

        private static int CountSince(double[] ring, int count, double since)
        {
            int n = 0;
            for (int i = 0; i < count; i++) if (ring[i] >= since) n++;
            return n;
        }

        private static double Clamp(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);
    }
}
