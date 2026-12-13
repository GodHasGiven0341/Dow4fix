using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using KingArt.KaosClient.Public.Clients;
using KingArt.KaosClient.Public.Ping;
using KingArt.OnlineServices.ClientApi.SignalR;
using KingArt.UI.DataBindingItems.LobbyBrowser;
using Il2CppDict = Il2CppSystem.Collections.Generic.Dictionary<string, int>;

namespace Dow4Fix.RegionInfo
{
    /// <summary>One switch per hook: a hook that throws is turned off after logging once, the others keep running.</summary>
    internal static class Guard
    {
        private static readonly HashSet<string> Failed = new HashSet<string>();

        internal static bool Off(string name) { lock (Failed) return Failed.Contains(name); }

        internal static void Fail(string name, Exception e)
        {
            lock (Failed) { if (!Failed.Add(name)) return; }
            Plugin.L.LogWarning("[region] " + name + " failed and is now off for this session (nothing else affected): " + e);
        }

        /// <summary>Copy a game dictionary (region -> ms) into managed lists. Pure reads.</summary>
        internal static void Copy(Il2CppDict d, List<string> keys, List<int> ms)
        {
            if (d == null) return;
            foreach (var kv in d) { keys.Add(kv.Key); ms.Add(kv.Value); }
        }

        internal static string Format(List<string> keys, List<int> ms)
        {
            if (keys.Count == 0) return "(empty)";
            var parts = new string[keys.Count];
            for (int i = 0; i < keys.Count; i++) parts[i] = keys[i] + "=" + (RegionState.Usable(ms[i]) ? ms[i] + "ms" : "no answer (" + ms[i] + ")");
            return string.Join(", ", parts);
        }
    }

    /// <summary>
    /// The game's own region ping measurement (KingArt.KaosClient.Public.Ping.PingWorker).
    /// GetPingAverages() returns region key -> average ms; it has several callers in the game, so it is a real function
    /// that a hook can reach. ExecutePing(regionKey) runs once per ping and is only used to learn which worker object to read.
    /// </summary>
    internal static class PingPatches
    {
        internal static PingWorker Worker;     // the game's worker object; only ever read from
        private static IntPtr _workerPtr;

        internal static void Remember(PingWorker w)
        {
            if (w == null) return;
            IntPtr p = Il2CppInterop.Runtime.IL2CPP.Il2CppObjectBaseToPtr(w);
            if (p == _workerPtr) return;
            _workerPtr = p;
            Worker = w;
            Plugin.L.LogInfo("[region] the game's region pinger is running.");
        }

        [HarmonyPatch(typeof(PingWorker), "GetPingAverages")]
        [HarmonyPostfix]
        private static void AveragesPostfix(PingWorker __instance, Il2CppDict __result)
        {
            if (Guard.Off("GetPingAverages")) return;
            try { AveragesPostfix_Body(__instance, __result); }
            catch (Exception e) { Guard.Fail("GetPingAverages", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AveragesPostfix_Body(PingWorker worker, Il2CppDict result)
        {
            Remember(worker);
            var keys = new List<string>(); var ms = new List<int>();
            Guard.Copy(result, keys, ms);
            RegionState.StorePings(keys, ms);
        }

        [HarmonyPatch(typeof(PingWorker), "ExecutePing")]
        [HarmonyPostfix]
        private static void ExecutePingPostfix(PingWorker __instance)
        {
            if (Guard.Off("ExecutePing")) return;
            try { ExecutePing_Body(__instance); }
            catch (Exception e) { Guard.Fail("ExecutePing", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ExecutePing_Body(PingWorker worker) => Remember(worker);

        /// <summary>Main thread, every couple of seconds: ask the worker for its current averages (same call the game makes).</summary>
        internal static void Poll()
        {
            if (Guard.Off("Poll")) return;
            var w = Worker;
            if (w == null) return;
            try { Poll_Body(w); }
            catch (Exception e) { Guard.Fail("Poll", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Poll_Body(PingWorker w)
        {
            var d = w.GetPingAverages();       // our postfix above stores the result
            if (d == null) return;
        }
    }

    /// <summary>
    /// The lobby connection (KingArt.KaosClient.Public.Clients.LobbyClient).
    ///   OnClientPingMapRequested(): the lobby server asks this client for its ping map; the return value is what is sent.
    ///   OnGameStartRequested(GameStartParameters): the lobby server announces the match, including ServerRegion.
    /// Both are invoked through server callbacks (no direct callers), so a hook can reach them.
    /// </summary>
    internal static class LobbyPatches
    {
        [HarmonyPatch(typeof(LobbyClient), "OnClientPingMapRequested")]
        [HarmonyPostfix]
        private static void PingMapPostfix(Il2CppDict __result)
        {
            if (Guard.Off("OnClientPingMapRequested")) return;
            try { PingMap_Body(__result); }
            catch (Exception e) { Guard.Fail("OnClientPingMapRequested", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PingMap_Body(Il2CppDict result)
        {
            var keys = new List<string>(); var ms = new List<int>();
            Guard.Copy(result, keys, ms);
            Plugin.L.LogInfo("[region] ping report sent to the lobby server: " + Guard.Format(keys, ms));
            RegionState.StorePings(keys, ms);
        }

        [HarmonyPatch(typeof(LobbyClient), "OnGameStartRequested")]
        [HarmonyPrefix]
        private static void GameStartPrefix(GameStartParameters parameters)
        {
            if (Guard.Off("OnGameStartRequested")) return;
            try { GameStart_Body(parameters); }
            catch (Exception e) { Guard.Fail("OnGameStartRequested", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void GameStart_Body(GameStartParameters p)
        {
            if (p == null) return;
            string region = p.ServerRegion;
            RegionState.SetChosen(region);
            int ping = RegionState.PingFor(region);
            Plugin.L.LogInfo("[region] MATCH SERVER: " + region + " = " + RegionState.Name(region) +
                             " | your measured ping there: " + (ping > 0 ? ping + " ms" : "unknown") +
                             " | your ping to every region: " + RegionState.FormatPings() +
                             " | " + RegionState.LobbyColumnSummary());
        }
    }

    /// <summary>
    /// The lobby browser's hidden "Ping" column (LobbyBrowserSlotViewModel.Ping). Read-only probe: records whether the game
    /// ever puts a value in it. If its setter was merged into its callers by the compiler the count simply stays 0.
    /// </summary>
    internal static class BrowserPatches
    {
        [HarmonyPatch(typeof(LobbyBrowserSlotViewModel), "set_Ping")]
        [HarmonyPostfix]
        private static void SetPingPostfix(string value)
        {
            if (Guard.Off("LobbyPing")) return;
            try { RegionState.NoteLobbyPing(value); }
            catch (Exception e) { Guard.Fail("LobbyPing", e); }
        }
    }
}
