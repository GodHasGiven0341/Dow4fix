using System;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using Dow4Fix.Responsive.Core;
using Dow4Fix.Responsive.Diagnostics;
using HarmonyLib;
using KingArt.Audio;
using KingArt.BattleLib;
using KingArt.BattleLib.Control;
using KingArt.BattleLib.Control.Commands;
using KingArt.BattleLib.Messages.Public;
using KingArt.CommandStream.Control;
using KingArt.GameLib.Control;
using KingArt.Selection;
using Il2CppInterop.Runtime;
using Il2CppIntList = Il2CppSystem.Collections.Generic.List<int>;

namespace Dow4Fix.Responsive.Movement
{
    /// <summary>
    /// OPT-IN ([Hooks] InstallMoveProbe). Read-only movement-latency measurement. Targets VERIFIED in metadata:
    ///   KingArt.GameLib.Control.LocalCommandHandler.Request(ICommand cmd)    (offline)  } main thread, the click frame
    ///   KingArt.GameLib.Control.RemoteCommandHandler.Request(ICommand cmd)   (online)   } cmd.CommandId/RequestId via ICommand
    ///   KingArt.BattleLib.Control.MoveCommandExecutor.Execute(MoveCommand command)           (simulation thread)
    ///     command.OperatorId via KingArt.CommandStream.Control.AbstractCommand.get_OperatorId()
    ///   KingArt.Audio.UnitMovementsSoundModule.HandleUnitMovementStateChange(UnitMovementStateChangeMessage msg)
    ///     msg.UnitEntityId, msg.NewMoveState (Standing=0, Cover=1, Shoving=2, Moving=3, Charging=4, Retreating=5)
    /// Nothing is written to the game; the simulation-thread hook reads one int and takes a timestamp.
    /// </summary>
    internal static class MoveProbePatches
    {
        internal static readonly MoveProbe Probe = new MoveProbe();
        private static bool _operatorChecked;

        // Read-only handle to the game's SelectionManager, cached from its own per-frame UpdateSelection (main thread).
        // 3.0: the probe no longer depends on selection prediction. Since game 1.0.7 the client-side selection is the
        // game's own LocalSelectionState (SelectionManager._selection), read at the moment of the click.
        private static SelectionManager _mgr;
        private static IntPtr _mgrPtr;
        private static int _localOperator = int.MinValue;
        private static long _localRefreshed;

        internal static int LocalOperator => System.Threading.Volatile.Read(ref _localOperator);

        internal static bool Active => Features.On(Feature.MoveProbe);

        [HarmonyPatch(typeof(SelectionManager), "UpdateSelection")]
        [HarmonyPrefix]
        private static void UpdateSelectionPrefix(SelectionManager __instance)
        {
            if (Features.HasFailed(Feature.MoveProbe)) return;
            try { UpdateSelectionPrefix_Body(__instance); }
            catch (Exception e) { Features.Fail(Feature.MoveProbe, "UpdateSelectionPrefix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UpdateSelectionPrefix_Body(SelectionManager __instance)
        {
            if (!Active || __instance == null) return;
            long now = Clock.Now;
            IntPtr p = IL2CPP.Il2CppObjectBaseToPtr(__instance);
            if (p != _mgrPtr) { _mgr = __instance; _mgrPtr = p; _localRefreshed = 0; }
            if (_localRefreshed == 0 || Clock.ToMs(now - _localRefreshed) > 2000)
            {
                _localRefreshed = now;
                var game = __instance._game;
                if (game != null) System.Threading.Volatile.Write(ref _localOperator, game.LocalPlayerId);
            }
            Probe.Tick(now);
            Trace.DeepTrace.Flush(now);   // 3.1: write finished orders to the trace file once per second
            Trace.Pipeline.Frame(now);    // 3.2.2: playback speed per frame, display settings
            Display.FrameQueue.Frame(now); // 3.2.4: optional frames-queued-ahead setting (off by default)
        }

        // 3.0.1: Battle.RequestMove is not hookable in game 1.0.7. The first 3.0.0 run installed the hook without error
        // but it never fired (99 own move commands executed, 0 seen at issue); its metadata lists 0 native callers,
        // i.e. the game's compiler folded it into its callers. Every command the player issues still goes through the
        // command handler's virtual Request(ICommand), which cannot be folded away: LocalCommandHandler offline,
        // RemoteCommandHandler online. Both overrides are hooked; only MoveCommand is used.
        private static int _issueLogged, _execLogged;
        // Unconditional entry counters (any command type, before every filter), so a log can tell "hook not called"
        // apart from "hook called but filtered". Read and reset by the summary.
        internal static int RequestHookCalls, RequestMoveCalls;
        /// <summary>3.2: every own command request ever (never reset). Move on press uses it to know its call really sent something.</summary>
        internal static long TotalRequests;
        internal static void TakeHookCounts(out int calls, out int moves)
        {
            calls = System.Threading.Interlocked.Exchange(ref RequestHookCalls, 0);
            moves = System.Threading.Interlocked.Exchange(ref RequestMoveCalls, 0);
        }

        [HarmonyPatch(typeof(LocalCommandHandler), "Request")]
        [HarmonyPrefix]
        private static void LocalRequestPrefix(out long __state) { __state = Clock.Now; System.Threading.Interlocked.Increment(ref RequestHookCalls); System.Threading.Interlocked.Increment(ref TotalRequests); }

        [HarmonyPatch(typeof(LocalCommandHandler), "Request")]
        [HarmonyPostfix]
        private static void LocalRequestPostfix(ICommand cmd, long __state) => RequestPostfix(cmd, __state, "local");

        [HarmonyPatch(typeof(RemoteCommandHandler), "Request")]
        [HarmonyPrefix]
        private static void RemoteRequestPrefix(out long __state) { __state = Clock.Now; System.Threading.Interlocked.Increment(ref RequestHookCalls); System.Threading.Interlocked.Increment(ref TotalRequests); }

        [HarmonyPatch(typeof(RemoteCommandHandler), "Request")]
        [HarmonyPostfix]
        private static void RemoteRequestPostfix(ICommand cmd, long __state) => RequestPostfix(cmd, __state, "remote");

        private static void RequestPostfix(ICommand cmd, long t0, string handler)
        {
            // Wrapper: a game update that renames a member makes RequestPostfix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.MoveProbe)) return;
            Trace.Pipeline.OnRequest(cmd, t0);                // 3.2.2: every order type (own try/catch)
            try { RequestPostfix_Body(cmd, t0, handler); }
            catch (Exception e) { Features.Fail(Feature.MoveProbe, "RequestPostfix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RequestPostfix_Body(ICommand cmd, long t0, string handler)
        {
            if (!Active || cmd == null) return;
            try
            {
                if (cmd.CommandId != CommandType.MoveCommand) return;
                System.Threading.Interlocked.Increment(ref RequestMoveCalls);
                int rid = cmd.RequestId;
                if (_issueLogged < 3)
                {
                    _issueLogged++;
                    Plugin.L.LogInfo("[move-probe] move issued via " + handler + " handler: requestId=" + rid
                        + " operator=" + cmd.OperatorId + " sequence=" + cmd.SequenceId + " (local operator " + LocalOperator + ")");
                }
                var info = Trace.DeepTrace.SafeInfo(cmd, t0);   // 3.1: press/release, position, queued flag (never throws)
                Probe.OnIssued(t0, rid, info);
                Trace.DeepTrace.AfterIssue(info);                 // 3.1: instant marker if enabled and verified (never throws)
                // Freeze the selection this order applies to: the game's local selection at the moment of the click.
                var mgr = _mgr;
                var sel = mgr?._selection;
                var ids = sel?.SelectedEntities;
                int n = ids == null ? 0 : ids.Count;
                var a = new int[n];
                for (int i = 0; i < n; i++) a[i] = ids[i];
                Probe.CaptureSelection(a);
                if (Trace.ResearchTrace.Enabled && !Trace.ResearchTrace.Fault)
                {
                    try { Trace.ResearchTrace.Journal.Issue(rid, cmd.OperatorId, t0, handler == "remote", info.TPress, a); }
                    catch (Exception) { Trace.ResearchTrace.Fault = true; }
                }
            }
            catch (Exception e) { Features.Fail(Feature.MoveProbe, "CommandHandler.Request", e); }
        }

        [HarmonyPatch(typeof(MoveCommandExecutor), "Execute")]
        [HarmonyPrefix]
        private static void ExecutePrefix(MoveCommand command)
        {
            // Wrapper: a game update that renames a member makes ExecutePrefix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.MoveProbe)) return;
            try { ExecutePrefix_Body(command); }
            catch (Exception e) { Features.Fail(Feature.MoveProbe, "ExecutePrefix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ExecutePrefix_Body(MoveCommand command)
        {
            if (!Active || command == null) return;
            try
            {
                int local = LocalOperator;
                if (local == int.MinValue) return;           // not known yet (no selection message this match)
                int op = command.OperatorId;
                if (!_operatorChecked && op == local)
                {
                    _operatorChecked = true;
                    Plugin.L.LogInfo("[move-probe] first own move command executed by the simulation (operator " + op + ").");
                }
                if (op != local) return;
                int rid = command.RequestId;
                if (_execLogged < 3)
                {
                    _execLogged++;
                    Plugin.L.LogInfo("[move-probe] own move executed: requestId=" + rid + " operator=" + op + " sequence=" + command.SequenceId);
                }
                long tx = Clock.Now;
                Probe.OnExecutedLocal(tx, rid);
                Trace.Pipeline.NoteMoveExec(tx);
            }
            catch (Exception e) { Features.Fail(Feature.MoveProbe, "MoveCommandExecutor.Execute", e); }
        }

        [HarmonyPatch(typeof(UnitMovementsSoundModule), "HandleUnitMovementStateChange")]
        [HarmonyPrefix]
        private static void MovementStatePrefix(UnitMovementStateChangeMessage msg)
        {
            // Wrapper: a game update that renames a member makes MovementStatePrefix_Body fail when it is compiled (JIT),
            // which happens inside this try. The feature is then switched off once instead of failing every call.
            if (Features.HasFailed(Feature.MoveProbe)) return;
            try { MovementStatePrefix_Body(msg); }
            catch (Exception e) { Features.Fail(Feature.MoveProbe, "MovementStatePrefix", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void MovementStatePrefix_Body(UnitMovementStateChangeMessage msg)
        {
            if (!Active || msg == null) return;
            try
            {
                // Every event is read (unit, model, state) so the probe knows which units are already moving.
                double ms = Probe.OnMovementState(msg.UnitEntityId, msg.ModelEntityId, (int)msg.NewMoveState, Clock.Now);
                if (ms >= 0) Telemetry.Event("move: click -> movement state on client " + ms.ToString("0") + " ms");
            }
            catch (Exception e) { Features.Fail(Feature.MoveProbe, "UnitMovementsSoundModule.HandleUnitMovementStateChange", e); }
        }

        internal static void ResetMatch()
        {
            Trace.DeepTrace.EndMatch();       // 3.1: keep this match's open orders in the trace, close the files
            Input.MoveOnPress.ResetMatch();
            Trace.Pipeline.ResetMatch();
            Probe.ResetMatch();
            _operatorChecked = false;
            _issueLogged = 0; _execLogged = 0;   // log ids again each match (offline vs online handler)
            _mgr = null; _mgrPtr = IntPtr.Zero;   // release the wrapper; re-cached next battle frame
            System.Threading.Volatile.Write(ref _localOperator, int.MinValue);
        }
    }
}
