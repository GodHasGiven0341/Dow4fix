# Dow4Fix RegionInfo 1.0.0 (details)

A small **read-only** add-on for Dawn of War IV (BepInEx 6). It shows which multiplayer server region you get and how
far away each region is from you. It doesn't change anything the game measures, sends or decides.

It is separate from Dow4Fix Responsive. You can use either one, or both.

## What it shows

A small panel at the top of the screen:

```
Ping  US-C 25ms  US-E 34ms  EU 108ms  ASIA 193ms  AUS 210ms              F8 hides
Last match server:  Europe (Belgium)   your ping 108 ms   (10:08)
```

- **Ping line:** your game's own ping to each server region, lowest first. Green means under 70 ms, yellow under
  130 ms, red above that, and grey means no answer.
- **Server line:** the server the game picked for your last match, and your ping to it. It appears as soon as the
  match starts loading.
- **A red warning** if no region answers at all. That's the "restart your router" problem from Dec 10.
- **F8** hides or shows the panel.

`BepInEx\LogOutput.log` also gets lines starting with `[region]`:
- `MATCH SERVER: ...`: the chosen server, your ping to it, and your ping to every region, at each match start.
- `ping report sent to the lobby server: ...`: exactly what your game reported.
- `hidden lobby-browser Ping column ...`: whether the game ever fills in its hidden ping column (a research question).

## Install

1. Close the game.
2. Copy `Dow4Fix.RegionInfo.dll` into `...\DawnOfWar4\BepInEx\plugins\`, next to `Dow4Fix.Responsive.dll`.
3. Start the game. Near the top of `BepInEx\LogOutput.log` you should see:
   `Dow4Fix RegionInfo 1.0.0 ready (read-only). pingHooks=True lobbyHooks=True lobbyBrowserProbe=True overlay=True`
4. Open **Multiplayer**. Within a few seconds the panel should show your ping to each region.

The settings file `BepInEx\config\dow4fix.regioninfo.cfg` is created automatically on first start. It has the
panel position and the hide key. You don't need to edit it.

## Remove

Delete `Dow4Fix.RegionInfo.dll` from `BepInEx\plugins`. Nothing else was changed.

## If something goes wrong

- **No panel, but the log has `[region]` lines:** the overlay couldn't be created (its error is in the log). Everything
  else still works, and the information is in the log.
- **Anything looks broken:** delete the DLL and send `LogOutput.log` and `Player.log`.

## What it hooks (all read-only)

| Game method | Why |
|---|---|
| `PingWorker.GetPingAverages()` (postfix) | reads the game's own ping averages per region |
| `PingWorker.ExecutePing(regionKey)` (postfix) | only to learn which ping-worker object to read |
| `LobbyClient.OnClientPingMapRequested()` (postfix) | logs the ping report your game sends to the lobby server |
| `LobbyClient.OnGameStartRequested(parameters)` (prefix) | reads `parameters.ServerRegion`, the server chosen for the match |
| `LobbyBrowserSlotViewModel.set_Ping(value)` (postfix) | records whether the hidden lobby Ping column is ever filled |

Every hook only reads, and each one turns itself off after one logged error if a game update breaks it.
The panel is a Unity component drawn with `GUI.Box`/`GUI.Label`. It turns itself off after repeated errors.

## Verification status

- Compiles against the real game 1.0.7 interop assemblies: 0 errors, 0 warnings.
- All game, Unity and Il2Cpp member references were checked against the 1.0.7 assemblies (`verify/ref_check_regioninfo.txt`).
  The four generic dictionary enumerator members were checked by hand.
- BepInEx references: the logging and config calls are the same ones Dow4Fix Responsive already uses in-game.
  `BasePlugin.AddComponent<T>()` is the standard BepInEx 6 IL2CPP call, but it couldn't be checked against the real
  BepInEx DLL here. If it's wrong, only the panel is affected (one log line), and the logging still works.
- **Not yet run in-game.**
