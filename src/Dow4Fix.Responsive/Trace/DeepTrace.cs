using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Assets.Code.UI.Ingame.Indicator;
using Dow4Fix.Responsive.Buffer;
using Dow4Fix.Responsive.Core;
using Dow4Fix.Responsive.Diagnostics;
using Dow4Fix.Responsive.Movement;
using HarmonyLib;
using Il2CppInterop.Runtime;
using KingArt.BattleLib.Control.Commands;
using KingArt.CommandStream.Control;
using KingArt.Input.InputModes;
using UnityEngine;

namespace Dow4Fix.Responsive.Trace
{
    /// <summary>
    /// 3.1 DeepTrace: order timeline extras, verified in the game 1.0.7 interop metadata:
    ///   KingArt.Input.InputModes.UnitMovementInputMode.RightMouseButton(bool value, bool handled)   [2 callers]
    ///     and its input-binding lambda _Activate_b__1_0(bool value, bool handled) [delegate, cannot be inlined]
    ///     -> right-button press (value=true) / release (value=false) timestamps. Read-only.
    ///   Assets.Code.UI.Ingame.Indicator.BasicMoveIndicator.Show(BasicMoveIndicatorPayload payload)  [virtual override]
    ///     -> when and where the game shows its move marker (payload.Position). Read-only unless InstantMarker is on.
    ///   KingArt.BattleLib.Control.Commands.MoveCommand: Position (Vectrics.Vector2D X/Y), IsQueuedOrder, TargetEntityId,
    ///     read from the issued command (wrapper over the same object the game passed to Request).
    /// Instant marker (opt-in, cosmetic): calls the game's own BasicMoveIndicator.Show with a new payload at the click
    /// position on the main thread, only after this session has verified that the game's marker positions match the
    /// command positions (x = Position.X, z = Position.Y). Nothing is sent and no simulation state is touched.
    /// </summary>
    internal static class DeepTrace
    {
        // ---------------- input probe ----------------
        private static long _lastPress, _lastRelease;
        internal static int PressEvents, ReleaseEvents;

        private static void OnRightButton(bool value)
        {
            if (Input.MoveOnPress.InSynthetic) return;          // 3.2: the mod's own call on press is not a button event
            long now = Clock.Now;
            if (value)
            {
                if (_lastPress != 0 && Clock.ToMs(now - _lastPress) < 5) return; // same event seen by both hooks
                Volatile.Write(ref _lastPress, now); Interlocked.Increment(ref PressEvents);
            }
            else
            {
                if (_lastRelease != 0 && Clock.ToMs(now - _lastRelease) < 5) return;
                Volatile.Write(ref _lastRelease, now); Interlocked.Increment(ref ReleaseEvents);
            }
        }

        internal static void RightMouseButtonPrefix(bool value)
        {
            if (Features.HasFailed(Feature.InputProbe) || !Features.On(Feature.InputProbe)) return;
            try { OnRightButton(value); } catch (Exception e) { Features.Fail(Feature.InputProbe, "RightMouseButton", e); }
        }

        internal static void RightMouseLambdaPrefix(bool value)
        {
            if (Features.HasFailed(Feature.InputProbe) || !Features.On(Feature.InputProbe)) return;
            try { OnRightButton(value); } catch (Exception e) { Features.Fail(Feature.InputProbe, "_Activate_b__1_0", e); }
        }

        // ---------------- order details at issue ----------------

        /// <summary>Main thread, inside the Request postfix for an own MoveCommand. Never throws.</summary>
        internal static MoveProbe.OrderInfo SafeInfo(ICommand cmd, long t0)
        {
            var info = new MoveProbe.OrderInfo { TargetEntity = int.MinValue, QueuedFrames = -1, AppliedTargetMs = double.NaN, ShadowTargetMs = double.NaN };
            if (!Features.On(Feature.Trace) && !Features.On(Feature.InstantMarker)) return info;
            try { Info_Body(cmd, t0, ref info); }
            catch (Exception e) { Features.Fail(Feature.Trace, "order details (MoveCommand fields)", e); }
            return info;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Info_Body(ICommand cmd, long t0, ref MoveProbe.OrderInfo info)
        {
            long press = Volatile.Read(ref _lastPress), release = Volatile.Read(ref _lastRelease);
            if (press != 0 && press <= t0 && Clock.ToMs(t0 - press) < 2000) info.TPress = press;
            if (release != 0 && release <= t0 && Clock.ToMs(t0 - release) < 2000) info.TRelease = release;
            if (info.TRelease != 0 && info.TPress != 0 && info.TRelease < info.TPress) info.TRelease = 0; // 3.2: an earlier click's release
            info.OnPress = Input.MoveOnPress.InSynthetic;
            var mc = new MoveCommand(IL2CPP.Il2CppObjectBaseToPtr(cmd));
            var pos = mc.Position;
            info.PosX = pos.X; info.PosY = pos.Y;
            _lastIssueX = pos.X; _lastIssueY = pos.Y; _lastIssueTs = t0;
            lock (_recentMarkers)
                for (int i = _recentMarkers.Count - 1; i >= 0; i--)
                {
                    var m = _recentMarkers[i];
                    if (m.Ts > t0 || Clock.ToMs(t0 - m.Ts) > 1000) continue;
                    PipelineRules.MarkerToCommand(m.X, m.Z, out float mx, out float my);
                    float dx = mx - pos.X, dz = my - pos.Y;
                    if (dx * dx + dz * dz <= 4f) { info.TMarkerEarly = m.Ts; Interlocked.Increment(ref MarkerMatchedEarly); break; }
                }
            info.Queued = mc.IsQueuedOrder;
            info.TargetEntity = mc.TargetEntityId;
            info.AppliedTargetMs = Telemetry.LastAppliedTarget > 0 ? Telemetry.LastAppliedTarget * 1000.0 : double.NaN;
            info.ShadowTargetMs = BufferPatches.ShadowFloorMs;
            info.QueuedFrames = BufferPatches.LastRemainingAtArrival;
        }

        // ---------------- marker probe + instant marker ----------------
        private static BasicMoveIndicator _indicator;
        private static float _markerY = float.NaN;
        internal static int MarkerShows, MarkerMatched, MarkerUnmatched, EarlyShown, DuplicatesSkipped;
        [ThreadStatic] private static bool _selfShow;
        private struct Early { public long Ts; public float X, Z; }
        private struct Seen { public long Ts; public float X, Y, Z; }
        private static readonly List<Seen> _recentMarkers = new List<Seen>();
        internal static int MarkerMatchedEarly;
        private static int _markerLogged;
        private static float _lastIssueX, _lastIssueY; private static long _lastIssueTs;
        private static readonly List<Early> _early = new List<Early>();

        private static bool MappingVerified => MarkerMatched >= 3 && MarkerMatched >= 4 * MarkerUnmatched;
        // 3.1.1: if the game already shows its marker BEFORE the order is sent, an instant marker is pointless.
        internal static bool GameMarkerAlreadyEarly => MarkerMatchedEarly >= 5 && MarkerMatchedEarly >= 4 * MarkerMatched;

        internal static bool ShowPrefix(BasicMoveIndicator __instance, BasicMoveIndicatorPayload payload)
        {
            if (_selfShow) return true;                         // our own instant marker call
            if (Features.HasFailed(Feature.MarkerProbe) || !Features.On(Feature.MarkerProbe)) return true;
            try { return Show_Body(__instance, payload); }
            catch (Exception e) { Features.Fail(Feature.MarkerProbe, "BasicMoveIndicator.Show", e); return true; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool Show_Body(BasicMoveIndicator ind, BasicMoveIndicatorPayload payload)
        {
            if (payload == null) return true;
            long now = Clock.Now;
            Vector3 p = payload.Position;
            _indicator = ind;
            _markerY = p.y;
            Interlocked.Increment(ref MarkerShows);
            PipelineRules.MarkerToCommand(p.x, p.z, out float cx, out float cy);   // 3.2.2: world (x, z) -> command (x, -z)
            long orderT0 = MoveProbePatches.Probe.OnMarker(now, cx, cy);
            if (orderT0 != 0) Interlocked.Increment(ref MarkerMatched); else Interlocked.Increment(ref MarkerUnmatched);
            lock (_recentMarkers) { _recentMarkers.Add(new Seen { Ts = now, X = p.x, Y = p.y, Z = p.z }); if (_recentMarkers.Count > 16) _recentMarkers.RemoveAt(0); }
            if (_markerLogged < 5)
            {
                _markerLogged++;
                long press = Volatile.Read(ref _lastPress), rel = Volatile.Read(ref _lastRelease);
                Plugin.L.LogInfo("[trace] game move marker #" + _markerLogged + " at (" + p.x.ToString("0.0") + ", " + p.y.ToString("0.0") + ", " + p.z.ToString("0.0") + ")" +
                                 " | last right-press " + (press == 0 ? "-" : Clock.ToMs(now - press).ToString("0") + " ms ago") +
                                 ", release " + (rel == 0 ? "-" : Clock.ToMs(now - rel).ToString("0") + " ms ago") +
                                 " | last own move order " + (_lastIssueTs == 0 ? "-" : Clock.ToMs(now - _lastIssueTs).ToString("0") + " ms ago at (" +
                                 _lastIssueX.ToString("0.0") + ", " + _lastIssueY.ToString("0.0") + ")") +
                                 " | matched to an order after it: " + (orderT0 != 0));
            }

            if (Features.On(Feature.InstantMarker) && Settings.InstantMarkerSuppressDuplicate.Value)
            {
                lock (_early)
                    for (int i = _early.Count - 1; i >= 0; i--)
                    {
                        var e = _early[i];
                        if (Clock.ToMs(now - e.Ts) > 2000) { _early.RemoveAt(i); continue; }
                        float dx = e.X - p.x, dz = e.Z - p.z;
                        if (dx * dx + dz * dz <= 1f) { _early.RemoveAt(i); Interlocked.Increment(ref DuplicatesSkipped); return false; }
                    }
            }
            return true;
        }

        /// <summary>Main thread, right after an own move order is issued. Cosmetic only; never throws.</summary>
        internal static void AfterIssue(in MoveProbe.OrderInfo info)
        {
            if (!Features.On(Feature.InstantMarker) || Features.HasFailed(Feature.InstantMarker)) return;
            if (info.Queued || info.TargetEntity != -1 || !MappingVerified || GameMarkerAlreadyEarly || _indicator == null || float.IsNaN(_markerY)) return;
            try { Early_Body(info.PosX, info.PosY); }
            catch (Exception e) { Features.Fail(Feature.InstantMarker, "instant marker", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Early_Body(float x, float z)
        {
            var payload = new BasicMoveIndicatorPayload(new Vector3(x, _markerY, -z));   // 3.2.2: command Y -> world z = -Y
            _selfShow = true;
            try { _indicator.Show(payload); }
            finally { _selfShow = false; }
            lock (_early) { _early.Add(new Early { Ts = Clock.Now, X = x, Z = -z }); if (_early.Count > 32) _early.RemoveAt(0); }
            Interlocked.Increment(ref EarlyShown);
        }

        // ---------------- orders file ----------------
        private static long _lastFlush;
        private static int _orderNo;
        private static readonly List<MoveProbe.OrderTrace> _drain = new List<MoveProbe.OrderTrace>();
        private static readonly StringBuilder _sb = new StringBuilder(512);

        /// <summary>Main thread, from the per-frame probe tick: write finished orders once per second.</summary>
        internal static void Flush(long now, bool all = false)
        {
            if (!Features.On(Feature.Trace)) return;
            if (!all && _lastFlush != 0 && Clock.ToMs(now - _lastFlush) < 1000) return;
            _lastFlush = now;
            try
            {
                _drain.Clear();
                MoveProbePatches.Probe.DrainClosed(now, _drain, all);
                foreach (var o in _drain) TraceWriter.Order(Row(o));
                Interlocked.Add(ref TraceWriter.OrderRows, _drain.Count);
            }
            catch (Exception e) { Features.Fail(Feature.Trace, "orders trace", e); }
        }

        private static string Row(MoveProbe.OrderTrace o)
        {
            var i = o.Info;
            var s = _sb; s.Clear();
            s.Append(++_orderNo).Append(',').Append(o.Key).Append(',').Append(o.Outcome).Append(',')
             .Append(i.Queued ? 1 : 0).Append(',').Append(i.TargetEntity == int.MinValue ? "" : i.TargetEntity.ToString()).Append(',')
             .Append(TraceWriter.D(i.PosX)).Append(',').Append(TraceWriter.D(i.PosY)).Append(',')
             .Append(o.SelCount).Append(',').Append(o.AlreadyMoving ? 1 : 0).Append(',')
             .Append(o.PrevState == int.MinValue ? "" : o.PrevState.ToString()).Append(',')
             .Append(TraceWriter.Ms(o.TPress)).Append(',').Append(TraceWriter.Ms(o.TRelease)).Append(',')
             .Append(TraceWriter.Ms(o.T0)).Append(',').Append(TraceWriter.Ms(o.TArrive)).Append(',')
             .Append(TraceWriter.Ms(o.T1)).Append(',').Append(TraceWriter.Ms(o.TStart)).Append(',').Append(TraceWriter.Ms(o.TMarker != 0 ? o.TMarker : i.TMarkerEarly)).Append(',')
             .Append(TraceWriter.Diff(o.TPress, o.T0)).Append(',').Append(TraceWriter.Diff(o.TRelease, o.T0)).Append(',')
             .Append(TraceWriter.Diff(o.T0, o.TArrive)).Append(',').Append(TraceWriter.Diff(o.TArrive, o.T1)).Append(',')
             .Append(TraceWriter.Diff(o.T0, o.T1)).Append(',').Append(TraceWriter.Diff(o.T1, o.TStart)).Append(',')
             .Append(o.TMarker != 0 ? TraceWriter.Diff(o.T0, o.TMarker) : (i.TMarkerEarly != 0 ? "-" + TraceWriter.Diff(i.TMarkerEarly, o.T0) : "")).Append(',')
             .Append(TraceWriter.D(i.AppliedTargetMs)).Append(',').Append(TraceWriter.D(i.ShadowTargetMs)).Append(',')
             .Append(i.QueuedFrames < 0 ? "" : i.QueuedFrames.ToString()).Append(',').Append(i.OnPress ? "1" : "0")
             .Append(',').Append(o.ArrivalTick < 0 ? "" : o.ArrivalTick.ToString())
             .Append(',').Append(double.IsNaN(o.SendWaitMs) ? "" : TraceWriter.D(o.SendWaitMs))
             .Append(ResearchTrace.Columns(o.Key, o.T0, o.TArrive, o.ExecMatch));
            return s.ToString();
        }

        /// <summary>Match end: close open orders, write everything, finish the files.</summary>
        internal static void EndMatch()
        {
            try
            {
                long now = Clock.Now;
                MoveProbePatches.Probe.CloseOpen(now);
                Flush(now, all: true);
                if (Features.On(Feature.Trace)) TraceWriter.EndMatch();
            }
            catch (Exception e) { Features.Fail(Feature.Trace, "trace match end", e); }
            _orderNo = 0;
            _indicator = null;                                  // re-learned from the next real marker
            lock (_early) _early.Clear();
        }

        internal static string Summary()
        {
            return "trace{orders=" + TraceWriter.OrderRows + " ticks=" + TraceWriter.TickRows +
                   " rmbPress/Release=" + PressEvents + "/" + ReleaseEvents +
                   " marker[shows/matchedAfter/matchedBefore/unmatched]=" + MarkerShows + "/" + MarkerMatched + "/" + MarkerMatchedEarly + "/" + MarkerUnmatched +
                   " instantMarker[" + (Features.On(Feature.InstantMarker) ? (GameMarkerAlreadyEarly ? "notNeeded" : MappingVerified ? "active" : "verifying") : "off") +
                   " shown=" + EarlyShown + " dupSkipped=" + DuplicatesSkipped + "]}";
        }
    }

    /// <summary>3.1 hook group: right mouse button in the unit-movement input mode (method).</summary>
    internal static class InputProbePatches
    {
        [HarmonyPatch(typeof(UnitMovementInputMode), "RightMouseButton")]
        [HarmonyPrefix]
        private static void Prefix(bool value) => DeepTrace.RightMouseButtonPrefix(value);
    }

    /// <summary>3.1 hook group: the input-binding lambda that calls RightMouseButton (delegate target, cannot be inlined).</summary>
    internal static class InputLambdaPatches
    {
        [HarmonyPatch(typeof(UnitMovementInputMode), "_Activate_b__1_0")]
        [HarmonyPrefix]
        private static void Prefix(bool value) => DeepTrace.RightMouseLambdaPrefix(value);
    }

    /// <summary>3.1 hook group: the game's move marker.</summary>
    internal static class MarkerProbePatches
    {
        [HarmonyPatch(typeof(BasicMoveIndicator), "Show")]
        [HarmonyPrefix]
        private static bool Prefix(BasicMoveIndicator __instance, BasicMoveIndicatorPayload payload) => DeepTrace.ShowPrefix(__instance, payload);
    }
}
