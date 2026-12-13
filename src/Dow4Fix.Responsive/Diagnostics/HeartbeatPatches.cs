using Dow4Fix.Responsive.Core;
using HarmonyLib;
using KingArt.Selection;

namespace Dow4Fix.Responsive.Diagnostics
{
    /// <summary>
    /// Per-battle-frame heartbeat for the hang detector, frame-time telemetry, and the one-time 1.0 conflict check.
    /// Hooks SelectionManager.UpdateSelection() [V], the same target 1.0 ran in every match. Reads no game objects.
    /// </summary>
    internal static class HeartbeatPatches
    {
        private static bool _conflictChecked;

        [HarmonyPatch(typeof(SelectionManager), "UpdateSelection")]
        [HarmonyPrefix]
        private static void UpdateSelectionPrefix()
        {
            try
            {
                long now = Clock.Now;
                HangDetector.Beat();
                Telemetry.OnFrame(now);
                if (!_conflictChecked)
                {
                    _conflictChecked = true;
                    if (Plugin.OldPluginLoaded())
                    {
                        Features.DisableAllForConflict();
                        Plugin.L.LogError("Instant Selection 1.0 (Dow4Fix.InstantSelection.dll) is also loaded. Both patch the same methods, " +
                                          "so this plugin has turned itself off. Move one of them out of BepInEx/plugins.");
                    }
                }
            }
            catch { /* telemetry must never break the game */ }
        }
    }
}
