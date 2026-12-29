using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What the chain carried is read once for a tip, and every height is answered from it. Whatever happens to the tip (a block
    /// after it, a rollback, another block at its height, the same block once more), the committee of a height is the one the
    /// stored blocks carried. Through BlockValidatorService.ValidateBlock and BlockRollbackUtility.
    /// </summary>
    [Collection("DbContextSequential")]
    public class MembershipChainKeptRowsTests : MembershipChainTestBase
    {
        private CasterMembershipRecord _anchor = null!;

        private async Task StartTheChain()
        {
            await Start();
            _anchor = Record(3, 50, "prev", Casters.Take(4), "Promotion", Casters[3].Address);
            Hold(_anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = _anchor.RecordHash;
            Assert.True(await Take(NextBlock(null, new List<CasterMembershipRecord> { _anchor })));
        }

        private static async Task<bool> Take(Block block) => await BlockValidatorService.ValidateBlock(Relayed(block), false);

        private List<V> Seated(CasterMembershipRecord r) => Casters.Where(c => r.Casters.Any(m => m.Address == c.Address)).ToList();

        /// <summary>The next block, certified by the committee in force; with <paramref name="change"/> it carries the fourth caster's demotion, or its promotion when it is out.</summary>
        private Block Following(bool change)
        {
            var last = Carried(Tip + 1).Last();
            var seated = Seated(last);
            var next = !change ? null : seated.Count == 4
                ? Next(last, Casters.Take(3), "Demotion", Casters[3].Address, Tip + 1)
                : Next(last, Casters.Take(4), "Promotion", Casters[3].Address, Tip + 1);
            return NextBlock(seated.Take(3), next == null ? null : new List<CasterMembershipRecord> { next });
        }

        /// <summary>The records of the stored blocks below a height, read from the blocks themselves.</summary>
        private static List<CasterMembershipRecord> Carried(long height) => BlockchainData.GetBlocks().FindAll().ToList()
            .Where(b => b.Height < height && b.MembershipRun is { Count: > 0 }).OrderBy(b => b.Height).SelectMany(b => b.MembershipRun!).ToList();

        private static void EveryHeightAsTheBlocksCarriedIt()
        {
            static string Named(IEnumerable<CasterMembershipRecord>? records) => string.Join(",", (records ?? Enumerable.Empty<CasterMembershipRecord>()).Select(r => r.RecordHash));
            var from = Globals.MembershipChainHeight;
            foreach (var h in Enumerable.Range(0, (int)(Tip - from) + 4).Select(i => from + i).Append(5_000_000L).Append(long.MaxValue))
            {
                Assert.Equal(Named(Carried(h)), Named(MembershipChain.ChainAt(h)));
                Assert.Equal(Named(Carried(h)), Named(MembershipChain.ChainBefore(h)));
                var bySeq = MembershipChain.BySeqAt(h);
                foreach (var seq in Enumerable.Range(0, Carried(h).Count + 6)) // from below the anchor to past the last
                    Assert.Equal(Carried(h).LastOrDefault(r => r.RecordSeq == seq)?.RecordHash, bySeq(seq)?.RecordHash);
            }
            var changes = BlockchainData.GetBlocks().FindAll().ToList().Where(b => b.MembershipRun is { Count: > 0 }).Select(b => b.Height + 1).OrderBy(h => h).ToList();
            Assert.Equal(changes, MembershipChain.ChangeHeights(from - 1, Tip + 1));
        }

        /// <summary>
        /// Blocks that carry a record or none, and rollbacks of one to three of them, in random order: at every step each height, above
        /// the tip and below it, has the records the stored blocks carried.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public async Task EveryHeight_HasWhatTheStoredBlocksCarried_WhateverTheTipDid(int seed)
        {
            var random = new Random(seed);
            await StartTheChain();
            var first = Tip;
            var (carriers, rollbacks) = (0, 0);
            for (var step = 0; step < 40; step++)
            {
                if (random.Next(4) == 0 && Tip - first >= 3)
                {
                    Assert.True(await BlockRollbackUtility.RollbackBlocksFast(1 + random.Next(3)));
                    rollbacks++;
                }
                else
                {
                    var block = Following(random.Next(3) == 0);
                    if (block.MembershipRun != null) carriers++;
                    Assert.True(await Take(block));
                }
                if (random.Next(3) > 0) EveryHeightAsTheBlocksCarriedIt(); // not after every step: some tips are never asked about
            }
            EveryHeightAsTheBlocksCarriedIt();
            Assert.True(carriers > 3 && rollbacks > 3, $"{carriers} carriers, {rollbacks} rollbacks");
        }

        /// <summary>The block that carried a demotion is rolled back and taken again, the very same one: its demotion is out of force, and then in force again.</summary>
        [Fact]
        public async Task TheSameBlockTakenAgainAfterARollback_CountsAgain()
        {
            await StartTheChain();
            var carrier = Following(change: true);
            Assert.True(await Take(carrier));
            var demotion = carrier.MembershipRun![0];
            Assert.Equal(demotion.RecordHash, MembershipChain.RecordFor(5_000_000)!.RecordHash);

            // The blocks are removed while the old tip still stands, and somebody asks in between.
            var tip = Globals.LastBlock;
            BlockchainData.GetBlocks().DeleteMany(b => b.Height == carrier.Height);
            MembershipChain.ResetForTests();
            Assert.Equal(_anchor.RecordHash, MembershipChain.RecordFor(5_000_001)!.RecordHash);
            BlockRollbackUtility.RefreshInMemoryTip(carrier.Height - 1);
            Assert.Equal(_anchor.RecordHash, MembershipChain.RecordFor(5_000_001)!.RecordHash);
            Assert.Equal(_anchor.RecordHash, MembershipChain.RecordFor(carrier.Height + 1)!.RecordHash);

            Assert.True(await Take(carrier));
            Assert.Equal((tip.Height, tip.Hash), (Globals.LastBlock.Height, Globals.LastBlock.Hash));
            Assert.Equal(demotion.RecordHash, MembershipChain.RecordFor(5_000_001)!.RecordHash);
            Assert.Equal(_anchor.RecordHash, MembershipChain.RecordFor(carrier.Height)!.RecordHash);
        }

        /// <summary>The chain starts with the next block, which carries the anchor; the demotion after it.</summary>
        private async Task<(CasterMembershipRecord Anchor, CasterMembershipRecord Demotion)> StartAtTheAnchor()
        {
            await Start();
            var anchor = Record(3, 50, "prev", Casters.Take(4), "Promotion", Casters[3].Address);
            (Globals.MembershipChainHeight, Globals.MembershipAnchorRecordHash) = (Tip + 1, anchor.RecordHash);
            After("anchor", anchor);
            return (anchor, Record(4, Tip + 1, anchor.RecordHash, Casters.Take(3), "Demotion", Casters[3].Address));
        }

        /// <summary>The next block with its row, stored and made the tip as BlockchainData.AddBlock does, and nothing asked about it.</summary>
        private static Block After(string hash, CasterMembershipRecord? carried, bool tip = true)
        {
            var rows = DbContext.DB.GetCollection<MembershipChain.ChainRow>("rsrv_membership_chain");
            var block = new Block { Height = Tip + 1, Hash = hash, PrevHash = Globals.LastBlock.Hash, Transactions = new List<Transaction>() };
            if (carried == null) rows.Delete(block.Height);
            else rows.Upsert(new MembershipChain.ChainRow { Id = block.Height, BlockHash = hash, IsRun = true, Records = new List<CasterMembershipRecord> { carried } });
            BlockchainData.GetBlocks().Insert(block);
            if (tip) Globals.LastBlock = block;
            return block;
        }

        private static string InForce(long height) => MembershipChain.RecordFor(height)!.RecordHash;

        /// <summary>
        /// Somebody asks while the next block is stored and not the tip yet, and is answered with its record once it is. That block is
        /// rolled back: the same question is answered from the blocks that are left.
        /// </summary>
        [Fact]
        public async Task AnAnswerFinishedAfterTheNextBlock_IsNotKeptForTheTipBeforeIt()
        {
            var (anchor, demotion) = await StartAtTheAnchor();
            var reads = BridgeStoreReads.OpenBlocks();
            var next = After("carrier", demotion, tip: false);
            reads.BeforeQuery = _ =>
            {
                reads.BeforeQuery = null;
                Globals.LastBlock = next;
                MembershipChain.WriteRow(new Block { Height = 9_000_000 }); // forgets the answers kept, as the end of AddBlock does
            };
            Assert.Equal(demotion.RecordHash, InForce(5_000_000));
            Assert.Null(reads.BeforeQuery);
            Assert.Equal(demotion.RecordHash, InForce(5_000_000));

            BlockchainData.GetBlocks().DeleteMany(b => b.Height == next.Height);
            BlockRollbackUtility.RefreshInMemoryTip(next.Height - 1);
            Assert.Equal(anchor.RecordHash, InForce(5_000_000));
        }

        /// <summary>
        /// Somebody asks while the next block is stored, and has read all of its answer when that block became the tip and was rolled back
        /// again. Others ask from then on, without a pause: none of them is given that answer, not even as it is finished.
        /// </summary>
        [Fact]
        public async Task AnAnswerFinishedAfterARollback_IsSeenByNobody()
        {
            var (anchor, demotion) = await StartAtTheAnchor();
            var reads = BridgeStoreReads.OpenBlocks("rsrv_membership_chain");
            var (rounds, wrong) = (0, 0);
            for (; rounds < 100 && wrong == 0; rounds++)
            {
                var next = After("carrier", demotion, tip: false);
                DbContext.DB.GetCollection<MembershipChain.ChainRow>("rsrv_membership_chain").Upsert(new MembershipChain.ChainRow { Id = next.Height + 1, BlockHash = "no block's", IsRun = true });
                MembershipChain.WriteRow(new Block { Height = 9_000_000 }); // forgets the answers kept, as the next block's row does
                var (back, done, late, blocks) = (false, false, Environment.CurrentManagedThreadId, 0);
                var others = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
                {
                    while (!Volatile.Read(ref done))
                        if (Volatile.Read(ref back) && InForce(5_000_000) != anchor.RecordHash) Interlocked.Increment(ref wrong);
                })).ToList();
                others.ForEach(t => t.Start());
                reads.BeforeQuery = read =>
                {
                    if (Environment.CurrentManagedThreadId != late) return;
                    blocks = read.Collection == DbContext.RSRV_BLOCKS ? blocks + 1 : 0;
                    if (blocks < 2) return; // the carrier's row is read and believed; the row after it is the last one looked at
                    reads.BeforeQuery = null;
                    Globals.LastBlock = next;
                    BlockchainData.GetBlocks().DeleteMany(b => b.Height == next.Height);
                    BlockRollbackUtility.RefreshInMemoryTip(next.Height - 1);
                    Volatile.Write(ref back, true);
                    Thread.Sleep(1);
                };
                try
                {
                    Assert.Equal(demotion.RecordHash, InForce(5_000_000)); // what the late reading saw
                    Assert.Null(reads.BeforeQuery);
                }
                finally
                {
                    Volatile.Write(ref done, true); // or they would go on asking while the next test runs
                    others.ForEach(t => t.Join());
                }
            }
            Assert.True(wrong == 0, $"seen {wrong} time(s) in round {rounds}");
        }

        /// <summary>
        /// Somebody asks while two blocks are being removed and has read that the first is gone when both are back, the very same ones,
        /// and the next block is there. What that reading found is not what later blocks build on, nor when it had looked at the tip before
        /// any of that happened and keeps its rows only after it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARowReadWhileItsBlockWasGone_IsNotLeftOutOnceItIsBack(bool lookedAtTheTipBefore)
        {
            var (_, demotion) = await StartAtTheAnchor();
            var first = After("first", demotion);
            var second = Record(5, Tip + 1, demotion.RecordHash, Casters.Take(4), "Promotion", Casters[3].Address);
            After("second", second);
            var reads = BridgeStoreReads.OpenBlocks();
            BlockchainData.GetBlocks().DeleteMany(b => b.Height >= first.Height);
            var (asked, before, back) = (0, Globals.LastBlock, Globals.LastBlock);
            reads.BeforeQuery = _ =>
            {
                if (++asked < 3) return;                                    // the anchor's block and the first are read; the second is next
                reads.BeforeQuery = null;
                BlockRollbackUtility.RefreshInMemoryTip(first.Height - 1);
                After("first", demotion);
                After("second", second);
                Assert.Equal(3, MembershipChain.ChainAt(Tip + 1)!.Count);
                back = Globals.LastBlock;
                if (lookedAtTheTipBefore) Globals.LastBlock = before;       // the tip as that reading saw it
            };
            Assert.Equal(2, MembershipChain.ChainAt(5_000_000)!.Count);    // what the late reading saw
            Assert.Null(reads.BeforeQuery);
            Globals.LastBlock = back;
            After("third", null);
            Assert.Equal(3, MembershipChain.ChainAt(5_000_001)!.Count);
        }

        /// <summary>
        /// Rows read for one tip are not taken for another that nobody asked about in between: not when the block after it stands on another
        /// block of that height, and not when the same block is the tip once more and the rows were read while it was gone from the store.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RowsReadForOneTip_AreNotTakenForAnother(bool theSameBlock)
        {
            var (anchor, demotion) = await StartAtTheAnchor();
            var carrier = After("carrier", demotion);
            if (!theSameBlock) Assert.Equal(demotion.RecordHash, InForce(5_000_000));

            BlockchainData.GetBlocks().DeleteMany(b => b.Height == carrier.Height);
            if (theSameBlock) Assert.Equal(anchor.RecordHash, InForce(5_000_000));
            BlockRollbackUtility.RefreshInMemoryTip(carrier.Height - 1);
            After(theSameBlock ? "carrier" : "another", theSameBlock ? demotion : null);
            if (!theSameBlock) After("the one after it", null);

            Assert.Equal(theSameBlock ? demotion.RecordHash : anchor.RecordHash, InForce(5_000_001));
        }

        /// <summary>A chain's records that counts how many of them are looked at.</summary>
        private sealed class Looked : IReadOnlyList<CasterMembershipRecord>
        {
            private readonly List<CasterMembershipRecord> _records;
            public long At;
            public Looked(IEnumerable<CasterMembershipRecord> records) => _records = records.ToList();
            public CasterMembershipRecord this[int index] { get { At++; return _records[index]; } }
            public int Count => _records.Count;
            public IEnumerator<CasterMembershipRecord> GetEnumerator() { foreach (var r in _records) { At++; yield return r; } }
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        /// <summary>
        /// The committee's term is walked back over ten thousand records to the one that began it: a few records are looked at for each
        /// step, not all of those after it.
        /// </summary>
        [Fact]
        public void ALongTerm_IsWalkedBackWithoutGoingThroughTheListForEachStep()
        {
            const int records = 10_000;
            var chain = new Looked(Enumerable.Range(3, records).Select(seq => new CasterMembershipRecord
            {
                RecordSeq = seq, ChangeType = seq == 3 ? VreeElection.EmergencyElectionChangeType : "Promotion", LapseHeight = seq == 3 ? 5_000 : 0,
            }));
            var term = VreeElection.TermOf(chain[^1], seq => MembershipChain.BySeq(chain, seq));
            Assert.Equal(3, term!.RecordSeq);
            Assert.InRange(chain.At, records, 16 * records);
        }

        /// <summary>A look-up by number gives what a search from the list's end gives: also where a number is missing, or there twice.</summary>
        [Fact]
        public void ALookUpByNumber_GivesTheLastRecordOfThatNumber()
        {
            var random = new Random(1);
            for (var round = 0; round < 300; round++)
            {
                var seq = (long)random.Next(5);
                var chain = Enumerable.Range(0, random.Next(20)).Select(i => new CasterMembershipRecord { RecordSeq = seq += random.Next(8) switch { 0 => 0, 1 => 2, _ => 1 }, RecordHash = $"{i}" }).ToList();
                for (var asked = -1L; asked <= seq + 2; asked++)
                    Assert.Same(chain.LastOrDefault(r => r.RecordSeq == asked), MembershipChain.BySeq(chain, asked));
            }
        }

        /// <summary>A snapshot is restored to below blocks that carried records, and other blocks take their heights.</summary>
        [Fact]
        public async Task ASnapshotRestore_LeavesWhatTheRestoredChainCarried()
        {
            await StartTheChain();
            StateTreiStatusService.SetSynced(Tip);
            var slot = Tip;
            await StateSnapshotService.UpdateCycleAsync(slot, Globals.LastBlock.Hash);
            foreach (var change in new[] { true, false, true })
                Assert.True(await Take(Following(change)));
            EveryHeightAsTheBlocksCarriedIt();
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(slot));
            Assert.Equal(slot, Tip);
            EveryHeightAsTheBlocksCarriedIt();
            foreach (var change in new[] { false, true })
                Assert.True(await Take(Following(change)));
            EveryHeightAsTheBlocksCarriedIt();
        }

        /// <summary>
        /// Every kind of row: a run, an election or reset in force from its own block, one whose block the store does not hold, ones a
        /// rollback left behind, and one of a block that is stored and not the tip yet. Over random histories each height is answered as
        /// when its rows and the blocks they name are read for it alone.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public async Task EveryHeight_IsAnsweredAsWhenItsRowsAreReadForItAlone(int seed)
        {
            var random = new Random(seed);
            await Start();
            var record = Record(3, 50, "prev", Casters.Take(4), "Promotion", Casters[3].Address);
            var from = Tip + 1;
            (Globals.MembershipChainHeight, Globals.MembershipAnchorRecordHash) = (from, record.RecordHash);
            var rows = DbContext.DB.GetCollection<MembershipChain.ChainRow>("rsrv_membership_chain");
            var (nonce, ahead, lost, left) = (0, 0, 0, 0);

            void Store(Block block)
            {
                var kind = random.Next(5);
                if (block.Height == from) kind = 0;
                rows.Delete(block.Height);
                if (kind <= 2)
                {
                    if (block.Height > from) record = Record(record.RecordSeq + 1, block.Height, record.RecordHash, Casters.Take(3 + random.Next(2)), "Promotion");
                    rows.Upsert(new MembershipChain.ChainRow { Id = block.Height, BlockHash = kind == 2 ? "another" : block.Hash, IsRun = kind != 1, Records = new List<CasterMembershipRecord> { record } });
                    if (kind == 2) lost++;
                }
                MembershipChain.WriteRow(new Block { Height = 9_000_000 }); // no records: what every row written does to the answers kept
                BlockchainData.GetBlocks().Insert(block);
            }
            List<MembershipChain.ChainRow> Read(long low, long high) => rows.FindAll().Where(r => r.Id >= low && r.Id <= high).OrderBy(r => r.Id)
                .Where(r => BlockchainData.GetBlockByHeight(r.Id)?.Hash == r.BlockHash).ToList();
            string Alone(long height, bool carriedAtHeight)
            {
                var held = Read(from, carriedAtHeight ? height : height - 1).Where(r => !(r.IsRun && r.Id >= height)).ToList();
                return height <= from || held.Count == 0 || held[0].Id != from ? "none" : string.Join(",", held.SelectMany(r => r.Records).Select(r => r.RecordHash));
            }
            static string Named(List<CasterMembershipRecord>? records) => records == null ? "none" : string.Join(",", records.Select(r => r.RecordHash));
            void Look()
            {
                foreach (var h in Enumerable.Range(0, (int)(Tip - from) + 6).Select(i => from + i).Append(5_000_000L).OrderBy(_ => random.Next()))
                {
                    Assert.Equal(Alone(h, true), Named(MembershipChain.ChainAt(h)));
                    Assert.Equal(Alone(h, false), Named(MembershipChain.ChainBefore(h)));
                    var low = from + random.Next(20);
                    Assert.Equal(h <= low ? new List<long>() : Read(low, h).Select(r => r.IsRun ? r.Id + 1 : r.Id).Where(c => c > low && c <= h).ToList(), MembershipChain.ChangeHeights(low, h));
                }
            }

            for (var step = 0; step < 60; step++)
            {
                if (random.Next(5) == 0 && Tip > from + 4)
                {
                    var target = Tip - 1 - random.Next(3);
                    BlockchainData.GetBlocks().DeleteMany(b => b.Height > target);
                    BlockRollbackUtility.RefreshInMemoryTip(target);
                    left += rows.Count(r => r.Id > target);
                }
                else
                {
                    var block = new Block { Height = Tip + 1, Hash = $"block {Tip + 1} {++nonce}", PrevHash = Globals.LastBlock.Hash, Transactions = new List<Transaction>() };
                    Store(block);
                    if (random.Next(4) == 0) { Look(); ahead++; }
                    Globals.LastBlock = block;
                }
                if (random.Next(2) == 0) Look();
            }
            Look();
            Assert.True(ahead > 2 && lost > 2 && left > 2, $"{ahead} ahead of the tip, {lost} not stored, {left} left behind");
        }
    }
}
