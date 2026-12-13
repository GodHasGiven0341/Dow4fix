using System;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Dow4Fix.Responsive.Buffer;
using Dow4Fix.Responsive.Core;
using Dow4Fix.Responsive.Diagnostics;
using Dow4Fix.Responsive.Selection;
using HarmonyLib;

namespace Dow4Fix.Responsive
{
    [BepInPlugin(Guid, PluginName, PluginVersion)]
    [BepInIncompatibility(OldGuid)]
    public sealed class Plugin : BasePlugin
    {
        public const string Guid = "dow4fix.responsive";
        public const string PluginName = "Dow4Fix Responsive";
        public const string PluginVersion = "3.0.2";
        internal const string OldGuid = "dow4fix.instantselection";
        internal const string OldAssembly = "Dow4Fix.InstantSelection";

        internal static ManualLogSource L;

        public override void Load()
        {
            L = Log;
            try
            {
                Settings.Bind(Config);
            }
            catch (Exception e)
            {
                L.LogError("Could not read configuration; plugin not started: " + e);
                return;
            }

            L.LogInfo(PluginName + " " + PluginVersion + " loading. Selection=" + Settings.SelectionEnabled.Value +
                      " PredictMainSelection=" + Settings.PredictMainSelection.Value +
                      " BufferMode=" + Settings.BufferModeValue + " Verbosity=" + Settings.VerbosityValue +
                      " CSV=" + Settings.CsvEnabled.Value);

            if (OldPluginLoaded())
            {
                L.LogError("Instant Selection 1.0 is loaded. Both plugins patch the same methods, so " + PluginName +
                           " will not start. Move Dow4Fix.InstantSelection.dll out of BepInEx/plugins to use this one.");
                return;
            }

            try
            {
                Telemetry.Init();
                Telemetry.Predictor = SelectionPatches.Predictor;
                BufferPatches.Init();
            }
            catch (Exception e)
            {
                L.LogError("Telemetry/buffer init failed; plugin not started: " + e);
                return;
            }

            bool sel = Settings.SelectionEnabled.Value;
            if (sel && GameHasNativeLocalSelection())
            {
                // Game 1.0.7 added its own client-side selection (LocalSelectionState, SelectionController, request ids).
                // Our prediction would duplicate it and could interfere, so it is never installed on such a build.
                L.LogWarning("This game version has its own instant selection (KingArt.Selection.LocalSelectionState). " +
                             "Dow4Fix selection prediction, panel refresh and attack-move fix are not installed.");
                sel = false;
            }
            bool hang = Settings.HangDetectorEnabled.Value;

            // A hook group that is switched off is never installed (2.1 installed everything and only skipped the work).
            // Each group is patched separately, so a missing or changed game method only disables that group.
            if (sel || hang) TryPatch(typeof(HeartbeatPatches), "heartbeat");

            if (sel) Features.Enable(Feature.Selection, TryPatch(typeof(SelectionPatches), "selection"));

            if (Settings.InstallLifecycleHooks.Value) TryPatch(typeof(LifecyclePatches), "lifecycle");

            // 3.0: the 1.0 panel-refresh and attack-move workarounds were removed. They only served Dow4Fix selection
            // prediction, which game 1.0.7+ replaces with its own (its HUD panel was rebuilt around LocalSelectionState).
            if (Settings.AttackMoveFix.Value || Settings.EarlyPanelRefresh.Value)
                L.LogInfo("AttackMoveFix / EarlyPanelRefresh are retired in 3.0 (the game now has its own instant selection); ignored.");

            if (Settings.InstallWatchdogHooks.Value)
                Features.Enable(Feature.Watchdog, TryPatch(typeof(WatchdogPatches), "watchdog"));

            bool monitor = Settings.InstallPlaybackMonitor.Value;
            if (Settings.BufferModeValue == BufferMode.Adaptive && !monitor)
            {
                L.LogWarning("Mode = Adaptive needs [Hooks] InstallPlaybackMonitor = true (its stall detection is the safety net). Using Legacy instead.");
                Settings.ForceBufferMode(BufferMode.Legacy);
            }
            BufferPatches.Init(); // after the final mode is known
            bool bufPatched = Settings.InstallBufferHooks.Value && TryPatch(typeof(BufferPatches), "buffer");
            if (!Settings.InstallBufferHooks.Value) L.LogInfo("Buffer hooks not installed: the game's playback buffer is untouched and not measured.");
            if (bufPatched && monitor) BufferPatches.MonitorInstalled = TryPatch(typeof(PlaybackMonitorPatches), "monitor");
            Features.Enable(Feature.BufferObserve, bufPatched);
            Features.Enable(Feature.BufferControl, bufPatched && Settings.BufferModeValue != BufferMode.Native);

            if (Settings.InstallMoveProbe.Value)
                Features.Enable(Feature.MoveProbe, TryPatch(typeof(Movement.MoveProbePatches), "moveprobe"));

            if (hang) HangDetector.Start();

            L.LogInfo(PluginName + " ready. Active: selection=" + Features.On(Feature.Selection) +
                      " attackMove=" + Features.On(Feature.AttackMove) + " panel=" + Features.On(Feature.Panel) +
                      " bufferObserve=" + Features.On(Feature.BufferObserve) + " bufferControl=" + Features.On(Feature.BufferControl) +
                      " monitor=" + BufferPatches.MonitorInstalled + " watchdog=" + Features.On(Feature.Watchdog) +
                      " hangDetector=" + hang + " moveProbe=" + Features.On(Feature.MoveProbe) + " bufferMode=" + Settings.BufferModeValue);
        }

        private bool TryPatch(Type patchClass, string name)
        {
            try
            {
                Harmony.CreateAndPatchAll(patchClass, Guid + "." + name);
                return true;
            }
            catch (Exception e)
            {
                L.LogError("Could not patch " + name + " (game update?). That feature is off: " + e);
                return false;
            }
        }

        /// <summary>True on game builds that ship their own client-side selection (1.0.7+). Pure reflection, no game calls.</summary>
        internal static bool GameHasNativeLocalSelection()
        {
            try
            {
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                    if (a.GetName().Name == "Dow4.Selection.Standalone" && a.GetType("KingArt.Selection.LocalSelectionState", false) != null) return true;
            }
            catch { }
            return false;
        }

        internal static bool OldPluginLoaded()
        {
            try
            {
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                    if (string.Equals(a.GetName().Name, OldAssembly, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
            return false;
        }
    }
}
