using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Dow4Fix.Responsive.Core;
using Dow4Fix.Responsive.Diagnostics;
using HarmonyLib;
using Il2CppInterop.Runtime;
using KingArt.CommandStream.Playback;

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
            _capping = false;
            Jitter.Reset();
            _lastTick = int.MinValue;
            _inStall = false;
            Telemetry.CurrentlyStalled = false;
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

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void StorePrefix_Body(AdaptiveVariableDelayPlaybackPolicy __instance, Frame frame)
        {
            if (!Features.On(Feature.BufferObserve)) return;
            HangDetector.Enter("AdaptiveVariableDelayPlaybackPolicy.Store");
            try
            {
                long now = Clock.Now;
                EnsurePolicy(__instance);
                if (frame != null) Jitter.OnArrival(now, frame.Tick);
                Interlocked.Increment(ref Telemetry.Arrivals);
                if (Settings.BufferModeValue == BufferMode.Legacy && Features.On(Feature.BufferControl)) LegacyStore(__instance);
            }
            catch (Exception e) { FailObserve("AdaptiveVariableDelayPlaybackPolicy.Store", e); }
            finally { HangDetector.Exit(); }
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
