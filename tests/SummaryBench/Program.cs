// Equivalence and cost harness for the 3.2.5 summary change. Astra_*.cs = Astra Study 02 summary.diff, class renamed, for comparison only.
// Run: dotnet run -c Release
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Dow4Fix.Responsive.Trace;

// Equivalence and cost of four ways to produce the pipeline summary percentiles.
static class Program
{
    static readonly double[] Ps = { 0, 1, 5, 25, 50, 75, 90, 95, 99, 100 };
    static int _cases, _mismatchMine, _mismatchAstra;

    static string Orig(List<double> v, double p) => PipelineRules.Fmt(PipelineRules.Pct(v, p));

    static void Check(List<double> v, string label)
    {
        var mine = new DisplayQuantiles(); var astra = new AstraDisplaySeries();
        foreach (var x in v) { mine.Add(x); astra.Add(x); }
        foreach (var p in Ps)
        {
            _cases++;
            string o = Orig(v, p), m = PipelineRules.Fmt(mine.Pct(p)), a = PipelineRules.Fmt(astra.Pct(p));
            if (o != m) { if (_mismatchMine++ < 10) Console.WriteLine($"MINE  {label} p{p}: orig {o} mine {m}"); }
            if (o != a) { if (_mismatchAstra++ < 10) Console.WriteLine($"ASTRA {label} p{p}: orig {o} astra {a}"); }
        }
        // Clear and reuse must behave like a fresh object.
        mine.Clear(); astra.Clear();
        if (mine.Count != 0 || !double.IsNaN(mine.Pct(50))) { _mismatchMine++; Console.WriteLine("MINE clear failed " + label); }
        if (astra.Count != 0 || !double.IsNaN(astra.Pct(50))) { _mismatchAstra++; Console.WriteLine("ASTRA clear failed " + label); }
        foreach (var x in v.Take(7)) { mine.Add(x); astra.Add(x); }
        var v7 = v.Take(7).ToList();
        foreach (var p in Ps)
        {
            _cases++;
            string o = Orig(v7, p);
            if (o != PipelineRules.Fmt(mine.Pct(p))) { _mismatchMine++; Console.WriteLine($"MINE reuse {label} p{p}"); }
            if (o != PipelineRules.Fmt(astra.Pct(p))) { _mismatchAstra++; Console.WriteLine($"ASTRA reuse {label} p{p}"); }
        }
    }

    static List<double> Gen(Random r, int n, Func<Random, double> f) { var l = new List<double>(n); for (int i = 0; i < n; i++) l.Add(f(r)); return l; }

    static void Equivalence()
    {
        var r = new Random(12345);
        double tick = 1000.0 / Stopwatch.Frequency;                              // the plugin's Clock.ToMs resolution
        double tick10 = 1000.0 / 10_000_000;                                     // Windows QPC is 10 MHz
        var gens = new (string, Func<Random, double>)[]
        {
            ("uniform 0-200", q => q.NextDouble() * 200),
            ("ticks 10MHz 0-300", q => (long)(q.NextDouble() * 3_000_000) * tick10),
            ("ticks host", q => (long)(q.NextDouble() * 1e9) * tick % 400),
            ("integers 0-500", q => q.Next(0, 501)),
            ("decimal midpoints", q => q.Next(0, 50000) / 10.0 + 0.05),
            ("decimal midpoints x.x5 via /100", q => (q.Next(0, 500000) * 10 + 5) / 100.0),
            ("near midpoints +-1e-12", q => q.Next(0, 50000) / 10.0 + 0.05 + (q.NextDouble() - 0.5) * 2e-12),
            ("heavy duplicates", q => q.Next(0, 4) * 16.6),
            ("lognormal tail to 20 s", q => Math.Exp(3 + 1.5 * Normal(q))),
            ("mixed negatives/NaN/huge", q => { int c = q.Next(10); return c == 0 ? -q.NextDouble() * 50 : c == 1 ? double.NaN : c == 2 ? 5000 + q.NextDouble() * 1e5 : q.NextDouble() * 5000; }),
            ("edges 4999.9-5000.1", q => 4999.9 + q.NextDouble() * 0.2),
            ("tiny 0-0.2", q => q.NextDouble() * 0.2),
        };
        foreach (var (name, f) in gens)
            foreach (int n in new[] { 1, 2, 3, 5, 10, 101, 1000, 20000 })
                for (int rep = 0; rep < (n < 100 ? 200 : 10); rep++)
                    Check(Gen(r, n, f), name + " n=" + n);
        Check(new List<double> { 0.0 }, "zero");
        Check(new List<double> { 5000.0, 5000.0, 4999.95, 4999.94999999 }, "exact 5000");
        Console.WriteLine($"Equivalence: {_cases} percentile cases; mismatches: mine {_mismatchMine}, Astra {_mismatchAstra}");
    }

    static double Normal(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    // ----- cost of one summary (11 percentile requests over 6 series, as in Pipeline.Summary) -----
    static readonly (int series, double p)[] Requests =
        { (0, 50), (0, 95), (1, 50), (1, 95), (1, 100), (2, 50), (2, 95), (3, 50), (3, 95), (4, 50), (5, 50) };

    static void Bench(string label, int[] sizes)
    {
        var r = new Random(7);
        var lists = sizes.Select(n => Gen(r, n, q => 5 + q.NextDouble() * 120)).ToArray();
        var mine = lists.Select(l => { var d = new DisplayQuantiles(); foreach (var x in l) d.Add(x); return d; }).ToArray();
        var astra = lists.Select(l => { var d = new AstraDisplaySeries(); foreach (var x in l) d.Add(x); return d; }).ToArray();
        double sink = 0;
        double Time(Action a, int reps) { a(); var t = new List<double>(); for (int i = 0; i < reps; i++) { var s = Stopwatch.GetTimestamp(); a(); t.Add((Stopwatch.GetTimestamp() - s) * 1000.0 / Stopwatch.Frequency); } t.Sort(); return t[t.Count / 2]; }
        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        double orig = Time(() => { foreach (var (s, p) in Requests) sink += PipelineRules.Pct(lists[s], p); }, 21);
        long allocOrig = (GC.GetAllocatedBytesForCurrentThread() - alloc0) / 22;
        double once = Time(() =>
        {
            var sorted = new double[lists.Length][];
            foreach (var (s, p) in Requests)
            {
                var a = sorted[s] ??= SortCopy(lists[s]);
                int i = (int)Math.Round(p / 100.0 * (a.Length - 1)); sink += a[Math.Max(0, Math.Min(a.Length - 1, i))];
            }
        }, 21);
        long a1 = GC.GetAllocatedBytesForCurrentThread();
        double m = Time(() => { foreach (var (s, p) in Requests) sink += mine[s].Pct(p); }, 201);
        long allocMine = (GC.GetAllocatedBytesForCurrentThread() - a1) / 202;
        double a = Time(() => { foreach (var (s, p) in Requests) sink += astra[s].Pct(p); }, 201);
        // per-Add cost
        var big = Gen(new Random(3), 200000, q => q.NextDouble() * 120);
        double addList = Time(() => { var l = new List<double>(); foreach (var x in big) l.Add(x); sink += l.Count; }, 11) * 1e6 / big.Count;
        double addMine = Time(() => { var d = new DisplayQuantiles(); foreach (var x in big) d.Add(x); sink += d.Count; }, 11) * 1e6 / big.Count;
        double addAstra = Time(() => { var d = new AstraDisplaySeries(); foreach (var x in big) d.Add(x); sink += d.Count; }, 11) * 1e6 / big.Count;
        Console.WriteLine($"{label,-34} original {orig,8:0.000} ms ({allocOrig / 1024.0,7:0} KB)  sort-once {once,8:0.000} ms  mine {m,7:0.0000} ms ({allocMine} B)  Astra {a,7:0.0000} ms" +
                          $" | add ns: list {addList:0.0} mine {addMine:0.0} Astra {addAstra:0.0}" + (sink == 42 ? "" : ""));
    }

    static double[] SortCopy(List<double> l) { var a = l.ToArray(); Array.Sort(a); return a; }

    static int Main()
    {
        Equivalence();
        Console.WriteLine("Cost of one pipeline summary (host CPU; the player's PC is slower):");
        Bench("10-min match, send cycle 16/s", new[] { 9600, 1400, 1400, 1400, 750, 300 });
        Bench("30-min busy, send cycle 60/s", new[] { 108000, 10800, 10800, 10800, 7200, 1800 });
        Bench("plugin caps reached", new[] { 200000, 100000, 100000, 100000, 20000, 5000 });
        return _mismatchMine == 0 ? 0 : 1;
    }
}
