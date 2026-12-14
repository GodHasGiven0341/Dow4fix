using System.Collections.Generic;

namespace Dow4Fix.Responsive.Input
{
    /// <summary>Game-independent decisions of Move on press (unit tested offline).</summary>
    internal static class MoveOnPressRules
    {
        internal enum Press { Send, AlreadyHandled, CursorNotAllowed, NoMouse, Queued }
        internal enum Release { RunGame, SkipAlreadySent, RunGameHandled, RunGameMoved, RunGameStale, RunGameNoMouse }

        internal const double StaleMs = 10000;

        internal static Press OnPress(bool handled, int cursor, ICollection<int> allowed, bool haveMouse, bool queued = false)
        {
            if (handled) return Press.AlreadyHandled;
            if (queued) return Press.Queued;            // 3.2.1: waypoint (queued) orders are left to the game
            if (cursor < 0 || allowed == null || !allowed.Contains(cursor)) return Press.CursorNotAllowed;
            if (!haveMouse) return Press.NoMouse;
            return Press.Send;
        }

        /// <summary>Only <see cref="Release.SkipAlreadySent"/> skips the game's release handling.</summary>
        internal static Release OnRelease(bool pending, bool handled, double heldMs, bool haveMouse, float dx, float dy, float maxMovePixels)
        {
            if (!pending) return Release.RunGame;
            if (handled) return Release.RunGameHandled;
            if (heldMs > StaleMs || heldMs < 0) return Release.RunGameStale;
            if (!haveMouse) return Release.RunGameNoMouse;
            if (dx * dx + dy * dy > maxMovePixels * maxMovePixels) return Release.RunGameMoved;
            return Release.SkipAlreadySent;
        }
    }
}
