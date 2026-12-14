using System;
using System.Threading;

namespace Dow4Fix.Responsive.Core
{
    internal enum Feature { Selection = 0, AttackMove = 1, Panel = 2, BufferControl = 3, BufferObserve = 4, Watchdog = 5, MoveProbe = 6, Lifecycle = 7,
        Trace = 8, InputProbe = 9, MarkerProbe = 10, InstantMarker = 11, Shadow = 12, MoveOnPress = 13, Pipeline = 14, FrameQueue = 15 }

    /// <summary>
    /// Independent kill switches. Every patch body checks its feature first and wraps its work in try/catch;
    /// an exception turns that feature off for the rest of the session and is logged once.
    /// Other features keep running.
    /// </summary>
    internal static class Features
    {
        private static readonly int[] _on = new int[16];
        private static readonly int[] _failed = new int[16];
        private static int _conflict;

        public static bool On(Feature f) => Volatile.Read(ref _on[(int)f]) == 1 && Volatile.Read(ref _conflict) == 0;

        public static void Enable(Feature f, bool on) => Volatile.Write(ref _on[(int)f], on ? 1 : 0);

        public static bool HasFailed(Feature f) => Volatile.Read(ref _failed[(int)f]) == 1;

        /// <summary>Another responsiveness plugin is patching the same methods: stop all of ours.</summary>
        public static void DisableAllForConflict() => Volatile.Write(ref _conflict, 1);
        public static bool Conflict => Volatile.Read(ref _conflict) == 1;

        public static void Fail(Feature f, string where, Exception e)
        {
            Volatile.Write(ref _on[(int)f], 0);
            if (Interlocked.Exchange(ref _failed[(int)f], 1) == 0)
            {
                try { Plugin.L.LogError(f + " turned off for this session after an error in " + where + ": " + e); }
                catch { /* logging must never throw into the game */ }
            }
        }
    }
}
