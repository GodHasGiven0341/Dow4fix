> **Note:** this is the original technical analysis written for version 2.0 (game 1.0.6). The playback-buffer and
> lockstep sections still apply. The selection sections are historical: game 1.0.7 added its own instant client-side
> selection, so Dow4Fix no longer predicts selection. For the 3.x measurements see [FINDINGS.md](FINDINGS.md).

# Dow4Fix Responsive 2.0: Technical analysis

Evidence tags used throughout:

- **[V]** Verified: read directly from assembly metadata or IL in the supplied files.
- **[1.0]** Taken from the working Instant Selection 1.0 plugin (its IL, member references or config text). It is evidence that something worked in your game, not proof of how the game works.
- **[I]** Inferred from names, structure or behaviour. Plausible, not proven.
- **[U]** Unknown. Needs runtime data or files that were not supplied.

---

## 0. What was inspected and what it can and cannot tell us

| File | What it is | Contains game logic? |
|---|---|---|
| Dow4Fix.InstantSelection.dll | Real managed plugin (.NET 6, 19 KB) | Yes. It was fully disassembled; see `verify/plugin_1.0_disassembly.txt`. |
| KingArt.CommandStream.Public.dll | Il2CppInterop-generated wrapper assembly | **No.** Every method body is a trampoline: `il2cpp_runtime_invoke(NativeMethodInfoPtr_…)` [V]. |
| KingArt.BattleLib.Public.dll | Il2CppInterop wrapper | No (same pattern) |
| Assembly-CSharp.dll | Il2CppInterop wrapper | No (same pattern) |

The wrapper assemblies give exact type names, method signatures, parameter names, field names, enum values and caller counts (`CallerCountAttribute`). They **do not** contain the algorithms. In particular, the native playback-buffer algorithm (`AdaptiveVariableDelayPlaybackPolicy.AdjustPlaybackDelay`, `CalculatePlaybackSpeed`) is not visible. Everything this document says about how it behaves is **[I]**.

Not supplied: `LogOutput(3).log` (named in the brief but not attached). The log numbers in the brief were used as given.

Tooling note: NuGet and GitHub were blocked in the analysis environment, so ILSpy could not be used. A small metadata dumper and IL disassembler was written on `System.Reflection.Metadata` (`tools/ildump`).

---

## 1. Audit of Instant Selection 1.0 (reconstructed from IL)

### 1.1 Patches

| Target [V] | Kind | What 1.0 does |
|---|---|---|
| `Battle.RequestSelect(mode, entityIds, …)` | prefix | Records `{mode, ids[], timestamp}` in a pending list. |
| `SelectionManager.HandleSelectionChanged(obj)` | prefix | If `msg.OperatorId == Game.LocalPlayerId`, finds the **first pending command with the same `SelectMode`**. Earlier entries are counted as "skipped" and removed together with the match. |
| `SelectionManager.UpdateSelection()` | prefix/postfix | Expires pending commands older than `PendingTimeoutMs`. Sets an "in UpdateSelection" flag. Prints the 60 s summary. |
| `BattleView.GetSelectionActor(operatorId)` | postfix | While the flag is set and commands are pending, replaces the result with a fake `SelectionActor`: the real selection with the pending commands applied on top. |
| `UnitAttackMoveInputMode.HandleSelectionChanged(obj)` | prefix | Skips the game handler when the message has an empty selection but a pending add exists, so attack-move is not cancelled. |
| `SelectedEntityContextMenuViewModel.UpdateInfo` | postfix | Forces a command-panel refresh when the shown main selection changed. |
| `AdaptiveVariableDelayPlaybackPolicy.Store(frame)` | prefix | On every stored frame, writes `_minDelay`, `_delayReducePeriod` and `_delayReduceThreshold` if they differ from the config. Also lowers `_targetDelay` to the new minimum. |
| `AdaptiveVariableDelayPlaybackPolicy.AdjustPlaybackDelay()` | postfix | If `_targetDelay > MaxDelay`, sets it to `MaxDelay` and counts one "cap". |

### 1.2 Findings

1. **The buffer cap fights the game's own controller.** `AdjustPlaybackDelay` is the game's decision point (one native caller [V]). 1.0 lets it decide, then overrides the decision. With `MinDelay=0.05` and `MaxDelay=0.1`, the permitted range is 50 ms wide. Your log shows 10,369 overrides in 47 minutes (about 3.7 per second, peaking at 446 per minute). Each override means the game wanted more buffer than 100 ms and was refused. **[I]** If arrival jitter exceeds the capped buffer, playback runs dry (a pause), frames pile up, and the speed controller (`_maxSpeedBonus`, `CalculatePlaybackSpeed` [V names]) plays faster to catch up. That is exactly the "skipping / accelerated catch-up" you describe. The cap counter counts calls, not distinct events, as you suspected: one disturbance produces many consecutive caps.
2. **Matching uses select mode only.** The entity IDs in the message are never compared. FIFO by mode worked in your log (2563 of 2567 applied, 0 skipped). However, any simulation-originated selection message of the same mode would confirm the wrong pending command. One example is a `RemoveEntity` caused by a unit dying.
3. **Prediction is not restricted to your operator.** `GetSelectionActor(operatorId)` is overridden for any `operatorId` during `UpdateSelection` [V: the postfix never reads `operatorId`]. If `UpdateSelection` queries a co-op partner's actor (SelectionManager has `_coopSelectedEntities`, `ClearCoopSelection` [V]), the partner's selection display would show your prediction **[I]**.
4. **No lifecycle reset.** The pending list and fake actor survive match end. A stale prediction can only leak through the timeout.
5. **No unit-death handling.** A unit that dies while its add-selection is pending is shown selected until confirmation or expiry.
6. **Not thread-safe counters.** The thread that calls `Store` and `AdjustPlaybackDelay` is not established **[U]**. The simulation runs on its own thread (`SimulationThreadRunner` [V]). The counters are plain static ints.
7. **The `RequestSelect` signature changed.** The current game has a third parameter, `BattleSlotId battleSlotId` [V]. 1.0 still binds because Harmony matches parameters by name, but it ignores the slot.
8. **Positive points worth keeping:** per-feature exception isolation, separate failure of the buffer code, and an exact, verifiable select-mode model (`AddEntities=0, RemoveEntity=1, Clear=2, SetMainSelection=3` [V, constants read from metadata]).

**Independence:** the selection predictor and the buffer patches share no state in 1.0 except the summary line. They can be improved and tested separately, and the 2.0 config keeps them separate.

---

## 2. Input-to-execution pipeline map

```
 1  Physical input
 2  Unity input (Unity.InputSystem 1.18 referenced by Assembly-CSharp [V])
 3  Input modes  (Dow4.Input.InputModes.Standalone: not supplied [U])
      └─ SelectionManager.SelectHovered / SelectEntity / SelectGroup / SelectAll / SetMainSelection ... [V]
 4  Local selection bookkeeping (UI side): SelectionManager._entitiesToSelect, _currentlySelectedEntities,
      _requestedMainSelection, _mainSelectionChanged [V fields]
 5  Battle.RequestSelect(SelectMode mode, List<int> entityIds, BattleSlotId battleSlotId) [V]
 6  SelectCommand(mode, entityIds, battleSlotId) : CommandStream.AbstractCommand [V]
 7  CommandStreamWriter / NetMessageCommandWriter → Lidgren (KingArt.Lidgren.Network.Public) [V types]
 8  Server (KingArt.BasisServer.Public referenced [V]; logic [U]). Collects commands into tick frames.
      Frames carry TickCommand(tick, checksumTick, checksum) [V]: deterministic lockstep with server relay [I]
 9  NetMessageCommandReader → PlaybackBuffer.Feed(source) [V]
10  PlaybackBuffer.UpdateRemote(deltaTime) per client frame [V] (UpdateLocal offline, UpdateReplay replays)
      └─ IPlaybackPolicy.Store(frame) / Retrieve() / Update(dt) [V]
         AdaptiveVariableDelayPlaybackPolicy: _targetDelay, _minDelay, _delayReducePeriod,
         _delayReduceThreshold, _minRemainingSinceDelayAdjustment, _maxSpeedBonus, _playbackSpeed [V fields]
         AdjustPlaybackDelay() and CalculatePlaybackSpeed(targetDelay): logic [U]
11  SimulationThreadRunner: dedicated thread, AutoResetEvent _tickRequested/_processDone [V]
      └─ ICommandReceiver.ProcessCommand → SelectCommandExecutor.Execute(SelectCommand) [V]
         → SelectAction(operatorId, mode, entityIds, battleSlotId).Execute() [V] → OperatorSelection [V]
12  Checksum verification: ICommandReceiver.StatusProvider.IsValid / LastInvalidTick / StatusMessage [V]
13  Sim→view messaging: RelayMessage<SelectionChangeMessage{BattleSlotId, SelectedEntities, SelectionMode, OperatorId}> [V]
      └─ SelectionManager.HandleSelectionChanged [V]
14  SelectionManager.UpdateSelection → BattleView.GetSelectionActor(operatorId) [V, 1.0]
      → UpdateVisualization(entityId, SelectionState), SelectionCircleManager [V]
15  HUD: SelectedEntityContextMenuViewModel.UpdateInfo polls; ActionGrid.OnSelectionChanged(mode) [V]
```

**Key conclusion [V]: selection is a simulation command.** "Server-side selection", as the developer described it, is consistent with the metadata: a click becomes a `SelectCommand` that travels the whole lockstep path (stages 5–13) before the UI sees it.

---

## 3. Latency sources

| Source | Status | Evidence / reasoning |
|---|---|---|
| Selection round trip through the lockstep pipeline | **Confirmed structure [V]** | Stages 5–13 above. |
| Playback buffer delay (≥150 ms by default; grows without bound; shrinks only after 3 s of more than 0.1 s spare) | **Confirmed parameters [1.0 config text]**, behaviour [I] | Defaults are documented in the 1.0 config. 2.0 logs the live values per match. |
| Main selection needs a second round trip | **Likely [I, 1.0]** | 1.0 notes the game resends `SetMainSelection` every frame while waiting. `_requestedMainSelection`/`_mainSelectionChanged` fields [V]. 2.0 counts redundant resends (`redundantSetMain`). |
| Server tick quantization | **Likely [I]** | Commands wait for the next server tick. Tick length is not exposed; 2.0 measures it (`tickMs`). |
| Network jitter / server frame pacing (worse in 3v3) | **Suspected [I]** | More players means more commands per frame, larger frames and more chances of one late frame. 2.0 measures jitter percentiles. |
| Simulation load (late game) | **Suspected [I]** | The simulation thread can fall behind; 2.0 separates "frames queued but tick not advancing" (simStalls) from "nothing queued" (netStarvations). |
| Unity main-thread stalls / IL2CPP GC | **Unknown [U]** | 2.0 measures frame interval percentiles. Managed GC counts cover only the BepInEx side, not the IL2CPP (Boehm) GC. |
| Ordinary RTT | **Small** | About 16 ms ping. Cannot explain 350–1000 ms on its own. |

Rough budget **[I]**: 2 × (tick wait + buffer delay + one simulation step) + 2 × RTT. With a 150–400 ms buffer that had grown after spikes, the selection plus the main-selection round trip lands in the 350–1000 ms range you observed.

**What can be safely optimized locally:** the display of your own pending selection (stages 13–15), and the *inputs* to the playback buffer (presentation timing). The lockstep simulation is deterministic over command frames, so playback timing changes when commands are *shown*, not what the simulation computes **[I]**. A buffer change should therefore cause pauses or catch-up, never a true desync. 2.0 checks this claim at runtime with the game's own checksum status.

---

## 4. Architecture options compared

### Playback buffer

| Option | Stability | Overhead | Observability | Engine compatibility | Verdict |
|---|---|---|---|---|---|
| A. 1.0: fixed floor and hard cap | Poor under jitter (toy model: 77–285 stalls per 10 min) | Trivial | Counts calls only | Fights the native controller | Replace |
| B. Native only | Good | None | — | Perfect | Keep as fallback and baseline |
| C. Replace the native controller (write `_targetDelay` every frame or skip native) | Unknown | Low | Needs native semantics we cannot see | High risk: two controllers on one variable, or blind replacement | Rejected |
| D. PID on buffer occupancy | Risky | Low | Occupancy only partly observable | Stacks a fast loop on the native fast loop → interaction or oscillation | Rejected |
| **E. Supervisory outer loop (chosen)** | Good (toy model: native-like stalls with much lower steady-state delay) | About 0.2 ms per second, measured offline (51 µs per update at 4 Hz) | Full: jitter, tick, floor, native vs applied target, stalls | The native controller keeps frame-to-frame control; only its inputs change | **Implemented** |

E is the standard way to stack controllers safely: time-scale separation. The inner native loop reacts per frame. The outer loop moves only its floor and shrink rules, on a time scale of seconds, with asymmetric attack and release plus hysteresis. The outer loop's output is rate-limited, so it cannot oscillate faster than `ReleaseMsPerSecond` allows.

### Selection prediction

| Option | Feasible? | Notes |
|---|---|---|
| FIFO by mode (1.0) | Yes | Empirically about 99.8% applied. Kept. |
| Sequence-number reconciliation | **No** | `SelectCommand` and `SelectionChangeMessage` carry no sequence or command id [V]. Adding one would mean changing what is sent: rejected. |
| Exact entity-ID matching | **Not yet** | Whether `SelectionChangeMessage.SelectedEntities` holds the delta or the resulting selection is **[U]**. 2.0 measures it (`msgIdsEqualCmd=x/y`). If the delta is confirmed, strict matching is a small change. |
| Operator filter, death invalidation, lifecycle reset, adaptive expiry | Yes | Implemented. |

---

## 5. What 2.0 implements (all verified signatures)

**Selection**
- Only the local operator's `GetSelectionActor` result is replaced; co-op partners are untouched.
- A pending add for an entity that is removed (`SelectionManager.HandleEntityRemovedMessage` [V]) is never shown.
- State is reset on `SelectionManager.CleanUp` and `OnMultiplayerMatchEnded` [V].
- If the prediction equals the real state, the game's own object is returned.
- Expiry is adaptive: 4 × P99 confirmation time, bounded to 2000..`PendingTimeoutMs`.
- Measured, not suppressed: redundant `SetMainSelection` resends.
- At most 64 pending commands.

**Buffer**: three modes:
- `Native`: measures, never writes.
- `Legacy`: 1.0 reproduced exactly, for A/B testing.
- `Adaptive`:
  - Warmup: 15 s and 96 frames under native settings.
  - Floor = P99 (or P95) arrival lateness + 15 ms + one client frame (P95, ≤50 ms), clamped to [40, 300] ms.
  - The floor rises immediately and falls at ≤10 ms/s after an 8 s hold, with 5 ms hysteresis.
  - Starvation adds 20 ms and starts 15 s of Recovery (no ceiling, native reduce period).
  - A simulation stall starts 10 s of HighLoad.
  - Falls back to native for the rest of the match after 8 starvations within 60 s, more than 20 state changes within 60 s, an exception, or an invalid checksum status.
- The optional ceiling is off by default.

**Jitter estimation**:
- A least-squares fit of arrival time against tick number over the last 512 frames. This gives the tick length and absorbs clock offset and drift.
- The residual percentiles are the jitter.
- The unit test recovers a 62.5 ms tick to within 0.5 ms, with 20 ppm drift and 30 ms uniform jitter.

**Stall classification** (per client frame):
- If the tick doesn't advance for more than max(120 ms, 2.5 ticks), a stall is counted.
- If `RemainingFramesCount == 0` at that moment, it's network starvation.
- If frames are still queued, it's a simulation or client stall.

**Desync detection**: `ICommandReceiver.StatusProvider.IsValid` is checked once per second. This is the game's own checksum verification, so it separates a real desync from a playback stall.

---

## 6. Known limitations and open questions

1. **Native buffer algorithm [U].** Behaviour is inferred from field names. If `_minDelay` does not act as a floor in the native code, Adaptive's floor writes do less than intended; the postfix still raises `_targetDelay` to the floor.
2. **Thread that calls `Store` / `AdjustPlaybackDelay` [U].** The code is written to be safe either way: locks around shared estimator and controller output.
3. **`SelectionChangeMessage.SelectedEntities` semantics [U].** Measured by `msgIdsEqualCmd`.
4. **`LocalPlayerId` vs operator id.** 1.0's successful confirmations show that they are equal in your matches. In co-op slots this is **[U]**. If `predictedFrames` stays 0 while `sent` > 0, they differ.
5. **Game pauses count as stalls.** A multiplayer pause with nothing queued is counted as starvation. One pause adds one 20 ms floor step; it does not trigger fallback.
6. **BepInEx API calls not cross-verified (5).** `ManualLogSource.LogInfo/LogWarning/LogError(object)`, the `BepInIncompatibility(string)` attribute, and `ConfigEntry<string>.Value`. These are standard BepInEx 6 API, but 1.0 did not use them, so they were not checked against your build. Building from source on your PC checks them at compile time.
7. **The DLL targets netstandard2.1**, not net6.0. It runs on the .NET 6 runtime BepInEx uses. A net6.0 build from source is equivalent.
8. **No runtime test in the game was possible here.** Nothing in this package has run inside Dawn of War IV yet.

## 7. Prioritized next steps

1. **Run a baseline session** (Mode=Native, CSV on) for one 1v1 and one 3v3. Send back the log and CSV. This turns most [I] items into measurements.
2. If `msgIdsEqualCmd` ≈ 100%, switch confirmation to strict entity matching (small change in `SelectionPredictor.OnConfirmed`).
3. Tune `CoverPercentile` / `SafetyMarginMs` from measured jitter. 95 halves the latency penalty under heavy jitter in the toy model, at the cost of more pauses.
4. Immediate move-marker and ability-targeting feedback: need `Dow4.Input.InputModes.Standalone.dll`, `Dow4.Battle.Interface.dll` and `KingArt.GameLib.Public.dll` to find where markers are spawned. Many RTS games already draw these locally; this must be checked before building anything.
5. Optional: tick-aware floor once `tickMs` is known.

## 8. Files that would close the remaining gaps

| File (from your game's `BepInEx/` folder) | Why |
|---|---|
| `LogOutput.log` from a session with this plugin | Real numbers for every [I] above |
| `core/BepInEx.Core.dll`, `core/BepInEx.Unity.IL2CPP.dll`, `core/0Harmony.dll`, `core/Il2CppInterop.Runtime.dll` | Verify the 5 unverified API calls and replace the stubs |
| `interop/Dow4.Selection.Standalone.dll`, `Dow4.Input.InputModes.Standalone.dll`, `KingArt.GameLib.Public.dll`, `KingArt.MessageStream.Public.dll`, `KingArt.Utils.Public.dll`, `Dow4.Battle.Interface.dll`, `KingArt.Networking.Public.dll` | Remove the remaining stubs; map input modes, markers and the networking layer |

Seeing the native buffer algorithm would require disassembling `GameAssembly.dll`. The game's EULA (Section 9) prohibits reverse engineering, decompiling and disassembling the game. That decision is yours; this package does not depend on it.
