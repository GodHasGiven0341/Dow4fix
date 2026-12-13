using System;
using System.Runtime.CompilerServices;
using Assets.Code.Multiplayer;
using Dow4Fix.Responsive.Core;
using HarmonyLib;
using KingArt.BattleLib.Multiplayer;

namespace Dow4Fix.Responsive.Diagnostics
{
    /// <summary>
    /// Observe-only hooks that name how a match ended, so "lagged out" can be told apart from
    /// "server removed me", "connection dropped" and "desync". Nothing here changes game behaviour.
    /// Targets VERIFIED in metadata:
    ///   KingArt.BattleLib.Multiplayer.MultiplayerSystem.AddPendingLeftBattleSlot(BattleSlotId leftBattleSlot, bool canRejoin)
    ///   Assets.Code.Multiplayer.MultiplayerGameHandlerService.OnDisconnectedFromServer(string reason)
    ///   Assets.Code.Multiplayer.MultiplayerGameHandlerService.OnClientDisconnected()
    ///   Assets.Code.Multiplayer.MultiplayerGameHandlerService.MatchEnded(MatchEndedReason endedReason)
    ///     MatchEndedReason: GameFinished, Disconnected, Left
    /// The slot number itself is printed by the game's own log line
    /// "[Debug] MultiplayerSystem.AddPendingLeftBattleSlot(): N.canRejoin".
    /// </summary>
    internal static class WatchdogPatches
    {
        private static bool On => Features.On(Feature.Watchdog);

        [HarmonyPatch(typeof(MultiplayerSystem), "AddPendingLeftBattleSlot")]
        [HarmonyPrefix]
        private static void SlotLeftPrefix(bool canRejoin)
        {
            // Wrapper: a game update that renames a member makes SlotLeftPrefix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.Watchdog)) return;
            try { SlotLeftPrefix_Body(canRejoin); }
            catch (Exception e) { Features.Fail(Feature.Watchdog, "SlotLeftPrefix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SlotLeftPrefix_Body(bool canRejoin)
        {
            if (!On) return;
            try
            {
                Telemetry.SlotLeftEvents++;
                Plugin.L.LogWarning("[watchdog] the simulation processed a 'battle slot left' command from the server (canRejoin=" + canRejoin +
                                    "). Playback " + (Telemetry.CurrentlyStalled ? "WAS stalled" : "was running") +
                                    " at that moment. The game's own log line just before/after this names the slot.");
            }
            catch (Exception e) { Features.Fail(Feature.Watchdog, "MultiplayerSystem.AddPendingLeftBattleSlot", e); }
        }

        [HarmonyPatch(typeof(MultiplayerGameHandlerService), "OnDisconnectedFromServer")]
        [HarmonyPrefix]
        private static void DisconnectedPrefix(string reason)
        {
            // Wrapper: a game update that renames a member makes DisconnectedPrefix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.Watchdog)) return;
            try { DisconnectedPrefix_Body(reason); }
            catch (Exception e) { Features.Fail(Feature.Watchdog, "DisconnectedPrefix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DisconnectedPrefix_Body(string reason)
        {
            if (!On) return;
            try
            {
                Plugin.L.LogWarning("[watchdog] disconnected from the game server. Reason given by the game: '" + reason +
                                    "'. Playback " + (Telemetry.CurrentlyStalled ? "WAS stalled" : "was running") + " at that moment.");
                Telemetry.Flush();
            }
            catch (Exception e) { Features.Fail(Feature.Watchdog, "MultiplayerGameHandlerService.OnDisconnectedFromServer", e); }
        }

        [HarmonyPatch(typeof(MultiplayerGameHandlerService), "OnClientDisconnected")]
        [HarmonyPrefix]
        private static void ClientDisconnectedPrefix()
        {
            // Wrapper: a game update that renames a member makes ClientDisconnectedPrefix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.Watchdog)) return;
            try { ClientDisconnectedPrefix_Body(); }
            catch (Exception e) { Features.Fail(Feature.Watchdog, "ClientDisconnectedPrefix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ClientDisconnectedPrefix_Body()
        {
            if (!On) return;
            try { Plugin.L.LogWarning("[watchdog] the game reported OnClientDisconnected."); }
            catch (Exception e) { Features.Fail(Feature.Watchdog, "MultiplayerGameHandlerService.OnClientDisconnected", e); }
        }

        [HarmonyPatch(typeof(MultiplayerGameHandlerService), "MatchEnded")]
        [HarmonyPrefix]
        private static void MatchEndedPrefix(MatchEndedReason endedReason)
        {
            // Wrapper: a game update that renames a member makes MatchEndedPrefix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.Watchdog)) return;
            try { MatchEndedPrefix_Body(endedReason); }
            catch (Exception e) { Features.Fail(Feature.Watchdog, "MatchEndedPrefix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void MatchEndedPrefix_Body(MatchEndedReason endedReason)
        {
            if (!On) return;
            try
            {
                Plugin.L.LogInfo("[watchdog] match ended, reason: " + endedReason + ".");
                Telemetry.Flush();
            }
            catch (Exception e) { Features.Fail(Feature.Watchdog, "MultiplayerGameHandlerService.MatchEnded", e); }
        }
    }
}
