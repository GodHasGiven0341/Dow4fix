# Changelog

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
