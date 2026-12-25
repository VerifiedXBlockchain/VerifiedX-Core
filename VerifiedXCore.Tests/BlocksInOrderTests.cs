using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Stored blocks and contracts read for a loop that awaits (<see cref="BlocksInOrder"/>, SmartContractStateTrei.OneAtATime):
    /// the same rows in the same order as one read of the store gives, and no lock left behind when the loop changes its thread.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BlocksInOrderTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly bool _priorResyncing = Globals.IsResyncing;
        private readonly bool _priorStopTimers = Globals.StopAllTimers;

        public BlocksInOrderTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"blocks_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            StateData.ApplyStepForTests = null;
            StateData.TxApplyForTests = null;
            SnapshotRestoreUtility.ClearStateDestroyed();
            SigningRecord.ResetForTests();
            StateWriteContext.Clear();
            try { DbContext.CloseDB(); }
            finally
            {
                Globals.LastBlock = _priorLastBlock;
                Globals.IsResyncing = _priorResyncing;
                Globals.StopAllTimers = _priorStopTimers;
                Globals.CustomPath = _priorCustomPath;
            }
            try { Directory.Delete(_tempRoot, recursive: true); } catch (IOException) { }
        }

        private static Block Of(long height, string hash, int data = 0) => new()
        {
            Height = height, Hash = hash, PrevHash = $"h{height - 1}", StateRoot = $"r{height}", Timestamp = 1_700_000_000 + height,
            Transactions = new List<Transaction> { new() { Hash = "t" + hash, FromAddress = "xFrom", ToAddress = "xTo", Height = height, TransactionType = TransactionType.TX, Data = data == 0 ? null : new string('d', data) } },
        };

        /// <summary>Stores of the kinds a read meets; the rows are stored out of order.</summary>
        public static IEnumerable<object[]> Chains() => new[]
        {
            new object[] { "empty", Array.Empty<long>() },
            new object[] { "only height 0", new long[] { 0 } },
            new object[] { "from height 0", Heights(0, 2_500) },
            new object[] { "gaps", Heights(0, 700).Concat(Heights(5_000, 1_200)).Concat(new long[] { 9_000_000 }).ToArray() },
            new object[] { "many of one height, where a page begins", Heights(0, 2_100).Concat(Enumerable.Repeat(1_000L, 60)).Concat(Enumerable.Repeat(2_000L, 60)).ToArray() },
            new object[] { "doubled heights", Heights(0, 2_100).Concat(new long[] { 0, 1, 1, 999, 1_000, 1_000, 1_001, 1_999, 2_000, 2_099 }).ToArray() },
        };

        private static long[] Heights(long from, int count) => Enumerable.Range(0, count).Select(i => from + i).ToArray();

        private static ILiteCollection<Block> Store(long[] heights)
        {
            var blocks = BlockchainData.GetBlocks();
            var random = new Random(7);
            blocks.InsertBulk(heights.OrderBy(_ => random.Next()).Select((h, i) => Of(h, $"h{h}.{i}")));
            return blocks;
        }

        [Theory]
        [MemberData(nameof(Chains))]
        public void TheSameBlocksInTheSameOrder_AsOneRead(string kind, long[] heights)
        {
            _ = kind;
            var blocks = Store(heights);
            var asOneRead = blocks.Find(Query.All("Height", Query.Ascending)).Select(b => b.Hash).ToList();
            Assert.Equal(heights.Length, asOneRead.Count);
            Assert.Equal(asOneRead, BlocksInOrder.Read(blocks).Select(b => b.Hash));
            foreach (var (above, through) in new[] { (-1L, 999L), (0L, 1_000L), (999L, 2_050L), (650L, 5_100L), (2_000L, 2_000L), (3_000L, 2_000L) })
                Assert.Equal(blocks.Query().Where(x => x.Height > above && x.Height <= through).OrderBy(x => x.Height).ToEnumerable().Select(b => b.Hash).ToList(),
                    BlocksInOrder.Read(blocks, above, through).Select(b => b.Hash));
        }

        [Fact]
        public void APage_IsBoundedInHeightsAndInSize_AndEndsBetweenTwoHeights()
        {
            var blocks = BlockchainData.GetBlocks();
            blocks.InsertBulk(Heights(0, 40).Select(h => Of(h, $"a{h}", 1_000_000)));
            blocks.InsertBulk(Heights(0, 40).Select(h => Of(h, $"b{h}", 1_000_000)));
            blocks.InsertBulk(Heights(40, 1_500).Select(h => Of(h, $"a{h}")));
            var pages = BlocksInOrder.Pages(blocks, long.MinValue, null).ToList();
            Assert.Equal(1_580, pages.Sum(p => p.Count));
            Assert.All(pages, p => Assert.True(p.Sum(BlocksInOrder.Weight) < BlocksInOrder.PageWeight + 2_100_000));
            Assert.All(pages, p => Assert.True(p[^1].Height - p[0].Height < BlocksInOrder.PageHeights));
            Assert.All(pages.Zip(pages.Skip(1)), x => Assert.True(x.First[^1].Height < x.Second[0].Height));
        }

        [Fact]
        public void ABlockStoredWhileTheLoopRuns_IsNotRead()
        {
            var blocks = Store(Heights(0, 1_500));
            var read = 0;
            foreach (var block in BlocksInOrder.Read(blocks))
                if (read++ == 0) blocks.Insert(Of(1_500, "later"));
            Assert.Equal(1_500, read);
        }

        // ── A loop that goes on on another thread ───────────────────────────────────────────────

        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>How many reads hold the store's lock.</summary>
        private static int Held(LiteDatabase db)
        {
            var engine = typeof(LiteDatabase).GetField("_engine", Any)!.GetValue(db)!;
            var locker = engine.GetType().GetField("_locker", Any)!.GetValue(engine)!;
            return ((ReaderWriterLockSlim)locker.GetType().GetField("_transaction", Any)!.GetValue(locker)!).CurrentReadCount;
        }

        /// <summary>Goes on on a thread of its own, never the one that awaits.</summary>
        private readonly struct NewThread : System.Runtime.CompilerServices.INotifyCompletion
        {
            public NewThread GetAwaiter() => this;
            public bool IsCompleted => false;
            public void OnCompleted(Action next) => new Thread(() => next()) { IsBackground = true }.Start();
            public void GetResult() { }
        }

        private static async Task<(int Rows, int MostHeld)> LoopOverThreads<T>(LiteDatabase db, IEnumerable<T> rows)
        {
            var (count, most) = (0, 0);
            foreach (var _ in rows)
            {
                if (++count % 100 == 0) await new NewThread();
                most = Math.Max(most, Held(db));
            }
            return (count, most);
        }

        [Fact]
        public async Task ALoopThatGoesOnOnAnotherThread_LeavesNoLockOnTheStore()
        {
            var blocks = Store(Heights(0, 2_500));
            Assert.Equal((2_500, 0), await LoopOverThreads(DbContext.DB, BlocksInOrder.Read(blocks)));
            Assert.Equal(0, Held(DbContext.DB));
            Assert.Null(StoreCheckpoint.Try(DbContext.DB));

            var contracts = SmartContractStateTrei.GetSCST();
            contracts.InsertBulk(Enumerable.Range(1, 300).Select(i => new SmartContractStateTrei { SmartContractUID = $"sc:{i}", OwnerAddress = "xOwner", ContractData = "c" }));
            Assert.Equal((300, 0), await LoopOverThreads(DbContext.DB_SmartContractStateTrei, SmartContractStateTrei.OneAtATime(contracts.Query().ToEnumerable())));
            Assert.Equal(0, Held(DbContext.DB_SmartContractStateTrei));
        }

        [Fact]
        public void ContractsOneAtATime_AreTheSameContracts_WithoutOneThatIsGone()
        {
            var contracts = SmartContractStateTrei.GetSCST();
            contracts.InsertBulk(Enumerable.Range(1, 30).Select(i => new SmartContractStateTrei { SmartContractUID = $"sc:{i % 20}", OwnerAddress = "xOwner", ContractData = $"c{i}" }));
            var all = contracts.Query().ToEnumerable().Select(c => (c.Id, c.SmartContractUID, c.ContractData)).ToList();
            Assert.Equal(all, SmartContractStateTrei.OneAtATime(contracts.Query().ToEnumerable()).Select(c => (c.Id, c.SmartContractUID, c.ContractData)));
            var read = new List<long>();
            foreach (var contract in SmartContractStateTrei.OneAtATime(contracts.Query().ToEnumerable()))
            {
                if (read.Count == 0) contracts.Delete(all[5].Id);
                read.Add(contract.Id);
            }
            Assert.Equal(all.Select(c => c.Id).Where((_, i) => i != 5), read);
        }

        // ── What the replays hand to the state ──────────────────────────────────────────────────

        private static List<string> Applied()
        {
            var applied = new List<string>();
            StateData.ApplyStepForTests = h => applied.Add($"block {h}");
            StateData.TxApplyForTests = tx => applied.Add(tx.Hash);
            return applied;
        }

        private static List<string> AsOneRead(long above, long through) =>
            BlockchainData.GetBlocks().Find(Query.All("Height", Query.Ascending)).Where(b => b.Height > above && b.Height <= through)
                .SelectMany(b => new[] { $"block {b.Height}", b.Transactions[0].Hash }).ToList();

        [Theory]
        [InlineData(new long[0])]
        [InlineData(new long[] { 0 })]
        [InlineData(new long[] { 0, 1, 2, 3, 4 })]
        [InlineData(new long[] { 0, 1, 2, 5, 6, 2_000 })]
        [InlineData(new long[] { 0, 0, 1, 2, 2, 2, 3 })]
        public async Task ARebuild_AppliesEveryStoredBlock_InTheOrderOfOneRead(long[] heights)
        {
            Store(heights);
            Globals.LastBlock = new Block { Height = heights.DefaultIfEmpty(0).Max() };
            var expected = AsOneRead(long.MinValue, long.MaxValue);
            var applied = Applied();
            Assert.True(await BlockRollbackUtility.ResetTreis());
            Assert.Equal(expected, applied);
        }

        /// <summary>With a height missing from the store, or stored twice, the restore says that it failed.</summary>
        [Theory]
        [InlineData(new long[] { 46, 47, 48, 49, 50, 51 }, true)]
        [InlineData(new long[] { 47, 48, 48, 50, 51 }, false)]
        public async Task ARestore_AppliesTheBlocksAboveItsSlot_InTheOrderOfOneRead(long[] above, bool whole)
        {
            Store(Heights(1, 45));
            Globals.LastBlock = BlockchainData.GetBlocks().FindAll().MaxBy(b => b.Height)!;
            StateTreiStatusService.SetSynced(45);
            await StateSnapshotService.UpdateCycleAsync(45, Globals.LastBlock.Hash);
            Store(above);
            Globals.LastBlock = BlockchainData.GetBlocks().FindAll().MaxBy(b => b.Height)!;
            var expected = AsOneRead(45, 50);
            Assert.Equal(2 * (above.Length - 1), expected.Count);     // all but the last, which is above the target
            var applied = Applied();
            Assert.Equal(whole, await SnapshotRestoreUtility.TryRestoreAsync(50));
            Assert.Equal(expected, applied);
        }
    }
}
