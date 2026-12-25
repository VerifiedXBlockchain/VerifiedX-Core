using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a block reads to place small give-backs (VBTCBridgeLockState.PlaceOnVault): a vault's exits that can still give
    /// back and its open locks are read once for the block, however many of its exits give something back in it. Counted at
    /// the databases, through UpdateTreis.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        private static string Hash64() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

        /// <summary>
        /// Exits the vault paid in the Bitcoin block at <paramref name="spentIn"/>, as the chain holds them: the exit, its part
        /// settled, the coin that paid it spent, and the lock it drew, still open with something drawn when <paramref name="openLocks"/>.
        /// </summary>
        private static void PaidExits(int count, string vault, long spentIn, bool openLocks = false)
        {
            var past = Enumerable.Range(0, count).Select(_ => (Burn: "0x" + Hash64(), Lock: Guid.NewGuid().ToString("N"), Exit: Hash64(), Paid: Hash64())).ToList();
            string Drew(string lockId) => JsonConvert.SerializeObject(new List<PoolUnlockAllocation> { new() { LockId = lockId, SmartContractUID = vault, UnlockAmount = 0.0003M } });
            VBTCBridgeBtcExitState.GetCollection().InsertBulk(past.Select(p => new VBTCBridgeBtcExitState
            {
                BaseBurnTxHash = p.Burn, LockId = p.Lock, SmartContractUID = vault, OwnerAddress = "xCaster", Amount = 0.0003M, AmountSats = 30_000, BtcDestination = BtcDest,
                ExitTxHash = p.Exit, ExitVfxHeight = 1, IsComplete = true, BtcTxHash = p.Paid, AllocationsJson = Drew(p.Lock), DrawnAllocationsJson = Drew(p.Lock), LastModifiedHeight = 1,
            }));
            VBTCBridgeLockState.GetCollection().InsertBulk(past.Select(p => new VBTCBridgeLockState
            {
                LockId = p.Lock, SmartContractUID = vault, OwnerAddress = "xHolder", Amount = openLocks ? 0.0006M : 0.0003M, AmountSats = openLocks ? 60_000 : 30_000,
                UnlockedAmount = 0.0003M, UnlockedAmountSats = 30_000, IsUnlocked = !openLocks, LockTxHash = Hash64(),
            }));
            BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).InsertBulk(past.Select(p => new VaultWithdrawalRow
            {
                Ref = BtcWithdrawals.ExitRefOf(p.Exit, 1, vault), SmartContractUID = vault, RequestHash = p.Exit, Requester = "", AmountSats = 30_000, FeeRate = 10, RequestVfxHeight = 1,
                State = VaultWithdrawalState.Settled, IsBridgeExit = true, ExitBurnHash = p.Burn, SettledTxid = p.Paid, ClosedAtVfxHeight = 2, LastModifiedHeight = 1,
                Pins = new List<VaultPin> { new() { Txid = p.Paid, TxHex = "00", Inputs = new List<string> { p.Paid + ":7" }, DestinationSats = 28_000, FeeSats = 2_000, FeeRate = 10, PinnedAtVfxHeight = 1 } },
            }));
            BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).InsertBulk(past.Select(p => new VaultCoinRow
            {
                Outpoint = p.Paid + ":7", SmartContractUID = vault, Status = VaultCoinStatus.Spent, ScriptHex = "", ValueSats = 30_000, CreatedInHeight = 1, CreditedAtVfxHeight = 1,
                SpentInHeight = spentIn, SpentByTxid = p.Paid, PinnedToRef = BtcWithdrawals.ExitRefOf(p.Exit, 1, vault), LastModifiedHeight = 1,
            }));
            BtcAttestStore.NoteWritten();
        }

        private VfxTx LockTx(string vault, string id, decimal amount) => SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
            new { Function = "VBTCBridgeLock()", ContractUID = vault, LockId = id, Amount = amount, AmountSats = (long)(amount * 100_000_000M), EvmDestination = "0x" + new string('a', 40) });

        /// <summary>
        /// Exits of one block that can't be paid, each with 5,000 sats of a lock whose rest a pool unlock then draws: when they
        /// expire, together, each gives back less than its lock may be reopened with, and it is placed on the vault's locks.
        /// Returns the exits' burns and the block they are in.
        /// </summary>
        private async Task<(List<string> Burns, long Mined)> ExitsWithSmallDraws(string vault, int count)
        {
            var drawn = Enumerable.Range(0, count).Select(_ => (Big: Guid.NewGuid().ToString("N"), Small: Guid.NewGuid().ToString("N"), Burn: NewBurn())).ToList();
            await Apply(Tip + 1, drawn.SelectMany(d => new[] { LockTx(vault, d.Big, 0.0005M), LockTx(vault, d.Small, 0.0006M) }).ToArray());
            await Apply(Tip + 1, drawn.Select(d => Exit(d.Burn, BtcDest, (d.Big, vault, 0.0003M), (d.Small, vault, 0.00005M))).ToArray());
            var mined = Tip;
            Assert.All(drawn, d => Assert.Equal(VaultWithdrawalState.Waiting, Part(d.Burn, vault).State));
            await Apply(Tip + 1, drawn.Select(d => PoolUnlock(vault, (d.Small, 0.00055M))).ToArray());
            Assert.All(drawn, d => Assert.True(VBTCBridgeLockState.GetByLockId(d.Small)!.IsUnlocked));
            return (drawn.Select(d => d.Burn).ToList(), mined);
        }

        private const int PastExitsPaid = 300;

        /// <summary>
        /// Ten exits that expire in one block read a vault's paid exits and open locks once, not ten times: with 300 exits paid
        /// lately the block reads each of them once more than without, and twenty exits read what ten more exits take, not the
        /// past again. Another vault's paid exits are not read.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ABlockThatExpiresManyExits_ReadsWhatTheirVaultPaidLately_Once(bool paidExitsLeftOpenLocks)
        {
            var prior = (Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight);
            try
            {
                Globals.BridgeAllocationsDrawnHeight = 1;
                Globals.VaultRemainderMinimumHeight = 1;
                Globals.BridgeGiveBackMinimumHeight = 1;
                await Start();
                var vaults = new Queue<string>();
                for (var i = 0; i < 5; i++)
                {
                    var vault = await CreateVault(Tip + 1);
                    await Deposit(vault.Script, 5_000_000);
                    await Mine(Request(vault.Uid, 0.001M)); // holds the vault's only coin: no exit is ever pinned
                    vaults.Enqueue(vault.Uid);
                }
                var another = (await CreateVault(Tip + 1)).Uid;
                GiveBackLocksOracle.Stop(); // it reads the stores itself
                var bridge = BridgeStoreReads.Open();
                var attested = BridgeStoreReads.OpenAttestation();

                // The block that expires the exits, on a vault of its own: every query of the bridge's stores and the attestation's.
                async Task<List<BridgeStoreReads.Read>> Expiring(int exits, int paidOnIt, int paidOnAnother = 0)
                {
                    var vault = vaults.Dequeue();
                    var (burns, mined) = await ExitsWithSmallDraws(vault, exits);
                    PaidExits(paidOnIt, vault, BtcAttestStore.GetMeta()!.TipHeight, paidExitsLeftOpenLocks);
                    PaidExits(paidOnAnother, another, BtcAttestStore.GetMeta()!.TipHeight);
                    await AdvanceTo(mined + VBTCWithdrawalRequest.EXPIRY_BLOCKS);
                    while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                    List<BridgeStoreReads.Read> ofBridge = new(), ofAttested = new();
                    ofBridge = await bridge.DuringAsync(async () => ofAttested = await attested.DuringAsync(() => Apply(Tip + 1)));
                    Assert.All(burns, b => Assert.StartsWith("FAILED:expired@", Record(b).BtcTxHash));
                    return ofBridge.Concat(ofAttested).ToList();
                }
                static int Records(IEnumerable<BridgeStoreReads.Read> reads) => reads.Sum(r => r.Records);
                static string Told(params List<BridgeStoreReads.Read>[] of) => string.Join(Environment.NewLine, of.Select(reads =>
                    $"{Records(reads)} records: " + string.Join(", ", reads.GroupBy(r => r.Collection).OrderByDescending(Records).Take(6).Select(g => $"{g.Key} {Records(g)} in {g.Count()}"))));

                await Expiring(10, 0);                                              // what a chain does once
                var none = await Expiring(10, 0);
                var past = await Expiring(10, PastExitsPaid);
                var twice = await Expiring(20, PastExitsPaid);
                var elsewhere = await Expiring(10, 0, paidOnAnother: PastExitsPaid);
                var told = Told(none, past, twice, elsewhere);
                // Each paid exit: its coin, its part, its record and, when it is open, its lock.
                var each = paidExitsLeftOpenLocks ? 4 : 3;
                Assert.True(Records(past) <= Records(none) + PastExitsPaid * each + 50, told);
                Assert.True(Records(twice) <= Records(past) + Records(none) + 50, told);
                Assert.True(Records(elsewhere) <= Records(none) + 50, told);
            }
            finally
            {
                (Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight) = prior;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
            }
        }

        /// <summary>
        /// An exit drawn on many vaults expires: each lock it drew is looked up a fixed number of times, not again for every
        /// vault, so an exit on four times the vaults takes four times the look-ups.
        /// </summary>
        [Fact]
        public async Task AnExitOnManyVaults_ThatExpires_LooksEachOfItsLocksUp_NotAgainForEveryVault()
        {
            var prior = (Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight);
            try
            {
                Globals.BridgeAllocationsDrawnHeight = 1;
                Globals.VaultRemainderMinimumHeight = 1;
                Globals.BridgeGiveBackMinimumHeight = 1;
                await Start();
                GiveBackLocksOracle.Stop(); // it reads the stores itself
                var bridge = BridgeStoreReads.Open();
                async Task<int> LockLookUps(int vaults)
                {
                    var drawn = new List<(string Lock, string Vault, decimal Amount)>();
                    for (var i = 0; i < vaults; i++)
                    {
                        var (vault, id) = (Guid.NewGuid().ToString("N") + ":1", Guid.NewGuid().ToString("N"));
                        BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = "5120" + Hash64(), SmartContractUID = vault, KeyUID = vault, DepositAddress = NewTaprootAddress(), CreatedAtVfxHeight = 1, Holders = Signers.Select(x => x.Address).ToList(), MinSigners = 3 });
                        Assert.True(VBTCBridgeLockState.TryInsertFromLockTx(new VfxTx { FromAddress = "xHolder", Hash = Hash64() }, vault, id, 0.0006M, 60_000, "0xa"));
                        drawn.Add((id, vault, 0.0003M));
                    }
                    var burn = NewBurn();
                    var exit = Exit(burn, BtcDest, drawn.ToArray());
                    var (ok, why) = await Verify(exit, Tip + 1);
                    Assert.True(ok, why);
                    await Apply(Tip + 1, exit);
                    await AdvanceTo(Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS);
                    while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                    var read = await bridge.DuringAsync(() => Apply(Tip + 1));
                    Assert.StartsWith("FAILED:expired@", Record(burn).BtcTxHash);
                    Assert.All(drawn, d => Assert.Equal(0, VBTCBridgeLockState.GetByLockId(d.Lock)!.UnlockedAmountSats));
                    return read.Count(r => r.Collection == VBTCBridgeLockState.CollectionName);
                }
                var (few, many) = (await LockLookUps(8), await LockLookUps(32));
                Assert.True(few >= 8 && many <= 4 * few + 8, $"8 vaults: {few}, 32 vaults: {many}");
            }
            finally
            {
                (Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight) = prior;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
            }
        }

        /// <summary>
        /// Blocks that cancel several exits with small draws, and between them open and close locks, make new exits, take
        /// payments from Bitcoin and drop them again: each cancel's small give-back is placed by the locks as they are at that
        /// moment of the block, and a last block expires all that is left. Two vaults, one whose exits are fixed on its coins
        /// and one whose only coin is held, so they wait; some exits draw on both. Every answer is compared with the store
        /// (GiveBackLocksOracle).
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public async Task SmallGiveBacks_AmongTheOtherChangesOfTheirBlock_ArePlacedByTheLocksAsTheyAreThen(int seed)
        {
            var prior = (Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight, Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, Globals.BridgeVoidKeepsLocksHeight);
            var random = new Random(seed);
            try
            {
                Globals.BridgeAllocationsDrawnHeight = 1;
                Globals.VaultRemainderMinimumHeight = 1;
                Globals.BridgeVoidKeepsLocksHeight = 1;
                Globals.ExitCancelBeforePinHeight = long.MaxValue;      // an exit fixed on coins can be cancelled too
                BtcWithdrawalSigner.SettleBlocksOverride = 100_000;     // for as long as the test runs
                var (paying, _, _) = await AHoldersBurn();
                Globals.BridgeGiveBackMinimumHeight = Tip + 1;
                var script = NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(paying)!.ScriptHex);
                for (var i = 0; i < 6; i++) await Deposit(script, 200_000);
                var held = await CreateVault(Tip + 1);
                await Deposit(held.Script, 2_000_000);
                await Mine(Request(held.Uid, 0.001M));

                var vaults = new[] { paying, held.Uid };
                var live = new List<string>();
                var paidAt = new Queue<long>();
                List<VBTCBridgeLockState> Locks() => vaults.SelectMany(v => VBTCBridgeLockState.LocksOf(v)).OrderBy(l => l.LockTxHash, StringComparer.Ordinal).ToList();
                T Any<T>(IReadOnlyList<T> of) => of[random.Next(of.Count)];

                await Apply(Tip + 1, Enumerable.Range(0, 24).Select(i => LockTx(vaults[i % 2], Guid.NewGuid().ToString("N"), 0.0006M)).ToArray());
                for (var round = 0; round < 25; round++)
                {
                    var txs = new List<VfxTx>();
                    var usable = Locks().Where(l => !l.IsUnlocked && !l.IsBlacklisted && l.RemainingAmount >= 0.0002M).ToList();
                    VBTCBridgeLockState? TakeOne() { if (usable.Count == 0) return null; var l = Any(usable); usable.Remove(l); return l; }

                    live.RemoveAll(b => Record(b).IsComplete);
                    foreach (var burn in live.OrderBy(_ => random.Next()).Take(1 + random.Next(6))) txs.Add(Control(burn, BtcWithdrawals.CancelAction));
                    // Locks an exit drew a little of: a pool unlock draws the rest.
                    foreach (var l in Locks().Where(l => !l.IsUnlocked && !l.IsBlacklisted && l.UnlockedAmountSats is > 0 and < 10_000).Take(8))
                        if (usable.RemoveAll(u => u.LockId == l.LockId) > 0) txs.Add(PoolUnlock(l.SmartContractUID, (l.LockId, l.RemainingAmount)));
                    for (var i = 1 + random.Next(5); i > 0; i--)
                    {
                        var drawn = Enumerable.Range(0, 1 + random.Next(3)).Select(_ => TakeOne()).Where(l => l != null)
                            .Select(l => (l!.LockId, l.SmartContractUID, random.Next(4) == 0 ? 0.0001M : 0.00005M)).ToList();
                        if (TakeOne() is { } whole) drawn.Add((whole.LockId, whole.SmartContractUID, whole.RemainingAmount)); // enough to pay for its Bitcoin transaction
                        if (drawn.Count == 0) continue;
                        var burn = NewBurn();
                        AttestHoldersBurn(burn, drawn.Sum(d => (long)(d.Item3 * 100_000_000M)));
                        txs.Add(HoldersExit(burn, drawn.ToArray()));
                        live.Add(burn);
                    }
                    for (var i = random.Next(5); i > 0; i--) txs.Add(LockTx(Any(vaults), Guid.NewGuid().ToString("N"), 0.0006M));
                    // Bitcoin shows a payment, reported among the block's other transactions: one whose coins it still has (a
                    // reorganisation can have dropped the payment whose change it spends).
                    var fixedPart = live.Where(b => Record(b) != null).SelectMany(b => vaults.Select(v => BtcAttestStore.Withdrawal(BtcWithdrawals.ExitRefOf(Record(b), v))))
                        .FirstOrDefault(p => p is { State: VaultWithdrawalState.Pinned } && p.Pins.Last(x => !x.Dead).Inputs.All(i => BtcAttestStore.Coin(i) is { Status: VaultCoinStatus.Pinned }));
                    if (fixedPart != null && random.Next(2) == 0)
                    {
                        var at = _btc.Mine(NBitcoin.Transaction.Parse(fixedPart.Pins.Last(p => !p.Dead).TxHex, NBitcoin.Network.Main));
                        _btc.MineEmpty(BtcAttestRules.Depth);
                        txs.Add(Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(at), at, _btc.HeaderHexes(BtcAttestStore.GetMeta()!.TipHeight + 1, at + BtcAttestRules.Depth), BtcAttestRules.EpochOf(Tip + 1)))));
                        paidAt.Enqueue(at);
                    }
                    live.RemoveAll(b => Record(b) == null && !txs.Any(t => t.Data.Contains(b)));
                    await Apply(Tip + 1, txs.OrderBy(_ => random.Next()).ToArray());
                    live.RemoveAll(b => Record(b) == null);
                    if (paidAt.Count > 0 && random.Next(4) == 0) { await Reorganise(paidAt.Last() - 1); paidAt.Clear(); }
                }
                var inBlocks = GiveBackLocksOracle.Compared;
                await AdvanceTo(Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1);
                await Apply(Tip + 1);
                Assert.True(inBlocks >= 10, $"{inBlocks} answers");
            }
            finally
            {
                (Globals.BridgeAllocationsDrawnHeight, Globals.VaultRemainderMinimumHeight, Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, Globals.BridgeVoidKeepsLocksHeight) = prior;
                Globals.BridgeGiveBackMinimumHeight = _priorGiveBackMinimum;
            }
        }
    }
}
