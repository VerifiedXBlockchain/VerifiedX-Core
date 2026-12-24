using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>
        /// A burn attestation carrying a field its canonical text (BurnAttestations.ToData) does not have is valid in a block,
        /// but a mempool and a proposal take only the canonical form. Two such copies of half a megabyte and one small, waiting
        /// in a pool, take no room: the ten payments beside them are proposed.
        /// </summary>
        [Fact]
        public async Task ABurnAttestationNotInItsCanonicalForm_IsNotTaken_AndThePaymentsBesideItAre()
        {
            await Start();
            SeatTheCommittee();
            using var seats = new SeatsInForce(Signers, rolesHeight: Tip + 1);
            var padded = new List<VfxTx>();
            for (var i = 0; i < 3; i++)
            {
                var claim = new BurnAttestations.Claim { BurnHash = NewBurn(), BurnType = BurnAttestations.BtcExit, AmountSats = 400_000 + i, Destination = BtcDest, Burner = SeatBurner };
                var canonical = Attested(claim, Signers.Take(3));
                Assert.Null(BtcAttestTxValidator.FormRefusal(canonical, Tip + 1));
                var copy = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BURN_ATTESTATION, canonical.Data.TrimEnd('}') + ",\"Pad\":\"" + new string('p', i < 2 ? 522_000 : 4_900) + "\"}");
                Assert.NotNull(BtcAttestTxValidator.FormRefusal(copy, Tip + 1));
                var (admitted, _) = await TransactionValidatorService.VerifyTX(copy);
                Assert.False(admitted);
                copy.TransactionRating = TransactionRating.A;
                Assert.NotNull(TransactionData.GetPool().InsertSafe(copy)); // as an older node's pool holds it
                padded.Add(copy);
            }
            var payments = new List<VfxTx>();
            for (var i = 0; i < 10; i++)
            {
                var k = NewKey();
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = k.Address, Balance = 100M, Nonce = 0 });
                var tx = new VfxTx { Timestamp = TimeUtil.GetTime() - 120, FromAddress = k.Address, ToAddress = NewKey().Address, Amount = 1.0M, Nonce = 0, TransactionType = TransactionType.TX };
                tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
                tx.Build();
                tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, k.Key, k.Pub);
                Assert.True(await TransactionData.AddToPool(tx));
                payments.Add(tx);
            }

            var chosen = await TransactionData.ProcessTxPool();

            Assert.All(payments, p => Assert.Contains(chosen, t => t.Hash == p.Hash));
            Assert.DoesNotContain(chosen, t => padded.Any(p => p.Hash == t.Hash));
        }

        /// <summary>
        /// Finality votes are taken by a mempool and a proposal only as Finality.ToData writes them: the same votes with spaces
        /// between the tokens, which the votes' reader accepts, are refused there. Each kind other than a report or a rewind has
        /// a most size, and only reports and rewinds take their room from the whole block.
        /// </summary>
        [Fact]
        public void FinalityVotes_AreTakenInTheirCanonicalForm_AndEachKindHasItsMostSize()
        {
            var height = (Globals.LastBlock?.Height ?? 0) + 1;
            var text = FinalityVote.Build("vfx", 1, new string('a', 64), 2, new string('b', 64), new string('c', 64), "xVoter1");
            var canonical = JsonConvert.SerializeObject(new { Votes = new[] { new { Text = text, Signature = "sig" } } });
            var spaced = canonical.Replace(":", " : ").Replace(",", " , ");
            Assert.NotNull(Finality.Parse(spaced, height)); // the reader takes it
            Assert.Null(BtcAttestTxValidator.FormRefusal(BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, canonical), height));
            Assert.NotNull(BtcAttestTxValidator.FormRefusal(BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, spaced), height));

            foreach (var type in new[] { TransactionType.VBTC_V2_BTC_REPORT, TransactionType.VBTC_V2_BTC_REORG, TransactionType.VBTC_V2_BTC_STALLED_REPORT })
            {
                Assert.Null(BtcAttestTxValidator.MostDataChars(type));
                Assert.True(MempoolSizeUtility.TakenBeforeTheParts(new VfxTx { TransactionType = type }));
            }
            foreach (var type in new[] { TransactionType.VBTC_V2_VAULT_REKEY, TransactionType.VBTC_V2_PAYMENT_BOOKED, TransactionType.VBTC_V2_BURN_ATTESTATION,
                TransactionType.FINALITY_VOTES, TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL })
            {
                Assert.True(BtcAttestTx.IsAttestationType(type));
                Assert.InRange(BtcAttestTxValidator.MostDataChars(type)!.Value, 1, MempoolSizeUtility.PartOf(MempoolSizeUtility.PriorityLaneBytes, MempoolSizeUtility.Lane.Priority));
                Assert.False(MempoolSizeUtility.TakenBeforeTheParts(new VfxTx { TransactionType = type }));
            }
        }
    }
}
