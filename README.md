# Dow4Fix: responsiveness mods for Dawn of War IV

Two small BepInEx plugins for **Warhammer 40,000: Dawn of War IV** multiplayer. They are based on measurement, not guesswork.

| Plugin | What it does | Changes gameplay? |
|---|---|---|
| **Dow4Fix Responsive** 3.0.2 | Tunes your client's playback buffer, so your orders execute about **45–55 ms sooner** online. It also measures your real click-to-movement delay. | It changes only how long *your* client holds incoming game data before playing it. It changes nothing in the simulation, and nothing sent to other players. |
| **Dow4Fix RegionInfo** 1.0.0 | A small on-screen panel. It shows your ping to every server region and which server your match landed on. | No. It is read-only. |

You can use either plugin, or both. Each one is a single DLL that you can delete to remove it.

> Unofficial fan project. Not affiliated with or endorsed by KING Art Games, Deep Silver / PLAION or Games Workshop.
> It does not modify any game files. Use online at your own discretion.

---

## Why

Since patch 1.0.7, *selecting* units is instant, but *orders* still feel late online. Measured over thousands of orders:

- **Offline**, a move order takes about 90 ms from click to the unit moving. That's the engine's floor, set by its 16 Hz ticks.
- **Online**, each order also waits for **your ping** plus the game's **playback buffer**. The buffer holds about 2.3–2.45 ticks (~150 ms) regardless of your connection.
- The tuned buffer (minimum 100 ms instead of 150 ms) keeps it at about 1.6–1.7 ticks. Same server and same ping:

| Server (ping) | Game's buffer | Tuned (Responsive) | Saved |
|---|---|---|---|
| US East (~35 ms) | 169–177 ms to execute | 114–119 ms | ~50–60 ms |
| Belgium (~110 ms), 3v3 | 241–243 ms | 197–199 ms | ~45 ms |

There were zero stutters, desyncs or resyncs across every tested match (1v1 to 3v3, up to 30 minutes). Full data and method are in [docs/FINDINGS.md](docs/FINDINGS.md).

The other big factor is **which server region the game picks**. The game's servers choose it from every player's ping, so even your own lobby can land you on a server 80–160 ms worse than your best one. RegionInfo shows you where you ended up. Only the developers can add a region choice.

---

## Install

**Requirements:** Dawn of War IV 1.0.7 (Steam, Windows) and **BepInEx 6 bleeding edge, IL2CPP x64** (tested with build 6.0.0-be.793).

1. **Install BepInEx 6 IL2CPP** if you haven't already. Download the *Unity IL2CPP, Windows x64* build from
   <https://builds.bepinex.dev/projects/bepinex_be>.
   - Extract it into the game folder, next to `DawnOfWar4.exe`. That's usually
     `C:\Program Files (x86)\Steam\steamapps\common\DawnOfWar4\DawnOfWar4`.
   - Start the game once and wait for the main menu. The first start takes a few minutes while BepInEx prepares, then quit.
2. **Download the release zip** from the Releases page and extract it into the same game folder. It contains:
   ```
   BepInEx\plugins\Dow4Fix.Responsive.dll
   BepInEx\plugins\Dow4Fix.RegionInfo.dll
   ```
3. **Start the game.** `BepInEx\LogOutput.log` should contain:
   ```
   Dow4Fix RegionInfo 1.0.0 ready (read-only). ... overlay=True
   Dow4Fix Responsive ready. Active: ... bufferControl=True ... bufferMode=Legacy
   ```

**Upgrading from an older Dow4Fix:** delete every `BepInEx\config\dow4fix.responsive*.cfg` first, so that the new
defaults apply. If you have the old `Dow4Fix.InstantSelection.dll`, remove it. It is not needed on 1.0.7, and the
two plugins refuse to load together.

**Uninstall:** delete the DLLs from `BepInEx\plugins`. To remove BepInEx itself, delete everything its zip added to the game folder
(the `BepInEx` and `dotnet` folders, `winhttp.dll`, `doorstop_config.ini`, `.doorstop_version`, `changelog.txt`).

---

## Using it

- **RegionInfo panel** (top of the screen, **F8** hides or shows it):
  ```
  Ping  US-C 25ms  US-E 34ms  EU 108ms  ASIA 193ms  AUS 222ms         F8 hides
  Last match server:  Europe (Belgium)   your ping 108 ms   (10:08)
  ```
  - **Ping line:** your game's own ping to each region, lowest first. A region that doesn't answer shows `--`.
  - **Server line:** fills in on the loading screen.
  - **Red warning:** appears if no region answers at all. That usually means a local network problem: restart your router and PC before playing online.
  - More detail is in [docs/REGIONINFO.md](docs/REGIONINFO.md).
- **Responsive** needs no attention. Once per minute during a match it writes a summary line to `LogOutput.log`
  with your measured order delay (`move{...}`) and buffer behaviour (`buf{...}`).
- **To compare with the game's own buffer,** use `config/native/dow4fix.responsive.cfg`, which sets `Mode = Native`.
  `config/recommended/` is the default. Copy either file to `BepInEx\config\` and restart the game.

---

## What Responsive changes, exactly

The game's `AdaptiveVariableDelayPlaybackPolicy` decides how far behind the server your client plays, so that network jitter doesn't cause stutter. Its defaults are `minDelay 0.15 s / reducePeriod 3 / reduceThreshold 0.1`. Responsive sets `0.1 / 1 / 0.05`, with no cap. The game's own adaptive logic stays in charge: it still raises the buffer when your connection gets rough.

What it does not do:
- It does not alter, add, delay or reorder commands.
- It does not touch the simulation or reveal anything hidden.
- It does not affect other players' connections.

Other hooks only take measurements. Every hook switches itself off after one logged error, so a game update can't crash the game through this mod. The full list of hooks is in [docs/HOW-IT-WORKS.md](docs/HOW-IT-WORKS.md) and the source.

---

## Building from source

```
git clone <this repo>
cd Dow4Fix
dotnet build -c Release                     # uses Directory.Build.props GameDir; override with -p:GameDir="..."
```

- **Build requirements:** the .NET SDK, plus the game with BepInEx installed and started once, so that `BepInEx\interop` exists. The plugins compile against your own install's BepInEx core and interop assemblies. None of those are in this repository.
- **Outputs:** `src/Dow4Fix.Responsive/bin/Release/Dow4Fix.Responsive.dll` and `src/Dow4Fix.RegionInfo/bin/Release/Dow4Fix.RegionInfo.dll`.
- **Logic tests** (no game needed): `dotnet run -c Release --project tests/Dow4Fix.Responsive.LogicTests`
- **Maintainer tools:** `tools/ildump` is an assembly metadata dumper. `tools/check_refs.py` cross-checks every member a built DLL uses against the game's interop assemblies. `stubs/` holds compile-only API stubs. See [stubs/README.md](stubs/README.md).

## Repository layout

```
src/Dow4Fix.Responsive/     buffer tuning + measurement plugin
src/Dow4Fix.RegionInfo/     server-region panel plugin
tests/                      offline logic tests (56)
config/recommended|native/  ready-made config files
docs/                       FINDINGS (results), HOW-IT-WORKS, TESTING, REGIONINFO, RESEARCH-LOG
tools/                      ildump, check_refs.py
stubs/                      compile-only API stubs (maintainers; never install these)
```

## License

MIT. See [LICENSE](LICENSE).
