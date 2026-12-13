using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace Dow4Fix.RegionInfo
{
    /// <summary>
    /// Read-only server-region information for Dawn of War IV multiplayer.
    ///
    /// Shows (on screen and in LogOutput.log):
    ///   - your game's own ping measurement to every server region (the numbers it reports to the lobby server),
    ///   - the server region the lobby server picked when a match starts, and your measured ping to it,
    ///   - whether the game's hidden "Ping" column in the lobby browser ever receives a value.
    ///
    /// It never changes what the game measures, sends or decides: every hook is a prefix/postfix that only reads.
    /// Independent of Dow4Fix.Responsive; delete Dow4Fix.RegionInfo.dll to remove it.
    /// </summary>
    [BepInPlugin(Guid, PluginName, PluginVersion)]
    public sealed class Plugin : BasePlugin
    {
        public const string Guid = "dow4fix.regioninfo";
        public const string PluginName = "Dow4Fix RegionInfo";
        public const string PluginVersion = "1.0.0";

        internal static ManualLogSource L;

        internal static ConfigEntry<bool> OverlayEnabled;
        internal static ConfigEntry<string> ToggleKey;
        internal static ConfigEntry<int> OverlayX;
        internal static ConfigEntry<int> OverlayY;
        internal static ConfigEntry<bool> LogLobbyPingColumn;

        public override void Load()
        {
            L = Log;
            try
            {
                OverlayEnabled = Config.Bind("Overlay", "Enabled", true,
                    "Show the small region/ping panel on screen. The panel only displays information; it changes nothing.");
                ToggleKey = Config.Bind("Overlay", "ToggleKey", "F8",
                    "Key that hides/shows the panel while playing (a Unity KeyCode name, e.g. F8, F9, Insert).");
                OverlayX = Config.Bind("Overlay", "X", -1,
                    "Left edge of the panel in pixels. -1 = centred horizontally.");
                OverlayY = Config.Bind("Overlay", "Y", 4,
                    "Top edge of the panel in pixels.");
                LogLobbyPingColumn = Config.Bind("Diagnostics", "LogLobbyPingColumn", true,
                    "Write to the log whether the game's hidden lobby-browser Ping column receives values (read-only).");
            }
            catch (Exception e)
            {
                L.LogError("Could not read configuration; plugin not started: " + e);
                return;
            }

            bool ping = TryPatch(typeof(PingPatches), "ping");
            bool lobby = TryPatch(typeof(LobbyPatches), "lobby");
            bool browser = LogLobbyPingColumn.Value && TryPatch(typeof(BrowserPatches), "browser");
            bool overlay = OverlayEnabled.Value && TryAddOverlay();

            L.LogInfo(PluginName + " " + PluginVersion + " ready (read-only). pingHooks=" + ping + " lobbyHooks=" + lobby +
                      " lobbyBrowserProbe=" + browser + " overlay=" + overlay +
                      (overlay ? " (toggle key " + ToggleKey.Value + ")" : ""));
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
                L.LogError("Could not install " + name + " hooks (game update?). That part is off: " + e);
                return false;
            }
        }

        private bool TryAddOverlay()
        {
            // The overlay is a small Unity component injected into the game. If anything about that fails
            // (including a missing method at JIT time) the rest of the plugin keeps working.
            try { AddOverlay_Body(); return true; }
            catch (Exception e)
            {
                L.LogError("Could not create the on-screen panel; region info will still be written to the log: " + e);
                return false;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void AddOverlay_Body()
        {
            AddComponent<RegionOverlay>();
        }
    }
}
