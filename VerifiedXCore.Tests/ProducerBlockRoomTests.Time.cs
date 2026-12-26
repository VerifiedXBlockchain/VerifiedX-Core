using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ProducerBlockRoomTests
    {
        // None of these payments is classified as a code reader. Their costs are observed
        // only while proposing. They all have different senders and name different contracts.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MeasuredTime_DifferentContractsLeaveRoomForSmallerPayments(bool refused)
        {
            try
            {
                await Start();
                Globals.StoredBodyReadCountHeight = long.MaxValue;
                var slow = new HashSet<string>();
                for (var i = 0; i < 24; i++)
                {
                    var from = Funded();
                    var tx = Sign(new Transaction
                    {
                        FromAddress = from.Address, ToAddress = AKey().Address, Amount = 1.0M, TransactionType = TransactionType.TX,
                        Data = JsonConvert.SerializeObject(new { Function = "TokenTransfer()", ContractUID = TokenUid(i) }),
                    }, from);
                    Assert.True(await PeerTakes(tx));
                    Assert.False(CandidateFacts.Of(tx).MayReadCode);
                    slow.Add(tx.Hash);
                }
                var plain = new List<Transaction>();
                for (var i = 0; i < 4; i++)
                {
                    var from = Funded();
                    var tx = Sign(new Transaction
                    {
                        FromAddress = from.Address, ToAddress = AKey().Address, Amount = 0.005M, TransactionType = TransactionType.TX,
                    }, from);
                    Assert.True(await PeerTakes(tx));
                    plain.Add(tx);
                }
                var lane = MempoolSizeUtility.Lane.Payments;
                var order = new MempoolSizeUtility.BlockCut(TransactionData.GetPool().FindAll().ToList(), Globals.LastBlock.Hash).Order(lane);
                Assert.Equal(28, order.Count);
                Assert.All(order.Take(24), t => Assert.Equal(TransactionRating.A, t.TransactionRating));
                Assert.All(order.Skip(24), t => Assert.Equal(TransactionRating.C, t.TransactionRating));
                var share = MempoolSizeUtility.PartOf(MempoolSizeUtility.ProposalTimeMs, lane) / 8;
                long elapsed = 0;
                var seen = new List<string>();
                TransactionData.ProposalMilliseconds = () => elapsed;
                TransactionData.FullCheckingForTests = tx =>
                {
                    seen.Add(tx.Hash);
                    if (slow.Contains(tx.Hash)) elapsed += share;
                };
                if (refused) TransactionData.FullCheckRefusalForTests = t => slow.Contains(t.Hash) ? "wait" : null;

                var block = await CraftAndRelay();

                Assert.Equal(order[0].Hash, seen[0]);
                Assert.Equal(order.Skip(24).Select(t => t.Hash), seen.Skip(1).Take(4));
                var included = block.Transactions.Select(t => t.Hash).ToHashSet();
                Assert.All(plain, p => Assert.Contains(p.Hash, included));
                Assert.Equal(!refused, included.Overlaps(slow));
                Assert.True(seen.Count > 5);
            }
            finally { RestoreLanes(); }
        }
    }
}
