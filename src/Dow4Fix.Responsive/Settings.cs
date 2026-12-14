using System;
using BepInEx.Configuration;
using Dow4Fix.Responsive.Buffer;

namespace Dow4Fix.Responsive
{
    internal enum BufferMode
    {
        /// <summary>Measure only. Nothing is written to the game's buffer. (Condition A with telemetry, or C.)</summary>
        Native,
        /// <summary>The 1.0 behaviour: fixed parameters and a hard MaxDelay clamp. For A/B comparison (condition B).</summary>
        Legacy,
        /// <summary>Jitter-driven floor with attack/release, automatic fallback to native.</summary>
        Adaptive,
    }

    internal enum Verbosity { Off, Summary, Detailed }

    internal static class Settings
    {
        // [Selection]
        public static ConfigEntry<bool> SelectionEnabled;
        public static ConfigEntry<bool> PredictMainSelection;
        public static ConfigEntry<int> PendingTimeoutMs;
        public static ConfigEntry<bool> AdaptiveTimeout;
        public static ConfigEntry<bool> AttackMoveFix;
        public static ConfigEntry<bool> EarlyPanelRefresh;

        // [PlaybackBuffer]
        public static ConfigEntry<string> Mode;
        public static ConfigEntry<float> FloorMinMs, FloorMaxMs, SafetyMarginMs, HoldSeconds, ReleaseMsPerSecond,
                                         StarvationStepMs, RecoverySeconds, StablePeriod, CeilingHeadroomMs;
        public static ConfigEntry<bool> CeilingEnabled;
        public static ConfigEntry<int> FallbackStarvationsPerMinute, CoverPercentile;
        public static ConfigEntry<bool> FallbackOnVerificationFailure;

        // [PlaybackBuffer.Legacy]  (1.0 values, only used when Mode = Legacy)
        public static ConfigEntry<float> LegacyMinDelay, LegacyReducePeriod, LegacyReduceThreshold, LegacyMaxDelay;

        // [Hooks]  which game methods are hooked at all (read at startup; restart the game after changing)
        public static ConfigEntry<bool> InstallBufferHooks, InstallPlaybackMonitor, InstallWatchdogHooks, InstallLifecycleHooks, HangDetectorEnabled, InstallMoveProbe;

        // [Diagnostics]
        public static ConfigEntry<string> LogVerbosity;
        public static ConfigEntry<int> SummaryIntervalSeconds;
        public static ConfigEntry<bool> CsvEnabled;
        // 3.1
        public static ConfigEntry<bool> MoveOnPressEnabled, MoveOnPressSkipQueued;
        public static ConfigEntry<string> MoveOnPressCursorStates;
        public static ConfigEntry<float> MoveOnPressMaxMovePixels;
        public static ConfigEntry<bool> TracePipeline, ResearchEvents;
        public static ConfigEntry<int> MaxQueuedFrames;
        public static ConfigEntry<bool> TraceEnabled, TraceTicks, InstallInputProbe, InstallMarkerProbe, InstantMarker, InstantMarkerSuppressDuplicate, ShadowController;

        public static BufferMode BufferModeValue { get; private set; } = BufferMode.Adaptive;
        public static Verbosity VerbosityValue { get; private set; } = Verbosity.Summary;

        public static void Bind(ConfigFile c)
        {
            const string S = "Selection";
            SelectionEnabled = c.Bind(S, "Enabled", false,
                "Dow4Fix selection prediction (for game 1.0.6 and older). Game 1.0.7+ has its own instant selection, and on those builds " +
                "this is never installed even if set to true.");
            PredictMainSelection = c.Bind(S, "PredictMainSelection", true,
                "Also show the new main selection early. This stops the game resending SetMainSelection every frame while it waits.");
            PendingTimeoutMs = c.Bind(S, "PendingTimeoutMs", 5000,
                "Longest time, in milliseconds, a sent select command is shown before the simulation applies it. 500 to 10000.");
            AdaptiveTimeout = c.Bind(S, "AdaptiveTimeout", true,
                "Expire unconfirmed selections after 4x your measured P99 confirmation time (at least 2000 ms, at most PendingTimeoutMs).");
            AttackMoveFix = c.Bind(S, "AttackMoveFix", false,
                "Keep attack-move mode active when the game reports an empty selection while your add-selection is still in flight (1.0 behaviour). " +
                "Skips one game UI handler, so it is off until testing shows it is needed.");
            EarlyPanelRefresh = c.Bind(S, "EarlyPanelRefresh", false,
                "Refresh the command panel as soon as the shown main selection changes (1.0 behaviour). " +
                "OFF: game 1.0.7 renamed a member it reads (_currentlySelectedEntity); needs an update against the 1.0.7 interop files.");

            const string B = "PlaybackBuffer";
            Mode = c.Bind(B, "Mode", "Legacy",
                "Online only. Legacy (default since 3.0.2) = fixed values from [PlaybackBuffer.Legacy] (0.1 / 1 / 0.05, no cap); measured about 45-55 ms faster orders than the game's own buffer with no stutter. " +
                "Native = do not change the game's buffer (still measured). " +
                "Adaptive = EXPERIMENTAL floor from measured jitter with automatic hand-back; needs [Hooks] InstallPlaybackMonitor = true.");
            FloorMinMs = c.Bind(B, "FloorMinMs", 40f, "Adaptive: lowest buffer floor, ms. 20 to 150.");
            FloorMaxMs = c.Bind(B, "FloorMaxMs", 300f, "Adaptive: highest buffer floor, ms. 100 to 1000.");
            SafetyMarginMs = c.Bind(B, "SafetyMarginMs", 15f, "Adaptive: margin added on top of measured P99 jitter, ms. 0 to 100.");
            HoldSeconds = c.Bind(B, "HoldSeconds", 8f, "Adaptive: seconds the floor stays up after it rises before it may come down. 1 to 60.");
            ReleaseMsPerSecond = c.Bind(B, "ReleaseMsPerSecond", 10f, "Adaptive: fastest the floor may come down, ms per second. 1 to 100.");
            StarvationStepMs = c.Bind(B, "StarvationStepMs", 20f, "Adaptive: floor increase each time playback runs out of frames, ms. 5 to 100.");
            RecoverySeconds = c.Bind(B, "RecoverySeconds", 15f, "Adaptive: seconds of cautious settings after playback runs out of frames. 3 to 120.");
            StablePeriod = c.Bind(B, "StablePeriod", 1.5f, "Adaptive: game ReducePeriod used while stable, seconds (game default 3). 0.5 to 3.");
            CoverPercentile = c.Bind(B, "CoverPercentile", 99,
                "Adaptive: share of frame arrivals the buffer floor must cover. 99 = fewer pauses, 95 = lower delay with more pauses. Only 95 or 99.");
            CeilingEnabled = c.Bind(B, "CeilingEnabled", false,
                "Adaptive: also cap the game's target delay at floor + CeilingHeadroomMs while stable. Lower latency, more risk of pauses. Off by default.");
            CeilingHeadroomMs = c.Bind(B, "CeilingHeadroomMs", 60f, "Adaptive: ceiling headroom above the floor, ms. 20 to 500.");
            FallbackStarvationsPerMinute = c.Bind(B, "FallbackStarvationsPerMinute", 8,
                "Adaptive: give control back to the game for the rest of the match after this many starvations within 60 s. 2 to 60.");
            FallbackOnVerificationFailure = c.Bind(B, "FallbackOnVerificationFailure", true,
                "Give control back to the game if the game's own state checksum verification reports an invalid state.");

            const string L = "PlaybackBuffer.Legacy";
            LegacyMinDelay = c.Bind(L, "MinDelay", 0.1f, "Legacy mode: fixed values, exactly the 1.0 code path. Minimum buffer, seconds (game: 0.15).");
            LegacyReducePeriod = c.Bind(L, "ReducePeriod", 1f, "Legacy mode. Seconds of steady frames before the buffer may shrink (game: 3).");
            LegacyReduceThreshold = c.Bind(L, "ReduceThreshold", 0.05f, "Legacy mode. Spare buffer needed before it may shrink, seconds (game: 0.1).");
            LegacyMaxDelay = c.Bind(L, "MaxDelay", 0f, "Legacy mode. Hard cap, seconds. 0 = no cap (recommended; caps caused stalls and catch-up).");

            const string H = "Hooks";
            InstallBufferHooks = c.Bind(H, "InstallBufferHooks", true,
                "Hook the game's playback policy (Store, AdjustPlaybackDelay). Same two hooks 1.0 used in every match. Off = buffer untouched and unmeasured.");
            InstallPlaybackMonitor = c.Bind(H, "InstallPlaybackMonitor", false,
                "EXPERIMENTAL. Per-frame online monitor (PlaybackBuffer.UpdateRemote): stall classification, checksum status, catch-up time. " +
                "Required for Mode = Adaptive. 2.1 had this on when a match load froze; keep off until tested in a private lobby.");
            InstallWatchdogHooks = c.Bind(H, "InstallWatchdogHooks", false,
                "EXPERIMENTAL. Log server slot removal, disconnect reason and match-end reason. Event-only hooks, never run during loading.");
            InstallLifecycleHooks = c.Bind(H, "InstallLifecycleHooks", true,
                "Per-match reset: writes a final summary at match end, clears per-match measurements, pauses the hang detector between battles. " +
                "New in 2.x (1.0 did not hook these); off until tested. Without it, stale predictions still expire by timeout, as in 1.0.");
            InstallMoveProbe = c.Bind(H, "InstallMoveProbe", true,
                "Read-only movement timing: your move order -> the simulation executes it -> your unit starts moving. " +
                "Hooks the command handlers' Request (Local/RemoteCommandHandler), MoveCommandExecutor.Execute (simulation thread, reads one value), the game's unit-movement audio handler " +
                "and SelectionManager.UpdateSelection (to read your player id and the game's own local selection). Changes nothing in the game.");
            HangDetectorEnabled = c.Bind(H, "HangDetector", true,
                "Background thread that logs when battle frames stop for 3/10/30 s and whether the plugin's code was running at that moment. Never touches game objects.");

            const string D = "Diagnostics";
            LogVerbosity = c.Bind(D, "Verbosity", "Summary", "Off, Summary (one line per interval) or Detailed (also individual events).");
            SummaryIntervalSeconds = c.Bind(D, "SummaryIntervalSeconds", 60, "Seconds between summary lines. 10 to 600.");
            CsvEnabled = c.Bind(D, "CsvEnabled", false,
                "Write one row per second to a telemetry folder next to the plugin DLL (BepInEx/plugins/telemetry/*.csv) for analysis.");

            const string T = "Trace";
            TraceEnabled = c.Bind(T, "Enabled", true,
                "3.1 DeepTrace: write BepInEx\\Dow4Fix\\traces\\orders_*.csv (one row per move order: press, release, issue, server frame arrival, " +
                "execution, movement state, marker) at the end of each match's orders. Read-only; a few hundred rows per match.");
            TraceTicks = c.Bind(T, "Ticks", true,
                "Also write ticks_*.csv: one row per server frame arrival and per buffer adjustment (about 1 MB per 20 minutes). " +
                "Used to replay real matches against other buffer strategies offline (tools/replaylab.py).");
            ResearchEvents = c.Bind(T, "ResearchEvents", true,
                "3.2.3, read-only (research probe by Astra): extra order columns that attribute the send cycle, the game's outbox " +
                "callback and its reported outbox time to each move separately, compare the selected units on press/release order pairs, " +
                "and flag arrivals inside the recurring ~62.5 s late-update window. Needs Trace, Ticks, Pipeline and InstallMoveProbe. " +
                "Changes nothing in the game.");
            TracePipeline = c.Bind(T, "Pipeline", true,
                "3.2.2, read-only: measure the rest of the click-to-screen chain: whether each order type is sent on a button/key press or " +
                "release, how long orders wait on this PC before the game sends them, when the unit voice reply plays, the playback speed " +
                "on every frame, and the display settings. Changes nothing in the game. Needs InstallMoveProbe.");
            InstallInputProbe = c.Bind(H, "InstallInputProbe", true,
                "3.1, read-only: timestamps right mouse button press/release in the game's unit-movement input mode, to measure whether " +
                "orders are issued on press or on release and how long the button is held.");
            InstallMarkerProbe = c.Bind(H, "InstallMarkerProbe", true,
                "3.1, read-only: timestamps when the game shows its move marker (BasicMoveIndicator.Show) and where.");
            const string M = "Marker";
            InstantMarker = c.Bind(M, "InstantMarker", false,
                "EXPERIMENTAL, cosmetic only. Show the game's own move marker the moment you click instead of when the server confirms the order. " +
                "Nothing is sent and the simulation is untouched. Only activates after the plugin has verified, in the current session, that its " +
                "marker positions match the game's (needs a few normal orders first). Needs InstallMarkerProbe.");
            InstantMarkerSuppressDuplicate = c.Bind(M, "SuppressDuplicate", true,
                "With InstantMarker on: skip the game's own marker when it would replay the same marker within 2 s at the same spot.");
            ShadowController = c.Bind(B, "Shadow", true,
                "3.1: run the jitter-adaptive controller in the background and log what it WOULD set, without applying it " +
                "(applied only when Mode = Adaptive). Used to judge it safely against your real matches.");

            const string Dp = "Display";
            MaxQueuedFrames = c.Bind(Dp, "MaxQueuedFrames", 0,
                "3.2.4, EXPERIMENTAL. 0 = leave the game's value (default). 1, 2 or 3 = how many frames the PC may prepare before you " +
                "see them (Unity QualitySettings.maxQueuedFrames). 1 can remove up to one frame of display delay but may lower FPS on a " +
                "weak PC. Display setting only; the simulation and network are untouched. The game's own value is logged at the start " +
                "of each session. Needs InstallMoveProbe.");

            const string I = "Input";
            MoveOnPressEnabled = c.Bind(I, "MoveOnPress", false,
                "3.2, EXPERIMENTAL. Send a move order when the right mouse button goes DOWN instead of when it comes back up " +
                "(the game waits for the release; measured about 84 ms). The game's own right-click handling builds the order, " +
                "only earlier. Used only on the plain Movement cursor. If you then drag an attack box, units walk toward the " +
                "press point until you release, then the attack box replaces that. Needs InstallMoveProbe.");
            MoveOnPressCursorStates = c.Bind(I, "CursorStates", "Movement",
                "Move on press: cursor states (as the game names them) on which it may act, comma separated. Default: Movement only.");
            MoveOnPressSkipQueued = c.Bind(I, "SkipQueuedOrders", true,
                "Move on press: leave queued (Shift / waypoint) orders to the game, so they are sent on release as normal. " +
                "Prevents extra waypoints when drawing attack boxes in queue mode.");
            MoveOnPressMaxMovePixels = c.Bind(I, "MaxMovePixels", 8f,
                "Move on press: if the mouse moves more than this many pixels between press and release, the release is handled " +
                "by the game as normal (an order to the release point). 1 to 100.");

            Validate();
        }

        internal static void ForceBufferMode(BufferMode m) => BufferModeValue = m;

        private static void Validate()
        {
            BufferModeValue = Enum.TryParse(Mode.Value?.Trim(), true, out BufferMode m) ? m : Warn(BufferMode.Adaptive, "Mode", Mode.Value);
            VerbosityValue = Enum.TryParse(LogVerbosity.Value?.Trim(), true, out Verbosity v) ? v : Warn(Verbosity.Summary, "Verbosity", LogVerbosity.Value);
        }

        private static T Warn<T>(T fallback, string key, string bad)
        {
            Plugin.L.LogWarning("Config " + key + " = '" + bad + "' is not valid; using " + fallback + ".");
            return fallback;
        }

        public static int Clamp(ConfigEntry<int> e, int lo, int hi) => Math.Min(hi, Math.Max(lo, e.Value));
        public static float Clamp(ConfigEntry<float> e, float lo, float hi) =>
            float.IsNaN(e.Value) ? lo : Math.Min(hi, Math.Max(lo, e.Value));

        public static ControllerSettings BuildController()
        {
            var s = new ControllerSettings
            {
                FloorMinSec = Clamp(FloorMinMs, 20, 150) / 1000.0,
                FloorMaxSec = Clamp(FloorMaxMs, 100, 1000) / 1000.0,
                SafetyMarginSec = Clamp(SafetyMarginMs, 0, 100) / 1000.0,
                HoldSec = Clamp(HoldSeconds, 1, 60),
                ReleaseRateSecPerSec = Clamp(ReleaseMsPerSecond, 1, 100) / 1000.0,
                StarvationStepSec = Clamp(StarvationStepMs, 5, 100) / 1000.0,
                RecoverySec = Clamp(RecoverySeconds, 3, 120),
                StablePeriodSec = Clamp(StablePeriod, 0.5f, 3f),
                CoverPercentile = CoverPercentile.Value <= 95 ? 95 : 99,
                CeilingEnabled = CeilingEnabled.Value,
                CeilingHeadroomSec = Clamp(CeilingHeadroomMs, 20, 500) / 1000.0,
                FallbackStarvationsPerMinute = Clamp(FallbackStarvationsPerMinute, 2, 60),
            };
            if (s.FloorMaxSec < s.FloorMinSec) s.FloorMaxSec = s.FloorMinSec;
            return s;
        }
    }
}
