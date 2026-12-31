using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Extensions;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The first checkpoint from the fold height takes the state in a format of its own. A node that started below the height
    /// prepares that checkpoint's value at its start, brings it along at each checkpoint below the height, and the first one from it
    /// takes it: its block reads what was written since the checkpoint before, not every row, and commits what the whole build gives.
    /// Without a prepared value, or with one that cannot be shown current, the checkpoint builds the value whole, as before. Blocks
    /// applied by the node's own UpdateTreis; the set hash from block 600, the fold height 700 (its first checkpoint), epochs of 50.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CheckpointPreparedFoldValueTests : CheckpointBlockApplyHarness
    {
        private const long Fold = Gate + 2 * Epoch;                                 // 700: the first checkpoint from it is 700
        private readonly int _priorRetired = CheckpointAccumulator.RetiredPerBlockStart;
        private readonly List<string> _accounts;
        private int _paid;

        public CheckpointPreparedFoldValueTests(ITestOutputHelper output) : base(output)
        {
            Globals.CheckpointFoldHeight = Fold;
            _accounts = Enumerable.Range(0, Accounts).Select(i => Address($"account {i}")).ToList();
            SeedAccounts(_accounts);
            SeedToken(Uid("token one"), Address("token owner"), 1);
            SeedToken(Uid("token two"), Address("token owner"), 1);
        }

        public override void Dispose()
        {
            CheckpointAccumulator.RetiredPerBlockStart = _priorRetired;
            CheckpointAccumulator.TakeStepForTests = null;
            base.Dispose();
        }

        private const int Accounts = 4_000;

        /// <summary>The stores closed and opened again, as at a node's start, and the set hash built at start when <paramref name="buildAtStart"/>.</summary>
        private static void Restart(long tip, bool buildAtStart = true)
        {
            DbContext.CloseDB();
            DbContext.Initialize();
            StateTreiStatusService.SetSynced(tip);
            StateData.NoteStateAppliedThrough(tip);
            if (buildAtStart) CheckpointAccumulator.BuildAtStart();
        }

        /// <summary>Blocks <paramref name="from"/> through <paramref name="to"/>, every tenth with two payments to new accounts; a contract removed in the last but one.</summary>
        private async Task Blocks(long from, long to, string? removed = null)
        {
            for (var h = from; h <= to; h++)
            {
                List<Transaction>? txs = null;
                if (h % 10 == 3)
                    txs = new List<Transaction> { Pay(_accounts[_paid], Address($"new {_paid++}"), 0.1M, 0), Pay(_accounts[_paid], Address($"new {_paid++}"), 0.1M, 0) };
                await Apply(h, txs);
                if (removed != null && h == to - 1)
                    At(h, () => SmartContractStateTrei.DeleteSmartContract(SmartContractStateTrei.GetSmartContractState(removed)!));
            }
        }

        private static bool Exists(string collection) => DbContext.DB_BtcAttest.CollectionExists(collection);

        /// <summary>An account under a spelling the collation takes as an existing one's, and a ledger row with an id too long for the folds' order.</summary>
        private void OddKeys(long height, int i) => At(height, () =>
        {
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _accounts[i].ToLowerInvariant(), Balance = 2M, StateRoot = "root" });
            VaultLedgerStore.Entries().Insert(new VaultLedgerEntry
            {
                Id = new string('l', 400) + i, ContractUid = Uid("vault"), Address = Address($"holder {i}"), Balance = 1M, LastModifiedHeight = height,
            });
        });

        /// <summary>The first checkpoint from the height, prepared value or not, then the next one, with no whole build at the next.</summary>
        private async Task TakenAtTheFoldCheckpoint_ThenFolded(long fold)
        {
            var (whole, taken, folds) = (CheckpointAccumulator.BuiltWholeForTests, CheckpointAccumulator.PreparedTakenForTests, CheckpointAccumulator.FoldsForTests);
            await ApplyCheckpoint(fold);
            Assert.Equal(taken + 1, CheckpointAccumulator.PreparedTakenForTests);
            Assert.Equal(whole, CheckpointAccumulator.BuiltWholeForTests);
            await Blocks(fold + 2, fold + Epoch);
            await ApplyCheckpoint(fold + Epoch);
            Assert.Equal(whole, CheckpointAccumulator.BuiltWholeForTests);
            Assert.True(CheckpointAccumulator.FoldsForTests > folds);
        }

        /// <summary>
        /// The set hash and the folds from one height (as a new chain may set them): no checkpoint below it keeps a value, so a start
        /// builds only the prepared one. The first checkpoint takes it, and the folds go on from it to the next with no whole build.
        /// </summary>
        [Fact]
        public async Task WithTheSetHashFromTheFoldHeightToo_ThePreparedValueIsTaken_AndTheFoldsGoOnFromIt()
        {
            Globals.CommitmentAccumulatorHeight = Fold;
            await Blocks(Gate + 1, 620);
            var (built, atStart) = (CheckpointAccumulator.PreparedBuiltForTests, CheckpointAccumulator.BuiltAtStartForTests);
            Restart(620);
            Assert.Equal((built + 1, atStart), (CheckpointAccumulator.PreparedBuiltForTests, CheckpointAccumulator.BuiltAtStartForTests));
            await Blocks(621, Gate + Epoch);
            await ApplyCheckpoint(Gate + Epoch);
            await Blocks(Gate + Epoch + 2, Fold);
            await TakenAtTheFoldCheckpoint_ThenFolded(Fold);
        }

        /// <summary>A fold height inside an epoch: the blocks from it to the epoch's checkpoint fold nothing, and that checkpoint takes the prepared value.</summary>
        [Fact]
        public async Task AFoldHeightInsideAnEpoch_ItsFirstCheckpointTakesThePreparedValue()
        {
            Globals.CheckpointFoldHeight = Fold - 20;
            await Blocks(Gate + 1, 620);
            Restart(620);
            await Blocks(621, Gate + Epoch);
            await ApplyCheckpoint(Gate + Epoch);
            await Blocks(Gate + Epoch + 2, Fold);
            await TakenAtTheFoldCheckpoint_ThenFolded(Fold);
        }

        /// <summary>
        /// Brought to the checkpoint from the prepared value, and built whole from the same state: the same digest, the same count and the
        /// same place where the elements read again stop, with accounts under spellings the collation takes as one and ledger rows with ids
        /// too long for the folds' order written before and after the checkpoint that brought it along.
        /// </summary>
        [Fact]
        public async Task ThePreparedValue_AndTheWholeBuild_GiveTheSameDigestCountAndReadAgainPlace()
        {
            CheckpointAccumulator.ReadAgainBudget = 64 * CheckpointAccumulator.RowUnit;
            await Blocks(Gate + 1, 620);
            Restart(620);
            await Blocks(621, 630);
            OddKeys(630, 0);
            await Blocks(631, Gate + Epoch);
            // Not compared with the whole build: below the fold height the two take keys of one collation class apart differently.
            await Apply(Gate + Epoch + 1);
            await Blocks(Gate + Epoch + 2, 660);
            OddKeys(660, 1);
            await Blocks(661, Fold);
            var taken = CheckpointAccumulator.PreparedTakenForTests;
            var prepared = CheckpointAccumulator.BringTo(Fold, null, null, out var preparedTo);
            Assert.Equal(taken + 1, CheckpointAccumulator.PreparedTakenForTests);
            CheckpointAccumulator.StateTakenBackTo(Fold - 1);                       // the kept value goes: built whole below
            var whole = CheckpointAccumulator.BuiltWholeForTests;
            var built = CheckpointAccumulator.BringTo(Fold, null, null, out var builtTo);
            Assert.Equal(whole + 1, CheckpointAccumulator.BuiltWholeForTests);
            Assert.Equal(built, prepared);
            Assert.Equal(CheckpointAccumulator.FromScratch(Fold), prepared);
            Assert.NotNull(builtTo);
            Assert.Equal(Convert.ToHexString(builtTo!), Convert.ToHexString(preparedTo!));
        }

        /// <summary>A taking that fails part way (the kept elements moved aside): the checkpoint builds the value whole, and the next one goes on from it.</summary>
        [Fact]
        public async Task ATakingThatFailsPartWay_LeavesTheCheckpointToTheWholeBuild()
        {
            await Blocks(Gate + 1, 620);
            Restart(620);
            await Blocks(621, Gate + Epoch);
            await ApplyCheckpoint(Gate + Epoch);
            await Blocks(Gate + Epoch + 2, Fold);
            CheckpointAccumulator.TakeStepForTests = () => throw new InvalidOperationException("stopped part way");
            var (whole, taken) = (CheckpointAccumulator.BuiltWholeForTests, CheckpointAccumulator.PreparedTakenForTests);
            await ApplyCheckpoint(Fold);
            CheckpointAccumulator.TakeStepForTests = null;
            Assert.Equal((whole + 1, taken), (CheckpointAccumulator.BuiltWholeForTests, CheckpointAccumulator.PreparedTakenForTests));
            Assert.False(Exists(CheckpointAccumulator.PreparedMetaCollection));
            await Blocks(Fold + 2, Fold + Epoch);
            await ApplyCheckpoint(Fold + Epoch);
            Assert.Equal(whole + 1, CheckpointAccumulator.BuiltWholeForTests);
        }

        /// <summary>
        /// A prepared value kept from before the stores were opened, with no build at start after it: the next checkpoint drops it by
        /// moving its elements aside (deleted a part at each block start), not by deleting them in its block.
        /// </summary>
        [Fact]
        public async Task AnUntrustedPreparedValue_IsMovedAsideAtTheNextCheckpoint()
        {
            await Blocks(Gate + 1, 620);
            Restart(620);
            await Blocks(621, 630);
            Restart(630, buildAtStart: false);
            await Blocks(631, Gate + Epoch);
            await ApplyCheckpoint(Gate + Epoch);
            Assert.False(Exists(CheckpointAccumulator.PreparedMetaCollection));
            Assert.False(Exists(CheckpointAccumulator.PreparedElementsCollection));
            Assert.True(Exists(CheckpointAccumulator.RetiredElementsCollection));
            await Blocks(Gate + Epoch + 2, Fold);
            Assert.False(Exists(CheckpointAccumulator.RetiredElementsCollection));
            var whole = CheckpointAccumulator.BuiltWholeForTests;
            await ApplyCheckpoint(Fold);
            Assert.Equal(whole + 1, CheckpointAccumulator.BuiltWholeForTests);
        }

        /// <summary>
        /// Prepared at a start below the height and brought along at checkpoint 650: the start of block 701 builds no element (with 4,000
        /// accounts), reads only the keys written since 650, and stores the commitment the whole build of the same state gives. Without
        /// one, the same checkpoint builds every account's element, as before, to the same kind of commitment. Both print the block start's
        /// time, with 4,000 accounts and with 16,000: with a prepared value it does not grow with them.
        /// </summary>
        [Theory]
        [InlineData(true, 0)]
        [InlineData(false, 0)]
        [InlineData(true, 12_000)]
        [InlineData(false, 12_000)]
        public async Task TheFirstCheckpointFromTheFoldHeight_TakesThePreparedValue_AndCommitsWhatTheWholeBuildGives(bool prepared, int more)
        {
            SeedAccounts(Enumerable.Range(0, more).Select(i => Address($"more {i}")));
            var accounts = Accounts + more;
            await Blocks(Gate + 1, 620);                                              // 601 builds checkpoint 600 whole, in the format before
            if (prepared)
            {
                var built = CheckpointAccumulator.PreparedBuiltForTests;
                Restart(620);
                Assert.Equal(built + 1, CheckpointAccumulator.PreparedBuiltForTests);
            }
            await Blocks(621, Epoch + Gate, Uid("token one"));
            var brought = CheckpointAccumulator.PreparedBroughtForTests;
            await ApplyCheckpoint(Gate + Epoch);                                     // 650, the last checkpoint in the format before
            Assert.Equal(brought + (prepared ? 1 : 0), CheckpointAccumulator.PreparedBroughtForTests);
            Assert.Equal(prepared, Exists(CheckpointAccumulator.PreparedMetaCollection));
            await Blocks(Gate + Epoch + 2, Fold, Uid("token two"));

            var (whole, kept, taken) = (CheckpointAccumulator.BuiltWholeForTests, CheckpointAccumulator.ElementsKeptForTests, CheckpointAccumulator.PreparedTakenForTests);
            var applied = await ApplyCheckpoint(Fold);                               // the commitment equals the whole build of the same state
            Print(prepared ? "prepared value taken" : "built whole (no prepared value)", applied);
            var keptNow = CheckpointAccumulator.ElementsKeptForTests - kept;
            Out.WriteLine($"{accounts:N0} accounts: elements built at the block start {keptNow:N0}, keys read {applied.Read:N0}; start {applied.StartMs / accounts * 1000:N1} µs an account");
            if (prepared)
            {
                Assert.Equal(whole, CheckpointAccumulator.BuiltWholeForTests);
                Assert.Equal(0, keptNow);
                Assert.Equal(taken + 1, CheckpointAccumulator.PreparedTakenForTests);
                Assert.InRange(applied.Read, 1, 200);                                // the keys written since 650, not the accounts
                Assert.False(Exists(CheckpointAccumulator.PreparedMetaCollection));
                Assert.True(Exists(CheckpointAccumulator.RetiredElementsCollection));
            }
            else
            {
                Assert.Equal(whole + 1, CheckpointAccumulator.BuiltWholeForTests);
                Assert.True(keptNow >= accounts);
            }

            // From here the folds go on from the value as from any kept one; the elements it replaced are gone a part at a block start.
            await Blocks(Fold + 2, Fold + Epoch);
            Assert.False(Exists(CheckpointAccumulator.RetiredElementsCollection));
            await ApplyCheckpoint(Fold + Epoch);
            Assert.Equal(whole + (prepared ? 0 : 1), CheckpointAccumulator.BuiltWholeForTests);
        }

        /// <summary>The elements of the format before go a bounded part at each block start, and the collection once fewer are left.</summary>
        [Fact]
        public async Task TheElementsReplaced_AreDeletedAPartAtEachBlockStart()
        {
            CheckpointAccumulator.RetiredPerBlockStart = 1_500;
            await Blocks(Gate + 1, 620);
            Restart(620);
            await Blocks(621, Fold);
            await ApplyCheckpoint(Fold);
            var retired = DbContext.DB_BtcAttest.GetCollection(CheckpointAccumulator.RetiredElementsCollection);
            var left = retired.Count();
            Assert.True(left >= Accounts);
            var counts = new List<int>();
            for (var h = Fold + 2; Exists(CheckpointAccumulator.RetiredElementsCollection); h++)
            {
                var applied = await Apply(h);
                counts.Add(Exists(CheckpointAccumulator.RetiredElementsCollection) ? retired.Count() : 0);
                Out.WriteLine($"block {h}: start {applied.StartMs:N1} ms; elements of the format before left {counts[^1]:N0}");
            }
            Assert.Equal(left / 1_500 + 1, counts.Count);
            Assert.All(counts.Zip(counts.Skip(1)), c => Assert.InRange(c.First - c.Second, 0, 1_500));
        }

        /// <summary>A start in the last epoch below the height prepares the value again, as of its own tip, and the checkpoint takes it.</summary>
        [Fact]
        public async Task AStartInTheLastEpochBelowTheHeight_PreparesAgain_AndTheCheckpointTakesIt()
        {
            await Blocks(Gate + 1, 620);
            Restart(620);
            await Blocks(621, Gate + Epoch);
            await ApplyCheckpoint(Gate + Epoch);
            await Blocks(Gate + Epoch + 2, 680);
            var built = CheckpointAccumulator.PreparedBuiltForTests;
            Restart(680);
            Assert.Equal(built + 1, CheckpointAccumulator.PreparedBuiltForTests);
            await Blocks(681, Fold);
            var (whole, taken) = (CheckpointAccumulator.BuiltWholeForTests, CheckpointAccumulator.PreparedTakenForTests);
            await ApplyCheckpoint(Fold);
            Assert.Equal(taken + 1, CheckpointAccumulator.PreparedTakenForTests);
            Assert.Equal(whole, CheckpointAccumulator.BuiltWholeForTests);
        }

        /// <summary>The stores opened anew with no build after it: the value kept from before is not taken, and the checkpoint builds whole.</summary>
        [Fact]
        public async Task AValueKeptFromBeforeTheStoresWereOpened_IsNotTaken()
        {
            await Blocks(Gate + 1, 620);
            Restart(620);
            await Blocks(621, 680);
            Restart(680, buildAtStart: false);
            await Blocks(681, Fold);
            var (whole, taken) = (CheckpointAccumulator.BuiltWholeForTests, CheckpointAccumulator.PreparedTakenForTests);
            await ApplyCheckpoint(Fold);
            Assert.Equal(taken, CheckpointAccumulator.PreparedTakenForTests);
            Assert.Equal(whole + 1, CheckpointAccumulator.BuiltWholeForTests);
        }

        /// <summary>
        /// The state taken back below the block the prepared value was brought to: it is dropped, and the fold checkpoint builds whole.
        /// Taken back to a block at or above it, it stays (the rows put back are written above the tip) and is taken.
        /// </summary>
        [Theory]
        [InlineData(645, false)]
        [InlineData(660, true)]
        public async Task TheStateTakenBack_BelowThePreparedValuesBlock_DropsIt(long to, bool takenAtTheCheckpoint)
        {
            await Blocks(Gate + 1, 620);
            Restart(620);
            await Blocks(621, Gate + Epoch);
            await ApplyCheckpoint(Gate + Epoch);                                     // brought to 650
            await Blocks(Gate + Epoch + 2, 670);
            var dropped = CheckpointAccumulator.PreparedDroppedForTests;
            CheckpointAccumulator.StateTakenBackTo(to);
            Assert.Equal(dropped + (takenAtTheCheckpoint ? 0 : 1), CheckpointAccumulator.PreparedDroppedForTests);
            await Blocks(671, Fold);
            var (whole, taken) = (CheckpointAccumulator.BuiltWholeForTests, CheckpointAccumulator.PreparedTakenForTests);
            await ApplyCheckpoint(Fold);
            Assert.Equal(taken + (takenAtTheCheckpoint ? 1 : 0), CheckpointAccumulator.PreparedTakenForTests);
            Assert.Equal(whole + (takenAtTheCheckpoint ? 0 : 1), CheckpointAccumulator.BuiltWholeForTests);
        }

        /// <summary>Started at or above the fold height, or with no fold height set, a node prepares nothing: its kept value is of the new format already, or none is needed.</summary>
        [Theory]
        [InlineData(Fold - 10, false)]
        [InlineData(long.MaxValue, false)]
        [InlineData(999_999_999_999, false)]
        [InlineData(Fold, true)]
        [InlineData(Fold + 10, true)]
        public async Task NothingIsPrepared_WhenTheStartIsNotBelowAFoldHeightThatIsSet(long fold, bool prepares)
        {
            Globals.CheckpointFoldHeight = fold;
            await Blocks(Gate + 1, Fold - 5);
            var built = CheckpointAccumulator.PreparedBuiltForTests;
            Restart(Fold - 5);
            Assert.Equal(built + (prepares ? 1 : 0), CheckpointAccumulator.PreparedBuiltForTests);
        }
    }
}
