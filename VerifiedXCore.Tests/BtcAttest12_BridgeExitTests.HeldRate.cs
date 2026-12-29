using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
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
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;
using static VerifiedXCore.Bitcoin.Services.BurnExitConsensusService;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The holder of a burn asked for a higher fee rate for its exit, and a rewind removes that but not the exit: the payment
    /// signed at the raised fee pays less than the exit's transaction the chain still has, and from TakeoverPayoutBoundHeight
    /// does not settle it. Or the holder cancelled the exit, and the burn was given back on Base for that: a chain without the
    /// cancellation pays the exit as well. Every node holds what was asked and puts it back.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Theory]
        [InlineData(true, 0, 60)]
        [InlineData(true, 600, 60)]                                                              // a mempool takes one of a few minutes no more
        [InlineData(true, 7_200, 60)]                                                            // and a block none of two hours
        [InlineData(true, 0, 5_000)]                                                             // more than the exit can bear: it keeps its transactions
        [InlineData(false, 0, 60)]
        public async Task ARateAskedForAnExit_ThatARewindRemoves_IsPutBack_AndThePaymentSignedAtIt_SettlesTheExit(bool putBack, long age, long asked)
        {
            var prior = (Globals.ExitHolderControlHeight, Globals.TakeoverPayoutBoundHeight, Globals.VreeActivationHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            var sent = new List<VfxTx>();
            try
            {
                (Globals.TakeoverPayoutBoundHeight, Globals.VreeActivationHeight) = (1, 1);
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = tx => { sent.Add(tx); return Task.CompletedTask; };

                var (vault, lockId, burn) = await AHoldersBurn();
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
                StateTreiStatusService.SetSynced(Tip);
                var slot = Tip;
                await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
                Assert.Equal(slot, StateSnapshotService.PickVerifiedSlotForRestore(slot)?.Height);

                var controls = new List<VfxTx>();
                foreach (var rate in new[] { 50, asked })
                {
                    controls.Add(await Mine(Control(burn, BtcWithdrawals.RateAction, rate)));
                    controls.Last().Timestamp -= age;
                    controls.Last().Build();
                    BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                }
                var raised = Part(burn, vault).Pins.Single(p => p.FeeRate == 50);

                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(slot));
                Globals.LastBlock = BlockchainData.GetBlockByHeight(slot)!;
                Assert.Equal(BtcWithdrawals.ExitFeeRate, Assert.Single(Part(burn, vault).Pins).FeeRate);
                Assert.Null(BtcWithdrawals.ExitControlOf(burn));
                Assert.Equal(2, SignedRequestCarry.Held().Count);

                if (putBack)
                {
                    // One control of a burn waits at a time. A payment signed at the highest rate the exit bore, or at a lower one, is the
                    // exit's own with that rate alone; it goes first, and one the exit could not bear after the one it could.
                    foreach (var control in asked == 60 ? controls.Skip(1) : controls)
                    {
                        var back = Assert.Single(await SignedRequestCarry.ResubmitDueAsync());
                        Assert.Equal((back, control.Data), (sent.Last().Hash, sent.Last().Data));
                        Assert.False(BtcAttestTxValidator.TooOldForPeers(sent.Last(), TimeUtil.GetTime()));
                        Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                        await Mine(TransactionData.GetPool().FindOne(x => x.Hash == back)!);
                        TransactionData.GetPool().DeleteManySafe(x => x.Hash == back);          // as applying its block does
                    }
                    Assert.Equal(new[] { BtcWithdrawals.ExitFeeRate, asked == 60 ? 60 : 50 }, Part(burn, vault).Pins.Select(p => p.FeeRate));
                    await SignedRequestCarry.ResubmitDueAsync();
                    Assert.Empty(SignedRequestCarry.Held());
                }
                await SignAndConfirm(raised);
                Assert.Equal(putBack ? VaultWithdrawalState.Settled : VaultWithdrawalState.Void, Part(burn, vault).State);
            }
            finally
            {
                (Globals.ExitHolderControlHeight, Globals.TakeoverPayoutBoundHeight, Globals.VreeActivationHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast) = prior;
                SnapshotRestoreUtility.ClearStateDestroyed();
                TransactionData.GetPool().DeleteAll();
            }
        }

        /// <summary>
        /// The validators give a burn back on Base for its holder's cancellation. Removed by a rewind it goes in again, before a
        /// rate the holder asked for earlier, and the exit is not taken; left off, the exit is taken and paid as well.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACancellationOfAnExit_ThatARewindRemoves_IsPutBack_AndTheExitIsNotPaidAsWell(bool putBack)
        {
            var prior = (Globals.ExitHolderControlHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            try
            {
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = _ => Task.CompletedTask;
                var (vault, lockId, burn) = await AHoldersBurn();
                foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
                StateTreiStatusService.SetSynced(Tip);
                var slot = Tip;
                await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
                await Mine(Control(burn, BtcWithdrawals.RateAction, 50));
                BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                var cancellation = await Mine(Control(burn, BtcWithdrawals.CancelAction));
                BlockchainData.GetBlocks().InsertSafe(AppliedBlocks.Last());
                Assert.True(BtcWithdrawals.ExitCancelledByHolder(burn, Tip));

                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(slot));
                Globals.LastBlock = BlockchainData.GetBlockByHeight(slot)!;
                Assert.Null(BtcWithdrawals.ExitControlOf(burn));
                Assert.Equal(2, SignedRequestCarry.Held().Count);
                if (putBack)
                {
                    var back = Assert.Single(await SignedRequestCarry.ResubmitDueAsync());
                    var waiting = TransactionData.GetPool().FindOne(x => x.Hash == back)!;
                    Assert.Equal(cancellation.Data, waiting.Data);
                    await Mine(waiting);
                    TransactionData.GetPool().DeleteAll();
                    await SignedRequestCarry.ResubmitDueAsync();
                    Assert.Empty(SignedRequestCarry.Held());
                }
                Assert.Equal(putBack, BtcWithdrawals.ExitCancelledByHolder(burn, Tip));
                var (taken, why) = await Verify(HoldersExit(burn, (lockId, vault, 0.004M)), Tip + 1);
                Assert.Equal(!putBack, taken);
                if (putBack) Assert.Contains("cancelled", why);
            }
            finally
            {
                (Globals.ExitHolderControlHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast) = prior;
                SnapshotRestoreUtility.ClearStateDestroyed();
                TransactionData.GetPool().DeleteAll();
            }
        }

        /// <summary>
        /// A rate of its holder's waits in the mempool, and a higher one is sent whenever it is mined: the held cancellation goes in
        /// beside it all the same, and no further rate does. It is mined next, or after the one rate that waited.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACancellationHeld_GoesInBesideARateThatWaits(bool theRateIsMinedFirst)
        {
            var prior = Globals.ExitHolderControlHeight;
            try
            {
                using var node = new Carrying(this);
                var (vault, lockId, burn) = await AHoldersBurn();
                VfxTx? cancellation = null;
                await ARestoreRemoves(async () => cancellation = await Mine(Control(burn, BtcWithdrawals.CancelAction)));
                Assert.False(BtcWithdrawals.ExitCancelledByHolder(burn, Tip));
                var pool = TransactionData.GetPool();
                async Task<string?> Sent(VfxTx tx)
                {
                    var (ok, why) = await TransactionValidatorService.VerifyTX(tx);
                    if (!ok) return why;
                    return MempoolEvictionUtility.TryAdmitAndInsert(tx, pool, out why) ? null : why;
                }
                var rate = Control(burn, BtcWithdrawals.RateAction, 50);
                Assert.Null(await Sent(rate));

                var back = Assert.Single(await SignedRequestCarry.ResubmitDueAsync());
                Assert.Equal(cancellation!.Data, pool.FindOne(x => x.Hash == back)!.Data);
                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                foreach (var another in new[] { Control(burn, BtcWithdrawals.RateAction, 60), Control(burn, BtcWithdrawals.CancelAction) })
                {
                    another.Timestamp++;
                    another.Build();
                    Assert.Contains("already in the mempool", await Sent(another));
                    Assert.False(MempoolEvictionUtility.TryAdmitAndInsert(another, pool, out _));     // arriving together, past the first check
                }
                if (theRateIsMinedFirst)
                {
                    await Mine(rate);
                    pool.DeleteManySafe(x => x.Hash == rate.Hash);                          // as applying its block does
                }
                await Mine(Assert.Single(await TransactionData.ProcessTxPool()));           // one control of a burn a block
                Assert.True(BtcWithdrawals.ExitCancelledByHolder(burn, Tip));
                var (taken, why) = await Verify(HoldersExit(burn, (lockId, vault, 0.004M)), Tip + 1);
                Assert.False(taken);
                Assert.Contains("cancelled", why);
            }
            finally { Globals.ExitHolderControlHeight = prior; }
        }

        /// <summary>
        /// The validators may have given the burn back on Base for the cancellation a rewind removed. A caster that holds it proposes,
        /// votes for and sends no payout of the burn, whatever keeps it from going back in.
        /// </summary>
        [Fact]
        public async Task ACancellationHeld_KeepsTheCastersFromPayingItsBurn()
        {
            var prior = (Globals.ExitHolderControlHeight, Globals.IsBlockCaster);
            var burn = "";
            try
            {
                using var node = new Carrying(this);
                (_, _, burn) = await AHoldersBurn();
                await ARestoreRemoves(async () => await Mine(Control(burn, BtcWithdrawals.CancelAction)));
                Assert.Single(SignedRequestCarry.Held());
                await AsTheHandler(async () =>
                {
                    Globals.IsBlockCaster = true;
                    BaseBridgeService.BurnEventsForTests = (hash, vfxExit) => hash == burn && !vfxExit
                        ? (true, new BaseBridgeService.BurnEventInfo { AmountSats = 400_000, Destination = BtcDest, Burner = HolderAddress }, "")
                        : (false, null, "No matching burn event emitted by the bridge contract");
                    var record = BtcExitRecord(burn, 400_000, BtcDest);
                    record.BurnerAddress = HolderAddress;
                    TrackedBurns[burn] = record;
                    Assert.Null(RefundReasonFor(record, Tip + 1));                          // a payout is what is due
                    await ARoundOf(burn);
                    Assert.Equal("", record.HandlerCasterAddress);
                    HoldVotesForTheRoundNow(record);
                    await ExecuteExitTransaction(record);
                    Assert.Empty(PooledFor(burn));
                    return true;
                });
            }
            finally
            {
                TrackedBurns.TryRemove(burn, out _);
                (Globals.ExitHolderControlHeight, Globals.IsBlockCaster) = prior;
            }
        }

        /// <summary>What a test changes of how held controls go back; <see cref="Pass"/> mines what one pass puts back and returns its rates.</summary>
        private sealed class Carrying : IDisposable
        {
            private readonly (long, long, long, long, Func<bool>, Func<VfxTx, Task>) _prior = (Globals.ExitHolderControlHeight, Globals.TakeoverPayoutBoundHeight, Globals.VreeActivationHeight, Globals.ExitMinPayoutHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            private readonly BtcAttest12_BridgeExitTests _test;
            public Carrying(BtcAttest12_BridgeExitTests test)
            {
                _test = test;
                (Globals.TakeoverPayoutBoundHeight, Globals.VreeActivationHeight) = (1, 1);
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = _ => Task.CompletedTask;
            }
            public async Task<long[]> Pass()
            {
                var rates = new List<long>();
                foreach (var hash in await SignedRequestCarry.ResubmitDueAsync())
                {
                    var tx = TransactionData.GetPool().FindOne(x => x.Hash == hash)!;
                    if (tx.TransactionType == TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC) continue;     // the exit is held and goes back too: these mine it themselves
                    rates.Add(BtcWithdrawals.ParseExitControl(tx.Data, Tip)!.FeeRate);
                    await _test.Mine(tx);
                }
                TransactionData.GetPool().DeleteAll();
                return rates.ToArray();
            }
            public void Dispose()
            {
                (Globals.ExitHolderControlHeight, Globals.TakeoverPayoutBoundHeight, Globals.VreeActivationHeight, Globals.ExitMinPayoutHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast) = _prior;
                SnapshotRestoreUtility.ClearStateDestroyed();
                TransactionData.GetPool().DeleteAll();
            }
        }

        /// <summary>Removes the blocks that <paramref name="mined"/> adds, as a restore does.</summary>
        private static async Task ARestoreRemoves(Func<Task> mined)
        {
            foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
            StateTreiStatusService.SetSynced(Tip);
            var slot = Tip;
            await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
            AppliedBlocks.Clear();
            await mined();
            foreach (var block in AppliedBlocks) BlockchainData.GetBlocks().InsertSafe(block);
            AppliedBlocks.Clear();
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(slot));
            Globals.LastBlock = BlockchainData.GetBlockByHeight(slot)!;
        }

        /// <summary>An exit and the rates its holder asked for, mined and removed together by a restore, and the exit's last transaction as it was fixed.</summary>
        private Task<(string Vault, string Burn, VfxTx Exit, VaultPin Signed)> AnExitRemovedWithItsRates(bool ratesFirst, params long[] rates) =>
            AnExitRemovedWithItsRates(ratesFirst, 0, rates);

        private async Task<(string Vault, string Burn, VfxTx Exit, VaultPin Signed)> AnExitRemovedWithItsRates(bool ratesFirst, long leastSats, long[] rates)
        {
            var (vault, lockId, burn) = await AHoldersBurn();
            foreach (var _ in new int[2]) await Deposit(NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex), 250_000);
            var exit = HoldersExit(burn, (lockId, vault, 0.004M));
            if (leastSats > 0)
            {
                Globals.ExitMinPayoutHeight = Tip + 1;
                var data = Newtonsoft.Json.Linq.JObject.Parse(exit.Data);
                data["MinPayoutSats"] = leastSats;
                exit = SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, data, free: true);
            }
            var controls = rates.Select(r => Control(burn, BtcWithdrawals.RateAction, r)).ToList();
            VaultPin? signed = null;
            await ARestoreRemoves(async () =>
            {
                foreach (var tx in ratesFirst ? controls.Append(exit) : controls.Prepend(exit)) await Mine(tx);
                signed = Part(burn, vault).Pins.Last();
            });
            Assert.Equal(rates.Length, HeldRates().Count);
            return (vault, burn, exit, signed!);
        }

        private static SignedRequestCarry.Carried HeldAt(long rate) => HeldRates().Single(h =>
            BtcWithdrawals.ParseExitControl(HeldTransaction(h).Data, h.RemovedAtHeight)!.FeeRate == rate);

        /// <summary>
        /// The exit had transactions at 50 and 70 sat/vB, and could not bear 5,000. The highest it had one at goes in before the exit is
        /// back, so the exit starts at it and the payment signed at it settles the exit even when it is reported at once. The rate it
        /// could not bear waits for the exit: started at that, it would never be fixed on coins. A second rewind, with no exit on the
        /// chain to ask, changes nothing of it.
        /// </summary>
        [Fact]
        public async Task ARateRemovedWithItsExit_GoesInBeforeIt_WhenTheExitHadATransactionAtIt()
        {
            using var node = new Carrying(this);
            var (vault, burn, exit, signed) = await AnExitRemovedWithItsRates(ratesFirst: false, 50, 70, 5_000);
            await ARestoreRemoves(async () => Assert.Equal(new long[] { 70 }, await node.Pass()));
            Assert.Null(BtcWithdrawals.ExitControlOf(burn));
            Assert.Equal(new long[] { 70 }, await node.Pass());
            Assert.Empty(await node.Pass());
            var waits = HeldAt(5_000);
            Assert.Equal((false, "its exit is not on this chain yet"), (waits.Reported, waits.LastRefusal));

            await Mine(exit);
            Assert.Equal(70, Assert.Single(Part(burn, vault).Pins).FeeRate);
            await SignAndConfirm(signed);
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, vault).State);
            await node.Pass();
            Assert.Empty(SignedRequestCarry.Held());
        }

        /// <summary>
        /// Eight rates asked before the exit was on the chain: it was fixed once, at the last. The new chain has the exit first, and the
        /// rate it was fixed at goes in before the others, which would have taken all the places it has for transactions.
        /// </summary>
        [Fact]
        public async Task OfManyHeldRates_TheOneTheExitWasFixedAt_GoesInFirst()
        {
            using var node = new Carrying(this);
            var (vault, burn, exit, signed) = await AnExitRemovedWithItsRates(ratesFirst: true, 20, 30, 40, 50, 60, 70, 80, 90);
            await Mine(exit);
            Assert.Equal(new long[] { 90 }, await node.Pass());
            Assert.Empty(await node.Pass());
            Assert.Empty(HeldRates());
            Assert.Equal(new[] { BtcWithdrawals.ExitFeeRate, 90 }, Part(burn, vault).Pins.Select(p => p.FeeRate));
            await SignAndConfirm(signed);
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, vault).State);
        }

        /// <summary>
        /// The exit is on the new chain on two coins where it had one, and cannot bear the highest rate it had a transaction at. The
        /// lower one goes in first, whether it had a transaction at it or not: after the highest it would be taken no more. On two
        /// coins the lower one pays less than the highest did on one, so the payment signed at the highest is the exit's own.
        /// </summary>
        [Theory]
        [InlineData(false, 50)]
        [InlineData(true, 1_700)]                                                                   // the exit was fixed once, at the last rate asked before it
        public async Task AnExitOnOtherCoins_ThatCannotBearTheHighestRate_GetsTheLowerOne(bool ratesFirst, long lower)
        {
            using var node = new Carrying(this);
            var (vault, burn, exit, signed) = await AnExitRemovedWithItsRates(ratesFirst, lower, 2_200);
            Assert.Equal((2_200, 1), (signed.FeeRate, signed.Inputs.Count));
            await Mine(Request(vault, 0.009M));                                                     // holds the coin the exit had
            await Mine(exit);
            Assert.Equal(2, Assert.Single(Part(burn, vault).Pins).Inputs.Count);
            Assert.Equal(new[] { lower }, await node.Pass());
            Assert.Equal(new long[] { 2_200 }, await node.Pass());
            Assert.Equal(new[] { BtcWithdrawals.ExitFeeRate, lower }, Part(burn, vault).Pins.Select(p => p.FeeRate));
            Assert.Empty(await node.Pass());
            Assert.Empty(HeldRates());
            if (!ratesFirst) return;
            await SignAndConfirm(signed);
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, vault).State);
        }

        /// <summary>
        /// Another withdrawal holds the coin the exit had, and on the two that are left the exit cannot bear the rate it had a transaction
        /// at. The rate goes in before the exit all the same: the exit waits, so the payment signed at that rate is its own, and nothing
        /// else is fixed that would pay it as well.
        /// </summary>
        [Theory]
        [InlineData(0L, 50L, 2_200L)]
        [InlineData(380_000L, 100L)]                                                                // it could, but not pay its holder's least
        [InlineData(380_000L, 50L, 100L)]
        public async Task ARateGoesInBeforeItsExit_OnCoinsThatCannotBearItToo_AndTheSignedPaymentSettlesIt(long leastSats, params long[] rates)
        {
            using var node = new Carrying(this);
            var (vault, burn, exit, signed) = await AnExitRemovedWithItsRates(false, leastSats, rates);
            await Mine(Request(vault, 0.009M));                                                     // holds the coin the exit had
            Assert.Equal(new[] { rates.Max() }, await node.Pass());
            await Mine(exit);
            Assert.Empty(await node.Pass());
            Assert.Equal((VaultWithdrawalState.Waiting, 0), (Part(burn, vault).State, Part(burn, vault).Pins.Count));
            await SignAndConfirm(signed);
            Assert.Equal((VaultWithdrawalState.Settled, signed.Txid), (Part(burn, vault).State, Part(burn, vault).SettledTxid));
            await node.Pass();
            Assert.Empty(SignedRequestCarry.Held());
        }

        /// <summary>
        /// The payment of one of two parts is on the new chain before the exit is, and its vault has too little left to pay that part again.
        /// The rate both were signed at does not wait for it, so the other part's payment is its own as well.
        /// </summary>
        [Fact]
        public async Task ARateGoesInBeforeItsExit_WhenOneOfItsPartsIsPaidAlready()
        {
            using var node = new Carrying(this);
            var (vault, second, burn, exit) = await AHoldersBurnOnTwoVaults(0.008M);
            VaultPin? first = null, other = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                await Mine(Control(burn, BtcWithdrawals.RateAction, 50));
                (first, other) = (Part(burn, second.Uid).Pins.Last(), Part(burn, vault).Pins.Last());
            });
            await SignAndConfirm(first!);
            Assert.Equal(new long[] { 50 }, await node.Pass());
            await Mine(exit);
            await SignAndConfirm(other!);
            Assert.Equal((first!.Txid, other!.Txid), (Part(burn, second.Uid).SettledTxid, Part(burn, vault).SettledTxid));
            Assert.True(Record(burn).IsComplete);
        }

        /// <summary>
        /// Of two parts the smaller could not bear the rate the other had a transaction at. The rate waits for the exit, which could
        /// not be fixed on coins at it, and goes in once both parts are fixed.
        /// </summary>
        [Fact]
        public async Task ARateOnlyOnePartCouldBear_WaitsForTheExit()
        {
            using var node = new Carrying(this);
            var (vault, small, burn, exit) = await AHoldersBurnOnTwoVaults(0.0005M);
            VaultPin? signed = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(exit);
                await Mine(Control(burn, BtcWithdrawals.RateAction, 500));
                signed = Part(burn, vault).Pins.Last();
                Assert.Equal((500, 1), (signed.FeeRate, Part(burn, small.Uid).Pins.Count));
            });
            Assert.Empty(await node.Pass());
            Assert.Equal("its exit is not on this chain yet", HeldAt(500).LastRefusal);
            await Mine(exit);
            Assert.Equal(new long[] { 500 }, await node.Pass());
            Assert.Equal((VaultWithdrawalState.Pinned, 1), (Part(burn, small.Uid).State, Part(burn, small.Uid).Pins.Count));
            await SignAndConfirm(signed!);
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, vault).State);
        }

        /// <summary>
        /// One of two parts was closed by a foreign spend of its coin and waits until that is buried, for a day of Bitcoin blocks. A
        /// rate the other part had a transaction at does not wait with it.
        /// </summary>
        [Fact]
        public async Task ARateThatAFixedPartLacks_GoesIn_WhileAnotherPartWaits()
        {
            using var node = new Carrying(this);
            BtcAttestRules.ExitReopenBurialBlocksOverride = 100;
            var (vault, other, burn, exit) = await AHoldersBurnOnTwoVaults(0.004M);
            await Mine(exit);
            var coin = Part(burn, other.Uid).Pins[0].Inputs[0];
            await Report(_btc.Mine(Pay(new[] { new NBitcoin.OutPoint(NBitcoin.uint256.Parse(coin.Split(':')[0]), 0) }, (Elsewhere(), 20_000), (Elsewhere(), 979_000))));
            VaultPin? signed = null;
            await ARestoreRemoves(async () =>
            {
                await Mine(Control(burn, BtcWithdrawals.RateAction, 50));
                signed = Part(burn, vault).Pins.Last();
            });
            Assert.Equal((50, VaultWithdrawalState.Waiting), (signed!.FeeRate, Part(burn, other.Uid).State));
            Assert.Equal(new long[] { 50 }, await node.Pass());
            await SignAndConfirm(signed);
            Assert.Equal(VaultWithdrawalState.Settled, Part(burn, vault).State);
        }

        /// <summary>A holder's burn whose exit draws on two vaults with a coin each, 0.004 BTC on the first.</summary>
        private async Task<(string Vault, (string Uid, string Address, NBitcoin.Script Script) Second, string Burn, VfxTx Exit)> AHoldersBurnOnTwoVaults(decimal onTheSecond, IEnumerable<V>? keyHolders = null)
        {
            var (vault, lockId, _) = await AHoldersBurn(keyHolders: keyHolders);
            var second = await CreateVault(Tip + 1, keyHolders: keyHolders);
            await Deposit(second.Script, 1_000_000);
            var secondLock = await Lock(second.Uid, onTheSecond);
            var burn = NewBurn();
            AttestHoldersBurn(burn, 400_000 + (long)(onTheSecond * 100_000_000M));
            return (vault, second, burn, HoldersExit(burn, (lockId, vault, 0.004M), (secondLock, second.Uid, onTheSecond)));
        }

        /// <summary>
        /// The exit is on the new chain but waits for coins. A rate it could not bear waits with it, and goes in once it is fixed.
        /// </summary>
        [Fact]
        public async Task ARateTheExitCouldNotBear_WaitsUntilTheExitIsFixedOnCoins()
        {
            using var node = new Carrying(this);
            var (vault, burn, exit, _) = await AnExitRemovedWithItsRates(ratesFirst: false, 50, 5_000);
            var other = await Mine(Request(vault, 0.0105M));                                        // holds coins the exit needs
            await Mine(exit);
            Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault).State);
            Assert.Equal(new long[] { 50 }, await node.Pass());
            Assert.Empty(await node.Pass());
            Assert.Equal((50, "its exit waits for coins"), (Part(burn, vault).FeeRate, HeldAt(5_000).LastRefusal));
            Assert.False(HeldAt(50).Reported);                                                      // held until the exit is fixed at it

            await SignAndConfirm(WithdrawalRow(other, vault).Pins.Single());                        // its change comes back
            for (var i = 0; i < 40 && Part(burn, vault).State == VaultWithdrawalState.Waiting; i++) await Apply(Tip + 1);
            Assert.Equal((VaultWithdrawalState.Pinned, 50), (Part(burn, vault).State, Assert.Single(Part(burn, vault).Pins).FeeRate));
            Assert.Equal(new long[] { 5_000 }, await node.Pass());
            Assert.Empty(await node.Pass());
            Assert.Empty(SignedRequestCarry.Held());
        }

        /// <summary>
        /// The holder asked for a higher rate on the new chain before the held one is back, and the held one is taken no more. Where the
        /// exit has a transaction at the higher rate, the held one is let go; where it cannot bear it, the payment signed at the
        /// held one is not the exit's own: it stays held, and the operator is told at once.
        /// </summary>
        [Theory]
        [InlineData(60, true)]
        [InlineData(5_000, false)]
        public async Task AHeldRate_BehindAHigherOne_IsLetGo_OnlyWhenTheExitHasATransactionAtIt(long higher, bool letGo)
        {
            var prior = (Globals.ExitHolderControlHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            try
            {
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = _ => Task.CompletedTask;
                var (vault, lockId, burn) = await AHoldersBurn();
                await Mine(HoldersExit(burn, (lockId, vault, 0.004M)));
                Assert.Equal(1, SignedRequestCarry.Hold(new[] { new VfxBlock { Height = Tip, Transactions = new List<VfxTx> { Control(burn, BtcWithdrawals.RateAction, 50) } } }));
                await Mine(Control(burn, BtcWithdrawals.RateAction, higher));
                Assert.Equal(letGo ? 2 : 1, Part(burn, vault).Pins.Count);

                Assert.Empty(await SignedRequestCarry.ResubmitDueAsync());
                Assert.Equal(letGo, SignedRequestCarry.Held().Count == 0);
                if (letGo) return;
                var held = Assert.Single(SignedRequestCarry.Held());
                Assert.True(held.Reported);
                Assert.Contains("asked for 5000 sat/vB already", held.LastRefusal);
                // One the exit cannot bear either was never signed: nothing is lost with it.
                Assert.True(BtcWithdrawals.ExitControlStands(BtcWithdrawals.ParseExitControl(Control(burn, BtcWithdrawals.RateAction, 4_900).Data, Tip)!));
            }
            finally
            {
                (Globals.ExitHolderControlHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast) = prior;
                TransactionData.GetPool().DeleteAll();
            }
        }

        /// <summary>
        /// A held rate is let go once the exit is cancelled, paid, or its burn refunded, and not for a lower one; a cancellation not
        /// for a rate. Once the exit has its transactions on coins no chain takes the cancellation, and the operator is told at
        /// once. A node that sends only its wallet's own sends none of them, and lets them go as well.
        /// </summary>
        [Fact]
        public async Task AHeldControl_IsLetGo_OnceTheExitNeedsItNoMore()
        {
            var prior = (Globals.ExitHolderControlHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast);
            try
            {
                SignedRequestCarry.AtNetworkHeight = () => true;
                SignedRequestCarry.Broadcast = _ => Task.CompletedTask;
                var (vault, lockId, burn) = await AHoldersBurn();
                VfxTx Asked(long rate) => Control(burn, BtcWithdrawals.RateAction, rate);
                int Hold(VfxTx tx) => SignedRequestCarry.Hold(new[] { new VfxBlock { Height = Tip, Transactions = new List<VfxTx> { tx } } });
                bool Stands(VfxTx tx) => BtcWithdrawals.ExitControlStands(BtcWithdrawals.ParseExitControl(tx.Data, Tip)!);
                var cancellation = Control(burn, BtcWithdrawals.CancelAction);

                Assert.Equal(1, Hold(Asked(50)));
                await Mine(Asked(40));
                Assert.Equal((false, false, false), (Stands(Asked(40)), Stands(Asked(50)), Stands(cancellation)));
                await SignedRequestCarry.OwnPassAsync();
                Assert.Single(SignedRequestCarry.Held());
                await Mine(Control(burn, BtcWithdrawals.CancelAction));
                Assert.True(Stands(cancellation));
                await SignedRequestCarry.OwnPassAsync();
                Assert.Empty(SignedRequestCarry.Held());

                var other = NewBurn();
                AttestHoldersBurn(other);
                Assert.Equal(1, Hold(Control(other, BtcWithdrawals.RateAction, 50)));
                Assert.Equal(1, Hold(Control(other, BtcWithdrawals.CancelAction)));
                await Mine(HoldersExit(other, (lockId, vault, 0.004M)));
                await Mine(Control(other, BtcWithdrawals.RateAction, 40));
                Assert.Equal((true, false), (Stands(Control(other, BtcWithdrawals.RateAction, 40)), Stands(Control(other, BtcWithdrawals.RateAction, 50))));
                await SignedRequestCarry.OwnPassAsync();
                Assert.Empty(TransactionData.GetPool().FindAll());
                Assert.Equal(2, SignedRequestCarry.Held().Count);
                Assert.Single(await SignedRequestCarry.ResubmitDueAsync());                     // the rate; the cancellation comes too late
                TransactionData.GetPool().DeleteAll();
                var late = Assert.Single(SignedRequestCarry.Held(), h => h.Reported);
                Assert.Contains("can no longer be cancelled", late.LastRefusal);
                await SignAndConfirm(Part(other, vault).Pins.Last(p => !p.Dead));
                Assert.True(Record(other).IsComplete);
                await SignedRequestCarry.ResubmitDueAsync();
                Assert.Empty(SignedRequestCarry.Held());
            }
            finally
            {
                (Globals.ExitHolderControlHeight, SignedRequestCarry.AtNetworkHeight, SignedRequestCarry.Broadcast) = prior;
                TransactionData.GetPool().DeleteAll();
            }
        }
    }
}
