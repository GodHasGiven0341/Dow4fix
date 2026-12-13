using System;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using Dow4Fix.Responsive.Core;
using Dow4Fix.Responsive.Diagnostics;
using HarmonyLib;
using Il2CppInterop.Runtime;
using KingArt.BattleLib;
using KingArt.BattleLib.Actors;
using KingArt.BattleLib.Control.Commands;
using KingArt.BattleLib.Messages.Public;
using KingArt.Events;
using KingArt.Selection;
using Il2CppIntList = Il2CppSystem.Collections.Generic.List<int>;

namespace Dow4Fix.Responsive.Selection
{
    /// <summary>
    /// Harmony glue for selection prediction. Targets and parameter names VERIFIED against metadata:
    ///   KingArt.BattleLib.Battle.RequestSelect(SelectMode mode, List&lt;int&gt; entityIds, BattleSlotId battleSlotId)
    ///   KingArt.Selection.SelectionManager.HandleSelectionChanged(RelayMessage&lt;SelectionChangeMessage&gt; obj)
    ///   KingArt.Selection.SelectionManager.UpdateSelection()
    ///   KingArt.Selection.SelectionManager.HandleEntityRemovedMessage(RelayMessage&lt;EntityRemovedMessage&gt; message)
    ///   KingArt.Selection.SelectionManager.CleanUp(), OnMultiplayerMatchEnded(MultiplayerMatchEndedMessage message)
    ///   KingArt.BattleLib.BattleView.GetSelectionActor(int operatorId) : SelectionActor
    /// This class is always patched: UpdateSelection also drives frame-time telemetry and the conflict check.
    /// </summary>
    internal static class SelectionPatches
    {
        internal static readonly SelectionPredictor Predictor = new SelectionPredictor();

        // Per-thread: only the thread that is inside SelectionManager.UpdateSelection (the UI/main thread) can ever
        // receive a predicted actor. 1.0 used a shared static flag, so another thread (e.g. the simulation thread)
        // calling BattleView.GetSelectionActor at the same moment could have received the predicted object.
        [ThreadStatic] private static bool _inUpdateSelection;
        private static int _localOperator = int.MinValue;
        private static long _localOperatorRefreshed;
        private static bool _operatorLogged;
        private static SelectionActor _predictedActor;
        private static readonly List<int> _real = new List<int>(64);
        private static readonly List<int> _out = new List<int>(64);

        private static bool Active => Features.On(Feature.Selection);

        [HarmonyPatch(typeof(Battle), "RequestSelect")]
        [HarmonyPrefix]
        private static void RequestSelectPrefix(SelectMode mode, Il2CppIntList entityIds)
        {
            // Wrapper: a game update that renames a member makes RequestSelectPrefix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.Selection)) return;
            try { RequestSelectPrefix_Body(mode, entityIds); }
            catch (Exception e) { Features.Fail(Feature.Selection, "RequestSelectPrefix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RequestSelectPrefix_Body(SelectMode mode, Il2CppIntList entityIds)
        {
            if (!Active) return;
            try
            {
                Predictor.OnSent((int)mode, ToArray(entityIds), Clock.Now);
            }
            catch (Exception e) { Fail("Battle.RequestSelect", e); }
        }

        [HarmonyPatch(typeof(SelectionManager), "HandleSelectionChanged")]
        [HarmonyPrefix]
        private static void HandleSelectionChangedPrefix(SelectionManager __instance, RelayMessage<SelectionChangeMessage> obj)
        {
            // Wrapper: a game update that renames a member makes HandleSelectionChangedPrefix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.Selection)) return;
            try { HandleSelectionChangedPrefix_Body(__instance, obj); }
            catch (Exception e) { Features.Fail(Feature.Selection, "HandleSelectionChangedPrefix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void HandleSelectionChangedPrefix_Body(SelectionManager __instance, RelayMessage<SelectionChangeMessage> obj)
        {
            if (!Active) return;
            HangDetector.Enter("SelectionManager.HandleSelectionChanged");
            try
            {
                var msg = obj?.RelayedMessage;
                if (msg == null) return;
                int local = LocalOperator(__instance, force: _localOperator == int.MinValue);
                int op = msg.OperatorId;
                if (!_operatorLogged)
                {
                    _operatorLogged = true;
                    Plugin.L.LogInfo("First selection message this match is for operator " + op + "; local operator is " + local + ".");
                }
                if (op != local) { Telemetry.OtherOperatorMessages++; return; }

                int mode = (int)msg.SelectionMode;
                double ms = Predictor.OnConfirmed(mode, ToArray(msg.SelectedEntities), Clock.Now);
                if (Predictor.LastMismatchCmd != null && _mismatchSamples < 12)
                {
                    _mismatchSamples++;
                    Plugin.L.LogInfo("[selection-sample " + _mismatchSamples + "/12] mode=" + (SelectMode)mode + ": " + Predictor.LastMismatchKind +
                                     ". command ids=" + Ids(Predictor.LastMismatchCmd) + " message ids=" + Ids(Predictor.LastMismatchMsg));
                }
                if (ms >= 0 && Settings.VerbosityValue == Verbosity.Detailed)
                    Telemetry.Event("select confirmed mode=" + mode + " ms=" + ms.ToString("0"));
            }
            catch (Exception e) { Fail("SelectionManager.HandleSelectionChanged", e); }
            finally { HangDetector.Exit(); }
        }

        internal static void OnEntityRemoved(RelayMessage<EntityRemovedMessage> message)
        {
            if (!Active || Predictor.PendingCount == 0) return;
            try
            {
                var m = message?.RelayedMessage;
                if (m != null) Predictor.OnEntityRemoved(m.EntityId);
            }
            catch (Exception e) { Fail("SelectionManager.HandleEntityRemovedMessage", e); }
        }

        [HarmonyPatch(typeof(SelectionManager), "UpdateSelection")]
        [HarmonyPrefix]
        private static void UpdateSelectionPrefix(SelectionManager __instance)
        {
            // Wrapper: a game update that renames a member makes UpdateSelectionPrefix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.Selection)) return;
            try { UpdateSelectionPrefix_Body(__instance); }
            catch (Exception e) { Features.Fail(Feature.Selection, "UpdateSelectionPrefix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UpdateSelectionPrefix_Body(SelectionManager __instance)
        {
            _inUpdateSelection = false;
            if (!Active) return;
            bool pending = Predictor.PendingCount > 0;
            if (!pending) return; // nothing to show or capture: touch nothing (also during loading)
            long now = Clock.Now;
            HangDetector.Enter("SelectionManager.UpdateSelection (selection)");
            try
            {
                // Looked up only while one of our commands is in flight, i.e. never during scene setup.
                LocalOperator(__instance, force: false);
                if (pending)
                {
                    double timeout = Predictor.TimeoutMs(2000, Settings.Clamp(Settings.PendingTimeoutMs, 500, 10000), Settings.AdaptiveTimeout.Value);
                    int expired = Predictor.Expire(now, timeout);
                    if (expired > 0) Telemetry.Event(expired + " select command(s) expired after " + timeout.ToString("0") + " ms");
                }
                _inUpdateSelection = true; // thread-local: only this thread, only during this UpdateSelection
            }
            catch (Exception e) { Fail("SelectionManager.UpdateSelection", e); }
            finally { HangDetector.Exit(); }
        }

        [HarmonyPatch(typeof(SelectionManager), "UpdateSelection")]
        [HarmonyPostfix]
        private static void UpdateSelectionPostfix() => _inUpdateSelection = false;

        [HarmonyPatch(typeof(BattleView), "GetSelectionActor")]
        [HarmonyPostfix]
        private static void GetSelectionActorPostfix(int operatorId, ref SelectionActor __result)
        {
            // Wrapper: a game update that renames a member makes GetSelectionActorPostfix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.Selection)) return;
            try { GetSelectionActorPostfix_Body(operatorId, ref __result); }
            catch (Exception e) { Features.Fail(Feature.Selection, "GetSelectionActorPostfix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void GetSelectionActorPostfix_Body(int operatorId, ref SelectionActor __result)
        {
            // Thread-local guard first: only the thread inside UpdateSelection, only for the local operator.
            // (1.0 replaced the actor for every operator; a co-op partner's selection is never touched.)
            if (!_inUpdateSelection || !Active || __result == null || operatorId != _localOperator) return;
            if (Predictor.PendingCount > 0) PredictInto(ref __result);
        }

        private static void PredictInto(ref SelectionActor __result)
        {
            HangDetector.Enter("BattleView.GetSelectionActor");
            try
            {
                var real = __result;
                Predictor.MarkShown(Clock.Now); // the UI is about to get the predicted state (or an identical real one)
                _real.Clear();
                var ids = real.SelectedEntities;
                if (ids != null) { int n = ids.Count; for (int i = 0; i < n; i++) _real.Add(ids[i]); }

                if (!Predictor.Predict(_real, real.MainSelection, Settings.PredictMainSelection.Value, _out, out int main))
                    return; // prediction equals the simulation's state: leave the game's object alone

                if (_predictedActor == null)
                {
                    // SelectionActor has exactly three instance fields [V]: SelectedEntities, MainSelection, _operatorSelection.
                    // The copy is allocated without running the constructor (whose only argument is the simulation's
                    // OperatorSelection) and then every field is set, so it is field-for-field what a constructed actor
                    // holds. It is never registered with the battle; only this postfix hands it out, only to the
                    // local operator's UpdateSelection on the thread running it.
                    _predictedActor = new SelectionActor(IL2CPP.il2cpp_object_new(Il2CppClassPointerStore<SelectionActor>.NativeClassPtr));
                    _predictedActor.SelectedEntities = new Il2CppIntList();
                }
                _predictedActor._operatorSelection = real._operatorSelection; // 1.0 left this field null
                var list = _predictedActor.SelectedEntities;
                list.Clear();
                for (int i = 0; i < _out.Count; i++) list.Add(_out[i]);
                _predictedActor.MainSelection = main;
                __result = _predictedActor;
                Telemetry.FramesPredicted++;
            }
            catch (Exception e) { Fail("BattleView.GetSelectionActor", e); }
            finally { HangDetector.Exit(); }
        }


        internal static void ResetMatch(string why)
        {
            try
            {
                Telemetry.MatchEndSummary(why); // emit what this match measured before anything is cleared
                Predictor.ResetHistory();
                Movement.MoveProbePatches.ResetMatch();
                _predictedActor = null;   // drop our reference; a fresh one is made next match
                _localOperator = int.MinValue;
                _operatorLogged = false;
                _inUpdateSelection = false;
                Buffer.BufferPatches.OnMatchBoundary();
                HangDetector.Pause();
                Telemetry.Flush();
                Telemetry.Event("match state cleared (" + why + ")");
            }
            catch (Exception e) { Fail(why, e); }
        }

        /// <summary>Last known local operator id, int.MinValue if not known yet. Safe to read from any thread.</summary>
        internal static int LocalOperatorCached => System.Threading.Volatile.Read(ref _localOperator);

        private static int LocalOperator(SelectionManager mgr, bool force)
        {
            long now = Clock.Now;
            if (force || _localOperator == int.MinValue || Clock.ToMs(now - _localOperatorRefreshed) > 1000)
            {
                var game = mgr?._game;
                if (game != null) _localOperator = game.LocalPlayerId;
                _localOperatorRefreshed = now;
            }
            return _localOperator;
        }

        private static int _mismatchSamples; // per game session (logged once each, max 12)

        private static string Ids(int[] a)
        {
            var sb = new System.Text.StringBuilder("[");
            int n = Math.Min(a.Length, 12);
            for (int i = 0; i < n; i++) { if (i > 0) sb.Append(','); sb.Append(a[i]); }
            if (a.Length > n) sb.Append(",... (" + a.Length + " total)");
            return sb.Append(']').ToString();
        }

        private static int[] ToArray(Il2CppIntList list)
        {
            if (list == null) return Array.Empty<int>();
            int n = list.Count;
            if (n == 0) return Array.Empty<int>();
            var a = new int[n];
            for (int i = 0; i < n; i++) a[i] = list[i];
            return a;
        }

        private static void Fail(string where, Exception e)
        {
            Predictor.Clear();
            _inUpdateSelection = false;
            Features.Fail(Feature.Selection, where, e);
        }
    }

    /// <summary>
    /// Match lifecycle hooks ([Hooks] InstallLifecycleHooks). Clear predictions and per-match state, and tell the hang
    /// detector a battle ended. Targets VERIFIED: SelectionManager.HandleEntityRemovedMessage(RelayMessage&lt;EntityRemovedMessage&gt; message),
    /// SelectionManager.CleanUp(), SelectionManager.OnMultiplayerMatchEnded(MultiplayerMatchEndedMessage message).
    /// </summary>
    internal static class LifecyclePatches
    {
        [HarmonyPatch(typeof(SelectionManager), "HandleEntityRemovedMessage")]
        [HarmonyPrefix]
        private static void EntityRemovedPrefix(RelayMessage<EntityRemovedMessage> message)
        {
            // Wrapper: a game update that renames a member makes EntityRemovedPrefix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.Lifecycle)) return;
            try { EntityRemovedPrefix_Body(message); }
            catch (Exception e) { Features.Fail(Feature.Lifecycle, "EntityRemovedPrefix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void EntityRemovedPrefix_Body(RelayMessage<EntityRemovedMessage> message) => SelectionPatches.OnEntityRemoved(message);

        [HarmonyPatch(typeof(SelectionManager), "CleanUp")]
        [HarmonyPrefix]
        private static void CleanUpPrefix()
        {
            // Wrapper: a game update that renames a member makes CleanUpPrefix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.Lifecycle)) return;
            try { CleanUpPrefix_Body(); }
            catch (Exception e) { Features.Fail(Feature.Lifecycle, "CleanUpPrefix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CleanUpPrefix_Body() => SelectionPatches.ResetMatch("SelectionManager.CleanUp");

        [HarmonyPatch(typeof(SelectionManager), "OnMultiplayerMatchEnded")]
        [HarmonyPrefix]
        private static void MatchEndedPrefix()
        {
            // Wrapper: a game update that renames a member makes MatchEndedPrefix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.Lifecycle)) return;
            try { MatchEndedPrefix_Body(); }
            catch (Exception e) { Features.Fail(Feature.Lifecycle, "MatchEndedPrefix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void MatchEndedPrefix_Body() => SelectionPatches.ResetMatch("SelectionManager.OnMultiplayerMatchEnded");
    }
}
