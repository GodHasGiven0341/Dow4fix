using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Dow4Fix.Responsive.Core;
using HarmonyLib;
using KingArt.Audio;
using KingArt.CommandStream.Control;
using KingArt.Networking;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Dow4Fix.Responsive.Trace
{
    /// <summary>
    /// 3.2.2 pipeline probe: READ-ONLY measurements of the parts of the click-to-screen chain not measured before.
    ///   1. Input phase of every order type: was it requested in the frame of a button/key PRESS or RELEASE?
    ///      (finds other "waits for release" like the move order had).
    ///   2. Outbox: how long an own order waits on this PC before the game's network code sends it.
    ///      Game code: KingArt.Networking.Client.SendMessages(float) (send cycle) and
    ///      Client.OutboxOnDispatch(ICommand, int ms) (the game's own measurement of that wait).
    ///   3. Voice reply: when KingArt.Audio.ShoutDatabase.RequestMoveOrderShout / RequestAttackOrderShout run,
    ///      relative to the order being sent and executed.
    ///   4. Playback speed on every rendered frame ("F" rows in ticks_*.csv), so slow-downs can be measured exactly.
    ///   5. Display settings that add on-screen delay (V-Sync, frames queued ahead, FPS cap, window mode), logged once.
    /// Nothing here changes game state. Every part switches itself off on its first error.
    /// </summary>
    internal static class Pipeline
    {
        internal static int MainThreadId = -1;
        private static readonly object _lk = new object();

        // 1. order input phase, per command type
        private static readonly Dictionary<string, int[]> _phases = new Dictionary<string, int[]>();
        private static int _phaseErrors;

        // 2. outbox / send cycle
        private struct Pending { public int Rid; public long T; public bool Move; }
        private static readonly ConcurrentQueue<Pending> _awaitingCycle = new ConcurrentQueue<Pending>();
        private static readonly ConcurrentDictionary<int, long> _requestTime = new ConcurrentDictionary<int, long>();
        // 3.2.5: display quantiles instead of lists sorted on every summary (same summary text; see DisplayQuantiles).
        private static readonly DisplayQuantiles _cycleWait = new DisplayQuantiles(), _sendInterval = new DisplayQuantiles(),
                                                 _gameDispatch = new DisplayQuantiles(), _ourDispatch = new DisplayQuantiles();
        private static long _lastSend;
        private static int _sendThread = -1, _sendCalls, _dispatchCalls;

        // 3. voice replies
        private static long _lastMoveIssue, _lastMoveExec, _lastAnyRequest;
        private static readonly DisplayQuantiles _shoutSinceIssue = new DisplayQuantiles(), _attackShoutSinceRequest = new DisplayQuantiles();

        // 3.2.5: does the game's network code ever wait for this plugin's lock, and how long does the summary hold it?
        // Counters change only while holding _lk. Cost when the lock is free: one TryEnter.
        private static int _lockContended;
        private static long _lockWaitTicks, _lockWaitMaxTicks, _summaryHoldLastTicks, _summaryHoldMaxTicks;

        private static void EnterTimed()
        {
            if (Monitor.TryEnter(_lk)) return;
            long t = Clock.Now;
            Monitor.Enter(_lk);
            long w = Clock.Now - t;
            _lockContended++; _lockWaitTicks += w;
            if (w > _lockWaitMaxTicks) _lockWaitMaxTicks = w;
        }
        private static int _moveShouts, _moveShoutsBeforeExec, _moveShoutsAfterExec, _attackShouts;

        // 4. playback per frame
        private static long _lastFrameTs;
        private static int _frames, _slowFrames, _fastFrames;
        private static double _slowLossMs, _sampledMs;

        // 5. display
        private static bool _displayLogged;
        private static string _display = "?";

        internal static bool On => Features.On(Feature.Pipeline);

        // ---------------- 1 + 2: every own order (from the existing command-handler Request hook) ----------------

        internal static void OnRequest(ICommand cmd, long t0)
        {
            if (!On || cmd == null) return;
            try { OnRequest_Body(cmd, t0); }
            catch (Exception e) { Features.Fail(Feature.Pipeline, "pipeline request", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void OnRequest_Body(ICommand cmd, long t0)
        {
            bool move = cmd.CommandId == CommandType.MoveCommand;
            string type = cmd.CommandId.ToString();
            int rid = cmd.RequestId;
            bool main = Thread.CurrentThread.ManagedThreadId == MainThreadId;
            bool pressed = false, released = false;
            if (main && !Input.MoveOnPress.InSynthetic)
            {
                try
                {
                    var m = Mouse.current; var k = Keyboard.current;
                    if (m != null)
                    {
                        pressed |= m.leftButton.wasPressedThisFrame || m.rightButton.wasPressedThisFrame || m.middleButton.wasPressedThisFrame;
                        released |= m.leftButton.wasReleasedThisFrame || m.rightButton.wasReleasedThisFrame || m.middleButton.wasReleasedThisFrame;
                    }
                    if (k != null) { pressed |= k.anyKey.wasPressedThisFrame; released |= k.anyKey.wasReleasedThisFrame; }
                }
                catch { _phaseErrors++; }
            }
            var ph = PipelineRules.Classify(Input.MoveOnPress.InSynthetic, main, pressed, released);
            lock (_lk)
            {
                if (!_phases.TryGetValue(type, out var c)) _phases[type] = c = new int[PipelineRules.PhaseNames.Length];
                c[(int)ph]++;
            }
            Volatile.Write(ref _lastAnyRequest, t0);
            if (move) Volatile.Write(ref _lastMoveIssue, t0);
            if (_requestTime.Count < 4096) _requestTime[rid] = t0;
            _awaitingCycle.Enqueue(new Pending { Rid = rid, T = t0, Move = move });
        }

        /// <summary>Network code: the game's send cycle starts. Everything requested before it is due now.</summary>
        internal static void SendMessagesPrefix()
        {
            if (!On) return;
            try
            {
                long now = Clock.Now;
                if (ResearchTrace.Enabled && !ResearchTrace.Fault)
                {
                    try { ResearchTrace.Journal.Cycle(now); } catch (Exception) { ResearchTrace.Fault = true; }
                }
                long last = Interlocked.Exchange(ref _lastSend, now);
                Interlocked.Increment(ref _sendCalls);
                _sendThread = Thread.CurrentThread.ManagedThreadId;
                EnterTimed();
                try
                {
                    if (last != 0) { double iv = Clock.ToMs(now - last); if (iv < 2000 && _sendInterval.Count < 200000) _sendInterval.Add(iv); }
                    while (_awaitingCycle.TryDequeue(out var p))
                    {
                        double w = Clock.ToMs(now - p.T);
                        if (w >= 0 && w < 5000 && _cycleWait.Count < 100000) _cycleWait.Add(w);
                        if (p.Move) Movement.MoveProbePatches.Probe.OnSendCycle(p.Rid, w);
                    }
                }
                finally { Monitor.Exit(_lk); }
            }
            catch (Exception e) { Features.Fail(Feature.Pipeline, "pipeline send cycle", e); }
        }

        /// <summary>Network code: the game reports how long an order waited in its outbox (its own stopwatch).</summary>
        internal static void OutboxDispatchPostfix(ICommand cmd, int ms)
        {
            if (!On) return;
            try
            {
                if (ResearchTrace.Enabled && !ResearchTrace.Fault)
                {
                    try
                    {
                        long stamp = Clock.Now;
                        if (cmd != null && cmd.CommandId == CommandType.MoveCommand)
                            ResearchTrace.Journal.Dispatch(cmd.RequestId, cmd.OperatorId, ms, stamp);
                    }
                    catch (Exception) { ResearchTrace.Fault = true; }
                }
                Interlocked.Increment(ref _dispatchCalls);
                double ours = double.NaN;
                if (cmd != null && _requestTime.TryRemove(cmd.RequestId, out long t0)) ours = Clock.ToMs(Clock.Now - t0);
                EnterTimed();
                try
                {
                    if (_gameDispatch.Count < 100000) _gameDispatch.Add(ms);
                    if (!double.IsNaN(ours) && _ourDispatch.Count < 100000) _ourDispatch.Add(ours);
                }
                finally { Monitor.Exit(_lk); }
            }
            catch (Exception e) { Features.Fail(Feature.Pipeline, "pipeline outbox", e); }
        }

        // ---------------- 3: voice replies ----------------

        internal static void NoteMoveExec(long now) { if (On) Volatile.Write(ref _lastMoveExec, now); }

        internal static void MoveShoutPrefix()
        {
            if (!On) return;
            try
            {
                long now = Clock.Now, issue = Volatile.Read(ref _lastMoveIssue), exec = Volatile.Read(ref _lastMoveExec);
                Interlocked.Increment(ref _moveShouts);
                if (issue == 0 || Clock.ToMs(now - issue) > 3000) return;      // not tied to a recent own order
                lock (_lk) _shoutSinceIssue.Add(Clock.ToMs(now - issue));
                if (exec >= issue) Interlocked.Increment(ref _moveShoutsAfterExec);  // the order had already executed
                else Interlocked.Increment(ref _moveShoutsBeforeExec);               // played before the order executed
            }
            catch (Exception e) { Features.Fail(Feature.Pipeline, "pipeline move shout", e); }
        }

        internal static void AttackShoutPrefix()
        {
            if (!On) return;
            try
            {
                long now = Clock.Now, req = Volatile.Read(ref _lastAnyRequest);
                Interlocked.Increment(ref _attackShouts);
                if (req != 0 && Clock.ToMs(now - req) <= 3000) lock (_lk) _attackShoutSinceRequest.Add(Clock.ToMs(now - req));
            }
            catch (Exception e) { Features.Fail(Feature.Pipeline, "pipeline attack shout", e); }
        }

        // ---------------- 4 + 5: per rendered frame (main thread, existing selection tick) ----------------

        internal static void Frame(long now)
        {
            if (!On) return;
            try { Frame_Body(now); }
            catch (Exception e) { Features.Fail(Feature.Pipeline, "pipeline frame", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Frame_Body(long now)
        {
            if (!_displayLogged)
            {
                _displayLogged = true;
                _display = "vSync=" + QualitySettings.vSyncCount + " framesQueuedAhead=" + QualitySettings.maxQueuedFrames +
                           " fpsCap=" + Application.targetFrameRate + " window=" + Screen.fullScreenMode + " api=" + SystemInfo.graphicsDeviceType;
                Plugin.L.LogInfo("[pipeline] display settings: " + _display +
                                 " (vSync 0 = off; framesQueuedAhead = frames the GPU may prepare before you see them; fpsCap -1 = none)");
            }
            var p = Buffer.BufferPatches.LastPolicy;
            long last = _lastFrameTs; _lastFrameTs = now;
            if (p == null || last == 0) return;
            double dt = Clock.ToMs(now - last);
            if (dt <= 0 || dt > 1000) return;
            float speed = p.PlaybackSpeed;
            _frames++; _sampledMs += dt;
            if (speed < 0.999f) { _slowFrames++; _slowLossMs += PipelineRules.SlowdownLossMs(dt, speed); }
            else if (speed > 1.001f) _fastFrames++;
            if (Settings.TraceTicks.Value && TraceWriter.TicksActive)
            {
                int rem = p.RemainingFramesCount;
                double delayMs = (p.ReferenceTime - p.PlaybackTime) * 1000.0;
                TraceWriter.Tick("F," + TraceWriter.Ms(now) + ",-1," + rem + "," + TraceWriter.D(delayMs) + "," + ResearchTrace.Speed(speed) + "," +
                                 TraceWriter.D(dt) + "," + TraceWriter.D(p._targetDelay * 1000.0) + "," + TraceWriter.D(p._minDelay * 1000.0) + ",,,0," + (ResearchTrace.Enabled ? "," : ""));
                Interlocked.Increment(ref TraceWriter.TickRows);
            }
        }

        internal static void ResetMatch()
        {
            lock (_lk)
            {
                ResearchTrace.Reset();
                _phases.Clear(); _cycleWait.Clear(); _sendInterval.Clear(); _gameDispatch.Clear(); _ourDispatch.Clear();
                _shoutSinceIssue.Clear(); _attackShoutSinceRequest.Clear();
                _lockContended = 0; _lockWaitTicks = _lockWaitMaxTicks = _summaryHoldLastTicks = _summaryHoldMaxTicks = 0;
                while (_awaitingCycle.TryDequeue(out _)) { }
                _requestTime.Clear();
            }
            _lastSend = 0; _sendCalls = 0; _dispatchCalls = 0; _moveShouts = _moveShoutsBeforeExec = _moveShoutsAfterExec = _attackShouts = 0;
            _lastMoveIssue = _lastMoveExec = _lastAnyRequest = 0;
            _lastFrameTs = 0; _frames = _slowFrames = _fastFrames = 0; _slowLossMs = _sampledMs = 0;
            _displayLogged = false;
        }

        internal static string Summary()
        {
            if (!On && !Features.HasFailed(Feature.Pipeline)) return "";
            var sb = new System.Text.StringBuilder(" pipeline{");
            lock (_lk)
            {
                long held = Clock.Now;
                sb.Append("orderInputPhase[");
                bool first = true;
                foreach (var kv in _phases)
                {
                    if (!first) sb.Append(' '); first = false;
                    sb.Append(kv.Key).Append(':');
                    for (int i = 0; i < kv.Value.Length; i++) if (kv.Value[i] > 0) sb.Append(PipelineRules.PhaseNames[i]).Append('=').Append(kv.Value[i]).Append(',');
                    if (sb[sb.Length - 1] == ',') sb.Length--;
                }
                sb.Append("] sendCycle[calls=").Append(_sendCalls).Append(" thread=").Append(_sendThread < 0 ? "?" : _sendThread == MainThreadId ? "main" : "other")
                  .Append(" intervalMs p50/p95=").Append(PipelineRules.Fmt(_sendInterval.Pct(50))).Append('/').Append(PipelineRules.Fmt(_sendInterval.Pct(95)))
                  .Append(" orderWaitMs p50/p95/max=").Append(PipelineRules.Fmt(_cycleWait.Pct(50))).Append('/').Append(PipelineRules.Fmt(_cycleWait.Pct(95)))
                  .Append('/').Append(PipelineRules.Fmt(_cycleWait.Pct(100))).Append(" n=").Append(_cycleWait.Count)
                  .Append("] outbox[gameMeasuredMs p50/p95=").Append(PipelineRules.Fmt(_gameDispatch.Pct(50))).Append('/').Append(PipelineRules.Fmt(_gameDispatch.Pct(95)))
                  .Append(" ourMs p50/p95=").Append(PipelineRules.Fmt(_ourDispatch.Pct(50))).Append('/').Append(PipelineRules.Fmt(_ourDispatch.Pct(95)))
                  .Append(" n=").Append(_dispatchCalls)
                  .Append("] voice[move=").Append(_moveShouts).Append(" beforeExec/afterExec=").Append(_moveShoutsBeforeExec).Append('/').Append(_moveShoutsAfterExec)
                  .Append(" msAfterOrder p50=").Append(PipelineRules.Fmt(_shoutSinceIssue.Pct(50)))
                  .Append(" attack=").Append(_attackShouts).Append(" msAfterOrder p50=").Append(PipelineRules.Fmt(_attackShoutSinceRequest.Pct(50)))
                  .Append("] playback[frames=").Append(_frames).Append(" slowed=").Append(_slowFrames).Append(" catchUp=").Append(_fastFrames)
                  .Append(" slowdownLossMsPerMin=").Append(_sampledMs > 0 ? (_slowLossMs / (_sampledMs / 60000.0)).ToString("0") : "-")
                  .Append("] display[").Append(_display).Append(']');
                // 3.2.5: lock statistics since the match started. summaryHold = time the PREVIOUS summaries held the lock.
                sb.Append(" lock[netWaits=").Append(_lockContended)
                  .Append(" waitMs total/max=").Append(PipelineRules.Fmt(Clock.ToMs(_lockWaitTicks))).Append('/').Append(PipelineRules.Fmt(Clock.ToMs(_lockWaitMaxTicks)))
                  .Append(" summaryHoldMs last/max=").Append(PipelineRules.Fmt(Clock.ToMs(_summaryHoldLastTicks))).Append('/').Append(PipelineRules.Fmt(Clock.ToMs(_summaryHoldMaxTicks)))
                  .Append(']');
                if (_phaseErrors > 0) sb.Append(" inputReadErrors=").Append(_phaseErrors);
                _summaryHoldLastTicks = Clock.Now - held;
                if (_summaryHoldLastTicks > _summaryHoldMaxTicks) _summaryHoldMaxTicks = _summaryHoldLastTicks;
            }
            return sb.Append('}').ToString();
        }
    }

    /// <summary>3.2.2 hook group (read-only): the game's network send cycle and its own outbox-wait measurement.</summary>
    internal static class PipelineOutboxPatches
    {
        [HarmonyPatch(typeof(Client), "SendMessages")]
        [HarmonyPrefix]
        private static void SendPrefix() => Pipeline.SendMessagesPrefix();

        [HarmonyPatch(typeof(Client), "OutboxOnDispatch")]
        [HarmonyPostfix]
        private static void DispatchPostfix(ICommand cmd, int ms) => Pipeline.OutboxDispatchPostfix(cmd, ms);
    }

    /// <summary>3.2.2 hook group (read-only): when the game asks for a unit's voice reply to an order.</summary>
    internal static class PipelineShoutPatches
    {
        [HarmonyPatch(typeof(ShoutDatabase), "RequestMoveOrderShout")]
        [HarmonyPrefix]
        private static void MovePrefix() => Pipeline.MoveShoutPrefix();

        [HarmonyPatch(typeof(ShoutDatabase), "RequestAttackOrderShout")]
        [HarmonyPrefix]
        private static void AttackPrefix() => Pipeline.AttackShoutPrefix();
    }
}
