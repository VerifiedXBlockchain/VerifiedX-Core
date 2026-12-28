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
        [InlineData(TransactionType.VBTC_V2_VAULT_REKEY)]
        [InlineData(TransactionType.VBTC_V2_PAYMENT_BOOKED)]
        public async Task AVaultNamedByAnAttestation_StaysInPriorityAsItsStoredBodyChanges(TransactionType kind)
        {
            await Start();
            var uid = NewContractUid();
            var tx = new Transaction
            {
                Hash = Guid.NewGuid().ToString("N"), FromAddress = "BTC_Attestation", TransactionType = kind,
                TransactionRating = TransactionRating.A, Data = new JObject { ["ContractUID"] = uid }.ToString(Newtonsoft.Json.Formatting.None)
            };
            var state = new SmartContractStateTrei
            {
                SmartContractUID = uid, MinterAddress = Producer.Address, OwnerAddress = Producer.Address, ContractData = ""
            };
            void InLane(MempoolSizeUtility.Lane expected)
            {
                var cut = new MempoolSizeUtility.BlockCut(new List<Transaction> { tx }, Globals.LastBlock.Hash);
                Assert.Same(tx, Assert.Single(cut.Order(expected)));
                Assert.Equal(1, MempoolSizeUtility.Lanes.Sum(lane => cut.Order(lane).Count));
            }

            // Use the same cached transaction throughout. Only the stored state changes between proposals.
            InLane(MempoolSizeUtility.Lane.Priority);
            SmartContractStateTrei.SaveSmartContract(state);
            InLane(MempoolSizeUtility.Lane.Priority);
            // A newer sibling with code does not change the oldest record used by the full check.
            var code = VbtcTestContracts.BuildContractData(uid, Producer.Address, null, name: "Plain");
            SmartContractStateTrei.GetSCST().Insert(new SmartContractStateTrei
            {
                SmartContractUID = uid, MinterAddress = Producer.Address, OwnerAddress = Producer.Address, ContractData = code
            });
            InLane(MempoolSizeUtility.Lane.Priority);
            state.ContractData = code;
            SmartContractStateTrei.UpdateSmartContract(state);
            InLane(MempoolSizeUtility.Lane.Priority);
            state.ContractData = "";
            SmartContractStateTrei.UpdateSmartContract(state);
            InLane(MempoolSizeUtility.Lane.Priority);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OnlyPublicPriorityKindsNamingAStoredBody_TakeAReaderTurn(bool countingStoredBodies)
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
                // Name the expected kinds independently of the producer's classification.
                var keepPriority = new[]
                {
                    TransactionType.VBTC_V2_BTC_REPORT, TransactionType.VBTC_V2_BTC_REORG,
                    TransactionType.VBTC_V2_BTC_STALLED_REPORT, TransactionType.VBTC_V2_VAULT_REKEY,
                    TransactionType.VBTC_V2_PAYMENT_BOOKED, TransactionType.VBTC_V2_BURN_ATTESTATION,
                    TransactionType.FINALITY_VOTES, TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL,
                    TransactionType.VBTC_V2_BRIDGE_POOL_UNLOCK, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC,
                    TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_COMPLETE, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC_FAIL,
                    TransactionType.VBTC_V2_BRIDGE_BURN_REFUND
                };
                var publicKinds = new[]
                {
                    TransactionType.RESERVE, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT,
                    TransactionType.VBTC_V2_VALIDATOR_REGISTER, TransactionType.VALIDATOR_EVIDENCE
                };
                var checkedKinds = new List<TransactionType>();
                foreach (var kind in Enum.GetValues<TransactionType>().Distinct())
                {
                    var data = new JObject();
                    if (kind == TransactionType.RESERVE) data["Function"] = "Recover()";
                    Transaction Row() => new Transaction
                    {
                        Hash = Guid.NewGuid().ToString("N"), FromAddress = Producer.Address, TransactionType = kind,
                        TransactionRating = TransactionRating.A, Data = data.ToString(Newtonsoft.Json.Formatting.None)
                    };
                    var plain = Row();
                    if (!MempoolSizeUtility.PriorityKind(plain)) continue;
                    checkedKinds.Add(kind);
                    // The evidence test supplies the signed pair required by its four-place cut.
                    if (kind == TransactionType.VALIDATOR_EVIDENCE) continue;
                    void Check(Transaction tx, bool reader)
                    {
                        var cut = new MempoolSizeUtility.BlockCut(new List<Transaction> { tx }, Globals.LastBlock.Hash);
                        var lane = reader ? MempoolSizeUtility.Lane.Rest : MempoolSizeUtility.Lane.Priority;
                        Assert.True(cut.LaneOf(tx) == lane, kind.ToString());
                        Assert.Same(tx, Assert.Single(cut.Order(lane)));
                        Assert.Equal(1, MempoolSizeUtility.Lanes.Sum(l => cut.Order(l).Count));
                        if (reader) Assert.True(Assert.Single(TransactionData.RestTurns(cut.Order(lane))).ByPrice);
                    }
                    Check(plain, false);
                    data["ContractUID"] = uid;
                    Check(Row(), publicKinds.Contains(kind));
                }
                Assert.Equal(keepPriority.Concat(publicKinds).OrderBy(k => k), checkedKinds.OrderBy(k => k));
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
