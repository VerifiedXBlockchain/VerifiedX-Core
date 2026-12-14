using VerifiedXCore.Models;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Services
{
    /// <summary>
    /// How a route that received evidence from a peer learns whether VerifyTX refused it for good, and penalises the peer
    /// that relayed it. Evidence is fee-free and its full check verifies two signatures and reads the membership chain, so
    /// evidence no node takes must not be free to send. Node-local: nothing here touches what a block may hold.
    /// </summary>
    public static class EvidenceAdmission
    {
        /// <summary>What VerifyTX found about the evidence it judged within one <see cref="Watch"/>.</summary>
        public sealed class Verdict : IDisposable
        {
            private readonly Verdict? _prior;
            internal Verdict(Verdict? prior) => _prior = prior;
            /// <summary>The evidence was refused for a reason every node gives at every height (<see cref="SlashingEvidence.Judge"/>).</summary>
            public bool RefusedForGood { get; internal set; }
            public void Dispose() => Current.Value = _prior;
        }

        private static readonly AsyncLocal<Verdict?> Current = new();

        /// <summary>Starts noting what VerifyTX finds about evidence, for the received transaction the caller is judging.</summary>
        public static Verdict Watch()
        {
            var verdict = new Verdict(Current.Value);
            Current.Value = verdict;
            return verdict;
        }

        /// <summary>VerifyTX refused evidence; <paramref name="forGood"/> as <see cref="SlashingEvidence.Judge"/> gives it.</summary>
        internal static void Note(bool forGood)
        {
            if (forGood && Current.Value is { } verdict)
                verdict.RefusedForGood = true;
        }

        /// <summary>
        /// Bans <paramref name="peerIP"/> when it relayed evidence that <paramref name="verdict"/> found refused for good. The
        /// ban is BanService's own escalation (a minute for the first two, then longer), and BanService never bans a caster
        /// or a known validator. A refusal that depends on timing (the window, a row recorded meanwhile, the membership chain)
        /// or on this node's list of chain epochs (another epoch named, an election signature over a text naming the epoch)
        /// costs the relayer nothing: an honest node may have admitted it a moment before, or with its own list. True when the
        /// peer was penalised.
        /// </summary>
        public static bool PenaliseRelayer(string? peerIP, Transaction? tx, Verdict verdict, string location)
        {
            if (tx?.TransactionType != TransactionType.VALIDATOR_EVIDENCE || !verdict.RefusedForGood || string.IsNullOrWhiteSpace(peerIP))
                return false;
            BanService.BanPeer(peerIP, $"Relayed evidence {tx.Hash} that no node takes.", location);
            return true;
        }
    }
}
