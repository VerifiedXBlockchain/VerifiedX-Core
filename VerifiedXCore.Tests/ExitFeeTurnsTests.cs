using System;
using System.Linq;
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
                    var row = new VaultWithdrawalRow
                    {
                        Ref = $"part-{i}", RequestHash = parts.RequestHash, RequestVfxHeight = parts.RequestVfxHeight,
                        SmartContractUID = $"other-{i}", IsBridgeExit = true, State = VaultWithdrawalState.Waiting,
                    };
                    BtcAttestStore.SaveWithdrawal(row);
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
