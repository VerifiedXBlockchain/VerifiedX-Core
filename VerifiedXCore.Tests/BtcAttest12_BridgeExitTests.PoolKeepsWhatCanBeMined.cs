using System;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Models;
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
    /// <summary>
    /// What the block builder keeps and drops of the bridge transactions in its pool: the exit made again for a burn whose
    /// first exit the chain failed is proposed (the chain accepts it), and a bridge transaction whose own Allocations array
    /// no block can take is refused at admission and dropped from the pool, not checked again for every block.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>The same exit sent again: same body, one second later, so another transaction.</summary>
        private VfxTx Resent(VfxTx tx)
        {
            var again = JsonConvert.DeserializeObject<VfxTx>(JsonConvert.SerializeObject(tx))!;
            again.Timestamp = tx.Timestamp + 1;
            again.Build();
            again.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(again.Hash, Caster.Key, Caster.Pub);
            again.TransactionRating = TransactionRating.A; // rated, as admission does
            return again;
        }

        [Fact]
        public async Task TheExitMadeAgainForAFailedExit_IsProposed_AnExitForAnOpenOneIsStillDropped()
        {
            var priorEvents = BaseBridgeService.BurnEventsForTests;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1);
                await Deposit(vault.Script, 1_000_000);
                var lockId = await Lock(vault.Uid, 0.004M);
                await Mine(Request(vault.Uid, 0.001M));   // holds the vault's only coin: the exit cannot be pinned
                var burn = NewBurn();
                BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => !vfxExit
                    ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = Burner }, "")
                    : (false, null, "No matching burn event emitted by the bridge contract");
                var exit = await Mine(Exit(burn, BtcDest, (lockId, vault.Uid, 0.004M)));
                var mined = Tip;

                // While the exit is open, an exit for its burn is stale: dropped from the pool.
                var stale = Resent(exit);
                TransactionData.GetPool().InsertSafe(stale);
                Assert.DoesNotContain(await TransactionData.ProcessTxPool(), t => t.Hash == stale.Hash);
                Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == stale.Hash));

                // The chain fails it by rule; its burn may be exited again, and the builder proposes the exit made again.
                await Apply(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                Assert.True(Record(burn).IsFailedRecord);
                var again = Resent(stale);
                var (ok, why) = await TransactionValidatorService.VerifyTX(again);
                Assert.True(ok, why);
                TransactionData.GetPool().InsertSafe(again);
                Assert.Contains(await TransactionData.ProcessTxPool(), t => t.Hash == again.Hash);
                Assert.NotNull(TransactionData.GetPool().FindOne(t => t.Hash == again.Hash));
                Assert.True((await Verify(again, Tip + 1)).Ok); // and a block takes it
            }
            finally
            {
                BaseBridgeService.BurnEventsForTests = priorEvents;
                TransactionData.GetPool().DeleteAllSafe();
            }
        }

        [Fact]
        public async Task ARefundWithAnUnreadableAllocationsArray_IsRefusedAtAdmission_AndDroppedFromThePool_APlainOneIsProposed()
        {
            var priorDrawn = Globals.BridgeAllocationsDrawnHeight;
            var priorContract = BaseBridgeService.ContractAddress;
            var priorEvents = BaseBridgeService.BurnEventsForTests;
            try
            {
                await Start();
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                Globals.BridgeAllocationsDrawnHeight = Tip + 1;
                var burn = NewBurn();
                BaseBridgeService.ContractAddress = "0x" + new string('d', 40);
                var onBase = new BaseBridgeService.BurnEventInfo { AmountSats = BelowSmallestExit, Destination = BtcDest, Burner = Burner };
                BaseBridgeService.BurnEventsForTests = (id, vfx) => id == burn && !vfx ? (true, onBase, "") : (false, null, "No matching burn event emitted by the bridge contract");

                var plain = Refund(burn, BelowSmallestExit);
                var data = JObject.Parse(plain.Data!);
                data["Allocations"] = new JArray(1);
                var padded = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_BURN_REFUND, data, free: true);
                padded.TransactionRating = plain.TransactionRating = TransactionRating.A;

                // Its own rules pass it, and no block takes it.
                var (ok, why) = await TransactionValidatorService.VerifyTX(padded);
                Assert.True(ok, why);
                Assert.StartsWith(BridgeIntraBlockGuard.UnreadableAllocationsPrefix, BridgeIntraBlockGuard.TryRegister(padded, new BridgeIntraBlockGuard.State()).Reason);

                // Admission refuses it on every path that inserts.
                Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(padded, TransactionData.GetPool(), out var refused));
                Assert.StartsWith(BridgeIntraBlockGuard.UnreadableAllocationsPrefix, refused);
                Assert.False(await TransactionData.AddToPool(padded));
                Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == padded.Hash));

                // One already in the pool (taken before this rule) is dropped at once; the plain refund is proposed.
                TransactionData.GetPool().InsertSafe(padded);
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(plain, TransactionData.GetPool(), out var admitted), admitted);
                var proposed = await TransactionData.ProcessTxPool();
                Assert.Equal(plain.Hash, Assert.Single(proposed).Hash);
                Assert.Null(TransactionData.GetPool().FindOne(t => t.Hash == padded.Hash));

                // Below the height no block refuses it for this, and neither does the pool.
                Globals.BridgeAllocationsDrawnHeight = Tip + 2;
                Assert.Null(BridgeIntraBlockGuard.UnreadableAllocationsRefusal(padded));
            }
            finally
            {
                Globals.BridgeAllocationsDrawnHeight = priorDrawn;
                BaseBridgeService.ContractAddress = priorContract;
                BaseBridgeService.BurnEventsForTests = priorEvents;
                TransactionData.GetPool().DeleteAllSafe();
            }
        }
    }
}
