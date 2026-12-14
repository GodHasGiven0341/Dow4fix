using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Dow4Fix.Responsive.Buffer;
using Dow4Fix.Responsive.Core;
using Dow4Fix.Responsive.Selection;

namespace Dow4Fix.Responsive.Diagnostics
{
    /// <summary>
    /// Low-overhead counters, a once-per-interval structured summary line, and an optional 1 Hz CSV.
    /// All measurements use the monotonic Stopwatch clock. Labels in the docs say which values are
    /// MEASURED and which are INFERRED. No per-frame allocation; one string per second at most.
    /// </summary>
    internal static class Telemetry
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>Guards buffer values written from the thread that runs the game's policy callbacks.</summary>
        public static readonly object Sync = new object();

        // --- watchdog ---
        public static volatile bool CurrentlyStalled;
        /// <summary>Client frame time P95 in seconds, refreshed once per second on the main thread, safe to read anywhere.</summary>
        public static double FrameP95Sec = double.NaN;
        public static int LongStalls, MainThreadStalls, SlotLeftEvents;
        private static long _tickGapsAtInterval;

        // --- frame timing (main thread) ---
        public static readonly RollingWindow FrameMs = new RollingWindow(600);
        private static long _lastFrameTs;
        private static double _frameMaxInterval, _frameMaxSecond;

        // --- buffer (Store may run off the main thread: Interlocked) ---
        public static int Arrivals;
        public static int AdjustCalls, CapCalls, CapEpisodes, NetStarvations, SimStalls;
        public static double StallMs, CatchupMs, SlowMs;
        public static double NativeTargetMax, NativeTargetSum; public static int NativeTargetN;
        public static double LastNativeTarget = double.NaN, LastAppliedTarget = double.NaN, LastFloor = double.NaN;
        public static int RemainingMin = int.MaxValue, RemainingMax = int.MinValue;
        public static float LastSpeed = float.NaN;
        public static JitterStats LastJitter;
        public static string ControllerStateName = "-";
        public static string BufferModeName = "-";

        // --- verification (game's own checksum status) ---
        public static bool VerificationKnown, VerificationValid = true;
        public static int LastInvalidTick = -1, InvalidTransitions;

        // --- selection ---
        public static SelectionPredictor Predictor;
        public static int FramesPredicted, OtherOperatorMessages, AttackMoveKept, PanelRefreshes;

        private static long _intervalStart, _secondStart;
        private static int _gc0, _gc1, _gc2;
        private static StreamWriter _csv;
        private static readonly StringBuilder _sb = new StringBuilder(1024);
        private static int _csvArrivals, _csvStarvations, _csvSimStalls, _csvConfirmed;

        public static void Init()
        {
            _intervalStart = _secondStart = Clock.Now;
            _gc0 = GC.CollectionCount(0); _gc1 = GC.CollectionCount(1); _gc2 = GC.CollectionCount(2);
            if (Settings.CsvEnabled.Value) OpenCsv();
        }

        /// <summary>Call once per rendered frame (SelectionManager.UpdateSelection prefix).</summary>
        public static void OnFrame(long now)
        {
            if (_lastFrameTs != 0)
            {
                double ms = Clock.ToMs(now - _lastFrameTs);
                if (ms < 5000) { FrameMs.Add(ms); if (ms > _frameMaxInterval) _frameMaxInterval = ms; if (ms > _frameMaxSecond) _frameMaxSecond = ms; }
                // 1-5 s: a real hitch (or a loading moment). Longer gaps are time spent outside a battle (menus, lobby),
                // because this hook only runs during battles: not a frame, so not reported (2.1.1 logged a 30-minute "frame").
                if (ms >= 1000 && ms < 5000)
                {
                    MainThreadStalls++;
                    Plugin.L.LogWarning("[watchdog] one client frame took " + ms.ToString("0", Inv) +
                                        " ms (the game's main thread was blocked; loading screens also do this)");
                }
            }
            _lastFrameTs = now;
            if (Features.On(Feature.MoveProbe)) Movement.MoveProbePatches.Probe.Tick(now);
            Tick(now);
        }

        public static void OnNativeTarget(double t)
        {
            LastNativeTarget = t;
            if (t > NativeTargetMax) NativeTargetMax = t;
            NativeTargetSum += t; NativeTargetN++;
        }

        public static void Tick(long now)
        {
            if (Clock.ToMs(now - _secondStart) >= 1000)
            {
                _secondStart = now;
                FrameP95Sec = FrameMs.Percentile(95) / 1000.0;
                if (_csv != null) CsvRow(now);
            }
            int interval = Settings.Clamp(Settings.SummaryIntervalSeconds, 10, 600);
            if (Clock.ToMs(now - _intervalStart) >= interval * 1000.0)
            {
                _intervalStart = now;
                if (Settings.VerbosityValue != Verbosity.Off) Summary(interval);
                ResetInterval();
            }
        }

        // 3.2.5: cost of producing the summary line itself (main thread).
        private static long _summaryLastTicks, _summaryMaxTicks;

        private static void Summary(int interval)
        {
            long t0 = Clock.Now;
            lock (Sync) SummaryLocked(interval);
            long d = Clock.Now - t0;
            _summaryLastTicks = d;
            if (d > _summaryMaxTicks) _summaryMaxTicks = d;
            // "S" row in ticks_*.csv: when the summary ran and how long it took (delayMs column), on the same clock as F and A rows.
            try
            {
                if (Settings.TraceTicks.Value && Trace.TraceWriter.TicksActive)
                    Trace.TraceWriter.Tick("S," + Trace.TraceWriter.Ms(t0) + ",-1,," + Trace.TraceWriter.D(Clock.ToMs(d)) + ",,,,,,,0," +
                                           (Trace.ResearchTrace.Enabled ? "," : ""));
            }
            catch (Exception) { }
        }

        private static void SummaryLocked(int interval)
        {
            var p = Predictor;
            bool anything = (p != null && (p.Sent > 0 || p.Unmatched > 0)) || Volatile.Read(ref Arrivals) > 0 ||
                            (Features.On(Feature.MoveProbe) && (Movement.MoveProbePatches.Probe.HasActivity ||
                                                                Volatile.Read(ref Movement.MoveProbePatches.RequestHookCalls) > 0));
            if (!anything)
            {
                if (_matchEnding) Plugin.L.LogInfo("[summary " + interval + "s] no activity since the previous summary (nothing lost).");
                return;
            }

            _sb.Clear();
            _sb.Append("[summary ").Append(interval).Append("s]");
            if (p != null)
            {
                _sb.Append(" sel{sent=").Append(p.Sent).Append(" confirmed=").Append(p.Confirmed)
                   .Append(" superseded=").Append(p.Superseded).Append(" expired=").Append(p.Expired)
                   .Append(" unmatched=").Append(p.Unmatched).Append(" otherOperator=").Append(OtherOperatorMessages)
                   .Append(" redundantSetMain=").Append(p.RedundantSetMain)
                   .Append(" msgIdsEqualCmd=").Append(p.IdsMatchedCommand).Append('/').Append(p.IdsCompared)
                   .Append(" confirmMs[p50/p90/p95/p99]=").Append(F(p.ConfirmMs.Percentile(50))).Append('/')
                   .Append(F(p.ConfirmMs.Percentile(90))).Append('/').Append(F(p.ConfirmMs.Percentile(95))).Append('/')
                   .Append(F(p.ConfirmMs.Percentile(99)))
                   .Append(" showMs[p50/p95]=").Append(F(p.ShowMs.Percentile(50))).Append('/').Append(F(p.ShowMs.Percentile(95)))
                   .Append(" match[exact/fifo]=").Append(p.ExactMatches).Append('/').Append(p.FifoMatches)
                   .Append(" fifoByMode[add/remove/clear/main]=").Append(p.FifoByMode[0]).Append('/').Append(p.FifoByMode[1]).Append('/')
                   .Append(p.FifoByMode[2]).Append('/').Append(p.FifoByMode[3])
                   .Append(" msgVsCmd[fewer/more/other]=").Append(p.MsgSubsetOfCmd).Append('/').Append(p.MsgSupersetOfCmd).Append('/').Append(p.MsgOtherThanCmd)
                   .Append(" predictedFrames=").Append(FramesPredicted).Append(" attackMoveKept=").Append(AttackMoveKept)
                   .Append(" panelRefreshes=").Append(PanelRefreshes).Append('}');
            }
            if (Features.On(Feature.MoveProbe))
            {
                Movement.MoveProbePatches.Probe.SnapshotAndReset(out var c, out var c2m, out var c2eStand, out var e2m, out var c2eMov);
                Movement.MoveProbePatches.TakeHookCounts(out int hookCalls, out int hookMoves);
                _sb.Append(" move{requestHook[calls/moves]=").Append(hookCalls).Append('/').Append(hookMoves)
                   .Append(" orders=").Append(c.Orders).Append(" executed=").Append(c.Executed)
                   .Append(" fromStanding=").Append(c.FromStanding).Append(" alreadyMoving=").Append(c.AlreadyMoving)
                   .Append(" startSeen=").Append(c.StartSeen).Append(" noStartEvent=").Append(c.NoStartEvent).Append(" ambiguous=").Append(c.Ambiguous)
                   .Append(" emptySelection=").Append(c.EmptySelection).Append(" execWithoutIssue=").Append(c.ExecWithoutIssue).Append(" pairedById=").Append(c.MatchedById).Append(" pairedFifo=").Append(c.MatchedFifo)
                   .Append(" neverExecuted=").Append(c.NeverExecuted)
                   .Append(" | match so far [p50/p90/p95/p99/max (n)]: clickToMoveStateMs=").Append(Pc(c2m))
                   .Append(" clickToExecMs(standing)=").Append(Pc(c2eStand)).Append(" execToMoveStateMs=").Append(Pc(e2m))
                   .Append(" clickToExecMs(alreadyMoving)=").Append(Pc(c2eMov)).Append('}');
            }
            var j = LastJitter;
            _sb.Append(" buf{mode=").Append(BufferModeName).Append(" state=").Append(ControllerStateName)
               .Append(" arrivals=").Append(Volatile.Read(ref Arrivals))
               .Append(" tickMs=").Append(j.Valid ? F(j.TickSec * 1000) : "?")
               .Append(" jitterMs[p50/p95/p99]=").Append(j.Valid ? F(j.P50 * 1000) + "/" + F(j.P95 * 1000) + "/" + F(j.P99 * 1000) : "?")
               .Append(" floorMs=").Append(F(LastFloor * 1000))
               .Append(" nativeTargetMs[avg/max]=").Append(NativeTargetN > 0 ? F(NativeTargetSum / NativeTargetN * 1000) : "?").Append('/')
               .Append(NativeTargetN > 0 ? F(NativeTargetMax * 1000) : "?")
               .Append(" appliedTargetMs=").Append(F(LastAppliedTarget * 1000))
               .Append(" adjustCalls=").Append(Volatile.Read(ref AdjustCalls))
               .Append(" tickGaps=").Append(Buffer.BufferPatches.TickGaps - _tickGapsAtInterval)
               .Append(" capEpisodes=").Append(CapEpisodes).Append(" capCalls=").Append(CapCalls)
               .Append(" netStarvations=").Append(NetStarvations).Append(" simStalls=").Append(SimStalls)
               .Append(" stallMs=").Append(F(StallMs)).Append(" catchupMs=").Append(F(CatchupMs)).Append(" slowMs=").Append(F(SlowMs))
               .Append(" queued[min/max]=").Append(RemainingMin == int.MaxValue ? "?" : RemainingMin.ToString(Inv)).Append('/')
               .Append(RemainingMax == int.MinValue ? "?" : RemainingMax.ToString(Inv)).Append('}');
            _sb.Append(" frame{ms[p50/p95/p99/max]=").Append(F(FrameMs.Percentile(50))).Append('/').Append(F(FrameMs.Percentile(95)))
               .Append('/').Append(F(FrameMs.Percentile(99))).Append('/').Append(F(_frameMaxInterval))
               .Append(" managedGC[0/1/2]=").Append(GC.CollectionCount(0) - _gc0).Append('/').Append(GC.CollectionCount(1) - _gc1)
               .Append('/').Append(GC.CollectionCount(2) - _gc2).Append('}');
            _sb.Append(" ").Append(Buffer.BufferPatches.Summary31()).Append(" ").Append(Trace.DeepTrace.Summary() + Input.MoveOnPress.Summary() + Trace.Pipeline.Summary() + Display.FrameQueue.Summary());
            _sb.Append(" watchdog{longStalls=").Append(LongStalls).Append(" mainThreadStalls=").Append(MainThreadStalls)
               .Append(" slotLeftEvents=").Append(SlotLeftEvents).Append('}');
            _sb.Append(" verify{").Append(VerificationKnown ? (VerificationValid ? "valid" : "INVALID") : "unknown")
               .Append(" lastInvalidTick=").Append(LastInvalidTick).Append(" invalidEvents=").Append(InvalidTransitions).Append('}');
            _sb.Append(" cost{prevSummaryMs=").Append(F(Clock.ToMs(_summaryLastTicks))).Append(" maxSummaryMs=").Append(F(Clock.ToMs(_summaryMaxTicks)))
               .Append(" managedHeapMB=").Append((GC.GetTotalMemory(false) / 1048576.0).ToString("0.0", Inv)).Append('}');
            Plugin.L.LogInfo(_sb.ToString());
        }

        private static void ResetInterval()
        {
            lock (Sync) ResetIntervalLocked();
        }

        private static void ResetIntervalLocked()
        {
            LongStalls = MainThreadStalls = SlotLeftEvents = 0;
            _tickGapsAtInterval = Buffer.BufferPatches.TickGaps;
            Predictor?.ResetCounters();
            FramesPredicted = OtherOperatorMessages = AttackMoveKept = PanelRefreshes = 0;
            Interlocked.Exchange(ref Arrivals, 0);
            Interlocked.Exchange(ref AdjustCalls, 0);
            CapCalls = CapEpisodes = NetStarvations = SimStalls = 0;
            StallMs = CatchupMs = SlowMs = 0;
            NativeTargetMax = NativeTargetSum = 0; NativeTargetN = 0;
            RemainingMin = int.MaxValue; RemainingMax = int.MinValue;
            _frameMaxInterval = 0;
            _csvArrivals = _csvStarvations = _csvSimStalls = _csvConfirmed = 0; // CSV deltas are per second against these
            _gc0 = GC.CollectionCount(0); _gc1 = GC.CollectionCount(1); _gc2 = GC.CollectionCount(2);
        }

        /// <summary>Match ended or was cleaned up: write a final summary for the partial interval now, so nothing
        /// measured since the last periodic line is lost when per-match state is cleared.</summary>
        private static bool _matchEnding;

        public static void MatchEndSummary(string why)
        {
            try
            {
                long now = Clock.Now;
                int secs = (int)Math.Max(1, Clock.ToMs(now - _intervalStart) / 1000);
                if (Settings.VerbosityValue != Verbosity.Off)
                {
                    Plugin.L.LogInfo("[match end: " + why + "]");
                    _matchEnding = true;
                    try { Summary(secs); } finally { _matchEnding = false; }
                }
                _intervalStart = now;
                ResetInterval();
                Flush();
            }
            catch { }
        }

        public static void Event(string text)
        {
            if (Settings.VerbosityValue == Verbosity.Detailed) Plugin.L.LogInfo("[event] " + text);
        }

        // ---------------- CSV ----------------

        private static void OpenCsv()
        {
            try
            {
                string dir = Path.Combine(Path.GetDirectoryName(typeof(Telemetry).Assembly.Location) ?? ".", "telemetry");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "session_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", Inv) + ".csv");
                _csv = new StreamWriter(file, false, new UTF8Encoding(false), 65536);
                _csv.WriteLine("t_s,buffer_mode,state,floor_ms,native_target_ms,applied_target_ms,queued_frames,playback_speed," +
                               "jitter_p50_ms,jitter_p99_ms,tick_ms,arrivals,net_starvations,sim_stalls,frame_p95_ms,frame_max_ms," +
                               "pending_selects,confirmed,confirm_p50_ms,confirm_p95_ms,verify_valid");
                Plugin.L.LogInfo("Telemetry CSV: " + file);
            }
            catch (Exception e)
            {
                _csv = null;
                Plugin.L.LogWarning("CSV telemetry disabled, could not open file: " + e.Message);
            }
        }

        private static long _csvStart;
        private static int _csvRows;

        private static void CsvRow(long now)
        {
            try
            {
                if (_csvStart == 0) _csvStart = now;
                var p = Predictor;
                var j = LastJitter;
                int arrivals = Volatile.Read(ref Arrivals);
                int conf = p?.Confirmed ?? 0;
                _sb.Clear();
                _sb.Append(F(Clock.ToSec(now - _csvStart))).Append(',').Append(BufferModeName).Append(',').Append(ControllerStateName).Append(',')
                   .Append(F(LastFloor * 1000)).Append(',').Append(F(LastNativeTarget * 1000)).Append(',').Append(F(LastAppliedTarget * 1000)).Append(',')
                   .Append(RemainingMax == int.MinValue ? "" : RemainingMax.ToString(Inv)).Append(',').Append(F(LastSpeed)).Append(',')
                   .Append(j.Valid ? F(j.P50 * 1000) : "").Append(',').Append(j.Valid ? F(j.P99 * 1000) : "").Append(',')
                   .Append(j.Valid ? F(j.TickSec * 1000) : "").Append(',')
                   .Append(arrivals - _csvArrivals).Append(',').Append(NetStarvations - _csvStarvations).Append(',').Append(SimStalls - _csvSimStalls).Append(',')
                   .Append(F(FrameMs.Percentile(95))).Append(',').Append(F(_frameMaxSecond)).Append(',')
                   .Append(p?.PendingCount ?? 0).Append(',').Append(conf - _csvConfirmed).Append(',')
                   .Append(p != null ? F(p.ConfirmMs.Percentile(50)) : "").Append(',').Append(p != null ? F(p.ConfirmMs.Percentile(95)) : "").Append(',')
                   .Append(VerificationKnown ? (VerificationValid ? "1" : "0") : "");
                _csv.WriteLine(_sb.ToString());
                _frameMaxSecond = 0;
                _csvArrivals = arrivals; _csvStarvations = NetStarvations; _csvSimStalls = SimStalls; _csvConfirmed = conf;
                if (++_csvRows % 10 == 0) _csv.Flush();
            }
            catch (Exception e)
            {
                try { _csv?.Dispose(); } catch { }
                _csv = null;
                Plugin.L.LogWarning("CSV telemetry stopped: " + e.Message);
            }
        }

        public static void Flush()
        {
            try { _csv?.Flush(); } catch { }
        }

        private static string Pc(double[] p) => F(p[0]) + "/" + F(p[1]) + "/" + F(p[2]) + "/" + F(p[3]) + "/" + F(p[4]) + " (n=" + F(p[5]) + ")";

        private static string F(double v) => double.IsNaN(v) || double.IsInfinity(v) ? "" : v.ToString("0.#", Inv);
    }
}
