using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a votes transaction that arrives costs while others wait: its own votes are parsed, no other transaction's. Counted
    /// at the parser, so the same whatever waits.
    /// </summary>
    public partial class FinalityTests
    {
        /// <summary>As <see cref="VotesTx"/>, sent now: these are judged as they arrive.</summary>
        private static Transaction SentNow(params FinalityVotePool.Received[] votes) => BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, Finality.ToData(votes));

        private static bool Admitted(Transaction tx) => MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool(), out _);

        /// <summary>Votes transactions of others that wait in the pool, each for a target of its own.</summary>
        private Transaction[] OtherVotes(int count) => Enumerable.Range(0, count).Select(i => SentNow(Unsigned(NewSeat().Address, 60, 61), Unsigned(NewSeat().Address, 60, 61))).ToArray();

        private static async Task<(long Parses, bool Ok, string Why)> Judged(Transaction tx)
        {
            var before = Finality.ParsesForTests;
            var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
            return (Finality.ParsesForTests - before, ok, why);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(40)]
        public async Task AVotesTransactionThatArrives_ParsesNoOther_HoweverManyWait(int waiting)
        {
            await ApplyThrough(621);
            Globals.BitcoinAttestationRecordHeight = 1;
            Assert.All(OtherVotes(waiting), tx => Assert.True(Admitted(tx)));
            Transaction Arriving(int seat, string? junk = null) => SentNow(junk == null ? Vote(_seats[seat], 60, 61) : Unsigned(_seats[seat].Address, 60, 61, junk));

            // One nobody signed, one that is good, and its copy.
            var unsigned = await Judged(Arriving(0, "x"));
            Assert.Contains("the signature is not the voter's", unsigned.Why);
            Assert.Equal(1, unsigned.Parses);
            var good = Arriving(0);
            var taken = await Judged(good);
            Assert.True(taken.Ok, taken.Why);
            Assert.Equal(1, taken.Parses);
            var before = Finality.ParsesForTests;
            Assert.True(Admitted(good));
            // Asked for a copy under the lock, and kept for those after it; and read once for what the producer asks of its own
            // text (CandidateFacts, its form): three parses of this row's Data, however many wait.
            Assert.Equal(3, Finality.ParsesForTests - before);
            var copy = await Judged(Arriving(0, "wrapped anew"));
            Assert.Equal("A vote this transaction carries is already in the mempool.", copy.Why);
            Assert.Equal(1, copy.Parses);

            // Nor does this node when it looks which votes wait before it sends its own.
            before = Finality.ParsesForTests;
            var keys = BtcAttestTxValidator.FinalityVoteKeysInMempool();
            Assert.Equal(2 * waiting + 1, keys.Count);
            Assert.Contains($"61|{_seats[0].Address}", keys);
            Assert.Equal(before, Finality.ParsesForTests);
        }

        /// <summary>Votes this node holds from before it last started are parsed once each, by whoever asks first, and one that left the pool holds no vote back.</summary>
        [Fact]
        public async Task VotesHeldFromBefore_AreParsedOnce_AndOnesThatLeftHoldNothingBack()
        {
            await ApplyThrough(621);
            Globals.BitcoinAttestationRecordHeight = 1;
            var held = SentNow(Unsigned(_seats[0].Address, 60, 61));
            var others = OtherVotes(9);
            foreach (var tx in others.Append(held)) TransactionData.GetPool().InsertSafe(tx);
            var arriving = SentNow(Vote(_seats[1], 60, 61));

            Assert.Equal(1 + 10, (await Judged(arriving)).Parses);
            Assert.Equal(1, (await Judged(arriving)).Parses);
            var again = SentNow(Vote(_seats[0], 60, 61));
            Assert.Contains("already in the mempool", (await Judged(again)).Why);
            TransactionData.GetPool().DeleteManySafe(x => x.Hash == held.Hash);
            var judged = await Judged(again);
            Assert.True(judged.Ok, judged.Why);
        }

        /// <summary>The other kinds a waiting copy is looked for of: each waiting one is read when it comes to wait, and by no look-up after.</summary>
        [Fact]
        public void TheOtherKindsLookedUpForCopies_AreReadOnceEach_AndFoundAsBefore()
        {
            string Burn(int i) => "0x" + new string("0123456789abcdef"[i], 64);
            BurnAttestations.Claim ClaimOf(int i) => new() { BurnHash = Burn(i), BurnType = BurnAttestations.BtcExit, AmountSats = 1, Destination = "d", Burner = "0x1" };
            const string request = "{\"Hash\":\"requested\"}";
            var waiting = new List<Transaction>();
            for (var i = 0; i < 6; i++)
            {
                waiting.Add(BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BURN_ATTESTATION, BurnAttestations.ToData(ClaimOf(i), 1, new List<BurnAttestations.SeatSignature>())));
                waiting.Add(BtcAttestTxValidator.Create(TransactionType.VBTC_V2_PAYMENT_BOOKED, new BtcPaymentBooking { ContractUID = "vault:" + i, Txid = new string('a', 63) + i, Request = request }.ToCanonicalJson()));
                waiting.Add(BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY, new BtcRekey { ContractUID = "vault:" + i, DKGProof = "none" }.ToCanonicalJson()));
                waiting.Add(BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, BtcWithdrawals.ExitControlData(new ExitControl(Burn(i), BtcWithdrawals.CancelAction, 0, "s"))));
            }
            Assert.All(waiting, tx => Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool(), out var why), $"{tx.TransactionType}: {why}"));
            long Reads() => BtcAttestTxValidator.AttestedBurns.ReadsForTests + BtcAttestTxValidator.Booked.ReadsForTests + BtcAttestTxValidator.RekeyedVaults.ReadsForTests + BtcWithdrawals.ControlledBurns.ReadsForTests;
            var before = Reads();
            var last = waiting.ToLookup(x => x.TransactionType, x => x.Hash);
            string HashOf(TransactionType type) => last[type].Last();

            Assert.True(BtcAttestTxValidator.BurnAttestationInMempool(Burn(5).ToUpperInvariant().Replace("0X", "0x"), BurnAttestations.BtcExit));
            Assert.False(BtcAttestTxValidator.BurnAttestationInMempool(Burn(5), BurnAttestations.BtcExit, HashOf(TransactionType.VBTC_V2_BURN_ATTESTATION)));
            Assert.False(BtcAttestTxValidator.BurnAttestationInMempool(Burn(5), "REFUND"));
            Assert.False(BtcAttestTxValidator.BurnAttestationInMempool(Burn(9), BurnAttestations.BtcExit));

            var paid = VerifiedXCore.Bitcoin.Attestation.VaultPaymentRow.IdOf(new string('a', 63) + 5, "vault:5");
            Assert.True(BtcAttestTxValidator.BookingInMempool(paid));
            Assert.False(BtcAttestTxValidator.BookingInMempool(paid, HashOf(TransactionType.VBTC_V2_PAYMENT_BOOKED)));
            Assert.False(BtcAttestTxValidator.BookingInMempool(paid + "0"));
            Assert.True(BtcAttestTxValidator.BookingOfRequestInMempool("requested", "vault:5"));
            Assert.False(BtcAttestTxValidator.BookingOfRequestInMempool("requested", "vault:9"));
            Assert.False(BtcAttestTxValidator.BookingOfRequestInMempool("another", "vault:5"));

            Assert.True(BtcWithdrawals.ExitControlInMempool(Burn(5), null));
            Assert.False(BtcWithdrawals.ExitControlInMempool(Burn(5), HashOf(TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL)));
            Assert.False(BtcWithdrawals.ExitControlInMempool(Burn(9), null));

            Assert.False(BtcAttestTxValidator.RekeyInMempool("vault:9", 600));
            Assert.Equal(before, Reads());
        }
    }
}
