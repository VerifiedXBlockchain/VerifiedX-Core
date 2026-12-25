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
    /// A block that refunds the unpaid parts of a paying exit on many vaults (BtcWithdrawals.RefundUnpaidExitParts) reads the exit
    /// once, not again for each part, and leaves the chain exactly as it did when it read it for each. Driven through UpdateTreis.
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

        private static void Paid(VaultWithdrawalRow part)
        {
            (part.State, part.SettledTxid) = (VaultWithdrawalState.Settled, Hash64());
            BtcAttestStore.SaveWithdrawal(part);
        }

        /// <summary>
        /// One part of an exit is paid and its other vaults hold nothing: all their parts are refunded in one block. An exit on
        /// four times the vaults takes about four times the reads (39 parts refunded instead of 9), not sixteen: its parts, its
        /// locks and its vaults' scripts, and what trying it once more reads. Under the rules with no budget for exits, and with one.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABlockThatRefundsManyPartsOfAnExit_ReadsTheExitOnce_NotAgainForEachPart(bool budgeted)
        {
            using var heights = new Heights().At(1, RefundRules);
            if (budgeted) heights.At(1, nameof(Globals.CoinsInValueOrderHeight), nameof(Globals.VaultPinBudgetHeight), nameof(Globals.DepthAtCreditHeight));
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
                List<BridgeStoreReads.Read> ofBridge = new(), ofAttested = new();
                ofBridge = await bridge.DuringAsync(async () => ofAttested = await attested.DuringAsync(() => Apply(Tip + 1)));
                Assert.All(vaults.Skip(1), v =>
                {
                    Assert.Equal((VaultWithdrawalState.Void, Tip), (Part(burn, v.Vault).State, Part(burn, v.Vault).ExitRefundedAtVfxHeight));
                    Assert.Equal(0, VBTCBridgeLockState.GetByLockId(v.LockId)!.UnlockedAmountSats);
                    Assert.Equal(30_000, VBTCBridgeRefundState.Get(VBTCBridgeRefundState.PartRefundId(burn, v.Vault))!.AmountSats);
                });
                Assert.Equal((true, Part(burn, vaults[0].Vault).SettledTxid), (Record(burn).IsComplete, Record(burn).BtcTxHash));
                return ofBridge.Concat(ofAttested).ToList();
            }

            await Refunding(10); // what a chain does once
            var (few, many) = (await Refunding(10), await Refunding(40));
            var told = string.Join(Environment.NewLine, new[] { few, many }.Select(reads => string.Join(", ",
                reads.GroupBy(r => r.Collection).OrderByDescending(g => g.Sum(r => r.Records)).Select(g => $"{g.Key} {g.Sum(r => r.Records)} in {g.Count()}"))));
            Assert.True(few.Count >= 20, told); // they are counted
            foreach (var of in many.GroupBy(r => r.Collection))
            {
                var before = few.Where(r => r.Collection == of.Key).ToList();
                Assert.True(of.Count() <= 5 * before.Count + 8 && of.Sum(r => r.Records) <= 5 * before.Sum(r => r.Records) + 8, $"{of.Key}:{Environment.NewLine}{told}");
            }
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
                db.GetCollectionNames().OrderBy(name => name, StringComparer.Ordinal).SelectMany(name =>
                    db.GetCollection(name).FindAll().ToList().Select(row => { if (name == VBTCBridgeConsumedBurn.CollectionName) row.Remove("Timestamp"); return $"{i} {name}: {JsonSerializer.Serialize(row)}"; }).OrderBy(row => row, StringComparer.Ordinal))).ToList();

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
        /// The same blocks applied twice to the same chain, once reading and trying the exit again for each part it refunds and
        /// once reading it once: every row of the state and what the block's budget counted are the same after each block. Exits
        /// that share vaults, with parts paid, fixed, never payable, voided and waiting again, or never fixed; vaults with coins
        /// that can pay, a payment nobody had claimed, or a shortfall; a budget that runs out among the refunds; and requests in
        /// the same block that have what the refunds left of it.
        /// </summary>
        [Theory]
        [InlineData(1, false, null)]
        [InlineData(2, false, null)]
        [InlineData(3, true, null)]
        [InlineData(4, true, 700)]
        [InlineData(5, true, 260)]
        [InlineData(6, true, 90)]
        public async Task PartsRefundedByReadingTheirExitOnce_LeaveTheStateThatReadingItForEachDid(int seed, bool budgeted, int? budget)
        {
            var random = new Random(seed);
            var priorBudget = BtcWithdrawals.PinCoinReadBudgetForTests;
            using var heights = new Heights().At(1, RefundRules).At(1, nameof(Globals.VreeActivationHeight), nameof(Globals.WithdrawalOwnScriptAttributionHeight), nameof(Globals.VaultShortfallSharedFromStartHeight));
            if (budgeted) heights.At(1, nameof(Globals.CoinsInValueOrderHeight), nameof(Globals.VaultPinBudgetHeight));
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
                            case 1: part.State = VaultWithdrawalState.Pinned; part.Pins.Add(Transaction(dead: false)); break;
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
                    BtcAttest19_EscapeTests.SeedCoins(vault, BtcAttestStore.ScriptRowForVault(vault)!.ScriptHex, 1 + random.Next(3), _ => random.Next(2) == 0 ? 45_000 : 9_000);
                foreach (var (vault, _) in pool.Take(14).Where(_ => random.Next(5) == 0))
                    BtcAttestStore.SavePayment(new VaultPaymentRow
                    {
                        Txid = Hash64(), SmartContractUID = vault, TxHex = "00", Inputs = new List<string> { Hash64() + ":0" }, InputSats = 30_000,
                        Outputs = new List<BtcTxOutput> { new() { ScriptHex = destination, Sats = 28_460 } }, BitcoinHeight = through, SeenAtVfxHeight = Tip,
                    });
                var requests = Enumerable.Range(0, 3).Select(_ => Request(contracts[2].Uid, 0.0005M)).ToArray();
                BtcWithdrawals.PinCoinReadBudgetForTests = budget;

                async Task<List<List<string>>> ThreeLooks(bool forEachPart)
                {
                    BtcWithdrawals.ReadExitForEachPartForTests = forEachPart;
                    var after = new List<List<string>>();
                    foreach (var height in new[] { look, look + BtcAttestRules.TakeRetryBlocks, look + 2 * BtcAttestRules.TakeRetryBlocks })
                    {
                        var block = new VfxBlock { Height = height, Hash = $"b{height}", StateRoot = "root" + height, Timestamp = 1_800_000_000 + height, Transactions = height == look ? requests.ToList() : new List<VfxTx>() };
                        Assert.True(await StateData.UpdateTreis(block));
                        Globals.LastBlock = block;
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
