using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// What the block producer reads of a waiting transaction from its text alone (TransactionData.ProcessTxPool): read once, when
    /// the mempool takes it (MempoolEvictionUtility.NoteInserted) or, for one taken before this node started, when the producer
    /// first looks at it, and kept by hash while it waits; dropped with it. So what a look at a row costs does not depend on
    /// what its sender wrote: the precheck reads state and these facts, and parses nothing again. A dead verdict is kept with
    /// them for as long as the tip it was made at stands. Several facts follow rules that start at a height (<see cref="ReadAt"/>):
    /// a row's facts are read again, once, when the chain passes any activation height (a Globals field named *Height) between
    /// the height they were read at and the next block's. Node-local: a block is judged as before.
    /// </summary>
    internal sealed class CandidateFacts
    {
        /// <summary>The height the text was read at (the next block's when it was read).</summary>
        public long ReadAt { get; }
        public ClockRules.ClockFacts Clock { get; }
        /// <summary>The rest lane's groups (MempoolSizeUtility.GroupsOf).</summary>
        public List<string> Groups { get; }
        /// <summary>The contract the Data names as created, whatever the type (LedgerIntegrityRules.CreationNamedInText).</summary>
        public string? CreationInText { get; }
        /// <summary>The function and the contract the Data names (LedgerIntegrityRules.DispatchedCall).</summary>
        public (string? Function, string? ContractUID) Dispatched { get; }
        /// <summary>The function GetSCTXFunctionAndUID reads (the creation refusal's key).</summary>
        public string? ScFunction { get; }
        /// <summary>Whether judging it may read contract code (LedgerIntegrityRules.MayReadContractCode), read at <see cref="ReadAt"/>.</summary>
        public bool MayReadCode { get; }
        /// <summary>The ledger debits its apply writes (SameBlockDebitGuard.GetDebits), read at <see cref="ReadAt"/>.</summary>
        public List<(SameBlockDebitGuard.DebitKey Key, decimal Amount)> Debits { get; }
        /// <summary>The token entry its apply credits (SameBlockDebitGuard.TokenCreditOf), read at <see cref="ReadAt"/>.</summary>
        public SameBlockDebitGuard.DebitKey? TokenCredit { get; }
        /// <summary>Why a mempool and a proposal do not take it in its form or size (BtcAttestTxValidator.FormRefusal, SameBlockDebitGuard.RecoverOverItsSize).</summary>
        public string? FormRefusal { get; }
        /// <summary>The tip at which a proposal last found it waiting: it is then offered behind its lane's others.</summary>
        public string? WaitedAt { get; set; }

        private (string Tip, string Reason)? _dead;

        private CandidateFacts(Transaction tx, long height)
        {
            System.Threading.Interlocked.Increment(ref _readsForTests);
            ReadAt = height;
            Clock = Safe(() => ClockRules.ReadClockFacts(tx), new ClockRules.ClockFacts(null, null, null, null, null, null, false));
            Groups = MempoolSizeUtility.GroupsOf(tx, height);
            CreationInText = Safe(() => LedgerIntegrityRules.CreationNamedInText(tx), null);
            Dispatched = Safe(() => LedgerIntegrityRules.DispatchedCall(tx.Data, height), (null, null));
            ScFunction = Safe(() => TransactionUtility.GetSCTXFunctionAndUID(tx).Item4, null);
            MayReadCode = Safe(() => LedgerIntegrityRules.MayReadContractCode(tx, height), true);
            Debits = Safe(() => SameBlockDebitGuard.GetDebits(tx, height), new List<(SameBlockDebitGuard.DebitKey, decimal)>());
            TokenCredit = Safe(() => SameBlockDebitGuard.TokenCreditOf(tx, height), null);
            FormRefusal = VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType)
                ? Safe(() => VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.FormRefusal(tx, height), null)
                : Safe(() => SameBlockDebitGuard.RecoverOverItsSize(tx), null);
        }

        private static T Safe<T>(Func<T> read, T otherwise)
        {
            try { return read(); }
            catch (Exception) { return otherwise; }
        }

        /// <summary>The contract a block at <paramref name="height"/> reads <paramref name="tx"/> as creating (LedgerIntegrityRules.CreatedContractUid).</summary>
        public string? CreatedAt(Transaction tx, long height) =>
            height >= Globals.TypeDefinedFieldsHeight && !LedgerIntegrityRules.ContractFunctionTypes.Contains(tx.TransactionType) ? null : CreationInText;

        /// <summary>The dead verdict made at the tip that stands, or null.</summary>
        public string? DeadAtThisTip() => _dead is { } d && d.Tip == TipNow() ? d.Reason : null;

        public void Dead(string reason) => _dead = (TipNow(), reason);

        internal static string TipNow() => Globals.LastBlock?.Hash ?? (Globals.LastBlock?.Height ?? -1).ToString();

        private static readonly ConcurrentDictionary<string, CandidateFacts> ByHash = new(StringComparer.Ordinal);

        /// <summary>
        /// The facts of <paramref name="tx"/>, read now if it has none yet, or if an activation height lies between the height its
        /// facts were read at and the next block's (the waiting mark is kept).
        /// </summary>
        public static CandidateFacts Of(Transaction tx)
        {
            var height = (Globals.LastBlock?.Height ?? 0) + 1;
            if (string.IsNullOrEmpty(tx?.Hash)) return new CandidateFacts(tx!, height);
            var facts = ByHash.GetOrAdd(tx.Hash, _ => new CandidateFacts(tx, height));
            if (facts.ReadAt == height || !ARuleStartsBetween(facts.ReadAt, height))
                return facts;
            var again = new CandidateFacts(tx, height) { WaitedAt = facts.WaitedAt };
            ByHash[tx.Hash] = again;
            return again;
        }

        /// <summary>The activation heights, sorted: read from Globals when a proposal starts (<see cref="KeepOnly"/>) and on first use.</summary>
        private static long[]? _ruleHeights;

        /// <summary>Fields named *Height that follow the node as it runs and start no rule, with why: never rule heights.</summary>
        internal static readonly IReadOnlyDictionary<string, string> FollowsTheNode = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(Globals.ValidatorLastBlockHeight)] = "the tip this validator last saw (ValidatorService): it follows the chain",
            [nameof(Globals.ValidatorListSyncedHeight)] = "the height the validator list was last synced to (NetworkValidator): it follows the chain",
        };

        /// <summary>Rule heights the node sets after its start-up, with why: kept among the rule heights.</summary>
        internal static readonly IReadOnlyDictionary<string, string> RulesSetAtRunTime = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(Globals.CertEnforceHeight)] = "the height caster certificates are enforced from, armed from the caster genesis (CasterMembershipStore)",
        };

        /// <summary>Reads the activation heights again (each proposal; tests and a custom network set them at run time).</summary>
        internal static void ReadRuleHeights() => _ruleHeights = typeof(Globals)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Where(f => f.FieldType == typeof(long) && f.Name.EndsWith("Height", StringComparison.Ordinal) && !f.IsLiteral && !FollowsTheNode.ContainsKey(f.Name))
            .Select(f => (long)f.GetValue(null)!)
            .Where(h => h > 0 && h < long.MaxValue)
            .Distinct().OrderBy(h => h).ToArray();

        /// <summary>Whether a rule starts at a height in (<paramref name="a"/>, <paramref name="b"/>], whichever is lower.</summary>
        private static bool ARuleStartsBetween(long a, long b)
        {
            var (low, high) = a < b ? (a, b) : (b, a);
            if (_ruleHeights == null) ReadRuleHeights();
            var heights = _ruleHeights!;
            var i = Array.BinarySearch(heights, low + 1);
            if (i < 0) i = ~i;
            return i < heights.Length && heights[i] <= high;
        }

        /// <summary>Reads the facts of a transaction the mempool has just taken.</summary>
        public static void Note(Transaction tx)
        {
            try { Of(tx); }
            catch (Exception ex) { ErrorLogUtility.LogError($"Reading the facts of {tx?.Hash} failed: {ex.Message}", "CandidateFacts.Note()"); }
        }

        public static void Forget(string? hash)
        {
            if (!string.IsNullOrEmpty(hash)) ByHash.TryRemove(hash, out _);
        }

        /// <summary>Drops the facts of every row the pool no longer holds.</summary>
        public static void KeepOnly(ICollection<string> live)
        {
            ReadRuleHeights();
            foreach (var gone in ByHash.Keys.Where(h => !live.Contains(h)).ToList())
                ByHash.TryRemove(gone, out _);
        }

        internal static int CountForTests => ByHash.Count;
        /// <summary>How many times a row's text was read (tests).</summary>
        internal static long ReadsForTests => System.Threading.Interlocked.Read(ref _readsForTests);
        private static long _readsForTests;
        internal static void ForgetAllForTests() { ByHash.Clear(); _ruleHeights = null; }
    }
}
