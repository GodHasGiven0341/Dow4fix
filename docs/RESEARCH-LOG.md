# Research log

The working notes kept during development (Dec 8-11, 2026), including dead ends, mistakes and how each was found.
They were written as handoffs between two independent reviewers, so they refer to "the user", ChatGPT and package versions.
The current, cleaned-up results are in [FINDINGS.md](FINDINGS.md).

---

# Engineering handoff: Dow4Fix Responsive 3.0.1

For any reviewer, human or AI (the brief mentions a parallel ChatGPT investigation). Everything needed to challenge or extend this work without redoing the investigation. Evidence tags: [V] verified in metadata, [1.0] from the working 1.0 plugin, [I] inferred, [U] unknown.

## 1. Environment facts
- Game: Unity 6000.3.23f1, IL2CPP. BepInEx 6.0.0-be.793, .NET runtime 6.0.7, Harmony 2.10.2, Il2CppInterop 1.5.3 [1.0 references].
- The supplied game DLLs are **Il2CppInterop wrappers**: method bodies are `il2cpp_runtime_invoke` trampolines [V]. No game algorithms are available from them.
- Not supplied: `LogOutput(3).log`, BepInEx core DLLs, `Dow4.Selection.Standalone`, `Dow4.Input.InputModes.Standalone`, `KingArt.GameLib.Public`, `KingArt.MessageStream.Public`, `KingArt.Utils.Public`.

## 2. Verified signatures used (all [V] unless noted)

```
KingArt.BattleLib.Battle::RequestSelect(SelectMode mode, Il2CppSystem.Collections.Generic.List<int> entityIds, BattleSlotId battleSlotId)
KingArt.BattleLib.Control.Commands.SelectMode : AddEntities=0, RemoveEntity=1, Clear=2, SetMainSelection=3
KingArt.BattleLib.BattleView::GetSelectionActor(int operatorId) : SelectionActor
KingArt.BattleLib.Actors.SelectionActor : SelectedEntities {get;set;} (List<int>), MainSelection {get;set;}, .ctor(IntPtr)
KingArt.Events.SelectionChangeMessage : BattleSlotId, SelectedEntities, SelectionMode, OperatorId   (no sequence id)
KingArt.BattleLib.Messages.Public.RelayMessage`1 : RelayedMessage
KingArt.BattleLib.Messages.Public.EntityRemovedMessage : EntityId
KingArt.Selection.SelectionManager (Assembly-CSharp):
    HandleSelectionChanged(RelayMessage<SelectionChangeMessage> obj), UpdateSelection(),
    HandleEntityRemovedMessage(RelayMessage<EntityRemovedMessage> message), CleanUp() [virtual],
    OnMultiplayerMatchEnded(MultiplayerMatchEndedMessage message), _game : KingArt.GameLib.Game
KingArt.GameLib.Game::get_LocalPlayerId() : int                                         [1.0]
KingArt.Selection.ISelectionManager::get_MainSelection / get_MainEnemySelection          [1.0]
KingArt.UI.DataBindingItems.InGameHud.SelectedEntityContextMenuViewModel::UpdateInfo(UpdateInfo updateInfo) + members used by 1.0
KingArt.Input.InputModes.UnitAttackMoveInputMode::HandleSelectionChanged(RelayMessage<SelectionChangeMessage> obj)   [1.0]
KingArt.CommandStream.Playback.AdaptiveVariableDelayPlaybackPolicy:
    Store(Frame frame) [virtual], AdjustPlaybackDelay() [CallerCount 1], CalculatePlaybackSpeed(float targetDelay),
    .ctor(float initialPlayoutDelay, float maxSpeed, float delayReducePeriod, float delayReduceThreshold, Action<int,float> tickTimeProcessor),
    fields: _playbackSpeed, _timeSinceLastStore, _targetDelay, _minRemainingSinceDelayAdjustment, _framesSinceDelayAdjustment,
            _minDelay, _maxSpeedBonus, _delayReducePeriod, _delayReduceThreshold, _tickTimeProcessor
KingArt.CommandStream.Playback.PlaybackBuffer: UpdateRemote(float deltaTime), UpdateLocal(...), UpdateReplay(...),
    _receiver : ICommandReceiver, _policy : IPlaybackPolicy, _tick : int
KingArt.CommandStream.Playback.IPlaybackPolicy: RemainingFramesCount, PlaybackSpeed, FrameProgress, PlaybackTime
KingArt.CommandStream.Playback.Frame: Tick, Commands, Processed
KingArt.CommandStream.Control.ICommandReceiver: StatusProvider : IClientStateVerificationStatusProvider
IClientStateVerificationStatusProvider: IsValid, LastInvalidTick, StatusMessage, DeclaredStates, VerifiedStates
KingArt.CommandStream.Control.Commands.TickCommand(int tick, int checksumTick, ushort checksum)
KingArt.CommandStream.Playback.SimulationThreadRunner (dedicated simulation thread)
KingArt.CommandStream.Verification.ThreadSafety: SimulationThreadId, VisualizationThreadId, GetThreadType()
Il2CppInterop.Runtime.IL2CPP::Il2CppObjectBaseToPtr(Il2CppObjectBase)  (used by the game's own interop DLLs)
```

## 3. Architectural decisions and evidence

| Decision | Evidence |
|---|---|
| Do not override `_targetDelay` after native adjustment (1.0's cap) by default | 1.0 IL: the postfix clamps after every native call; the log shows 10,369 clamps in 47 min. Toy model: the cap produces 77–285 stalls per 10 min under jitter versus 1–31 for native. |
| Supervise the native controller (floor and shrink rules) rather than replace it | The native algorithm is not visible [U]. Time-scale separation avoids loop interaction. |
| Jitter = least-squares residuals of arrival time vs `Frame.Tick` | No tick-rate constant found [V search]. The fit absorbs offset and drift; the unit test recovers 62.5 ms within 0.5 ms. |
| Stall classification via `PlaybackBuffer._tick` progress plus `RemainingFramesCount` | Both verified getters. Semantics-independent (effect-based). |
| Desync detection via `StatusProvider.IsValid` | Verified API. Separates checksum desync from playback stalls. |
| FIFO-by-mode confirmation kept; entity semantics measured, not assumed | No sequence ids exist [V]. 1.0 FIFO matched 2563 of 2567. |
| Predict only for `operatorId == Game.LocalPlayerId` | 1.0 bug (co-op partner overwrite) [V: 1.0 postfix ignores operatorId]. |
| Each feature patched by its own `Harmony.CreateAndPatchAll(type, id)` | The same API 1.0 used [1.0]. A failed target only disables its feature. |
| netstandard2.1 build | No net6.0 targeting pack offline. The .NET 6 runtime implements netstandard2.1. |

## 4. Code map
- `src/Plugin.cs`: entry, conflict check, per-feature patching.
- `src/Settings.cs`: config binding and validation (27 settings).
- `src/Core/Features.cs`: per-feature kill switches; exception → feature off, logged once.
- `src/Core/RollingWindow.cs`, `Clock.cs`: allocation-free percentile window; monotonic clock.
- `src/Selection/SelectionPredictor.cs`: **pure logic**: pending list, FIFO confirm, expiry, removal invalidation, prediction.
- `src/Selection/SelectionPatches.cs`: Harmony glue, lifecycle reset, frame telemetry.
- `src/Selection/UiPatches.cs`: 1.0 panel refresh and attack-move fix, guarded.
- `src/Buffer/JitterEstimator.cs`, `BufferController.cs`: **pure logic**.
- `src/Buffer/BufferPatches.cs`: Store / AdjustPlaybackDelay / UpdateRemote glue, Legacy mode, restore path.
- `src/Diagnostics/Telemetry.cs`: summary line and CSV.
- `tests/LogicTests`: unit tests, toy playout model, micro-benchmark.
- `tools/ildump`: metadata dumper / IL disassembler. `verify/check_refs.py`: reference cross-check.

## 5. Compilation results
- `dotnet build -c Release -p:UseStubs=true`: **succeeded, 0 warnings, 0 errors** (netstandard2.1; C# 10).
- Stubs (compile-only, never shipped): BepInEx.Core, BepInEx.Unity.IL2CPP, 0Harmony, Il2CppInterop.Runtime, Il2Cppmscorlib, KingArt.GameLib.Public, Dow4.Selection.Standalone, Dow4.Input.InputModes.Standalone, KingArt.MessageStream.Public, KingArt.Utils.Public, and a delay-signed System.Runtime 6.0 forwarding facade. Sources are in `build/stubsrc`.
- Output DLL assembly references: netstandard 2.1, BepInEx.Core 6.0, BepInEx.Unity.IL2CPP 6.0, 0Harmony 2.10.2, Il2CppInterop.Runtime 1.5.3, Il2Cppmscorlib 4.0, Assembly-CSharp, KingArt.BattleLib.Public, KingArt.CommandStream.Public, KingArt.GameLib.Public, Dow4.Selection.Standalone, Dow4.Input.InputModes.Standalone. All of these appear in 1.0's or the game's references.
- `verify/ref_check.txt`: 67 of 72 member references verified. Unverified: `ManualLogSource.LogInfo/LogWarning/LogError(object)`, `BepInIncompatibility(string)`, `ConfigEntry<string>.get_Value`.

## 6. Testing results
- Offline: 31 of 31 unit tests pass; toy model and benchmark in `verify/logic_tests_output.txt`.
- **In-game: none.** No runtime test has been performed.

## 7. Open hypotheses (each has a telemetry field that will confirm or refute it)

| Hypothesis | Field |
|---|---|
| 1.0's stalls/catch-up come from the cap fighting native growth | B′ vs C: `capEpisodes`, `netStarvations`, `catchupMs` |
| Message entity list = command delta | `msgIdsEqualCmd` |
| Game resends SetMainSelection while waiting | `redundantSetMain` |
| 3v3 problems are network/frame-pacing rather than simulation | `netStarvations` vs `simStalls`, `jitterMs` by match size |
| Buffer changes never cause real desync | `verify` stays valid |
| `LocalPlayerId` = operator id (incl. co-op) | `predictedFrames` > 0 and `otherOperator` counts |
| `_minDelay` acts as a floor in native code | `nativeTargetMs` min vs `floorMs` |

## 8. Known bugs / risks
- A game pause counts as starvation (+20 ms floor, at most once per pause).
- If `CleanUp` fires mid-match, predictions are cleared (harmless) and jitter estimation restarts (a 15 s re-learn of the floor; captured game values are kept).
- `predictedActor` is allocated with `il2cpp_object_new` without running the constructor (same as 1.0). If the game ever calls methods on the returned actor that need `_operatorSelection`, it would fail. 1.0 has run this way without reported problems.
- Telemetry counters written from a possibly non-main thread are not atomic, except `Arrivals`. Telemetry only.

## 9. Changes in 2.1 (response to ChatGPT's static review and to Player.log findings)

| Review point / finding | 2.1 change |
|---|---|
| Fake actor built without its constructor | `SelectionActor` has exactly 3 instance fields [V]: `SelectedEntities`, `MainSelection`, `_operatorSelection`. 2.1 sets all three, copying `_operatorSelection` from the real actor (1.0/2.0 left it null). The real ctor `.ctor(OperatorSelection)` is not called, to avoid running game code on a simulation object. The copy is never registered with the battle. |
| Possible cross-thread leak of the predicted actor (new finding) | The "inside UpdateSelection" flag is now `[ThreadStatic]`. Only the thread running `SelectionManager.UpdateSelection` can receive the predicted actor; a simulation-thread call to `BattleView.GetSelectionActor` always gets the real one. In 1.0 and 2.0 the flag was a shared static. |
| Matching by mode only | Exact entity-ID match first (oldest pending command of that mode with identical IDs), then the 1.0 FIFO-by-mode fallback. `match[exact/fifo]` in the summary shows which fired. |
| Delayed fallback | Restore of the captured game values now also runs from `PlaybackBuffer.UpdateRemote` (main thread, every frame), not only from the next `AdjustPlaybackDelay`. It wraps the cached pointer with `AdaptiveVariableDelayPlaybackPolicy(IntPtr)` only after checking it is still the live `_policy`. |
| Thread safety | Buffer telemetry written from policy callbacks goes under `Telemetry.Sync`; `AdjustCalls` is Interlocked; jitter arrival bookkeeping is Interlocked. |
| History persisted across matches | `SelectionPredictor.ResetHistory()` clears pending commands plus confirm/show latency windows on `CleanUp` / `OnMultiplayerMatchEnded`. |
| Attack-move suppression | `AttackMoveFix` now defaults to false. |
| Confirmation latency is not perceived latency | New `showMs`: time from send to the first frame the selection UI was handed the predicted state. |
| 15 s stall in match 3: missing frames or simulation stall? | Stall forensics: every stall of 1 s or more logs frames that arrived during it, queue depth at start/max, how long before the stall the last frame arrived, and client frame p99. A stall still ongoing at 5 s is logged as it happens. |
| Server removal / disconnect / "Connection Error 32" | Observe-only hooks on `MultiplayerSystem.AddPendingLeftBattleSlot(canRejoin)`, `MultiplayerGameHandlerService.OnDisconnectedFromServer(string reason)`, `OnClientDisconnected()` and `MatchEnded(MatchEndedReason)`, all [V]. The disconnect reason string should name what "Error 32" is. |
| Main-thread stalls | Any client frame of 1 s or more is logged. |
| Missing frames | `tickGaps`: frames whose tick is more than one past the previous frame. Diagnostic only, since whether the server legitimately skips ticks is unknown. |

Verification for 2.1: build 0 errors / 0 warnings; 70 of 75 member references verified (same 5 BepInEx calls unverified); 15 patch targets unique with matching parameter names; 35 of 35 unit tests pass. **Still not run in-game.**

Not addressed yet:
- **About 500 ms delay moving an already-selected unit.** Selection prediction cannot hide this: the move is a simulation command. Only immediate *feedback* (move marker or acknowledgement on click) could be made local. Finding where markers are spawned needs `Dow4.Input.InputModes.Standalone.dll` and `Dow4.Battle.Interface.dll`.
- **The cause of the tick 5791 desync**, and whether the game ever reads the predicted actor off the UI thread (now prevented regardless).

## 10. 2.1 incident (Dec 9) and the 2.1.1 response

**Observed.**
- 2.1.0 with the default config (Adaptive) froze while loading a matchmade 2v2 (`HiveCity_Slums_Skirmish_4P_01`).
- Windows reported "stopped interacting with Windows and was closed", which is a **hang**, not a crash.
- Player.log ends after shader warmup (520 shaders), with no exception and no native stack.
- The last BepInEx line was the 2.1 stall watchdog at tick 0 (no frames yet; client frame p99 17 ms).
- The previous session's match was offline Last Stand (no `multiplayer_performance` events), so **this was the first in-game run of 2.1's online-only hooks.**

**Established at runtime.**
- The plugin loaded, config bound, all 15 hooks installed without error, and `ManualLogSource.LogInfo/LogWarning(object)` and `BepInIncompatibility` work. The 5 previously unverified references are now runtime-verified.
- `PlaybackBuffer.UpdateRemote` ran for at least 5 s before the hang.

**Not established.** Whether any plugin code caused the hang.

**Plausible mechanisms, unproven.** 2.1 did two things 1.0 never did during loading:
1. Polled `ICommandReceiver.StatusProvider.IsValid` and `IPlaybackPolicy.RemainingFramesCount/PlaybackSpeed` every frame from `UpdateRemote`, possibly contending with simulation-side state.
2. Called `SelectionManager._game.LocalPlayerId` once per second from the first `UpdateSelection`.

**Investigation of ChatGPT's points.**

| # | Question | Answer |
|---|---|---|
| 1 | Premature watchdog | Confirmed. Fixed: stall logic idle until tick > 0 and the first frame has arrived. |
| 2 | Adaptive control on partly initialized objects | No writes happened (15 s warmup; writes only inside native `AdjustPlaybackDelay`, i.e. on an initialized object). Reads from `UpdateRemote` during loading did happen: now opt-in. |
| 3 | Panel refresh / prediction during scene init | Both act only with a pending select command (none during load). `LocalPlayerId` was read during load: now only while a command is pending. |
| 4 | SelectionPatches installed with selection disabled | Confirmed. Fixed: heartbeat/frame telemetry is its own class; selection hooks are installed only when enabled. |
| 5 | Independent install of hooks | Fixed: `[Hooks]` toggles control installation, not just execution. |
| 6 | IL2CPP object lifetime | The predicted actor wrapper is held (GC handle) and released on reset. The policy pointer is identity-only and is wrapped only after matching the live `_policy`. No other wrappers are held. |
| 7 | Stub ABI | All member refs are cross-checked; load and patching succeeded at runtime. A mismatch would surface as a logged managed exception, not a silent hang. |

**2.1.1 defaults** = 1.0's hook targets (RequestSelect, HandleSelectionChanged, UpdateSelection, GetSelectionActor, UpdateInfo, Store, AdjustPlaybackDelay) plus a second `UpdateSelection` prefix (heartbeat) and a background `HangDetector` thread. The adaptive controller, when enabled, now steps from `AdjustPlaybackDelay` if the monitor is not installed. Adaptive mode refuses to run without the monitor and falls back to Legacy.

**HangDetector**: a managed background thread. If the battle-frame heartbeat stops for 3/10/30 s, it logs whether the main thread is inside plugin code (breadcrumbs in every main-thread hook). The next freeze will show directly whether plugin code was running.

Verification: build 0/0, 35 of 35 tests, 70 of 75 references verified statically (the other 5 runtime-verified). Not yet run in-game.

## 11. First successful runtime test (2.1.1, Dec 9) and 2.1.2

**2.1.1 baseline (checkpoint kept in `checkpoints/2.1.1/`).** Matchmade 2v2 on Deep Desert:
- Victory at 754 s, with a normal result screen and return to menu.
- 890 select commands sent and 890 confirmed; 0 expired, unmatched or superseded.
- 601 exact and 289 FIFO matches.
- Shown latency p50 about 2 ms; confirm latency p50 about 265 ms.
- No caps, no tick gaps; native target max 590 ms.
- Game telemetry: ping about 110 ms, about 1.77 ticks queued, IsSynchronizing always false.
- The hang-detector warnings came after the match ended; they are expected with lifecycle hooks off.

**Reading of the FIFO share.** `superseded=0` in every interval means every confirmation matched the head of the pending queue: strictly in-order, with no evidence of mis-reconciliation. The open question is only what the message contains when it differs.

**Latency decomposition (inferred from the measured numbers).** Confirm p50 of about 265 ms ≈ game ping of about 110 ms + applied buffer target of about 130 ms + mean server tick wait of about 31 ms (half of 62.5 ms). Every command, moves included, pays this. Only the buffer part is under client control.

**2.1.2 (diagnostics only, no behaviour change).**
- FIFO confirmations are counted per SelectMode (`fifoByMode[add/remove/clear/main]`).
- Each FIFO confirmation is classified against the command: message has fewer units / more units / other (`msgVsCmd[fewer/more/other]`).
- The first 12 per session are logged as `[selection-sample n/12]` with both ID lists.
- Code changes are confined to already-proven hooks (HandleSelectionChanged) and pure logic.
- Verification: build 0/0, 37 of 37 tests.

## 12. More 2.1.1 runtime results (Dec 10) and 2.1.3

**Results.** Two more matchmade games on 2.1.1, defaults unchanged:
- **3v3 Barren Frontline, 1262 s:** own team surrendered (loss).
- **1v1 Desert Industries, 545 s:** win.
- Both ended normally, with no Async error and no slot removal. IsSynchronizing was false in all 362 game performance samples.
- That makes **3 of 3 clean matchmade games on 2.1.1 (2v2, 3v3, 1v1).**

**Latency.** Game-measured ping was 28–37 ms median (earlier days: 110–200 ms). Confirm latency p50 fell to about 187 ms (from about 265 ms at 110 ms ping). **At low ping the playback buffer is now the largest controllable part.** The applied target was about 130–190 ms, while measured jitter p95 was about 40 ms in steady minutes. This is the case for the adaptive floor, once the monitor steps prove safe.

**Client load in 3v3.** Late game, game-reported FPS fell to a minimum of 27 and the mod's frame p50 rose to 27–29 ms. No stalls or main-thread hitches of 1 s or more were recorded during battles.

**False alarm.** 2.1.1 logged "one client frame took 1798761 ms": the 30 minutes between matches, because the heartbeat hook only runs in battles. **2.1.3** reports only 1–5 s gaps; longer ones are time outside a battle. It otherwise equals 2.1.2 (selection reconciliation diagnostics).

**Unexplained.** A Player-prev.log of a session that ended 45 lines in, during engine startup ("Using Windows.Gaming.Input"). Whether that was a crash or a manual close is unknown; its BepInEx log was overwritten.

## 13. 2.2.0: movement-latency probe (primary objective)

**Findings from metadata [V].**
- `Battle.RequestMove(Vector2D targetPosition, Vector2D targetDirection, int targetEntityId, bool isQueuedOrder)` carries **no unit list**. A move applies to the operator's *simulation-side* selection when the command executes. This is why selection is server-side: move and select travel the same lockstep pipeline, so a move pays the full round trip like selection does.
- `MoveCommand : AbstractCommand` exposes `_positionX/_positionY`, `TargetEntityId`, `IsQueuedOrder`. `AbstractCommand` has **`OperatorId`, `RequestId`, `SequenceId`**. RequestId/SequenceId could give exact client-to-simulation correlation (not used yet).
- `MoveCommandExecutor.Execute(MoveCommand command)` is the simulation-side execution point.
- Sim-to-view messages `GivenOrderAcceptedMessage(entityId, acceptedOrderType, ...)`, `MoveTargetSetMessage(entityId)` and `UnitMovementStateChangeMessage(unitEntityId, modelEntityId, MoveState)`. MoveState constants: Culled=-1, Standing=0, Cover=1, Shoving=2, Moving=3 (alias Consolidating), Charging=4, Retreating=5.
- The only consumer of `UnitMovementStateChangeMessage` found in the supplied assemblies is `KingArt.Audio.UnitMovementsSoundModule.HandleUnitMovementStateChange(msg)`. Consumers of the other two are presumably in assemblies not supplied.

**Probe design (read-only, opt-in `InstallMoveProbe`).**
- t0 = `RequestMove` prefix.
- t1 = `Execute` prefix when `command.OperatorId == local operator`, paired FIFO (one operator's commands execute in send order).
- t2 = first Moving/Charging/Retreating state change for a unit in the simulation's real selection, captured from `GetSelectionActor` while a measurement is open, within 3 s of t1.
- Reports `clickToMove`, `clickToExec` and `execToMove` (p50/p90/p95/p99/max). Orders without a start event (unit already moving) are counted as `noStateChange`.

**Not observable.** Input before `RequestMove` (OS/mouse/Unity input, at most about one frame) and render/display after t2 (about one frame). For full click-to-photon numbers, use high-speed video.

**Risks.**
- The first sim-thread hook in a default-off group (watchdog `AddPendingLeftBattleSlot` was the other, also never run).
- Attribution assumes `operatorId` space = `Game.LocalPlayerId` (true for selection messages in all logs so far). The first own execution is logged as `[move-probe] first own move command executed`.
- If the audio module is inactive (e.g. audio off), t2 is never seen and only `clickToExec` is reported.

Verification: build 0/0, 46 of 46 tests, 73 of 78 references verified statically (the other 5 runtime-verified BepInEx calls). Not yet run in-game.

## 14. 2.2.1: response to ChatGPT's audit of 2.2.0

| # | Finding | Status in 2.2.1 |
|---|---|---|
| 1 | Movement events not attributed to a specific order (shared selection set; the A/B counterexample) | **Fixed.** Each order freezes its own selection snapshot: the selection the player sees, after prediction, captured in the frame after issue. A start event closes an order only if **exactly one** open order contains that unit; otherwise it is `ambiguous`, those orders are closed unrecorded, and nothing is attributed. The counterexample is a unit test. Issue-to-execution stays FIFO per operator; orders with an empty selection are dropped to limit FIFO shift. RequestId/SequenceId remain the route to exact pairing once their client-side assignment is verified. |
| 2 | Already-moving units are a blind spot; noStateChange is ambiguous | **Partly addressed.** Per-model movement state is tracked from every movement message, so each order is classified at snapshot as `fromStanding` or `alreadyMoving`. Redirects get their own `clickToExecMs(alreadyMoving)` and are not expected to produce a start event. The leftover is renamed `noStartEvent`, documented as any of: blocked, queued, rejected, culled, missing delivery, or unclassified moving. Displacement/heading evidence still needs a position source (not identified in the supplied assemblies). |
| 3 | Movement state is a proxy, not visible movement | **Agreed; renamed.** The metric is `clickToMoveStateMs` / `execToMoveStateMs`: the state message reaching the client. Visible motion is not measured; that needs video. Moving=Consolidating=3 is noted. Culled (-1) is ignored rather than treated as stop/start. |
| 4 | Match end can discard data; counters mix across matches | **Fixed.** `ResetMatch` now writes `[match end: ...]` and a partial-interval summary before clearing. The probe clears its counters, windows, orders and unit state per match. (Requires `InstallLifecycleHooks`, which the move-test profile enables.) |
| 5 | Concurrency | **Fixed.** Capture happens only inside the thread-local UpdateSelection guard, after prediction, into a fresh array per order (no shared list). Counters plus percentiles are taken and reset in one lock (`SnapshotAndReset`). Percentile sorting under that lock: 4 windows × 512 doubles once per minute, a few microseconds. |

Verification: build 0/0, 52 of 52 tests, 74 of 79 references statically verified (the other 5 runtime-verified BepInEx calls). Not yet run in-game.

## 15. Game update 1.0.7 (Dec 10) and 2.2.2

**Observed (2.2.1, offline 2p skirmish on Barren Frontline, about 2 min).**
- The game updated to **1.0.7+7087.119646** (branch `2026_12_delivery_patch1`). BepInEx regenerated its interop assemblies at startup.
- `PanelPatch.UpdateInfoPostfix` threw `MissingMethodException: SelectedEntityContextMenuViewModel.get__currentlySelectedEntity()` on **every call, 10,485 times**. The per-feature kill switch never fired because the exception is raised when the patch body is JIT-compiled, before its try/catch.
- The other hooks ran: selection predicted and confirmed (15 of 15).
- `moveProbe=False`: the move-test profile was not in effect (an older config file was kept).

**Measured offline baseline.** Selection confirm p50 is about 107–115 ms with no network: the game's command pipeline costs about 110 ms locally. Online was about 190–265 ms.

**Selection-reconciliation result.** All FIFO matches in this run were `Clear`. The command carries the placeholder `[-1]` and the message comes back empty. 2.2.2 treats Clear as exact.

**2.2.2 changes.**
- **Every hook that touches game members is now a thin wrapper** (only own code) calling a `[MethodImpl(NoInlining)]` `_Body`. A JIT-time MissingMethodException/MissingFieldException from a game update is caught in the wrapper; that feature is switched off once and logged once. Verified with a small experiment: a member removed from a dependency after compilation gives 1 attempt and 1 caught failure, versus 10,485 in the log.
- New `Feature.Lifecycle` for the lifecycle hooks.
- `EarlyPanelRefresh` defaults to false until it is updated against 1.0.7.

**Still required.** Re-verify all member references against the **1.0.7** interop assemblies (`BepInEx/interop/Assembly-CSharp.dll`, `KingArt.BattleLib.Public.dll`, `KingArt.CommandStream.Public.dll`). `verify/ref_check.txt` is against 1.0.6.

Verification: build 0/0, 53 of 53 tests, 74 of 79 references verified (against **1.0.6**).

## 16. Game 1.0.7 interop analysis and 3.0.0 "Movement Lab"

**1.0.7 diff vs 1.0.6 [V, member-by-member].**
- **Client-side selection added by the developers.**
  - New `Dow4.Selection.Standalone` `KingArt.Selection.LocalSelectionState` (SelectedEntities, MainSelection, MainEnemySelection).
  - `SelectionManager` gained `_selection`, `_selectionController`, `ApplySelection(LocalSelectionState)`, `RequestSelection(...)`, `TryReplaceSelectionWithUnit` and co-op selection handling.
  - `Battle.RequestSelect` now **returns int** (request id).
  - `SelectionChangeMessage` gained `RequestId`, `AcceptedEntities`, `MainSelection`, `MainSelectionChanged`.
  - `SelectionActor` gained `LastProcessedRequestId`.
  - In short: request-id reconciliation, done by the game.
- `SelectedEntityContextMenuViewModel` was rebuilt: `_currentlySelectedEntity` removed, `HandleSelectionChanged(LocalSelectionChangedMessage)`, `RefreshSelection(bool)`.
- `AdaptiveVariableDelayPlaybackPolicy`: the ctor lost `tickTimeProcessor`; `Update`/`ProcessTickTime` were replaced by `AdvancePlayback(float)`. **The fields used (`_minDelay`, `_delayReducePeriod`, `_delayReduceThreshold`, `_targetDelay`) and `Store`/`AdjustPlaybackDelay` are unchanged.**
- **Unchanged:** `Battle.RequestMove`, `MoveCommand`, `MoveCommandExecutor`, `UnitMovementStateChangeMessage`, `UnitMovementsSoundModule`, `BattleView`, `PlaybackBuffer`.
- The move call path (input -> `RequestMove`) is native-only; interop wrappers carry no call graph (`RequestMove` CallerCount 0).
- A ground indicator framework exists (`AbstractGroundIndicator`, `QueuedPathVisualIndicator`, ...): a candidate for future immediate click feedback.

**3.0.0 design.**
- Selection prediction is never installed when `LocalSelectionState` exists (reflection check, no game calls). Panel and attack-move patches are retired.
- The probe is standalone:
  - Its own `SelectionManager.UpdateSelection` prefix caches the manager and `_game.LocalPlayerId` (refreshed every 2 s).
  - `RequestMove` snapshots `SelectionManager._selection.SelectedEntities` (the game's own local selection) **at the click**.
- Buffer hooks are observe-only by default (`Mode = Native`). The `tuned-buffer` profile (`Legacy` 0.1/1/0.05) gives an A/B on move latency.
- Lifecycle hooks are on (match-end summary, per-match reset).

**Verification.**
- **Compiled against the real 1.0.7 interop set.** Stubs remain only for BepInEx.Core, BepInEx.Unity.IL2CPP, 0Harmony and Il2CppInterop.Runtime, plus the System.Runtime facade.
- 0 errors, 0 warnings.
- `verify/ref_check_107.txt`: **63 of 63 game-facing member references verified against 1.0.7**; the 5 BepInEx API refs were runtime-verified on Dec 9.
- All hook targets exist once with matching parameter names.
- 53 of 53 tests pass.
- **Not yet run in-game.**

## 17. 3.0.0 offline run (Dec 10) and the 3.0.1 issue-side fix

**Result of the first 3.0.0 run** (offline, ~3 min, native buffer, all hooks installed, no errors):
- `[move-probe] first own move command executed by the simulation (operator 0)` - the execution hook works.
- `move{orders=0 executed=99 execWithoutIssue=99}` across three summaries. The simulation executed 99 of the player's
  own move commands; the `Battle.RequestMove` prefix saw **none**. The prefix body has no guard that could skip
  `OnIssued` except the feature switch, which was on. So the hook was installed but never called.
- Explanation (inference, not proven): `Battle.RequestMove` is a small non-virtual method whose interop metadata
  lists `CallerCountAttribute(0)` in both 1.0.6 and 1.0.7, versus `RequestSelect` with 5 (which hooked fine in 1.0).
  The native compiler most likely inlined it into its callers, so the detour on its body is never reached.
  The 2.2.x probe used the same hook and therefore never produced issue-side data either; no 2.2.x run reached it.
- `buf{arrivals=0}` is expected offline (no playback buffer traffic). Frame times p50 12-15 ms, no stalls.

**3.0.1 change (MoveProbe only; nothing else touched):**
- t0 now comes from the command handler's virtual `Request(ICommand cmd)`, overridden by
  `KingArt.GameLib.Control.LocalCommandHandler` (offline) and `RemoteCommandHandler` (online). Both overrides are
  hooked (prefix takes the timestamp, postfix reads the command). Virtual calls through `AbstractCommandHandler`
  cannot be inlined, and every player command goes through one of them.
- Filter: `cmd.CommandId == CommandType.MoveCommand` (game enum; `ICommand.get_CommandId` verified in 1.0.7).
- Pairing: by `ICommand.RequestId` read after `Request` returns, matched to `MoveCommand.RequestId` at
  `MoveCommandExecutor.Execute` (operator == local). FIFO is the fallback when no open order has that id.
  New counters `pairedById` / `pairedFifo` in the `move{}` block.
- Diagnostics: the first 3 issued moves and first 3 executed moves per session log requestId / operator /
  sequence, so the next log shows directly whether ids match and whether AI commands pass through `Request`.
- Verification: builds against the real 1.0.7 interop with 0 errors / 0 warnings; 69/69 game-facing references
  verified against 1.0.7 (`verify/ref_check_107.txt`); 56/56 logic tests (3 new for id pairing).
  Not yet run in-game.

**Online half of the same log (Config A, native buffer):** same failure (`orders=0`, executed 8/38/64,
all `execWithoutIssue`), so the dead hook is not offline-specific. Buffer observer worked: game values
minDelay 0.15 / reducePeriod 3 / reduceThreshold 0.1 / maxSpeedBonus 4; tick 62.6 ms; native target avg/max
250.5/408.5, 178.5/217.6, 174.5/202.6 ms over three minutes (settling down from the start of the match); jitter p95
36-73 ms; 0 tick gaps, 0 stalls. These are buffer targets, not command latency.

**Missing final online summary (explained, not a bug in data):** `MatchEndSummary` prints the `[match end]` header
unconditionally but `Summary` returns early when nothing happened since the previous summary (no arrivals, no move
activity). After the last periodic summary the match had ended (results screen), so there was nothing to report;
the match-so-far percentiles are in the earlier lines. 3.0.1 now prints
`no activity since the previous summary (nothing lost)` in that case.

**Hook-entry counter (ChatGPT's suggestion, added in 3.0.1):** `move{requestHook[calls/moves]=X/Y ...}`.
X counts every call of either handler's `Request` (any command type, before any filter); Y counts those that were
MoveCommands. Reading: X=0 means the hook is not reached (interception failure); X>0, Y=0 means filtering; Y>0 with
orders=0 would mean failure after the filter (would also log a feature failure). The first-3 id log lines reset
per match, so an online match after an offline one logs the `remote handler` lines too.

**What to look for next run:** `orders` > 0 and close to `executed`; `pairedById` ≈ `executed`. If
`pairedFifo` dominates, the RequestId is assigned after `Request` (or differs at execution) - the log lines show which.

## 18. Dec 10-11 results and Dow4Fix.RegionInfo 1.0.0

**Buffer comparison (config B vs native):**

| Match | Mode | Server / ping | Buffer (median) | click→exec standing / redirect |
|---|---|---|---|---|
| Dec 10 15:01 | native | europe-west1, 109 ms | 2.32 ticks | 248 / 230 ms |
| Dec 11 10:08 | native | europe-west1, 108 ms | 2.34 ticks | 246 / 234 ms |
| Dec 11 09:56 | native | asia-east2, 193 ms | 2.40 ticks | 323 / 315 ms |
| Dec 10 22:26 | B | asia-east2, 198 ms | 1.70 ticks | 298 / 295 ms |
| Dec 11 09:14 | B | us-central1, 25 ms | 1.58 ticks | 113 / 105 ms |

- Native results are repeatable: 246 ms vs 248 ms on the same region on two days.
- Buffer occupancy doesn't depend on ping: native stays at 2.3-2.4 ticks, B at 1.6-1.7 ticks.
- Delay is roughly ping + buffer, minus about 15 ms. B saves about 0.7 ticks (about 45 ms) of buffer, which shows up
  as a 25-45 ms faster click-to-execute.
- 0 tick gaps, starvations or stalls in any of these matches, including 26-30 minute 3v3s.
- A native test on a US server is still missing.

**The Dec 10 evening failures** (three 3v3s ending at load, one laggy 1v1) came from a local UDP outage.
`PingWorker` logged "Exception when trying to ping region" (timeouts) for every region. This never happened in any
earlier session except once on Dec 8. A PC and router restart cleared it. The mod was not involved.

**Server selection (from metadata and logs):**
- The lobby server calls `ILobbyClientMethods.GetClientPingMap` (client side: `LobbyClient.OnClientPingMapRequested`)
  on every player.
- It then chooses the region and announces it in `GameStartParameters.ServerRegion`
  (`LobbyClient.OnGameStartRequested`).
- `CreateLobbyRequest` and `LobbySettings` have no region field.
- Hosting does not decide the region. Of five self-hosted matches, three went to US servers, one to Asia (1v1) and
  one to Europe (3v3).
- `RegionPing` (matchmaking) carries `MedianRtt`, `TimeoutRate` and `Rating` (Unknown/Good/Okay/Bad).
- The lobby browser has a hidden Ping column: `MultiplayerLobbyBrowserTab.Ping` and `LobbyBrowserSlotViewModel.Ping`.

**Dow4Fix.RegionInfo 1.0.0:** a separate plugin, read-only, not yet run in-game.
- Hooks: `PingWorker.GetPingAverages` (postfix, 4 callers), `PingWorker.ExecutePing` (postfix, used to find the
  worker object), `LobbyClient.OnClientPingMapRequested` (postfix), `LobbyClient.OnGameStartRequested` (prefix,
  reads `ServerRegion`), `LobbyBrowserSlotViewModel.set_Ping` (postfix probe).
- IMGUI overlay injected with `BasePlugin.AddComponent<T>()` and drawn with `GUI.Box`/`GUI.Label`. Both are used
  natively by the game (`GUI.Label` has 45 callers). F8 toggles it.
- Nothing it does modifies requests, ping reports or lobby UI data.
- Ruled out: changing the ping report or forcing a region. That would degrade other players' connections and
  misreport to the backend.

## 19. 3.1 DeepTrace (Dec 11)

- **Correction:** the `netStarvations`, `simStalls`, `stallMs` and `catchupMs` counters are computed only in `OnUpdateRemote`
  (the playback-monitor hook), which has been off since 2.1.1. Every "0 starvations" figure since then was not a measurement.
  What *was* measured: `tickGaps` (missing tick numbers, from Store), the game's `IsSynchronizing` (Player.log), and no
  stutter seen by the player.
- **New measurement, from hooks already proven in-game:** at each `Store` the policy's `RemainingFramesCount`,
  `ReferenceTime − PlaybackTime`, `PlaybackSpeed`, `_timeSinceLastStore`, `_minRemainingSinceDelayAdjustment` and
  `_framesSinceDelayAdjustment`, plus `Frame.Commands` scanned for our MoveCommands (by RequestId) to timestamp when each
  order comes back from the server.
- **New read-only hooks:**
  - `UnitMovementInputMode.RightMouseButton(bool)` (2 callers) and its binding lambda `_Activate_b__1_0` (a delegate target): press/release times.
  - `BasicMoveIndicator.Show(BasicMoveIndicatorPayload)` (virtual override): when and where the marker is shown.
  - `MoveCommand.Position`, `IsQueuedOrder` and `TargetEntityId` are read through a wrapper over the issued command.
- **Not feasible:** real unit positions. They live in the ECS world; no message carries them, and `UnitMovementStateChangeMessage` has
  only unit, model and state. Slow starts are therefore explained by queued flag, target entity and previous state instead.
- **Shadow controller and monitor-free Adaptive:** the shadow controller runs in `ComputeControl`, which is driven from Adjust when the
  monitor is absent. Adaptive is now allowed without the monitor when the trace is on: dry episodes call `OnNetworkStarvation`.
- **Instant marker (opt-in):** calls `BasicMoveIndicator.Show` on the last real indicator with a new payload at
  `(Position.X, lastMarkerY, Position.Y)`. It activates only after at least 3 real markers matched order positions within 2 units
  (matched ≥ 4 × unmatched). Optional duplicate suppression skips the game's own Show within 2 s at the same spot.
- **tools/replaylab.py:** validated on synthetic calm and spiky traces. The first version had no catch-up, so every strategy
  converged after a spike; catch-up at 0.25 ms per ms was added. The game-like strategy is only an approximation of the hidden
  native algorithm.
- **Verification:** builds against the 1.0.7 interop with 0 warnings; 91 game references verified (List`1 Count/Item by hand);
  64/64 logic tests. Not yet run in-game.
