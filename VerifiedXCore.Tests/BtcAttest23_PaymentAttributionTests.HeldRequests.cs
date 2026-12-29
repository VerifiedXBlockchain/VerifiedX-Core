using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The requests a validator holds over a rewind for months, against the payments the chain keeps for their vault: each pass asks
    /// for each request which payment may be booked for it.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        /// <summary>A payment of the vault to the requests' destination, kept by the chain as made for nothing open.</summary>
        private static VaultPaymentRow Kept(string vault, long paidSats, long feeSats = 200, long? seenAt = null, long reported = 0, NBitcoin.Script? to = null, bool claimed = false, bool dropped = false)
        {
            var row = new VaultPaymentRow
            {
                Txid = NewBurn()[2..], SmartContractUID = vault, InputSats = paidSats + feeSats, BitcoinHeight = Checkpoint, SeenAtVfxHeight = seenAt ?? Tip,
                Outputs = new() { new BtcTxOutput { ScriptHex = (to ?? Destination).ToHex(), Sats = paidSats } },
                ReportTimestamp = reported == 0 ? TimeUtil.GetTime() : reported, ClaimedByRef = claimed ? "another" : null, Dropped = dropped,
            };
            BtcAttestStore.SavePayment(row);
            return row;
        }

        /// <summary>
        /// A pass looks through a vault's payments with what they pay and when they were reported, and judges in full, with the
        /// requester's signature, only one that pays what a held request asks for.
        /// </summary>
        [Fact]
        public async Task AHeldRequest_IsJudgedInFull_OnlyAgainstPaymentsThatPayIt()
        {
            var prior = (Globals.OrphanedPaymentBookingHeight, SignedRequestCarry.SignedFor, FrostPeerHttp.ShortHandlerForTests, SignatureService.BeforeVerifyForTests);
            try
            {
                using var node = new Resending();
                Globals.OrphanedPaymentBookingHeight = 1;
                SignedRequestCarry.SignedFor = _ => true;
                FrostPeerHttp.ShortHandlerForTests = new Holders();
                var vault = (await StoredChainWithAVaultTheValidatorsHold()).Uid;

                var requests = Enumerable.Range(1, 5).Select(i => RequestTx(vault, 0.0001M + i * 0.00002M, ageSeconds: 5 * 86_400)).ToList();
                SignedRequestCarry.Hold(new[] { new VfxBlock { Height = Tip, Transactions = requests } });
                var rows = DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName);
                foreach (var row in rows.FindAll().ToList())
                {
                    row.HeldAt -= SignedRequestCarry.ReportAfterSeconds + 1;             // held for days: none is put back any more
                    rows.Update(row);
                }
                for (var i = 0; i < 20; i++) Kept(vault, 5_000 + i);                     // the vault's, for nobody here
                var checks = 0;
                SignatureService.BeforeVerifyForTests = () => checks++;

                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                Assert.Equal((5, 0), (SignedRequestCarry.Held().Count, checks));

                Kept(vault, 16_000 - 300, feeSats: 300);                                 // pays the third what it asked for, 0.00016
                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());               // no holder has said so yet
                Assert.InRange(checks, 1, 2);                                            // offered, and as the booking that is refused without their word
                Assert.Equal(5, SignedRequestCarry.Held().Count);
            }
            finally { (Globals.OrphanedPaymentBookingHeight, SignedRequestCarry.SignedFor, FrostPeerHttp.ShortHandlerForTests, SignatureService.BeforeVerifyForTests) = prior; }
        }

        /// <summary>What is offered to book for a request is every payment that a booking of it is not refused for, no other, at each limit.</summary>
        [Fact]
        public async Task ThePaymentsOfferedForARequest_AreThoseABookingOfItMayName()
        {
            var prior = Globals.OrphanedPaymentBookingHeight;
            try
            {
                Globals.OrphanedPaymentBookingHeight = 1;
                var vault = (await StoredChainWithAVaultTheValidatorsHold()).Uid;
                var request = RequestTx(vault, 0.0003M, ageSeconds: 3_600);
                var next = Tip + 1;
                foreach (var paid in new[] { 30_000 - 200 + 1, 30_000 - 200, 30_000 - 200 - BtcCanonicalWithdrawal.DustSats, 30_000 - 200 - BtcCanonicalWithdrawal.DustSats - 1, 5_000, 400 })
                    Kept(vault, paid);
                Kept(vault, 29_800, reported: request.Timestamp);
                Kept(vault, 29_800, reported: request.Timestamp - 1);
                Kept(vault, 29_800, to: NBitcoin.Script.FromHex("0014" + new string('5', 40)));
                Kept(vault, 29_800, claimed: true);
                Kept(vault, 29_800, dropped: true);

                void AreThose(VfxTx asked, long height, int expected)
                {
                    var offered = BtcPaymentBooking.BookablePayments(asked, vault, height, BtcPaymentBooking.UnclaimedPaymentsOf(vault, height)).Select(p => p.Txid).ToHashSet();
                    var taken = BtcAttestStore.PaymentsOf(vault).Where(p => BtcPaymentBooking.Refusal(new BtcPaymentBooking
                        { ContractUID = vault, Txid = p.Txid, Request = BtcPaymentBooking.RequestText(asked) }, height, out _, requireAttestations: false) == null).Select(p => p.Txid).ToHashSet();
                    Assert.True(taken.SetEquals(offered), $"{taken.Count} may be booked, {offered.Count} were offered");
                    Assert.Equal(expected, offered.Count);
                }
                AreThose(request, next, 3);                                              // the amount and the most a payout leaves out, and the one reported as it was made
                AreThose(request, Tip + BtcAttestRules.RememberedPaymentBlocks, 3);      // the last height they are booked at
                AreThose(request, Tip + BtcAttestRules.RememberedPaymentBlocks + 1, 0);
                AreThose(RequestTx(vault, 0.0006M, ageSeconds: 3_600), next, 0);         // more than the requester holds, 0.0005
                Kept(vault, 59_800);
                AreThose(RequestTx(vault, 0.0006M, ageSeconds: 3_600), next, 0);
            }
            finally { Globals.OrphanedPaymentBookingHeight = prior; }
        }
    }
}
