# Dow4Fix 3.2.4 — technical handoff (for Astra and ChatGPT)

Date: 2026-12-13. Author: Claude. Read this together with `CHANGELOG.md`, `docs/FINDINGS.md`, `docs/DEEPTRACE.md`,
`docs/MOVEONPRESS.md` and `docs/RESEARCH-LOG.md` in the source package.

## 1. Goal and hard constraints

Goal: the lowest achievable click-to-movement latency with few spikes, smooth play and fast recovery in large,
chaotic multiplayer battles. No single metric is optimised at the expense of the others.

Hard constraints (from the user, unchanged):
- Do not manipulate authoritative simulation outcomes, bypass anti-cheat, fabricate commands, reveal hidden
  information, or add gameplay advantages beyond correcting responsiveness problems.
- Do not invent classes, methods, fields, signatures, offsets or game functionality.
- Do not claim compilation or runtime testing that did not happen.
- Do not modify game files, publish anything, manipulate network packets or alter authoritative simulation rules.
- Do not intentionally degrade connections during public matches. No ping faking, no forced server region.
- Keep the original working plugin (Instant Selection 1.0) and every previous build available for rollback.

## 2. Game version

The game build in use is 1.0.7+7087.119646 (branch `2026_12_delivery_patch1`), which is Patch 1 of December 10, 2026.
Patch 1 says it "improved input and unit selection systems to reduce input delay"; every measurement since
3.0.1 (including the 3.2.0 online results) was taken on this build. No newer game update was found as of December 13.

## 3. Status of builds

| Build | Content | Tested in game? |
| --- | --- | --- |
| 3.2.0 | Move on press | Yes: offline skirmish and one online match (US Central), no errors |
| 3.2.1 | Queued orders left to the game | No |
| 3.2.2 | Pipeline probe (order input phase, send wait, voice timing, per-frame `F` rows, display settings) | No |
| 3.2.3 | Astra's research probe merged; Move on press queue-state fail-safe | No |
| **3.2.4** | 3.2.3 + optional `[Display] MaxQueuedFrames` (off) + graphics API in the display log | No |

3.2.1–3.2.4 compile with 0 errors and 0 warnings against the 1.0.7 interop, pass the offline tests (108 in 3.2.4), and
all game references verify against the 1.0.7 metadata. None of them has run in the game yet. With default settings,
3.2.4 behaves exactly like 3.2.3.

## 4. What is measured so far (real data)

- 3.1.0, US East: click to execution median about 205 ms; about 84 ms of it was the button hold (moves are sent on
  release), about 82 ms network, about 41 ms playback buffer.
- 3.2.0, US Central, 759 orders: 125 ms median for orders sent on press vs 206 ms for orders sent on release in the
  same match. 523 orders were sent on press; 236 were corrective second orders (mouse moved more than 8 px).
- Latency rises with late server updates, not with PC load. Real matches showed 0 buffer dry-outs and about 1% slowed
  frames.
- A recurring late-update window repeats every 1,000 server ticks (62.5 s): 19/19 cycles in one match, 13/13 in another.
  Whether its cause is the server or the client is still open. The 3.2.2+ `F` rows can decide it.
- Simulators (ReplayLab, PhaseLab, the toy model) are uncalibrated: ReplayLab models about 90 ms wait where 60 ms was
  measured. Do not use them to justify gameplay changes on their own.

## 5. What 3.2.4 adds, and why

`[Display] MaxQueuedFrames` (default 0 = off) sets Unity's `QualitySettings.maxQueuedFrames`. If the game queues
2 or more frames, a value of 1 can remove up to one frame of display delay (about 17–33 ms at 30–60 FPS). It may lower
FPS on a weak PC. It is a client display setting only: no simulation, network or file change.

- The game's own value and the graphics API are logged at the first battle frame. The effect of the setting depends on
  the graphics API; the value read back after setting it is logged too.
- Checked at most once per second. The plugin stops after 5 resets by the game, or at once if the driver does not accept
  the value.
- Decision logic is in `Display/FrameQueueRules.cs` (unit tested). Unity calls are in `Display/FrameQueue.cs`.

Expected effect: none with the default. With 1, possibly a slightly snappier screen at some FPS cost. It is not tested;
whether it helps depends on the game's current value, which the first 3.2.4 log will show.

## 6. Ideas investigated and NOT built in 3.2.4

- **Sending orders earlier than the game's send cycle.** The outbox (`KingArt.Networking.DispatchDurationMeasuringOutbox`)
  keeps a `ConcurrentQueue` of pending commands (`_pendingCommands`), moves them with `DistributePendingCommands()`, and
  hands them out through `DueCommands(float dt)`. Each `Entry` has `SendCount`, `NextDue` and `Ticks`, which suggests
  timed resending. IL2CPP interop has no method bodies, so what `Client.SendMessages(float dt)` does internally is
  unknown. Calling it, or the outbox, at another time could change resend timing or network behaviour. Not built:
  first the 3.2.3 columns `firstCycleMs`, `dispatchCallbackMs` and `outboxReportedMs` must show how much time is lost
  there.
- **Buffer changes.** The real matches had no buffer dry-outs, and the simulators are uncalibrated. No new buffer logic.
- **Telemetry disk writes on the main thread.** The optional per-second CSV (`[Diagnostics] CsvEnabled`, off by default)
  writes on the game thread. The trace files already use a background thread. Not worth changing while it is off by default.

## 7. Questions the next session answers, and pre-registered decisions

| Question | Data | Decision rule |
| --- | --- | --- |
| How long do orders wait on this PC before the game sends them? | `firstCycleMs`, `dispatchCallbackMs`, `outboxReportedMs`, `sendWaitMs` | Median above 30 ms: design an early-send option for review (no code until the send path is understood). Below 15 ms: drop the idea. |
| Do other order types (attack, abilities) also wait for the button release? | `pipeline{orderInputPhase[...]}` | A frequent type sent on release with a measurable hold: consider extending Move on press to it, with the same safety rules. |
| Is the 62.5 s late-update window caused by the client or the server? | `F` rows (frame times, playback speed) against `A` rows and `recurringRiskBefore` | Client frames normal while arrivals are late: server or relay; prepare a KING Art bug report with the evidence. Client stalls first: investigate local cause. |
| How many frames are queued ahead? | `[pipeline] display settings` and `[display]` lines | Game value 2 or more: try `MaxQueuedFrames = 1` in a skirmish and compare frame times in the `F` rows. Already 1: drop the idea. |
| How long after the order does the voice reply play? | Pipeline voice timing | Large lag after execution: look at whether it is purely audio. |

## 8. How to evaluate an alternative implementation (Astra or ChatGPT)

An alternative replaces an existing piece only if it shows, on the same recorded data or in a side-by-side game test:
lower median or p95 click-to-execution, or fewer or shorter spikes, without worse results in the others; no extra
desync, stall or disconnect risk; uses only game members verified in the 1.0.7 metadata; can be switched off
independently; passes the offline tests. Novelty alone is not a reason to switch; age alone is not a reason to keep.

## 9. Build and verification

```
dotnet build src/Dow4Fix.Responsive -c Release -p:UseStubs=true -p:StubDir=<stubs> -p:GameInteropDir=<BepInEx/interop>
dotnet run -c Release --project tests/Dow4Fix.Responsive.LogicTests
ILDUMP=<ildump.dll> GAMEDIR=<BepInEx/interop> python3 -I tools/check_refs.py <built dll> <Instant Selection 1.0 dll>
```

Results for 3.2.4 here: build 0 errors, 0 warnings; 108 tests passed, 0 failed; all game references verified except the
7 BepInEx/system references that cannot be checked offline (same as every build). Not run in the game.
