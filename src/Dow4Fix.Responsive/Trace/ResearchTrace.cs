// Private, opt-in measurements only. No calls to the game, scheduling or input logic.
using System;
using System.Collections.Generic;
using System.Globalization;
using Dow4Fix.Responsive.Core;

namespace Dow4Fix.Responsive.Trace
{
    // Single stream. The label for arrival i is decided using arrivals through i-1.
    internal sealed class GapObserver
    {
        private readonly long[] _clusters = new long[20];
        private readonly long[] _predictions = new long[20];
        private int _next, _expected;
        private long _last = -1, _gap = -1, _start = -1;
        public void Clear()
        {
            _last = _gap = _start = -1;
            _next = _expected = 0;
            Array.Clear(_clusters, 0, _clusters.Length);
            Array.Clear(_predictions, 0, _predictions.Length);
        }
        public bool Observe(int tick, long now)
        {
            if (tick < 0 || now < 0) { Clear(); return false; }
            if (_last >= 0 && (tick != _expected || now < _last)) Clear();
            bool risk = false;
            for (int i = 0; i < _predictions.Length; i++)
            {
                long due = _predictions[i];
                if (due != 0 && _last >= due - Clock.FromMs(2000) && _last < due + Clock.FromMs(1600))
                    risk = true;
            }
            if (_last >= 0 && now - _last > Clock.FromMs(125) &&
                (_start < 0 || now - _start >= Clock.FromMs(4000)))
            {
                if (_gap >= 0 && now - _gap <= Clock.FromMs(1100))
                {
                    _start = _gap;
                    _gap = -1;
                    bool confirmed = false;
                    foreach (var c in _clusters)
                        if (c > 0 && Math.Abs(_start - c - Clock.FromMs(62500)) <= Clock.FromMs(2500))
                            confirmed = true;
                    _clusters[_next] = _start;
                    _predictions[_next] = confirmed ? _start + Clock.FromMs(62500) : 0;
                    _next = (_next + 1) % _clusters.Length;
                }
                else _gap = now;
            }
            _expected = unchecked(tick + 1);
            _last = now;
            return risk;
        }
    }

    // Request hooks run after the original operation. Dispatch or a cycle can have
    // occurred already. Keep independent observations until the order row is drained.
    internal sealed class OrderJournal
    {
        internal const string Header = ",requestPath,execMatch,previousMoveSamePressSelection,firstCycleMs,dispatchCallbackMs,outboxReportedMs,dispatchStatus";
        private sealed class Entry
        {
            public int Requests, Dispatches, Account, CallbackAccount, Reported;
            public long Start, Callback;
            public bool Remote;
            public string Same = "";
        }
        private readonly Dictionary<int, Entry> _records = new Dictionary<int, Entry>();
        private readonly long[] _cycles = new long[4096];
        private int _index, _count;
        private long _lostThrough, _lastPress;
        private int[] _previous;
        private Entry Get(int id)
        {
            if (_records.TryGetValue(id, out var row)) return row;
            if (_records.Count >= 16384) return null;
            return _records[id] = new Entry();
        }
        public void Clear()
        {
            lock (_records)
            {
                _records.Clear(); _index = _count = 0;
                _lostThrough = _lastPress = 0; _previous = null;
            }
        }
        public void Cycle(long ts)
        {
            lock (_records)
            {
                if (_count == _cycles.Length) _lostThrough = Math.Max(_lostThrough, _cycles[_index]);
                else _count++;
                _cycles[_index] = ts;
                _index = (_index + 1) % _cycles.Length;
            }
        }
        public void Dispatch(int id, int op, int ms, long ts)
        {
            lock (_records)
            {
                var a = Get(id);
                if (a == null) return;
                a.Dispatches++; a.CallbackAccount = op; a.Reported = ms; a.Callback = ts;
            }
        }
        public void Issue(int id, int op, long ts, bool remote, long press, int[] selected)
        {
            // Compare the set on two adjacent movement requests. Never emit unit IDs.
            int[] sorted = selected == null ? null : (int[])selected.Clone();
            if (sorted != null) Array.Sort(sorted);
            lock (_records)
            {
                var a = Get(id);
                if (a == null) return;
                a.Requests++; a.Account = op; a.Start = ts; a.Remote = remote;
                if (press > 0 && press == _lastPress && sorted != null && sorted.Length > 0 &&
                    _previous != null && _previous.Length > 0)
                {
                    bool same = sorted.Length == _previous.Length;
                    for (int i = 0; same && i < sorted.Length; i++) same = sorted[i] == _previous[i];
                    a.Same = same ? "1" : "0";
                }
                _previous = sorted; _lastPress = press;
            }
        }
        private static string Delta(long start, long end) =>
            Clock.ToMs(end - start).ToString("0.000", CultureInfo.InvariantCulture);
        public string Columns(int id, long start, long arrival, string match)
        {
            lock (_records)
            {
                if (!_records.TryGetValue(id, out var a) || a.Requests == 0)
                    return ",," + match + ",,,,,noRequest";
                if (a.Requests != 1 || a.Start != start)
                    return ",," + match + ",,,,,ambiguousId";
                string prefix = (a.Remote ? ",remote," : ",local,") + match + "," + a.Same + ",";
                if (!a.Remote) return prefix + ",,,offline";
                string cycle = "";
                // The earliest observed cycle may have begun during Request. It is not a send timestamp.
                if (start > _lostThrough && arrival >= start)
                {
                    long best = long.MaxValue;
                    for (int i = 0; i < _count; i++)
                        if (_cycles[i] >= start && _cycles[i] <= arrival && _cycles[i] < best) best = _cycles[i];
                    if (best != long.MaxValue) cycle = Delta(start, best);
                }
                prefix += cycle + ",";
                if (a.Dispatches == 0) return prefix + ",,missing";
                if (a.Dispatches != 1) return prefix + ",,ambiguousDispatch";
                if (a.CallbackAccount != a.Account) return prefix + ",,operatorMismatch";
                if (arrival < start || a.Callback < start || a.Callback > arrival || a.Reported < 0)
                    return prefix + ",,unverifiedTime";
                return prefix + Delta(start, a.Callback) + "," + a.Reported.ToString(CultureInfo.InvariantCulture) + ",observed";
            }
        }
    }
    internal static class ResearchTrace
    {
        // Latched once at startup. A fault leaves the CSV width unchanged for this session.
        internal static bool Enabled;
        internal static volatile bool Fault;
        internal static readonly OrderJournal Journal = new OrderJournal();
        private static readonly GapObserver Detector = new GapObserver();
        internal static void Reset()
        {
            if (!Enabled) return;
            lock (Detector) Detector.Clear();
            Journal.Clear();
        }
        internal static string Risk(int tick, long now)
        {
            if (!Enabled) return "";
            if (Fault) return ",";
            try { lock (Detector) return Detector.Observe(tick, now) ? ",1" : ",0"; }
            catch (Exception) { Fault = true; return ","; }
        }
        internal static string Speed(float value)
        {
            return float.IsNaN(value) || float.IsInfinity(value) ? "" :
                value.ToString(Enabled ? "0.0000" : "0.0", CultureInfo.InvariantCulture);
        }
        internal static string Columns(int key, long issue, long arrival, string match)
        {
            if (!Enabled) return "";
            if (!Fault) try { return Journal.Columns(key, issue, arrival, match); }
            catch (Exception) { Fault = true; }
            return ",,,,,,,probeFault";
        }
    }
}
