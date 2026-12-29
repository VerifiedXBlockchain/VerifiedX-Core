using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Models;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// The contract code one pass of a producer over its pool reads (<see cref="TransactionData.ProcessTxPool"/>), from
    /// Globals.ContractBlockReadBudgetHeight. The block's allowance (nine tenths of the cap, as
    /// <see cref="LedgerIntegrityRules.WithinContractReadBudget"/> takes it) is spent only by transactions taken into the
    /// block: one that is refused, or does not fit what is left, uses none of it, so the next that pays for its read is read.
    ///
    /// Reading for a transaction that is then not taken still takes this node's time, so little of it is done. Left in the pool
    /// for a later block without being read: one known not to fit what is left, one that the block's own rules would not take
    /// beside those taken already, one of a sender that has had one refused in this pass or used up its allowance
    /// (<see cref="ContractAdmissionReads"/>), and the later ones of a sender with one left. A refused read is counted against
    /// its sender. Code that can answer otherwise later (it reads the clock or the height) may have been accepted into the pool
    /// and be refused now at no fault of the rules before it, and so may a transaction that names a contract whose stored code was
    /// replaced since it was judged. What is read for such transactions and refused has a share of
    /// its own: it never takes the time of those whose code always answers alike.
    ///
    /// This node's own choice: what a block may hold does not change.
    /// </summary>
    internal sealed class PoolContractReads : IDisposable
    {
        private readonly List<Transaction> _taken;
        private readonly long _height;
        private readonly long _room;
        private readonly ContractReadWork _block;

        private long _used;
        private long _spent;
        private long _spentOnChanged;

        private readonly Dictionary<string, string> _codes = new(StringComparer.Ordinal); // the digest of a named contract's stored code
        private readonly HashSet<string> _left = new(StringComparer.Ordinal);
        private readonly HashSet<string> _refused = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string Sender, long Units, long Spent)> _read = new(StringComparer.Ordinal);

        private readonly HashSet<string> _created = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _scripts = new(StringComparer.Ordinal); // by transaction judged in this pass: the deposit script of the vault it creates
        private readonly LedgerIntegrityRules.NftStepState _steps = new();
        private readonly HashSet<string> _calls = new(StringComparer.Ordinal);
        private readonly HashSet<string> _moves = new(StringComparer.Ordinal);

        /// <summary>Opened for the pass that takes transactions into <paramref name="taken"/>, for the block at <paramref name="height"/>.</summary>
        public PoolContractReads(List<Transaction> taken, long height)
        {
            _taken = taken;
            _height = height;
            _room = height >= Globals.ContractBlockReadBudgetHeight ? Globals.MaxBlockContractReadWork / 10 * 9 : long.MaxValue;
            // As the block sums it: a stored body's read counts once (Globals.StoredReadOncePerBlockHeight).
            _block = ContractReadWork.BeginBlock();
        }

        private bool Active => _room != long.MaxValue;

        /// <summary>The share of the pass that reads refused by code that can change, or was replaced, may take, in the units of what they really spent.</summary>
        private long ChangedShare => _room / 2;

        /// <summary>The digest of the stored code <paramref name="tx"/> is judged with now; read from state once a pass for each contract.</summary>
        private string CodeNow(Transaction tx)
        {
            var uid = (CandidateFacts.Known(tx)?.RuleCall ?? CandidateFacts.ReadRuleCall(tx, _height)).ContractUID;
            if (string.IsNullOrEmpty(uid)) return "";
            if (!_codes.TryGetValue(uid, out var code)) _codes[uid] = code = LedgerIntegrityRules.StoredCodeDigest(uid);
            return code;
        }

        /// <summary>Whether <paramref name="tx"/> stays in the pool for a later block, unread.</summary>
        public bool Leaves(Transaction tx)
        {
            if (!Active) return false;
            var sender = tx.FromAddress ?? "";
            if (_left.Contains(sender)) return true;
            var facts = CandidateFacts.Known(tx);
            if (!(facts?.MayReadCode ?? LedgerIntegrityRules.MayReadContractCode(tx, _height))) return false;
            if (!Conflicts(tx))
            {
                if (facts != null ? LedgerIntegrityRules.ReadsOnlyCountedBodies(_height, facts.StoredBody) : LedgerIntegrityRules.ReadsOnlyCountedBodies(tx, _height)) return false;
                if (_used < _room && _spent < 2 * _room && !(ContractAdmissionReads.BlockUnitsOf(tx.Hash) > _room - _used)
                    && !_refused.Contains(sender) && ContractAdmissionReads.UnitsOf(sender) < ContractAdmissionReads.MostUnitsPerSender
                    && (_spentOnChanged < ChangedShare || !(ContractAdmissionReads.CodeCanChange(tx.Hash) || ContractAdmissionReads.CodeReplaced(tx.Hash, CodeNow(tx)))))
                    return false;
            }
            _left.Add(sender);
            return true;
        }

        /// <summary>
        /// Whether the block's rules would not take <paramref name="tx"/> beside those taken: read from its data, no code run. One
        /// that replaces a taken one (the same sender's, at its nonce, for a higher fee) takes its place: it is judged beside the others.
        /// </summary>
        private bool Conflicts(Transaction tx)
        {
            var replaced = WalletService.ReplaceByFeeIsActive() ? _taken.Find(t => t.Nonce == tx.Nonce && t.FromAddress == tx.FromAddress && t.Fee < tx.Fee) : null;
            if (replaced == null) return ConflictsWithTaken(tx);
            Free(replaced);
            try { return ConflictsWithTaken(tx); }
            finally { Register(replaced); }
        }

        /// <summary>What the rules below read of a row's text: for a row of the pool from its facts (CandidateFacts), read once.</summary>
        private (string? Created, LedgerIntegrityRules.NftStepText Step, (string? Key, bool Moves, bool Call) Sibling) TextOf(Transaction tx) =>
            CandidateFacts.Known(tx) is { NftStep: { } step } facts
                ? (facts.CreatedAt(tx, _height), step, facts.SiblingKey)
                : (LedgerIntegrityRules.CreatedContractUid(tx, _height), LedgerIntegrityRules.NftStepTextOf(tx, _height), TransactionData.ContractSiblingKey(tx));

        private bool ConflictsWithTaken(Transaction tx)
        {
            var text = TextOf(tx);
            if (text.Created is { } created && _created.Contains(created)) return true;
            if (_scripts.TryGetValue(tx.Hash, out var script) && _created.Contains(script)) return true;
            if (LedgerIntegrityRules.RegisterNftStepInBlock(tx, _steps, _height, register: false, text.Step) != null) return true;
            var (key, moves, call) = text.Sibling;
            return key != null && ((moves && _calls.Contains(key)) || (call && _moves.Contains(key)));
        }

        /// <summary>
        /// Whether the vault <paramref name="tx"/> creates has the deposit address of one taken: a block takes one of them, as one of a UID
        /// (LedgerIntegrityRules.RegisterCreationInBlock). Its code says so, so it is asked once <paramref name="tx"/> was judged, which read it.
        /// </summary>
        private bool HasATakenAddress(Transaction tx)
        {
            if (_height < Globals.PathAuditRulesHeight || LedgerIntegrityRules.CreatedVaultDepositScript(tx, _height) is not { } script) return false;
            _scripts[tx.Hash] = "script:" + script;
            return Conflicts(tx);
        }

        private void Register(Transaction tx)
        {
            var text = TextOf(tx);
            var conflicts = text.Created is { } created && !_created.Add(created);
            conflicts |= _scripts.TryGetValue(tx.Hash, out var script) && !_created.Add(script);
            conflicts |= LedgerIntegrityRules.RegisterNftStepInBlock(tx, _steps, _height, register: true, text.Step) != null;
            var (key, moves, call) = text.Sibling;
            if (key != null)
            {
                conflicts |= (moves && _calls.Contains(key)) || (call && _moves.Contains(key));
                if (call) _calls.Add(key);
                if (moves) _moves.Add(key);
            }
            // The closing passes will leave it out, and its sender's later ones with it: none of those is read.
            if (conflicts && PrivateTransactionTypes.CutSender(tx) is { } sender) _left.Add(sender);
        }

        /// <summary>What <paramref name="tx"/> had to itself in the block is free again. (What a taken one shares with it is freed too: the closing passes still judge that one.)</summary>
        private void Free(Transaction tx)
        {
            var text = TextOf(tx);
            if (text.Created is { } created) _created.Remove(created);
            if (_scripts.TryGetValue(tx.Hash, out var script)) _created.Remove(script);
            var steps = new LedgerIntegrityRules.NftStepState();
            LedgerIntegrityRules.RegisterNftStepInBlock(tx, steps, _height, register: true, text.Step);
            _steps.Moves.ExceptWith(steps.Moves);
            _steps.Sales.ExceptWith(steps.Sales);
            _steps.TokenVotes.ExceptWith(steps.TokenVotes);
            _steps.TokenMints.ExceptWith(steps.TokenMints);
            _steps.ValidatorSenders.ExceptWith(steps.ValidatorSenders);
            var (key, moves, call) = text.Sibling;
            if (key != null && call) _calls.Remove(key);
            if (key != null && moves) _moves.Remove(key);
        }

        /// <summary>The reads of <paramref name="tx"/>, judged next; settled when disposed, by whether it was then taken.</summary>
        public Reading Begin(Transaction tx) => new(this, tx);

        /// <summary><paramref name="tx"/>, taken before, was replaced: its reads no longer take from the block's allowance, and nothing conflicts with it.</summary>
        public void Replaced(Transaction tx)
        {
            if (!Active) return;
            if (_read.Remove(tx.Hash, out var read)) _used -= read.Units;
            Free(tx);
        }

        /// <summary>
        /// <paramref name="tx"/>, taken before, was left out by the proposal's closing passes: as <see cref="Replaced"/>, and what
        /// it read is charged to its sender as <see cref="Settle"/> charges one taken and left out.
        /// </summary>
        public void LeftOut(Transaction tx)
        {
            if (!Active) return;
            if (_read.TryGetValue(tx.Hash, out var read)) ContractAdmissionReads.ChargeRefused(read.Sender, read.Spent);
            Replaced(tx);
        }

        /// <summary>The pass ends with <paramref name="chosen"/>: one that was taken and read and is left out again used this node's time for nothing.</summary>
        public void Settle(List<Transaction> chosen)
        {
            var kept = chosen.Select(t => t.Hash).ToHashSet(StringComparer.Ordinal);
            foreach (var (hash, read) in _read)
                if (!kept.Contains(hash)) ContractAdmissionReads.ChargeRefused(read.Sender, read.Spent);
        }

        public void Dispose() => _block.Dispose();

        internal sealed class Reading : IDisposable
        {
            private readonly PoolContractReads _pass;
            private readonly Transaction _tx;
            private readonly ContractReadWork _work;
            private readonly bool _canChange;
            private readonly string _code = "";
            private readonly bool _replaced;
            private bool _refused;
            private bool _grown;
            private bool _addressTaken;

            /// <summary>Whether judging it may read contract code that the pass counts.</summary>
            public bool ReadsCode { get; }

            internal Reading(PoolContractReads pass, Transaction tx)
            {
                (_pass, _tx) = (pass, tx);
                ReadsCode = pass.Active && LedgerIntegrityRules.MayReadContractCode(tx, pass._height);
                _canChange = ReadsCode && ContractAdmissionReads.CodeCanChange(tx.Hash);
                if (ReadsCode) _replaced = ContractAdmissionReads.CodeReplaced(tx.Hash, _code = pass.CodeNow(tx));
                _work = ContractReadWork.Begin();
            }

            /// <summary>
            /// After the verdict: false when the transaction waits in the pool for a later block, with its sender's later ones,
            /// because its reads do not fit what is left, because they are more than twice what it was given its place in the
            /// pass for (its next place is by what they are now), or because it creates a vault with the deposit address of one taken. One whose reads fit no block (the stored code it reads has grown since
            /// it was admitted) is refused, as admission refuses it, and leaves the pool. <paramref name="carried"/>: the units of the bodies it carries,
            /// where the check counted them.
            /// </summary>
            public bool Fits(ref (bool, string) verdict, long? carried = null)
            {
                if (!_pass.Active) return true;
                var units = _work.Units;
                if (verdict.Item1 && LedgerIntegrityRules.CarriedReadOverAdmissionRoom(units, _pass._height) is { } neverFits)
                    verdict = (false, neverFits);
                _refused = !verdict.Item1 && !WaitsForAnAnswer(verdict.Item2 ?? "");
                if (!verdict.Item1 || units == 0) return true;
                // Known from here on, also to a node that had not counted it: it is not read again where it does not fit.
                _grown = ContractAdmissionReads.BlockUnitsOf(_tx.Hash) is { } before && units / 2 > before;
                ContractAdmissionReads.NoteBlockUnits(_tx, _pass._height, units, carried, _code);
                if (!_grown && units <= _pass._room - _pass._used)
                    if (!(_addressTaken = _pass.HasATakenAddress(_tx))) return true;
                _pass._left.Add(_tx.FromAddress ?? "");
                return false;
            }

            public void Dispose()
            {
                var units = _work.Units;
                var spent = Math.Max(units, _work.Spent);   // as admission charges it (ContractAdmissionReads.ChargeRead)
                _work.Dispose();
                var taken = _pass._taken.Count > 0 && ReferenceEquals(_pass._taken[^1], _tx);
                if (!taken) _work.GiveBackBodies();     // not in the block: its reads are not counted there
                if (!_pass.Active) return;
                if (taken)
                {
                    _pass._used += units;
                    if (units > 0 || spent > 0) _pass._read[_tx.Hash] = (_tx.FromAddress ?? "", units, spent);
                    _pass.Register(_tx);
                }
                // One whose stored code was replaced since it was judged was given its place in the pass by what the other code cost.
                if ((_refused || _grown) && _canChange || _replaced && !taken) _pass._spentOnChanged = ContractReadWork.Add(_pass._spentOnChanged, spent);
                else _pass._spent = ContractReadWork.Add(_pass._spent, spent);
                if (_grown || _addressTaken) ContractAdmissionReads.ChargeRefused(_tx.FromAddress ?? "", spent); // (as Settle does for one the closing passes leave out)
                if (!_refused || spent == 0) return;
                _pass._refused.Add(_tx.FromAddress ?? "");
                // Refused by code that can change, it was accepted into the pool at no cost: a few of those use the allowance up.
                // Not where the owner replaced the code since: its sender could not know, and pays for the read alone.
                var atNoCost = _canChange && !_replaced;
                ContractAdmissionReads.ChargeRefused(_tx.FromAddress ?? "", atNoCost ? Math.Max(spent, ContractAdmissionReads.MostUnitsPerSender / 4) : spent, atNoCost ? _tx.Hash : null);
            }
        }

        /// <summary>Whether a verdict is no refusal but an answer still awaited, for which the transaction stays in the pool.</summary>
        internal static bool WaitsForAnAnswer(string reason) =>
            VerifiedXCore.Bitcoin.Services.VbtcOwnerDeposit.IsUnverifiable(reason)
            || VerifiedXCore.Bitcoin.Services.BridgeLockCeiling.IsCeilingRefusal(reason)
            || VerifiedXCore.Bitcoin.Services.BaseBridgeService.IsNotYet(reason);
    }
}
