using System;
using System.Threading;
using Dow4Fix.Responsive.Core;

namespace Dow4Fix.Responsive.Diagnostics
{
    /// <summary>
    /// Detects a frozen game from outside the game's threads.
    ///
    /// A plain .NET background thread checks a heartbeat that the main thread updates every battle frame
    /// (SelectionManager.UpdateSelection, and PlaybackBuffer.UpdateRemote if the monitor is installed).
    /// If the heartbeat stops for 3 s / 10 s / 30 s it logs, and says whether the main thread was inside
    /// this plugin's code at that moment ("breadcrumb"). That answers "did the mod freeze the game?"
    /// directly the next time a freeze happens.
    ///
    /// It never calls into the game or IL2CPP: it only reads two numbers and a string set by the hooks.
    /// Leaving a battle also stops the heartbeat, so a report right after a match ends is expected; the
    /// lifecycle hooks (if installed) pause the detector at match end to avoid that.
    /// </summary>
    internal static class HangDetector
    {
        private static long _heartbeat;      // Clock timestamp of last main-thread heartbeat, 0 = paused
        private static int _mainThreadId;
        private static volatile string _inside; // plugin hook currently running on the main thread, or null
        private static long _lastExit;
        private static Thread _thread;
        private static bool _enabled;

        public static void Start()
        {
            if (_thread != null) return;
            _enabled = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "Dow4Fix.HangDetector", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }

        /// <summary>Main thread finished (or is in) a battle frame.</summary>
        public static void Beat()
        {
            if (!_enabled) return;
            if (_mainThreadId == 0) _mainThreadId = Environment.CurrentManagedThreadId;
            if (Environment.CurrentManagedThreadId == _mainThreadId) Interlocked.Exchange(ref _heartbeat, Clock.Now);
        }

        /// <summary>Leaving a battle: stop watching until the next battle frame.</summary>
        public static void Pause() => Interlocked.Exchange(ref _heartbeat, 0);

        public static void Enter(string where)
        {
            if (_enabled && Environment.CurrentManagedThreadId == _mainThreadId) _inside = where;
        }

        public static void Exit()
        {
            if (_enabled && Environment.CurrentManagedThreadId == _mainThreadId)
            {
                _inside = null;
                Interlocked.Exchange(ref _lastExit, Clock.Now);
            }
        }

        private static void Loop()
        {
            int level = 0; // 0 none, 1 = 3 s reported, 2 = 10 s, 3 = 30 s
            long frozenSince = 0;
            while (true)
            {
                try
                {
                    Thread.Sleep(500);
                    long hb = Interlocked.Read(ref _heartbeat);
                    if (hb == 0) { level = 0; continue; }
                    double age = Clock.MsSince(hb);
                    if (age < 3000)
                    {
                        if (level > 0)
                            Plugin.L.LogWarning("[watchdog] battle frames resumed after about " + Clock.MsSince(frozenSince).ToString("0") + " ms without one.");
                        level = 0;
                        continue;
                    }
                    int want = age >= 30000 ? 3 : age >= 10000 ? 2 : 1;
                    if (want <= level) continue;
                    if (level == 0) frozenSince = hb;
                    level = want;
                    string inside = _inside;
                    long le = Interlocked.Read(ref _lastExit);
                    Plugin.L.LogWarning("[watchdog] NO BATTLE FRAME for " + (age / 1000).ToString("0.0") + " s. " +
                        (inside != null
                            ? "The main thread is INSIDE Dow4Fix code (" + inside + ") - this points at the plugin."
                            : "The main thread is NOT inside Dow4Fix code" +
                              (le != 0 ? " (plugin code last finished " + (Clock.MsSince(le) / 1000).ToString("0.0") + " s ago)" : "") +
                              ". Either the game is frozen in its own code, or the battle ended/is loading.") +
                        " Playback was " + (Telemetry.CurrentlyStalled ? "stalled." : "not reported stalled."));
                }
                catch
                {
                    // never let the detector take anything down
                }
            }
        }
    }
}
