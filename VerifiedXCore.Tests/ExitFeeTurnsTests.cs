using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest12_BridgeExitTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheExitPositionHasOneCountAndOneControl(bool active)
        {
            var prior = (Globals.ExitHolderControlHeight, Globals.CoinsInValueOrderHeight, Globals.ExitFeeWorkHeight);
            try
            {
                var (a, first, _) = await AHoldersBurn();
                var b = await CreateVault(Tip + 1);
                await Deposit(b.Script, 1_000_000);
                var second = await Lock(b.Uid, 0.004M);
                var hash = NewBurn();
                var burn = hash + ":7";
                AttestHoldersBurn(burn, 800_000);
                Globals.CoinsInValueOrderHeight = 0;
                Globals.ExitFeeWorkHeight = active ? 0 : long.MaxValue;
                await Mine(HoldersExit(burn, (first, a, 0.004M), (second, b.Uid, 0.004M)));
                Assert.Equal(2, BtcAttestStore.ExitParts(Record(burn).ExitTxHash, Record(burn).ExitVfxHeight).Count);
                var plain = Control(burn, BtcWithdrawals.RateAction, 11);
                var data = Newtonsoft.Json.Linq.JObject.Parse(Control(burn, BtcWithdrawals.RateAction, 12).Data!);
                data["BurnHash"] = hash + ":07";
                var other = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_BRIDGE_EXIT_CONTROL, data.ToString(Newtonsoft.Json.Formatting.None));
                var rest = Enumerable.Range(0, 981).Select(i => new Transaction { Hash = $"cancel{i}", TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_CANCEL });
                Assert.Equal(active, BlockWithdrawalCap.Over(rest.Prepend(plain), Tip + 1));
                var exit = HoldersExit(burn, (first, a, 0.004M), (second, b.Uid, 0.004M));
                foreach (var pair in new[] { (plain, other), (other, plain), (exit, other), (other, exit) })
                {
                    var state = new BtcAttestBlockRules.State();
                    Assert.True(BtcAttestBlockRules.TryRegister(pair.Item1, state).Ok);
                    Assert.Equal(!active, BtcAttestBlockRules.TryRegister(pair.Item2, state).Ok);
                }
                Assert.Equal(active, BlockWithdrawalCap.Over(rest.Prepend(other), Tip + 1));
            }
            finally { (Globals.ExitHolderControlHeight, Globals.CoinsInValueOrderHeight, Globals.ExitFeeWorkHeight) = prior; }
        }

        private static VaultWithdrawalRow AnotherPart(VaultWithdrawalRow like, int i) => new()
        {
            Ref = $"part-{i}", RequestHash = like.RequestHash, RequestVfxHeight = like.RequestVfxHeight,
            SmartContractUID = $"other-{i}", IsBridgeExit = true, State = VaultWithdrawalState.Pinned,
            AmountSats = like.AmountSats, DestinationScriptHex = like.DestinationScriptHex,
            Pins = new() { new VaultPin { FeeRate = 50, Txid = $"{i:x64}", Inputs = new() { $"{i:x64}:0" } } },
        };

        [Fact]
        public async Task OnlyPartsThatCanBeRaisedCountTowardTheRateRequest()
        {
            var prior = (Globals.ExitHolderControlHeight, Globals.CoinsInValueOrderHeight, Globals.ExitFeeWorkHeight);
            try
            {
                var (a, first, burn) = await AHoldersBurn();
                Globals.CoinsInValueOrderHeight = Globals.ExitFeeWorkHeight = 0;
                await Mine(HoldersExit(burn, (first, a, 0.004M)));
                var like = Part(burn, a);
                var ask = Control(burn, BtcWithdrawals.RateAction, 50);
                var rest = Enumerable.Range(0, 990).Select(i => new Transaction { Hash = $"cancel{i}", TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_CANCEL });
                for (var i = 2; i <= 7; ++i)
                {
                    var row = AnotherPart(like, i);
                    if (i == 2) { row.State = VaultWithdrawalState.Waiting; row.Pins.Clear(); }
                    if (i == 3) row.State = VaultWithdrawalState.Settled;
                    if (i == 4) { row.Pins[0].FeeRate = 10; row.Pins[0].Dead = true; }
                    if (i == 5) row.Pins = Enumerable.Range(1, BtcWithdrawals.MaxPins).Select(j => new VaultPin { Txid = $"{100+j:x64}", FeeRate = 10 }).ToList();
                    if (i == 6) row.FeeRate = row.Pins[0].FeeRate = 50;
                    if (i == 7) row.Pins[0].FeeRate = 49;
                    BtcAttestStore.SaveWithdrawal(row);
                    Assert.Equal(i == 7, BlockWithdrawalCap.Over(rest.Prepend(ask), Tip + 1));
                }
            }
            finally { (Globals.ExitHolderControlHeight, Globals.CoinsInValueOrderHeight, Globals.ExitFeeWorkHeight) = prior; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AHolderRateNoPartCanPay_LeavesRoomForOtherWithdrawals(bool active)
        {
            var prior = (Globals.ExitHolderControlHeight, Globals.CoinsInValueOrderHeight, Globals.ExitFeeWorkHeight);
            try
            {
                var (uid, first, burn) = await AHoldersBurn();
                Globals.CoinsInValueOrderHeight = 0;
                Globals.ExitFeeWorkHeight = active ? 0 : long.MaxValue;
                await Mine(HoldersExit(burn, (first, uid, 0.004M)));
                var part = Part(burn, uid);
                part.MinPayoutShareSats = part.Pins.Last().DestinationSats;
                BtcAttestStore.SaveWithdrawal(part);
                for (var i = 2; i <= 100; i++)
                {
                    var other = AnotherPart(part, i);
                    other.Pins[0].FeeRate = part.Pins.Last().FeeRate;
                    other.MinPayoutShareSats = part.MinPayoutShareSats;
                    BtcAttestStore.SaveWithdrawal(other);
                }

                const long rate = 60;
                var height = Tip + 1;
                var ask = Control(burn, BtcWithdrawals.RateAction, rate);
                var cancel = new Transaction { FromAddress = "other", Hash = "cancel", TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_CANCEL };
                var block = new List<Transaction> { ask, cancel };
                using var reads = CountedAttestStore.Install();
                Assert.False(BlockWithdrawalCap.Over(block, height));
                Assert.False(LedgerIntegrityRules.OverTransactionCap(block, height));
                var selected = BlockWithdrawalCap.WithinPool(block, height);
                Assert.Equal(2, selected.Count);
                Assert.Equal(2, LedgerIntegrityRules.WithinTransactionCap(selected, 1, height).Count);

                reads.Reset();
                BtcWithdrawals.ApplyExitControl(ask, height);
                Assert.Equal(!active, reads.Queries(BtcAttestStore.Coins) > 0);
                Assert.Equal(rate, BtcWithdrawals.ExitControlOf(burn)!.FeeRate);
                Assert.All(BtcAttestStore.ExitParts(part.RequestHash, part.RequestVfxHeight), p => Assert.Single(p.Pins));
            }
            finally { (Globals.ExitHolderControlHeight, Globals.CoinsInValueOrderHeight, Globals.ExitFeeWorkHeight) = prior; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AWholeBlockRateGetsATurnBesidePriorityWithdrawals(bool exit)
        {
            var prior = (Globals.ExitHolderControlHeight, Globals.CoinsInValueOrderHeight, Globals.ExitFeeWorkHeight);
            try
            {
                var (a, first, burn) = await AHoldersBurn();
                Globals.CoinsInValueOrderHeight = Globals.ExitFeeWorkHeight = 0;
                await Mine(HoldersExit(burn, (first, a, 0.004M)));
                var like = Part(burn, a);
                for (var i = 2; i <= 100; i++) BtcAttestStore.SaveWithdrawal(AnotherPart(like, i));
                var ask = Control(burn, BtcWithdrawals.RateAction, 60);
                var beside = new Transaction { Hash = "other", FromAddress = "caster", Nonce = 1, Data = "{}",
                    TransactionType = exit ? TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC : TransactionType.VBTC_V2_WITHDRAWAL_CANCEL };
                var pool = new List<Transaction> { beside, ask };
                if (!exit) pool.Add(new Transaction { Hash = "heartbeat", FromAddress = "caster", Nonce = 2, TransactionType = TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT });
                int rates = 0;
                for (var h = Tip + 1; h <= Tip + 64; ++h)
                {
                    var proposal = BlockWithdrawalCap.WithinPool(pool, h);
                    var block = LedgerIntegrityRules.WithinTransactionCap(proposal, 1, h);
                    Assert.False(BlockWithdrawalCap.Over(block, h));
                    Assert.NotEqual(block.Contains(ask), block.Contains(beside));
                    if (block.Contains(ask)) { rates++; Assert.Single(block); }
                    if (rates > 0 && rates < h - Tip) return;
                }
                Assert.InRange(rates, 1, 63);
            }
            finally { (Globals.ExitHolderControlHeight, Globals.CoinsInValueOrderHeight, Globals.ExitFeeWorkHeight) = prior; }
        }

        [Fact]
        public async Task ARequestForAHigherRateCountsEachExitPart()
        {
            var prior = (Globals.ExitHolderControlHeight, Globals.CoinsInValueOrderHeight, Globals.ExitFeeWorkHeight);
            try
            {
                var (a, first, _) = await AHoldersBurn();
                var b = await CreateVault(Tip + 1);
                await Deposit(b.Script, 1_000_000);
                var second = await Lock(b.Uid, 0.004M);
                var burn = NewBurn();
                AttestHoldersBurn(burn, 800_000);
                var raise = Control(burn, BtcWithdrawals.RateAction, 50);
                Globals.CoinsInValueOrderHeight = 0;
                Globals.ExitFeeWorkHeight = Tip + 1;
                var others = Enumerable.Range(0, BlockWithdrawalCap.MaxWithdrawalsPerBlock - 2 * BlockWithdrawalCap.CoinsReadAgainCount + 1)
                    .Select(i => new Transaction { Hash = $"cancel{i}", FromAddress = "other", Nonce = i, TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_CANCEL });
                var block = others.Prepend(raise).ToList();
                Assert.False(BlockWithdrawalCap.Over(block, Tip + 1));
                await Mine(HoldersExit(burn, (first, a, 0.004M), (second, b.Uid, 0.004M)));
                Globals.ExitFeeWorkHeight = Tip + 1;
                Assert.False(BlockWithdrawalCap.Over(block, Tip));
                Assert.True(BlockWithdrawalCap.Over(block, Tip + 1));
                Assert.False(BlockWithdrawalCap.Over(block.SkipLast(1), Tip + 1));
                var kept = BlockWithdrawalCap.Within(block, Tip + 1);
                Assert.Contains(raise, kept);
                Assert.False(BlockWithdrawalCap.Over(kept, Tip + 1));
                Assert.True(LedgerIntegrityRules.OverTransactionCap(block, Tip + 1));
                Assert.False(LedgerIntegrityRules.OverTransactionCap(kept, Tip + 1));
                await Mine(raise);
                foreach (var uid in new[] { a, b.Uid }) Assert.Equal(50, Part(burn, uid).Pins.Last().FeeRate);

                // The last withdrawal left out of a full block still goes through on its own.
                var deferred = block.Except(kept).Single();
                Assert.Single(BlockWithdrawalCap.Within(new() { deferred }, Tip + 1));
                var next = Control(burn, BtcWithdrawals.RateAction, 60);
                var parts = Part(burn, a);
                for (var i = 3; i <= 101; i++)
                {
                    BtcAttestStore.SaveWithdrawal(AnotherPart(parts, i));
                    if (i < 100) continue;
                    var height = Tip + 1;
                    Assert.False(BlockWithdrawalCap.Over(new[] { next }, height));
                    Assert.True(BlockWithdrawalCap.Over(new[] { next, deferred }, height));
                    var pair = new[] { next, deferred };
                    var proposal = BlockWithdrawalCap.WithinPool(pair.ToList(), height);
                    var chosen = LedgerIntegrityRules.WithinTransactionCap(proposal, 1, height);
                    Assert.Single(chosen); // either sender may get the first turn
                    Assert.False(LedgerIntegrityRules.OverTransactionCap(chosen, height));
                    var left = pair.Except(chosen).Single();
                    Assert.Same(left, Assert.Single(BlockWithdrawalCap.WithinPool(new() { left }, height + 1)));
                    Assert.Same(next, Assert.Single(LedgerIntegrityRules.WithinTransactionCap(new() { next }, 1, height)));
                    Assert.False(LedgerIntegrityRules.OverTransactionCap(new[] { next }, height));
                }
            }
            finally { (Globals.ExitHolderControlHeight, Globals.CoinsInValueOrderHeight, Globals.ExitFeeWorkHeight) = prior; }
        }
    }

    public partial class BtcAttest19_EscapeTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AWaitingRequestKeepsItsTurnUntilTheThirdBlockOfTheRaiseRound(bool active)
        {
            using var heights = new FixedRowHeights();
            var prior = (Globals.ExitFeeWorkHeight, Globals.ExitPartTakeoverHeight);
            try
            {
                (Globals.ExitFeeWorkHeight, Globals.ExitPartTakeoverHeight) = (active ? 0 : long.MaxValue, 0);
                BtcAttestRules.StuckPinBlocksOverride = 300;
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 1_000_000);
                var other = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;
                await Apply(1_000);
                var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single();
                const long fixedAt = 1_111; // due at 1,411; the next 30th block is 1,440
                (coin.Status, coin.FreeOf, coin.PinnedToRef) = (VaultCoinStatus.Pinned, null, $"part|{vault.Uid}");
                BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).Update(coin);
                BtcAttestStore.RebuildKeyCoins();
                BtcAttestStore.RebuildHeldByKey();
                BtcAttestStore.NoteWritten();
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = $"part|{vault.Uid}", RequestHash = "part", SmartContractUID = vault.Uid, AmountSats = 900_000, FeeRate = 10, RequestVfxHeight = 1, IsBridgeExit = true, State = VaultWithdrawalState.Pinned,
                    DestinationScriptHex = ScriptOf(BtcDest).ToHex(), Requester = Minter.Address,
                    Pins = new() { new VaultPin { Txid = new string('b', 64), Inputs = new() { coin.Outpoint }, FeeRate = 10, FeeSats = 1540, DestinationSats = 898_460, ChangeSats = 100_000, PinnedAtVfxHeight = fixedAt } },
                });
                // Fill the first two blocks of the round with earlier parts.
                for (var i = 0; i < 90; i++)
                    BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                    {
                        Ref = $"before{i}|{other}", RequestHash = $"before{i}", SmartContractUID = other,
                        AmountSats = 100_000_000, FeeRate = 10, RequestVfxHeight = 1, IsBridgeExit = true, State = VaultWithdrawalState.Pinned,
                        DestinationScriptHex = ScriptOf(BtcDest).ToHex(), Requester = Minter.Address,
                        Pins = new() { new VaultPin { Txid = $"{i:x64}", FeeRate = 10, PinnedAtVfxHeight = fixedAt - 1,
                            Inputs = Enumerable.Range(0, 50).Select(j => $"{i*50+j:x64}:1").ToList() } },
                    });
                var kept = Request(vault.Uid, 0.0005M, feeRate: 30);
                await Apply(1_060, kept);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(kept, vault.Uid).State);
                for (long h = 1_410; h < 1_440; h++) await Apply(h);
                await Apply(1_440);
                int Pins() => BtcAttestStore.Withdrawal($"part|{vault.Uid}")!.Pins.Count;
                Assert.Equal(active ? 1 : 2, Pins());
                await Apply(1_441);
                Assert.Equal(active ? 1 : 2, Pins());
                if (active)
                {
                    var part = BtcAttestStore.Withdrawal($"part|{vault.Uid}")!;
                    long WaitedFor() => BtcWithdrawals.LowestRateWaitedFor(vault.Uid, new[] { FixedWithdrawal.Of(part) }, 1_442);
                    Assert.Equal(10, WaitedFor());
                    part.Pins = Enumerable.Repeat(part.Pins.Single(), BtcWithdrawals.MaxPins).ToList();
                    Assert.Equal(long.MaxValue, WaitedFor());
                }
                await Apply(1_442);
                Assert.Equal(2, Pins());
                Assert.Equal(VaultWithdrawalState.Waiting, Row(kept, vault.Uid).State);
            }
            finally { (Globals.ExitFeeWorkHeight, Globals.ExitPartTakeoverHeight) = prior; BtcAttestRules.StuckPinBlocksOverride = null; }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task AWaitingRequestExpiresAndIsRefunded_WhenThePartCannotBeRaised(bool active, bool smallChange)
        {
            using var heights = new FixedRowHeights();
            var prior = (Globals.ExitFeeWorkHeight, Globals.ExitPartTakeoverHeight);
            try
            {
                (Globals.ExitFeeWorkHeight, Globals.ExitPartTakeoverHeight) = (active ? 0 : long.MaxValue, 0);
                BtcAttestRules.StuckPinBlocksOverride = 300;
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 1_000_000);
                if (smallChange) await Deposit(vault.Script, 1_000_000);
                await Apply(1_000);

                var coins = BtcAttestStore.FreeCoinsOf(vault.Uid);
                var reference = $"part|{vault.Uid}";
                void Pin(VaultCoinRow coin, string owner)
                {
                    var before = BtcAttestStore.Coin(coin.Outpoint)!;
                    (coin.Status, coin.FreeOf, coin.PinnedToRef) = (VaultCoinStatus.Pinned, null, owner);
                    BtcAttestStore.SaveCoin(coin, before);
                }
                Pin(coins[0], reference);
                if (smallChange) Pin(coins[1], $"payment|{vault.Uid}");

                // A 100-sat remainder needs a top-up from the payout to make a change output.
                // The fee alone leaves 50 sats above the minimum. The top-up takes it below.
                long amount = smallChange ? 999_900 : 900_000;
                long change = smallChange ? BtcCanonicalWithdrawal.DustSats : 100_000;
                var part = new VaultWithdrawalRow
                {
                    Ref = reference, RequestHash = "part", SmartContractUID = vault.Uid, IsBridgeExit = true,
                    RequestVfxHeight = 1, AmountSats = amount, FeeRate = 10, State = VaultWithdrawalState.Pinned,
                    MinPayoutShareSats = smallChange ? amount - 3_080 - 50 : 0,
                    DestinationScriptHex = ScriptOf(BtcDest).ToHex(), Requester = Minter.Address,
                    Pins = new() { new VaultPin { Txid = new string('b', 64), Inputs = new() { coins[0].Outpoint },
                        FeeRate = 10, FeeSats = 1_540, DestinationSats = 1_000_000 - change - 1_540,
                        ChangeSats = change, PinnedAtVfxHeight = 1_111 } },
                };
                BtcAttestStore.SaveWithdrawal(part);
                var refund = smallChange ? 0.012M : 0.0005M;
                var waiting = Request(vault.Uid, refund, feeRate: 30);
                await Apply(1_060, waiting);
                await Apply(1_200);
                if (!smallChange)
                {
                    var before = BtcAttestStore.Coin(coins[0].Outpoint)!;
                    coins[0].Status = VaultCoinStatus.Orphaned;
                    BtcAttestStore.SaveCoin(coins[0], before);
                }

                Assert.True(BtcWithdrawals.RuleMayRaise(FixedWithdrawal.Of(part)));
                await Apply(1_440);
                await Apply(1_441);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(waiting, vault.Uid).State);
                decimal Balance() => VaultLedgerStore.Balance(SmartContractStateTrei.GetSmartContractState(vault.Uid), Minter.Address);
                var held = Balance();
                await Apply(1_442);
                Assert.Equal(VaultWithdrawalState.Expired, Row(waiting, vault.Uid).State);
                Assert.Equal(held + refund, Balance());
                await Apply(1_443);
                Assert.Equal(held + refund, Balance());
            }
            finally { (Globals.ExitFeeWorkHeight, Globals.ExitPartTakeoverHeight) = prior; BtcAttestRules.StuckPinBlocksOverride = null; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnExitAndSweepsShareTheBlocksRaises(bool active)
        {
            var previous = Globals.ExitFeeWorkHeight;
            try
            {
                Globals.ExitFeeWorkHeight = active ? 0 : long.MaxValue;
                await TryBothKindsOfRaise(active);
            }
            finally { Globals.ExitFeeWorkHeight = previous; }
        }

        private async Task TryBothKindsOfRaise(bool active)
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            const int limit = 256;
            var period = BtcAttestRules.TakeRetryBlocks;
            var due = ((Tip + BtcAttestRules.StuckPinBlocks) / period + 1) * period;
            FixedOnOneCoinEach(uid, limit, true, "s", sats: 100_000, pinnedAt: due - BtcWithdrawals.SweepStuckBlocks, rate: 10);
            FixedOnOneCoinEach(uid, 1, false, "part", sats: 100_000, pinnedAt: due - BtcAttestRules.StuckPinBlocks - 1, rate: 10);
            var part = BtcAttestStore.Withdrawal($"part0|{uid}")!;
            part.IsBridgeExit = true;
            BtcAttestStore.SaveWithdrawal(part);
            int Raised() => BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).Count(r => r.Pins.Count == 2);
            await Apply(due - 1);
            Assert.Equal(0, Raised());
            await Apply(due);
            Assert.Equal(active ? limit : limit + 1, Raised());
            Assert.Equal(20, BtcAttestStore.Withdrawal(part.Ref)!.Pins.Last().FeeRate);
            if (!active)
            {
                Assert.Null(BtcAttestStore.GetMeta()!.FeeRaises);
                return;
            }

            // The oldest exit came first. The sweeps then took their turns by tag.
            var at = Globals.LastBlock;
            var tag = BtcAttestStore.GetMeta()!.FeeRaises!.AfterTag;
            var sweeps = FixedWithdrawal.OfVault(uid).Where(r => r.IsSweep)
                .OrderBy(r => BtcAttestStore.OrderTagOf(r.Ref), StringComparer.Ordinal).ToArray();
            Assert.Equal(BtcAttestStore.OrderTagOf(sweeps[^2].Ref), tag);
            Assert.Equal(10, sweeps.Last().Pays);
            string Commitment() => CheckpointCommitment.Compute(Tip, "p").Commitment;
            var before = Commitment();
            await StateSnapshotService.UpdateCycleAsync(Tip);
            var slot = StateSnapshotService.GetSlots().Single(s => s.Height == Tip);
            Assert.True(BtcAttestStore.Db.BeginTrans());
            try
            {
                BtcWithdrawals.OnBlockStart(due + 1);
                Assert.Equal(limit + 1, Raised());
                Assert.Null(BtcAttestStore.GetMeta()!.FeeRaises);
            }
            finally { DbContext.Rollback("test", "undo the end of the fee pass"); }
            Assert.Equal(tag, BtcAttestStore.GetMeta()!.FeeRaises!.AfterTag);
            Assert.Equal(limit, Raised());

            BtcWithdrawals.ForgetNodeMemoryForTests();
            using var reads = CountedAttestStore.Install();
            Assert.Equal(before, Commitment());
            await Apply(due + 1);
            Assert.Equal(limit + 1, Raised());
            Assert.Null(BtcAttestStore.GetMeta()!.FeeRaises);
            var after = Commitment();
            var last = Globals.LastBlock;
            BlockRollbackUtility.WipeChainDerivedState();
            Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
            Globals.LastBlock = at;
            BtcWithdrawals.ForgetNodeMemoryForTests();
            Assert.Equal(tag, BtcAttestStore.GetMeta()!.FeeRaises!.AfterTag);
            Assert.Equal(before, Commitment());
            Assert.True(await StateData.UpdateTreis(last));
            Globals.LastBlock = last;
            Assert.Equal(after, Commitment());
            Assert.Null(BtcAttestStore.GetMeta()!.FeeRaises);
        }

        [Fact]
        public async Task FeeRaiseTurns_CountMissingInputs_AndPassOverPartsNoLongerDue()
        {
            using var heights = new FixedRowHeights();
            var prior = Globals.ExitFeeWorkHeight;
            try
            {
                Globals.ExitFeeWorkHeight = 0;
                await Start();
                var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
                const long due = 3000;
                var fixedAt = due - BtcAttestRules.StuckPinBlocks;
                FixedOnOneCoinEach(uid, 45, false, "part", sats: 200_000, pinnedAt: fixedAt, rate: 10);
                FixedOnOneCoinEach(uid, 2, true, "sweep", sats: 200_000, pinnedAt: due - BtcWithdrawals.SweepStuckBlocks, rate: 10);
                VaultWithdrawalRow PartAt(int i) => BtcAttestStore.Withdrawal($"part{i}|{uid}")!;
                var tied = BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).First(r => r.IsSweep);
                for (int i = 44; i >= 0; --i)
                {
                    var row = PartAt(i);
                    row.IsBridgeExit = true;
                    var pin = row.Pins.Single();
                    if (i < 41)
                    {
                        // Even a failed build with missing inputs uses a turn. Forty fit, the next must wait.
                        pin.PinnedAtVfxHeight--;
                        pin.Inputs.AddRange(Enumerable.Range(1, 49).Select(j => $"{i * 50 + j:x64}:3"));
                    }
                    if (i == 41) pin.Inputs = tied.Pins.Single().Inputs.ToList();
                    if (i == 44) pin.PinnedAtVfxHeight++; // first due in the next block
                    BtcAttestStore.SaveWithdrawal(row);
                }
                using var reads = CountedAttestStore.Install();
                var first = FixedWithdrawal.DueForRaise(due, null, new FeeRaisePass(), 3);
                Assert.Equal(5, first.Count); // three of the exits and both sweeps
                Assert.InRange(reads.Documents(FixedFigures.Collection), 5, 10);
                var order = Enumerable.Range(0, 41).Select(i => BtcAttestStore.OrderTagOf(PartAt(i).Ref))
                    .OrderBy(tag => tag, StringComparer.Ordinal).ToArray();
                // A node rebuilding its figures gets the same place by walking the rows whole.
                var db = BtcAttestStore.Db;
                Assert.True(db.BeginTrans());
                try
                {
                    FixedFigures.NoteAllWorkedOut(false);
                    db.GetCollection(FixedFigures.Collection).DeleteAll();
                    BtcWithdrawals.OnBlockStart(due);
                    Assert.Equal(order[39], BtcAttestStore.GetMeta()!.FeeRaises!.AfterTag);
                }
                finally
                {
                    DbContext.Rollback("test", "restore the figures after the full walk");
                    FixedFigures.NoteAllWorkedOut(true);
                }
                await Apply(due);
                var pass = BtcAttestStore.GetMeta()!.FeeRaises!;
                Assert.Equal((due, due - 1, order[39]), (pass.StartedAt, pass.DueAt, pass.AfterTag));
                Assert.Empty(BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).Where(r => r.Pins.Count > 1));

                var paid = PartAt(42);
                paid.State = VaultWithdrawalState.Settled;
                BtcAttestStore.SaveWithdrawal(paid);
                var changed = PartAt(43);
                changed.Pins.Add(new VaultPin { PinnedAtVfxHeight = due, FeeRate = 17, Inputs = changed.Pins[0].Inputs.ToList() });
                BtcAttestStore.SaveWithdrawal(changed);

                await Apply(due + 1);
                Assert.Null(BtcAttestStore.GetMeta()!.FeeRaises);
                Assert.Single(PartAt(41).Pins); // only the sweep still holds the coin
                Assert.Equal(2, BtcAttestStore.Withdrawal(tied.Ref)!.Pins.Count);
                Assert.Equal(VaultWithdrawalState.Settled, PartAt(42).State);
                Assert.Equal(17, PartAt(43).Pins.Last().FeeRate);
                Assert.Single(PartAt(44).Pins);
                // The next pass tries the missing inputs again. Row 44 follows them in its second block.
                await Apply(due + BtcAttestRules.TakeRetryBlocks);
                Assert.Equal(order[39], BtcAttestStore.GetMeta()!.FeeRaises!.AfterTag);
                Assert.Single(PartAt(44).Pins);
                await Apply(Tip + 1);
                Assert.Equal(2, PartAt(44).Pins.Count);
                Assert.Null(BtcAttestStore.GetMeta()!.FeeRaises);
            }
            finally { Globals.ExitFeeWorkHeight = prior; }
        }
    }
}
