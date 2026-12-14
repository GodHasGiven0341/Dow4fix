using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Dow4Fix.Responsive.Core;
using HarmonyLib;
using KingArt.Cursor;
using KingArt.Input.InputModes;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Dow4Fix.Responsive.Input
{
    /// <summary>
    /// 3.2 "Move on press" (OFF by default).
    ///
    /// Measured in 3.1 (417 orders): the game sends a move order when the right mouse button is RELEASED,
    /// on average about 84 ms after the press. This option sends the order on the PRESS instead, by running the
    /// game's own right-button handler of the unit-movement input mode with the release arguments at that moment.
    /// The game builds the order itself (target, position, queue modifier, selection): nothing is invented or changed.
    ///
    /// Game code used (all present in game 1.0.7, see docs/MOVEONPRESS.md):
    ///   KingArt.Input.InputModes.UnitMovementInputMode._Activate_b__1_0(bool value, bool handled)  input-binding delegate
    ///   KingArt.Cursor.CursorManager.SetState(CursorState)                                         the cursor the game shows
    ///   UnityEngine.InputSystem.Mouse.current.position                                             screen position
    ///
    /// Rules (any doubt = the game's normal behaviour):
    ///   Press:   only if the press was not already handled by another input handler, the game currently shows the
    ///            plain Movement cursor (not Attack, Melee, Enter, Heal...), and the call actually sent a command.
    ///   Release: skipped ONLY if the press already sent the order, the release was not handled by another input handler
    ///            (attack box / attack click), and the mouse has not moved more than MaxMovePixels since the press.
    ///            Otherwise the game handles the release exactly as normal.
    /// Known trade-off: when you press on open ground and then drag an ATTACK BOX, the units already received the
    /// move from the press and walk toward that point until you release; the attack box then replaces it.
    /// </summary>
    internal static class MoveOnPress
    {
        [ThreadStatic] private static bool _synthetic;
        /// <summary>True while the mod is running the game's release handler for a press (trace probes ignore it).</summary>
        internal static bool InSynthetic => _synthetic;

        private static int _cursor = -1;                       // last CursorState the game set
        private static bool _pending;                          // the current press already sent its order
        private static Vector2 _pressPos;
        private static bool _pressResult;
        private static long _pressTs;

        internal static HashSet<int> AllowedCursorStates = new HashSet<int> { (int)CursorState.Movement };
        internal static float MaxMovePixels = 8f;

        // Counters (summary).
        internal static int QueuedLeft, QueueReadErrors, AttackBoxReleases;
        private static UnitAttackInputMode _attack;            // the game's attack-click / attack-box handler (3.2.1)
        private static bool _queueKey;                         // queue modifier as reported to BattleInput.HandleQueueOrder
        internal static bool SkipQueued = true;
        internal static int Presses, Issued, NoCommand, NotAllowedCursor, PressHandled, NoMouse,
                            ReleaseSkipped, ReleaseMoved, ReleaseHandled, ReleaseStale, CursorUpdates;
        private static double _holdSumMs; private static int _holdN;
        private static readonly int[] _cursorAtPress = new int[64];
        private static int _logged;

        internal static void AttackModePrefix(UnitAttackInputMode inst) { _attack = inst; }
        internal static void QueueKeyPrefix(bool value) { _queueKey = value; }

        /// <summary>The game's own queue state (Shift / waypoint mode) right now. Errors count as queued (game handles it).</summary>
        private static bool QueuedNow()
        {
            if (_queueKey) return true;
            var a = _attack;
            if (a == null) return false;
            try { var bi = a._battleInput; return bi != null && bi.QueueOrder; }
            catch { QueueReadErrors++; return true; }
        }

        internal static void Configure(string allowedStates, float maxMovePixels)
        {
            var set = new HashSet<int>();
            foreach (var raw in (allowedStates ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (Enum.TryParse<CursorState>(raw.Trim(), true, out var s)) set.Add((int)s);
                else Plugin.L.LogWarning("[move-on-press] unknown cursor state '" + raw + "' in CursorStates (ignored)");
            }
            if (set.Count == 0) set.Add((int)CursorState.Movement);
            AllowedCursorStates = set;
            MaxMovePixels = Math.Max(1f, Math.Min(100f, maxMovePixels));
        }

        // ---------------- cursor ----------------

        internal static void CursorSetStatePrefix(CursorState state)
        {
            Volatile.Write(ref _cursor, (int)state);
            CursorUpdates++;
        }

        // ---------------- press ----------------

        internal static void LambdaPostfix(UnitMovementInputMode inst, bool value, bool handled)
        {
            if (!value || _synthetic || !Features.On(Feature.MoveOnPress)) return;
            try { Press_Body(inst, handled); }
            catch (Exception e) { _pending = false; _synthetic = false; Features.Fail(Feature.MoveOnPress, "press", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Press_Body(UnitMovementInputMode inst, bool handled)
        {
            _pending = false;                                   // a press always starts a fresh gesture
            Presses++;
            int cs = Volatile.Read(ref _cursor);
            if (cs >= 0 && cs < _cursorAtPress.Length) _cursorAtPress[cs]++;
            var mouse = Mouse.current;
            switch (MoveOnPressRules.OnPress(handled, cs, AllowedCursorStates, mouse != null, SkipQueued && QueuedNow()))
            {
                case MoveOnPressRules.Press.AlreadyHandled: PressHandled++; return;
                case MoveOnPressRules.Press.Queued: QueuedLeft++; return;
                case MoveOnPressRules.Press.CursorNotAllowed: NotAllowedCursor++; return;
                case MoveOnPressRules.Press.NoMouse: NoMouse++; return;
            }
            Vector2 pos = mouse.position.ReadValue();

            long before = Interlocked.Read(ref Movement.MoveProbePatches.TotalRequests);
            long t = Clock.Now;
            bool r;
            _synthetic = true;
            try { r = inst._Activate_b__1_0(false, false); }   // the game's own release handling, now
            finally { _synthetic = false; }

            if (Interlocked.Read(ref Movement.MoveProbePatches.TotalRequests) == before)
            {
                NoCommand++;                                    // nothing was sent: the real release must run normally
                return;
            }
            Issued++;
            _pending = true; _pressPos = pos; _pressResult = r; _pressTs = t;
            if (_logged < 3)
            {
                _logged++;
                Plugin.L.LogInfo("[move-on-press] order sent on press #" + _logged + " (cursor " + (CursorState)cs + ", screen " +
                                 pos.x.ToString("0") + "," + pos.y.ToString("0") + ")");
            }
        }

        // ---------------- release ----------------

        /// <summary>Returns false to skip the game's release handling (only when the press already sent this exact order).</summary>
        internal static bool LambdaPrefix(bool value, bool handled, ref bool result)
        {
            if (value || _synthetic || !_pending) return true;
            _pending = false;
            if (!Features.On(Feature.MoveOnPress)) return true;
            try { return Release_Body(handled, ref result); }
            catch (Exception e) { Features.Fail(Feature.MoveOnPress, "release", e); return true; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool Release_Body(bool handled, ref bool result)
        {
            double held = Clock.ToMs(Clock.Now - _pressTs);
            _holdSumMs += held; _holdN++;
            try { var a = _attack; if (a != null && a.Dragging) AttackBoxReleases++; } catch { }
            var mouse = Mouse.current;
            Vector2 d = mouse != null ? mouse.position.ReadValue() - _pressPos : Vector2.zero;
            switch (MoveOnPressRules.OnRelease(true, handled, held, mouse != null, d.x, d.y, MaxMovePixels))
            {
                case MoveOnPressRules.Release.SkipAlreadySent: break;
                case MoveOnPressRules.Release.RunGameHandled: ReleaseHandled++; return true;   // attack box / attack click: the game decides
                case MoveOnPressRules.Release.RunGameMoved: ReleaseMoved++; return true;       // moved: the game handles the release
                case MoveOnPressRules.Release.RunGameStale: ReleaseStale++; return true;
                default: NoMouse++; return true;
            }
            ReleaseSkipped++;
            result = _pressResult;
            return false;                                                 // same spot: the order is already on its way
        }

        internal static void ResetMatch() { _pending = false; _attack = null; _queueKey = false; }

        internal static string Summary()
        {
            if (!Features.On(Feature.MoveOnPress) && Presses == 0) return "";
            var cur = new System.Text.StringBuilder();
            for (int i = 0; i < _cursorAtPress.Length; i++)
                if (_cursorAtPress[i] > 0) cur.Append(cur.Length == 0 ? "" : ",").Append((CursorState)i).Append('=').Append(_cursorAtPress[i]);
            return " moveOnPress{on=" + Features.On(Feature.MoveOnPress) + " presses=" + Presses + " sentOnPress=" + Issued +
                   " queuedLeftToGame=" + QueuedLeft + (QueueReadErrors > 0 ? " queueReadErrors=" + QueueReadErrors : "") +
                   " noCommand=" + NoCommand + " cursorNotAllowed=" + NotAllowedCursor + " pressHandled=" + PressHandled + " noMouse=" + NoMouse +
                   " release[skipped/moved/handledByGame/stale]=" + ReleaseSkipped + "/" + ReleaseMoved + "/" + ReleaseHandled + "/" + ReleaseStale +
                   " attackBoxAfterEarlyMove=" + AttackBoxReleases +
                   " avgHoldSavedMs=" + (_holdN == 0 ? "-" : (_holdSumMs / _holdN).ToString("0")) +
                   " cursorAtPress[" + cur + "] cursorUpdates=" + CursorUpdates + "}";
        }
    }

    /// <summary>3.2 hook group: the cursor state the game shows (read-only).</summary>
    internal static class CursorStatePatches
    {
        [HarmonyPatch(typeof(CursorManager), "SetState")]
        [HarmonyPrefix]
        private static void Prefix(CursorState state) => MoveOnPress.CursorSetStatePrefix(state);
    }

    /// <summary>3.2.1 hook group (read-only): the attack handler instance and the queue modifier key.</summary>
    internal static class QueueStatePatches
    {
        [HarmonyPatch(typeof(UnitAttackInputMode), "HandlePointerButton")]
        [HarmonyPrefix]
        private static void AttackPrefix(UnitAttackInputMode __instance) => MoveOnPress.AttackModePrefix(__instance);

        [HarmonyPatch(typeof(BattleInput), "HandleQueueOrder")]
        [HarmonyPrefix]
        private static void QueuePrefix(bool value) => MoveOnPress.QueueKeyPrefix(value);
    }

    /// <summary>3.2 hook group: right-button input binding of the unit-movement input mode.</summary>
    internal static class MoveOnPressPatches
    {
        [HarmonyPatch(typeof(UnitMovementInputMode), "_Activate_b__1_0")]
        [HarmonyPrefix]
        private static bool Prefix(bool value, bool handled, ref bool __result) => MoveOnPress.LambdaPrefix(value, handled, ref __result);

        [HarmonyPatch(typeof(UnitMovementInputMode), "_Activate_b__1_0")]
        [HarmonyPostfix]
        private static void Postfix(UnitMovementInputMode __instance, bool value, bool handled) => MoveOnPress.LambdaPostfix(__instance, value, handled);
    }
}
