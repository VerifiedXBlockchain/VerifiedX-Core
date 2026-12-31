using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A block that refunds the unpaid parts of a paying exit on many vaults (BtcWithdrawals.RefundUnpaidExitParts), tries a waiting
    /// one again or pays the shares of a paid one back reads the exit once, not again for each part, and leaves the chain exactly
    /// as it did when it read it for each. Driven through UpdateTreis.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>Sets activation heights by name, and sets them back.</summary>
        private sealed class Heights : IDisposable
        {
            private readonly List<(FieldInfo Field, object? Prior)> _prior = new();
            public Heights At(long height, params string[] names)
            {
                foreach (var name in names)
                {
                    var field = typeof(Globals).GetField(name, BindingFlags.Public | BindingFlags.Static)!;
                    _prior.Add((field, field.GetValue(null)));
                    field.SetValue(null, height);
                }
                return this;
            }
            public void Dispose()
            {
                foreach (var (field, prior) in Enumerable.Reverse(_prior)) field.SetValue(null, prior);
            }
        }

        private static readonly string[] RefundRules =
        {
            nameof(Globals.BridgeAllocationsDrawnHeight), nameof(Globals.VaultRemainderMinimumHeight), nameof(Globals.BridgeGiveBackMinimumHeight), nameof(Globals.ExitPartRefundHeight),
            nameof(Globals.ExitPartUnpaidRefundHeight), nameof(Globals.BridgeVoidKeepsLocksHeight), nameof(Globals.ExitPartTakeoverHeight),
        };

        /// <summary>A vault as the chain watches it, its key and one lock on it written straight into the stores.</summary>
        private (string Vault, string LockId) WatchedVaultWithALock(decimal locked = 0.0006M)
        {
            var (vault, id) = (Guid.NewGuid().ToString("N") + ":1", Guid.NewGuid().ToString("N"));
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = "5120" + Hash64(), SmartContractUID = vault, KeyUID = vault, DepositAddress = NewTaprootAddress(), CreatedAtVfxHeight = 1, Holders = Signers.Select(x => x.Address).ToList(), MinSigners = 3 });
            Assert.True(VBTCBridgeLockState.TryInsertFromLockTx(new VfxTx { FromAddress = "xHolder", Hash = Hash64() }, vault, id, locked, (long)(locked * 100_000_000M), "0xa"));
            return (vault, id);
        }

        /// <summary>An exit of 0.0003 from each lock, mined, naming the address that burned.</summary>
        private async Task<string> AnExitOn(IEnumerable<(string Vault, string LockId)> vaults)
        {
            var burn = NewBurn();
            var exit = Exit(burn, BtcDest, vaults.Select(v => (v.LockId, v.Vault, 0.0003M)).ToArray());
            var (ok, why) = await Verify(exit, Tip + 1);
            Assert.True(ok, why);
            await Apply(Tip + 1, exit);
            var record = Record(burn);
            record.BaseBurner = Burner;
            VBTCBridgeBtcExitState.Update(record);
            return burn;
        }

        /// <summary>The heights of the block's budget: none; as counted in coins read; as counted in all the work of a try.</summary>
        private static Heights BudgetOf(Heights heights, string budget) => budget switch
        {
            "none" => heights.At(long.MaxValue, nameof(Globals.VaultPinBudgetHeight), nameof(Globals.CoinsInValueOrderHeight), nameof(Globals.DepthAtCreditHeight)),
            "waits" => heights.At(1, nameof(Globals.VaultPinBudgetHeight), nameof(Globals.DepthAtCreditHeight), nameof(Globals.CoinsInValueOrderHeight), nameof(Globals.CoinWaitsCountedHeight)),
            "coins" => heights.At(1, nameof(Globals.VaultPinBudgetHeight), nameof(Globals.DepthAtCreditHeight)).At(long.MaxValue, nameof(Globals.CoinsInValueOrderHeight)),
            _ => heights.At(1, nameof(Globals.VaultPinBudgetHeight), nameof(Globals.DepthAtCreditHeight), nameof(Globals.CoinsInValueOrderHeight)),
        };

        /// <summary>The validators' report of a Bitcoin block, for the next block.</summary>
        private VfxTx ReportOf(long bitcoinHeight)
        {
            _btc.MineEmpty(BtcAttestRules.Depth);
            var headers = _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, bitcoinHeight + BtcAttestRules.Depth);
            return Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(bitcoinHeight), bitcoinHeight, headers, BtcAttestRules.EpochOf(Tip + 1))));
        }

        /// <summary>
        /// The reads of an exit on 40 vaults next to those of one on 10: about four times as many (39 parts with something to do
        /// instead of 9), not sixteen, of every collection.
        /// </summary>
        private static void AssertFourTimesNotSixteen(List<BridgeStoreReads.Read> few, List<BridgeStoreReads.Read> many)
        {
            var told = string.Join(Environment.NewLine, new[] { few, many }.Select(reads => string.Join(", ",
                reads.GroupBy(r => r.Collection).OrderByDescending(g => g.Sum(r => r.Records)).Select(g => $"{g.Key} {g.Sum(r => r.Records)} in {g.Count()}"))));
            Assert.True(few.Count >= 20, told); // they are counted
            foreach (var of in many.GroupBy(r => r.Collection))
            {
                var before = few.Where(r => r.Collection == of.Key).ToList();
                Assert.True(of.Count() <= 5 * before.Count + 8 && of.Sum(r => r.Records) <= 5 * before.Sum(r => r.Records) + 8, $"{of.Key}:{Environment.NewLine}{told}");
            }
        }

        private static async Task<List<BridgeStoreReads.Read>> ReadsOf(BridgeStoreReads bridge, BridgeStoreReads attested, Func<Task> block)
        {
            List<BridgeStoreReads.Read> ofBridge = new(), ofAttested = new();
            ofBridge = await bridge.DuringAsync(async () => ofAttested = await attested.DuringAsync(block));
            return ofBridge.Concat(ofAttested).ToList();
        }

        private static void Paid(VaultWithdrawalRow part)
        {
            (part.State, part.SettledTxid) = (VaultWithdrawalState.Settled, Hash64());
            BtcAttestStore.SaveWithdrawal(part);
        }

        /// <summary>
        /// One part of an exit is paid and its other vaults hold nothing: all their parts are refunded in one block, which also
        /// tried them again before it. Its parts, its locks and its vaults' scripts, and what trying it reads, are read once for
        /// the exit, under each kind of budget.
        /// </summary>
        [Theory]
        [InlineData("none")]
        [InlineData("coins")]
        [InlineData("work")]
        public async Task ABlockThatRefundsManyPartsOfAnExit_ReadsTheExitOnce_NotAgainForEachPart(string budget)
        {
            using var heights = BudgetOf(new Heights().At(1, RefundRules), budget);
            await Start();
            GiveBackLocksOracle.Stop(); // it reads the stores itself
            var bridge = BridgeStoreReads.Open();
            var attested = BridgeStoreReads.OpenAttestation();

            async Task<List<BridgeStoreReads.Read>> Refunding(int count)
            {
                var vaults = Enumerable.Range(0, count).Select(_ => WatchedVaultWithALock()).ToList();
                var burn = await AnExitOn(vaults);
                Paid(Part(burn, vaults[0].Vault));
                await AdvanceTo(Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS);
                await AdvanceTo(Looks(Tip + 1) - 1);
                Assert.Equal(0, vaults.Count(v => Part(burn, v.Vault).ExitRefundedAtVfxHeight > 0));
                var reads = await ReadsOf(bridge, attested, () => Apply(Tip + 1));
                Assert.All(vaults.Skip(1), v =>
                {
                    Assert.Equal((VaultWithdrawalState.Void, Tip), (Part(burn, v.Vault).State, Part(burn, v.Vault).ExitRefundedAtVfxHeight));
                    Assert.Equal(0, VBTCBridgeLockState.GetByLockId(v.LockId)!.UnlockedAmountSats);
                    Assert.Equal(30_000, VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(burn, v.Vault))!.AmountSats);
                });
                Assert.Equal((true, Part(burn, vaults[0].Vault).SettledTxid), (Record(burn).IsComplete, Record(burn).BtcTxHash));
                return reads;
            }

            await Refunding(10); // what a chain does once
            AssertFourTimesNotSixteen(await Refunding(10), await Refunding(40));
        }

        /// <summary>
        /// An exit's vaults hold only coins of their own payments, too small to pay its parts. The block that refunds the parts reads how long those
        /// coins wait once for each vault, and counts that once: whether it tries the exit again for each part, or counts for the next part what
        /// the last try counted. The block's budget is spent before, so the refunds' own pass is the first to read it.
        /// </summary>
        [Fact]
        public async Task TheBlockThatRefundsAnExitsParts_CountsOnceHowLongTheirVaultsCoinsWait()
        {
            using var heights = BudgetOf(new Heights().At(1, RefundRules), "waits");
            const int unpaid = 5, spent = 50;
            try
            {
                await Start();
                var vaults = Enumerable.Range(0, 1 + unpaid).Select(_ => WatchedVaultWithALock()).ToList();
                foreach (var (vault, _) in vaults) BtcAttest19_EscapeTests.SeedChange(vault, payments: 1, spent, made: 2, sats: 1_000);
                var burn = await AnExitOn(vaults);                                                             // each part is tried, and says why it waits
                Paid(Part(burn, vaults[0].Vault));
                await AdvanceTo(Looks(Tip + 1 + VBTCWithdrawalRequest.EXPIRY_BLOCKS) - 1);

                async Task<(long Counted, long Read)> Refunding(bool forEachPart)
                {
                    (BtcWithdrawals.ReadExitForEachPartForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (forEachPart, BtcWithdrawals.PinCoinReadBudget);
                    await ApplyUnrecorded(Tip + 1);
                    Assert.All(vaults.Skip(1), v => Assert.Equal(VaultWithdrawalState.Void, Part(burn, v.Vault).State));
                    return (BtcWithdrawals.PinBudgetUsedForTests - BtcWithdrawals.PinCoinReadBudget, BtcWithdrawals.CoinWaitsReadForTests);
                }
                var (each, once) = (await OnACopy(() => Refunding(true)), await OnACopy(() => Refunding(false)));
                Assert.Equal(each, once);
                Assert.Equal(unpaid * (1 + spent), once.Read);
                Assert.True(once.Counted > once.Read, $"{once}");
            }
            finally { (BtcWithdrawals.ReadExitForEachPartForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (false, null); }
        }

        /// <summary>
        /// A Bitcoin transaction sends every vault of a waiting exit a coin that cannot pay its part: each of them is tried again,
        /// and so the exit, once for all of them. The exit then waits as it did, with nothing fixed.
        /// </summary>
        [Theory]
        [InlineData("none")]
        [InlineData("coins")]
        [InlineData("work")]
        public async Task CoinsForEveryVaultOfAWaitingExit_HaveItTriedOnce_NotAgainForEachVault(string budget)
        {
            using var heights = BudgetOf(new Heights().At(1, RefundRules), budget);
            await Start();
            GiveBackLocksOracle.Stop(); // it reads the stores itself
            var bridge = BridgeStoreReads.Open();
            var attested = BridgeStoreReads.OpenAttestation();

            async Task<List<BridgeStoreReads.Read>> Trying(int count)
            {
                var vaults = Enumerable.Range(0, count).Select(_ => WatchedVaultWithALock()).ToList();
                var burn = await AnExitOn(vaults);
                var report = ReportOf(_btc.Mine(Pay(null, vaults.Select(v => (NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(v.Vault)!.ScriptHex), 1_000L)).ToArray())));
                if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1); // not in a block that tries every exit
                var reads = await ReadsOf(bridge, attested, () => Apply(Tip + 1, report));
                Assert.All(vaults, v =>
                {
                    Assert.Equal((VaultWithdrawalState.Waiting, 0), (Part(burn, v.Vault).State, Part(burn, v.Vault).Pins.Count));
                    Assert.Equal(1_000, Assert.Single(BtcAttestStore.CoinsOf(v.Vault)).ValueSats);
                });
                return reads;
            }

            await Trying(10); // what a chain does once
            AssertFourTimesNotSixteen(await Trying(10), await Trying(40));
        }

        /// <summary>
        /// An exit waits on two vaults, and only the first has a coin that can pay its part. Between the exit's turn at the first
        /// vault and its turn at the second, a withdrawal behind it takes that coin: the exit is tried again at the second, so its
        /// first part waits for a coin of its own vault now, not for the other vault, and the block counts the coins it then read.
        /// </summary>
        [Theory]
        [InlineData("none")]
        [InlineData("coins")]
        public async Task AnExitTriedInVain_IsTriedAgain_OnceAWithdrawalHasTakenACoinItCountedOn(string budget)
        {
            using var heights = BudgetOf(new Heights().At(1, RefundRules), budget);
            await Start();
            var vaults = new[] { WatchedVaultWithALock(), WatchedVaultWithALock() }.OrderBy(v => v.Vault, StringComparer.Ordinal).ToList(); // the order a report has them in
            var burn = await AnExitOn(vaults);
            NBitcoin.Script Of(int i) => NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(vaults[i].Vault)!.ScriptHex);
            BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = Hash64() + ":0", SmartContractUID = vaults[0].Vault, FreeOf = vaults[0].Vault, ValueSats = 60_000, Status = VaultCoinStatus.Unspent, ScriptHex = Of(0).ToHex(), CreatedInHeight = 1, CreditedAtVfxHeight = 1 }, null);
            var behind = new VaultWithdrawalRow
            {
                Ref = BtcWithdrawals.RefOf(Hash64(), vaults[0].Vault), SmartContractUID = vaults[0].Vault, RequestHash = Hash64(), Requester = _holder.Address, AmountSats = 40_000, FeeRate = 5,
                RequestVfxHeight = Tip, State = VaultWithdrawalState.Waiting, DestinationScriptHex = Elsewhere().ToHex(),
            };
            BtcAttestStore.SaveWithdrawal(behind);
            var report = ReportOf(_btc.Mine(Pay(null, (Of(0), 1_000), (Of(1), 1_000))));
            Assert.NotEqual(0, (Tip + 1) % BtcAttestRules.TakeRetryBlocks);

            async Task<List<string>> TheBlock(bool forEachPart)
            {
                BtcWithdrawals.ReadExitForEachPartForTests = forEachPart;
                try { await ApplyUnrecorded(Tip + 1, report); }
                finally { BtcWithdrawals.ReadExitForEachPartForTests = false; }
                Assert.Equal(VaultWithdrawalState.Pinned, BtcAttestStore.Withdrawal(behind.Ref)!.State);
                Assert.All(vaults, v => Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, v.Vault).State));
                Assert.DoesNotContain("other vaults", Part(burn, vaults[0].Vault).WaitingReason);
                return AllRowsOfState().Prepend($"counted {BtcWithdrawals.PinBudgetUsedForTests}").ToList();
            }
            Assert.Equal(await OnACopy(() => TheBlock(true)), await OnACopy(() => TheBlock(false)));
        }

        /// <summary>
        /// An exit waits on two vaults. At the second its part comes between two withdrawals no coin can pay, and the exit, tried in vain
        /// at the first, is not tried again there: the block still counts that vault's coins for the withdrawal before the part and once
        /// more for the one behind it, as it did when the exit was tried there.
        /// </summary>
        [Fact]
        public async Task AnExitNotTriedAgain_HasTheCoinsOfItsVaultCountedAgain_ForTheWithdrawalBehindIt()
        {
            using var heights = BudgetOf(new Heights().At(1, RefundRules), "coins");
            await Start();
            var vaults = new[] { WatchedVaultWithALock(), WatchedVaultWithALock() }.OrderBy(v => v.Vault, StringComparer.Ordinal).ToList(); // the order a report has them in
            var burn = await AnExitOn(vaults);
            var (second, rate) = (vaults[1].Vault, Part(burn, vaults[1].Vault).FeeRate);
            var script = BtcAttestStore.ScriptRowForVault(second)!.ScriptHex;
            BtcAttest19_EscapeTests.SeedCoins(second, script, 7, _ => 1_000);
            foreach (var feeRate in new[] { rate + 1, rate - 1 }) // before the part, and behind it
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = BtcWithdrawals.RefOf(Hash64(), second), SmartContractUID = second, RequestHash = Hash64(), Requester = _holder.Address, AmountSats = 40_000, FeeRate = feeRate,
                    RequestVfxHeight = Tip, State = VaultWithdrawalState.Waiting, DestinationScriptHex = Elsewhere().ToHex(),
                });
            var report = ReportOf(_btc.Mine(Pay(null, vaults.Select(v => (NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(v.Vault)!.ScriptHex), 1_000L)).ToArray())));
            Assert.NotEqual(0, (Tip + 1) % BtcAttestRules.TakeRetryBlocks);

            async Task<List<string>> TheBlock(bool forEachPart)
            {
                BtcWithdrawals.ReadExitForEachPartForTests = forEachPart;
                try { await ApplyUnrecorded(Tip + 1, report); }
                finally { BtcWithdrawals.ReadExitForEachPartForTests = false; }
                return AllRowsOfState().Prepend($"counted {BtcWithdrawals.PinBudgetUsedForTests}").ToList();
            }
            Assert.Equal(await OnACopy(() => TheBlock(true)), await OnACopy(() => TheBlock(false)));
        }

        /// <summary>Two exits drew on the same vaults, each on locks of its own, and their shares are paid back at one look: each on its own locks.</summary>
        [Fact]
        public async Task SharesOfTwoExitsPaidBackAtOneLook_GoToTheLocksEachOfThemDrew()
        {
            using var heights = BudgetOf(new Heights().At(1, RefundRules).At(1, nameof(Globals.VaultShortfallSharedFromStartHeight), nameof(Globals.ExitShareGivenBackHeight)), "coins");
            await Start();
            var contracts = new[] { await CreateVault(Tip + 1), await CreateVault(Tip + 1) };
            await Report(_btc.Mine(Pay(null, contracts.Select(c => (c.Script, 1_000_000L)).ToArray())));

            var exits = new List<(string Burn, List<(string Vault, string LockId)> Vaults, long Share)>();
            foreach (var share in new[] { 10_000L, 4_000L })
            {
                var vaults = contracts.Select(c => (Vault: c.Uid, LockId: Guid.NewGuid().ToString("N"))).ToList();
                foreach (var (vault, id) in vaults) Assert.True(VBTCBridgeLockState.TryInsertFromLockTx(new VfxTx { FromAddress = "xHolder", Hash = Hash64() }, vault, id, 0.0006M, 60_000, "0xa"));
                var burn = await AnExitOn(vaults);
                foreach (var (vault, _) in vaults)
                {
                    var part = Part(burn, vault);
                    (part.State, part.SettledTxid) = (VaultWithdrawalState.Settled, Hash64());
                    (part.ShareReturnSats, part.ShareReturnDueBitcoinHeight) = (share, 1);
                    BtcAttestStore.SaveWithdrawal(part);
                    BtcAttestStore.AddShareOwed(vault, share);
                }
                exits.Add((burn, vaults, share));
            }
            await AdvanceTo(Looks(Tip + 1));

            Assert.All(exits.SelectMany(e => e.Vaults.Select(v => (e.Burn, v.Vault, v.LockId, e.Share))), x =>
            {
                Assert.Equal(Tip, Part(x.Burn, x.Vault).ShareReturnedAtVfxHeight);
                Assert.Equal(x.LockId, Assert.Single(Part(x.Burn, x.Vault).ShareGivenBackOnLocks!).LockId);
                Assert.Equal(30_000 - x.Share, VBTCBridgeLockState.GetByLockId(x.LockId)!.UnlockedAmountSats);
            });
        }

        /// <summary>
        /// Every vault of a paid exit holds more than it owes and pays the exit's share back in the same block: each lock the exit
        /// drew is looked up a fixed number of times, not again for each part, and what is paid back is the same as when it was.
        /// </summary>
        [Fact]
        public async Task SharesOfAnExitPaidBackOnManyVaults_LookEachOfItsLocksUp_NotAgainForEachPart()
        {
            using var heights = BudgetOf(new Heights().At(1, RefundRules).At(1, nameof(Globals.VaultShortfallSharedFromStartHeight), nameof(Globals.ExitShareGivenBackHeight)), "coins");
            await Start();
            GiveBackLocksOracle.Stop(); // it reads the stores itself

            async Task<(string Burn, List<(string Vault, string LockId)> Vaults)> ShareOwedOn(int count)
            {
                var contracts = new List<(string Uid, string Address, NBitcoin.Script Script)>();
                for (var i = 0; i < count; i++) contracts.Add(await CreateVault(Tip + 1));
                await Report(_btc.Mine(Pay(null, contracts.Select(c => (c.Script, 1_000_000L)).ToArray())));
                var vaults = contracts.Select(c => (Vault: c.Uid, LockId: Guid.NewGuid().ToString("N"))).ToList();
                foreach (var (vault, id) in vaults) Assert.True(VBTCBridgeLockState.TryInsertFromLockTx(new VfxTx { FromAddress = "xHolder", Hash = Hash64() }, vault, id, 0.0006M, 60_000, "0xa"));
                var burn = await AnExitOn(vaults);
                foreach (var (vault, _) in vaults)
                {
                    var part = Part(burn, vault);
                    (part.State, part.SettledTxid) = (VaultWithdrawalState.Settled, Hash64());
                    (part.ShareReturnSats, part.ShareReturnDueBitcoinHeight) = (10_000, 1);
                    BtcAttestStore.SaveWithdrawal(part);
                    BtcAttestStore.AddShareOwed(vault, 10_000);
                }
                await AdvanceTo(Looks(Tip + 1) - 1);
                return (burn, vaults);
            }
            void PaidBack((string Burn, List<(string Vault, string LockId)> Vaults) exit) => Assert.All(exit.Vaults, v =>
            {
                Assert.Equal((Tip, 10_000), (Part(exit.Burn, v.Vault).ShareReturnedAtVfxHeight, BtcWithdrawals.ShareGivenBackSats(Part(exit.Burn, v.Vault))));
                Assert.Equal(20_000, VBTCBridgeLockState.GetByLockId(v.LockId)!.UnlockedAmountSats);
                Assert.Equal(10_000, VBTCBridgeRefundState.Get(BtcWithdrawals.ShareRefundId(exit.Burn, v.Vault))!.AmountSats);
            });

            var small = await ShareOwedOn(8);
            async Task<List<string>> TheBlock(bool forEachPart)
            {
                BtcWithdrawals.ReadExitForEachPartForTests = forEachPart;
                try { await ApplyUnrecorded(Tip + 1); }
                finally { BtcWithdrawals.ReadExitForEachPartForTests = false; }
                PaidBack(small);
                return AllRowsOfState();
            }
            Assert.Equal(await OnACopy(() => TheBlock(true)), await OnACopy(() => TheBlock(false)));

            var bridge = BridgeStoreReads.Open();
            async Task<int> LockLookUps((string Burn, List<(string Vault, string LockId)> Vaults) exit)
            {
                var read = await bridge.DuringAsync(() => Apply(Tip + 1));
                PaidBack(exit);
                return read.Count(r => r.Collection == VBTCBridgeLockState.CollectionName);
            }
            var (few, many) = (await LockLookUps(small), await LockLookUps(await ShareOwedOn(32)));
            Assert.True(few >= 8 && many <= 4 * few + 8, $"8 vaults: {few}, 32 vaults: {many}");
        }

        /// <summary>A block applied without the list of applied blocks knowing it: on a copy of the stores.</summary>
        private static async Task ApplyUnrecorded(long height, params VfxTx[] txs)
        {
            var block = new VfxBlock { Height = height, Hash = $"b{height}", StateRoot = "root" + height, Timestamp = 1_800_000_000 + height, Transactions = txs.ToList() };
            Assert.True(await StateData.UpdateTreis(block));
            Globals.LastBlock = block;
        }

        /// <summary>
        /// An exit that fails takes the parts with it that were waiting to be fixed again: each lock it drew is looked up a fixed
        /// number of times, not again for every one of those parts.
        /// </summary>
        [Fact]
        public async Task AnExitThatFailsWithPartsVoidedEarlier_LooksEachOfItsLocksUp_NotAgainForEveryPart()
        {
            using var heights = new Heights().At(1, nameof(Globals.BridgeAllocationsDrawnHeight), nameof(Globals.VaultRemainderMinimumHeight), nameof(Globals.BridgeGiveBackMinimumHeight), nameof(Globals.BridgeVoidKeepsLocksHeight))
                .At(long.MaxValue, nameof(Globals.ExitPartTakeoverHeight));
            await Start();
            GiveBackLocksOracle.Stop(); // it reads the stores itself
            var bridge = BridgeStoreReads.Open();

            async Task<int> LockLookUps(int count)
            {
                var paying = await CreateVault(Tip + 1);
                var deposit = await Deposit(paying.Script, 60_000);
                var vaults = Enumerable.Range(1, count - 1).Select(_ => WatchedVaultWithALock()).Append((Vault: paying.Uid, LockId: Guid.NewGuid().ToString("N"))).ToList();
                Assert.True(VBTCBridgeLockState.TryInsertFromLockTx(new VfxTx { FromAddress = "xHolder", Hash = Hash64() }, paying.Uid, vaults[^1].LockId, 0.0006M, 60_000, "0xa"));
                var burn = await AnExitOn(vaults);
                // One part fixed on its vault's coin, the others' transactions voided earlier.
                foreach (var (vault, _) in vaults)
                {
                    var part = Part(burn, vault);
                    var coin = vault == paying.Uid ? Outpoint(deposit, 0) : Hash64() + ":0";
                    part.Pins.Add(new VaultPin { Txid = Hash64(), TxHex = "00", Inputs = new List<string> { coin }, DestinationSats = 28_000, FeeSats = 2_000, FeeRate = 10, PinnedAtVfxHeight = Tip, Dead = vault != paying.Uid });
                    if (vault == paying.Uid)
                    {
                        part.State = VaultWithdrawalState.Pinned;
                        var held = BtcAttestStore.Coin(coin)!;
                        (held.Status, held.PinnedToRef) = (VaultCoinStatus.Pinned, part.Ref);
                        BtcAttestStore.SaveCoin(held, BtcAttestStore.Coin(coin));
                    }
                    BtcAttestStore.SaveWithdrawal(part);
                }
                var read = await bridge.DuringAsync(() => Report(_btc.Mine(Pay(new[] { new NBitcoin.OutPoint(deposit, 0) }, (Elsewhere(), 59_000)))));
                Assert.StartsWith("FAILED:void@", Record(burn).BtcTxHash);
                Assert.All(vaults, v =>
                {
                    Assert.Equal(VaultWithdrawalState.Void, Part(burn, v.Vault).State);
                    Assert.Equal(0, VBTCBridgeLockState.GetByLockId(v.LockId)!.UnlockedAmountSats);
                });
                return read.Count(r => r.Collection == VBTCBridgeLockState.CollectionName);
            }
            var (few, many) = (await LockLookUps(8), await LockLookUps(32));
            Assert.True(few >= 8 && many <= 4 * few + 8, $"8 vaults: {few}, 32 vaults: {many}");
        }

        /// <summary>Everything the stores of the chain's state hold, a line a row, less the clock time a burn was marked consumed at.</summary>
        private static List<string> AllRowsOfState() =>
            new[] { DbContext.DB_BtcAttest, DbContext.DB_VBTCWithdrawalRequests, DbContext.DB_AccountStateTrei, DbContext.DB_SmartContractStateTrei }.SelectMany((db, i) =>
                db.GetCollectionNames().Where(name => name != KeptFixedRows.Marks).OrderBy(name => name, StringComparer.Ordinal).SelectMany(name =>
                    db.GetCollection(name).FindAll().ToList().Select(row => { if (name == VBTCBridgeConsumedBurn.CollectionName) row.Remove("Timestamp"); return $"{i} {name}: {AttestStateComparison.Serialize(name, row)}"; }).OrderBy(row => row, StringComparer.Ordinal))).ToList();

        /// <summary>Runs <paramref name="blocks"/> on a copy of the stores as they are, as a node started on them would, and comes back to them.</summary>
        private static async Task<T> OnACopy<T>(Func<Task<T>> blocks)
        {
            DbContext.CloseDB();
            var (home, tip) = (Globals.CustomPath, Globals.LastBlock);
            var copy = Path.Combine(Path.GetTempPath(), $"btcattest_copy_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            foreach (var file in Directory.GetFiles(home, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(copy, Path.GetRelativePath(home, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to);
            }
            try
            {
                Globals.CustomPath = copy;
                DbContext.Initialize();
                return await blocks();
            }
            finally
            {
                DbContext.CloseDB();
                (Globals.CustomPath, Globals.LastBlock) = (home, tip);
                DbContext.Initialize();
                Directory.Delete(copy, recursive: true);
            }
        }

        /// <summary>
        /// The same blocks applied twice to the same chain, once reading and trying an exit again for each of its parts and once
        /// reading it once: every row of the state and what the block's budget counted are the same after each block. Exits that
        /// share vaults, with parts paid, fixed, never payable, voided and waiting again, or never fixed; vaults with coins that
        /// can pay, a payment nobody had claimed, or a shortfall; withdrawals waiting on the same vaults, before and behind the
        /// parts; a budget that runs out among the refunds; and in the first of the blocks a Bitcoin report that gives many of the
        /// vaults coins and voids fixed parts, and requests that have what is left of the budget.
        /// </summary>
        [Theory]
        [InlineData(1, "none", null)]
        [InlineData(2, "none", null)]
        [InlineData(3, "work", null)]
        [InlineData(4, "work", 700)]
        [InlineData(5, "work", 260)]
        [InlineData(6, "work", 90)]
        [InlineData(7, "coins", null)]
        [InlineData(8, "coins", 60)]
        [InlineData(9, "coins", 15)]
        [InlineData(10, "waits", null)]
        [InlineData(11, "waits", 700)]
        [InlineData(12, "waits", 260)]
        public async Task PartsRefundedByReadingTheirExitOnce_LeaveTheStateThatReadingItForEachDid(int seed, string kind, int? budget)
        {
            var random = new Random(seed);
            var priorBudget = BtcWithdrawals.PinCoinReadBudgetForTests;
            using var heights = BudgetOf(new Heights().At(1, RefundRules).At(1, nameof(Globals.VreeActivationHeight), nameof(Globals.WithdrawalOwnScriptAttributionHeight), nameof(Globals.VaultShortfallSharedFromStartHeight)), kind);
            if (seed == 2) heights.At(long.MaxValue, nameof(Globals.BridgeVoidKeepsLocksHeight), nameof(Globals.BridgeGiveBackMinimumHeight));
            try
            {
                BtcAttestRules.ExitReopenBurialBlocksOverride = 1;
                BtcAttestRules.ExitPartRefundBlocksOverride = 1;
                await Start();
                // Vaults with a contract: two whose holders are owed more than they hold, one that pays the requests.
                var contracts = new List<(string Uid, string Address, NBitcoin.Script Script)>();
                for (var i = 0; i < 3; i++)
                {
                    var vault = await CreateVault(Tip + 1);
                    var deposit = await Deposit(vault.Script, 1_000_000);
                    contracts.Add(vault);
                    if (i == 2) continue;
                    await Mine(Transfer(vault.Uid, 0.009M));
                    await Report(_btc.Mine(Pay(new[] { new NBitcoin.OutPoint(deposit, 0) }, (Elsewhere(), 999_000))));
                }
                var pool = Enumerable.Range(0, 14).Select(_ => WatchedVaultWithALock(0.01M)).ToList();
                foreach (var (uid, _, _) in contracts.Take(2))
                {
                    pool.Add((uid, Guid.NewGuid().ToString("N")));
                    Assert.True(VBTCBridgeLockState.TryInsertFromLockTx(new VfxTx { FromAddress = "xHolder", Hash = Hash64() }, uid, pool[^1].LockId, 0.01M, 1_000_000, "0xa"));
                }

                var exits = new List<(string Burn, List<string> Vaults)>();
                for (var e = 0; e < 5; e++)
                {
                    var on = pool.OrderBy(_ => random.Next()).Take(5 + random.Next(8)).ToList();
                    exits.Add((await AnExitOn(on), on.Select(v => v.Vault).ToList()));
                }
                Assert.True(BtcCanonicalWithdrawal.TryDestinationScript(BtcDest, out var destination));
                var through = BtcAttestStore.GetMeta()!.EventsThroughHeight;
                var held = new List<string>();
                foreach (var (burn, vaults) in exits)
                {
                    if (burn != exits[^1].Burn) Paid(Part(burn, vaults[0])); // the last exit is not paying
                    foreach (var vault in vaults.Skip(1))
                    {
                        var part = Part(burn, vault);
                        var own = BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex;
                        VaultPin Transaction(bool dead) => new() { Txid = Hash64(), TxHex = "00", Inputs = new List<string> { Hash64() + ":0" }, DestinationSats = 28_000, FeeSats = 2_000, FeeRate = 10, PinnedAtVfxHeight = Tip, Dead = dead };
                        switch (random.Next(10))
                        {
                            case 0: Paid(part); break;
                            case 1:
                                part.State = VaultWithdrawalState.Pinned;
                                part.Pins.Add(Transaction(dead: false));
                                held.Add(part.Pins[^1].Inputs[0]);
                                BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = held[^1], SmartContractUID = vault, ValueSats = 30_000, Status = VaultCoinStatus.Pinned, PinnedToRef = part.Ref, ScriptHex = own, CreatedInHeight = 1, CreditedAtVfxHeight = 1 }, null);
                                break;
                            case 2: (part.State, part.DestinationScriptHex, part.ClosedAtVfxHeight) = (VaultWithdrawalState.Void, own, Tip); break;
                            case 3: part.DestinationScriptHex = own; break;                                                // waits, and can never be fixed
                            case 4: case 5: part.Pins.Add(Transaction(dead: true)); part.ReopenedAtBitcoinHeight = through - 5; break;
                        }
                        BtcAttestStore.SaveWithdrawal(part);
                    }
                }
                var look = Looks(Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                await AdvanceTo(look - 1);
                // Come since the last look: coins for some vaults, some too few to pay, and payments nothing had claimed.
                foreach (var (vault, _) in pool.Take(14).Where(_ => random.Next(3) == 0))
                    if (kind != "waits") BtcAttest19_EscapeTests.SeedCoins(vault, BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex, 1 + random.Next(3), _ => random.Next(2) == 0 ? 45_000 : 9_000);
                    else BtcAttest19_EscapeTests.SeedChange(vault, payments: 1, spent: 20 + random.Next(30), made: 1 + random.Next(3), sats: random.Next(3) == 0 ? 45_000 : 9_000); // whose wait takes reading
                foreach (var (vault, _) in pool.Take(14).Where(_ => random.Next(5) == 0))
                    BtcAttestStore.SavePayment(new VaultPaymentRow
                    {
                        Txid = Hash64(), SmartContractUID = vault, TxHex = "00", Inputs = new List<string> { Hash64() + ":0" }, InputSats = 30_000,
                        Outputs = new List<BtcTxOutput> { new() { ScriptHex = destination, Sats = 28_460 } }, BitcoinHeight = through, SeenAtVfxHeight = Tip,
                    });
                // Withdrawals that wait on the exits' vaults, tried before or after the parts there by their fee rate.
                foreach (var (vault, _) in pool.Where(_ => random.Next(3) > 0))
                {
                    var (hash, sats) = (Hash64(), 20_000 + 1_000 * random.Next(10));
                    BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                    {
                        Ref = BtcWithdrawals.RefOf(hash, vault), SmartContractUID = vault, RequestHash = hash, Requester = _holder.Address, AmountSats = sats, FeeRate = new[] { 5, 10, 20 }[random.Next(3)],
                        RequestVfxHeight = Tip - random.Next(3), State = VaultWithdrawalState.Waiting, DestinationScriptHex = destination, WaitingReason = "no coins",
                    });
                }
                var requests = Enumerable.Range(0, 3).Select(_ => Request(contracts[2].Uid, 0.0005M)).ToArray();
                // A Bitcoin block: coins for many of the vaults, few of which can pay a part, and half of the held coins spent elsewhere.
                var spends = held.Where((_, n) => n % 2 == 0).Select(o => new NBitcoin.OutPoint(new NBitcoin.uint256(o.Split(':')[0]), 0)).ToArray();
                var paidTo = pool.Where(_ => random.Next(3) > 0).Select(v => (NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(v.Vault)!.ScriptHex), random.Next(4) == 0 ? 40_000L : 2_000L)).ToArray();
                var report = ReportOf(_btc.Mine(spends.Select(o => Pay(new[] { o }, (Elsewhere(), 29_000))).Append(Pay(null, paidTo)).ToArray()));
                BtcWithdrawals.PinCoinReadBudgetForTests = budget;

                async Task<List<List<string>>> ThreeLooks(bool forEachPart)
                {
                    BtcWithdrawals.ReadExitForEachPartForTests = forEachPart;
                    var after = new List<List<string>>();
                    foreach (var height in new[] { look, look + BtcAttestRules.TakeRetryBlocks, look + 2 * BtcAttestRules.TakeRetryBlocks })
                    {
                        await ApplyUnrecorded(height, height == look ? requests.Append(report).ToArray() : Array.Empty<VfxTx>());
                        after.Add(AllRowsOfState().Prepend($"counted {BtcWithdrawals.PinBudgetUsedForTests}, {BtcWithdrawals.HeldRowsUsedForTests}").ToList());
                    }
                    return after;
                }
                var (each, once) = (await OnACopy(() => ThreeLooks(true)), await OnACopy(() => ThreeLooks(false)));
                for (var i = 0; i < each.Count; i++)
                {
                    var differ = each[i].Except(once[i]).Take(5).Select(r => "for each: " + r).Concat(once[i].Except(each[i]).Take(5).Select(r => "once: " + r)).ToList();
                    Assert.True(differ.Count == 0 && each[i].Count == once[i].Count, $"look {i + 1}:{Environment.NewLine}{string.Join(Environment.NewLine, differ)}");
                }

                // What the looks did, so that the comparison is of something.
                var before = exits.SelectMany(x => x.Vaults.Select(v => Part(x.Burn, v))).ToDictionary(p => p.Ref, p => p.State);
                var refundedAt = await OnACopy(async () =>
                {
                    var rows = new List<string>();
                    await ThreeLooks(false);
                    foreach (var part in exits.SelectMany(x => x.Vaults.Select(v => Part(x.Burn, v))))
                        rows.Add(part.ExitRefundedAtVfxHeight > 0 ? $"refunded {part.ExitRefundedAtVfxHeight}" : before[part.Ref] == part.State ? "as it was" : part.State.ToString());
                    return rows;
                });
                var refunded = refundedAt.Count(r => r.StartsWith("refunded", StringComparison.Ordinal));
                Assert.True(budget == null ? refunded >= 4 : refundedAt.Any(r => r != "as it was"), string.Join(", ", refundedAt)); // a small budget may go to parts it can fix
            }
            finally
            {
                BtcWithdrawals.ReadExitForEachPartForTests = false;
                BtcWithdrawals.PinCoinReadBudgetForTests = priorBudget;
                BtcAttestRules.ExitReopenBurialBlocksOverride = null;
                BtcAttestRules.ExitPartRefundBlocksOverride = null;
            }
        }
    }
}
