using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest23_PaymentAttributionTests
    {
        /// <summary>The validators report a Bitcoin block mined earlier, as they do again on a branch that has no report of it yet.</summary>
        private async Task ReportAgain(long height)
        {
            var headers = _btc.HeaderHexes(Meta.TipHeight + 1, height + Depth);
            await Mine(Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(height), height, headers, BtcAttestRules.EpochOf(Tip + 1)))));
            BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
        }

        private static List<SignedRequestCarry.Carried> HeldFor(VfxTx request) => SignedRequestCarry.Held().Where(h => h.TxHash == request.Hash).ToList();

        /// <summary>
        /// A request a rewind removed was booked by the payment its signers made, and the request let go. A second rewind
        /// removes the booking, and the report of the payment with it: the validators that signed hold the request again,
        /// from the booking. The request is past every age a block takes, so nothing can be done with it until Bitcoin's
        /// payment is reported on the branch the node is on now; it is held till then, and the payment is booked again,
        /// once, against the same requester. Hold, ResubmitDueAsync, VerifyTX, UpdateTreis and the snapshot restore, as
        /// the node runs them.
        /// </summary>
        [Fact]
        public async Task ABookingRemovedByASecondRewind_IsMadeAgain_ByTheValidatorsThatSigned()
        {
            var prior = (Globals.OrphanedPaymentBookingHeight, Globals.CanonicalReadsHeight, Globals.ValidatorAddress, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            var sent = new List<VfxTx>();
            try
            {
                SignedRequestCarry.AtNetworkHeight = () => true;
                Action? whileSending = null;
                SignedRequestCarry.Broadcast = tx => { sent.Add(tx); whileSending?.Invoke(); return Task.CompletedTask; };
                Globals.OrphanedPaymentBookingHeight = 1;
                Globals.CanonicalReadsHeight = 1;

                var vault = await StoredChainWithAVaultTheValidatorsHold();
                // The other holders, each registered at an address of its own, where it answers.
                var holders = new Holders();
                for (var i = 1; i < 3; i++)
                {
                    holders.At[$"10.0.8.{i}"] = Signers[i];
                    await Apply(Tip + 1, new VfxTx { TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = Signers[i].Address, ToAddress = Signers[i].Address, Hash = $"reg{i}-{Guid.NewGuid():N}",
                        Data = JsonConvert.SerializeObject(new { ValidatorAddress = Signers[i].Address, IPAddress = $"10.0.8.{i}", FrostPublicKey = Signers[i].Pub, IsS3C = false }) });
                    BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                }
                VBTCValidatorRegistry.InvalidateCache();
                FrostPeerHttp.ShortHandlerForTests = holders;
                var slot = await Snapshot();
                var held = await Spendable(vault.Uid, _holder);

                // Mined when it was new, days ago; signed; and gone with its block.
                var request = RequestTx(vault.Uid, 0.0003M, ageSeconds: LedgerIntegrityRules.AgedRequestMaxAgeSeconds + 600);
                var (mined, whyNot) = await TransactionValidatorService.VerifyTX(request, false, true, false, null, false, Tip + 1, request.Timestamp + 5);
                Assert.True(mined, whyNot);
                await Apply(Tip + 1, request);
                BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                var signed = BtcTx.Parse(Assert.Single(Row(request, vault.Uid).Pins).TxHex, Network.Main);
                var txid = signed.GetHash().ToString();
                Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, request.Hash, txid, Array.Empty<string>()));
                await Restore(slot);
                Assert.Single(HeldFor(request));

                // This validator is a holder of the vault's key with its own record of the share.
                Globals.ValidatorAddress = Signers[0].Address;
                AccountData.GetAccounts().InsertSafe(new Account { Address = Signers[0].Address, PublicKey = Signers[0].Pub, PrivateKey = "0" + Signers[0].Key.secret.ToString("x") });

                var paidIn = await MineAndReport(signed);
                BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                async Task BookedAndMined()
                {
                    sent.Clear();
                    await SignedRequestCarry.ResubmitDueAsync();
                    var booking = Assert.Single(sent);
                    Assert.Equal(TransactionType.VBTC_V2_PAYMENT_BOOKED, booking.TransactionType);

                    // While its booking waits to be mined it is not given up, however long it was held.
                    var rows = DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName);
                    var row = Assert.Single(HeldFor(request));
                    var heldAt = row.HeldAt;
                    row.HeldAt -= SignedRequestCarry.ReportAfterSeconds + 60;
                    rows.Update(row);
                    Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                    row = Assert.Single(HeldFor(request));
                    row.HeldAt = heldAt;
                    rows.Update(row);

                    await MineStored(TransactionData.GetPool().FindOne(x => x.Hash == booking.Hash)!);
                    TransactionData.GetPool().DeleteManySafe(x => x.Hash == booking.Hash);   // as applying its block does
                    Assert.Equal(VaultWithdrawalState.Settled, Row(request, vault.Uid).State);
                    Assert.Equal(txid, Row(request, vault.Uid).SettledTxid);
                    Assert.Equal(held - 0.0003M, await Spendable(vault.Uid, _holder));
                    await SignedRequestCarry.ResubmitDueAsync();
                    Assert.Empty(HeldFor(request));                                          // it stands: no longer held
                }
                await BookedAndMined();

                // The second rewind takes the booking and the report of the payment with it.
                await Restore(slot);
                Assert.Equal(held, await Spendable(vault.Uid, _holder));
                Assert.Null(BtcAttestStore.Payment(txid, vault.Uid));
                var heldAgain = Assert.Single(HeldFor(request));
                Assert.InRange(TimeUtil.GetTime() - heldAgain.HeldAt, 0, 60);                // for its whole time again

                // Too old to be mined, and its payment not reported here yet: held, not dropped, however long the report takes.
                sent.Clear();
                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                var kept = Assert.Single(HeldFor(request));
                Assert.False(kept.Reported);
                kept.HeldAt -= SignedRequestCarry.ReportAfterSeconds + 60;
                DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName).Update(kept);
                for (var i = 0; i < 2; i++) Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                Assert.Empty(sent);
                Assert.True(Assert.Single(HeldFor(request)).Reported);                       // the operator was told

                // Held again by another rewind while a pass has it in hand: the pass does not write its older time back.
                await ReportAgain(paidIn);
                Assert.Null(BtcAttestStore.Payment(txid, vault.Uid)!.ClaimedByRef);
                whileSending = () => SignedRequestCarry.Hold(new[] { new VerifiedXCore.Models.Block { Height = Tip, Transactions = new List<VfxTx> { request } } });
                Assert.Single(await SignedRequestCarry.ResubmitDueAsync());
                whileSending = null;
                Assert.InRange(TimeUtil.GetTime() - Assert.Single(HeldFor(request)).HeldAt, 0, 60);
                TransactionData.GetPool().DeleteManySafe(x => x.TransactionType == TransactionType.VBTC_V2_PAYMENT_BOOKED);
                await BookedAndMined();
            }
            finally
            {
                FrostPeerHttp.ShortHandlerForTests = null;
                (Globals.OrphanedPaymentBookingHeight, Globals.CanonicalReadsHeight, Globals.ValidatorAddress, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast) = prior;
            }
        }

        /// <summary>A request held from before is held for its whole time again when another rewind removes it, not for what was left of it.</summary>
        [Fact]
        public async Task ARequestRemovedAgain_IsHeldForItsWholeTimeAgain()
        {
            var vault = await StoredChainWithAFundedVault();
            var request = RequestTx(vault.Uid, 0.0003M);
            Assert.True(FrostSignedWithdrawalEvidence.Record(vault.Uid, request.Hash, new string('a', 64), Array.Empty<string>()));
            var removed = new[] { new VerifiedXCore.Models.Block { Height = Tip + 5, Transactions = new List<VfxTx> { request } } };
            Assert.Equal(1, SignedRequestCarry.Hold(removed));
            var rows = DbContext.DB_vBTC.GetCollection<SignedRequestCarry.Carried>(SignedRequestCarry.CollectionName);
            var row = Assert.Single(HeldFor(request));
            row.HeldAt -= SignedRequestCarry.ReportAfterSeconds + 60;
            rows.Update(row);

            Assert.Equal(1, SignedRequestCarry.Hold(removed));
            Assert.InRange(TimeUtil.GetTime() - Assert.Single(HeldFor(request)).HeldAt, 0, 60);
        }
    }
}
