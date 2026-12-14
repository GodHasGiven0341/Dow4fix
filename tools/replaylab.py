#!/usr/bin/env python3
"""ReplayLab: replay a recorded match (ticks_*.csv from Dow4Fix 3.1 DeepTrace) against playback-buffer strategies,
and summarise the per-order timeline (orders_*.csv).

Usage:
  python tools/replaylab.py ticks_2026-12-11_18-00-00.csv [orders_2026-12-11_18-00-00.csv]

What it reports
  1. LIVE: what actually happened in the match: playout delay the game used, frames waiting, frames that found the
     buffer empty, "dry" windows (the game's own _minRemainingSinceDelayAdjustment <= 0).
  2. REPLAY: the same frame arrival times pushed through several buffer strategies. For each: the average time a frame
     waits in the buffer (= extra delay on every order) and how often playback would have run dry (= stutter).
     Model: frame k is due at base + k*tick + D, where base is the earliest-arrival envelope (sliding 10 s minimum of
     arrival - k*tick, i.e. the network floor). A frame arriving after its due time stalls playback until it arrives
     and pushes the schedule back. D comes from the strategy. This is a model, so the LIVE section calibrates it:
     the "game-like" strategies should land near the live numbers.
  3. ORDERS: median / p90 of every stage (press->issue, issue->server frame, frame->execution, execution->state,
     issue->marker), whether orders fire on button press or release, and what the slow outliers have in common.
"""
import csv, sys, math, statistics
from collections import deque

def pct(v, p):
    if not v: return float('nan')
    v = sorted(v); k = (len(v) - 1) * p / 100.0
    f = math.floor(k); c = math.ceil(k)
    return v[int(k)] if f == c else v[f] + (v[c] - v[f]) * (k - f)

def num(x):
    try: return float(x)
    except (TypeError, ValueError): return None

def load_ticks(path):
    rows = []
    with open(path, newline='', encoding='utf-8') as f:
        for r in csv.DictReader(f):
            if r.get('kind') != 'A': continue
            ms, tick = num(r['ms']), num(r['tick'])
            if ms is None or tick is None or tick < 0: continue
            rows.append({k: num(v) for k, v in r.items() if k != 'kind'})
    rows.sort(key=lambda r: r['ms'])
    # one arrival per tick (first one wins)
    seen, out = set(), []
    for r in rows:
        if r['tick'] in seen: continue
        seen.add(r['tick']); out.append(r)
    return out

def load_frames(path):
    """3.2.2: per-rendered-frame playback samples ("F" rows): ms, speed, frame time (in the sinceStoreMs column)."""
    out = []
    with open(path, newline='', encoding='utf-8') as f:
        for r in csv.DictReader(f):
            if r.get('kind') != 'F': continue
            ms, sp, dt = num(r['ms']), num(r['speed']), num(r['sinceStoreMs'])
            if ms is None or sp is None or dt is None or dt <= 0 or dt > 1000: continue
            out.append((ms, sp, dt))
    return out

def frames_report(fr):
    if not fr: return
    mins = sum(dt for _, _, dt in fr) / 60000.0
    slow = [(sp, dt) for _, sp, dt in fr if sp < 0.999]
    loss = sum(dt * (1 - sp) for sp, dt in slow)
    fast = sum(1 for _, sp, _ in fr if sp > 1.001)
    print(f"PLAYBACK PER FRAME (exact, 3.2.2+)  {len(fr)} frames over {mins:.1f} min")
    print(f"  slowed frames: {len(slow)} ({100.0*len(slow)/len(fr):.2f}%), time lost to slow-downs: {loss/mins:.0f} ms/min; catch-up frames: {fast}")

def tick_len(rows):
    d = [(b['ms'] - a['ms']) / (b['tick'] - a['tick']) for a, b in zip(rows, rows[1:]) if b['tick'] > a['tick']]
    return statistics.median(d) if d else 62.5

# ------------------------------------------------------------------ strategies
class Fixed:
    def __init__(self, d): self.d = d; self.name = f"fixed {d:.0f} ms"
    def delay(self, t, late_ms, lateness_hist): return self.d

class GameLike:
    """Approximation of the game's adaptive policy: jump up on a late frame, shrink by a step every `period` s
    when the buffer had at least `threshold` spare, never below `minimum`."""
    def __init__(self, minimum, period, threshold, name):
        self.min, self.period, self.thr, self.name = minimum, period * 1000.0, threshold * 1000.0, name
        self.d = minimum; self.last = None; self.spare = float('inf')
    def delay(self, t, late_ms, lateness_hist, spare_ms=None):
        if self.last is None: self.last = t
        if late_ms > 0: self.d += late_ms + 0.5 * self.min; self.last = t; self.spare = float('inf')
        elif spare_ms is not None: self.spare = min(self.spare, spare_ms)
        if t - self.last >= self.period:
            if self.spare >= self.thr: self.d = max(self.min, self.d - self.thr)
            self.last = t; self.spare = float('inf')
        return self.d

class JitterPercentile:
    """Delay = chosen percentile of recent lateness (arrival behind the envelope) + margin, with a minimum.
    Rises immediately, falls slowly (release_ms_per_s)."""
    def __init__(self, p, margin, minimum, release_ms_per_s=10.0, window_s=30.0):
        self.p, self.m, self.min, self.rel, self.win = p, margin, minimum, release_ms_per_s, window_s * 1000.0
        self.name = f"jitter p{p:g}+{margin:.0f} (min {minimum:.0f})"
        self.d = 150.0; self.lt = None
    def delay(self, t, late_ms, lateness_hist, spare_ms=None):
        vals = [v for (ts, v) in lateness_hist if t - ts <= self.win]
        want = max(self.min, pct(vals, self.p) + self.m) if len(vals) >= 20 else 150.0
        if late_ms > 0: want = max(want, self.d + late_ms)
        if self.lt is None: self.lt = t
        dt = (t - self.lt) / 1000.0; self.lt = t
        self.d = want if want > self.d else max(want, self.d - self.rel * dt)
        return self.d

def simulate(rows, tl, strat, warm_s=30.0, catchup=0.25):
    """Returns (mean wait, p95 wait, stalls/min, stall ms/min, mean delay used).
    catchup: after a stall the schedule is behind; like the game (which plays faster up to its max speed bonus) it
    recovers `catchup` ms of schedule per ms of time (0.25 = playing at 1.25x until back on target)."""
    env = deque()               # (ms, r) sliding minimum of r = arrival - k*tl over 10 s
    hist = deque()              # (ms, lateness above envelope)
    shift = 0.0                 # accumulated schedule push-back from stalls
    prev_due = None
    waits, stalls, stall_ms, delays = [], 0, 0.0, []
    t0 = rows[0]['ms']
    last_a = None
    for r in rows:
        a, k = r['ms'], r['tick']
        if last_a is not None: shift = max(0.0, shift - catchup * (a - last_a))
        last_a = a
        rk = a - k * tl
        while env and env[-1][1] >= rk: env.pop()
        env.append((a, rk))
        while env and a - env[0][0] > 10000: env.popleft()
        base = env[0][1]
        late_env = rk - base
        hist.append((a, late_env))
        while hist and a - hist[0][0] > 30000: hist.popleft()
        due_guess = base + k * tl + shift
        spare = None if prev_due is None else max(0.0, prev_due - a)
        d = strat.delay(a, 0.0, hist, spare) if isinstance(strat, (GameLike, JitterPercentile)) else strat.delay(a, 0.0, hist)
        due = due_guess + d
        if prev_due is not None and due < prev_due + 0.5 * tl:   # playback clock never runs backwards much
            due = prev_due + 0.5 * tl
        measured = a - t0 >= warm_s * 1000.0
        if a > due:                                            # frame late -> playback ran dry
            gap = a - due
            if measured: stalls += 1; stall_ms += gap
            shift += gap
            if isinstance(strat, (GameLike, JitterPercentile)): strat.delay(a, gap, hist, None)
            due = a
        if measured: waits.append(due - a); delays.append(d)
        prev_due = due
    minutes = max(1e-9, (rows[-1]['ms'] - t0) / 60000.0 - warm_s / 60.0)
    return (statistics.mean(waits) if waits else float('nan'), pct(waits, 95), stalls / minutes, stall_ms / minutes,
            statistics.mean(delays) if delays else float('nan'))

def live(rows):
    w = [r for r in rows if r['ms'] - rows[0]['ms'] >= 30000]
    dl = [r['delayMs'] for r in w if r.get('delayMs') is not None]
    rem = [r['remainingFrames'] for r in w if r.get('remainingFrames') is not None]
    empty = sum(1 for x in rem if x == 0)
    dry, was = 0, False
    for r in w:
        d = r.get('minRemainSinceAdj') is not None and r['minRemainSinceAdj'] <= 0
        if d and not was: dry += 1
        was = d
    minutes = max(1e-9, (w[-1]['ms'] - w[0]['ms']) / 60000.0) if len(w) > 1 else 1e-9
    sp = [r['speed'] for r in w if r.get('speed') is not None]
    slow = sum(1 for x in sp if x < 0.95)
    tg = [r['targetMs'] for r in w if r.get('targetMs') is not None]
    sh = [r['shadowTargetMs'] for r in w if r.get('shadowTargetMs') is not None]
    return dict(minutes=minutes, frames=len(w), delay50=pct(dl, 50), delay95=pct(dl, 95), rem50=pct(rem, 50),
                empty=empty, empty_pm=empty / minutes, dry=dry, dry_pm=dry / minutes,
                target50=pct(tg, 50), shadow50=pct(sh, 50), slow=slow, slow_pct=100.0 * slow / max(1, len(sp)))

def orders_report(path):
    with open(path, newline='', encoding='utf-8') as f: rows = list(csv.DictReader(f))
    print(f"\nORDERS ({len(rows)} rows)")
    by = {}
    for r in rows: by[r['outcome']] = by.get(r['outcome'], 0) + 1
    print("  outcomes: " + ", ".join(f"{k}={v}" for k, v in sorted(by.items())))
    cols = ['press_to_issue', 'release_to_issue', 'issue_to_arrive', 'arrive_to_exec', 'issue_to_exec', 'exec_to_state', 'issue_to_marker']
    print(f"  {'stage':18} {'n':>5} {'p50':>8} {'p90':>8} {'max':>8}")
    for c in cols:
        v = [num(r[c]) for r in rows if num(r.get(c)) is not None]
        if v: print(f"  {c:18} {len(v):5d} {pct(v,50):8.1f} {pct(v,90):8.1f} {max(v):8.1f}")
    on_press = sum(1 for r in rows if num(r['press_to_issue']) is not None and num(r['press_to_issue']) < 25
                   and (num(r['release_to_issue']) is None or num(r['release_to_issue']) > 25))
    on_release = sum(1 for r in rows if num(r['release_to_issue']) is not None and num(r['release_to_issue']) < 25)
    print(f"  issued within 25 ms of: button PRESS {on_press}, button RELEASE {on_release}")
    if on_release > on_press:
        hold = [num(r['press_to_issue']) - num(r['release_to_issue']) for r in rows
                if num(r['press_to_issue']) is not None and num(r['release_to_issue']) is not None and num(r['release_to_issue']) < 25]
        if hold: print(f"  -> orders fire on RELEASE; button held p50 {pct(hold,50):.0f} ms, p90 {pct(hold,90):.0f} ms before the order is sent")
    if rows and 'sendWaitMs' in rows[0]:
        sw = [num(r['sendWaitMs']) for r in rows if num(r.get('sendWaitMs')) is not None]
        if sw: print(f"  wait on this PC before the game's send cycle (3.2.2+): p50 {pct(sw,50):.1f} ms, p95 {pct(sw,95):.1f} ms, max {max(sw):.1f} ms (n={len(sw)})")
    if rows and 'dispatchStatus' in rows[0]:
        from collections import Counter
        st = Counter(r['dispatchStatus'] for r in rows)
        obs = [r for r in rows if r['dispatchStatus'] == 'observed']
        def med(col):
            v = [num(r[col]) for r in obs if num(r.get(col)) is not None]
            return f"p50 {pct(v,50):.1f} / p95 {pct(v,95):.1f} ms (n={len(v)})" if v else "-"
        fc = [num(r['firstCycleMs']) for r in rows if num(r.get('firstCycleMs')) is not None]
        print(f"  research probe (3.2.3+): dispatch status {dict(st)}")
        print(f"    request -> first send cycle: " + (f"p50 {pct(fc,50):.1f} / p95 {pct(fc,95):.1f} ms (n={len(fc)})" if fc else "-"))
        print(f"    request -> game's outbox callback: {med('dispatchCallbackMs')}; game-reported outbox time: {med('outboxReportedMs')}")
        same = Counter(r['previousMoveSamePressSelection'] for r in rows if r.get('previousMoveSamePressSelection'))
        if same: print(f"    press/release order pairs with the same selected units: {same.get('1',0)}, different: {same.get('0',0)}")
    if rows and 'onPress' in rows[0]:
        mop = [r for r in rows if r.get('onPress') == '1']; rel = [r for r in rows if r.get('onPress') == '0']
        for name, grp in (("sent on PRESS (Move on press)", mop), ("sent on RELEASE (game)", rel)):
            v = [num(r['press_to_issue']) for r in grp if num(r['press_to_issue']) is not None]
            w = [num(r['issue_to_exec']) for r in grp if num(r['issue_to_exec']) is not None]
            if v or w: print(f"  {name}: {len(grp)} orders; press->sent p50 {pct(v,50) if v else float('nan'):.1f} ms; sent->exec p50 {pct(w,50) if w else float('nan'):.1f} ms")
    slow = [r for r in rows if num(r['exec_to_state']) is not None and num(r['exec_to_state']) > 500]
    if slow:
        q = sum(1 for r in slow if r['queued'] == '1'); te = sum(1 for r in slow if r['targetEntity'] not in ('', '-1'))
        ps = {}
        for r in slow: ps[r['prevState'] or '?'] = ps.get(r['prevState'] or '?', 0) + 1
        print(f"  slow starts (exec->state > 500 ms): {len(slow)}; queued {q}, onto an entity {te}, previous state {ps} "
              "(0 standing, 1 cover, 2 shoving, 3 moving, 4 charging, 5 retreating)")

def main():
    if len(sys.argv) < 2: print(__doc__); return 1
    rows = load_ticks(sys.argv[1])
    if len(rows) < 200: print(f"only {len(rows)} arrival rows: too short to replay"); return 1
    tl = tick_len(rows)
    L = live(rows)
    print(f"LIVE  {L['minutes']:.1f} min, {L['frames']} frames, tick {tl:.1f} ms")
    print(f"  game playhead vs reference at arrival (internal, not a wait time) p50 {L['delay50']:.0f} ms; frames waiting p50 {L['rem50']:.0f}; "
          f"target p50 {L['target50']:.0f} ms; shadow floor p50 {L['shadow50']:.0f} ms")
    print(f"  buffer empty when a frame arrived: {L['empty']} ({L['empty_pm']:.1f}/min); dry windows: {L['dry']} ({L['dry_pm']:.2f}/min)")
    print(f"  frames played slowed down (<0.95x): {L['slow']} ({L['slow_pct']:.2f}%). NOTE: the replay below models a late frame as a")
    print(f"  freeze; the game slows playback instead, so REPLAY stall counts are pessimistic (compare with 'dry windows').")
    strats = [GameLike(150, 3, 0.10, "game default (150/3/0.10)"), GameLike(100, 1, 0.05, "config B (100/1/0.05)")]
    strats += [JitterPercentile(p, m, mn) for (p, m, mn) in [(99, 10, 60), (99, 0, 50), (99.5, 15, 60), (95, 10, 40)]]
    strats += [Fixed(d) for d in (50, 75, 100, 125, 150)]
    print(f"\nREPLAY (first 30 s skipped)\n  {'strategy':32} {'avg wait':>9} {'p95 wait':>9} {'stalls/min':>11} {'stall ms/min':>13}")
    for s in strats:
        mw, pw, spm, smpm, _ = simulate(rows, tl, s)
        print(f"  {s.name:32} {mw:9.1f} {pw:9.1f} {spm:11.2f} {smpm:13.1f}")
    print()
    frames_report(load_frames(sys.argv[1]))
    if len(sys.argv) > 2: orders_report(sys.argv[2])
    return 0

if __name__ == '__main__':
    sys.exit(main())
