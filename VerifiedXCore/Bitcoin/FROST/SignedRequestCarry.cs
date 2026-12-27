using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;

namespace VerifiedXCore.Bitcoin.FROST
{
    /// <summary>
    /// A withdrawal request this validator gave a share for, carried over a rewind that removes its block. The share is
    /// out: the Bitcoin transaction stays payable whatever this chain does, so the request must stand on the chain the
    /// node ends up on, or its escrow is given back as if nothing had been paid. The request is the requester's own
    /// signed transaction; it is put back in the mempool, as a node does with what a replaced block held, and mined
    /// again by the ordinary rules. A validator's rule, not a block's: a node that gave no share holds nothing. Where the
    /// removed block carried the booking of its payment instead (<see cref="TransactionType.VBTC_V2_PAYMENT_BOOKED"/>), the
    /// request the booking carries is held, and its payment is booked again.
    /// A raise of such a withdrawal's Bitcoin fee is held with it, and the higher rate a holder asked for its bridge exit: a
    /// payment signed at that fee pays less than the chain without the raise takes for the withdrawal's own, which would
    /// refund it although Bitcoin paid it. So is a holder's cancellation of its exit: the burn may have been given back on
    /// Base for it, and a chain without it pays the exit as well.
    /// From <see cref="Globals.SignedPaymentSettlesHeight"/> a payment this validator signed that the chain did not take for its
    /// withdrawal is booked for it, whether the request is held here or stands on the chain, with the raise its requester signed
    /// where its fee needs one (<see cref="BookSignedPaymentsAsync"/>); a raise is held until the withdrawal is paid, or none of the
    /// payments this validator signed for it can still pay it.
    /// A vault's re-key goes the same way on every node: Bitcoin may already have been paid to the key it made (a sweep, a
    /// fee bump's change, a released coin), and only a chain that records that key can move it again. It is held until one
    /// does. The creation of a vault whose key this node has a share of is kept as well: people may have paid Bitcoin to its
    /// address. While either is held, the clean-up of abandoned shares leaves its key's alone (<see cref="HeldKeys"/>).
    /// A creation or a fee raise goes in again as it was signed while it is young enough. After that only its sender can make
    /// it again, so a wallet holds its own too, and signs them anew (<see cref="SendAnewAsync"/>).
    /// </summary>
    public static class SignedRequestCarry
    {
        public class Carried
        {
            public long Id { get; set; }
            public string TxHash { get; set; } = string.Empty;
            public string TxJson { get; set; } = string.Empty;
            public long RemovedAtHeight { get; set; }
            public long HeldAt { get; set; }
            public int Attempts { get; set; }
            public string LastRefusal { get; set; } = string.Empty;
            /// <summary>Whether the operator was told that this is not back on the chain after <see cref="ReportAfterSeconds"/>; it stays held.</summary>
            public bool Reported { get; set; }
            /// <summary>
            /// Of a held release: the Bitcoin transactions the chain fixed for it, one for each time it was removed. Empty when the state
            /// could not say: it is then held until the withdrawal is paid or released.
            /// </summary>
            public List<string> ReleaseTxids { get; set; } = new();
            /// <summary>
            /// Of a held exit rate: whether the chain had fixed a transaction of the exit at it, so one may be signed, and whether each
            /// part of the exit had one at it or a higher rate. False when it had not, or the state could not say.
            /// </summary>
            public bool RateFixed { get; set; }
            public bool RateBorne { get; set; }
        }

        /// <summary>
        /// Taken where a row is held and where one is let go or written back by a pass: a rewind that holds a row while a pass
        /// judges it, against the state the rewind is about to take away, had it deleted under it.
        /// </summary>
        private static readonly object Gate = new();

        public const string CollectionName = "rsrv_frost_signed_requests_carried";

        private static ILiteCollection<Carried>? Coll()
        {
            var db = DbContext.DB_vBTC;
            if (db == null) return null;
            var c = db.GetCollection<Carried>(CollectionName);
            c.EnsureIndex(x => x.TxHash, false);
            return c;
        }

        /// <summary>Whether this node may put a transaction back now: at the network's height, on a moving chain. Replaceable for tests.</summary>
        internal static Func<bool> AtNetworkHeight = () => Services.VBTCCancellationVoteService.NodeIsAtNetworkHeight().Ready;
        /// <summary>Whether this validator gave a share for a request; throws when its evidence cannot be read. Replaceable for tests.</summary>
        internal static Func<string, bool> SignedFor = FrostSignedWithdrawalEvidence.AnyFor;
        /// <summary>Sends a transaction this node put back in its mempool to its peers. Replaceable for tests.</summary>
        internal static Func<Transaction, Task> Broadcast = P2P.P2PClient.SendTXMempool;

        /// <summary>The requests held now.</summary>
        public static List<Carried> Held() => Coll()?.FindAll().ToList() ?? new List<Carried>();

        /// <summary>The transaction a row holds; null when it cannot be read back.</summary>
        private static Transaction? TransactionOf(Carried row)
        {
            try { return JsonConvert.DeserializeObject<Transaction>(row.TxJson); } catch { return null; }
        }

        /// <summary>
        /// How long a request or a re-key is held before the operator is told that the chain has not taken it back. It is tried
        /// on: the payment this validator signed may confirm on Bitcoin at any time after, and is booked then. Only while
        /// payments are not booked yet (<see cref="Globals.OrphanedPaymentBookingHeight"/>) a request is let go after it.
        /// </summary>
        internal const long ReportAfterSeconds = 3 * 24 * 60 * 60;

        /// <summary>The id a held re-key's or vault creation's key shares are filed under, and the group key where the transaction's own fields name it.</summary>
        private static (string Uid, string? GroupKey) KeyOf(Transaction tx, long height)
        {
            if (tx.TransactionType != TransactionType.VBTC_V2_VAULT_REKEY) return (LedgerIntegrityRules.CreatedContractUid(tx, height) ?? "", null);
            var proof = VerifiedXCore.Bitcoin.Attestation.BtcRekey.TryParse(tx.Data, out var rekey, out _) && rekey != null ? FrostDkgAttestation.ParseProof(rekey.DKGProof) : null;
            return (proof?.ContractUID ?? "", proof?.GroupPublicKey);
        }

        /// <summary>Whether a transaction is held for a payment signed under it, not for a key whose shares are kept with it.</summary>
        private static bool HeldForAPayment(Transaction tx) =>
            tx.TransactionType is TransactionType.VBTC_V2_WITHDRAWAL_REQUEST or TransactionType.VBTC_V2_COIN_PIN or TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL;

        /// <summary>
        /// The transaction a row holds with all a pass needs of it: its hash and, for one held for its key, that key's id. Null
        /// when it cannot be read back: such a row says nothing about what it is held for, so it is never let go.
        /// </summary>
        private static Transaction? ReadBack(Carried row) =>
            TransactionOf(row) is { } tx && !string.IsNullOrEmpty(tx.Hash)
            && (HeldForAPayment(tx) || KeyOf(tx, row.RemovedAtHeight).Uid != "") ? tx : null;

        /// <summary>
        /// The keys whose shares are not abandoned while what made them is held here: those of re-keys and vault creations a
        /// rewind removed, each with its vault. Throws when the store or a row cannot be read, so nothing is taken for
        /// abandoned then.
        /// </summary>
        internal static List<(string Uid, string? GroupKey, string Vault)> HeldKeys()
        {
            var c = Coll() ?? throw new System.IO.IOException("the vBTC store is not open");
            var keys = new List<(string Uid, string? GroupKey, string Vault)>();
            foreach (var row in c.FindAll().ToList())
            {
                var tx = ReadBack(row) ?? throw new System.IO.InvalidDataException($"held transaction {row.TxHash} cannot be read back");
                if (HeldForAPayment(tx)) continue;
                var (uid, groupKey) = KeyOf(tx, row.RemovedAtHeight);
                keys.Add((uid, groupKey, VerifiedXCore.Bitcoin.Attestation.BtcRekey.TryParse(tx.Data, out var rekey, out _) && rekey != null ? rekey.ContractUID : uid));
            }
            return keys;
        }

        /// <summary>
        /// Whether a transaction past the age limit stays in this node's mempool: a withdrawal request held here, once a key
        /// holder's block may carry it at any age (Globals.VreeActivationHeight). Before that height nothing is kept.
        /// </summary>
        public static bool KeepsPastTheAgeLimit(Transaction tx)
        {
            if (tx?.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST || string.IsNullOrEmpty(tx.Hash)) return false;
            if (!LedgerIntegrityRules.AgedRequestRuleActive((Globals.LastBlock?.Height ?? -1) + 1)) return false;
            if (TimeUtil.GetTime() - tx.Timestamp > LedgerIntegrityRules.AgedRequestMaxAgeSeconds) return false;
            try { return Coll()?.Exists(x => x.TxHash == tx.Hash) == true; }
            catch { return false; }
        }

        /// <summary>
        /// Whether a request held here goes in again as it was mined, with text the pool otherwise refuses
        /// (ConsensusData.DateTextRefusal). Only while blocks take that text (below Globals.SameBlockReadsHeight); up to the age
        /// limit, past which no block below that height finds its vaults' key holders in it; and with no part of it standing on
        /// this chain or being booked, which those blocks do not see either. Otherwise its payment is booked (BookAsync).
        /// </summary>
        public static bool GoesBackAsMined(Transaction tx)
        {
            if (tx?.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST || string.IsNullOrEmpty(tx.Hash)) return false;
            if ((Globals.LastBlock?.Height ?? 0) + 1 >= Globals.SameBlockReadsHeight || TimeUtil.GetTime() - tx.Timestamp > Globals.MaxTxAgeSeconds) return false;
            try
            {
                // The held copy, not what a sender put under its hash: that is not checked yet.
                var row = Coll()?.FindOne(x => x.TxHash == tx.Hash);
                if (row == null || TransactionOf(row)?.Data != tx.Data) return false;
                return !VerifiedXCore.Bitcoin.Services.VBTCService.GetVbtcV2WithdrawalOutflows(tx, asWritten: true).Any(o =>
                    VBTCWithdrawalRequest.GetByTransactionHash(tx.Hash, o.ScUid)?.RequestBlockHeight > 0
                    || VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.BookingOfRequestInMempool(tx.Hash, o.ScUid));
            }
            catch { return false; }
        }

        /// <summary>
        /// What is held when <paramref name="tx"/> goes with its block, and how the log names it; null when nothing is. A
        /// withdrawal request this validator gave a share for, the same request when what goes is the booking of its payment
        /// (once booked it is held no longer), with the raise the booking carried, a raise of such a request's Bitcoin fee, a vault's re-key (on every node: one started to go back to a block has not read yet that it validates,
        /// and one that stopped validating still has its shares), a holder's control of its bridge exit (on every node: anyone
        /// may send it), and a creation whose key this node has a share of. A raise and a vault's creation also where this
        /// node has their sender's account (<see cref="IsOwn"/>).
        /// </summary>
        private static IEnumerable<(Transaction Kept, string Name)> KeptOf(Transaction? tx, long height)
        {
            if (OneKeptOf(tx, height) is not { } kept) yield break;
            yield return kept;
            if (tx!.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED && VerifiedXCore.Bitcoin.Attestation.BtcPaymentBooking.TryParse(tx.Data, out var booking, out _)
                && VerifiedXCore.Bitcoin.Attestation.BtcPaymentBooking.RaiseOf(booking!) is { } raise && !string.IsNullOrEmpty(raise.Hash))
                yield return (raise, $"The fee raise {raise.Hash} in that booking");
        }

        private static (Transaction Kept, string Name)? OneKeptOf(Transaction? tx, long height)
        {
            if (tx == null || string.IsNullOrEmpty(tx.Hash)) return null;
            switch (tx.TransactionType)
            {
                case TransactionType.VBTC_V2_VAULT_REKEY:
                    return (tx, $"Vault re-key {tx.Hash}");
                case TransactionType.VBTC_V2_WITHDRAWAL_REQUEST:
                    return SignedFor(tx.Hash) ? (tx, $"Withdrawal request {tx.Hash}, which this validator signed for,") : null;
                case TransactionType.VBTC_V2_COIN_PIN:
                    return VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.FeeBumpAsked(tx, height) is { } raise && (SignedFor(raise.RequestHash) || IsOwn(tx, height))
                        ? (tx, $"The fee raise {tx.Hash} of withdrawal request {raise.RequestHash}") : null;
                case TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL:
                    return VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ParseExitControl(tx.Data, height) is { } control ? (tx, NameOf(control, tx)) : null;
                case TransactionType.VBTC_V2_PAYMENT_BOOKED:
                    return VerifiedXCore.Bitcoin.Attestation.BtcPaymentBooking.TryParse(tx.Data, out var booking, out _)
                        && VerifiedXCore.Bitcoin.Attestation.BtcPaymentBooking.RequestOf(booking!) is { } request && !string.IsNullOrEmpty(request.Hash) && SignedFor(request.Hash)
                        ? (request, $"The booking of withdrawal request {request.Hash}, which this validator signed for,") : null;
                default:
                    return LedgerIntegrityRules.CreatedContractUid(tx, height) is { } created && (Models.FrostValidatorKeyStore.FiledUnder(created).Exists() || IsOwn(tx, height))
                        ? (tx, $"The creation {tx.Hash} of vault {created}") : null;
            }
        }

        /// <summary>
        /// Whether this wallet has the account that sent a vault's creation or a fee raise: it can make the transaction again. A
        /// release is its user's to send again: without it the user has the whole amount back or the payment asked for.
        /// </summary>
        private static bool IsOwn(Transaction tx, long height) =>
            (tx.TransactionType == TransactionType.VBTC_V2_CONTRACT_CREATE || VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.FeeBumpAsked(tx, height) is { IsRelease: false })
            && OwnAccount(tx.FromAddress) != null;

        private static string NameOf(VerifiedXCore.Bitcoin.Attestation.ExitControl control, Transaction tx) =>
            (control.Action == VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.RateAction ? $"The fee rate of {control.FeeRate} sat/vB" : "The cancellation") + $" asked in {tx.Hash} for the exit of burn {control.BurnHash}";

        /// <summary>This wallet's account at exactly <paramref name="address"/> (the store's look-up ignores case), or null.</summary>
        private static Account? OwnAccount(string address) => AccountData.GetSingleAccount(address) is { } account && account.Address == address ? account : null;

        /// <summary>
        /// Holds what <see cref="KeptOf"/> names in <paramref name="removed"/>, before the blocks go: from now on for its whole
        /// time, also what is held from before. Returns how many were held. Throws when one cannot be saved or the evidence
        /// cannot be read: the caller must not remove the blocks then, or a signed-for request would be lost with them.
        /// Every path that removes blocks which can carry one of these goes through <see cref="HoldAbove"/>.
        /// </summary>
        public static int Hold(IEnumerable<Block> removed)
        {
            var held = 0;
            var c = Coll() ?? throw new System.IO.IOException("the vBTC store is not open");
            foreach (var block in removed)
            {
                foreach (var tx in block.Transactions ?? new List<Transaction>())
                {
                    foreach (var keep in KeptOf(tx, block.Height))
                    {
                        var hash = keep.Kept.Hash;
                        lock (Gate)
                        {
                            var row = c.FindOne(x => x.TxHash == hash) ?? new Carried { TxHash = hash };
                            row.TxJson = JsonConvert.SerializeObject(keep.Kept);
                            row.RemovedAtHeight = block.Height;
                            row.HeldAt = TimeUtil.GetTime();
                            row.Reported = false;
                            if (ReleaseTxidOf(keep.Kept, block.Height) is { } txid && !row.ReleaseTxids.Contains(txid)) row.ReleaseTxids.Add(txid);
                            var (rateFixed, rateBorne) = RateFixedOf(keep.Kept, block.Height);
                            (row.RateFixed, row.RateBorne) = (row.RateFixed || rateFixed, row.RateBorne || rateBorne);
                            if (row.Id == 0) c.Insert(row); else c.Update(row);
                        }
                        held++;
                        var line = $"{keep.Name} in block {block.Height} goes with the block; it is held.";
                        LogUtility.Log(line, "SignedRequestCarry.Hold()");
                        ConsoleWriterService.Output(line);
                    }
                }
            }
            return held;
        }

        /// <summary>
        /// The Bitcoin transaction the chain fixed for a release, read before a rewind takes that away; null when it is none, or the
        /// state cannot say. That never stops a rewind, which may be the cure for that state.
        /// </summary>
        private static string? ReleaseTxidOf(Transaction tx, long height)
        {
            if (VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.FeeBumpAsked(tx, height) is not { IsRelease: true } asked) return null;
            try { return WithdrawalOf(tx)?.Pins.LastOrDefault(p => p.IsRelease && p.FeeRate == asked.FeeRate)?.Txid; }
            catch (Exception ex)
            {
                LogUtility.Log($"The Bitcoin transaction of release {tx.Hash} could not be read: {ex.Message}", "SignedRequestCarry.Hold()");
                return null;
            }
        }

        /// <summary>What the chain has of a held exit rate (<see cref="Carried.RateFixed"/>), read as <see cref="ReleaseTxidOf"/> reads.</summary>
        private static (bool Fixed, bool Borne) RateFixedOf(Transaction tx, long height)
        {
            if (tx.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL || VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ParseExitControl(tx.Data, height) is not { } asked) return default;
            try { return VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitRateFixed(asked); }
            catch (Exception ex)
            {
                LogUtility.Log($"The exit that {tx.Hash} asks a rate for could not be read: {ex.Message}", "SignedRequestCarry.Hold()");
                return default;
            }
        }

        /// <summary>The withdrawal a fee raise or a release is for, as this chain has it, or null.</summary>
        private static VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalRow? WithdrawalOf(Transaction raise) =>
            VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.FeeBumpRef(raise) is { } reference ? VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Withdrawal(reference) : null;

        /// <summary>
        /// <see cref="Hold"/> for the stored blocks above <paramref name="height"/>, which are about to be removed. Ten heights
        /// a query: one over all of them keeps every page it reads until it ends, and an operator may go back a long way.
        /// </summary>
        public static int HoldAbove(long height)
        {
            var blocks = Block.GetBlocks();
            IEnumerable<Block> Above()
            {
                var top = blocks.FindOne(Query.All(nameof(Block.Height), Query.Descending))?.Height ?? -1;
                for (var from = height + 1; from <= top; from += 10)
                    foreach (var block in blocks.Find(DbQuery.Between(nameof(Block.Height), from, from + 9)).ToList())
                        yield return block;
            }
            return Hold(Above());
        }

        /// <summary>
        /// Whether a payment this validator signed for a withdrawal request on a vault may still pay it: the chain keeps it, taken for
        /// no other withdrawal and still within the time one is booked, or none of the coins it spends is spent yet. A record that
        /// does not name its coins may. Throws when its records cannot be read.
        /// </summary>
        internal static bool MayStillPay(string requestHash, string scUID)
        {
            var oldest = VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight - VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.RememberedPaymentBlocks;
            return FrostSignedWithdrawalEvidence.SignedFor(requestHash, scUID).Any(e =>
                VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Payment(e.BtcTxId, scUID) is { Dropped: false } kept ? kept.ClaimedByRef == null && kept.SeenAtVfxHeight >= oldest
                : VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.CoinsAt(e.Outpoints).Values.All(c => c.Status != VerifiedXCore.Bitcoin.Attestation.VaultCoinStatus.Spent));
        }

        /// <summary>
        /// Why this validator takes no cancellation of a withdrawal it signed a Bitcoin payment for that may still confirm, into its mempool or
        /// a block of its own; null for any other transaction. A withdrawal can be cancelled only while the chain has fixed
        /// nothing for it, so that payment was signed on a chain that was left: once it confirms the vault has paid, and the
        /// cancellation has refunded it. A validator's rule, not a block's: no other node can know what was signed.
        /// </summary>
        public static string? CancellationRefusal(Transaction tx)
        {
            if (VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.CancelledBy(tx) is not { } row) return null;
            try
            {
                return MayStillPay(row.RequestHash, row.SmartContractUID)
                    ? "This node signed a Bitcoin payment for this withdrawal before the chain was rewound, and it may still confirm, so it does not take its cancellation." : null;
            }
            catch (Exception ex)
            {
                LogUtility.Log($"Cancellation {tx.Hash} not taken: the signing records cannot be read ({ex.Message}).", "SignedRequestCarry.CancellationRefusal()");
                return "This node cannot read just now what it signed for this withdrawal, so it does not take its cancellation. Try again in a moment.";
            }
        }

        /// <summary>Of the fee raises held here, the one that names the highest rate for each withdrawal on this chain, by the withdrawal's reference.</summary>
        private static Dictionary<string, Transaction> HighestHeldRaises() =>
            Held().Select(row => (tx: TransactionOf(row), row.RemovedAtHeight)).Where(h => h.tx?.TransactionType == TransactionType.VBTC_V2_COIN_PIN)
                .Select(h => (h.tx, asked: VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.FeeBumpAsked(h.tx!, h.RemovedAtHeight), of: WithdrawalOf(h.tx!)?.Ref))
                .Where(h => h.of != null && h.asked is { IsRelease: false }).GroupBy(h => h.of!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(h => h.asked!.Value.FeeRate).First().tx!, StringComparer.Ordinal);

        /// <summary>
        /// Books the payments the chain keeps as made for nothing open that this validator signed, each for the withdrawal it is owed to, where
        /// that is on this chain and unpaid (BtcPaymentBooking, version 2). One whose request is not on this chain is booked
        /// from the request held here (<see cref="BookAsync"/>).
        /// </summary>
        private static async Task BookSignedPaymentsAsync(List<string> put)
        {
            var height = VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight;
            if (height < Globals.SignedPaymentSettlesHeight) return;
            Dictionary<string, Transaction>? raises = null; // read for the first payment whose fee needs one
            foreach (var payment in VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.UnclaimedPaymentsSeenSince(height - VerifiedXCore.Bitcoin.Attestation.BtcAttestRules.RememberedPaymentBlocks))
            {
                try
                {
                    foreach (var requestHash in VerifiedXCore.Bitcoin.Attestation.BtcPaymentBookingAttest.OwedTo(payment.SmartContractUID, payment.Txid))
                    {
                        if (VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.BookingInMempool(payment.Id)) break;
                        if (VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.BookingOfRequestInMempool(requestHash, payment.SmartContractUID)
                            || RequestOnChain(requestHash, payment.SmartContractUID) is not { } request) continue;
                        Transaction? raise = null;
                        var why = VerifiedXCore.Bitcoin.Attestation.BtcPaymentBooking.RefusalUnattested(request, payment, height, null);
                        if (why != null && (raises ??= HighestHeldRaises()).TryGetValue(VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.RefOf(requestHash, payment.SmartContractUID), out raise))
                            why = VerifiedXCore.Bitcoin.Attestation.BtcPaymentBooking.RefusalUnattested(request, payment, height, raise);
                        Transaction? booking = null;
                        if (why == null) (booking, why) = await SendBookingAsync(request, payment, onChain: true, raise);
                        if (booking != null) put.Add(booking.Hash);
                        else NoteNotBooked(payment, requestHash, why);
                    }
                }
                catch (Exception ex)
                {
                    LogUtility.Log($"Payment {payment.Txid} of vault {payment.SmartContractUID} could not be judged this pass: {ex.Message}", "SignedRequestCarry.BookSignedPaymentsAsync()");
                }
            }
        }

        /// <summary>A withdrawal request that is on this chain, as its requester signed it: from its block, or as held here. Null for any other.</summary>
        private static Transaction? RequestOnChain(string requestHash, string scUID) =>
            VBTCWithdrawalRequest.GetByTransactionHash(requestHash, scUID)?.RequestBlockHeight is not (> 0 and var minedIn) ? null
            : BlockchainData.GetBlockByHeight(minedIn)?.Transactions?.FirstOrDefault(t => t.Hash == requestHash)
              ?? Held().Where(r => r.TxHash == requestHash).Select(TransactionOf).FirstOrDefault();

        /// <summary>Why a payment was not booked, as last logged: logged again only when it changes, as it is tried every pass for days.</summary>
        private static readonly Dictionary<string, string> NotBooked = new(StringComparer.Ordinal);
        private static void NoteNotBooked(VerifiedXCore.Bitcoin.Attestation.VaultPaymentRow payment, string requestHash, string? why)
        {
            var key = payment.Id + "|" + requestHash;
            if (NotBooked.TryGetValue(key, out var last) && last == why) return;
            if (NotBooked.Count >= 1_000) NotBooked.Clear();
            NotBooked[key] = why ?? "";
            LogUtility.Log($"Payment {payment.Txid} of vault {payment.SmartContractUID} for withdrawal request {requestHash} not booked: {why}", "SignedRequestCarry.BookSignedPaymentsAsync()");
        }

        /// <summary>Makes a booking with its holders' word, puts it in this node's mempool and sends it on; or why not.</summary>
        private static async Task<(Transaction? Sent, string? Why)> SendBookingAsync(Transaction request, VerifiedXCore.Bitcoin.Attestation.VaultPaymentRow payment, bool onChain = false, Transaction? raise = null)
        {
            var attestations = await VerifiedXCore.Bitcoin.Attestation.BtcPaymentBookingAttest.GatherAsync(payment, request.Hash);
            var booking = VerifiedXCore.Bitcoin.Attestation.BtcPaymentBooking.Create(request, payment.SmartContractUID, payment.Txid, attestations, onChain, raise);
            var (ok, why) = await TransactionValidatorService.VerifyTX(booking);
            if (!ok) return (null, why);
            booking.TransactionRating = await TransactionRatingService.GetTransactionRating(booking);
            if (!MempoolEvictionUtility.TryAdmitAndInsert(booking, TransactionData.GetPool(), out var full)) return (null, full);
            try { await Broadcast(booking); } catch (Exception ex) { LogUtility.Log($"Sending payment booking {booking.Hash} on failed: {ex.Message}", "SignedRequestCarry.SendBookingAsync()"); }
            return (booking, null);
        }

        /// <summary>
        /// A booking of <paramref name="request"/> by a payment the chain keeps for one of its vaults, put in this node's
        /// mempool and sent on; null when there is none to make (before the booking height, no such payment yet, or it is
        /// booked already).
        /// </summary>
        internal static async Task<List<Transaction>> BookAsync(Transaction request)
        {
            var sent = new List<Transaction>();
            var height = VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight;
            if (!VerifiedXCore.Bitcoin.Attestation.BtcPaymentBooking.Active(height)) return sent;
            foreach (var scUID in VerifiedXCore.Bitcoin.Services.VBTCService.GetVbtcV2WithdrawalOutflows(request, asWritten: true).Select(o => o.ScUid).Distinct(StringComparer.Ordinal))
            {
                // A booking of this part already waiting: nothing more to send for it now.
                if (VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.BookingOfRequestInMempool(request.Hash, scUID)) continue;
                // Each payment that would pay it, the one this validator signed for it first, until its holders vouch for one.
                foreach (var payment in VerifiedXCore.Bitcoin.Attestation.BtcPaymentBooking.BookablePayments(request, scUID, height))
                {
                    if (VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.BookingInMempool(payment.Id)) continue; // another request's booking of it waits
                    var (booking, why) = await SendBookingAsync(request, payment);
                    if (booking == null)
                    {
                        LogUtility.Log($"Payment {payment.Txid} of vault {scUID} for withdrawal request {request.Hash} not booked: {why}", "SignedRequestCarry.BookAsync()");
                        continue;
                    }
                    sent.Add(booking);
                    break;
                }
            }
            return sent;
        }

        /// <summary>
        /// One pass over the held requests: one not on this chain is put back in the mempool and sent on; one that stands
        /// on this chain again is let go. While payments are not booked yet, one the chain can no longer take (its timestamp past
        /// the age a block accepts, or held for <see cref="ReportAfterSeconds"/> without being mined) is let go with the loss
        /// named, for the operator; from then on it stays held, and the operator is told. Returns the hashes put back this pass.
        /// </summary>
        public static async Task<List<string>> ResubmitDueAsync()
        {
            await OnePass.WaitAsync();
            try { return await PassAsync(); }
            finally { OnePass.Release(); }
        }

        /// <param name="ownOnly">Sends only what this wallet's accounts sent (<see cref="IsOwn"/>).</param>
        private static async Task<List<string>> PassAsync(bool ownOnly = false)
        {
            var put = new List<string>();
            var c = Coll();
            if (c == null || !AtNetworkHeight()) return put;
            if (!ownOnly) await BookSignedPaymentsAsync(put);
            var held = c.FindAll().Select(row => (Row: row, Tx: ReadBack(row))).ToList();
            foreach (var (row, tx) in held.OrderBy(h => Turn(h.Row, h.Tx)))
            {
                try { if (!ownOnly || tx != null && (IsOwn(tx, row.RemovedAtHeight) || tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL)) await ResubmitAsync(c, row, tx, put, ownOnly); }
                catch (Exception ex)
                {
                    // No verdict on this one now (a fault of this node, or it is reading as much contract code as it does at once):
                    // it is held for the next pass, and those after it have this one.
                    LogUtility.Log($"Held transaction {row.TxHash} could not be judged this pass: {ex.Message}", "SignedRequestCarry.ResubmitDueAsync()");
                }
            }
            return put;
        }

        /// <summary>
        /// One control of a burn's exit waits in the mempool at a time, and a rate is taken only above the last: a cancellation
        /// goes first, then the highest rate each part of the exit had a transaction at: a payment signed at it or at a lower one is
        /// then the exit's own, however soon it is reported. The others follow, the lowest first: after one that a part cannot bear,
        /// or can no more on other coins, that part would have no transaction at a lower one. All else in the order it was held.
        /// </summary>
        private static long Turn(Carried row, Transaction? tx) =>
            tx?.TransactionType != TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL || VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ParseExitControl(tx.Data, row.RemovedAtHeight) is not { } control ? 0
            : control.Action != VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.RateAction ? -1
            : row.RateFixed && row.RateBorne && !CannotBear(control) ? VerifiedXCore.Bitcoin.Attestation.BtcCanonicalWithdrawal.MaxFeeRate + 1 - control.FeeRate
            : VerifiedXCore.Bitcoin.Attestation.BtcCanonicalWithdrawal.MaxFeeRate + control.FeeRate;

        private static bool CannotBear(VerifiedXCore.Bitcoin.Attestation.ExitControl rate)
        {
            try { return VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitCannotBear(rate.BurnHash, rate.FeeRate); }
            catch { return true; }                      // said when its own turn comes; an exit that cannot be read keeps no other row from its turn
        }

        /// <summary>One pass at a time: two would make a wallet's transaction anew twice.</summary>
        private static readonly System.Threading.SemaphoreSlim OnePass = new(1, 1);

        /// <summary>
        /// The passes of any node for what its own wallet sent. A validator's over all it holds run with its votes
        /// (VBTCCancellationVoteService.VoteLoop); one that runs already has this one's rows too.
        /// </summary>
        public static Task OwnLoop() => PausableLoop.RunAsync(OwnPassAsync, 180_000, "SignedRequestCarry.OwnLoop");
        internal static async Task OwnPassAsync()
        {
            if (!await OnePass.WaitAsync(0)) return;
            try { await DbBackgroundWork.RunAsync(() => PassAsync(ownOnly: true)); }
            finally { OnePass.Release(); }
        }

        /// <summary>
        /// Lets a row go when <paramref name="over"/> says so, and says whether it did. Not while a restore runs, which holds
        /// first and then takes away the state the answer is read from, and not a row held again since this pass read it.
        /// </summary>
        private static bool LetGo(ILiteCollection<Carried> c, Carried row, Func<bool> over)
        {
            lock (Gate) return !SnapshotRestoreUtility.IsRestoreRunning && AsRead(c, row) && over() && c.Delete(row.Id);
        }

        /// <summary>Whether a row is as this pass read it: not held again since.</summary>
        private static bool AsRead(ILiteCollection<Carried> c, Carried row) => c.FindById(row.Id)?.HeldAt == row.HeldAt;

        /// <summary>Whether a row is held longer than the operator is left untold (<see cref="ReportAfterSeconds"/>).</summary>
        private static bool HeldTooLong(Carried row) => TimeUtil.GetTime() - row.HeldAt > ReportAfterSeconds;

        /// <summary>
        /// Writes down a try that did not put <paramref name="name"/> back. The operator is told once, when it is
        /// <paramref name="overdue"/>; from then on only a new reason is logged, as it may be held for months.
        /// </summary>
        private static void NotPutBack(ILiteCollection<Carried> c, Carried row, string name, string? why, bool overdue, string atStake)
        {
            var (told, sameReason) = (row.Reported, string.Equals(row.LastRefusal, why ?? string.Empty, StringComparison.Ordinal));
            row.Attempts++;
            row.LastRefusal = why ?? string.Empty;
            row.Reported |= overdue;
            lock (Gate) if (AsRead(c, row)) c.Update(row);
            if (row.Reported && !told)
            {
                var after = HeldTooLong(row) ? $" after {ReportAfterSeconds / 86400} days" : "";
                var line = $"{name} (removed with block {row.RemovedAtHeight}) is not back on this chain{after} ({why}). {atStake} It stays held and is tried on. Operator attention required.";
                ErrorLogUtility.LogError(line, "SignedRequestCarry.ResubmitDueAsync()");
                ConsoleWriterService.Output(line);
            }
            else if (!told || !sameReason)
                LogUtility.Log($"{name} not put back yet ({why}); attempt {row.Attempts}.", "SignedRequestCarry.ResubmitDueAsync()");
        }

        /// <param name="tx">What the row holds (<see cref="ReadBack"/>).</param>
        private static async Task ResubmitAsync(ILiteCollection<Carried> c, Carried row, Transaction? tx, List<string> put, bool ownOnly)
        {
            if (tx == null)
            {
                // Dropped, nothing would say any more that a key's shares are held for it (HeldKeys). Another rewind that holds
                // it again writes it anew.
                if (row.Reported) return;
                row.Reported = true;
                lock (Gate) if (AsRead(c, row)) c.Update(row);
                var unread = $"Held transaction {row.TxHash} (removed with block {row.RemovedAtHeight}) cannot be read back. It stays held, and no key share is cleaned up while it does. Operator attention required.";
                ErrorLogUtility.LogError(unread, "SignedRequestCarry.ResubmitDueAsync()");
                ConsoleWriterService.Output(unread);
                return;
            }
            if (tx.TransactionType == TransactionType.VBTC_V2_VAULT_REKEY)
            {
                if (await ResubmitRekeyAsync(c, row, tx) is { } sent) put.Add(sent);
                return;
            }
            if (tx.TransactionType == TransactionType.VBTC_V2_COIN_PIN)
            {
                if (await ResubmitFeeRaiseAsync(c, row, tx) is { } sent) put.Add(sent);
                return;
            }
            if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL)
            {
                if (await ResubmitExitControlAsync(c, row, tx, letGoOnly: ownOnly) is { } sent) put.Add(sent);
                return;
            }
            if (tx.TransactionType != TransactionType.VBTC_V2_WITHDRAWAL_REQUEST)
            {
                if (await ResubmitCreationAsync(c, row, tx) is { } sent) put.Add(sent);
                return;
            }
            // Held until it stands on every vault it withdraws from: mined again, or each vault's part booked.
            var vaults = VerifiedXCore.Bitcoin.Services.VBTCService.GetVbtcV2WithdrawalOutflows(tx, asWritten: true).Select(o => o.ScUid).Distinct(StringComparer.Ordinal).ToList();
            bool Stands() => vaults.Count > 0 && vaults.All(v => VBTCWithdrawalRequest.GetByTransactionHash(tx.Hash, v)?.RequestBlockHeight > 0);
            if (Stands())
            {
                if (LetGo(c, row, Stands))
                    LogUtility.Log($"Withdrawal request {tx.Hash} stands on this chain again; no longer held.", "SignedRequestCarry.ResubmitDueAsync()");
                return;
            }
            var pool = TransactionData.GetPool();
            var heldTooLong = HeldTooLong(row);
            if (!heldTooLong && pool.FindOne(x => x.Hash == tx.Hash) != null)
            {
                if (ConsensusData.DateTextRefusal(tx) == null || GoesBackAsMined(tx)) return;
                pool.DeleteManySafe(x => x.Hash == tx.Hash); // no block takes it any more: out, so its payment can be booked
            }

            var (ok, why) = heldTooLong ? (false, $"held for more than {ReportAfterSeconds / 3600} hours without being mined") : await TransactionValidatorService.VerifyTX(tx);
            if (ok)
            {
                // Rated as the pool rates what it takes, or this node would never propose it.
                tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                if (!MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var reason)) { why = reason; ok = false; }
            }
            // Not mined again (it is too old, say): where the chain keeps the payment this validator signed for a vault's
            // part, the payment is booked against its requester instead, while the requester still holds what it asked for.
            // The request stays held until every part stands, so a part whose payment is reported later is booked then.
            if (!ok && await BookAsync(tx) is { Count: > 0 } booked)
            {
                put.AddRange(booked.Select(b => b.Hash));
                row.Attempts++;
                row.LastRefusal = why ?? string.Empty;
                lock (Gate) if (AsRead(c, row)) c.Update(row);
                LogUtility.Log($"Withdrawal request {tx.Hash} (removed with block {row.RemovedAtHeight}) could not be mined again ({why}); its payment is booked against its requester in {string.Join(", ", booked.Select(b => b.Hash))}.", "SignedRequestCarry.ResubmitDueAsync()");
                return;
            }
            if (ok)
            {
                try { await Broadcast(tx); } catch (Exception ex) { LogUtility.Log($"Sending held withdrawal request {tx.Hash} on failed: {ex.Message}", "SignedRequestCarry.ResubmitDueAsync()"); }
                put.Add(tx.Hash);
                LogUtility.Log($"Withdrawal request {tx.Hash} (removed with block {row.RemovedAtHeight}) is back in the mempool.", "SignedRequestCarry.ResubmitDueAsync()");
                return;
            }
            var paid = string.Join(", ", FrostSignedWithdrawalEvidence.AllFor(tx.Hash).Select(e => $"{e.ScUID}: Bitcoin {e.BtcTxId}"));
            var atStake = $"This validator signed its payment ({paid}), which may be paid while the request's escrow is not debited on this chain.";
            // Neither its age nor the time it was held ends the hold once payments are booked: a request no block takes is booked
            // when its payment is reported, which Bitcoin or a branch may still have to do. Before that height nothing would.
            if (!VerifiedXCore.Bitcoin.Attestation.BtcPaymentBooking.Active(VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight)
                && (heldTooLong || await TransactionData.IsTxTimestampStale(tx)))
            {
                if (!LetGo(c, row, () => !Stands())) return;
                var line = $"Withdrawal request {tx.Hash} (removed with block {row.RemovedAtHeight}) could not be put back on this chain ({why}). {atStake} Operator attention required.";
                ErrorLogUtility.LogError(line, "SignedRequestCarry.ResubmitDueAsync()");
                ConsoleWriterService.Output(line);
                return;
            }
            NotPutBack(c, row, $"Withdrawal request {tx.Hash}", why, heldTooLong, atStake);
        }

        /// <summary>
        /// A held re-key: let go once the key it made is recorded on this chain (mined again, or recorded beside the current
        /// key as made on another branch, Globals.SiblingKeyHeight), otherwise put back in the mempool and sent on until it
        /// is, however long that takes: the chain can take it once the key it was made for is replaced, which may be months
        /// on. After <see cref="ReportAfterSeconds"/> the operator is told, once. It names no sender and carries no fee, and its
        /// ceremony proof is what it is judged by, so it is sent again under a new time: the mempool and blocks refuse a
        /// transaction past the age limit. Returns the hash put back, or null.
        /// </summary>
        private static async Task<string?> ResubmitRekeyAsync(ILiteCollection<Carried> c, Carried row, Transaction held)
        {
            var keyUid = KeyOf(held, row.RemovedAtHeight).Uid;
            var scripts = VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Db?.GetCollection<VerifiedXCore.Bitcoin.Attestation.VaultDepositScriptRow>(VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.Scripts);
            bool Recorded() => scripts?.Exists(x => x.KeyUID == keyUid) == true;
            if (Recorded())
            {
                if (LetGo(c, row, Recorded))
                    LogUtility.Log($"Vault re-key {held.Hash} (removed with block {row.RemovedAtHeight}): its key {keyUid} is recorded on this chain; no longer held.", "SignedRequestCarry.ResubmitDueAsync()");
                return null;
            }
            // Held past ReportAfterSeconds the operator is told that its key is not recorded, unless it is only waiting for its move
            // (BtcVaultKeys.HeldForItsMove). It stays held either way: let go, its key's shares would count as abandoned and
            // its ceremony proof would be gone, and the Bitcoin paid to its key with them.
            VerifiedXCore.Bitcoin.Attestation.BtcRekey.TryParse(held.Data, out var rekey, out _);
            var overdue = HeldTooLong(row) && !VerifiedXCore.Bitcoin.Attestation.BtcVaultKeys.HeldForItsMove(rekey!);
            var pool = TransactionData.GetPool();
            var data = held.Data;
            if (pool.Exists(x => x.TransactionType == TransactionType.VBTC_V2_VAULT_REKEY && x.Data == data)) return null;

            var tx = VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY, data);
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            if (ok)
            {
                tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                if (!MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out var reason)) { why = reason; ok = false; }
            }
            if (!ok)
            {
                NotPutBack(c, row, $"Vault re-key {held.Hash} of {rekey!.ContractUID}", why, overdue, $"Bitcoin paid to its key {keyUid} is not the vault's here until it is.");
                return null;
            }
            try { await Broadcast(tx); } catch (Exception ex) { LogUtility.Log($"Sending held vault re-key {tx.Hash} on failed: {ex.Message}", "SignedRequestCarry.ResubmitDueAsync()"); }
            LogUtility.Log($"Vault re-key {held.Hash} (removed with block {row.RemovedAtHeight}) is back in the mempool as {tx.Hash}.", "SignedRequestCarry.ResubmitDueAsync()");
            return tx.Hash;
        }

        /// <summary>Puts a transaction in this node's mempool by the rules any sender's goes in by, and sends it on. Why it is not in, or null.</summary>
        private static async Task<string?> PutBackAsync(Transaction tx)
        {
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            if (!ok) return why;
            tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
            if (!MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool(), out var reason)) return reason;
            try { await Broadcast(tx); } catch (Exception ex) { LogUtility.Log($"Sending held transaction {tx.Hash} on failed: {ex.Message}", "SignedRequestCarry.ResubmitDueAsync()"); }
            return null;
        }

        /// <summary>
        /// A held raise of a withdrawal's Bitcoin fee (or its release): let go once the withdrawal is paid or released, or has a
        /// payment at the rate asked or a higher one, or the very release: a payment is taken for the withdrawal's own when it pays
        /// at least the least of them, a release only when it is that transaction, and one at the same rate is another once the
        /// vault has a new key or the withdrawal other coins. Otherwise put back until then. The operator is told when it cannot
        /// go in any more: it is too old for a block, or the withdrawal is closed. A raise is held on, on the chain again or not, while a
        /// payment this validator signed for the withdrawal may need it to be booked: one that spends more coins than the
        /// withdrawal has here pays less at the same rate. Returns the hash put back, or null.
        /// </summary>
        private static async Task<string?> ResubmitFeeRaiseAsync(ILiteCollection<Carried> c, Carried row, Transaction held)
        {
            var asked = VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.FeeBumpAsked(held, row.RemovedAtHeight)!.Value;
            var name = $"{(asked.IsRelease ? "Release" : "Fee raise")} {held.Hash} of withdrawal request {asked.RequestHash}";
            bool OnChain(List<VerifiedXCore.Bitcoin.Attestation.VaultPin> live) =>
                asked.IsRelease ? row.ReleaseTxids.Count > 0 && row.ReleaseTxids.All(txid => live.Any(p => p.IsRelease && p.Txid == txid))
                : live.Any(p => !p.IsRelease && p.FeeRate >= asked.FeeRate);
            bool Stands() => WithdrawalOf(held) is { } w && (w.State is VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalState.Settled or VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalState.Released
                || (w.State == VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalState.Pinned && OnChain(w.Pins.Where(p => !p.Dead).ToList()) && !MayNeedIt(w)));
            bool MayNeedIt(VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalRow w) =>
                !asked.IsRelease && VerifiedXCore.Bitcoin.Services.VBTCService.NextBlockHeight >= Globals.SignedPaymentSettlesHeight && MayStillPay(w.RequestHash, w.SmartContractUID);
            if (Stands())
            {
                if (LetGo(c, row, Stands))
                    LogUtility.Log($"{name} (removed with block {row.RemovedAtHeight}) is needed no more on this chain; no longer held.", "SignedRequestCarry.ResubmitDueAsync()");
                return null;
            }
            if (Waits(held)) return null;
            var (sent, why) = await PutBackOrAnewAsync(held, row.RemovedAtHeight);
            if (sent == null)
            {
                // Without its request on the chain there is nothing to raise: the request is held, and reported, for itself.
                var now = WithdrawalOf(held);
                var closed = now is { State: not (VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalState.Waiting or VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalState.Pinned
                    or VerifiedXCore.Bitcoin.Attestation.VaultWithdrawalState.Held) };
                NotPutBack(c, row, name, why, now != null && (closed || HeldTooLong(row) || await GoneOldAsync(held, why)),
                    asked.IsRelease ? $"The release signed at {asked.FeeRate} sat/vB may confirm: unless this chain has that very transaction, it refunds the withdrawal in full, and its Bitcoin fee is left to the vault."
                    : closed ? $"The withdrawal is closed on this chain ({now!.State}): a Bitcoin transaction signed at {asked.FeeRate} sat/vB that confirms pays it although it was refunded."
                    : $"A Bitcoin transaction signed at {asked.FeeRate} sat/vB may confirm: without a raise to at least that rate this chain does not take it for the withdrawal's own, and refunds the withdrawal. Its requester can raise the fee again.");
                return null;
            }
            LogUtility.Log($"{name} (removed with block {row.RemovedAtHeight}) is back in the mempool as {sent.Hash}.", "SignedRequestCarry.ResubmitDueAsync()");
            return sent.Hash;
        }

        /// <summary>
        /// A held creation of a vault: let go once the chain has the vault's key again, otherwise put back until then. The
        /// operator is told when it is too old for a block and this wallet cannot make it again. Returns the hash put back, or null.
        /// </summary>
        private static async Task<string?> ResubmitCreationAsync(ILiteCollection<Carried> c, Carried row, Transaction held)
        {
            var uid = KeyOf(held, row.RemovedAtHeight).Uid;
            var name = $"The creation {held.Hash} of vault {uid}";
            bool Stands() => VerifiedXCore.Bitcoin.Attestation.BtcAttestStore.ScriptRowForVault(uid) != null;
            if (Stands())
            {
                if (LetGo(c, row, Stands))
                    LogUtility.Log($"{name} (removed with block {row.RemovedAtHeight}) stands on this chain again; no longer held.", "SignedRequestCarry.ResubmitDueAsync()");
                return null;
            }
            // On the chain as a contract it does not watch: nothing to send, and the shares of its key stay kept.
            if (SmartContractStateTrei.GetSmartContractHeader(uid) != null || Waits(held)) return null;
            var (sent, why) = await PutBackOrAnewAsync(held, row.RemovedAtHeight);
            if (sent == null)
            {
                var until = LedgerIntegrityRules.VaultUidMadeAt(uid) is { } made ? DateTimeOffset.FromUnixTimeSeconds(made + LedgerIntegrityRules.WatchedVaultUidFreshSeconds).ToString("yyyy-MM-dd HH:mm") + " UTC" : "its key ceremony is too old";
                NotPutBack(c, row, name, why, HeldTooLong(row) || await GoneOldAsync(held, why),
                    $"Bitcoin paid to the vault's address cannot be moved until the vault is on this chain. A node with its creator's unlocked wallet that holds this creation makes it again; blocks take it until {until}.");
                return null;
            }
            if (sent.Hash != held.Hash) VerifiedXCore.Bitcoin.Controllers.VBTCController.RecordCreationTx(uid, sent.Hash, sent.Timestamp);
            LogUtility.Log($"{name} (removed with block {row.RemovedAtHeight}) is back in the mempool as {sent.Hash}.", "SignedRequestCarry.ResubmitDueAsync()");
            return sent.Hash;
        }

        /// <summary>Whether a held transaction waits in the mempool, as it was signed or as its sender made it again.</summary>
        private static bool Waits(Transaction held)
        {
            var (type, data) = (held.TransactionType, held.Data);
            return TransactionData.GetPool().Exists(x => x.TransactionType == type && x.Data == data);
        }

        /// <summary>Whether a held transaction is past the age a block takes and did not go in for <paramref name="why"/>; not while it only waits for its sender's next nonce.</summary>
        private static async Task<bool> GoneOldAsync(Transaction held, string? why) => !TransactionData.IsMempoolRefusal(why) && await TransactionData.IsTxTimestampStale(held);

        /// <summary>
        /// Puts a held transaction back as it was signed, or, when it cannot go in so any more (too old for a block, or its
        /// sender's nonce has passed it), has its sender make it again where this wallet has the sender's account. The
        /// transaction that waits now, or null and why there is none.
        /// </summary>
        /// <param name="height">The height of the block it was removed with.</param>
        private static async Task<(Transaction? Sent, string? Why)> PutBackOrAnewAsync(Transaction held, long height)
        {
            var stale = await TransactionData.IsTxTimestampStale(held);
            var why = stale ? "it is too old for a block" : await PutBackAsync(held);
            if (why == null) return (held, null);
            return IsOwn(held, height) && (stale || held.Nonce < (StateData.GetSpecificAccountStateTrei(held.FromAddress)?.Nonce ?? 0)) ? await SendAnewAsync(held) : (null, why);
        }

        /// <summary>
        /// A transaction of this wallet's that a rewind removed, made again: the same call under a new time and its sender's
        /// next nonce, signed, checked and sent as any other of the wallet's own.
        /// </summary>
        private static async Task<(Transaction? Sent, string? Why)> SendAnewAsync(Transaction held)
        {
            var account = OwnAccount(held.FromAddress);
            if (account?.GetPrivKey is not { } key) return (null, $"it is too old for a block as it was signed, and the wallet of {held.FromAddress} is locked");
            var (nonce, waits) = AccountStateTrei.NonceForOwnTransaction(account.Address);
            if (waits != null) return (null, waits);
            var tx = new Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = held.FromAddress, ToAddress = held.ToAddress, Amount = 0.0M, Fee = 0,
                Nonce = nonce, TransactionType = held.TransactionType, Data = held.Data,
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, key, account.PublicKey);
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            if (!ok) return (null, why);
            if (await TransactionData.SubmitOwnTransaction(tx, account.Address, tx.Fee) is { } notTaken) return (null, notTaken);
            return (tx, null);
        }

        /// <summary>
        /// A held control of a burn's exit: let go once this chain has it (<see cref="VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitControlStands"/>),
        /// otherwise put back until then. It names no sender and carries no fee, and the holder's signature is what it is
        /// judged by, so it is sent under a new time, as a re-key: the mempool takes such a transaction only within minutes of
        /// its own. Returns the hash put back, or null.
        /// </summary>
        /// <param name="letGoOnly">On a node that sends only its wallet's own: the row goes once it stands, and nothing is sent.</param>
        private static async Task<string?> ResubmitExitControlAsync(ILiteCollection<Carried> c, Carried row, Transaction held, bool letGoOnly)
        {
            var asked = VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ParseExitControl(held.Data, row.RemovedAtHeight);
            if (asked == null) return null;
            var name = NameOf(asked, held);
            bool Stands() => VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitControlStands(asked);
            if (Stands())
            {
                if (LetGo(c, row, Stands))
                    LogUtility.Log($"{name} (removed with block {row.RemovedAtHeight}) is needed no more on this chain; no longer held.", "SignedRequestCarry.ResubmitDueAsync()");
                return null;
            }
            if (letGoOnly || VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitControlInMempool(asked.BurnHash, null)) return null;
            var rate = asked.Action == VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.RateAction;
            var exit = VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.LiveExitOf(asked.BurnHash);
            var tx = VerifiedXCore.Bitcoin.Attestation.BtcAttestTxValidator.Create(held.TransactionType, held.Data);
            var why = (rate ? VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitRateWaits(asked, row.RateFixed, row.RateBorne) : null) ?? await PutBackAsync(tx);
            if (why != null)
            {
                // Told at once where it can come no more: a cancellation once the exit's transactions are fixed on coins, and a rate
                // once a higher one is recorded that the exit has no transaction at.
                NotPutBack(c, row, name, why, HeldTooLong(row) || (rate ? VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals.ExitRateShutOut(asked) : exit != null),
                    rate ? "A Bitcoin transaction of the exit signed at that rate may confirm: this chain has none at that rate, does not take it for the exit's own, and pays or refunds the burn again."
                    : "The burn may have been given back on Base for the cancellation, and this chain can pay its exit in Bitcoin as well.");
                return null;
            }
            LogUtility.Log($"{name} (removed with block {row.RemovedAtHeight}) is back in the mempool as {tx.Hash}.", "SignedRequestCarry.ResubmitDueAsync()");
            return tx.Hash;
        }
    }
}
