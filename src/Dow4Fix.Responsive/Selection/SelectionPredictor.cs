using System;
using System.Collections.Generic;
using Dow4Fix.Responsive.Core;

namespace Dow4Fix.Responsive.Selection
{
    /// <summary>
    /// Local, presentation-only model of select commands that were sent but not yet applied by the simulation.
    ///
    /// Nothing here is sent to the game's simulation. The game's own SelectCommand goes out unchanged;
    /// this class only decides what the local selection UI shows until the simulation's
    /// SelectionChangeMessage for that command comes back.
    ///
    /// SelectMode values are VERIFIED from KingArt.BattleLib.Public metadata:
    /// AddEntities=0, RemoveEntity=1, Clear=2, SetMainSelection=3.
    /// </summary>
    internal sealed class SelectionPredictor
    {
        public const int ModeAdd = 0, ModeRemove = 1, ModeClear = 2, ModeSetMain = 3;
        private const int MaxPending = 64;

        private struct Pending
        {
            public long Seq;
            public int Mode;
            public int[] Ids;
            public long SentTs;
            public bool Shown;
        }

        private readonly List<Pending> _pending = new List<Pending>(MaxPending);
        private readonly HashSet<int> _removedWhilePending = new HashSet<int>();
        private readonly HashSet<int> _set = new HashSet<int>();
        private long _seq;

        /// <summary>Command send -> simulation applied latency, ms (MEASURED).</summary>
        public readonly RollingWindow ConfirmMs = new RollingWindow(512);

        /// <summary>Command send -> first frame the selection UI showed the predicted result, ms (MEASURED).
        /// This is the latency the player sees; ConfirmMs is the latency the prediction hides.</summary>
        public readonly RollingWindow ShowMs = new RollingWindow(512);

        // Counters for the current reporting interval. Reset by the telemetry summary.
        public int Sent, Confirmed, Superseded, Expired, Unmatched, Overflow, IdsMatchedCommand, IdsCompared,
                   RedundantSetMain, StrippedRemoved, ExactMatches, FifoMatches,
                   MsgSubsetOfCmd, MsgSupersetOfCmd, MsgOtherThanCmd;
        /// <summary>FIFO (non-exact) confirmations per SelectMode: [Add, Remove, Clear, SetMain].</summary>
        public readonly int[] FifoByMode = new int[4];

        /// <summary>Set by OnConfirmed when the last confirmation was a FIFO match with message ids: for sampled logging.</summary>
        public int[] LastMismatchCmd, LastMismatchMsg;
        public string LastMismatchKind;

        public int PendingCount => _pending.Count;

        public bool PendingAddsUnits()
        {
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                var p = _pending[i];
                if (p.Mode == ModeClear) return false;
                if (p.Mode == ModeAdd && p.Ids.Length > 0) return true;
            }
            return false;
        }

        public int LastPendingMode => _pending.Count == 0 ? -1 : _pending[_pending.Count - 1].Mode;

        public void OnSent(int mode, int[] ids, long now)
        {
            if (mode == ModeSetMain)
            {
                // MEASURE (do not suppress): is the game resending an identical SetMainSelection that is still in flight?
                for (int i = _pending.Count - 1; i >= 0; i--)
                {
                    if (_pending[i].Mode != ModeSetMain) continue;
                    if (SameIds(_pending[i].Ids, ids)) RedundantSetMain++;
                    break;
                }
            }
            if (_pending.Count >= MaxPending) { _pending.RemoveAt(0); Overflow++; }
            _pending.Add(new Pending { Seq = ++_seq, Mode = mode, Ids = ids, SentTs = now });
            Sent++;
        }

        /// <summary>
        /// The simulation reported a selection change for the local operator.
        /// Matching: first the oldest pending command of the same mode with identical entity ids (exact);
        /// otherwise the oldest pending command of the same mode (the 1.0 rule, which logged 2563 of 2567 applied).
        /// Commands before the match are counted as superseded and dropped. ExactMatches/FifoMatches show which
        /// rule fired; whether messages carry the command's ids or the resulting selection is still MEASURED, not assumed.
        /// Returns confirmation latency in ms, or -1 if unmatched.
        /// </summary>
        public double OnConfirmed(int mode, int[] messageIds, long now)
        {
            int idx = -1;
            bool exact = false;
            // 0) Clear carries no meaningful ids: the game sends [-1] and the message comes back empty (MEASURED, 1.0.7
            //    offline log). Any pending Clear is an exact match.
            if (mode == ModeClear)
                for (int i = 0; i < _pending.Count; i++)
                    if (_pending[i].Mode == ModeClear) { idx = i; exact = true; break; }
            // 1) Exact: oldest pending command of this mode whose entity ids equal the message's ids.
            if (idx < 0 && messageIds != null)
                for (int i = 0; i < _pending.Count; i++)
                    if (_pending[i].Mode == mode && SameIds(_pending[i].Ids, messageIds)) { idx = i; exact = true; break; }
            // 2) Fallback (1.0 rule): oldest pending command of this mode. Commands reach the simulation in send
            //    order, so anything before the match has already been applied.
            if (idx < 0)
                for (int i = 0; i < _pending.Count; i++)
                    if (_pending[i].Mode == mode) { idx = i; break; }

            if (idx < 0) { Unmatched++; return -1; }

            var p = _pending[idx];
            if (messageIds != null)
            {
                IdsCompared++;
                if (exact || SameIds(p.Ids, messageIds)) IdsMatchedCommand++;
            }
            LastMismatchCmd = LastMismatchMsg = null;
            if (exact) ExactMatches++;
            else
            {
                FifoMatches++;
                if (mode >= 0 && mode < 4) FifoByMode[mode]++;
                if (messageIds != null)
                {
                    // MEASURE what the message holds relative to the command (semantics not established from metadata).
                    bool msgInCmd = IsSubset(messageIds, p.Ids), cmdInMsg = IsSubset(p.Ids, messageIds);
                    if (msgInCmd && !cmdInMsg) { MsgSubsetOfCmd++; LastMismatchKind = "message has FEWER units (subset of command)"; }
                    else if (cmdInMsg && !msgInCmd) { MsgSupersetOfCmd++; LastMismatchKind = "message has MORE units (command + others: resulting selection?)"; }
                    else { MsgOtherThanCmd++; LastMismatchKind = msgInCmd ? "same units, different order" : "different units"; }
                    LastMismatchCmd = p.Ids; LastMismatchMsg = messageIds;
                }
            }
            double ms = Clock.ToMs(now - p.SentTs);
            ConfirmMs.Add(ms);
            Superseded += idx;
            Confirmed++;
            _pending.RemoveRange(0, idx + 1);
            if (_pending.Count == 0) _removedWhilePending.Clear();
            return ms;
        }

        /// <summary>Drop pending commands older than timeoutMs. Returns how many expired.</summary>
        public int Expire(long now, double timeoutMs)
        {
            int n = 0;
            while (n < _pending.Count && Clock.ToMs(now - _pending[n].SentTs) > timeoutMs) n++;
            if (n > 0)
            {
                _pending.RemoveRange(0, n);
                Expired += n;
                if (_pending.Count == 0) _removedWhilePending.Clear();
            }
            return n;
        }

        /// <summary>
        /// Adaptive expiry: 4x the P99 confirmation latency, at least minMs, at most capMs.
        /// Until 20 confirmations have been seen, capMs is used.
        /// </summary>
        public double TimeoutMs(double minMs, double capMs, bool adaptive)
        {
            if (!adaptive || ConfirmMs.Count < 20) return capMs;
            double t = 4.0 * ConfirmMs.Percentile(99);
            if (double.IsNaN(t)) return capMs;
            return Math.Min(capMs, Math.Max(minMs, t));
        }

        /// <summary>The selection UI has just been given the predicted state: record show latency once per command.</summary>
        public void MarkShown(long now)
        {
            for (int i = 0; i < _pending.Count; i++)
            {
                var p = _pending[i];
                if (p.Shown) continue;
                ShowMs.Add(Clock.ToMs(now - p.SentTs));
                p.Shown = true;
                _pending[i] = p;
            }
        }

        /// <summary>New match: forget latency history too, so expiry and stats start from this match's conditions.</summary>
        public void ResetHistory()
        {
            Clear();
            ConfirmMs.Clear();
            ShowMs.Clear();
        }

        /// <summary>An entity left the game while predictions are pending: never show it as newly selected.</summary>
        public void OnEntityRemoved(int entityId)
        {
            if (_pending.Count > 0) _removedWhilePending.Add(entityId);
        }

        public void Clear()
        {
            _pending.Clear();
            _removedWhilePending.Clear();
        }

        /// <summary>
        /// Apply pending commands, in send order, on top of the simulation's selection.
        /// Returns false when the result is identical to the real selection (caller then leaves the game's object alone).
        /// </summary>
        public bool Predict(List<int> real, int realMain, bool predictMain, List<int> outIds, out int outMain)
        {
            outIds.Clear();
            _set.Clear();
            for (int i = 0; i < real.Count; i++) if (_set.Add(real[i])) outIds.Add(real[i]);
            outMain = realMain;

            for (int c = 0; c < _pending.Count; c++)
            {
                var p = _pending[c];
                switch (p.Mode)
                {
                    case ModeAdd:
                        for (int i = 0; i < p.Ids.Length; i++)
                        {
                            int id = p.Ids[i];
                            if (_removedWhilePending.Contains(id)) { StrippedRemoved++; continue; }
                            if (_set.Add(id)) outIds.Add(id);
                        }
                        break;
                    case ModeRemove:
                        for (int i = 0; i < p.Ids.Length; i++)
                            if (_set.Remove(p.Ids[i])) outIds.Remove(p.Ids[i]);
                        break;
                    case ModeClear:
                        _set.Clear();
                        outIds.Clear();
                        break;
                    case ModeSetMain:
                        if (predictMain) outMain = p.Ids.Length == 0 ? -1 : p.Ids[0];
                        break;
                }
            }

            if (outMain != realMain || outIds.Count != real.Count) return true;
            for (int i = 0; i < real.Count; i++) if (outIds[i] != real[i]) return true;
            return false;
        }

        private static bool IsSubset(int[] small, int[] big)
        {
            for (int i = 0; i < small.Length; i++)
            {
                bool found = false;
                for (int k = 0; k < big.Length; k++) if (big[k] == small[i]) { found = true; break; }
                if (!found) return false;
            }
            return true;
        }

        private static bool SameIds(int[] a, int[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        public void ResetCounters()
        {
            Sent = Confirmed = Superseded = Expired = Unmatched = Overflow = IdsMatchedCommand = IdsCompared =
                RedundantSetMain = StrippedRemoved = ExactMatches = FifoMatches =
                MsgSubsetOfCmd = MsgSupersetOfCmd = MsgOtherThanCmd = 0;
            Array.Clear(FifoByMode, 0, FifoByMode.Length);
        }
    }
}
