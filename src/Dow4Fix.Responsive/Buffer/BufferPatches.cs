using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Dow4Fix.Responsive.Core;
using Dow4Fix.Responsive.Diagnostics;
using HarmonyLib;
using Il2CppInterop.Runtime;
using KingArt.CommandStream.Playback;
using KingArt.CommandStream.Control;
using Dow4Fix.Responsive.Trace;
using Dow4Fix.Responsive.Movement;

namespace Dow4Fix.Responsive.Buffer
{
    /// <summary>
    /// Playback buffer measurement and control. Targets VERIFIED in KingArt.CommandStream.Public metadata:
    ///   AdaptiveVariableDelayPlaybackPolicy.Store(Frame frame)            - a server frame arrives
    ///   AdaptiveVariableDelayPlaybackPolicy.AdjustPlaybackDelay()         - the game's buffer decision (1 IL2CPP caller)
    ///   PlaybackBuffer.UpdateRemote(float deltaTime)                      - online per-frame playback step
    /// Fields read/written (all VERIFIED getters/setters): _minDelay, _delayReducePeriod, _delayReduceThreshold,
    /// _targetDelay; read only: PlaybackBuffer._policy, _receiver, _tick; IPlaybackPolicy.RemainingFramesCount,
    /// PlaybackSpeed; ICommandReceiver.StatusProvider.IsValid / LastInvalidTick / StatusMessage; Frame.Tick.
    ///
    /// The native algorithm inside AdjustPlaybackDelay is NOT visible in these assemblies (IL2CPP wrappers only).
    /// This code therefore treats it as a black box: it sets its inputs and observes its output.
    /// </summary>
    internal static class BufferPatches
    {
        private static readonly object _lock = new object();
        private static readonly JitterEstimator Jitter = new JitterEstimator(512);
        private static BufferController _controller;
        // 3.1: the same controller in shadow mode (computes, never writes) when Mode is not Adaptive.
        private static BufferController _shadow;
        internal static double ShadowFloorMs = double.NaN;
        internal static int LastRemainingAtArrival = -1;
        // 3.1 starvation measurement from the proven Store hook (works without the playback monitor):
        internal static int EmptyAtArrival, DryEpisodes;
        internal static double MinRemainSeen = double.PositiveInfinity;
        private static bool _wasDry;
        private static ControllerOutput _out;
        private static IntPtr _policyPtr;
        private static NativeParams _native;
        private static bool _wroteParams;
        private static volatile bool _restorePending;
        private static bool _legacyLogged;
        private static bool _capping;

        // stall tracking (main thread)
        private static int _lastTick = int.MinValue;
        private static long _lastTickChange;
        private static bool _inStall;
        private static long _stallStart;
        private static long _lastUpdateRemote, _lastCompute, _lastVerify;
        // stall forensics
        private static int _stallQueuedStart, _stallQueuedMax;
        private static long _stallArrivalsStart;
        private static double _stallLastArrivalAgeMs;
        private static bool _stallClassNetwork, _stallLongWarned;
        private static long _startTs;

        internal static long TickGaps => Jitter.TickGaps;

        /// <summary>True when PlaybackMonitorPatches (UpdateRemote) is installed. Otherwise the controller is
        /// driven from AdjustPlaybackDelay, a hook 1.0 already ran in real matches.</summary>
        internal static bool MonitorInstalled;
        private static long _lastAdjustCompute;

        internal static void Init()
        {
            _startTs = Clock.Now;
            _controller = Settings.BufferModeValue == BufferMode.Adaptive ? new BufferController(Settings.BuildController()) : null;
            _shadow = _controller == null && Settings.ShadowController.Value ? new BufferController(Settings.BuildController()) : null;
            Telemetry.BufferModeName = Settings.BufferModeValue.ToString();
        }

        private static double NowSec(long ts) => Clock.ToSec(ts - _startTs);

        /// <summary>
        /// Match ended or selection manager cleaned up. The captured game values are deliberately kept:
        /// if this fires mid-match (not established either way), forgetting the policy would make the next
        /// EnsurePolicy capture this plugin's own written values as "game defaults". A new match creates a new
        /// policy object, which EnsurePolicy detects by pointer and captures fresh.
        /// </summary>
        internal static void OnMatchBoundary()
        {
            LastPolicy = null;
            _capping = false;
            Jitter.Reset();
            _lastTick = int.MinValue;
            _inStall = false;
            Telemetry.CurrentlyStalled = false;
            _wasDry = false;
            LastRemainingAtArrival = -1;
            if (_shadow != null) _shadow = new BufferController(Settings.BuildController());   // fresh warmup each match
        }

        // ------------------------------------------------------------------ Store

        [HarmonyPatch(typeof(AdaptiveVariableDelayPlaybackPolicy), "Store")]
        [HarmonyPrefix]
        private static void StorePrefix(AdaptiveVariableDelayPlaybackPolicy __instance, Frame frame)
        {
            // Wrapper: a game update that renames a member makes StorePrefix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.BufferObserve)) return;
            try { StorePrefix_Body(__instance, frame); }
            catch (Exception e) { Features.Fail(Feature.BufferObserve, "StorePrefix", e); Features.Fail(Feature.BufferControl, "StorePrefix", e); }
        }

        /// <summary>3.2.2: the policy that received the latest frame (read by the per-frame pipeline sample; read-only).</summary>
        internal static AdaptiveVariableDelayPlaybackPolicy LastPolicy;
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void StorePrefix_Body(AdaptiveVariableDelayPlaybackPolicy __instance, Frame frame)
        {
            if (!Features.On(Feature.BufferObserve)) return;
            LastPolicy = __instance;
            HangDetector.Enter("AdaptiveVariableDelayPlaybackPolicy.Store");
            try
            {
                long now = Clock.Now;
                EnsurePolicy(__instance);
                if (frame != null) Jitter.OnArrival(now, frame.Tick);
                Interlocked.Increment(ref Telemetry.Arrivals);
                if (!Features.HasFailed(Feature.Trace)) TraceArrival(__instance, frame, now);
                if (Settings.BufferModeValue == BufferMode.Legacy && Features.On(Feature.BufferControl)) LegacyStore(__instance);
            }
            catch (Exception e) { FailObserve("AdaptiveVariableDelayPlaybackPolicy.Store", e); }
            finally { HangDetector.Exit(); }
        }

        /// <summary>3.1: per-arrival measurement. Reads the policy's own state BEFORE this frame is stored:
        /// RemainingFramesCount (frames waiting), ReferenceTime - PlaybackTime (current playout delay),
        /// PlaybackSpeed, _timeSinceLastStore, _targetDelay, _minDelay, _minRemainingSinceDelayAdjustment and
        /// _framesSinceDelayAdjustment; and which of our MoveCommands this frame carries (Frame.Commands).
        /// A failure turns only the 3.1 trace off; buffer observation and control keep running.</summary>
        private static void TraceArrival(AdaptiveVariableDelayPlaybackPolicy p, Frame frame, long now)
        {
            try { TraceArrival_Body(p, frame, now); }
            catch (Exception e) { Features.Fail(Feature.Trace, "Store (trace)", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TraceArrival_Body(AdaptiveVariableDelayPlaybackPolicy p, Frame frame, long now)
        {
            if (!Features.On(Feature.Trace) || p == null) return;
            int rem = p.RemainingFramesCount;
            double delayMs = (p.ReferenceTime - p.PlaybackTime) * 1000.0;
            float speed = p.PlaybackSpeed;
            float sinceMs = p._timeSinceLastStore * 1000f;
            float minRemain = p._minRemainingSinceDelayAdjustment;
            int framesSinceAdj = p._framesSinceDelayAdjustment;
            LastRemainingAtArrival = rem;

            bool warm = Jitter.TotalArrivals > 32;           // ignore the start of a match
            if (warm && rem == 0) Interlocked.Increment(ref EmptyAtArrival);
            if (warm && minRemain < MinRemainSeen) MinRemainSeen = minRemain;
            bool dry = warm && minRemain <= 0f;
            if (dry && !_wasDry)
            {
                Interlocked.Increment(ref DryEpisodes);
                double t = NowSec(now);
                _controller?.OnNetworkStarvation(t);         // 3.1: lets Adaptive run without the playback monitor
                _shadow?.OnNetworkStarvation(t);
            }
            _wasDry = dry;

            int ourMoves = 0;
            int local = MoveProbePatches.LocalOperator;
            var cmds = frame?.Commands;
            if (cmds != null && local != int.MinValue)
            {
                int n = cmds.Count;
                for (int i = 0; i < n; i++)
                {
                    var c = cmds[i];
                    if (c == null || c.CommandId != CommandType.MoveCommand || c.OperatorId != local) continue;
                    ourMoves++;
                    MoveProbePatches.Probe.OnArrived(now, c.RequestId, frame.Tick);
                }
            }

            if (TraceWriter.TicksActive)
            {
                TraceWriter.Tick("A," + TraceWriter.Ms(now) + "," + (frame?.Tick ?? -1) + "," + rem + "," + TraceWriter.D(delayMs) + "," +
                                 ResearchTrace.Speed(speed) + "," + TraceWriter.D(sinceMs) + "," + TraceWriter.D(p._targetDelay * 1000.0) + "," +
                                 TraceWriter.D(p._minDelay * 1000.0) + "," + minRemain.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "," +
                                 framesSinceAdj + "," + ourMoves + "," + TraceWriter.D(ShadowFloorMs) + ResearchTrace.Risk(frame?.Tick ?? -1, now));
                Interlocked.Increment(ref TraceWriter.TickRows);
            }
        }

        // ------------------------------------------------------------------ AdjustPlaybackDelay

        [HarmonyPatch(typeof(AdaptiveVariableDelayPlaybackPolicy), "AdjustPlaybackDelay")]
        [HarmonyPrefix]
        private static void AdjustPrefix(AdaptiveVariableDelayPlaybackPolicy __instance)
        {
            // Wrapper: a game update that renames a member makes AdjustPrefix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.BufferObserve)) return;
            try { AdjustPrefix_Body(__instance); }
            catch (Exception e) { Features.Fail(Feature.BufferObserve, "AdjustPrefix", e); Features.Fail(Feature.BufferControl, "AdjustPrefix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AdjustPrefix_Body(AdaptiveVariableDelayPlaybackPolicy __instance)
        {
            if (_restorePending) TryRestore(__instance);
            if (!Features.On(Feature.BufferObserve)) return;
            try
            {
                EnsurePolicy(__instance);
                Interlocked.Increment(ref Telemetry.AdjustCalls);
                if (!MonitorInstalled)
                {
                    long now = Clock.Now;
                    if (Clock.ToMs(now - _lastAdjustCompute) >= 250) { _lastAdjustCompute = now; ComputeControl(now); }
                }
                if (Settings.BufferModeValue != BufferMode.Adaptive || !Features.On(Feature.BufferControl)) return;

                ControllerOutput o;
                lock (_lock) o = _out;
                if (!o.WriteParams) return;
                WriteIfChanged(__instance, (float)o.Floor, (float)o.ReducePeriod, (float)o.ReduceThreshold);
            }
            catch (Exception e) { FailControl("AdjustPlaybackDelay prefix", e); }
        }

        [HarmonyPatch(typeof(AdaptiveVariableDelayPlaybackPolicy), "AdjustPlaybackDelay")]
        [HarmonyPostfix]
        private static void AdjustPostfix(AdaptiveVariableDelayPlaybackPolicy __instance)
        {
            // Wrapper: a game update that renames a member makes AdjustPostfix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.BufferObserve)) return;
            try { AdjustPostfix_Body(__instance); }
            catch (Exception e) { Features.Fail(Feature.BufferObserve, "AdjustPostfix", e); Features.Fail(Feature.BufferControl, "AdjustPostfix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AdjustPostfix_Body(AdaptiveVariableDelayPlaybackPolicy __instance)
        {
            if (!Features.On(Feature.BufferObserve)) return;
            try
            {
                float target = __instance._targetDelay;
                lock (Telemetry.Sync) Telemetry.OnNativeTarget(target);
                bool capped = false;

                if (Features.On(Feature.BufferControl))
                {
                    if (Settings.BufferModeValue == BufferMode.Adaptive)
                    {
                        ControllerOutput o;
                        lock (_lock) o = _out;
                        if (o.WriteParams)
                        {
                            if (target < o.Floor) { target = (float)o.Floor; __instance._targetDelay = target; }
                            if (!double.IsInfinity(o.Ceiling) && target > o.Ceiling)
                            {
                                target = (float)o.Ceiling; __instance._targetDelay = target; capped = true;
                            }
                        }
                    }
                    else if (Settings.BufferModeValue == BufferMode.Legacy)
                    {
                        // 1.0 behaviour, reproduced exactly for comparison: clamp after every native adjustment.
                        float max = Settings.LegacyMaxDelay.Value;
                        if (max > 0 && max >= __instance._minDelay && target > max)
                        {
                            target = max; __instance._targetDelay = max; capped = true;
                        }
                    }
                }

                float floor = __instance._minDelay;
                lock (Telemetry.Sync)
                {
                    if (capped)
                    {
                        Telemetry.CapCalls++;
                        if (!_capping) Telemetry.CapEpisodes++; // count runs of consecutive clamps once
                    }
                    Telemetry.LastAppliedTarget = target;
                    Telemetry.LastFloor = floor;
                }
                _capping = capped;
            }
            catch (Exception e) { FailControl("AdjustPlaybackDelay postfix", e); }
        }

        // ------------------------------------------------------------------ UpdateRemote (main thread, online only)

        internal static void OnUpdateRemote(PlaybackBuffer __instance)
        {
            if (_restorePending) RestoreFromMainThread(__instance);
            if (!Features.On(Feature.BufferObserve)) return;
            try
            {
                long now = Clock.Now;
                double dtMs = _lastUpdateRemote == 0 ? 0 : Clock.ToMs(now - _lastUpdateRemote);
                if (dtMs > 5000) dtMs = 0;
                _lastUpdateRemote = now;

                var policy = __instance._policy;
                int remaining = -1;
                if (policy != null)
                {
                    remaining = policy.RemainingFramesCount;
                    float speed = policy.PlaybackSpeed;
                    Telemetry.LastSpeed = speed;
                    if (speed > 1.01f) Telemetry.CatchupMs += dtMs;
                    else if (speed < 0.99f) Telemetry.SlowMs += dtMs;
                    if (remaining < Telemetry.RemainingMin) Telemetry.RemainingMin = remaining;
                    if (remaining > Telemetry.RemainingMax) Telemetry.RemainingMax = remaining;
                }

                DetectStall(now, __instance._tick, remaining);

                if (Clock.ToMs(now - _lastCompute) >= 250)
                {
                    _lastCompute = now;
                    ComputeControl(now);
                }

                if (Clock.ToMs(now - _lastVerify) >= 1000)
                {
                    _lastVerify = now;
                    CheckVerification(__instance);
                }
                Telemetry.Tick(now);
            }
            catch (Exception e) { FailObserve("PlaybackBuffer.UpdateRemote", e); }
        }

        /// <summary>Jitter statistics and controller step. Called at 4 Hz from exactly one place:
        /// UpdateRemote when the monitor is installed, otherwise AdjustPlaybackDelay.</summary>
        private static void ComputeControl(long now)
        {
            var j = Jitter.Compute();
            Telemetry.LastJitter = j;
            if (_controller != null && Features.On(Feature.BufferControl))
            {
                var o = _controller.Update(NowSec(now), j, Telemetry.FrameP95Sec);
                lock (_lock) _out = o;
                Telemetry.ControllerStateName = o.State.ToString();
                if (o.State == ControllerState.Native && _wroteParams && !_restorePending)
                {
                    _restorePending = true;
                    Plugin.L.LogWarning("Playback buffer handed back to the game for this match: " + _controller.NativeReason);
                }
            }
            else Telemetry.ControllerStateName = Settings.BufferModeValue == BufferMode.Native ? "Observe" : Settings.BufferModeValue.ToString();

            if (_shadow != null && Features.On(Feature.Shadow))
            {
                try
                {
                    var so = _shadow.Update(NowSec(now), j, Telemetry.FrameP95Sec);
                    ShadowFloorMs = so.Floor * 1000.0;
                    ShadowState = so.State.ToString();
                    lock (Telemetry.Sync) { ShadowSum += ShadowFloorMs; ShadowN++; if (ShadowFloorMs < ShadowMin) ShadowMin = ShadowFloorMs; if (ShadowFloorMs > ShadowMax) ShadowMax = ShadowFloorMs; }
                }
                catch (Exception e) { Features.Fail(Feature.Shadow, "shadow controller", e); }
            }
        }

        internal static string ShadowState = "-";
        internal static double ShadowSum, ShadowMin = double.PositiveInfinity, ShadowMax = double.NegativeInfinity;
        internal static int ShadowN;

        /// <summary>3.1 summary block; resets interval counters.</summary>
        internal static string Summary31()
        {
            string sh;
            lock (Telemetry.Sync)
            {
                sh = ShadowN == 0 ? "shadow{off}" :
                    "shadow{state=" + ShadowState + " floorMs[avg/min/max]=" + (ShadowSum / ShadowN).ToString("0") + "/" + ShadowMin.ToString("0") + "/" + ShadowMax.ToString("0") + "}";
                ShadowSum = 0; ShadowN = 0; ShadowMin = double.PositiveInfinity; ShadowMax = double.NegativeInfinity;
            }
            string st = "starve{emptyAtArrival=" + Interlocked.Exchange(ref EmptyAtArrival, 0) + " dryEpisodes=" + Interlocked.Exchange(ref DryEpisodes, 0) +
                        " minRemain=" + (double.IsInfinity(MinRemainSeen) ? "?" : MinRemainSeen.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)) + "}";
            MinRemainSeen = double.PositiveInfinity;
            return st + " " + sh;
        }

        private static void DetectStall(long now, int tick, int remaining)
        {
            // Nothing to judge until the match is actually running: before the first server frame and at tick 0
            // the game is still loading or waiting for other players (2.1 reported that wait as a stall).
            if (tick <= 0 || Jitter.TotalArrivals == 0)
            {
                _lastTick = tick;
                _lastTickChange = now;
                _inStall = false;
                return;
            }
            if (tick != _lastTick)
            {
                if (_inStall)
                {
                    double ms = Clock.ToMs(now - _stallStart);
                    Telemetry.StallMs += ms;
                    Telemetry.Event("playback resumed after " + ms.ToString("0") + " ms stall");
                    if (ms >= 1000) StallReport(ms, tick, ongoing: false);
                    _inStall = false;
                }
                _lastTick = tick;
                _lastTickChange = now;
                return;
            }
            if (_inStall)
            {
                if (remaining > _stallQueuedMax) _stallQueuedMax = remaining;
                double ongoing = Clock.ToMs(now - _stallStart);
                if (!_stallLongWarned && ongoing >= 5000) { _stallLongWarned = true; StallReport(ongoing, tick, ongoing: true); }
                return;
            }
            if (_lastTickChange == 0) return;

            var j = Telemetry.LastJitter;
            double thresholdMs = Math.Max(120.0, j.Valid ? 2.5 * j.TickSec * 1000.0 : 250.0);
            if (Clock.ToMs(now - _lastTickChange) <= thresholdMs) return;

            _inStall = true;
            _stallStart = _lastTickChange;
            _stallQueuedStart = _stallQueuedMax = remaining;
            _stallArrivalsStart = Jitter.TotalArrivals;
            long la = Jitter.LastArrivalTs;
            _stallLastArrivalAgeMs = la == 0 ? -1 : Clock.ToMs(now - la);
            _stallClassNetwork = remaining == 0;
            _stallLongWarned = false;
            Telemetry.CurrentlyStalled = true;
            if (remaining == 0)
            {
                // MEASURED: no tick progress and nothing queued -> frames did not arrive in time.
                Telemetry.NetStarvations++;
                _controller?.OnNetworkStarvation(NowSec(now));
                Telemetry.Event("starvation: no frames queued, tick " + tick + " stalled > " + thresholdMs.ToString("0") + " ms");
            }
            else
            {
                // MEASURED: frames queued but no tick progress -> simulation/client could not keep up (or a game pause).
                Telemetry.SimStalls++;
                _controller?.OnSimulationStall(NowSec(now));
                Telemetry.Event("simulation stall: " + remaining + " frame(s) queued, tick " + tick + " stalled");
            }
        }

        /// <summary>
        /// One line per long stall (>= 1 s), always logged. Separates the cases that look alike from the outside:
        ///   - no frames arrived during the stall          -> server/network delivered nothing
        ///   - frames arrived and queued, tick stuck       -> client simulation (or a game hold) did not advance
        /// All values MEASURED from verified getters; the cause behind each case is not visible from here.
        /// </summary>
        private static void StallReport(double ms, int tick, bool ongoing)
        {
            long arrived = Jitter.TotalArrivals - _stallArrivalsStart;
            string kind = arrived == 0
                ? "NO FRAMES ARRIVED from the server during the stall (network/server side)"
                : (_stallQueuedMax > 0
                    ? "frames arrived and queued but the simulation did not advance (client simulation/thread stall, or a game-side hold)"
                    : "frames arrived but none stayed queued");
            Telemetry.LongStalls++;
            Plugin.L.LogWarning("[watchdog] playback " + (ongoing ? "HAS BEEN stalled for " : "stalled for ") + ms.ToString("0") +
                                " ms at tick " + tick + ": " + kind + ". frames arrived during stall=" + arrived +
                                ", queued at start/max=" + _stallQueuedStart + "/" + _stallQueuedMax +
                                ", last frame arrived " + (_stallLastArrivalAgeMs < 0 ? "never" : _stallLastArrivalAgeMs.ToString("0") + " ms") + " before the stall" +
                                ", client frame p99=" + Telemetry.FrameMs.Percentile(99).ToString("0") + " ms.");
            if (!ongoing) Telemetry.CurrentlyStalled = false;
        }

        /// <summary>Put the game's values back from the main thread as soon as a restore is requested.</summary>
        private static void RestoreFromMainThread(PlaybackBuffer buffer)
        {
            try
            {
                IntPtr ptr;
                lock (_lock) ptr = _policyPtr;
                var current = buffer._policy;
                if (ptr == IntPtr.Zero || current == null || IL2CPP.Il2CppObjectBaseToPtr(current) != ptr)
                {
                    _restorePending = false; // the modified policy is gone; nothing to restore
                    return;
                }
                // ptr was captured from an AdaptiveVariableDelayPlaybackPolicy instance (Harmony __instance of its own
                // method) and is still the live policy, so wrapping it with that type is safe.
                TryRestore(new AdaptiveVariableDelayPlaybackPolicy(ptr));
            }
            catch (Exception e)
            {
                try { Plugin.L.LogError("Main-thread restore failed: " + e.Message); } catch { }
            }
        }

        private static void CheckVerification(PlaybackBuffer buffer)
        {
            var receiver = buffer._receiver;
            var sp = receiver?.StatusProvider;
            if (sp == null) return;
            bool valid = sp.IsValid;
            bool wasValid = Telemetry.VerificationValid || !Telemetry.VerificationKnown;
            Telemetry.VerificationKnown = true;
            Telemetry.VerificationValid = valid;
            if (!valid && wasValid)
            {
                Telemetry.InvalidTransitions++;
                Telemetry.LastInvalidTick = sp.LastInvalidTick;
                string msg = "";
                try { msg = sp.StatusMessage; } catch { }
                Plugin.L.LogWarning("Game state verification reports INVALID at tick " + Telemetry.LastInvalidTick + ": " + msg +
                                    " (this is the game's own checksum check, i.e. a real desync, not a playback stall)");
                if (_controller != null && Settings.FallbackOnVerificationFailure.Value)
                    _controller.GiveUp(NowSec(Clock.Now), "game reported invalid simulation state");
            }
        }

        // ------------------------------------------------------------------ helpers

        private static void EnsurePolicy(AdaptiveVariableDelayPlaybackPolicy p)
        {
            IntPtr ptr = IL2CPP.Il2CppObjectBaseToPtr(p);
            if (ptr == _policyPtr) return;
            lock (_lock)
            {
                if (ptr == _policyPtr) return;
                _policyPtr = ptr;
                // Capture before this plugin writes anything to this instance.
                _native = new NativeParams
                {
                    MinDelay = p._minDelay,
                    ReducePeriod = p._delayReducePeriod,
                    ReduceThreshold = p._delayReduceThreshold,
                    Captured = true,
                };
                _wroteParams = false;
                _legacyLogged = false;
                _capping = false;
                _out = default;
                _controller?.Reset(_native);
                _shadow?.Reset(_native);   // 3.1.1: the shadow controller needs the captured game values too (3.1.0 stayed in Warmup)
            }
            Jitter.Reset();
            _lastTick = int.MinValue;
            _inStall = false;
            Plugin.L.LogInfo("Playback policy seen (online). Game values: minDelay=" + _native.MinDelay.ToString("0.###") +
                             " reducePeriod=" + _native.ReducePeriod.ToString("0.###") +
                             " reduceThreshold=" + _native.ReduceThreshold.ToString("0.###") +
                             " targetDelay=" + p._targetDelay.ToString("0.###") +
                             " maxSpeedBonus=" + p._maxSpeedBonus.ToString("0.###") +
                             ". Buffer mode: " + Settings.BufferModeValue + ".");
        }

        private static void WriteIfChanged(AdaptiveVariableDelayPlaybackPolicy p, float min, float period, float threshold)
        {
            if (Math.Abs(p._minDelay - min) > 0.0005f) p._minDelay = min;
            if (Math.Abs(p._delayReducePeriod - period) > 0.0005f) p._delayReducePeriod = period;
            if (Math.Abs(p._delayReduceThreshold - threshold) > 0.0005f) p._delayReduceThreshold = threshold;
            _wroteParams = true;
        }

        /// <summary>1.0 Store prefix, reproduced exactly (including skipping values equal to the game's defaults).</summary>
        private static void LegacyStore(AdaptiveVariableDelayPlaybackPolicy p)
        {
            float min = Settings.LegacyMinDelay.Value, period = Settings.LegacyReducePeriod.Value, thr = Settings.LegacyReduceThreshold.Value;
            bool chMin = min != 0.15f && p._minDelay != min;
            bool chPeriod = period != 3f && p._delayReducePeriod != period;
            bool chThr = thr != 0.1f && p._delayReduceThreshold != thr;
            if (!chMin && !chPeriod && !chThr) return;
            if (chMin)
            {
                if (p._targetDelay == p._minDelay || p._targetDelay < min) p._targetDelay = min;
                p._minDelay = min;
            }
            if (chPeriod) p._delayReducePeriod = period;
            if (chThr) p._delayReduceThreshold = thr;
            _wroteParams = true;
            if (!_legacyLogged)
            {
                _legacyLogged = true;
                Plugin.L.LogInfo("Legacy buffer settings applied: min " + p._minDelay + ", period " + p._delayReducePeriod +
                                 ", threshold " + p._delayReduceThreshold + ", target " + p._targetDelay);
            }
        }

        /// <summary>Put the captured game values back. Runs even if observation has failed.</summary>
        private static void TryRestore(AdaptiveVariableDelayPlaybackPolicy p)
        {
            try
            {
                NativeParams n;
                lock (_lock) n = _native;
                if (n.Captured && IL2CPP.Il2CppObjectBaseToPtr(p) == _policyPtr)
                {
                    p._minDelay = n.MinDelay;
                    p._delayReducePeriod = n.ReducePeriod;
                    p._delayReduceThreshold = n.ReduceThreshold;
                    Plugin.L.LogInfo("Game playback buffer settings restored (min " + n.MinDelay + ", period " + n.ReducePeriod +
                                     ", threshold " + n.ReduceThreshold + ").");
                }
                _wroteParams = false;
            }
            catch (Exception e)
            {
                try { Plugin.L.LogError("Could not restore playback buffer settings: " + e.Message); } catch { }
            }
            finally { _restorePending = false; }
        }

        private static void FailControl(string where, Exception e)
        {
            _restorePending = _wroteParams;
            Features.Fail(Feature.BufferControl, where, e);
        }

        private static void FailObserve(string where, Exception e)
        {
            _restorePending = _wroteParams;
            Features.Fail(Feature.BufferControl, where, e);
            Features.Fail(Feature.BufferObserve, where, e);
        }
    }

    /// <summary>
    /// OPT-IN ([Hooks] InstallPlaybackMonitor). Per-frame online playback monitor: stall classification, playback speed,
    /// queue depth, the game's checksum status, immediate restore. Hooks PlaybackBuffer.UpdateRemote [V], which 1.0
    /// never hooked. 2.1 installed it unconditionally and a 2v2 load hung with it active (cause not established).
    /// </summary>
    internal static class PlaybackMonitorPatches
    {
        [HarmonyPatch(typeof(PlaybackBuffer), "UpdateRemote")]
        [HarmonyPostfix]
        private static void UpdateRemotePostfix(PlaybackBuffer __instance)
        {
            // Wrapper: a game update that renames a member makes UpdateRemotePostfix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.BufferObserve)) return;
            try { UpdateRemotePostfix_Body(__instance); }
            catch (Exception e) { Features.Fail(Feature.BufferObserve, "UpdateRemotePostfix", e); Features.Fail(Feature.BufferControl, "UpdateRemotePostfix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UpdateRemotePostfix_Body(PlaybackBuffer __instance)
        {
            HangDetector.Beat();
            HangDetector.Enter("PlaybackBuffer.UpdateRemote");
            try { BufferPatches.OnUpdateRemote(__instance); }
            finally { HangDetector.Exit(); }
        }
    }
}
