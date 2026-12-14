using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Dow4Fix.Responsive.Trace
{
    /// <summary>
    /// 3.1 DeepTrace: writes two CSV files per match into BepInEx\Dow4Fix\traces\
    ///   orders_*.csv : one row per move order (timeline of every stage)
    ///   ticks_*.csv  : one row per server frame arrival ("A") and per buffer adjustment ("J")
    /// Game threads only enqueue strings; a background thread does all file I/O, so the game never waits on disk.
    /// Nothing here reads or changes game state. Any I/O error turns tracing off for the session (logged once).
    /// </summary>
    internal static class TraceWriter
    {
        internal const string OrdersHeader =
            "order,requestId,outcome,queued,targetEntity,posX,posY,selCount,alreadyMoving,prevState," +
            "pressMs,releaseMs,issueMs,arriveMs,execMs,stateMs,markerMs," +
            "press_to_issue,release_to_issue,issue_to_arrive,arrive_to_exec,issue_to_exec,exec_to_state,issue_to_marker," +
            "appliedTargetMs,shadowTargetMs,queuedFramesAtIssue,onPress,arrivalTick,sendWaitMs";

        internal const string TicksHeader =
            "kind,ms,tick,remainingFrames,delayMs,speed,sinceStoreMs,targetMs,minDelayMs,minRemainSinceAdj,framesSinceAdj,ourMoves,shadowTargetMs";

        private static readonly ConcurrentQueue<(bool orders, string line)> Q = new ConcurrentQueue<(bool, string)>();
        private static readonly object FileLock = new object();
        private static Thread _thread;
        private static volatile bool _failed;
        private static volatile bool _rotate;
        private static StreamWriter _orders, _ticks;
        private static string _dir;
        private static long _epoch;                 // Stopwatch timestamp of this match's time zero
        internal static int OrderRows, TickRows;
        internal static string CurrentStamp;

        internal static bool Active => Settings.TraceEnabled.Value && !_failed;
        internal static bool TicksActive => Active && Settings.TraceTicks.Value;

        internal static void Start(string pluginDir)
        {
            try
            {
                _dir = Path.Combine(Path.GetDirectoryName(pluginDir) ?? ".", "Dow4Fix", "traces");
                _thread = new Thread(Loop) { IsBackground = true, Name = "Dow4Fix.TraceWriter", Priority = ThreadPriority.BelowNormal };
                _thread.Start();
            }
            catch (Exception e) { Fail(e); }
        }

        /// <summary>Milliseconds since this match's time zero (set by the first record of the match).</summary>
        internal static string Ms(long ts)
        {
            if (ts == 0) return "";
            if (_epoch == 0) _epoch = ts;
            return Core.Clock.ToMs(ts - _epoch).ToString("0.0", CultureInfo.InvariantCulture);
        }

        internal static string D(double v) => double.IsNaN(v) || double.IsInfinity(v) ? "" : v.ToString("0.0", CultureInfo.InvariantCulture);
        internal static string Diff(long a, long b) => a == 0 || b == 0 ? "" : D(Core.Clock.ToMs(b - a));

        internal static void Order(string line) { if (Active) Q.Enqueue((true, line)); }
        internal static void Tick(string line) { if (TicksActive) Q.Enqueue((false, line)); }

        /// <summary>Match ended: finish these files; the next record starts new ones.</summary>
        internal static void EndMatch()
        {
            _rotate = true;
        }

        private static void Loop()
        {
            var sbO = new StringBuilder(); var sbT = new StringBuilder();
            while (true)
            {
                try
                {
                    Thread.Sleep(1000);
                    if (_failed) return;
                    sbO.Clear(); sbT.Clear();
                    while (Q.TryDequeue(out var item)) (item.orders ? sbO : sbT).Append(item.line).Append("\r\n");
                    lock (FileLock)
                    {
                        if (sbO.Length > 0 || sbT.Length > 0) EnsureOpen();
                        if (sbO.Length > 0) { _orders.Write(sbO.ToString()); _orders.Flush(); }
                        if (sbT.Length > 0) { _ticks.Write(sbT.ToString()); _ticks.Flush(); }
                        if (_rotate && Q.IsEmpty) { CloseFiles(); _rotate = false; _epoch = 0; }
                    }
                }
                catch (Exception e) { Fail(e); return; }
            }
        }

        private static void EnsureOpen()
        {
            if (_orders != null) return;
            Directory.CreateDirectory(_dir);
            CurrentStamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
            _orders = new StreamWriter(Path.Combine(_dir, "orders_" + CurrentStamp + ".csv"), false, new UTF8Encoding(false));
            _ticks = new StreamWriter(Path.Combine(_dir, "ticks_" + CurrentStamp + ".csv"), false, new UTF8Encoding(false));
            _orders.Write(OrdersHeader + (ResearchTrace.Enabled ? OrderJournal.Header : "") + "\r\n");
            _ticks.Write(TicksHeader + (ResearchTrace.Enabled ? ",recurringRiskBefore" : "") + "\r\n");
            OrderRows = TickRows = 0;
            Plugin.L.LogInfo("[trace] writing BepInEx\\Dow4Fix\\traces\\orders_" + CurrentStamp + ".csv and ticks_" + CurrentStamp + ".csv");
        }

        private static void CloseFiles()
        {
            try { _orders?.Dispose(); } catch { }
            try { _ticks?.Dispose(); } catch { }
            if (_orders != null) Plugin.L.LogInfo("[trace] match files closed (" + CurrentStamp + ").");
            _orders = null; _ticks = null;
        }

        private static void Fail(Exception e)
        {
            if (_failed) return;
            _failed = true;
            Plugin.L.LogWarning("[trace] tracing turned off for this session (file problem, nothing else affected): " + e.Message);
            lock (FileLock) CloseFiles();
        }
    }
}
