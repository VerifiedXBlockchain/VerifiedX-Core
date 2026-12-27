using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ProducerBlockRoomTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARecoveryNamingAStoredContract_IsOfferedWithTheReadersAtEveryHeight(bool countingStoredBodies)
        {
            await Start();
            var prior = (Globals.StoredBodyReadCountHeight, Globals.VbtcV1RetirementHeight);
            try
            {
                Globals.StoredBodyReadCountHeight = Globals.VbtcV1RetirementHeight = countingStoredBodies ? 1 : long.MaxValue;
                var reserve = AReserve();
                var named = Recover(reserve);
                var data = JObject.Parse(named.Data!);
                data["ContractUID"] = NewContractUid();
                named.Data = data.ToString(Newtonsoft.Json.Formatting.None);
                Sign(named, reserve.Vault);
                var ordinary = Recover(AReserve());
                named.TransactionRating = ordinary.TransactionRating = TransactionRating.A;
                var cut = new MempoolSizeUtility.BlockCut(new List<Transaction> { named, ordinary }, Globals.LastBlock.Hash);
                Assert.Same(ordinary, Assert.Single(cut.Order(MempoolSizeUtility.Lane.Priority)));
                var turn = Assert.Single(TransactionData.RestTurns(cut.Order(MempoolSizeUtility.Lane.Rest)));
                Assert.Same(named, turn.Tx);
                Assert.True(turn.ByPrice);
            }
            finally { (Globals.StoredBodyReadCountHeight, Globals.VbtcV1RetirementHeight) = prior; }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(2)]
        public async Task ASmallPayment_HasAnArrivalPlaceEvenWhenLargerPaymentsKeepComing(int earlier)
        {
            await Start();
            var before = await Payments(earlier);
            var sender = Funded();
            var small = Sign(new Transaction
            {
                FromAddress = sender.Address, ToAddress = AKey().Address, Amount = 0.005M, TransactionType = TransactionType.TX,
            }, sender);
            Assert.True(await PeerTakes(small));
            for (var round = 0; round < 2; round++)
            {
                await Payments(6);
                var rows = TransactionData.GetPool().FindAll().OrderByDescending(MempoolSizeUtility.ArrivalKey).ToList();
                var order = new MempoolSizeUtility.BlockCut(rows, "tip" + round).Order(MempoolSizeUtility.Lane.Payments).ToList();
                Assert.Equal(earlier + 1 + 6 * (round + 1), order.Count);
                Assert.Equal(TransactionRating.C, Assert.Single(order.Where(t => t.Hash == small.Hash)).TransactionRating);
                Assert.All(order.Where(t => t.Hash != small.Hash), t => Assert.Equal(TransactionRating.A, t.TransactionRating));
                Assert.InRange(order.FindIndex(t => t.Hash == small.Hash), 0, 2 * before.Count);
            }
        }
    }
}
