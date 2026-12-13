using System;
using System.Collections.Generic;
using System.Diagnostics;
using Dow4Fix.Responsive.Buffer;
using Dow4Fix.Responsive.Core;
using Dow4Fix.Responsive.Selection;
using Dow4Fix.Responsive.Movement;

// Offline tests of the plugin's game-independent logic.
// Part 1: unit tests with assertions.
// Part 2: a TOY playout model to compare buffer policies. The model of the game's controller is
//         INFERRED from field names (_targetDelay, _minDelay, _delayReducePeriod, _delayReduceThreshold,
//         _maxSpeedBonus); it is NOT the game's code. It shows qualitative behaviour only.
static class Program
{
    static int _fail, _pass;
    static void Check(bool ok, string what) { if (ok) _pass++; else { _fail++; Console.WriteLine("FAIL: " + what); } }
    static long Ts(double sec) => (long)(sec * Stopwatch.Frequency);

    static int Main()
    {
        RollingWindowTests();
        JitterTests();
        PredictorTests();
        ControllerTests();
        MoveProbeTests();
        Console.WriteLine($"Unit tests: {_pass} passed, {_fail} failed");
        Bench();
        Console.WriteLine();
        ToyModel.RunAll();
        return _fail == 0 ? 0 : 1;
    }

    static void Bench()
    {
        var j = new JitterEstimator(512); var rng = new Random(3);
        for (int k = 0; k < 512; k++) j.OnArrival(Ts(k * 0.0625 + rng.NextDouble() * 0.03), k);
        var c = new BufferController(new ControllerSettings());
        c.Reset(new NativeParams { MinDelay = 0.15f, ReducePeriod = 3, ReduceThreshold = 0.1f, Captured = true });
        for (int i = 0; i < 200; i++) c.Update(i * 0.25, j.Compute(), 0.016); // warm JIT
        var sw = Stopwatch.StartNew(); int n = 4000;
        for (int i = 0; i < n; i++) { var s = j.Compute(); c.Update(100 + i * 0.25, s, 0.016); }
        double us = sw.Elapsed.TotalMilliseconds * 1000 / n;
        Console.WriteLine($"Bench: Jitter.Compute(512 samples)+Controller.Update = {us:0.0} us per call; at 4 Hz = {us * 4 / 1000:0.000} ms per second (this machine)");
    }

    static void RollingWindowTests()
    {
        var w = new RollingWindow(100);
        for (int i = 1; i <= 100; i++) w.Add(i);
        Check(w.Percentile(50) == 50, "p50 of 1..100");
        Check(w.Percentile(99) == 99, "p99 of 1..100");
        Check(w.Percentile(100) == 100 && w.Percentile(0) == 1, "p0/p100");
        for (int i = 101; i <= 150; i++) w.Add(i); // window now 51..150
        Check(w.Percentile(0) == 51 && w.Count == 100, "ring eviction");
        w.Add(double.NaN);
        Check(w.Count == 100, "NaN ignored");
    }

    static void JitterTests()
    {
        var rng = new Random(1);
        var j = new JitterEstimator(512);
        double T = 0.0625, offset = 1234.5;
        var truth = new RollingWindow(512);
        for (int k = 0; k < 600; k++)
        {
            double d = rng.NextDouble() * 0.030;              // uniform 0..30 ms lateness
            if (k >= 88) truth.Add(d);
            j.OnArrival(Ts(offset + k * T * 1.00002 + d), 1000 + k); // 20 ppm clock drift
        }
        var s = j.Compute();
        Check(s.Valid, "jitter valid");
        Check(Math.Abs(s.TickSec - T) < 0.0005, $"tick estimate {s.TickSec * 1000:0.00} ms vs 62.5");
        Check(Math.Abs(s.P99 - 0.0297) < 0.006, $"P99 span {s.P99 * 1000:0.0} ms vs ~29.7");

        // tick going backwards resets (new match)
        j.OnArrival(Ts(offset + 1000), 5);
        Check(!j.Compute().Valid, "reset on tick rewind");
    }

    static void PredictorTests()
    {
        var p = new SelectionPredictor();
        var real = new List<int> { 1, 2 };
        var outIds = new List<int>();
        long t0 = Ts(100);

        Check(!p.Predict(real, 1, true, outIds, out _), "no pending => identical");

        p.OnSent(SelectionPredictor.ModeClear, Array.Empty<int>(), t0);
        p.OnSent(SelectionPredictor.ModeAdd, new[] { 5, 6 }, t0);
        p.OnSent(SelectionPredictor.ModeSetMain, new[] { 6 }, t0);
        bool diff = p.Predict(real, 1, true, outIds, out int main);
        Check(diff && outIds.Count == 2 && outIds[0] == 5 && outIds[1] == 6 && main == 6, "clear+add+setmain predicted");

        p.Predict(real, 1, false, outIds, out main);
        Check(main == 1, "PredictMainSelection=false keeps real main");

        p.OnEntityRemoved(6);
        p.Predict(real, 1, true, outIds, out _);
        Check(outIds.Count == 1 && outIds[0] == 5, "removed entity not shown");

        double ms = p.OnConfirmed(SelectionPredictor.ModeAdd, new[] { 5, 6 }, t0 + Ts(0.2));
        Check(Math.Abs(ms - 200) < 1 && p.Superseded == 1 && p.PendingCount == 1, "FIFO confirm: clear superseded, add confirmed");
        Check(p.IdsMatchedCommand == 1, "message ids compared with command ids");

        Check(p.OnConfirmed(SelectionPredictor.ModeRemove, null, t0) < 0 && p.Unmatched == 1, "unmatched counted");

        Check(p.Expire(t0 + Ts(10), 5000) == 1 && p.PendingCount == 0, "expiry");

        p.OnSent(SelectionPredictor.ModeSetMain, new[] { 3 }, t0);
        p.OnSent(SelectionPredictor.ModeSetMain, new[] { 3 }, t0);
        Check(p.RedundantSetMain == 1, "redundant SetMainSelection measured (not suppressed)");
        Check(p.PendingCount == 2, "redundant command still tracked");
        p.Clear();

        for (int i = 0; i < 30; i++) { p.OnSent(0, new[] { i }, t0); p.OnConfirmed(0, null, t0 + Ts(0.3)); }
        double to = p.TimeoutMs(2000, 5000, true);
        Check(Math.Abs(to - 2000) < 1, $"adaptive timeout floors at 2000 (got {to:0})");

        for (int i = 0; i < 70; i++) p.OnSent(0, new[] { i }, t0);
        Check(p.PendingCount == 64 && p.Overflow == 6, "pending capped at 64");

        // 2.1: exact-id matching wins over FIFO; FIFO still the fallback.
        var q = new SelectionPredictor();
        q.OnSent(SelectionPredictor.ModeAdd, new[] { 1 }, t0);
        q.OnSent(SelectionPredictor.ModeAdd, new[] { 2 }, t0);
        q.OnConfirmed(SelectionPredictor.ModeAdd, new[] { 2 }, t0 + Ts(0.1));
        Check(q.ExactMatches == 1 && q.PendingCount == 0 && q.Superseded == 1, "exact match on 2nd add; earlier add superseded (send order)");
        q.OnSent(SelectionPredictor.ModeAdd, new[] { 3 }, t0);
        q.OnConfirmed(SelectionPredictor.ModeAdd, new[] { 3, 4 }, t0 + Ts(0.1)); // message = resulting selection
        Check(q.FifoMatches == 1 && q.PendingCount == 0, "FIFO fallback when message ids differ");
        Check(q.MsgSupersetOfCmd == 1 && q.FifoByMode[SelectionPredictor.ModeAdd] == 1 && q.LastMismatchKind != null, "FIFO mismatch classified (message has more units)");
        q.OnSent(SelectionPredictor.ModeAdd, new[] { 7, 8 }, t0);
        q.OnConfirmed(SelectionPredictor.ModeAdd, new[] { 8 }, t0 + Ts(0.1));
        Check(q.MsgSubsetOfCmd == 1, "FIFO mismatch classified (message has fewer units)");

        // 2.2.2: Clear is exact regardless of ids (game sends [-1], message is empty).
        q.OnSent(SelectionPredictor.ModeClear, new[] { -1 }, t0);
        int exactBefore = q.ExactMatches;
        q.OnConfirmed(SelectionPredictor.ModeClear, Array.Empty<int>(), t0 + Ts(0.1));
        Check(q.ExactMatches == exactBefore + 1, "Clear [-1] vs empty message counts as exact");

        // 2.1: presentation latency recorded once per command; history reset.
        q.OnSent(SelectionPredictor.ModeClear, Array.Empty<int>(), t0);
        q.MarkShown(t0 + Ts(0.016)); q.MarkShown(t0 + Ts(0.033));
        Check(q.ShowMs.Count == 1 && Math.Abs(q.ShowMs.Percentile(50) - 16) < 1, "show latency recorded once (16 ms)");
        q.ResetHistory();
        Check(q.PendingCount == 0 && q.ConfirmMs.Count == 0 && q.ShowMs.Count == 0, "ResetHistory clears pending and latency history");
    }

    static void MoveProbeTests()
    {
        long t = Ts(500);
        MoveCounters c;
        double[] c2m, c2e, e2m, c2eMov;

        // Basic: standing unit 11 ordered, executes after 180 ms, starts moving 70 ms later.
        var m = new MoveProbe();
        m.OnIssued(t);
        Check(m.NeedsSnapshot, "order needs a selection snapshot");
        m.CaptureSelection(new[] { 10, 11 });
        Check(!m.NeedsSnapshot, "snapshot taken");
        m.OnExecutedLocal(t + Ts(0.180));
        Check(m.OnMovementState(99, 990, MoveProbe.StateMoving, t + Ts(0.2)) < 0, "unit not in the order's snapshot ignored");
        double r = m.OnMovementState(11, 110, MoveProbe.StateMoving, t + Ts(0.250));
        Check(Math.Abs(r - 250) < 1, "click->moveState 250 ms");
        Check(m.OnMovementState(11, 111, MoveProbe.StateMoving, t + Ts(0.260)) < 0, "second model of same unit is not a new start");
        m.SnapshotAndReset(out c, out c2m, out c2e, out e2m, out c2eMov);
        Check(c.Orders == 1 && c.FromStanding == 1 && c.StartSeen == 1 && Math.Abs(e2m[0] - 70) < 1 && Math.Abs(c2e[0] - 180) < 1, "stages 180 + 70");

        // ChatGPT counterexample: order A (unit 1), then select B, order B (unit 2); B starts first -> must close B, not A.
        m = new MoveProbe();
        m.OnIssued(t); m.CaptureSelection(new[] { 1 }); m.OnExecutedLocal(t + Ts(0.2));
        m.OnIssued(t + Ts(0.3)); m.CaptureSelection(new[] { 2 }); m.OnExecutedLocal(t + Ts(0.5));
        double rb = m.OnMovementState(2, 20, MoveProbe.StateMoving, t + Ts(0.55));
        Check(Math.Abs(rb - 250) < 1, "B's start closes B (250 ms from B's click), not A");
        double ra = m.OnMovementState(1, 10, MoveProbe.StateMoving, t + Ts(0.6));
        Check(Math.Abs(ra - 600) < 1, "A's start closes A (600 ms)");

        // Two open orders containing the same unit -> ambiguous, nothing recorded.
        m = new MoveProbe();
        m.OnIssued(t); m.CaptureSelection(new[] { 5 }); m.OnExecutedLocal(t + Ts(0.2));
        m.OnIssued(t + Ts(0.1)); m.CaptureSelection(new[] { 5 }); m.OnExecutedLocal(t + Ts(0.3));
        Check(m.OnMovementState(5, 50, MoveProbe.StateMoving, t + Ts(0.35)) < 0, "ambiguous start not recorded");
        m.SnapshotAndReset(out c, out c2m, out c2e, out e2m, out c2eMov);
        Check(c.Ambiguous == 2 && c2m[5] == 0, "ambiguous counts both dropped orders");

        // Already-moving unit: classified at snapshot, only click->exec kept, no start expected.
        m = new MoveProbe();
        m.OnMovementState(7, 70, MoveProbe.StateMoving, t);   // unit 7 is moving
        m.OnIssued(t + Ts(1)); m.CaptureSelection(new[] { 7 }); m.OnExecutedLocal(t + Ts(1.2));
        m.SnapshotAndReset(out c, out c2m, out c2e, out e2m, out c2eMov);
        Check(c.AlreadyMoving == 1 && Math.Abs(c2eMov[0] - 200) < 1 && c2m[5] == 0, "redirect: click->exec(alreadyMoving) 200 ms");

        // Culled state does not count as stop/start.
        m.OnMovementState(7, 70, MoveProbe.StateCulled, t + Ts(2));
        m.OnIssued(t + Ts(3)); m.CaptureSelection(new[] { 7 });
        m.SnapshotAndReset(out c, out c2m, out c2e, out e2m, out c2eMov);
        Check(c.AlreadyMoving == 1, "culled model still counted as moving");

        // Empty selection: order dropped (no command expected). No start within 3 s: noStartEvent.
        m = new MoveProbe();
        m.OnIssued(t); m.CaptureSelection(Array.Empty<int>());
        m.OnIssued(t + Ts(1)); m.CaptureSelection(new[] { 3 }); m.OnExecutedLocal(t + Ts(1.2));
        m.Tick(t + Ts(4.5));
        m.OnExecutedLocal(t + Ts(5));
        m.SnapshotAndReset(out c, out c2m, out c2e, out e2m, out c2eMov);
        Check(c.EmptySelection == 1 && c.NoStartEvent == 1 && c.ExecWithoutIssue == 1, "empty / noStartEvent / execWithoutIssue counted");
        m.SnapshotAndReset(out c, out c2m, out c2e, out e2m, out c2eMov);
        Check(c.Orders == 0 && c.NoStartEvent == 0, "counters reset atomically by snapshot");

        // 3.0.1 RequestId pairing: an AI/foreign order issued first must not steal our execution.
        var k = new MoveProbe();
        k.OnIssued(t, 900);                 // foreign order, never executes as ours
        k.CaptureSelection(new[] { 50 });
        k.OnIssued(t + Ts(0.010), 7);       // our order
        k.CaptureSelection(new[] { 11 });
        k.OnExecutedLocal(t + Ts(0.200), 7);
        k.SnapshotAndReset(out c, out c2m, out c2e, out e2m, out c2eMov);
        Check(c.MatchedById == 1 && c.MatchedFifo == 0 && Math.Abs(c2e[0] - 190) < 1, "pairs by RequestId, skipping an older foreign order");
        // Unknown id at execution falls back to FIFO.
        k.OnExecutedLocal(t + Ts(0.300), 12345);
        k.SnapshotAndReset(out c, out c2m, out c2e, out e2m, out c2eMov);
        Check(c.MatchedById == 0 && c.MatchedFifo == 1, "unknown id falls back to FIFO");
        // Out-of-order keys: second-issued executes first.
        var k2 = new MoveProbe();
        k2.OnIssued(t, 1); k2.CaptureSelection(new[] { 1 });
        k2.OnIssued(t + Ts(0.050), 2); k2.CaptureSelection(new[] { 2 });
        k2.OnExecutedLocal(t + Ts(0.100), 2);
        k2.OnExecutedLocal(t + Ts(0.300), 1);
        k2.SnapshotAndReset(out c, out c2m, out c2e, out e2m, out c2eMov);
        Check(c.MatchedById == 2 && c2e[5] == 2 && Math.Abs(c2e[4] - 300) < 1, "each execution paired to its own id");

        // Unit that stopped can start again later.
        m = new MoveProbe();
        m.OnMovementState(8, 80, MoveProbe.StateMoving, t); m.OnMovementState(8, 80, 0, t + Ts(1));
        m.OnIssued(t + Ts(2)); m.CaptureSelection(new[] { 8 }); m.OnExecutedLocal(t + Ts(2.2));
        Check(Math.Abs(m.OnMovementState(8, 80, MoveProbe.StateMoving, t + Ts(2.3)) - 300) < 1, "stop then start again measured");
    }

    static void ControllerTests()
    {
        var s = new ControllerSettings();
        var c = new BufferController(s);
        c.Reset(new NativeParams { MinDelay = 0.15f, ReducePeriod = 3f, ReduceThreshold = 0.1f, Captured = true });
        var j = new JitterStats { Valid = true, Samples = 500, TickSec = 0.0625, P50 = 0.004, P95 = 0.008, P99 = 0.010, Span = 0.010 };

        var o = c.Update(0, j, 0.016);
        Check(!o.WriteParams && o.State == ControllerState.Warmup, "warmup writes nothing");
        double t = 0;
        for (; t < 16; t += 0.25) o = c.Update(t, j, 0.016);
        Check(o.WriteParams && Math.Abs(o.Floor - 0.15) < 0.011, "leaves warmup at native floor");

        double prev = o.Floor; double maxDrop = 0;
        for (; t < 60; t += 0.25) { o = c.Update(t, j, 0.016); maxDrop = Math.Max(maxDrop, prev - o.Floor); prev = o.Floor; }
        Check(o.Floor < 0.06 && o.Floor >= s.FloorMinSec, $"steady link: floor released to {o.Floor * 1000:0} ms");
        Check(maxDrop <= s.ReleaseRateSecPerSec * 0.25 + 1e-9, "release is rate-limited");
        Check(o.State == ControllerState.LowLatency, "state LowLatency");

        var spiky = j; spiky.Span = 0.120; spiky.P99 = 0.120;
        o = c.Update(t += 0.25, spiky, 0.016);
        Check(Math.Abs(o.Floor - (0.120 + 0.015 + 0.016)) < 0.002, $"attack is immediate ({o.Floor * 1000:0} ms)");
        double hi = o.Floor;
        for (int i = 0; i < 4 * 7; i++) o = c.Update(t += 0.25, j, 0.016);
        Check(Math.Abs(o.Floor - hi) < 1e-9, "floor held during hold time");

        c.OnNetworkStarvation(t);
        o = c.Update(t += 0.25, j, 0.016);
        Check(o.State == ControllerState.Recovery && double.IsInfinity(o.Ceiling) && o.ReducePeriod >= 3, "recovery is cautious");

        // Repeated starvation -> give back to native.
        for (int i = 0; i < 9; i++) c.OnNetworkStarvation(t + i);
        o = c.Update(t += 10, j, 0.016);
        Check(o.State == ControllerState.Native && !o.WriteParams, "fallback to native after repeated starvation: " + c.NativeReason);

        // Oscillation check: noisy jitter alternating around a level must not cause many transitions.
        var c2 = new BufferController(new ControllerSettings());
        c2.Reset(new NativeParams { MinDelay = 0.15f, ReducePeriod = 3f, ReduceThreshold = 0.1f, Captured = true });
        var rng = new Random(7);
        for (double tt = 0; tt < 600; tt += 0.25)
        {
            var jj = j; jj.Span = 0.03 + rng.NextDouble() * 0.05; // 30..80 ms, random each step
            c2.Update(tt, jj, 0.016);
        }
        Check(c2.TransitionsTotal <= 6 && c2.State != ControllerState.Native, $"noisy jitter: {c2.TransitionsTotal} state transitions in 10 min");
    }
}

/// <summary>
/// TOY playout model. Server emits one frame per tick; frames arrive with random delay; the client plays them back.
/// The "native" controller below is a GUESS built from the game's field names, not its code:
///   - target delay D grows by GrowStep when playback runs dry,
///   - every ReducePeriod s, if the buffer never dropped below ReduceThreshold of spare, D shrinks toward MinDelay,
///   - playback speed nudges the buffer toward D within [1-0.1, 1+MaxSpeedBonus].
/// Used only to compare policies qualitatively.
/// </summary>
static class ToyModel
{
    const double T = 0.0625, Dt = 0.001, Duration = 600, MaxSpeedBonus = 0.25, GrowStep = 0.05;

    enum Policy { Native, Legacy, Adaptive, AdaptCeil, Adapt95 }

    struct Result { public double MeanLatMs, P99LatMs; public int Stalls; public double StallSec, CatchupSec; public int CapCalls, CapEpisodes; public string Final; }

    static double[] Arrivals(int seed, Func<Random, double, double> delay, int n)
    {
        var r = new Random(seed); var a = new double[n];
        for (int k = 0; k < n; k++) a[k] = k * T + delay(r, k * T);
        for (int k = 1; k < n; k++) if (a[k] < a[k - 1]) a[k] = a[k - 1]; // in-order delivery
        return a;
    }

    static Result Run(double[] arr, Policy pol)
    {
        double minDelay = 0.15, period = 3, threshold = 0.1, D = 0.15;
        if (pol == Policy.Legacy) { minDelay = 0.05; period = 1; threshold = 0.05; D = 0.05; }
        var est = new JitterEstimator(512);
        var ctl = new BufferController(new ControllerSettings { CeilingEnabled = pol == Policy.AdaptCeil, CoverPercentile = pol == Policy.Adapt95 ? 95 : 99 });
        ctl.Reset(new NativeParams { MinDelay = 0.15f, ReducePeriod = 3, ReduceThreshold = 0.1f, Captured = true });
        ControllerOutput o = default;

        int n = arr.Length, arrived = 0; double pos = 0; // pos in ticks (played)
        double minSpare = double.MaxValue, sinceAdjust = 0, nextCompute = 0;
        bool stalled = false, capping = false; var res = new Result(); var lat = new RollingWindow(20000);
        double latSum = 0; int latN = 0;
        for (double t = 0; t < Duration; t += Dt)
        {
            while (arrived < n && arr[arrived] <= t) { est.OnArrival((long)(arr[arrived] * Stopwatch.Frequency), arrived); arrived++; }
            double buffered = arrived * T - pos * T;           // seconds of content not yet played
            if (pol >= Policy.Adaptive && t >= nextCompute)
            {
                nextCompute = t + 0.25;
                o = ctl.Update(t, est.Compute(), 0.016);
                if (o.WriteParams) { minDelay = o.Floor; period = o.ReducePeriod; threshold = o.ReduceThreshold; }
                else { minDelay = 0.15; period = 3; threshold = 0.1; }
            }

            // "native" controller (toy)
            sinceAdjust += Dt;
            minSpare = Math.Min(minSpare, buffered - 0);
            bool adjust = false;
            if (buffered <= 0 && !stalled) { D += GrowStep; adjust = true; }
            if (sinceAdjust >= period)
            {
                if (minSpare > threshold) D = Math.Max(minDelay, D - (minSpare - threshold) * 0.5);
                sinceAdjust = 0; minSpare = double.MaxValue; adjust = true;
            }
            D = Math.Max(D, minDelay);
            if (adjust)
            {
                bool capped = false;
                if (pol == Policy.Legacy && D > 0.1) { D = 0.1; capped = true; }
                if (pol >= Policy.Adaptive && o.WriteParams && !double.IsInfinity(o.Ceiling) && D > o.Ceiling) { D = o.Ceiling; capped = true; }
                if (capped) { res.CapCalls++; if (!capping) res.CapEpisodes++; }
                capping = capped;
            }

            // playback
            if (buffered <= 0)
            {
                if (!stalled) { stalled = true; res.Stalls++; if (pol >= Policy.Adaptive) ctl.OnNetworkStarvation(t); }
                res.StallSec += Dt;
                continue;
            }
            stalled = false;
            double speed = Math.Clamp(1 + 2.0 * (buffered - T / 2 - D), 0.9, 1 + MaxSpeedBonus); // T/2: mean frame granularity
            if (speed > 1.05) res.CatchupSec += Dt;
            double before = Math.Floor(pos);
            pos = Math.Min(arrived, pos + speed * Dt / T);
            for (double k = before + 1; k <= Math.Floor(pos); k++) { double l = (t - k * T) * 1000; lat.Add(l); latSum += l; latN++; }
        }
        res.MeanLatMs = latSum / Math.Max(1, latN); res.P99LatMs = lat.Percentile(99);
        res.Final = pol >= Policy.Adaptive ? ctl.State + $" floor={ctl.Floor * 1000:0}ms" : $"D={D * 1000:0}ms";
        return res;
    }

    public static void RunAll()
    {
        Console.WriteLine("TOY MODEL (not the game's code; native controller inferred from field names). 600 s per run, 62.5 ms ticks.");
        Console.WriteLine($"{"scenario",-34}{"policy",-9}{"meanLat",8}{"p99Lat",8}{"stalls",7}{"stall s",8}{"catchup s",10}{"capCalls",9}{"capEps",7}  final");
        int n = (int)(Duration / T) + 10;
        var scenarios = new (string, Func<Random, double, double>)[]
        {
            ("steady (8ms + U(0,6ms))", (r, t) => 0.008 + r.NextDouble() * 0.006),
            ("moderate (U(0,30ms), 1% +120ms)", (r, t) => 0.008 + r.NextDouble() * 0.03 + (r.NextDouble() < 0.01 ? 0.12 : 0)),
            ("heavy (U(0,90ms), 3% +200ms)", (r, t) => 0.008 + r.NextDouble() * 0.09 + (r.NextDouble() < 0.03 ? 0.2 : 0)),
            ("shifting steady->heavy->steady", (r, t) => t > 200 && t < 400 ? 0.008 + r.NextDouble() * 0.09 + (r.NextDouble() < 0.03 ? 0.2 : 0) : 0.008 + r.NextDouble() * 0.006),
        };
        foreach (var (name, f) in scenarios)
        {
            var arr = Arrivals(42, f, n);
            foreach (Policy p in Enum.GetValues(typeof(Policy)))
            {
                var r = Run(arr, p);
                Console.WriteLine($"{name,-34}{p,-9}{r.MeanLatMs,8:0}{r.P99LatMs,8:0}{r.Stalls,7}{r.StallSec,8:0.0}{r.CatchupSec,10:0.0}{r.CapCalls,9}{r.CapEpisodes,7}  {r.Final}");
            }
        }
    }
}
