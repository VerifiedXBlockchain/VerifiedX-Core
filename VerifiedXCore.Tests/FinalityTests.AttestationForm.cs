using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using T = VerifiedXCore.Tests.AttestationFormTestText;

namespace VerifiedXCore.Tests
{
    public partial class FinalityTests
    {
        /// <summary>
        /// A mempool and a proposal take finality votes only as Finality.ToData writes them, each signature in its one spelling,
        /// below Globals.CanonicalSignatureHeight too: the same vote with spaces between the tokens or inside its signature is
        /// refused, and the vote as this node's voter sends it is taken. 32 votes sent one to a transaction stay in the priority
        /// lane's part: the ten payments beside them are proposed.
        /// </summary>
        [Fact]
        public async Task FinalityVotes_AreTakenOnlyAsTheirWriterGivesThem_AndStayInTheirLanesPart()
        {
            var priorSig = Globals.CanonicalSignatureHeight;
            try
            {
                var all = _seats.Concat(Enumerable.Range(0, 36).Select(_ => NewSeat())).ToList();
                DbContext.DB_BtcAttest.GetCollection<SeatSetRow>(ValidatorSeats.SetsCollection).Upsert(new SeatSetRow
                { ChangePointHeight = 500, Members = all.Select(s => s.Address).OrderBy(a => a, System.StringComparer.Ordinal).ToList() });
                foreach (var s in all)
                    DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = s.Address, BondedAtHeight = 1, FundedSinceHeight = 1 });
                await ApplyThrough(621);
                Globals.BitcoinAttestationRecordHeight = 1;
                Globals.CanonicalSignatureHeight = long.MaxValue;
                Transaction Tx(string data) => BtcAttestTxValidator.Create(TransactionType.FINALITY_VOTES, data);
                var one = Vote(all[0], 60, 61);
                var written = Finality.ToData(new[] { one });
                Assert.True((await TransactionValidatorService.VerifyTX(Tx(written))).Item1);
                Assert.False((await TransactionValidatorService.VerifyTX(Tx(T.WithSpaces(written, 2_000)))).Item1);
                Assert.False((await TransactionValidatorService.VerifyTX(Tx(Finality.ToData(new[] { new FinalityVotePool.Received(one.Vote, T.SpacedSignature(one.Signature, 2_000)) })))).Item1);

                MempoolEvictionUtility.InvalidateAdmissionStats();
                async Task<bool> Admit(Transaction tx)
                {
                    if (!(await TransactionValidatorService.VerifyTX(tx)).Item1) return false;
                    tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
                    return MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool());
                }
                var payments = new List<Transaction>();
                for (var i = 0; i < 10; i++)
                {
                    var k = NewSeat();
                    StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = k.Address, Balance = 100M, Nonce = 0 });
                    var tx = new Transaction { Timestamp = TimeUtil.GetTime() - 120, FromAddress = k.Address, ToAddress = NewSeat().Address, Amount = 1.0M, Nonce = 0, TransactionType = TransactionType.TX };
                    tx.Fee = FeeCalcService.CalculateTXFee(tx);
                    tx.Build();
                    tx.Signature = SignatureService.CreateSignature(tx.Hash, k.Key, k.Pub);
                    Assert.True(await Admit(tx));
                    payments.Add(tx);
                }
                var votes = new List<Transaction>();
                foreach (var seat in all.Take(32))
                {
                    var tx = Tx(Finality.ToData(new[] { Vote(seat, 60, 61) }));
                    if (await Admit(tx)) votes.Add(tx);
                }
                Assert.Equal(32, votes.Count); // every seat's vote, as its writer gives it

                var chosen = await TransactionData.ProcessTxPool();

                Assert.All(payments, p => Assert.Contains(chosen, t => t.Hash == p.Hash));
                Assert.All(votes, v => Assert.Contains(chosen, t => t.Hash == v.Hash));
            }
            finally { Globals.CanonicalSignatureHeight = priorSig; }
        }
    }
}
