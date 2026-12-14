using System.Collections.Generic;
using Dow4Fix.Responsive.Core;

namespace Dow4Fix.Responsive.Movement
{
    /// <summary>Counters for one reporting interval, taken atomically with SnapshotAndReset.</summary>
    internal struct MoveCounters
    {
        public int Orders, Executed, FromStanding, AlreadyMoving, StartSeen, NoStartEvent, Ambiguous,
                   EmptySelection, ExecWithoutIssue, NeverExecuted, MatchedById, MatchedFifo;
    }

    /// <summary>
    /// Movement-order latency, read-only, MEASURED at three points:
    ///   t0  your client issues the move              Local/RemoteCommandHandler.Request(cmd) with cmd.CommandId == MoveCommand
    ///                                                (main thread, the frame of the click; 3.0.1 - Battle.RequestMove is
    ///                                                never reached by a hook in game 1.0.7, see HANDOFF section 17)
    ///   t1  the simulation executes YOUR command     MoveCommandExecutor.Execute with command.OperatorId == local operator
    ///   t2  a unit of THAT order's selection         first model of the unit entering Moving/Charging/Retreating,
    ///       switches into a moving state             as the UnitMovementStateChangeMessage reaches the client
    ///
    /// t2 is the movement-STATE message reaching the client, not rendered displacement (a proxy; visible motion is
    /// not measured here). Moving shares its value (3) with Consolidating in the game's enum.
    ///
    /// Attribution (2.2.1, after ChatGPT's audit of 2.2.0):
    ///  - each order gets its own frozen snapshot of the selection the player saw when it was issued (predicted
    ///    selection, i.e. what the simulation will hold when the order executes, since commands run in send order);
    ///  - a start event closes an order only if exactly one open order's snapshot contains that unit; otherwise
    ///    those orders are closed unrecorded and each one is counted as Ambiguous (3.0.2: per order, was per event);
    ///  - every model's movement state is tracked from all events, so an order is classified at snapshot time as
    ///    FromStanding (no unit in it moving) or AlreadyMoving (redirect: no start event expected; only t1 - t0 kept).
    /// Issue -> execution pairing is FIFO per operator (one operator's commands execute in send order). If an issue
    /// produces no command (e.g. empty selection), FIFO can shift; empty-selection orders are dropped to limit that.
    /// 3.0.1: pairing is by the command's RequestId when the same id is seen at issue and at execution; FIFO is the
    /// fallback. MatchedById / MatchedFifo count which one was used.
    /// Thread safety: t1 arrives on the simulation thread; all state is under one lock.
    /// </summary>
    internal sealed class MoveProbe
    {
        public const int NoKey = int.MinValue;
        public const int StateCulled = -1, StateMoving = 3, StateCharging = 4, StateRetreating = 5; // VERIFIED enum constants
        private const double StartWindowMs = 3000;
        private const double MaxUnexecutedAgeMs = 10000;

        private sealed class Order
        {
            public long T0, T1;
            public int Key = NoKey;
            public bool Executed, Captured, AlreadyMoving;
            public int[] Sel;
            // 3.1 DeepTrace
            public OrderInfo Info;
            public long TArrive, TStart, TMarker, ReadyAt;
            public int ArrivalTick = -1;
            public double SendWaitMs = double.NaN;  // 3.2.2: request -> start of the game's next network send cycle
            public int PrevState = int.MinValue;
            public string Outcome, ExecMatch;
        }

        /// <summary>3.1: details known when the order is issued (all optional).</summary>
        public struct OrderInfo
        {
            public long TPress, TRelease;          // last right-button press / release before the order (0 = none)
            public bool Queued;                   // MoveCommand.IsQueuedOrder (shift)
            public int TargetEntity;              // MoveCommand.TargetEntityId (-1 = ground)
            public float PosX, PosY;              // MoveCommand.Position
            public double AppliedTargetMs, ShadowTargetMs; // buffer target in force / shadow controller's choice at issue
            public int QueuedFrames;              // frames waiting in the playback buffer at issue (-1 unknown)
            public bool OnPress;                  // 3.2: sent on the button press by Move on press
            public long TMarkerEarly;             // 3.1.1: game marker shown up to 1 s BEFORE the order was sent, at its target (0 = none)
        }

        /// <summary>3.1: one finished order for the orders trace file. Times are Stopwatch timestamps (0 = not seen).</summary>
        public sealed class OrderTrace
        {
            public int Key, SelCount, PrevState;
            public int ArrivalTick = -1;
            public double SendWaitMs = double.NaN;
            public long T0, TPress, TRelease, TArrive, T1, TStart, TMarker;
            public bool AlreadyMoving;
            public OrderInfo Info;
            public string Outcome, ExecMatch;
        }

        private readonly List<Order> _closed = new List<Order>();
        private const double MarkerGraceMs = 2500;   // keep a closed order this long so a late marker can still attach

        private readonly object _lock = new object();
        private readonly List<Order> _orders = new List<Order>();
        private readonly Dictionary<int, int> _modelState = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _modelUnit = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _unitMovingModels = new Dictionary<int, int>();
        private MoveCounters _c;

        private readonly RollingWindow _clickToMoveState = new RollingWindow(512);
        private readonly RollingWindow _clickToExecStanding = new RollingWindow(512);
        private readonly RollingWindow _execToMoveState = new RollingWindow(512);
        private readonly RollingWindow _clickToExecMoving = new RollingWindow(512);

        /// <summary>An issued order still needs its selection snapshot (main thread should capture this frame).</summary>
        public bool NeedsSnapshot
        {
            get { lock (_lock) { for (int i = 0; i < _orders.Count; i++) if (!_orders[i].Captured) return true; return false; } }
        }

        public void OnIssued(long now) => OnIssued(now, NoKey);

        /// <summary>Main thread: an order was issued at <paramref name="now"/>. <paramref name="key"/> is the game's
        /// RequestId for the command when known (3.0.1), used to pair it with its execution exactly.</summary>
        public void OnIssued(long now, int key) => OnIssued(now, key, default);

        public void OnIssued(long now, int key, OrderInfo info)
        {
            lock (_lock)
            {
                ExpireNoLock(now);
                if (_orders.Count < 64) _orders.Add(new Order { T0 = now, Key = key, Info = info });
                _c.Orders++;
            }
        }

        /// <summary>3.1, network thread: the server frame carrying our command (by RequestId) was stored.</summary>
        /// <summary>3.2.2, network code: the game's send cycle picked up this order after waitMs.</summary>
        public void OnSendCycle(int key, double waitMs)
        {
            lock (_lock)
                for (int i = 0; i < _orders.Count; i++)
                    if (_orders[i].Key == key && double.IsNaN(_orders[i].SendWaitMs)) { _orders[i].SendWaitMs = waitMs; return; }
        }

        public void OnArrived(long now, int key, int tick = -1)
        {
            lock (_lock)
                for (int i = 0; i < _orders.Count; i++)
                    if (_orders[i].Key == key && _orders[i].TArrive == 0) { _orders[i].TArrive = now; _orders[i].ArrivalTick = tick; return; }
        }

        /// <summary>3.1, main thread: the game showed its move marker at (x, z). Attaches it to the newest order
        /// (open or recently closed) issued within the last 3 s whose target is within 2 units. Returns that order's
        /// issue timestamp, or 0 if none matched.</summary>
        public long OnMarker(long now, float x, float z)
        {
            lock (_lock)
            {
                Order best = null;
                foreach (var list in new[] { _orders, _closed })
                    for (int i = 0; i < list.Count; i++)
                    {
                        var o = list[i];
                        if (o.TMarker != 0 || Clock.ToMs(now - o.T0) > 3000 || now < o.T0) continue;
                        float dx = o.Info.PosX - x, dz = o.Info.PosY - z;
                        if (dx * dx + dz * dz > 4f) continue;
                        if (best == null || o.T0 > best.T0) best = o;
                    }
                if (best == null) return 0;
                best.TMarker = now;
                return best.T0;
            }
        }

        /// <summary>3.1: closed orders whose marker grace period is over (or all of them when flushing).</summary>
        public void DrainClosed(long now, List<OrderTrace> into, bool all = false)
        {
            lock (_lock)
            {
                ExpireNoLock(now);
                for (int i = 0; i < _closed.Count; i++)
                {
                    var o = _closed[i];
                    if (!all && now < o.ReadyAt) continue;
                    into.Add(new OrderTrace
                    {
                        Key = o.Key, SelCount = o.Sel?.Length ?? 0, PrevState = o.PrevState, T0 = o.T0,
                        TPress = o.Info.TPress, TRelease = o.Info.TRelease, TArrive = o.TArrive, T1 = o.T1,
                        ArrivalTick = o.ArrivalTick, SendWaitMs = o.SendWaitMs,
                        TStart = o.TStart, TMarker = o.TMarker, AlreadyMoving = o.AlreadyMoving, Info = o.Info, Outcome = o.Outcome, ExecMatch = o.ExecMatch
                    });
                    _closed.RemoveAt(i); i--;
                }
            }
        }

        private void CloseNoLock(Order o, string outcome, long now)
        {
            o.Outcome = outcome;
            o.ReadyAt = now + (long)(MarkerGraceMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            if (_closed.Count < 512) _closed.Add(o);
        }

        /// <summary>Main thread: the selection the player currently sees (after prediction). Frozen into each uncaptured order.</summary>
        public void CaptureSelection(int[] ids)
        {
            lock (_lock)
            {
                for (int i = _orders.Count - 1; i >= 0; i--)
                {
                    var o = _orders[i];
                    if (o.Captured) continue;
                    if (ids.Length == 0) { _orders.RemoveAt(i); _c.EmptySelection++; o.Sel = ids; CloseNoLock(o, "emptySelection", o.T0); continue; }
                    o.Captured = true;
                    o.Sel = ids;
                    for (int k = 0; k < ids.Length; k++)
                        if (_unitMovingModels.TryGetValue(ids[k], out int n) && n > 0) { o.AlreadyMoving = true; break; }
                    if (o.AlreadyMoving) _c.AlreadyMoving++; else _c.FromStanding++;
                }
            }
        }

        /// <summary>Simulation thread: one of the local operator's MoveCommands is being executed.</summary>
        public void OnExecutedLocal(long now) => OnExecutedLocal(now, NoKey);

        /// <summary>Simulation thread: one of our move commands executed. Pairs by key (RequestId) when an open order
        /// carries the same key; otherwise falls back to the oldest unexecuted order (FIFO).</summary>
        public void OnExecutedLocal(long now, int key)
        {
            lock (_lock)
            {
                _c.Executed++;
                ExpireNoLock(now);
                Order o = null;
                if (key != NoKey)
                    for (int i = 0; i < _orders.Count; i++) if (!_orders[i].Executed && _orders[i].Key == key) { o = _orders[i]; break; }
                if (o != null) { _c.MatchedById++; o.ExecMatch = "id"; }
                else
                {
                    for (int i = 0; i < _orders.Count; i++) if (!_orders[i].Executed) { o = _orders[i]; break; }
                    if (o == null) { _c.ExecWithoutIssue++; return; }
                    _c.MatchedFifo++; o.ExecMatch = "fifo";
                }
                o.Executed = true;
                o.T1 = now;
                double ms = Clock.ToMs(now - o.T0);
                if (o.Captured && o.AlreadyMoving)
                {
                    _clickToExecMoving.Add(ms);   // redirect of moving units: no start event expected
                    _orders.Remove(o);
                    CloseNoLock(o, "redirect", now);
                }
                else _clickToExecStanding.Add(ms); // stays open for its start event
            }
        }

        /// <summary>
        /// Main thread, every movement-state message (all units). Tracks per-model state; when a unit's first model
        /// enters a moving state, tries to close exactly one open order. Returns click->moveState ms if recorded, else -1.
        /// </summary>
        public double OnMovementState(int unitId, int modelId, int state, long now)
        {
            if (state == StateCulled) return -1; // culled models: state unknown, do not treat as stop/start
            lock (_lock)
            {
                _modelState.TryGetValue(modelId, out int prev);
                _modelState[modelId] = state;
                _modelUnit[modelId] = unitId;
                bool was = IsMoving(prev), now_ = IsMoving(state);
                if (was == now_) return -1;
                _unitMovingModels.TryGetValue(unitId, out int n);
                n += now_ ? 1 : -1;
                if (n < 0) n = 0;
                _unitMovingModels[unitId] = n;
                if (!now_ || n != 1) return -1; // only the unit's transition from 0 to 1 moving model is a "start"

                ExpireNoLock(now);
                Order match = null; int count = 0;
                for (int i = 0; i < _orders.Count; i++)
                {
                    var o = _orders[i];
                    if (!o.Executed || o.AlreadyMoving || !o.Captured || now < o.T1) continue;
                    if (System.Array.IndexOf(o.Sel, unitId) >= 0) { count++; if (match == null) match = o; }
                }
                if (count == 0) return -1;
                if (count > 1)
                {
                    _c.Ambiguous += count;   // 3.0.2: counts the orders dropped, not the events (so the totals add up)
                    for (int i = _orders.Count - 1; i >= 0; i--)
                    {
                        var o = _orders[i];
                        if (o.Executed && !o.AlreadyMoving && o.Captured && now >= o.T1 && System.Array.IndexOf(o.Sel, unitId) >= 0)
                        { _orders.RemoveAt(i); o.TStart = now; o.PrevState = prev; CloseNoLock(o, "ambiguous", now); }
                    }
                    return -1;
                }
                _orders.Remove(match);
                match.TStart = now; match.PrevState = prev;
                CloseNoLock(match, "started", now);
                _c.StartSeen++;
                double c2m = Clock.ToMs(now - match.T0);
                _execToMoveState.Add(Clock.ToMs(now - match.T1));
                _clickToMoveState.Add(c2m);
                return c2m;
            }
        }

        private static bool IsMoving(int s) => s == StateMoving || s == StateCharging || s == StateRetreating;

        public void Tick(long now)
        {
            lock (_lock) ExpireNoLock(now);
        }

        private void ExpireNoLock(long now)
        {
            for (int i = _orders.Count - 1; i >= 0; i--)
            {
                var o = _orders[i];
                if (o.Executed && Clock.ToMs(now - o.T1) > StartWindowMs) { _orders.RemoveAt(i); _c.NoStartEvent++; CloseNoLock(o, "noStart", now); }
                else if (!o.Executed && Clock.ToMs(now - o.T0) > MaxUnexecutedAgeMs) { _orders.RemoveAt(i); _c.NeverExecuted++; CloseNoLock(o, "neverExecuted", now); }
            }
        }

        /// <summary>Counters for the interval plus match-so-far percentiles, taken and reset in one lock.
        /// Each array: p50, p90, p95, p99, max, count.</summary>
        public void SnapshotAndReset(out MoveCounters c, out double[] clickToMoveState, out double[] clickToExecStanding,
                                     out double[] execToMoveState, out double[] clickToExecMoving)
        {
            lock (_lock)
            {
                c = _c;
                _c = default;
                clickToMoveState = P(_clickToMoveState);
                clickToExecStanding = P(_clickToExecStanding);
                execToMoveState = P(_execToMoveState);
                clickToExecMoving = P(_clickToExecMoving);
            }
        }

        public bool HasActivity { get { lock (_lock) return _c.Orders > 0 || _c.Executed > 0; } }

        /// <summary>New match: clear orders, unit state and latency windows. Call after the match-end summary.</summary>
        /// <summary>3.1: match is ending: close every open order as "matchEnd" so the trace keeps it.</summary>
        public void CloseOpen(long now)
        {
            lock (_lock)
            {
                for (int i = 0; i < _orders.Count; i++) CloseNoLock(_orders[i], "matchEnd", now);
                _orders.Clear();
            }
        }

        public void ResetMatch()
        {
            lock (_lock)
            {
                _orders.Clear(); _closed.Clear();
                _modelState.Clear(); _modelUnit.Clear(); _unitMovingModels.Clear();
                _clickToMoveState.Clear(); _clickToExecStanding.Clear(); _execToMoveState.Clear(); _clickToExecMoving.Clear();
                _c = default;
            }
        }

        private static double[] P(RollingWindow w) =>
            new[] { w.Percentile(50), w.Percentile(90), w.Percentile(95), w.Percentile(99), w.Max(), w.Count };
    }
}
