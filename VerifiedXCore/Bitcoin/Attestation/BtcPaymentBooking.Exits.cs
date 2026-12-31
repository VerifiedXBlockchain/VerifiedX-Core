using LiteDB;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Services;

namespace VerifiedXCore.Bitcoin.Attestation
{
    /// <summary>
    /// Version 3 (from <see cref="Globals.SignedExitPaymentSettlesHeight"/>): the payment was made for a bridge exit's part. After a
    /// rewind the casters make the exit again, and the chain fixes its parts on the coins that are free then, at the rate it has
    /// then. A payment signed before may spend other coins, or pay less: the chain doubles the rate of an exit that does not
    /// confirm by itself, and nobody signs those raises. So the booking names the burn, and the paying key's holders say that
    /// they signed the payment for its exit; what the payment may leave to Bitcoin's miners is held to the most the chain's own
    /// raises could have reached (<see cref="BtcWithdrawals.MostExitFeeRate"/>). It settles the part, which is owed no second payment.
    /// </summary>
    public sealed partial class BtcPaymentBooking
    {
        /// <summary>The version that settles a bridge exit's part.</summary>
        public const int ExitVersion = 3;

        /// <summary>Version 3: the burn whose exit the payment was made for, as the chain's record of the exit spells it; null otherwise.</summary>
        [JsonProperty(Order = 7)] public string? Burn { get; set; }

        /// <summary>
        /// Version 3: a fee rate the burn's holder signed for its exit (the data of a VBTC_V2_BRIDGE_EXIT_CONTROL transaction), when the
        /// payment's fee needs a higher one than this chain has recorded; null otherwise. Evidence only: it is not applied.
        /// </summary>
        [JsonProperty(Order = 8)] public string? Rate { get; set; }

        /// <summary>What stands for a burn where a booking of a withdrawal has its request's hash: no hash reads like it.</summary>
        public static string NameOfExit(string? burn) => BtcWithdrawals.ExitRefStart + VBTCBridgeBtcExitState.NormalizeBurn(burn);

        /// <summary>A booking of a burn's exit by the payment <paramref name="txid"/> of <paramref name="scUID"/>, as a transaction.</summary>
        public static Transaction CreateForExit(string burn, string scUID, string txid, IEnumerable<Attestation>? attestations = null, string? rate = null) =>
            BtcAttestTxValidator.Create(TransactionType.VBTC_V2_PAYMENT_BOOKED, OfExit(burn, scUID, txid, attestations, rate).ToCanonicalJson());

        private static BtcPaymentBooking OfExit(string burn, string scUID, string txid, IEnumerable<Attestation>? attestations, string? rate) => new()
        {
            V = ExitVersion, ContractUID = scUID, Txid = txid, Burn = burn, Rate = rate, Attestations = (attestations ?? Enumerable.Empty<Attestation>()).ToList(),
        };

        /// <summary>
        /// Why <paramref name="payment"/> cannot be booked for the exit of <paramref name="burn"/>, with <paramref name="rate"/> if its holder
        /// signed one, whatever its key holders say; null when only their word is missing.
        /// </summary>
        public static string? RefusalUnattested(string burn, VaultPaymentRow payment, long vfxHeight, string? rate) =>
            Refusal(OfExit(burn, payment.SmartContractUID, payment.Txid, null, rate), vfxHeight, out _, requireAttestations: false);

        /// <summary><see cref="Refusal"/> for version 3.</summary>
        private static string? ExitRefusal(BtcPaymentBooking booking, long vfxHeight, out Plan? plan, LiteDatabase? db, bool requireAttestations)
        {
            plan = null;
            if (booking.Request.Length > 0 || booking.Raise != null) return "a booking of a bridge exit carries no withdrawal request";
            var scUID = booking.ContractUID;
            if (VaultRefusal(scUID, db) is { } unwatched) return unwatched;
            if (string.IsNullOrEmpty(booking.Burn) || BtcWithdrawals.LiveExitOf(booking.Burn) is not { } exit || !string.Equals(exit.BaseBurnTxHash, booking.Burn, StringComparison.Ordinal))
                return $"burn {booking.Burn} has no exit to Bitcoin on this chain (a booking names the burn as its exit does)";
            // Named by the first characters of its burn, its signing name could be another burn's too.
            if (!BtcWithdrawals.NamedByWholeBurn(exit)) return $"the exit of burn {booking.Burn} is from before exits are signed for under their whole burn id";
            var part = BtcAttestStore.Withdrawal(BtcWithdrawals.ExitRefOf(exit, scUID), db);
            if (part == null) return $"the exit of burn {booking.Burn} asks nothing of vault {scUID}";
            var paid = part.State == VaultWithdrawalState.Settled;
            if (paid ? !BtcWithdrawals.MayBeOwedInstead(part, vfxHeight) : part.State is not (VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned))
                return $"the part of burn {booking.Burn}'s exit on vault {scUID} is already closed ({part.State})";

            if (PaymentRefusal(booking, vfxHeight, exactly: true, out var payment, db) is { } notKept) return notKept;
            var signed = BtcWithdrawals.AsSigned(payment!, vfxHeight, db);
            if (requireAttestations && BtcPaymentBookingAttest.Refusal(signed, BtcWithdrawals.ExitSigningReference(exit, scUID), booking.Attestations, db, strict: true) is { } unvouched)
                return unvouched;

            var startsAt = BtcWithdrawals.ExitControlOf(exit.BaseBurnTxHash, db)?.FeeRate ?? 0;
            if (booking.Rate != null)
            {
                if (SignedRateRefusal(booking.Rate, exit, vfxHeight, out var asked, db) is { } notItsRate) return notItsRate;
                startsAt = Math.Max(startsAt, asked);
            }
            var most = BtcWithdrawals.MostExitFeeRate(startsAt);
            var fee = signed.InputSats - signed.Outputs.Sum(o => o.Sats);
            var reached = BtcCanonicalWithdrawal.VSize(signed.Inputs.Count) * most;
            if (fee > reached)
                return $"payment {signed.Txid} costs {fee} sats of Bitcoin fee, more than the {reached} sats the exit of burn {booking.Burn} could have been raised to ({most} sat/vB)";

            var owed = part;
            if (paid)
            {
                // Paid already, by what may be the payment of an equal one: that one is owed this.
                if (BtcWithdrawals.OwedInstead(part, payment!, vfxHeight, db) is not { } instead)
                {
                    if (BtcWithdrawals.MayBeNotedFor(part, payment!, signed, vfxHeight, db))
                    {
                        plan = new Plan { Payment = payment!, Draft = part, OnChain = true, NotedTxid = signed.Txid };
                        return null;
                    }
                    return $"the part of burn {booking.Burn}'s exit on vault {scUID} is already closed ({part.State}), and nothing equal to it is open";
                }
                owed = instead;
            }
            else if (!BtcWithdrawals.PaidWhateverItsFee(part, payment!, vfxHeight, db))
                return $"payment {booking.Txid} does not pay burn {booking.Burn}'s exit its destination, amount and least payout";
            plan = new Plan { Payment = payment!, Draft = owed, OnChain = true };
            return null;
        }

        /// <summary>Why <paramref name="text"/> is not a fee rate the burn's holder signed for this exit, or null with the rate. Whether and when it was mined does not matter.</summary>
        private static string? SignedRateRefusal(string text, VBTCBridgeBtcExitState exit, long vfxHeight, out long feeRate, LiteDatabase? db)
        {
            feeRate = 0;
            if (BtcWithdrawals.ParseExitControl(text, vfxHeight) is not { } asked || !string.Equals(BtcWithdrawals.ExitControlData(asked), text, StringComparison.Ordinal))
                return "the booking's fee rate does not read, or is not in its canonical form";
            if (asked.Action != BtcWithdrawals.RateAction || asked.FeeRate is <= BtcWithdrawals.ExitFeeRate or > BtcCanonicalWithdrawal.MaxFeeRate)
                return $"the booking's fee rate is above {BtcWithdrawals.ExitFeeRate} and at most {BtcCanonicalWithdrawal.MaxFeeRate} sat/vB";
            var burn = BaseBridgeService.CanonicalBurnId(exit.BaseBurnTxHash);
            if (burn == null || BaseBridgeService.CanonicalBurnId(asked.BurnHash) != burn) return $"the booking's fee rate is for another burn ({asked.BurnHash})";
            var burner = BurnAttestations.Row(burn, BurnAttestations.BtcExit, db)?.Burner;
            var signer = ValidatorEthKeyService.RecoverSigner(BtcWithdrawals.ExitControlDigest(burn, asked.Action, asked.FeeRate), asked.Signature, personalMessage: true);
            if (string.IsNullOrEmpty(burner) || signer == null || !string.Equals(signer, burner, StringComparison.OrdinalIgnoreCase))
                return $"the booking's fee rate is not signed by the burn's burner {burner}";
            feeRate = asked.FeeRate;
            return null;
        }
    }
}
