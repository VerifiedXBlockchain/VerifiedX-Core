using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using Xunit.Abstractions;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The committee records a node holds itself decide who may certify a block the membership chain does not judge. They are answered from
    /// memory (<see cref="CasterMembershipStore.HeldForHeight"/>, <see cref="CasterMembershipStore.GetBySeq"/>, <see cref="CasterMembershipStore.RecordsFrom"/>): each answer is the one the
    /// store gives, whoever changed the records, however far that change got, and whoever was reading them meanwhile.
    /// </summary>
    [Collection("DbContextSequential")]
    public class OwnCommitteeRecordsTests : MembershipChainTestBase
    {
        private const string Rows = "rsrv_caster_membership";
        private const long Heights = 60;
        private readonly ITestOutputHelper _out;
        private readonly int _priorWait = CasterMembershipStore.TriedAgainAfterMs;

        public OwnCommitteeRecordsTests(ITestOutputHelper output) => _out = output;

        public override void Dispose()
        {
            StoreRoom.OpenForTests = null;
            CasterMembershipStore.TriedAgainAfterMs = _priorWait;
            base.Dispose();
        }

        private static LiteDB.ILiteCollection<CasterMembershipRecord> Stored => DbContext.DB_Config!.GetCollection<CasterMembershipRecord>(Rows);

        /// <summary>What governs a height as it was looked up for every question: the newest record as this node has it, else the store's.</summary>
        private static CasterMembershipRecord? StoredForHeight(long height)
        {
            var newest = CasterMembershipStore.GetCurrent();
            Assert.Equal(Stored.Query().OrderByDescending(x => x.RecordSeq).FirstOrDefault()?.RecordHash, newest?.RecordHash);
            if (newest == null || newest.EffectiveFromHeight <= height) return newest;
            return Stored.Query().Where(x => x.EffectiveFromHeight <= height).OrderByDescending(x => x.RecordSeq).FirstOrDefault();
        }

        private static string Text(object? record) => JsonConvert.SerializeObject(record);

        /// <summary>Asks as a request does, and gives the queries of the records it took.</summary>
        private static int Asked(Action ask)
        {
            var reads = 0;
            StoreRoom.OpenForTests = c => { if (c == Rows) Interlocked.Increment(ref reads); };
            try { using var request = StoreRoom.ForARequest("a"); ask(); }
            finally { StoreRoom.OpenForTests = null; }
            return reads;
        }

        /// <summary>Every height and every sequence, asked in any order, is answered as the store answers it.</summary>
        private static void IsAsStored(Random random, string after)
        {
            var newest = Stored.Query().OrderByDescending(x => x.RecordSeq).FirstOrDefault()?.RecordSeq ?? 0;
            var seqs = Enumerable.Range(-1, (int)newest + 4).ToList();
            var asks = Enumerable.Range(-1, (int)Heights + 3).Select(h => (What: "height", At: (long)h)).Concat(seqs.Select(s => (What: "sequence", At: (long)s))).Concat(seqs.Select(s => (What: "from sequence", At: (long)s))).OrderBy(_ => random.Next()).ToList();
            foreach (var (what, at) in asks)
            {
                var given = Text(what switch { "height" => CasterMembershipStore.HeldForHeight(at), "sequence" => CasterMembershipStore.GetBySeq(at), _ => CasterMembershipStore.RecordsFrom(at) });
                var stored = Text(what switch { "height" => StoredForHeight(at), "sequence" => at < 0 ? null : Stored.FindById(at), _ => Stored.Query().Where(x => x.RecordSeq >= at).ToList() });
                Assert.True(stored == given, $"{after}: {what} {at}");
            }
        }

        /// <summary>A peer's history that fails once <paramref name="after"/> of its records were read.</summary>
        private sealed class Breaks : IReadOnlyList<CasterMembershipRecord>
        {
            private readonly List<CasterMembershipRecord> _records;
            private readonly int _after;
            public Breaks(List<CasterMembershipRecord> records, int after) => (_records, _after) = (records, after);
            public CasterMembershipRecord this[int index] => _records[index];
            public int Count => _records.Count;
            public IEnumerator<CasterMembershipRecord> GetEnumerator()
            {
                for (var i = 0; i < _records.Count; i++) yield return i < _after ? _records[i] : throw new InvalidOperationException("the store fails");
            }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        /// <summary>
        /// A hundred and fifty changes by everything that writes the records, some of which fail half way; an election may take effect below the one
        /// before it, so the records' heights go up and down.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(6)]
        public async Task WhateverChangesTheRecords_EachIsAnsweredAsTheStoreDoes(int seed)
        {
            await Start();
            var random = new Random(seed);
            var committee = Casters.Take(4).ToList();
            var made = 0;
            CasterMembershipRecord Made(long seq, string prev, string? type = null, long? effective = null)
            {
                var r = Record(seq, effective ?? random.Next(1, (int)Heights), prev, committee, type ?? new[] { "Promotion", "Demotion", VreeElection.EmergencyElectionChangeType }[random.Next(3)]);
                r.RecordHash = $"{++made:x64}";
                return r;
            }
            var changed = new Dictionary<string, int>();
            for (var step = 0; step < 150; step++)
            {
                var all = CasterMembershipStore.GetSince(-1);
                if (all.Count == 0)
                {
                    Hold(Made(random.Next(0, 3), "none"));
                    continue;
                }
                var newest = all[^1];
                var from = all[random.Next(all.Count)];
                var before = Text(newest) + all.Count;
                var what = step % 40 == 39 ? "a reset" : random.Next(all.Count > 12 ? 100 : 70) switch
                {
                    < 20 => "a block's record, the next",
                    < 30 => "a block's record, in place of others",
                    < 38 => "an announced record",
                    < 46 => "the chain's records",
                    < 52 => "the chain's records, failing",
                    < 57 => "records put back",
                    < 62 => "records put back, failing",
                    < 66 => "the peers' history",
                    < 70 => "the peers' history, failing",
                    _ => "the chain's records",
                };
                var (threw, failing) = (false, what.EndsWith("failing"));
                List<CasterMembershipRecord> Follow(int add)
                {
                    var follow = all.TakeWhile(r => r.RecordSeq <= from.RecordSeq).ToList();
                    for (var i = 0; i < add; i++) follow.Add(Made(follow[^1].RecordSeq + 1, follow[^1].RecordHash));
                    return follow;
                }
                try
                {
                    switch (what)
                    {
                        case "a block's record, the next":
                            Assert.True(CasterMembershipStore.AdoptCarried(Made(newest.RecordSeq + 1, newest.RecordHash), out _));
                            break;
                        case "a block's record, in place of others":
                            CasterMembershipStore.AdoptCarried(Made(from.RecordSeq, from.PrevRecordHash, effective: random.Next(1, 8)), out _);
                            break;
                        case "an announced record":
                            // Its signatures are judged, so it follows a record with a hash of its own.
                            var signed = Next(newest, committee, "Demotion", "", newest.EffectiveFromHeight + 1);
                            Assert.True(CasterMembershipStore.TryAppend(signed, out var refused, fromSync: true), refused);
                            break;
                        case "the chain's records":
                        case "the chain's records, failing":
                            var follow = Follow(random.Next(0, 3));
                            if (failing) follow.Add(null!);
                            CasterMembershipStore.FollowChain(follow, Tip + 1);
                            break;
                        case "records put back":
                        case "records put back, failing":
                            var back = Enumerable.Range(0, random.Next(1, 4)).Select(i => Made(newest.RecordSeq + i, "back")).ToList();
                            if (failing) back.Add(null!);
                            CasterMembershipStore.RestoreRecordsFrom(newest, back);
                            break;
                        case "the peers' history":
                        case "the peers' history, failing":
                            var history = Follow(3);
                            var replaced = CasterMembershipStore.ReplaceHistory(failing ? new Breaks(history, history.Count - 1) : history, from.RecordSeq, newest.RecordHash, Tip, Globals.LastBlock.Hash, out var why);
                            Assert.True(replaced == !failing, why);
                            break;
                        default:
                            CasterMembershipStore.ClearAllForOperatorReset();
                            break;
                    }
                }
                catch (NullReferenceException) when (failing) { threw = true; }
                if (random.Next(4) > 0) CasterMembershipStore.GetCurrent(); // else the first to ask finds the newest record not looked up yet
                IsAsStored(random, $"seed {seed}, step {step}, {what}");
                var now = CasterMembershipStore.GetSince(-1);
                if ((now.Count == 0 ? "" : Text(now[^1]) + now.Count) != before || threw) changed[what] = changed.GetValueOrDefault(what) + 1;
                if (now.Count == 0) continue;
                CasterMembershipStore.GetCurrent();
                CasterMembershipStore.GetBySeq(0);
                Assert.Equal(0, Asked(() => { for (var h = 0; h <= Heights; h++) { CasterMembershipStore.HeldForHeight(h); CasterMembershipStore.GetBySeq(h); CasterMembershipStore.RecordsFrom(h); } }));
            }
            _out.WriteLine(string.Join("; ", changed.Select(c => $"{c.Key}: {c.Value}")));
            Assert.Equal(new[] { "a block's record, in place of others", "a block's record, the next", "a reset", "an announced record", "records put back", "records put back, failing", "the chain's records", "the chain's records, failing", "the peers' history" },
                changed.Keys.OrderBy(k => k, StringComparer.Ordinal)); // (the peers' history that fails is taken back, and leaves what was)
        }

        /// <summary>Three records in force from 10, 20 and 30; the newest looked up.</summary>
        private async Task<List<CasterMembershipRecord>> Three()
        {
            await Start();
            var records = new List<CasterMembershipRecord>();
            for (var seq = 1; seq <= 3; seq++) records.Add(Record(seq, seq * 10, records.LastOrDefault()?.RecordHash ?? "none", Casters.Take(4), "Promotion"));
            foreach (var r in records) Hold(r);
            CasterMembershipStore.GetCurrent();
            return records;
        }

        /// <summary>Runs once, as the records are read for a request, on a thread and flow of its own.</summary>
        private static void OnceAsTheyAreRead(Action step)
        {
            var ran = 0;
            StoreRoom.OpenForTests = c =>
            {
                if (c != Rows || Interlocked.Exchange(ref ran, 1) == 1) return;
                using (ExecutionContext.SuppressFlow()) Task.Run(step).GetAwaiter().GetResult();
            };
        }

        /// <summary>The records change while they are read, all the way or half of it: what was read before is given to nobody after.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RecordsThatChangeWhileTheyAreRead_AreReadAgain(bool failing)
        {
            var records = await Three();
            var other = Record(3, 25, records[1].RecordHash, Casters.Skip(1).Take(4), "Promotion");
            OnceAsTheyAreRead(() =>
            {
                if (failing) Assert.Throws<NullReferenceException>(() => { CasterMembershipStore.RestoreRecordsFrom(records[2], new List<CasterMembershipRecord> { other, null! }); });
                else Assert.True(CasterMembershipStore.RestoreRecordsFrom(records[2], new List<CasterMembershipRecord> { other }));
                CasterMembershipStore.GetCurrent();
            });
            using (StoreRoom.ForARequest("a")) CasterMembershipStore.GetBySeq(1);
            StoreRoom.OpenForTests = null;
            Assert.Equal(other.RecordHash, CasterMembershipStore.GetBySeq(3)!.RecordHash);
            Assert.Equal(other.RecordHash, CasterMembershipStore.HeldForHeight(25)!.RecordHash);
            Assert.Equal(records[1].RecordHash, CasterMembershipStore.HeldForHeight(24)!.RecordHash);
            IsAsStored(new Random(1), "after the change");
        }

        /// <summary>While one request reads the records, slowly, nobody else waits for it: who signs asks the store, as it always did.</summary>
        [Fact]
        public async Task NobodyWaits_ForAnotherThatReadsTheRecords()
        {
            var records = await Three();
            using var release = new ManualResetEventSlim();
            using var reading = new ManualResetEventSlim();
            var ran = 0;
            StoreRoom.OpenForTests = c => { if (c == Rows && Interlocked.Exchange(ref ran, 1) == 0) { reading.Set(); release.Wait(30_000); } };
            var slow = Task.Run(() => { using var request = StoreRoom.ForARequest("a"); return CasterMembershipStore.GetBySeq(1); });
            try
            {
                Assert.True(reading.Wait(10_000));
                var other = await Task.Run(() => (CasterMembershipStore.GetBySeq(2), CasterMembershipStore.HeldForHeight(15))).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal((records[1].RecordHash, records[0].RecordHash), (other.Item1!.RecordHash, other.Item2!.RecordHash));
            }
            finally { release.Set(); }
            Assert.Equal(records[0].RecordHash, (await slow)!.RecordHash);
            Assert.Equal(0, Asked(() => CasterMembershipStore.GetBySeq(2)));
        }

        /// <summary>
        /// A record that cannot be read keeps nobody from the others, nor a block that is judged by one of them from being taken; all of them
        /// are tried once for each change, not for each question.
        /// </summary>
        [Fact]
        public async Task ARecordThatCannotBeRead_LeavesTheOthersReadable()
        {
            var records = await Three();
            StoreBufferPoolTests.Misshape(DbContext.DB_Config, Rows, 1L, "LapseHeight");
            CasterMembershipStore.InvalidateCache();
            CasterMembershipStore.GetCurrent();
            using (var watch = NodeStateFaultException.Watching())
            {
                Assert.Equal(records[1].RecordHash, CasterMembershipStore.GetBySeq(2)!.RecordHash);
                Assert.Equal(records[1].RecordHash, CasterMembershipStore.HeldForHeight(29)!.RecordHash);
                Assert.Null(watch.Seen);
                Assert.False(watch.StoreFailed);
            }
            Assert.ThrowsAny<Exception>(() => CasterMembershipStore.GetBySeq(1));
            Assert.Equal(10, Asked(() => { for (var i = 0; i < 10; i++) CasterMembershipStore.GetBySeq(2); }));
            Stored.Upsert(1L, records[0]);
            CasterMembershipStore.InvalidateCache();
            IsAsStored(new Random(1), "once it can be read again");
            Assert.Equal(0, Asked(() => CasterMembershipStore.GetBySeq(1)));
        }

        /// <summary>A store that has no room for the reading says so, as it does for a single record, and is asked again.</summary>
        [Fact]
        public async Task AFullStore_IsAskedAgain()
        {
            var records = await Three();
            StoreRoom.OpenForTests = c => { if (c == Rows) throw new StoreRoom.NoRoom(); };
            using (StoreRoom.ForARequest("a")) Assert.True(StateData.IsStoreFull(Assert.ThrowsAny<Exception>(() => CasterMembershipStore.GetBySeq(1))));
            StoreRoom.OpenForTests = null;
            Assert.Equal(1, Asked(() => Assert.Equal(records[0].RecordHash, CasterMembershipStore.GetBySeq(1)!.RecordHash)));
            Assert.Equal(0, Asked(() => CasterMembershipStore.GetBySeq(2)));
        }

        /// <summary>A reading that failed once, though every record can be read, is tried again after a while, not only once the records change.</summary>
        [Fact]
        public async Task AReadingThatFailedOnce_IsTriedAgainAfterAWhile()
        {
            var records = await Three();
            var failed = 0;
            StoreRoom.OpenForTests = c => { if (c == Rows && Interlocked.Exchange(ref failed, 1) == 0) throw new InvalidOperationException("the store fails once"); };
            using (StoreRoom.ForARequest("a")) Assert.Equal(records[0].RecordHash, CasterMembershipStore.GetBySeq(1)!.RecordHash);
            Assert.Equal(1, failed);
            Assert.Equal(10, Asked(() => { for (var i = 0; i < 10; i++) CasterMembershipStore.GetBySeq(2); }));
            CasterMembershipStore.TriedAgainAfterMs = 0;
            Assert.Equal(1, Asked(() => { for (var i = 0; i < 10; i++) Assert.Equal(records[1].RecordHash, CasterMembershipStore.GetBySeq(2)!.RecordHash); }));
            IsAsStored(new Random(1), "once they could be read");
        }

        /// <summary>
        /// This node holds a demotion that no block has carried yet. Elections and seed resets that nobody signed are announced to it, each on
        /// the chain's record and so in place of that demotion: they are refused, and none of them has the node read its records again.
        /// </summary>
        [Theory]
        [InlineData(VreeElection.ScheduledRotationChangeType)]
        [InlineData(VreeElection.EmergencyElectionChangeType)]
        [InlineData(CasterMembershipStore.BootstrapResetChangeType)]
        public async Task UnsignedAnnouncesInPlaceOfAHeldRecord_ReadNoRecordAgain(string type)
        {
            var anchor = (await Three())[^1];
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = anchor.RecordHash;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { anchor })), false));
            var held = Next(anchor, Casters.Take(3), "Demotion", Casters[3].Address, Tip + 2);
            Assert.True(CasterMembershipStore.TryAppend(held, out var why), why);
            Globals.ValidatorAddress = Casters[0].Address;
            var reads = BridgeStoreReads.OpenOwnCommitteeRecords();
            CasterMembershipStore.GetCurrent();
            CasterMembershipStore.GetBySeq(1);

            var api = new ValidatorController { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            var refusals = new HashSet<string>();
            var read = reads.During(() =>
            {
                for (var i = 0; i < 20; i++)
                {
                    var unsigned = Record(anchor.RecordSeq + 1, Tip + 50 + i, anchor.RecordHash, Casters.Take(4), type);
                    unsigned.Signatures = new List<RecordSignature>();
                    refusals.Add((string)Assert.IsType<ConflictObjectResult>(api.AnnounceMembershipRecord(unsigned).Result).Value!);
                }
            });
            _out.WriteLine($"{type}: {read.Count} queries; {string.Join(" | ", refusals)}");
            Assert.Empty(read);
            Assert.Equal(held.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
        }

        /// <summary>The membership chain starts with the block after the tip, which carries the newest of three records this node holds.</summary>
        private async Task<CasterMembershipRecord> ChainFromTheThird()
        {
            var anchor = (await Three())[^1];
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = anchor.RecordHash;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { anchor })), false));
            return anchor;
        }

        /// <summary>
        /// After each block this node's records are compared with the chain's. Forty of the chain's and one that no block has carried yet, with
        /// the mark of who signed it: blocks that carry none have none of them read again. The next one that carries a record has.
        /// </summary>
        [Fact]
        public async Task ABlockWithoutARecord_HasNoneOfThisNodesOwnReadAgain()
        {
            var last = await ChainFromTheThird();
            Task<bool> Take(List<CasterMembershipRecord>? run) => BlockValidatorService.ValidateBlock(Relayed(NextBlock(Casters.Where(c => last.Casters.Any(m => m.Address == c.Address)).Take(3), run)), false);
            for (var i = 0; i < 5; i++)
            {
                var run = new List<CasterMembershipRecord>();
                for (var j = 0; j < MembershipChain.MaxRunRecords; j++)
                {
                    var from = Math.Max(last.EffectiveFromHeight + 1, Tip - 10); // the last of them is in force by the next block, or soon after
                    run.Add(last = last.Casters.Count == 4 ? Next(last, Casters.Take(3), "Demotion", Casters[3].Address, from) : Next(last, Casters.Take(4), "Promotion", Casters[3].Address, from));
                }
                while (Tip + 1 < last.EffectiveFromHeight) Assert.True(await Take(null));
                Assert.True(await Take(run));
            }
            var pending = Next(last, Casters.Take(3), "Demotion", Casters[3].Address, Tip + 25);
            Assert.True(CasterMembershipStore.TryAppend(pending, out var why), why);
            Assert.True(CasterMembershipStore.TryMarkSigned(pending.RecordSeq, pending.RecordHash, CasterMembershipStore.ComputeCasterSetHash(pending), pending.EffectiveFromHeight), "marked");
            Assert.Equal(last.RecordHash, MembershipChain.RecordFor(Tip + 1)!.RecordHash);

            var reads = BridgeStoreReads.OpenOwnCommitteeRecords();
            Assert.True(await Take(null)); // the store was opened again: the records are read once
            var read = await reads.DuringAsync(async () => { for (var i = 0; i < 5; i++) Assert.True(await Take(null)); });
            _out.WriteLine($"{Stored.Count()} records, 5 blocks: {read.Count} queries");
            Assert.Empty(read);
            Assert.Equal(pending.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
        }

        /// <summary>
        /// What following the chain leaves of the records, by what is stored alone: from the first of the chain's records held otherwise its own take
        /// their place (the chain's first only where it is the first record of all), and what is held above them goes once the chain can no longer carry it.
        /// </summary>
        private static List<CasterMembershipRecord> FollowedByTheStore(List<CasterMembershipRecord> held, List<CasterMembershipRecord> chain, long next)
        {
            static bool Same(CasterMembershipRecord? a, CasterMembershipRecord b) => string.Equals(a?.RecordHash, b.RecordHash, StringComparison.OrdinalIgnoreCase);
            var differs = chain.FindIndex(r => !Same(held.Find(h => h.RecordSeq == r.RecordSeq), r));
            if (differs > 0 || (differs == 0 && chain[0].RecordSeq == 0)) held = held.Where(h => h.RecordSeq < chain[differs].RecordSeq).Concat(chain.Skip(differs)).ToList();
            var head = chain[^1];
            var first = held.Find(h => h.RecordSeq > head.RecordSeq);
            if (first == null || !Same(held.Find(h => h.RecordSeq == head.RecordSeq), head)) return held;
            var goes = MembershipChain.IsRunType(first.ChangeType) ? !Same(new CasterMembershipRecord { RecordHash = first.PrevRecordHash }, head) || !MembershipChain.MayStillCarry(first, next)
                : first.EffectiveFromHeight < next;
            return goes ? held.Where(h => h.RecordSeq <= head.RecordSeq).ToList() : held;
        }

        /// <summary>
        /// Random records held and random chains to follow, which agree up to somewhere or not at all, with the records known to memory, or the newest
        /// not looked up yet: what is left is what the store alone would have it, and each record is answered so.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public async Task FollowingTheChain_LeavesWhatIsStoredSays(int seed)
        {
            await ChainFromTheThird();
            var random = new Random(seed);
            var next = Tip + 1;
            var made = 0;
            var types = new[] { "Promotion", "Demotion", VreeElection.EmergencyElectionChangeType, CasterMembershipStore.BootstrapResetChangeType };
            List<CasterMembershipRecord> After(IEnumerable<CasterMembershipRecord> start, int add)
            {
                var records = start.ToList();
                for (var i = 0; i < add; i++)
                {
                    var r = Record(records.Count == 0 ? 0 : records[^1].RecordSeq + 1, next + random.Next(-40, 10), random.Next(8) == 0 ? "another" : records.LastOrDefault()?.RecordHash ?? "none", Casters.Take(4), types[random.Next(4)]);
                    r.RecordHash = $"{++made:x64}";
                    records.Add(r);
                }
                return records;
            }
            var (rewritten, dropped, left) = (0, 0, 0);
            for (var step = 0; step < 150; step++)
            {
                CasterMembershipStore.ClearAllForOperatorReset();
                var common = After(Array.Empty<CasterMembershipRecord>(), random.Next(0, 8));
                var held = After(common, random.Next(common.Count == 0 ? 1 : 0, 4));
                var chain = After(common, random.Next(common.Count == 0 ? 1 : 0, 4)).Skip(random.Next(Math.Max(1, common.Count))).ToList();
                foreach (var r in held) Stored.Upsert(r.RecordSeq, r);
                CasterMembershipStore.InvalidateCache();
                if (random.Next(3) > 0) { CasterMembershipStore.GetCurrent(); CasterMembershipStore.GetBySeq(1); }
                var expected = FollowedByTheStore(held, chain, next);
                Assert.Equal(expected[^1].RecordHash != held[^1].RecordHash, CasterMembershipStore.FollowChain(chain, next));
                Assert.Equal(expected.Select(r => (r.RecordSeq, r.RecordHash)), Stored.Query().OrderBy(x => x.RecordSeq).ToList().Select(r => (r.RecordSeq, r.RecordHash)));
                IsAsStored(random, $"seed {seed}, step {step}");
                if (expected.Count < held.Count && expected.All(e => held.Any(h => h.RecordHash == e.RecordHash))) dropped++;
                else if (expected[^1].RecordHash != held[^1].RecordHash) rewritten++;
                else left++;
            }
            _out.WriteLine($"{rewritten} followed the chain, {dropped} dropped what it can no longer carry, {left} left");
            Assert.True(rewritten > 5 && dropped > 5 && left > 5, $"{rewritten}, {dropped}, {left}");
        }

        /// <summary>
        /// Elections that nobody signed, each for a height this node's chain has passed, are announced to a node whose block there is full: they are
        /// refused, and none of them has the whole block read.
        /// </summary>
        [Theory]
        [InlineData(VreeElection.ScheduledRotationChangeType)]
        [InlineData(VreeElection.EmergencyElectionChangeType)]
        public async Task UnsignedElectionsForAPassedHeight_HaveNoWholeBlockRead(string type)
        {
            var anchor = await ChainFromTheThird();
            Globals.ValidatorAddress = Casters[0].Address;
            var at = Tip;
            var prior = Globals.VreeActivationHeight;
            Globals.VreeActivationHeight = 1;
            try
            {
                var full = BlockchainData.GetBlockByHeight(at)!;
                full.Transactions = Enumerable.Range(0, 2_990).Select(i => new Transaction { Hash = $"t{i}", FromAddress = "a", ToAddress = "b", Amount = 1, Data = new string('x', 500) }).ToList();
                BlockchainData.GetBlocks().DeleteMany(b => b.Height == at);
                BlockchainData.GetBlocks().Insert(full);
                var api = new ValidatorController { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
                var before = BlockchainData.WholeBlockReadsForTests;
                for (var i = 0; i < 20; i++)
                {
                    var unsigned = Record(anchor.RecordSeq + 1, at, anchor.RecordHash, Casters.Take(4), type);
                    unsigned.Signatures = Enumerable.Range(0, 5).Select(k => new RecordSignature { SignerAddress = $"nobody{i}-{k}", Signature = "none" }).ToList();
                    Assert.Contains("this chain's block there is not this record's", (string)Assert.IsType<ConflictObjectResult>(api.AnnounceMembershipRecord(unsigned).Result).Value!);
                }
                Assert.Equal(before, BlockchainData.WholeBlockReadsForTests);
            }
            finally { Globals.VreeActivationHeight = prior; }
        }

        /// <summary>A block read without its transactions is the stored block in all else, whichever of its fields it has.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABlockReadWithoutItsTransactions_IsTheStoredBlockInAllElse(bool carriesRecords)
        {
            await Start();
            var block = NextBlock(Casters.Take(3), carriesRecords ? new List<CasterMembershipRecord> { Record(4, 9, "prev", Casters.Take(3), "Demotion") } : null);
            if (carriesRecords) (block.MembershipRecord, block.VrfProof, block.VrfMix, block.StateRoot) = (Record(5, 10, "prev", Casters.Take(4), VreeElection.EmergencyElectionChangeType), "proof", "mix", "root");
            BlockchainData.GetBlocks().Insert(block);
            var whole = BlockchainData.GetBlockByHeight(block.Height)!;
            var without = BlockchainData.StoredBlockWithoutTransactionsAt(block.Height)!;
            Assert.NotEmpty(whole.Transactions);
            Assert.Null(without.Transactions);
            whole.Transactions = without.Transactions = new List<Transaction>();
            Assert.Equal(Text(whole), Text(without));
            Assert.Equal(block.Hash, without.Hash);
            Assert.Equal(carriesRecords, without.MembershipRun != null && without.MembershipRecord != null);
            Assert.Null(BlockchainData.StoredBlockWithoutTransactionsAt(block.Height + 1));
        }
    }
}
