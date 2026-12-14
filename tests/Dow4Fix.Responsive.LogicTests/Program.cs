using Dow4Fix.Responsive.Display;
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
        MoveOnPressTests();
        PipelineTests();
        ResearchTraceTests();
        FrameQueueTests();
        DisplayQuantilesTests();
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

    static void DisplayQuantilesTests()
    {
        // 3.2.5: the summary text must be identical to the 3.2.2-3.2.4 sort-based percentiles (Dow4Fix.Responsive.Trace.PipelineRules.Pct + Fmt).
        var r = new Random(2026);
        double t10 = 1000.0 / 10_000_000;
        var gens = new Func<double>[]
        {
            () => r.NextDouble() * 200,
            () => (long)(r.NextDouble() * 3_000_000) * t10,
            () => r.Next(0, 501),
            () => r.Next(0, 50000) / 10.0 + 0.05,
            () => (r.Next(0, 500000) * 10 + 5) / 100.0,
            () => r.Next(0, 4) * 16.6,
            () => { int c = r.Next(10); return c == 0 ? -r.NextDouble() * 50 : c == 1 ? double.NaN : c == 2 ? 5000 + r.NextDouble() * 1e5 : r.NextDouble() * 5000; },
            () => 4999.9 + r.NextDouble() * 0.2,
        };
        double[] ps = { 0, 50, 95, 99, 100 };
        int bad = 0, cases = 0;
        var dq = new Dow4Fix.Responsive.Trace.DisplayQuantiles();
        foreach (var g in gens)
            foreach (int n in new[] { 1, 2, 3, 10, 257, 5000 })
                for (int rep = 0; rep < 20; rep++)
                {
                    dq.Clear();
                    var list = new List<double>();
                    for (int i = 0; i < n; i++) { double x = g(); list.Add(x); dq.Add(x); }
                    foreach (var p in ps)
                    {
                        cases++;
                        if (Dow4Fix.Responsive.Trace.PipelineRules.Fmt(Dow4Fix.Responsive.Trace.PipelineRules.Pct(list, p)) != Dow4Fix.Responsive.Trace.PipelineRules.Fmt(dq.Pct(p))) bad++;
                    }
                }
        Check(bad == 0, $"displayQuantiles: {bad} of {cases} percentiles differ from the sort-based summary");
        dq.Clear();
        Check(dq.Count == 0 && double.IsNaN(dq.Pct(50)), "displayQuantiles: empty after Clear");
        dq.Add(12.35); dq.Add(12.25);
        Check(Dow4Fix.Responsive.Trace.PipelineRules.Fmt(dq.Pct(0)) == Dow4Fix.Responsive.Trace.PipelineRules.Fmt(12.25) && Dow4Fix.Responsive.Trace.PipelineRules.Fmt(dq.Pct(100)) == Dow4Fix.Responsive.Trace.PipelineRules.Fmt(12.35), "displayQuantiles: midpoints follow the formatter");
    }

    static void FrameQueueTests()
    {
        // 3.2.4: frames-queued-ahead option. 0 = off, only 1..3 written, stop after the game resets it MaxReapplies times.
        Check(FrameQueueRules.Decide(0, 2, 0) == -1, "frameQueue: 0 = never touch");
        Check(FrameQueueRules.Decide(1, 2, 0) == 1, "frameQueue: set 2 -> 1");
        Check(FrameQueueRules.Decide(1, 1, 0) == -1, "frameQueue: already equal");
        Check(FrameQueueRules.Decide(4, 2, 0) == -1 && FrameQueueRules.Decide(-1, 2, 0) == -1, "frameQueue: out of range ignored");
        Check(FrameQueueRules.Decide(1, 2, FrameQueueRules.MaxReapplies - 1) == 1, "frameQueue: re-apply below limit");
        Check(FrameQueueRules.Decide(1, 2, FrameQueueRules.MaxReapplies) == -1, "frameQueue: give up at limit");
        Check(FrameQueueRules.Decide(3, 1, 0) == 3, "frameQueue: may also raise (user choice)");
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

    static void MoveOnPressTests()
    {
        // 3.2: press sends only on an allowed cursor, unhandled, with a mouse; release skipped only for the same order.
        var allowed = new System.Collections.Generic.HashSet<int> { 1 };   // 1 = Movement
        Check(Dow4Fix.Responsive.Input.MoveOnPressRules.OnPress(false, 1, allowed, true) == Dow4Fix.Responsive.Input.MoveOnPressRules.Press.Send, "mop: ground click sends");
        Check(Dow4Fix.Responsive.Input.MoveOnPressRules.OnPress(true, 1, allowed, true) == Dow4Fix.Responsive.Input.MoveOnPressRules.Press.AlreadyHandled, "mop: handled press left to the game");
        Check(Dow4Fix.Responsive.Input.MoveOnPressRules.OnPress(false, 2, allowed, true) == Dow4Fix.Responsive.Input.MoveOnPressRules.Press.CursorNotAllowed, "mop: attack cursor left to the game");
        Check(Dow4Fix.Responsive.Input.MoveOnPressRules.OnPress(false, -1, allowed, true) == Dow4Fix.Responsive.Input.MoveOnPressRules.Press.CursorNotAllowed, "mop: unknown cursor left to the game");
        Check(Dow4Fix.Responsive.Input.MoveOnPressRules.OnPress(false, 1, allowed, false) == Dow4Fix.Responsive.Input.MoveOnPressRules.Press.NoMouse, "mop: no mouse left to the game");
        Check(Dow4Fix.Responsive.Input.MoveOnPressRules.OnPress(false, 1, allowed, true, true) == Dow4Fix.Responsive.Input.MoveOnPressRules.Press.Queued, "mop: queued (waypoint) order left to the game");
        Check(Dow4Fix.Responsive.Input.MoveOnPressRules.OnPress(true, 1, allowed, true, true) == Dow4Fix.Responsive.Input.MoveOnPressRules.Press.AlreadyHandled, "mop: handled wins over queued");
        Check(Dow4Fix.Responsive.Input.MoveOnPressRules.OnRelease(true, false, 80, true, 2, 3, 8) == Dow4Fix.Responsive.Input.MoveOnPressRules.Release.SkipAlreadySent, "mop: still click skips duplicate");
        Check(Dow4Fix.Responsive.Input.MoveOnPressRules.OnRelease(false, false, 80, true, 0, 0, 8) == Dow4Fix.Responsive.Input.MoveOnPressRules.Release.RunGame, "mop: nothing sent on press -> game release");
        Check(Dow4Fix.Responsive.Input.MoveOnPressRules.OnRelease(true, true, 80, true, 0, 0, 8) == Dow4Fix.Responsive.Input.MoveOnPressRules.Release.RunGameHandled, "mop: attack box release -> game");
        Check(Dow4Fix.Responsive.Input.MoveOnPressRules.OnRelease(true, false, 300, true, 30, 0, 8) == Dow4Fix.Responsive.Input.MoveOnPressRules.Release.RunGameMoved, "mop: moved mouse -> game");
        Check(Dow4Fix.Responsive.Input.MoveOnPressRules.OnRelease(true, false, 300, true, 8, 0, 8) == Dow4Fix.Responsive.Input.MoveOnPressRules.Release.SkipAlreadySent, "mop: exactly threshold still same spot");
        Check(Dow4Fix.Responsive.Input.MoveOnPressRules.OnRelease(true, false, 20000, true, 0, 0, 8) == Dow4Fix.Responsive.Input.MoveOnPressRules.Release.RunGameStale, "mop: stale press -> game");
        Check(Dow4Fix.Responsive.Input.MoveOnPressRules.OnRelease(true, false, 80, false, 0, 0, 8) == Dow4Fix.Responsive.Input.MoveOnPressRules.Release.RunGameNoMouse, "mop: no mouse at release -> game");
    }

    static void ResearchTraceTests()
    {
        // 3.2.3: Astra's OrderJournal (send-cycle / outbox attribution). Columns: ,path,match,same,firstCycle,callback,reported,status
        long b = Clock.Now;
        Func<double, long> T = ms => b + Ts(ms / 1000.0);
        Check(!Dow4Fix.Responsive.Trace.ResearchTrace.Enabled && Dow4Fix.Responsive.Trace.ResearchTrace.Columns(1, 0, 0, "id") == "", "research: off by default adds no columns");
        var j = new Dow4Fix.Responsive.Trace.OrderJournal();
        int width = Dow4Fix.Responsive.Trace.OrderJournal.Header.Split(',').Length;
        // The race 3.2.2 missed: the send cycle starts (t=5) while Request is running, before the order is registered (t=6).
        j.Cycle(T(5)); j.Issue(4, 1, T(5), true, 0, new[] { 4, 2 }); j.Dispatch(4, 1, 7, T(12));
        var c = j.Columns(4, T(5), T(100), "id").Split(',');
        Check(c.Length == width, "research: row width matches header");
        Check(c[1] == "remote" && c[4] == "0.000" && c[5] == "7.000" && c[6] == "7" && c[7] == "observed", "research: cycle before registration still attributed");
        j.Dispatch(4, 1, 7, T(13));
        Check(j.Columns(4, T(5), T(100), "id").EndsWith("ambiguousDispatch"), "research: duplicate callback flagged, not guessed");
        Check(j.Columns(99, T(5), T(100), "id").EndsWith("noRequest"), "research: unknown order flagged");
        j.Issue(5, 1, T(20), false, 0, null);
        Check(j.Columns(5, T(20), T(40), "id").EndsWith("offline"), "research: offline orders have no network columns");
        j.Clear();
        Check(j.Columns(4, T(5), T(100), "id").EndsWith("noRequest"), "research: match boundary clears the journal");
        // Selection identity on a press/release pair: same press time, same units in a different order counts as same.
        j.Issue(6, 1, T(1), true, 777, new[] { 3, 1 }); j.Issue(7, 1, T(2), true, 777, new[] { 1, 3 });
        Check(j.Columns(7, T(2), T(50), "id").Split(',')[3] == "1", "research: same units on a press/release pair");
        j.Issue(8, 1, T(3), true, 777, new[] { 1, 4 });
        Check(j.Columns(8, T(3), T(50), "id").Split(',')[3] == "0", "research: different units detected");
    }

    static void PipelineTests()
    {
        // 3.2.2 marker coordinates: the five marker/order pairs logged in the 3.2.0 skirmish (marker x,z -> order X,Y).
        float[,] pairs = { { 327.7f, 90.8f, 327.7f, -90.8f }, { 327.5f, 91.7f, 327.5f, -91.7f }, { 334.2f, 100.7f, 334.2f, -100.7f },
                           { 342.8f, 104.2f, 342.8f, -104.2f }, { 344.4f, 112.7f, 344.4f, -112.7f } };
        bool allMatch = true;
        for (int i = 0; i < 5; i++)
        {
            Dow4Fix.Responsive.Trace.PipelineRules.MarkerToCommand(pairs[i, 0], pairs[i, 1], out float x, out float y);
            allMatch &= Math.Abs(x - pairs[i, 2]) < 0.01f && Math.Abs(y - pairs[i, 3]) < 0.01f;
        }
        Check(allMatch, "pipeline: marker (x,z) maps to order (x,-z) for all 5 logged pairs");
        // Same pairing through the order probe: a marker at world z=+20.2 belongs to an order at Y=-20.
        var q = new MoveProbe(); long b = Clock.Now;
        q.OnIssued(b, 7, new MoveProbe.OrderInfo { PosX = 10f, PosY = -20f, TargetEntity = -1 });
        Dow4Fix.Responsive.Trace.PipelineRules.MarkerToCommand(10.4f, 20.2f, out float cx, out float cy);
        Check(q.OnMarker(b + Ts(0.005), cx, cy) == b, "pipeline: converted marker matches its order");
        Check(new MoveProbe().OnMarker(b, 10.4f, 20.2f) == 0, "pipeline: unconverted marker matches nothing");
        // Input phase classification.
        Check(Dow4Fix.Responsive.Trace.PipelineRules.Classify(false, true, true, false) == Dow4Fix.Responsive.Trace.PipelineRules.InputPhase.Press, "pipeline: press frame");
        Check(Dow4Fix.Responsive.Trace.PipelineRules.Classify(false, true, false, true) == Dow4Fix.Responsive.Trace.PipelineRules.InputPhase.Release, "pipeline: release frame");
        Check(Dow4Fix.Responsive.Trace.PipelineRules.Classify(false, true, true, true) == Dow4Fix.Responsive.Trace.PipelineRules.InputPhase.Both, "pipeline: press+release same frame");
        Check(Dow4Fix.Responsive.Trace.PipelineRules.Classify(false, true, false, false) == Dow4Fix.Responsive.Trace.PipelineRules.InputPhase.Neither, "pipeline: no input this frame");
        Check(Dow4Fix.Responsive.Trace.PipelineRules.Classify(true, true, false, true) == Dow4Fix.Responsive.Trace.PipelineRules.InputPhase.MoveOnPress, "pipeline: mod's own press order labelled");
        Check(Dow4Fix.Responsive.Trace.PipelineRules.Classify(false, false, true, true) == Dow4Fix.Responsive.Trace.PipelineRules.InputPhase.OffMainThread, "pipeline: other thread not classified");
        // Slow-down loss: 16 ms at 0.75x loses 4 ms; normal or bogus samples lose nothing.
        Check(Math.Abs(Dow4Fix.Responsive.Trace.PipelineRules.SlowdownLossMs(16, 0.75) - 4) < 1e-9, "pipeline: slowdown loss 16ms @0.75x = 4ms");
        Check(Dow4Fix.Responsive.Trace.PipelineRules.SlowdownLossMs(16, 1.0) == 0 && Dow4Fix.Responsive.Trace.PipelineRules.SlowdownLossMs(16, 1.3) == 0
              && Dow4Fix.Responsive.Trace.PipelineRules.SlowdownLossMs(5000, 0.5) == 0 && Dow4Fix.Responsive.Trace.PipelineRules.SlowdownLossMs(16, double.NaN) == 0,
              "pipeline: no loss at/above 1x, for frame gaps over 1 s, or NaN");
        var v = new System.Collections.Generic.List<double> { 5, 1, 4, 2, 3 };
        Check(Dow4Fix.Responsive.Trace.PipelineRules.Pct(v, 50) == 3 && Dow4Fix.Responsive.Trace.PipelineRules.Pct(v, 100) == 5
              && double.IsNaN(Dow4Fix.Responsive.Trace.PipelineRules.Pct(new System.Collections.Generic.List<double>(), 50)), "pipeline: percentiles");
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

        // ---- 3.1 DeepTrace: per-order timeline records ----
        {
            var q = new MoveProbe();
            long b = Ts(100);
            var info = new MoveProbe.OrderInfo { TPress = b - Ts(0.080), TRelease = b - Ts(0.002), PosX = 10f, PosY = 20f, TargetEntity = -1, QueuedFrames = 2 };
            q.OnIssued(b, 41, info);
            q.CaptureSelection(new[] { 7 });                       // unit 7 standing
            q.OnArrived(b + Ts(0.090), 41, 123);
            q.OnArrived(b + Ts(0.095), 41, 124);                        // duplicate arrival ignored
            q.OnSendCycle(41, 12.5);                                    // 3.2.2: first send cycle after the request
            q.OnSendCycle(41, 75.0);                                    // a later cycle (resend) is ignored
            q.OnExecutedLocal(b + Ts(0.110), 41);
            long mk = q.OnMarker(b + Ts(0.115), 10.5f, 20.2f);     // marker near the target
            Check(mk == b, "marker attaches to the order it belongs to");
            q.OnMovementState(7, 70, MoveProbe.StateMoving, b + Ts(0.175));
            var outl = new System.Collections.Generic.List<MoveProbe.OrderTrace>();
            q.DrainClosed(b + Ts(0.5), outl);
            Check(outl.Count == 0, "closed order held back during marker grace period");
            q.DrainClosed(b + Ts(5), outl);
            Check(outl.Count == 1 && outl[0].Outcome == "started", "started order emitted after grace period");
            var rec = outl.Count == 1 ? outl[0] : null;
            Check(rec != null && rec.TArrive == b + Ts(0.090) && rec.T1 == b + Ts(0.110) && rec.TStart == b + Ts(0.175) && rec.TMarker == b + Ts(0.115),
                  "order record carries arrive / exec / start / marker times");
            Check(rec != null && rec.ArrivalTick == 123, "first arrival tick retained despite duplicate");
            Check(rec != null && rec.SendWaitMs == 12.5, "first send-cycle wait retained");
            Check(rec != null && rec.TPress == info.TPress && rec.TRelease == info.TRelease && rec.PrevState == 0 && rec.SelCount == 1,
                  "order record carries press / release / previous state / selection size");

            // redirect, never-executed, match-end and far-away marker
            var q2 = new MoveProbe();
            q2.OnIssued(b, 1, new MoveProbe.OrderInfo { PosX = 0, PosY = 0 }); q2.CaptureSelection(new[] { 5 });
            q2.OnMovementState(5, 50, MoveProbe.StateMoving, b - Ts(1));   // unit 5 already moving before the order
            var q3 = new MoveProbe();
            q3.OnMovementState(5, 50, MoveProbe.StateMoving, b - Ts(1));
            q3.OnIssued(b, 1, new MoveProbe.OrderInfo { PosX = 0, PosY = 0 }); q3.CaptureSelection(new[] { 5 });
            q3.OnExecutedLocal(b + Ts(0.1), 1);
            Check(q3.OnMarker(b + Ts(0.2), 50f, 50f) == 0, "marker far from any order target is not attached");
            q3.OnIssued(b + Ts(0.3), 2, new MoveProbe.OrderInfo()); q3.CaptureSelection(new[] { 9 });   // never executes
            q3.OnIssued(b + Ts(0.4), 3, new MoveProbe.OrderInfo()); q3.CaptureSelection(new[] { 9 });
            var o3 = new System.Collections.Generic.List<MoveProbe.OrderTrace>();
            q3.DrainClosed(b + Ts(11), o3);                       // order 2 & 3 > 10 s unexecuted
            q3.CloseOpen(b + Ts(11));
            q3.DrainClosed(b + Ts(11), o3, all: true);
            var outcomes = string.Join(",", o3.ConvertAll(x => x.Outcome));
            Check(outcomes.Contains("redirect") && outcomes.Contains("neverExecuted"), "redirect and never-executed outcomes recorded (" + outcomes + ")");
            var q4 = new MoveProbe();
            q4.OnIssued(b, 1, new MoveProbe.OrderInfo()); q4.CaptureSelection(new[] { 3 });
            q4.CloseOpen(b + Ts(1));
            var o4 = new System.Collections.Generic.List<MoveProbe.OrderTrace>();
            q4.DrainClosed(b + Ts(1), o4, all: true);
            Check(o4.Count == 1 && o4[0].Outcome == "matchEnd", "open orders kept as matchEnd at match end");
        }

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
