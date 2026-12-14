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
        public const string PluginVersion = "3.2.5";
        internal const string OldGuid = "dow4fix.instantselection";
        internal const string OldAssembly = "Dow4Fix.InstantSelection";

        internal static ManualLogSource L;

        public override void Load()
        {
            L = Log;
            Trace.Pipeline.MainThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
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
            if (Settings.BufferModeValue == BufferMode.Adaptive && !monitor && !Settings.TraceEnabled.Value)
            {
                // 3.1: Adaptive gets its starvation signal either from the playback monitor or from the 3.1 measurement
                // in the Store hook (the policy's own _minRemainingSinceDelayAdjustment), which needs [Trace] Enabled.
                L.LogWarning("Mode = Adaptive needs a starvation signal: [Trace] Enabled = true (3.1) or [Hooks] InstallPlaybackMonitor = true. Using Legacy instead.");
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

            // 3.1 DeepTrace. Every group is separate, so a changed game method only disables that one part.
            bool trace = Settings.TraceEnabled.Value && (bufPatched || Features.On(Feature.MoveProbe));
            Trace.ResearchTrace.Enabled = trace && Settings.ResearchEvents.Value && Settings.TracePipeline.Value &&
                                          Settings.TraceTicks.Value && Features.On(Feature.MoveProbe);
            if (trace) { Trace.TraceWriter.Start(System.IO.Path.GetDirectoryName(typeof(Plugin).Assembly.Location)); Features.Enable(Feature.Trace, true); }
            bool input = false, marker = false;
            if (Settings.InstallInputProbe.Value && Features.On(Feature.MoveProbe))
            {
                bool a = TryPatch(typeof(Trace.InputProbePatches), "inputprobe");
                bool b = TryPatch(typeof(Trace.InputLambdaPatches), "inputprobe.lambda");
                input = a || b;
                Features.Enable(Feature.InputProbe, input);
            }
            if (Settings.InstallMarkerProbe.Value && Features.On(Feature.MoveProbe))
            {
                marker = TryPatch(typeof(Trace.MarkerProbePatches), "markerprobe");
                Features.Enable(Feature.MarkerProbe, marker);
            }
            Features.Enable(Feature.InstantMarker, marker && Settings.InstantMarker.Value);
            Features.Enable(Feature.Shadow, bufPatched && Settings.ShadowController.Value && Settings.BufferModeValue != BufferMode.Adaptive);

            // 3.2.2 pipeline probe (read-only).
            if (trace && Settings.TracePipeline.Value && Features.On(Feature.MoveProbe))
            {
                Features.Enable(Feature.Pipeline, true);
                if (!TryPatch(typeof(Trace.PipelineOutboxPatches), "pipeline.outbox")) L.LogWarning("[pipeline] send-cycle hooks not installed; outbox wait will not be measured.");
                if (!TryPatch(typeof(Trace.PipelineShoutPatches), "pipeline.voice")) L.LogWarning("[pipeline] voice-reply hooks not installed; voice timing will not be measured.");
            }

            // 3.2 Move on press (off by default). Hooks are only installed when it is switched on.
            if (Settings.MoveOnPressEnabled.Value)
            {
                if (!Features.On(Feature.MoveProbe))
                    L.LogWarning("Move on press needs InstallMoveProbe = true (it confirms each early order was really sent). Left off.");
                else
                {
                    Input.MoveOnPress.Configure(Settings.MoveOnPressCursorStates.Value, Settings.MoveOnPressMaxMovePixels.Value);
                    bool cur = TryPatch(typeof(Input.CursorStatePatches), "moveonpress.cursor");
                    Input.MoveOnPress.SkipQueued = Settings.MoveOnPressSkipQueued.Value;
                    bool qs = cur && TryPatch(typeof(Input.QueueStatePatches), "moveonpress.queue");
                    // 3.2.3: without the game's queue state, a queued (waypoint) press cannot be recognised. Stay off rather than guess.
                    if (!qs && Input.MoveOnPress.SkipQueued)
                        L.LogWarning("Move on press: could not read the game's queue state (Shift / waypoints), so Move on press stays OFF this session. Moves work as normal.");
                    bool mop = cur && (qs || !Input.MoveOnPress.SkipQueued) && TryPatch(typeof(Input.MoveOnPressPatches), "moveonpress");
                    Features.Enable(Feature.MoveOnPress, cur && mop);
                }
            }

            // 3.2.4: optional frames-queued-ahead display setting (EXPERIMENTAL, off by default).
            int mqf = Settings.MaxQueuedFrames.Value;
            if (mqf != 0)
            {
                if (mqf < 1 || mqf > 3) L.LogWarning("[Display] MaxQueuedFrames must be 0, 1, 2 or 3 (was " + mqf + "); left off.");
                else if (!Features.On(Feature.MoveProbe)) L.LogWarning("[Display] MaxQueuedFrames needs InstallMoveProbe = true; left off.");
                else { Display.FrameQueue.Configured = mqf; Features.Enable(Feature.FrameQueue, true); }
            }

            if (hang) HangDetector.Start();

            L.LogInfo(PluginName + " ready. Active: selection=" + Features.On(Feature.Selection) +
                      " attackMove=" + Features.On(Feature.AttackMove) + " panel=" + Features.On(Feature.Panel) +
                      " bufferObserve=" + Features.On(Feature.BufferObserve) + " bufferControl=" + Features.On(Feature.BufferControl) +
                      " monitor=" + BufferPatches.MonitorInstalled + " watchdog=" + Features.On(Feature.Watchdog) +
                      " hangDetector=" + hang + " moveProbe=" + Features.On(Feature.MoveProbe) + " bufferMode=" + Settings.BufferModeValue +
                      " | 3.1: trace=" + Features.On(Feature.Trace) + " inputProbe=" + Features.On(Feature.InputProbe) +
                      " markerProbe=" + Features.On(Feature.MarkerProbe) + " instantMarker=" + Features.On(Feature.InstantMarker) +
                      " shadow=" + Features.On(Feature.Shadow) + " | 3.2: moveOnPress=" + Features.On(Feature.MoveOnPress) + " pipeline=" + Features.On(Feature.Pipeline) + " researchEvents=" + Trace.ResearchTrace.Enabled +
                      " | 3.2.4: frameQueue=" + (Features.On(Feature.FrameQueue) ? Settings.MaxQueuedFrames.Value.ToString() : "off"));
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
