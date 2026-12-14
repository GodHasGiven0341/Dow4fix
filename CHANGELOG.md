# Changelog

## Tools — 2026-12-14 (no plugin change)
- `tools/capture_report.py` corrected after ChatGPT's review: recovery time now measured only for target rises of 5 ms or more,
  starting from the next arrival (small rises were counted as instantly recovered); loading screens and exit (before arrival
  tick 512 and after the last arrival) excluded from late-arrival and slowdown figures; F rows labelled as per-frame selection
  updates, not GPU presentation. See `docs/RESULTS-2026-12-14.md`.

## Responsive 3.2.5 — 2026-12-13 (diagnostics only; gameplay identical to 3.2.4)
- **Pipeline summary no longer sorts its lists.** 3.2.2–3.2.4 copied and sorted up to six growing lists (up to 200,000 values)
  eleven times per summary, on the main thread, while holding the lock that the game's send-cycle and outbox callbacks also
  take. Measured on the build host: 1.5 ms per summary for a 10-minute match, 20.6 ms for a busy 30-minute match, 80.6 ms
  once the plugin's caps are reached, plus 0.2–8.8 MB of garbage each time (`tests/SummaryBench`). The player's PC is slower.
  New `Trace/DisplayQuantiles.cs` counts values in 0.1 ms bins and answers a summary in about 0.001 ms with almost no allocation.
  The summary text is identical: 0 differences in 247,240 test percentiles (and in the plugin's own tests). Based on Astra's
  Study 02 `DisplaySeries`; rare out-of-range values use a sorted list instead of its AVL tree (same output and speed, less code).
- **New measurements:**
  - `lock[netWaits waitMs total/max summaryHoldMs last/max]` in the pipeline summary: how often and how long the game's network
    callbacks waited for the plugin's lock, and how long summaries held it.
  - `cost{prevSummaryMs maxSummaryMs managedHeapMB}` at the end of each summary line: main-thread time spent producing it.
  - `S` rows in ticks_*.csv: when each summary ran and how long it took (delayMs column), on the same clock as `F` and `A` rows.
- **New offline tool `tools/capture_report.py`:** per match, summary cost vs nearby control windows, arrival disruptions and their
  62.5 s phase, playback-target rises and recovery time, slowdown inside vs outside the 10 s after a rise, order delays by time
  since the last rise, and the lock/cost lines from LogOutput.log. Standard library only.
- 111 offline tests (3 new). 0 errors, 0 warnings. Game references verified against 1.0.7 (same 7 unverifiable BepInEx/system
  references as always). No new hooks, no gameplay, input, network or playback change.

## Responsive 3.2.4 — 2026-12-13 (measurement build + one optional display setting)
- Plays exactly like 3.2.3 with default settings. All 3.2.3 measurements (including Astra's research probe) unchanged.
- **New, EXPERIMENTAL, off by default: `[Display] MaxQueuedFrames`** (0 = leave the game's value; 1–3 = set it). Unity's
  frames-queued-ahead setting: how many frames the CPU may prepare before the GPU shows them. 1 can remove up to one frame
  of display delay but may lower FPS. Display only: no simulation, network or game-file change.
  - The game's own value and the graphics API are logged at the first battle frame; the value read back after setting it is logged.
  - Checked at most once per second. If the game sets its own value back 5 times, or the driver does not accept the value,
    the plugin stops changing it (logged). Summary adds `frameQueue{configured, game, now, applied, gameResets}`.
- Display settings line adds `api=` (graphics API), needed to interpret frames-queued-ahead.
- Confirmed this build still targets the current game: 1.0.7+7087.119646 is the Patch 1 build (branch
  `2026_12_delivery_patch1`, Dec 10); no newer game update found as of Dec 13.
- 108 offline tests (7 new for the frame-queue decision logic). 0 errors, 0 warnings. All game references verified against
  1.0.7 metadata (same 7 BepInEx/system references unverifiable offline as in every build). No new hooks.

## Responsive 3.2.3 — 2026-12-12 (measurement build; no behaviour change)
- **Research probe by Astra** (`[Trace] ResearchEvents`, read-only, on in this build). New order columns:
  `requestPath, execMatch, previousMoveSamePressSelection, firstCycleMs, dispatchCallbackMs, outboxReportedMs, dispatchStatus`.
  Ticks `A` rows gain `recurringRiskBefore`: the arrival lies inside the predicted ~62.5 s late-update window.
  - Keeps every send-cycle timestamp, so a cycle that starts while the order is still being registered is no longer
    missed. That was the 3.2.2 `sendWaitMs` flaw, reproduced by Astra; `sendWaitMs` stays for comparison.
  - Faults switch it off for the session without changing the column count.
  - Plugin name kept as "Dow4Fix Responsive"; the research build's renamed plugin was not adopted.
- **Move on press fail-safe:** if the game's queue state (Shift / waypoints) cannot be read, Move on press stays off
  for that session instead of assuming "not queued". Found in Astra's review.
- ReplayLab reports the new outbox columns and selected-unit identity of press/release pairs.
- 101 offline tests (9 new for the research journal).

## Responsive 3.2.2 — 2026-12-12 (measurement build; no behaviour change)
- **Pipeline probe** (`[Trace] Pipeline`, read-only), summary `pipeline{...}`:
  - **Order input phase:** for every order type (not only moves), whether it was requested in the frame of a mouse button or
    key press or release. Finds other orders that wait for a release.
  - **Wait before sending:** time from an order's request to the game's next network send cycle (`Client.SendMessages`),
    plus the game's own outbox measurement (`Client.OutboxOnDispatch`). Per order in the new `sendWaitMs` column.
  - **Voice reply timing:** `ShoutDatabase.RequestMoveOrderShout` / `RequestAttackOrderShout`, relative to the order being
    sent and executed.
  - **Playback speed on every rendered frame:** new `F` rows in `ticks_*.csv`, giving exact time lost to slow-downs.
  - **Display settings logged once:** V-Sync, frames queued ahead, FPS cap, window mode.
- Marker coordinates fixed: marker world (x, z) = command (x, −z). Confirmed on 5 logged pairs and found independently by
  two analyses. This makes the marker timing measurement work; the instant marker stays off.
- `arrivalTick` column: the server step that carried each order (ChatGPT PhaseLab patch, compiled and tested here).
- ReplayLab reads the `F` rows and the `sendWaitMs` column. PhaseLab is unaffected by the new rows (verified).
- 92 offline tests.

## Responsive 3.2.1 — 2026-12-11
- Move on press: queued (Shift / waypoint) orders are left to the game and sent on release as before
  (`[Input] SkipQueuedOrders`, default on). In 3.2.0 an attack box drawn in queue mode added the early move as an
  extra waypoint. Reads the game's own queue state (`BattleInput.QueueOrder`, `HandleQueueOrder`), read-only.
- Measured online in 3.2.0 (US Central, 759 orders): click-to-execution median 125 ms on press vs 206 ms for orders
  sent on release in the same match.
- Summary adds `queuedLeftToGame` and `attackBoxAfterEarlyMove`.

## Responsive 3.2.0 — 2026-12-11
- **Move on press** (`[Input] MoveOnPress`, off by default). The 3.1 trace showed that the game sends a move order on the
  right-button release, a median 84 ms after the press. With this option on, the mod runs the game's own right-click
  handler at the press. Conditions: the game shows the plain Movement cursor and no other input handler took the press.
  The release is skipped only when the press really sent a command, the game did not hand the release to the attack box
  or attack click, and the mouse stayed within `MaxMovePixels`. In every other case the game handles the release normally.
- Trace: `onPress` column in `orders_*.csv`; press/release timestamps ignore the mod's own call. An older click's
  release is no longer attached to a new order.
- Summary line: `moveOnPress{...}` with presses, orders sent on press, skipped/handled releases, average hold time saved and
  the game cursor seen at each press.
- 12 new offline tests (76 total).

## Responsive 3.1.1 — 2026-12-11
- Fix: the shadow controller was never given the game's captured buffer values, so it stayed in `Warmup` all match (3.1.0).
- Marker matching also looks for a game marker shown up to 1 s *before* the order was sent (3.1.0 matched only 4 of 511
  markers). The first 5 markers are logged with the nearest click and order. The instant marker stands down
  (`notNeeded`) when the game's marker is already early.

## Responsive 3.1.0 — 2026-12-11 (DeepTrace, not yet run in-game)
- **DeepTrace:** writes `BepInEx\Dow4Fix\traces\orders_*.csv` with one row per move order: right-button press/release,
  order sent, the server frame carrying it (found in `Frame.Commands` by `RequestId`), execution, movement state, and when the
  game showed its move marker. Also records queued flag, target entity, target position, the unit's previous state and the
  buffer target at the time. `ticks_*.csv` holds one row per server frame arrival: queue length, current playout delay
  (`ReferenceTime - PlaybackTime`), speed, the game's `_minRemainingSinceDelayAdjustment`, and the orders the frame carried.
- **Starvation measured without the playback monitor:** `starve{emptyAtArrival dryEpisodes minRemain}` in the summary.
  This also corrects the earlier "0 starvations" figures, which were never measured (that counter needed the monitor hook,
  which was off).
- **Shadow controller:** the jitter-adaptive buffer controller runs alongside (`shadow{...}` in the summary) without being
  applied. `Mode = Adaptive` no longer needs the playback monitor; it gets its starvation signal from the Store hook.
- **Instant move marker** (`[Marker] InstantMarker`, off by default, cosmetic only). It shows the game's own marker at click
  time, and switches itself on only after verifying its positions against the game's own markers in the same session.
- **New hooks, all read-only, each one self-disabling on error:** `UnitMovementInputMode.RightMouseButton` and its input lambda,
  and `BasicMoveIndicator.Show`.
- **tools/replaylab.py:** replays a ticks trace against buffer strategies (game-like, config B, jitter-percentile, fixed)
  and summarises an orders trace (stage percentiles, press vs release, what slow starts have in common).

## Responsive 3.0.2 / RegionInfo 1.0.0 — 2026-12-11 (first public release)
- **Responsive:** the tuned buffer (`Mode = Legacy`: 0.1 / 1 / 0.05, no cap) is now the default. In same-server
  comparisons it was about 45–55 ms faster per order than the game's own buffer, with no stutter (see docs/FINDINGS.md).
- **Responsive:** the movement probe's `ambiguous` counter now counts dropped orders rather than events, so the totals add up.
- **RegionInfo 1.0.0 (new, read-only):** on-screen ping to every server region, the server chosen for each match
  (shown on the loading screen), and a warning when no region answers. Logs the same to `LogOutput.log`.

## Responsive 3.0.1 — 2026-12-10
- Movement probe: the click-side hook moved from `Battle.RequestMove` to the command handlers'
  `Request(ICommand)`. In the game build, `RequestMove` is never reached by a hook: it has no callers left, most likely
  because the compiler inlined it. Orders are now paired with their execution by `RequestId`.
- Hook-entry counters (`requestHook[calls/moves]`). A clear "no activity" line at match end.

## Responsive 3.0.0 — 2026-12-10
- Rebuilt for game 1.0.7, which added its own instant client-side selection. Dow4Fix's selection prediction and
  its panel and attack-move workarounds are retired.
- New movement-latency probe: click → execution → unit moving.

## Responsive 2.x — 2026-12-08 / 09 (game 1.0.6)
- Selection prediction, exact-first confirmation matching, playback-buffer observation and control (Legacy and
  experimental Adaptive modes), hang detector, lifecycle handling. All hooks wrapped so that a game update turns a
  feature off instead of crashing. Details in docs/RESEARCH-LOG.md.

## Instant Selection 1.0 (predecessor)
- The original plugin: local selection prediction plus a fixed playback buffer with a hard cap. The cap fought the
  game's own buffer controller, so 2.0 removed it.
