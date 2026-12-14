using System;
using System.Collections.Generic;

namespace Dow4Fix.Responsive.Trace
{
    /// <summary>3.2.2: game-independent helpers of the pipeline probe (unit tested offline).</summary>
    internal static class PipelineRules
    {
        /// <summary>When an order was requested, relative to the player's input in that same frame.</summary>
        internal enum InputPhase { Press = 0, Release = 1, Both = 2, Neither = 3, MoveOnPress = 4, OffMainThread = 5 }
        internal static readonly string[] PhaseNames = { "press", "release", "both", "neither", "moveOnPress", "offMain" };

        internal static InputPhase Classify(bool synthetic, bool onMainThread, bool pressedThisFrame, bool releasedThisFrame)
        {
            if (synthetic) return InputPhase.MoveOnPress;
            if (!onMainThread) return InputPhase.OffMainThread;
            if (pressedThisFrame && releasedThisFrame) return InputPhase.Both;
            if (pressedThisFrame) return InputPhase.Press;
            if (releasedThisFrame) return InputPhase.Release;
            return InputPhase.Neither;
        }

        /// <summary>Unity world position of a ground marker (x, y, z) to the command's Position (X, Y).
        /// Confirmed on five logged markers in 3.2.0: command (x, -z).</summary>
        internal static void MarkerToCommand(float worldX, float worldZ, out float cmdX, out float cmdY) { cmdX = worldX; cmdY = -worldZ; }

        /// <summary>Real time by which the simulation fell behind during one rendered frame of dtMs at playback speed s
        /// (speed below 1 = the game slowed playback because the buffer ran low).</summary>
        internal static double SlowdownLossMs(double dtMs, double speed)
        {
            if (dtMs <= 0 || dtMs > 1000 || double.IsNaN(speed) || speed >= 1.0 || speed < 0) return 0;
            return dtMs * (1.0 - speed);
        }

        /// <summary>Nearest-rank percentile of a copy; NaN when empty.</summary>
        internal static double Pct(List<double> v, double p)
        {
            if (v == null || v.Count == 0) return double.NaN;
            var a = v.ToArray(); Array.Sort(a);
            int i = (int)Math.Round(p / 100.0 * (a.Length - 1));
            return a[Math.Max(0, Math.Min(a.Length - 1, i))];
        }

        internal static string Fmt(double v) => double.IsNaN(v) ? "-" : v.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
    }
}
