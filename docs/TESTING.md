# Test plan

How the measurements in [FINDINGS.md](FINDINGS.md) were made, and how to repeat them.
A = `config/native/dow4fix.responsive.cfg` (game's own buffer, measured only);
B = `config/recommended/dow4fix.responsive.cfg` (tuned buffer, the default since 3.0.2).
Best comparison: A and B on the **same server region** at similar ping (RegionInfo shows it), same match size.
Also send `Player.log` (it has the game's own ping and buffer telemetry).

## Movement Lab (3.0, game 1.0.7+)

Goal: find where the move-order delay goes. Same procedure for each run:

1. Early in the match, select one **standing, on-screen** unit (your commander is ideal).
2. Give **5–10 separate move orders**, each to a spot a short distance away, waiting until it stops before the next.
3. Also give 5 orders **while it is already moving** (redirects).
4. Play on normally; quit when you like. Send `LogOutput.log` (copy it before relaunching the game).

Runs, in this order (one match each is enough to start):

| Run | Where | Config |
|---|---|---|
| 1 | Offline skirmish | A (`config/native/`) — the offline baseline |
| 2 | Online (Last Stand or matchmaking) | A — game's own buffer |
| 3 | Online, same mode | B (`config/recommended/`) |

What the numbers mean (`move{...}` in each summary line; percentiles are for the match so far):
- `clickToMoveStateMs`: order -> a unit of that order's selection enters a moving state **on your client** (not yet
  rendered motion; that is about one frame later, unverified).
- `clickToExecMs(standing)`: order -> the simulation executes it. Offline vs online difference = what multiplayer adds.
- `execToMoveStateMs`: execution -> movement-state start (game pathing/start-up + delivery). Mostly game-side.
- `clickToExecMs(alreadyMoving)`: redirects; there is no start event for these.
- `noStartEvent`, `ambiguous`, `emptySelection`: orders that could not be measured cleanly (excluded from the numbers).
- 3.0.1 health check: near the top of the log, `[move-probe] move issued via local handler` (offline) or
  `via remote handler` (online) lines must appear once you give orders. In the summaries, `orders` should be close to
  `executed`, and `pairedById` close to `executed`. `orders=0` with `executed>0` means the click hook is not firing; then `requestHook[calls/moves]`
  says whether the hook is reached at all (calls=0) or reached but no move passed the filter (moves=0).



## Historical: staged rollout used for 2.1.x (game 1.0.6)

Change one thing per step. Move on only after 3 or more online matches with no freeze or drop. If a step fails, the last switch you turned on is the suspect.

| Step | Config change | Hooks installed |
|---|---|---|
| 1 | `first-test.dow4fix.responsive.cfg` | 1.0-proven only, game buffer untouched |
| 2 | default `dow4fix.responsive.cfg` | Same hooks, buffer Legacy 0.1 / 1 / 0.05, no cap |
| 3 | `InstallLifecycleHooks = true` | + unit removed / cleanup / match end |
| 4 | `InstallWatchdogHooks = true` | + slot left / disconnect reason / match end reason |
| 5 | `InstallPlaybackMonitor = true` (custom or private lobby first) | + per-frame playback monitor (active during the 2.1 freeze) |
| 6 | `Mode = Adaptive` (needs step 5) | adaptive floor |

**Movement latency (primary goal).** Use `move-test.dow4fix.responsive.cfg`: an **offline skirmish first** (offline baseline), then online. Each minute's summary, and a final one at match end, has a `move{...}` block:
- `clickToMoveStateMs`: your move order to a unit of that order's selection entering a moving state **on your client**. This is the number to compare. It is the state message, not visible motion; visible motion is likely about one frame later (unverified).
- `clickToExecMs(standing)`: your order to the simulation executing it (network + server tick + buffer).
- `execToMoveStateMs`: execution to movement-state start (the game's pathing/start-up + delivery).
- `clickToExecMs(alreadyMoving)`: the same as `clickToExecMs(standing)`, for orders to units that were already moving (redirects).
- `noStartEvent` / `ambiguous`: orders that could not be measured cleanly (see HANDOFF section 14).

For the cleanest numbers: single move orders to a **standing, on-screen** unit (your commander is ideal), a few seconds apart, early in the match. Offline first, then online.

After any freeze, send `LogOutput.log` before relaunching the game, and look for `[watchdog] NO BATTLE FRAME` lines.


Rule: do not claim an improvement until the numbers support it. Never degrade your connection on purpose in public matches. Use private lobbies with players who agree to test.

## 1. Conditions (all configured from one plugin, except A and B)

| | Condition | How |
|---|---|---|
| A | Unmodified game | Remove `Dow4Fix.Responsive.dll` (and 1.0) from `BepInEx/plugins` |
| A′ | Unmodified behaviour, measured | `[Selection] Enabled=false`, `[PlaybackBuffer] Mode=Native` |
| B | Instant Selection 1.0 | Put the original 1.0 DLL back (see README, Rollback) |
| B′ | 1.0 behaviour, measured | `Selection Enabled=true`, `Mode=Legacy` (1.0 values are in `[PlaybackBuffer.Legacy]`) |
| C | Selection prediction + native buffer | `Enabled=true`, `Mode=Native` |
| D | Adaptive buffer, no prediction | `Enabled=false`, `Mode=Adaptive` |
| E | Adaptive buffer + improved prediction | `Enabled=true`, `Mode=Adaptive` |
| F | Everything | E plus `AttackMoveFix=true`, `EarlyPanelRefresh=true` (defaults) |

A′ and B′ give the same telemetry as the other conditions, so every comparison uses the same measuring stick.

For every run set `[Diagnostics] CsvEnabled=true` and `Verbosity=Summary`.

## 2. Matrix

Run each condition you care about (at minimum A′, B′, C, E) in:

1. Offline skirmish, 10 min: sanity check. The buffer code should stay silent: `UpdateRemote` is online only.
2. Private 1v1, 15 min: early game and late game.
3. Private 2v2 and 3v3, 20 min each: heavy simulation load late game.
4. One long session (60 min or more) in condition E or F.
5. Match transitions: play two matches back to back without restarting the game. Check that the log shows a fresh "Playback policy seen" line and "First selection message this match" line for match 2.

Do the same map, factions and time of day where possible. Keep a note of which run used which condition (the CSV file name has a timestamp).

## 3. What to read in the log (one summary line per minute)

```
[summary 60s] sel{sent= confirmed= superseded= expired= unmatched= otherOperator= redundantSetMain=
  msgIdsEqualCmd=x/y confirmMs[p50/p90/p95/p99]= predictedFrames= attackMoveKept= panelRefreshes=}
  buf{mode= state= arrivals= tickMs= jitterMs[p50/p95/p99]= floorMs= nativeTargetMs[avg/max]=
  appliedTargetMs= adjustCalls= capEpisodes= capCalls= netStarvations= simStalls= stallMs= catchupMs= slowMs=
  queued[min/max]=}
  frame{ms[p50/p95/p99/max]= managedGC[0/1/2]=}  verify{valid|INVALID lastInvalidTick= invalidEvents=}
```

| Metric | Measured or inferred | Meaning |
|---|---|---|
| confirmMs | **measured** | Time from your select command being sent to the simulation applying it. This is the delay the prediction hides. |
| predictedFrames | measured | Frames where the predicted selection was shown. 0 with `sent>0` means the operator-id assumption is wrong for your setup; report it. |
| msgIdsEqualCmd | measured | How often the message's entity list equals the command's. Near 100%: messages carry the delta. Near 0%: they carry the resulting selection. |
| redundantSetMain | measured | Identical `SetMainSelection` resends while one is in flight. |
| tickMs | **inferred** from arrivals | Estimated server tick length. |
| jitterMs | measured | Lateness of frame arrivals relative to an even tick schedule. |
| nativeTargetMs | measured | What the game's own controller wanted. |
| appliedTargetMs | measured | What was in effect after the plugin acted. |
| capEpisodes / capCalls | measured | Episodes = distinct times the cap engaged; calls = every enforcement. 1.0 only counted calls. |
| netStarvations | measured | Playback stopped with no frames queued: frames came late. |
| simStalls | measured | Playback stopped with frames queued: simulation or client could not keep up (or a pause). |
| catchupMs / slowMs | measured | Time spent playing faster or slower than real time. |
| verify | measured | The game's own checksum status. **INVALID is a real desync**; anything else is not. |
| showMs | measured | Send -> first frame the selection UI showed your new selection. This is what you feel. |
| match[exact/fifo] | measured | How confirmations were matched. Mostly exact means messages carry the command's IDs. |
| tickGaps | measured | Frames that skipped tick numbers. Many in every minute means that's normal for the server; a burst before a stall points at missing frames. |
| watchdog{...} | measured | Long stalls, frozen client frames, and server slot-left events in that minute. |

## 4. Pass/fail criteria for "E is better than B"

- `netStarvations` + `simStalls` per 10 min: E ≤ B′, and E ≤ 2 × A′.
- `catchupMs` per minute: E clearly below B′.
- `confirmMs` p50: C and E well below A′. The prediction should hide this delay completely; predicted selection appears in about one frame.
- `verify`: never INVALID in any condition. If it is INVALID in A′ too, the problem is not this plugin.
- Perceived: in the same lobby, ask yourself "does the selection feel instant?" and "did playback skip?" Write it down per match **before** reading the numbers.
- Frame time p99 and max: no worse than A′ by more than about 1 ms (plugin overhead).

## 5. Offline tests already run (analysis environment)

`tests/LogicTests` (output in `verify/logic_tests_output.txt`):
- 31 unit tests: percentiles, jitter estimator (tick recovery, drift, reset), predictor (order, removal, FIFO confirm, expiry, overflow, redundant main selection), controller (warmup, rate-limited release, immediate attack, hold, recovery, fallback, transition count under noise). All pass.
- Toy playout model comparing Native / Legacy / Adaptive / Adaptive+ceiling / Adaptive P95. **The model of the game's controller is a guess built from field names**, so treat its numbers as qualitative only.
- Micro-benchmark: about 51 µs per controller update, 4 updates per second.

To rerun: `cd tests/LogicTests && dotnet run -c Release`.
