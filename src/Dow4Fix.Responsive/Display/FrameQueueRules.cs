namespace Dow4Fix.Responsive.Display
{
    /// <summary>Pure decision logic for the frame-queue option (unit tested offline).</summary>
    internal static class FrameQueueRules
    {
        /// <summary>Re-applications after which the plugin stops (the game keeps setting its own value back).</summary>
        internal const int MaxReapplies = 5;

        /// <summary>
        /// Value to write, or -1 for "leave it". configured 0 = option off. Only 1..3 are ever written.
        /// reapplies = how many times the game has already changed our value back.
        /// </summary>
        internal static int Decide(int configured, int current, int reapplies)
        {
            if (configured < 1 || configured > 3) return -1;
            if (current == configured) return -1;
            if (reapplies >= MaxReapplies) return -1;
            return configured;
        }
    }
}
