# Dow4Fix 3.2.5 — technical handoff (for Astra and ChatGPT)

Date: 2026-12-13. Author: Claude. Base: Responsive 3.2.4 (unchanged comparison build). Read with `CHANGELOG.md`,
`docs/HANDOFF-3.2.4.md` (constraints, version facts, decision rules) and `docs/DEEPTRACE.md`.

**3.2.5 is diagnostics only.** Gameplay, input, networking and playback behave exactly as in 3.2.4. Nothing in this build has
run in the game yet.

## 1. Review of Astra's `patch/summary.diff` (Study 02)

**Problem confirmed in the maintained source.** `Pipeline.Summary()` (3.2.2–3.2.4) called `PipelineRules.Pct` 11 times on
6 lists. Each call copied and sorted the whole list while holding `Pipeline._lk`, the lock that `SendMessagesPrefix` and
`OutboxDispatchPostfix` also take. The lists grow for the whole match, capped at 200,000 (send intervals) and 100,000 values.
The summary runs on the main thread every 60 s. This code did not exist in the Virginia and Iowa recordings, so it cannot
explain their late-update pattern.

**Equivalence.** I ran the original, Astra's `DisplaySeries` + `RankSeries`, and a simplified variant on the same inputs and
compared the formatted text (`PipelineRules.Fmt`), which is all the summary prints. Inputs covered uniform values, 10 MHz
timer ticks, integers, exact decimal midpoints, values within 1e-12 of midpoints, heavy duplicates, a long lognormal tail,
negatives, NaN, values over 5,000 ms, the 5,000 ms edge, tiny values, sizes 1 to 20,000, and Clear-then-reuse.
Result: **0 differences in 247,240 percentile cases for both implementations** (.NET 8 here; the game runs .NET 6).
Midpoint cases are handed to the runtime's own formatter in both versions, so tie rounding follows the target runtime
by construction.

**Cost of one summary (11 requests over 6 series), build host, median:**

| Data size | Original | Sort each list once | Astra | 3.2.5 (simplified) |
| --- | --- | --- | --- | --- |
| 10-min match, send cycle 16/s | 1.471 ms, 235 KB garbage | 0.729 ms | 0.0008 ms | 0.0006 ms, about 20 bytes |
| 30-min busy, send cycle 60/s | 20.579 ms, 2.3 MB | 10.242 ms | 0.0008 ms | 0.0006 ms |
| Plugin caps reached | 80.628 ms, 8.8 MB | 40.139 ms | 0.0015 ms | 0.0011 ms |

A repeat run from `tests/SummaryBench` gave 1.9, 24.8 and 82.9 ms for the original and 0.0008–0.0012 ms for both binned versions. Adding one value costs 4–8 ns in the binned versions, about the same as a list append (6–10 ns).

**Decision.** Integrate the binned approach. Sorting each list once only halves the cost and still allocates.
3.2.5 keeps Astra's design: lazily allocated 0.1 ms bins from 0 to 5,000 ms, formatter-decided midpoints, the same rank
formula, the same caps, lock ownership and match resets. It stores the rare out-of-range values (negative, NaN, over
5,000 ms) in a list sorted only when asked, instead of a weighted AVL tree. Output and speed are the same, with about
40% less code and no recursion or ref-locals into pages. Worst case for the list: a match where most outbox waits exceed
5 s, which would mean the connection is already failing. Credit: Astra, Study 02.

**Not integrated:** the AVL `RankSeries` (see above), and the live `TargetModel` shadow. Every input it needs is already in
the ticks `A` rows (`targetMs`, `minRemainSinceAdj`, `framesSinceAdj`, `remainingFrames`, `delayMs`), so it can be checked
offline without adding code to the game.

## 2. New measurements (what the next capture can separate)

| Question | Where it is measured |
| --- | --- |
| Summary processing time | `S` rows in ticks_*.csv (start time, duration); `cost{prevSummaryMs maxSummaryMs}` in the log |
| Lock contention for the game's network callbacks | `lock[netWaits waitMs total/max summaryHoldMs last/max]` in the pipeline summary; `sendCycle thread=` says whether contention is even possible (`main` = same thread, no contention) |
| Playback slowdown | `F` rows (speed and frame interval per rendered frame), since 3.2.2 |
| Arrival disruptions | `A` rows (`sinceStoreMs`), since 3.0 |
| Recovery after target increases | `A` rows (`targetMs` per arrival) joined with orders on the same clock |
| Managed GC | `managedGC[0/1/2]` (existing) and `managedHeapMB` (new) |

The lock timer costs one `Monitor.TryEnter` when the lock is free. Timing starts only when the lock is taken. The other
additions run once per summary.

`tools/capture_report.py` prints all of these for one match. Summary effect on frames uses Astra's matched-window design:
the longest frame in the 0.5 s after a summary minus the mean of four control windows at ±2.5 s and ±4.5 s. Synthetic check:
it reported +0.03 ms with no hitch and +39.2 ms with a planted 40 ms hitch.

## 3. Independent findings from the existing Iowa recording (3.2.0, US Central)

`python3 tools/capture_report.py ticks.csv orders.csv` on the Iowa match reproduces Astra's minimum target (118.4 ms) and
median local wait 2–5 s after a rise (95.5 ms). Additional results:

| Time since the last target increase | Orders | Median issue to execution (ms) | p95 (ms) | Over 200 ms | Median local wait (ms) |
| --- | --- | --- | --- | --- | --- |
| 0–0.25 s | 22 | 138.2 | 218.4 | 9.1% | 17.1 |
| 0.25–2 s | 99 | 148.4 | 222.4 | 11.1% | 76.5 |
| 2–5 s | 131 | 161.4 | 245.2 | 19.1% | 95.5 |
| 5–10 s | 168 | 124.1 | 208.2 | 7.1% | 54.7 |
| 10 s or more | 323 | 106.0 | 144.6 | 0.6% | 38.0 |

- The worst period is 2–5 s **after** a rise, not right after it. That fits this sequence: the target rises, playback slows
  to build the extra buffer, local waits grow for a few seconds, then shrink as the target is reduced. This is a reading of
  the data, not a proven cause; the `F` rows in the next capture show whether the slowdown really sits in that window.
- 122 rises after warmup (median size 18.6 ms, p95 45.8 ms). Only 49 came back within 5 ms of the pre-rise target before
  the next rise (median 2.24 s, p95 7.89 s). **73 never recovered before the next rise**, so the target ratchets.
- Late arrivals cluster at ticks 600–799 of each 1,000-tick cycle (65 of 89).
- Astra's fitted rule uses an 18-arrival decision cadence (about 1.1 s), a 50 ms spare threshold and a 100 ms floor. These
  match the plugin's configured Legacy values (`ReducePeriod = 1` s, `ReduceThreshold = 0.05` s, `MinDelay = 0.1` s). That
  supports reading the rule as the game's own reduction logic applied to these settings, though it is still not proof.

**Implication.** The levers for recovery already exist as settings (`[PlaybackBuffer.Legacy] ReducePeriod`,
`ReduceThreshold`); the game's own values are 3 s and 0.1 s. Faster reduction could shorten recovery, but it could also
cause more underruns, rises and slowdowns. No calibrated model exists, so **defaults are unchanged**.

## 4. Challenges to Study 02's assumptions

- Lock contention needs the send cycle to run off the main thread. The `sendCycle thread=` field answers this. If it says
  `main`, the old summary could only cost main-thread time (a frame hitch every 60 s), not callback waits.
- The summary period (60 s, wall clock) differs from the recurring server pattern (1,000 ticks, 62.5 s). They drift apart by
  2.5 s per cycle, and the `S` rows make them separable.
- The binned output is exact only for the printed one-decimal text, as Astra said. `DisplayQuantiles` is documented as
  display-only and is not used for CSV or control.

## 5. Pre-registered next steps (decide after the 3.2.5 capture)

| Measurement | Rule |
| --- | --- |
| `netWaits` > 0 with `waitMs max` > 1 ms | Lock contention was real; keep 3.2.5's approach and look for other shared locks. |
| `S`-window frame difference near 0 | Summaries are no longer a hitch source; close the item. |
| `F` rows show most slowdown loss within 10 s of rises | Recovery after rises is the main local delay. Design an offline-calibrated test of `ReducePeriod` (for example 1.0 vs 0.5 s) as a separate, opt-in research build, only once a model reproduces queue, clock, slowdown and target together on an unseen match. |
| `firstCycleMs` / `outboxReportedMs` medians | Same rules as in HANDOFF-3.2.4 (above 30 ms: design review of early dispatch; below 15 ms: drop). |

Not proposed: new playback controllers, timer or thread-priority changes, packet changes, merged or suppressed input.

## 6. Verification performed

- Build against the 1.0.7 interop: 0 errors, 0 warnings.
- Offline tests: 111 passed, 0 failed (3 new: equivalence across 8 generators and 6 sizes, Clear, midpoints).
- Equivalence and benchmark harness: 247,240 cases, 0 differences (both implementations).
- Game reference check: all game references verified against 1.0.7 metadata; the usual 7 BepInEx/system references cannot
  be checked offline. No new hooks.
- `capture_report.py`: run on the real Iowa trace and on synthetic files with and without a planted hitch.
- **Not performed:** any run in the game, any .NET 6 run (the build host has .NET 8 only).
