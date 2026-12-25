using System;
using System.Collections.Generic;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Data
{
    /// <summary>
    /// What a block producer can tell about a pool transaction cheaply, before its full check (TransactionData.ProcessTxPool):
    /// whether it can no longer be valid at all. Each answer is one the full check would also give, read from the transaction,
    /// the clock and one state row, so a pool of transactions that die together is cleared without a full check of each.
    /// Node-local: a block is judged as before.
    /// </summary>
    public sealed class ProposalPrecheck
    {
        /// <summary>What the producer does with a candidate before its full check.</summary>
        public enum Verdict
        {
            /// <summary>Checked in full.</summary>
            Check,
            /// <summary>It can no longer be valid: it leaves the pool unchecked.</summary>
            Dead,
            /// <summary>The block cannot take it beside what it took: it waits for a later block, unchecked.</summary>
            Waits,
            /// <summary>What it claims, the block claimed already: held, and offered again if the claim is given back.</summary>
            Held,
        }

        /// <summary>
        /// The token calls a paused token contract refuses (TransactionValidatorService: "Contract is paused"); a TokenMint() from
        /// Globals.TokenMintRulesHeight (LedgerIntegrityRules.TokenMintRefusal).
        /// </summary>
        private static readonly HashSet<string> PausedRefused = new(StringComparer.Ordinal)
        {
            "TokenContractOwnerChange()", "TokenBanAddress()", "TokenTransfer()", "TokenBurn()", "TokenVoteTopicCreate()", "TokenVoteTopicCast()", "TokenMint()",
        };

        private readonly long _height;
        private readonly Dictionary<string, bool> _paused = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _creations = new(StringComparer.OrdinalIgnoreCase);

        /// <param name="height">The height of the block the proposal is for.</param>
        public ProposalPrecheck(long height) => _height = height;

        /// <summary>
        /// Why <paramref name="tx"/> can no longer be valid, as its full check would find it, or null. The sender's balance (one
        /// state row) is read first; what the rules read of the Data comes from <see cref="CandidateFacts"/>, read once from the
        /// text, so a look costs the same however much its sender wrote.
        /// </summary>
        public string? DeadReason(Transaction tx) => tx == null ? null : DeadReason(tx, CandidateFacts.Of(tx));

        internal string? DeadReason(Transaction tx, CandidateFacts facts)
        {
            if (tx == null)
                return null;
            if (VerifiedXCore.Bitcoin.Attestation.BtcAttestTx.IsAttestationType(tx.TransactionType))
                return facts.FormRefusal; // otherwise judged by their own rules
            if (facts.FormRefusal is { } tooLarge)
                return tooLarge; // a Recover() larger than a wallet writes one
            // Text written as a date that no date can hold: the full check refuses it in a mempool and a proposal at every height.
            if (facts.DateTextRefusal is { } dateText && !VerifiedXCore.Bitcoin.FROST.SignedRequestCarry.GoesBackAsMined(tx))
                return dateText;
            // The producer's own first check (signature, then balance) deletes one whose sender cannot pay what it spends. The
            // same row of the sender says too whether a reserve's send would leave less than the reserve must keep, which the
            // full check refuses for good.
            if (!PrivateTransactionTypes.IsZkAuthorizedPrivate(tx.TransactionType) && !string.IsNullOrEmpty(tx.FromAddress))
            {
                var from = StateData.GetSpecificAccountStateTrei(tx.FromAddress);
                if ((from?.Balance ?? 0M) < tx.Amount + tx.Fee)
                    return "its sender's balance does not cover its amount and fee";
                if (from != null && ReserveFloorApplies(tx, facts) && TransactionValidatorService.ReserveFloorRefusal(tx, from.Balance) is { } belowTheFloor)
                    return belowTheFloor;
            }
            // Every rule of the full check that a transaction valid when it came can fail by waiting (ClockRules.Dying).
            if (ClockRules.ProducerRefusal(tx, facts.Clock) is { } byTheClock)
                return byTheClock;
            if (CallsAPausedToken(tx, facts))
                return "its token contract is paused";
            // A name, a Bitcoin address or a shop URL it claims that the state holds already (one registration mined takes them
            // from every sender claiming them): the full check refuses it, with the same look-up, one indexed row.
            if (ClaimTaken(tx, facts) is { } taken)
                return taken;
            // A creation of a contract the state already holds (another's, a burned one's, a watched vault's, one minted): the
            // full check refuses it before any code is read (LedgerIntegrityRules.CreationRefusedByState), read once a contract and sender.
            if (CreationRefused(tx, facts) is { } created)
                return created;
            // A bridge transaction whose Allocations the block's guard cannot read, or that names a lock it does not draw on, is
            // evicted by the producer's own loop before any claim (TransactionData.ProcessTxPool).
            if (VerifiedXCore.Bitcoin.Services.BridgeIntraBlockGuard.AppliesTo(tx.TransactionType) && (facts.BridgeUnreadable ?? facts.BridgeNamesLockNotDrawn) is { } bridge)
                return bridge;
            return null;
        }

        /// <summary>
        /// The reserve's sends the full check holds to the 0.5 VFX a reserve keeps (TransactionValidatorService.ReserveFloorRefusal):
        /// those of a reserve's types but its Register(), CallBack() and Recover(), which the full check judges by their own rules.
        /// </summary>
        private static bool ReserveFloorApplies(Transaction tx, CandidateFacts facts) =>
            tx.FromAddress.StartsWith("xRBX") && tx.TransactionType is TransactionType.TX or TransactionType.RESERVE or TransactionType.NFT_TX
                or TransactionType.FTKN_TX or TransactionType.TKNZ_TX or TransactionType.SC_TX or TransactionType.VBTC_V2_TRANSFER
            && !(tx.TransactionType == TransactionType.RESERVE && facts.Clock.Function is "Register()" or "CallBack()" or "Recover()");

        /// <summary>
        /// Why the full check refuses a create of a name or a shop, or a BTC name transfer, for what it claims that the state holds
        /// already (TransactionValidatorService.AdnrNameTakenRefusal and its siblings), or null: the name or URL from its claim
        /// (TransactionData.ClaimedText; the lists compare without regard to case), the Bitcoin address from its facts.
        /// </summary>
        private string? ClaimTaken(Transaction tx, CandidateFacts facts)
        {
            if (tx.TransactionType == TransactionType.ADNR && !Globals.BadADNRTxList.Contains(tx.Hash))
            {
                var name = TransactionData.ClaimedText(facts.NameClaim, "adnr|");
                switch (facts.Clock.Function)
                {
                    case "AdnrCreate()" when name != null && Adnr.GetAdnr() is { } names:
                        return TransactionValidatorService.AdnrNameTakenRefusal(names, name, _height);
                    case "BTCAdnrCreate()" or "BTCAdnrTransfer()" when BitcoinAdnr.GetBitcoinAdnr() is { } btcNames:
                        return (facts.Clock.Function == "BTCAdnrCreate()" && name != null ? TransactionValidatorService.BtcNameTakenRefusal(btcNames, name) : null)
                            ?? (facts.BtcNameAddress is { } address ? TransactionValidatorService.BtcAddressNamedRefusal(btcNames, address) : null);
                }
            }
            if (tx.TransactionType == TransactionType.DSTR && facts.Clock.Function == "DecShopCreate()" && TransactionData.ClaimedText(facts.NameClaim, "dstr|") is { } url)
                return TransactionValidatorService.ShopUrlTakenRefusal(url);
            return null;
        }

        private string? CreationRefused(Transaction tx, CandidateFacts facts)
        {
            if (facts.CreatedAt(tx, _height) is not { } uid) return null;
            // Keyed by what the rule reads besides the state: the contract, the kind of creation and its sender.
            var key = $"{uid}\u001d{tx.TransactionType}\u001d{facts.ScFunction}\u001d{tx.FromAddress}";
            if (!_creations.TryGetValue(key, out var refusal))
                _creations[key] = refusal = LedgerIntegrityRules.CreationRefusedByState(tx, _height, uid, () => facts.ScFunction);
            return refusal;
        }

        private bool CallsAPausedToken(Transaction tx, CandidateFacts facts)
        {
            if (!LedgerIntegrityRules.ContractFunctionTypes.Contains(tx.TransactionType) || tx.TransactionType == TransactionType.VBTC_V2_CONTRACT_CREATE)
                return false;
            var (function, uid) = facts.Dispatched;
            if (function == null || uid == null || !PausedRefused.Contains(function)
                || (function == "TokenMint()" && _height < Globals.TokenMintRulesHeight))
                return false;
            if (!_paused.TryGetValue(uid, out var paused))
                _paused[uid] = paused = SmartContractStateTrei.IsTokenPaused(uid);
            return paused;
        }
    }
}
