# DeepTrace (Responsive 3.1)

DeepTrace records the full timeline of every move order, and every network frame, so that the remaining delay can be
measured stage by stage and buffer strategies can be tested offline against real matches. It is read-only: it changes
nothing in the game.

## Files

DeepTrace writes two files per match to `BepInEx\Dow4Fix\traces\`. They contain only times, tick numbers, unit counts and
positions: no names, no player IDs, nothing about other players.

**`orders_<date>_<time>.csv`**: one row per move order you give.

| Column | Meaning |
|---|---|
| `outcome` | `started` (unit began moving), `redirect` (unit was already moving), `noStart`, `ambiguous`, `neverExecuted`, `emptySelection`, `matchEnd` |
| `pressMs`, `releaseMs`, `issueMs`, `arriveMs`, `execMs`, `stateMs`, `markerMs` | times in ms since the first record of the match: right-button press, release, the order sent by your client, the server frame carrying it arriving back, execution in the simulation, the first "moving" state for one of its units, the game showing its move marker |
| `press_to_issue` … `issue_to_marker` | the same, as stage durations |
| `queued`, `targetEntity`, `posX`, `posY`, `prevState` | shift-queued order; order onto an entity; target position; the unit's state before it moved (0 standing, 1 cover, 2 shoving, 3 moving, 4 charging, 5 retreating) |
| `appliedTargetMs`, `shadowTargetMs`, `queuedFramesAtIssue` | the buffer target in force, what the shadow controller would have used, and how many frames were waiting |

**`ticks_<date>_<time>.csv`**: one row per server frame arrival (`kind = A`), 16 per second. Columns:
- `remainingFrames`: frames waiting before this one arrived.
- `delayMs`: current playout delay, `ReferenceTime − PlaybackTime`.
- `speed`, `sinceMs`, `targetMs`, `minDelayMs`.
- `minRemainSinceAdj`: the game's lowest buffer level since its last adjustment. 0 means the buffer ran dry.
- `framesSinceAdj`, `ourMoves`, `shadowTargetMs`.

## Live summary additions

The once-a-minute summary in `LogOutput.log` has three new blocks:
- **`starve{emptyAtArrival dryEpisodes minRemain}`:** starvation measured from the Store hook. This works without the playback monitor.
- **`shadow{state floorMs[avg/min/max]}`:** what the jitter-adaptive controller would set.
- **`trace{orders ticks rmbPress/Release marker[...] instantMarker[...]}`:** counts. `instantMarker` shows `off`, `verifying` or `active`.

## Analysis

```
python tools/replaylab.py ticks_<...>.csv orders_<...>.csv
```

It prints three sections:
- **LIVE:** the delay the game actually used, plus starvation.
- **REPLAY:** each buffer strategy's average added wait and its stalls per minute, on this match's real arrival times.
- **ORDERS:** stage percentiles, whether orders fire on button press or release (and how long the button is held), and what slow starts have in common.

The replay uses a model. The "game-like" rows only approximate the game's hidden adjustment algorithm, so compare
strategies with each other and with the LIVE numbers, not as exact predictions.

## Settings

| Section, key | Default | What it does |
|---|---|---|
| `[Trace] Enabled` | `true` | orders file + starvation measurement |
| `[Trace] Ticks` | `true` | ticks file (about 1 MB per 20 minutes) |
| `[Hooks] InstallInputProbe` | `true` | right-button timestamps |
| `[Hooks] InstallMarkerProbe` | `true` | marker timestamps |
| `[PlaybackBuffer] Shadow` | `true` | run the adaptive controller without applying it |
| `[Marker] InstantMarker` | `false` | cosmetic early marker (experimental) |
| `[PlaybackBuffer] Mode = Adaptive` | (Legacy) | apply the adaptive controller. Only after the shadow and replay results support it |


## 3.2.2 pipeline probe (read-only)
| Measures | Game code (1.0.7) | Where |
|---|---|---|
| Was each order type sent on a press or a release? | command handler `Request` (existing hook) + Unity Input System `wasPressedThisFrame` / `wasReleasedThisFrame` | summary `orderInputPhase[...]` |
| Wait on this PC before sending | `KingArt.Networking.Client.SendMessages(float)`, `Client.OutboxOnDispatch(ICommand, int ms)` | summary `sendCycle[...]`, `outbox[...]`; orders `sendWaitMs` |
| Voice reply timing | `KingArt.Audio.ShoutDatabase.RequestMoveOrderShout`, `RequestAttackOrderShout` | summary `voice[...]` |
| Playback speed every frame | `AdaptiveVariableDelayPlaybackPolicy.PlaybackSpeed` (read) | ticks `F` rows (`sinceStoreMs` = frame time); summary `playback[...]` |
| Display settings | `QualitySettings.vSyncCount`, `maxQueuedFrames`, `Application.targetFrameRate`, `Screen.fullScreenMode` | log line `[pipeline] display settings` |

`F` rows share the ticks header: `kind=F`, `tick=-1`, `sinceStoreMs` holds the rendered frame time. Tools that read
only `A` rows (ReplayLab's replay, PhaseLab) ignore them.


## 3.2.3 research probe (Astra, read-only)
| Column | Meaning |
|---|---|
| `requestPath` | `remote` (online) or `local` (offline) command handler |
| `execMatch` | how execution was paired with the request: `id` or `fifo` |
| `previousMoveSamePressSelection` | on a press/release order pair, `1` = same selected units, `0` = different |
| `firstCycleMs` | request → first game send cycle observed (`Client.SendMessages`), including cycles that began before registration |
| `dispatchCallbackMs` | request → the game's outbox callback (`Client.OutboxOnDispatch`) |
| `outboxReportedMs` | the game's own reported outbox time (`ms` argument) |
| `dispatchStatus` | `observed`, `missing`, `ambiguousDispatch`, `ambiguousId`, `noRequest`, `operatorMismatch`, `unverifiedTime`, `offline` |
| ticks `recurringRiskBefore` | `1` = this arrival lies in the predicted ~62.5 s late-update window (uses only earlier arrivals) |

None of these timestamps is the moment bytes leave the PC, and none shows when a unit first moves on screen.

## 3.2.5 additions

- `S` rows in ticks_*.csv: `kind=S`, `ms` = when the summary started, `delayMs` = how long it took in milliseconds. Other columns empty.
- Pipeline summary `lock[...]`: `netWaits` = times the game's send-cycle or outbox callback found the plugin's lock taken;
  `waitMs total/max` = how long they waited; `summaryHoldMs last/max` = how long earlier summaries held the lock. Reset per match.
- Summary line `cost{...}`: `prevSummaryMs` / `maxSummaryMs` = main-thread time of the previous / slowest summary; `managedHeapMB`.
- Analyse with `python3 tools/capture_report.py ticks_*.csv orders_*.csv LogOutput.log`.
