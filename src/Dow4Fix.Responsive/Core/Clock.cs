using System.Diagnostics;

namespace Dow4Fix.Responsive.Core
{
    /// <summary>Monotonic time source (Stopwatch / QueryPerformanceCounter). Never wall-clock.</summary>
    internal static class Clock
    {
        private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;
        private static readonly double TicksToSec = 1.0 / Stopwatch.Frequency;

        public static long Now => Stopwatch.GetTimestamp();

        public static double MsSince(long timestamp) => (Stopwatch.GetTimestamp() - timestamp) * TicksToMs;

        public static double ToMs(long ticks) => ticks * TicksToMs;

        public static double ToSec(long ticks) => ticks * TicksToSec;

        public static long FromMs(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);
    }
}
