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
        [InlineData(false)]
        [InlineData(true)]
        public async Task EveryPriorityKindNamingAStoredBody_TakesAReaderTurn(bool countingStoredBodies)
        {
            await Start();
            var prior = (Globals.StoredBodyReadCountHeight, Globals.VbtcV1RetirementHeight, Globals.ContractBlockReadBudgetHeight);
            try
            {
                Globals.StoredBodyReadCountHeight = Globals.VbtcV1RetirementHeight = Globals.ContractBlockReadBudgetHeight =
                    countingStoredBodies ? 1 : long.MaxValue;
                var uid = NewContractUid();
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = uid, MinterAddress = Producer.Address, OwnerAddress = Producer.Address,
                    ContractData = VbtcTestContracts.BuildContractData(uid, Producer.Address, null, name: "Plain")
                });
                var checkedKinds = new List<TransactionType>();
                foreach (var kind in Enum.GetValues<TransactionType>().Distinct())
                {
                    // Evidence goes through its own four-place selection. Its fixture supplies a readable pair.
                    if (kind == TransactionType.VALIDATOR_EVIDENCE) continue;
                    var data = new JObject();
                    if (kind == TransactionType.RESERVE) data["Function"] = "Recover()";
                    Transaction Row() => new Transaction
                    {
                        Hash = Guid.NewGuid().ToString("N"), FromAddress = Producer.Address, TransactionType = kind,
                        TransactionRating = TransactionRating.A, Data = data.ToString(Newtonsoft.Json.Formatting.None)
                    };
                    var plain = Row();
                    if (!MempoolSizeUtility.InPriorityLane(plain) && !Bitcoin.Attestation.BtcAttestTx.IsAttestationType(kind)) continue;
                    checkedKinds.Add(kind);
                    data["ContractUID"] = uid;
                    var named = Row();
                    var cut = new MempoolSizeUtility.BlockCut(new List<Transaction> { named, plain }, Globals.LastBlock.Hash);
                    Assert.Same(plain, Assert.Single(cut.Order(MempoolSizeUtility.Lane.Priority)));
                    var turn = Assert.Single(TransactionData.RestTurns(cut.Order(MempoolSizeUtility.Lane.Rest)));
                    Assert.Same(named, turn.Tx);
                    Assert.True(turn.ByPrice, kind.ToString());
                }
                Assert.Contains(TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, checkedKinds);
                Assert.Contains(TransactionType.RESERVE, checkedKinds);
                Assert.Contains(TransactionType.VBTC_V2_BURN_ATTESTATION, checkedKinds);
            }
            finally { (Globals.StoredBodyReadCountHeight, Globals.VbtcV1RetirementHeight, Globals.ContractBlockReadBudgetHeight) = prior; }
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
