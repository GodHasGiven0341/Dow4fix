#!/usr/bin/env python3
"""Dow4Fix capture report (3.2.5, corrected 2026-12-14). Separates, for one match:
  1. summary processing ("S" rows) and whether frames around it are slower than nearby control windows,
  2. arrival disruptions (late "A" rows) and their 62.5 s phase,
  3. playback-target increases and how long the target takes to come back down,
  4. playback slowdown ("F" rows), inside vs outside the 10 s after a target increase,
  5. order delays by time since the last target increase,
  6. lock contention and summary cost printed by the plugin (LogOutput.log, optional).
Descriptive only: associations, not causes. Standard library only.

usage: python3 capture_report.py ticks_*.csv [orders_*.csv] [LogOutput.log] [--warmup-s 30]
"""
import csv, re, statistics, sys

TICK_MS = 62.5
LATE_GAP_MS = 125.0          # an arrival this long after the previous one counts as a disruption
RISE_MS = 0.5                # target increase threshold
RECOVER_MARGIN_MS = 5.0      # recovered when target <= pre-rise target + margin
BINS = [(0, 250, "0-0.25 s"), (250, 2000, "0.25-2 s"), (2000, 5000, "2-5 s"), (5000, 10000, "5-10 s"), (10000, float("inf"), ">=10 s")]


def num(x):
    try:
        v = float(x)
        return v if v == v else None
    except (TypeError, ValueError):
        return None


def pct(v, p):
    if not v:
        return None
    s = sorted(v)
    return s[max(0, min(len(s) - 1, int(round(p / 100 * (len(s) - 1)))))]


def f(v, d=1):
    return "-" if v is None else f"{v:.{d}f}"


def load_ticks(path):
    rows = {"A": [], "F": [], "S": []}
    with open(path, newline="") as fh:
        for r in csv.DictReader(fh):
            k = r.get("kind")
            if k in rows:
                rows[k].append(r)
    return rows


def window_max(times, vals, lo, hi):
    """max of vals with lo <= t < hi; None if the window is not fully covered by frames."""
    import bisect
    i, j = bisect.bisect_left(times, lo), bisect.bisect_left(times, hi)
    if i == 0 or j >= len(times) or i == j:
        return None
    return max(vals[i:j])


def summary_section(S, F):
    print("1. SUMMARY PROCESSING (S rows)")
    if not S:
        print("   no S rows (plugin older than 3.2.5, or ticks tracing off)\n")
        return
    d = [num(r["delayMs"]) for r in S if num(r["delayMs"]) is not None]
    print(f"   summaries: {len(S)}  duration ms p50/max: {f(pct(d, 50), 2)}/{f(max(d) if d else None, 2)}")
    if not F:
        print("   no F rows: cannot compare frame times\n")
        return
    ft = [num(r["ms"]) for r in F]
    fd = [num(r["sinceStoreMs"]) or 0.0 for r in F]          # F rows: sinceStoreMs column holds the frame interval
    diffs, n = [], 0
    for r in S:
        t = num(r["ms"])
        w = window_max(ft, fd, t, t + 500)
        ctl = [window_max(ft, fd, t + o, t + o + 500) for o in (-4500, -2500, 2500, 4500)]
        ctl = [c for c in ctl if c is not None]
        if w is None or len(ctl) < 4:
            continue
        n += 1
        diffs.append(w - statistics.mean(ctl))
    if n:
        print(f"   longest frame within 0.5 s after a summary minus mean of 4 control windows (+-2.5/4.5 s):"
              f" mean {f(statistics.mean(diffs), 2)} ms, p95 {f(pct(diffs, 95), 2)} ms, n={n}")
        print("   near 0 = summaries do not slow frames; consistently positive = they do")
    print()


def arrivals_section(A, win):
    print("2. ARRIVAL DISRUPTIONS (A rows, in-match window)")
    gaps = [(num(r["ms"]), num(r["sinceStoreMs"])) for r in A[2:]
            if num(r["sinceStoreMs"]) is not None and win[0] <= num(r["ms"]) <= win[1]]
    late = [(t, g) for t, g in gaps if g > LATE_GAP_MS]
    print(f"   arrivals: {len(A)}  late (> {LATE_GAP_MS:.0f} ms since previous): {len(late)}")
    if late:
        g = [x for _, x in late]
        print(f"   late gap ms p50/p95/max: {f(pct(g, 50))}/{f(pct(g, 95))}/{f(max(g))}")
        ticks = [int(num(r["tick"])) for r in A if num(r["tick"]) is not None]
        by_t = {num(r["ms"]): int(num(r["tick"])) for r in A if num(r["tick"]) is not None}
        phases = [by_t[t] % 1000 for t, _ in late if t in by_t]
        hist = [0] * 10
        for p in phases:
            hist[p // 100] += 1
        print("   late arrivals by position in the 1000-tick (62.5 s) cycle, 100-tick bins: " + " ".join(map(str, hist)))
    print()


def target_episodes(A):
    eps, prev = [], None
    pts = [(num(r["ms"]), num(r["targetMs"])) for r in A if num(r["targetMs"]) is not None]
    for i, (t, tg) in enumerate(pts):
        if prev is not None and tg > prev + RISE_MS:
            eps.append({"t": t, "before": prev, "peak": tg, "rec": None, "i": i})
        prev = tg
    for k, e in enumerate(eps):
        end = eps[k + 1]["t"] if k + 1 < len(eps) else float("inf")
        if e["peak"] - e["before"] < RECOVER_MARGIN_MS:
            e["small"] = True                    # a rise smaller than the margin is "recovered" by definition: not measured
            continue
        for t, tg in pts[e["i"] + 1:]:
            if t >= end:
                break
            e["peak"] = max(e["peak"], tg)
            if tg <= e["before"] + RECOVER_MARGIN_MS:
                e["rec"] = t - e["t"]
                break
    return eps


def target_section(A, warm):
    print("3. PLAYBACK TARGET INCREASES AND RECOVERY")
    eps = [e for e in target_episodes(A) if e["t"] >= warm]
    tg = [num(r["targetMs"]) for r in A if num(r["targetMs"]) is not None and num(r["ms"]) >= warm]
    print(f"   increases after warmup: {len(eps)}  target ms min/p50/max: {f(min(tg) if tg else None)}/{f(pct(tg, 50))}/{f(max(tg) if tg else None)}")
    big = [e for e in eps if not e.get("small")]
    rec = [e["rec"] for e in big if e["rec"] is not None]
    cens = sum(1 for e in big if e["rec"] is None)
    sizes = [e["peak"] - e["before"] for e in eps]
    if eps:
        print(f"   rise size ms p50/p95: {f(pct(sizes, 50))}/{f(pct(sizes, 95))}")
        print(f"   rises of {RECOVER_MARGIN_MS:.0f} ms or more: {len(big)} (smaller ones not measured: {len(eps) - len(big)})")
        print(f"   back within {RECOVER_MARGIN_MS:.0f} ms of the pre-rise target: {len(rec)}, seconds p50/p95: "
              f"{f(pct(rec, 50) / 1000 if rec else None, 2)}/{f(pct(rec, 95) / 1000 if rec else None, 2)};"
              f" not recovered before the next rise or the end: {cens}")
    print()
    return [e["t"] for e in target_episodes(A)]


def since_last(rises, t):
    import bisect
    i = bisect.bisect_left(rises, t)            # strictly earlier rises only
    return None if i == 0 else t - rises[i - 1]


def match_window(A, warm):
    """From the arrival with tick 512 (about 32 s of match time) or the warmup, whichever is later, to the last arrival.
    Loading screens and the exit sequence produce F rows that are not match play."""
    if not A:
        return warm, float("inf")
    start = warm
    for r in A:
        tk = num(r["tick"])
        if tk is not None and tk >= 512:
            start = max(warm, num(r["ms"]))
            break
    return start, num(A[-1]["ms"])


def slowdown_section(F, rises, win):
    print("4. PLAYBACK SLOWDOWN (F rows = one per selection update, i.e. per rendered frame; not GPU presentation)")
    if not F:
        print("   no F rows (plugin older than 3.2.2, or Pipeline off)\n")
        return
    acc = {"within 10 s of a rise": [0.0, 0.0, 0], "other": [0.0, 0.0, 0]}
    for r in F:
        t, dt, sp = num(r["ms"]), num(r["sinceStoreMs"]), num(r["speed"])
        if t is None or dt is None or sp is None or t < win[0] or t > win[1]:
            continue
        s = since_last(rises, t)
        key = "within 10 s of a rise" if s is not None and s < 10000 else "other"
        a = acc[key]
        a[0] += dt
        if sp < 0.999:
            a[1] += dt * (1 - sp)
            a[2] += 1
    print(f"   in-match window {win[0] / 1000:.0f}-{win[1] / 1000:.0f} s; loss = sum of frame time x (1 - speed) for speed < 1")
    for k, (ms, loss, slow) in acc.items():
        if ms > 0:
            print(f"   {k:22} time {ms / 1000:7.1f} s  slowed frames {slow:6d}  slowdown loss {loss / (ms / 60000):6.0f} ms per minute")
    print()


def orders_section(path, rises, warm):
    print("5. ORDER DELAYS BY TIME SINCE THE LAST TARGET INCREASE (issue to execution; local wait = arrival to execution)")
    if not path:
        print("   no orders file given\n")
        return
    groups = {b[2]: ([], []) for b in BINS}
    groups["no earlier rise"] = ([], [])
    with open(path, newline="") as fh:
        for r in csv.DictReader(fh):
            t, ie, ae = num(r.get("issueMs")), num(r.get("issue_to_exec")), num(r.get("arrive_to_exec"))
            if t is None or ie is None or t < warm:
                continue
            s = since_last(rises, t)
            key = "no earlier rise" if s is None else next(b[2] for b in BINS if b[0] <= s < b[1])
            groups[key][0].append(ie)
            if ae is not None:
                groups[key][1].append(ae)
    print(f"   {'since rise':16}{'n':>6}{'median':>9}{'p95':>8}{'>200ms':>9}{'local p50':>11}")
    for k, (ie, ae) in groups.items():
        if ie:
            over = sum(1 for x in ie if x > 200) / len(ie) * 100
            print(f"   {k:16}{len(ie):6d}{f(pct(ie, 50)):>9}{f(pct(ie, 95)):>8}{over:8.1f}%{f(pct(ae, 50)):>11}")
    print("   association only: high targets, rises and slow orders can share a cause (connection, PC load)\n")


def log_section(path):
    print("6. PLUGIN LOCK AND SUMMARY COST (from LogOutput.log)")
    if not path:
        print("   no log given\n")
        return
    lock = cost = None
    with open(path, errors="replace") as fh:
        for line in fh:
            m = re.search(r"lock\[[^\]]*\]", line)
            if m:
                lock = m.group(0)
            m = re.search(r"cost\{[^}]*\}", line)
            if m:
                cost = m.group(0)
    print(f"   last pipeline {lock or 'lock[...] not found (plugin older than 3.2.5?)'}")
    print(f"   last summary {cost or 'cost{...} not found'}")
    print("   netWaits = times the game's network code had to wait for the plugin's lock\n")


def main(argv):
    warm = 30000.0
    args = []
    i = 0
    while i < len(argv):
        if argv[i] == "--warmup-s":
            warm = float(argv[i + 1]) * 1000
            i += 2
        else:
            args.append(argv[i])
            i += 1
    if not args:
        print(__doc__)
        return 2
    ticks = args[0]
    orders = next((a for a in args[1:] if a.lower().endswith(".csv")), None)
    log = next((a for a in args[1:] if a.lower().endswith(".log")), None)
    T = load_ticks(ticks)
    print(f"Dow4Fix capture report: {ticks}  (warmup {warm / 1000:.0f} s excluded where noted)\n")
    summary_section(T["S"], T["F"])
    win = match_window(T["A"], warm)
    arrivals_section(T["A"], win)
    rises = target_section(T["A"], warm)
    slowdown_section(T["F"], rises, win)
    orders_section(orders, rises, warm)
    log_section(log)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
