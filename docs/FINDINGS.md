# Findings

These results were measured with Dow4Fix Responsive 3.0.1 and RegionInfo 1.0.0, on Dawn of War IV 1.0.7, from Indiana (USA), between December 10 and 11, 2026. All times are medians unless marked otherwise.

## How an order travels

```
click -> your client -> game server -> every client -> playback buffer -> next 16 Hz tick executes it -> unit starts moving
         (RemoteCommandHandler.Request)                  (AdaptiveVariableDelayPlaybackPolicy)  (MoveCommandExecutor.Execute)
```

**How the measurements were taken:**
- **Click:** taken when the command handler's `Request(ICommand)` is called. Offline that's `LocalCommandHandler`; online it's `RemoteCommandHandler`.
- **Execution:** taken in `MoveCommandExecutor.Execute` for the local player's commands.
- **Pairing:** each execution is matched to its click by the command's `RequestId`. Every order in every match paired exactly; no fallback matching was needed.
- **"Unit started moving":** inferred from the first `UnitMovementStateChangeMessage` for a unit in the order's frozen selection. It is a heuristic, so its outliers (see below) are less certain than the execution times.

## Offline baseline (skirmish)

| | Median |
|---|---|
| Click → executed (unit standing) | 34 ms |
| Click → executed (redirect of a moving unit) | 22 ms |
| Executed → unit moving | 57 ms |
| **Click → unit moving** | **91 ms** |

This is the engine's floor: waiting for the next tick, then the unit's own start-up of about one more tick.

## Online: the game's buffer vs the tuned buffer

| Match | Buffer | Server | Ping | Buffer occupancy | Click → exec (standing / redirect) |
|---|---|---|---|---|---|
| Dec 10 15:01, 1v1 | native | europe-west1 | 109 | 2.32 ticks | 248 / 230 |
| Dec 11 10:08, 3v3 | native | europe-west1 | 108 | 2.34 ticks | 246 / 234 |
| Dec 11 11:46, 3v3 | native | europe-west1 | 108 | 2.33 ticks | 241 / 243 |
| Dec 11 12:21, 3v3 | **tuned** | europe-west1 | 108 | 1.60 ticks | **199 / 197** |
| Dec 11 11:30, 4v2 | native | us-east4 | 34 | 2.43 ticks | 169 / 177 |
| Dec 10 15:12, 1v1 | **tuned** | us-east4 | 35 | 1.59 ticks | **119 / 114** |
| Dec 11 09:14, 3v3 | **tuned** | us-central1 | 25 | 1.58 ticks | **113 / 105** |
| Dec 11 09:56, 1v1 | native | asia-east2 | 193 | 2.40 ticks | 323 / 315 |
| Dec 10 22:26, 3v3 | **tuned** | asia-east2 | 198 | 1.70 ticks | **298 / 295** |

Ping is the median in ms, from the game's own `multiplayer_performance` telemetry in `Player.log`. Occupancy is the median of the game's `AvgRemainingTicks`. The tick is 62.5 ms.

**What this shows:**
- **The measurement repeats.** The same server gave the same result across three separate native matches (241–248 ms).
- **Buffer occupancy doesn't depend on ping.** It stays at 2.3–2.45 ticks native and 1.6–1.7 ticks tuned.
- **The tuned buffer saves about 0.7–0.85 ticks, about 45–55 ms on every order.** Same-server pairs: Belgium 3v3, −42 / −46 ms; US East, −51 / −63 ms. The US East native sample was a short 3-minute match.
- **Delay ≈ ping + buffer occupancy − about 15 ms,** in every match.
- **There were zero tick gaps (missing tick numbers) and zero resync flags** (the game's `IsSynchronizing`) in any match, for either setting, and the player saw no stutter.
  **Correction:** the plugin's buffer-starvation, stall and catch-up counters were also reported as 0, but they are computed only by the playback-monitor hook (`PlaybackBuffer.UpdateRemote`), which was off in all of these matches. Those zeros were not measurements. 3.1 measures starvation from the proven Store hook (see [DEEPTRACE.md](DEEPTRACE.md)).

## Server region selection

- **Your client pings every region** over UDP (`PingWorker`), then reports the results when the lobby server asks (`LobbyClient.OnClientPingMapRequested`).
- **The lobby server picks the region** when the match is launched and announces it (`GameStartParameters.ServerRegion`).
- **Players can't choose.** The lobby-creation request has no region field.
- **Hosting doesn't decide the region.** Of five self-hosted matches, three went to US servers, one to Asia (a 1v1) and one to Europe (a 3v3). In one recorded case the host's pings were US-C 25 / US-E 35 / EU 108 ms, and the server chose europe-west1.
- **The lobby browser has a `Ping` column and field that are never filled** (0 calls observed).
- **If every region's ping times out** ("Exception when trying to ping region"), matches can fail right at the start. On Dec 10 this was a local network fault, cleared by restarting the router and PC. RegionInfo shows a red warning when this happens.

## Known limits

- **Unexplained 1–3 s gaps between execution and movement.** They happen with both buffer settings, after an order has already executed on time. Either the unit is slow to start (cover, an animation, pathing) or the heuristic picked the wrong order. Network and buffer are not involved.
- **Matches were not fully controlled.** Players, maps, match length and jitter varied. The conclusions rest on repeated same-server pairs.
- **A smaller buffer than the tuned setting was not tested live.** 3.1 records real arrival traces so that smaller and adaptive buffers can be judged offline first.
