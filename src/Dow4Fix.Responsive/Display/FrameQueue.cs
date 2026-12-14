using System;
using System.Runtime.CompilerServices;
using Dow4Fix.Responsive.Core;
using UnityEngine;

namespace Dow4Fix.Responsive.Display
{
    /// <summary>
    /// 3.2.4, EXPERIMENTAL, off by default ([Display] MaxQueuedFrames = 0).
    /// Sets Unity's QualitySettings.maxQueuedFrames: how many frames the CPU may prepare ahead of the GPU.
    /// A lower value can remove up to one frame of display delay, but can lower FPS on a CPU- or GPU-bound PC.
    /// Client display setting only: no game files, no simulation, no network. Runs on the main thread from the
    /// per-frame hook, checks at most once per second, and gives up (logged) if the game keeps resetting it.
    /// </summary>
    internal static class FrameQueue
    {
        internal static int Configured;
        private static int _original = int.MinValue, _applied, _reapplies, _lastSeen = int.MinValue;
        private static long _lastCheck;
        private static bool _gaveUpLogged;

        internal static bool On => Features.On(Feature.FrameQueue);

        internal static void Frame(long now)
        {
            if (!On) return;
            if (_lastCheck != 0 && Clock.ToMs(now - _lastCheck) < 1000) return;
            _lastCheck = now;
            try { Frame_Body(); }
            catch (Exception e) { Features.Fail(Feature.FrameQueue, "frame queue", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Frame_Body()
        {
            int cur = QualitySettings.maxQueuedFrames;
            if (_original == int.MinValue)
            {
                _original = cur;
                Plugin.L.LogInfo("[display] frames queued ahead: game value " + cur + ", configured " + Configured +
                                 " (graphics API " + SystemInfo.graphicsDeviceType + ")");
            }
            else if (_applied > 0 && cur != Configured && cur != _lastSeen) _reapplies++;   // the game changed it back
            _lastSeen = cur;

            int set = FrameQueueRules.Decide(Configured, cur, _reapplies);
            if (set >= 0)
            {
                QualitySettings.maxQueuedFrames = set;
                int back = QualitySettings.maxQueuedFrames;
                _lastSeen = back;
                if (back != set) _reapplies = FrameQueueRules.MaxReapplies;   // not accepted: stop retrying
                if (_applied++ == 0)
                    Plugin.L.LogInfo("[display] frames queued ahead set " + cur + " -> " + set + ", read back " + back +
                                     (back == set ? "" : " (the graphics driver or API did not accept it)"));
            }
            else if (_reapplies >= FrameQueueRules.MaxReapplies && !_gaveUpLogged)
            {
                _gaveUpLogged = true;
                Plugin.L.LogWarning("[display] the game keeps resetting frames queued ahead (now " + cur + "); the plugin stopped changing it.");
            }
        }

        internal static string Summary()
        {
            if (!On && !Features.HasFailed(Feature.FrameQueue)) return "";
            return " frameQueue{configured=" + Configured + " game=" + (_original == int.MinValue ? "?" : _original.ToString()) +
                   " now=" + (_lastSeen == int.MinValue ? "?" : _lastSeen.ToString()) + " applied=" + _applied +
                   " gameResets=" + _reapplies + (Features.HasFailed(Feature.FrameQueue) ? " failed" : "") + "}";
        }
    }
}
