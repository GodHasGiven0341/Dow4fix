# Move on press (Responsive 3.2.5 beta, enabled in shipped profile)

The release config enables this feature. The unchanged compiled fallback is false if the configuration is absent.

## Why
The 3.1 trace showed that Dawn of War IV sends a move order when the right mouse button is **released**:
- 417 of 417 orders were sent within 0.1 ms of the release.
- The press came first, a median 84 ms earlier (p95 116 ms).
- That hold time was the largest single part of click-to-move. Network was ~82 ms; the playback buffer ~41 ms after config B.

## How
Right-click in a battle goes through two of the game's input handlers:
- `UnitAttackInputMode` handles attack clicks and attack boxes. It records the press point and time, and has `IsDrag`,
  `CancelRightClick` and `AttackClickedEntity`.
- `UnitMovementInputMode` sends the move order on the release when the attack handler did not take it. Its binding is the
  delegate `_Activate_b__1_0(bool value, bool handled)`.

With `[Input] MoveOnPress = true`, on the **press** the mod calls that delegate with the release arguments `(false, false)`.
It does this only when all of these hold:
- The press was not already handled (`handled == false`).
- The cursor the game is showing (`CursorManager.SetState`) is in `CursorStates`. The default is `Movement` only, so
  Attack, Melee, Enter, Heal, Repair and the rest are left to the game.
- A command was actually requested during that call (checked with the command-request hook).

The game builds the order from the cursor, selection and queue modifier, as it would on release.

On the **release**, the game's handling is skipped only when all of these hold:
- The press sent an order.
- The release was not handled by another input handler.
- The mouse moved no more than `MaxMovePixels` (default 8) since the press.

If you dragged, the game handles the release normally: an attack box, or a move to the release point. In that case the
units get a second order, which replaces the first.

## Queued orders (3.2.1)
When the game is in queue mode (Shift / waypoints), the press is left alone and the game sends its queued order on
release as normal (`[Input] SkipQueuedOrders = true`, default). The mod reads the game's own queue state through
`BattleInput.QueueOrder`, reached via `UnitAttackInputMode._battleInput`, and the queue key binding
`BattleInput.HandleQueueOrder`. Without this, 3.2.0 added the early move as an extra waypoint when an attack box was
drawn in queue mode.

## Trade-off
If you press on open ground and then drag an **attack box**, your units start walking toward the press point while
you drag. When you release, the attack box replaces that order. In the unmodded game they would stand still until the box
was finished.

## Measured (3.2.0, online, US Central, 759 orders)
| | median click → executed |
|---|---|
| Orders sent on press | 125 ms |
| Orders sent on release (same match) | 206 ms |

## Measuring it
- `LogOutput.log` writes a `moveOnPress{...}` summary every minute: presses, orders sent on press, releases skipped,
  releases left to the game (moved / handled), average hold time saved, and the cursor seen at each press.
- `orders_*.csv` has an `onPress` column. `tools/replaylab.py ticks_*.csv orders_*.csv` compares both groups.
- If the game's cursor is never `Movement` on open ground, the feature does nothing. The summary's `cursorAtPress[...]`
  then shows which state to put in `CursorStates`.
