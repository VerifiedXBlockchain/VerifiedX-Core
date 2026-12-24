using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A Base burn's exit, its redemption, the locks its unlock drew and its refund are found by the burn's id, whatever
    /// form it was written in. Those records are kept for good, so a look-up reads only the records of the burn it asks
    /// about, however many the chain holds, and gives the answer that reading all of them gives.
    /// </summary>
    [Collection("DbContextSequential")]
    public class BridgeBurnLookupTests : IDisposable
    {
        private const int Past = 400;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;

        public BridgeBurnLookupTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"bbl_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string Hash() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

        /// <summary>The chain's past: exits paid and failed, the redeemed burns, the locks drawn for them, and refunds.</summary>
        internal static void FillThePast(int records, string vault = "vault")
        {
            var burns = Enumerable.Range(0, records).Select(i => "0x" + Hash() + (i % 4 == 0 ? ":" + i : "")).ToList();
            VBTCBridgeBtcExitState.GetCollection().InsertBulk(burns.Select((b, i) => new VBTCBridgeBtcExitState
            {
                BaseBurnTxHash = b, LockId = "l" + i, SmartContractUID = vault, OwnerAddress = "xCaster", Amount = 0.0003M, AmountSats = 30_000, ExitTxHash = Hash(), ExitVfxHeight = 1,
                IsComplete = true, BtcTxHash = i % 3 == 0 ? "FAILED:" + Hash() : Hash(), AllocationsJson = "[]", DrawnAllocationsJson = "[]", LastModifiedHeight = 1,
            }));
            VBTCBridgeConsumedBurn.GetCollection().InsertBulk(burns.Select(b => new VBTCBridgeConsumedBurn { BaseBurnTxHash = VBTCBridgeConsumedBurn.Normalize(b), TxType = "BTC_EXIT_COMPLETE", BlockHeight = 1 }));
            VBTCBridgeLockState.GetCollection().InsertBulk(Enumerable.Range(0, records).Select(i => new VBTCBridgeLockState
            {
                LockId = "past-" + Hash(), SmartContractUID = vault, OwnerAddress = "xHolder", Amount = 0.0003M, AmountSats = 30_000, UnlockedAmount = 0.0003M, UnlockedAmountSats = 30_000,
                IsUnlocked = true, ExitBurnTxHash = "0x" + Hash(),
            }));
            VBTCBridgeRefundState.GetCollection().InsertBulk(Enumerable.Range(0, records).Select(_ => "0x" + Hash()).Select(b => new VBTCBridgeRefundState
            {
                RefundId = b, BaseBurnTxHash = b, BaseBurner = "0x" + new string('b', 40), AmountSats = 5_000, Reason = VBTCBridgeRefundState.BelowSmallestExitReason, VfxHeight = 1,
            }));
        }

        private static readonly (string Name, Action<string> Ask)[] LookUps =
        {
            ("the burn's exit", b => VBTCBridgeBtcExitState.GetByBurnHash(b)),
            ("whether it was used", b => VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(b)),
            ("whether it was redeemed", b => VBTCBridgeConsumedBurn.IsConsumed(b)),
            ("the block that redeemed it", b => VBTCBridgeConsumedBurn.RedeemedAtHeight(b)),
            ("whether it was refunded", b => VBTCBridgeRefundState.IsBurnRefunded(b)),
            ("the block that refunded it", b => VBTCBridgeRefundState.RefundedAtHeight(b)),
            ("the exits a signing reference names", b => VBTCBridgeBtcExitState.FindByBurnHashPrefix(BaseBridgeService.BurnSigningPrefix(b))),
            ("the exits a whole signing reference names", b => VBTCBridgeBtcExitState.FindByBurnHashPrefix(b)),
        };

        /// <summary>Counted at the database: no look-up goes through a store, and each reads only what the burn has.</summary>
        [Fact]
        public void ALookUp_ReadsOnlyTheRecordsOfItsBurn_HoweverManyTheChainHolds()
        {
            var bare = "0x" + Hash();
            var positioned = "0x" + Hash();
            foreach (var burn in new[] { bare, positioned + ":2" })
            {
                VBTCBridgeBtcExitState.GetCollection().Insert(new VBTCBridgeBtcExitState { BaseBurnTxHash = burn, ExitTxHash = "tx", BtcTxHash = "FAILED:tx" });
                VBTCBridgeRefundState.GetCollection().Insert(new VBTCBridgeRefundState { RefundId = burn, BaseBurnTxHash = burn, VfxHeight = 7 });
                VBTCBridgeRefundState.GetCollection().Insert(new VBTCBridgeRefundState { RefundId = burn + "#vault:1", BaseBurnTxHash = burn, VfxHeight = 7 }); // of one part of an exit
            }
            FillThePast(Past);
            var reads = BridgeStoreReads.Open();
            var asked = new[]
            {
                bare, bare.ToUpperInvariant(), positioned, positioned + ":2", positioned + ":3", "0x" + Hash(), "0x" + Hash() + ":1",
                "%", "%:1", "_", "0x", ":", ":1", "x", new string('a', 5_000), new string('%', 300), // what a transaction may name before it is refused
            };
            foreach (var (name, ask) in LookUps)
                foreach (var burn in asked)
                {
                    var of = name.Contains("reference") && burn.Length < 60 ? null : reads.During(() => ask(burn)); // a reference is a burn's own
                    if (of == null) continue;
                    var told = $"{name}, asked for {burn[..Math.Min(burn.Length, 80)]}:{Environment.NewLine}{string.Join(Environment.NewLine, of)}";
                    Assert.True(BridgeStoreReads.Full(of).Count == 0, told);
                    Assert.True(of.Sum(r => r.Records) <= 4, told);
                }
        }

        /// <summary>A signing reference comes from another node. One whose burn part is no hash, or fewer than eight digits of one, finds no exit, and nothing is read for it.</summary>
        [Theory]
        [InlineData("")]
        [InlineData(":1")]
        [InlineData(" :1")]
        [InlineData("0x")]
        [InlineData("0X:1")]
        [InlineData("0x0x")]
        [InlineData("0x0x:1")]
        [InlineData("\u200b")] // the database compares as if these were not there
        [InlineData("\u200b:1")]
        [InlineData("0x\u00ad:1")]
        [InlineData("\u0000\u0000\u0000\u0000\u0000\u0000\u0000\u0000\u0000\u0000\u0000\u0000\u0000\u0000\u0000\u0000:1")]
        [InlineData("a")]
        [InlineData("0xaaaaaaa:1")]
        [InlineData("gggggggggggggggg:1")]
        [InlineData("%")]
        public void ASigningReferenceWithoutAHash_FindsNoExit_AndReadsNothing(string reference)
        {
            foreach (var burn in new[] { "0x" + new string('a', 64), "0x" + new string('a', 64) + ":1" })
                VBTCBridgeBtcExitState.GetCollection().Insert(new VBTCBridgeBtcExitState { BaseBurnTxHash = burn, ExitTxHash = "tx" });
            var reads = BridgeStoreReads.Open();
            Assert.Empty(reads.During(() => Assert.Empty(VBTCBridgeBtcExitState.FindByBurnHashPrefix(reference))));
            Assert.Equal("0x" + new string('a', 64) + ":1", Assert.Single(VBTCBridgeBtcExitState.FindByBurnHashPrefix("0xaaaaaaaa:1")).BaseBurnTxHash);
        }

        /// <summary>Many burns asked for at once, as the Base watcher does: their own records, not the store.</summary>
        [Fact]
        public void ManyBurnsAtOnce_ReadOnlyTheirOwnRecords()
        {
            FillThePast(Past);
            var held = VBTCBridgeBtcExitState.GetCollection().FindAll().Where(x => !x.IsFailedRecord).Select(x => x.BaseBurnTxHash).Take(10).ToList();
            var asked = held.Concat(Enumerable.Range(0, 50).Select(_ => "0x" + Hash())).ToList();
            var reads = BridgeStoreReads.Open();
            Dictionary<string, long>? found = null;
            var of = reads.During(() => found = VBTCBridgeConsumedBurn.RedeemedAtHeights(asked));
            Assert.Equal(held.OrderBy(b => b), found!.Keys.OrderBy(b => b));
            Assert.Empty(BridgeStoreReads.Full(of));
            Assert.Equal(20, of.Sum(r => r.Records)); // each one's exit and its redemption
        }

        // ── The same answers ────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Every record of the four stores, and the answers that judging each of them gives, in the order of the store. For a
        /// burn's id these are the answers from before the indexes; the redeemed burns' look-ups then read "%" and "_" as patterns.
        /// </summary>
        private sealed class Everything
        {
            private readonly List<VBTCBridgeBtcExitState> _exits = VBTCBridgeBtcExitState.GetCollection().FindAll().ToList();
            private readonly List<VBTCBridgeConsumedBurn> _redeemed = VBTCBridgeConsumedBurn.GetCollection().FindAll().ToList();
            private readonly List<VBTCBridgeLockState> _drawn = VBTCBridgeLockState.GetCollection().FindAll().Where(x => !string.IsNullOrEmpty(x.ExitBurnTxHash)).ToList();
            private readonly List<VBTCBridgeRefundState> _refunds = VBTCBridgeRefundState.GetCollection().FindAll().ToList();

            private static bool Names(string? stored, string asked) =>
                VBTCBridgeConsumedBurn.Normalize(asked).Length > 0 && VBTCBridgeConsumedBurn.Overlaps(VBTCBridgeConsumedBurn.Normalize(stored), VBTCBridgeConsumedBurn.Normalize(asked));

            public string? Exit(string burn)
            {
                var n = VBTCBridgeBtcExitState.NormalizeBurn(burn);
                return n.Length == 0 ? null : _exits.FirstOrDefault(x => VBTCBridgeBtcExitState.NormalizeBurn(x.BaseBurnTxHash) == n)?.BaseBurnTxHash;
            }

            public bool Consumed(string burn) => _redeemed.Any(x => Names(x.BaseBurnTxHash, burn));

            public bool Used(string burn) =>
                Consumed(burn) || _exits.Any(x => Names(x.BaseBurnTxHash, burn) && !x.IsFailedRecord) || _drawn.Any(x => Names(x.ExitBurnTxHash, burn));

            public long? RedeemedAt(string burn) => Highest(
                _redeemed.Where(x => Names(x.BaseBurnTxHash, burn)).Select(x => Math.Max(x.BlockHeight, x.LastModifiedHeight))
                    .Concat(_exits.Where(x => !x.IsFailedRecord && Names(x.BaseBurnTxHash, burn)).Select(x => Math.Max(x.ExitVfxHeight, x.LastModifiedHeight)))
                    .Concat(_drawn.Where(x => Names(x.ExitBurnTxHash, burn)).Select(x => x.LastModifiedHeight)));

            public long? RefundedAt(string burn) => Highest(
                _refunds.Where(r => r.RefundId == r.BaseBurnTxHash && Names(r.BaseBurnTxHash, burn)).Select(r => Math.Max(r.VfxHeight, r.LastModifiedHeight)));

            private static long? Highest(IEnumerable<long> heights) => heights.Select(h => (long?)h).Max();

            public List<string> NamedBy(string reference)
            {
                var p = reference.Trim().ToLowerInvariant();
                if (p.StartsWith("0x")) p = p[2..];
                var (hash, position) = BaseBridgeService.SplitBurnId(p);
                return _exits.Where(x =>
                {
                    var h = x.BaseBurnTxHash.ToLowerInvariant();
                    if (h.StartsWith("0x")) h = h[2..];
                    var (theirs, at) = BaseBridgeService.SplitBurnId(h);
                    return theirs.StartsWith(hash) && at == position;
                }).Select(x => x.BaseBurnTxHash).ToList();
            }
        }

        /// <summary>The forms a burn's id is found in: either case, with and without "0x", blanks around it.</summary>
        private static string[] Forms(string id) => new[]
        {
            "0x" + id, id, "0X" + id.ToUpperInvariant(), id.ToUpperInvariant(), " 0x" + id, id + " ", "0x" + char.ToUpperInvariant(id[0]) + id[1..],
        };

        /// <summary>
        /// Records and questions in every form, against the look-ups that read everything. The hashes are few and share their
        /// starts, so that records of other burns are close by in every index.
        /// </summary>
        [Theory]
        [InlineData(1, true)]
        [InlineData(2, true)]
        [InlineData(3, true)]
        [InlineData(4, false)] // a node whose indexes could not be made: slower, the same answers
        public void RecordsInAnyForm_GiveTheAnswersOfReadingAllOfThem(int seed, bool indexed)
        {
            var random = new Random(seed);
            string Hex(int n) => new(Enumerable.Range(0, n).Select(_ => "0123456789abcdef"[random.Next(16)]).ToArray());
            var start = "aa" + Hex(14);
            var hashes = Enumerable.Range(0, 12).Select(i => i % 3 == 0 ? start + Hex(48) : i % 3 == 1 ? start[..15] + Hex(49) : Hex(64)).ToList();
            hashes.Add(new string('a', 64));
            hashes.Add(new string('a', 63) + "0");
            hashes.Add("0" + new string('0', 63));
            var ids = hashes.SelectMany(h => new[] { h, h + ":0", h + ":1", h + ":10", h + ":123456789" }).ToList();
            string Form(string id) { var f = Forms(id); return f[random.Next(f.Length)]; }

            foreach (var id in ids)
            {
                if (random.Next(3) == 0)
                    for (var copies = random.Next(1, 3); copies > 0; copies--) // two forms of one burn, as an older check let through
                    {
                        var burn = Form(id);
                        if (VBTCBridgeBtcExitState.GetCollection().FindById(burn.Trim()) != null) continue; // stored without the blanks
                        VBTCBridgeBtcExitState.GetCollection().Insert(new VBTCBridgeBtcExitState
                        {
                            BaseBurnTxHash = burn, ExitTxHash = "tx" + random.Next(), ExitVfxHeight = random.Next(100), LastModifiedHeight = random.Next(100),
                            BtcTxHash = random.Next(3) switch { 0 => null, 1 => "FAILED:x", _ => "paid" },
                        });
                    }
                if (random.Next(6) == 0)
                    VBTCBridgeConsumedBurn.GetCollection().Insert(new VBTCBridgeConsumedBurn { BaseBurnTxHash = id, BlockHeight = random.Next(100), LastModifiedHeight = random.Next(100) });
                if (random.Next(4) == 0)
                    for (var n = random.Next(1, 4); n > 0; n--)
                        VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState { LockId = Guid.NewGuid().ToString("N"), OwnerAddress = "x", ExitBurnTxHash = Form(id), LastModifiedHeight = random.Next(100) });
                if (random.Next(4) == 0)
                    VBTCBridgeRefundState.GetCollection().Insert(new VBTCBridgeRefundState { RefundId = "0x" + id, BaseBurnTxHash = "0x" + id, VfxHeight = random.Next(100), LastModifiedHeight = random.Next(100) });
                if (random.Next(4) == 0)
                    VBTCBridgeRefundState.GetCollection().Insert(new VBTCBridgeRefundState { RefundId = "0x" + id + "#v:1", BaseBurnTxHash = "0x" + id, VfxHeight = 500 });
            }
            // Longer than any index takes, and what is no burn's id at all; locks no unlock drew.
            var odd = new[] { "0x" + new string('c', 900), "0x", "%", "not-a-burn", "not-a-burn:x", "%:1" };
            foreach (var text in odd)
            {
                VBTCBridgeBtcExitState.GetCollection().Insert(new VBTCBridgeBtcExitState { BaseBurnTxHash = text, ExitTxHash = "odd" });
                VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState { LockId = Guid.NewGuid().ToString("N"), OwnerAddress = "x", ExitBurnTxHash = text });
            }
            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState { LockId = "undrawn", OwnerAddress = "x" });
            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState { LockId = "undrawn-2", OwnerAddress = "x", ExitBurnTxHash = "" });
            if (!indexed) DropTheIndexes();

            var asked = ids.SelectMany(Forms).Concat(odd).Concat(new[] { "", " ", "0x" + new string('c', 901), Hex(64), Hex(64) + ":1" }).ToList();
            var all = new Everything();
            var answers = new HashSet<string>();
            foreach (var burn in asked)
            {
                Assert.Equal(all.Exit(burn), VBTCBridgeBtcExitState.GetByBurnHash(burn)?.BaseBurnTxHash);
                Assert.Equal(all.Consumed(burn), VBTCBridgeConsumedBurn.IsConsumed(burn));
                Assert.Equal(all.Used(burn), VBTCBridgeConsumedBurn.IsBurnUsedAnywhere(burn));
                Assert.Equal(all.RedeemedAt(burn), VBTCBridgeConsumedBurn.RedeemedAtHeight(burn));
                Assert.Equal(all.RefundedAt(burn), VBTCBridgeRefundState.RefundedAtHeight(burn));
                Assert.Equal(all.RefundedAt(burn) != null, VBTCBridgeRefundState.IsBurnRefunded(burn));
                answers.Add($"{all.Exit(burn) != null} {all.Used(burn)} {all.RefundedAt(burn) != null}");
            }
            Assert.True(answers.Count >= 5, string.Join("; ", answers)); // the questions had different answers
            var together = VBTCBridgeConsumedBurn.RedeemedAtHeights(asked);
            foreach (var burn in asked) Assert.Equal(all.RedeemedAt(burn), together.TryGetValue(burn, out var at) ? at : null);
            foreach (var id in ids)
                foreach (var reference in Forms(id).Select(f => f.Trim()).SelectMany(f => new[] { f, BaseBridgeService.BurnSigningPrefix(f) }).Append(id[..8]))
                    Assert.Equal(all.NamedBy(reference), VBTCBridgeBtcExitState.FindByBurnHashPrefix(reference).Select(x => x.BaseBurnTxHash).ToList());
        }

        /// <summary>Drops every index but the id's from the exits, the redeemed burns and the refunds, and those on the locks' burns.</summary>
        private static void DropTheIndexes()
        {
            var db = DbContext.DB_VBTCWithdrawalRequests;
            foreach (var store in new[] { VBTCBridgeBtcExitState.CollectionName, VBTCBridgeLockState.CollectionName, VBTCBridgeConsumedBurn.CollectionName, VBTCBridgeRefundState.CollectionName })
                foreach (var name in db.GetCollection("$indexes").Find(Query.EQ("collection", store)).Select(d => d["name"].AsString).Where(n => n != "_id").ToList())
                    db.GetCollection(store).DropIndex(name);
        }

        /// <summary>A node that held these records before the indexes existed makes them over its records when it starts.</summary>
        [Fact]
        public void RecordsFromAnOlderBuild_AreIndexedAtStart()
        {
            FillThePast(20);
            var old = "0X" + Hash().ToUpperInvariant();
            VBTCBridgeBtcExitState.GetCollection().Insert(new VBTCBridgeBtcExitState { BaseBurnTxHash = old, ExitTxHash = "tx" });
            DropTheIndexes();
            DbContext.CloseDB();
            DbContext.Initialize();
            var reads = BridgeStoreReads.Open();
            VBTCBridgeBtcExitState? found = null;
            var of = reads.During(() => found = VBTCBridgeBtcExitState.GetByBurnHash(old.ToLowerInvariant()));
            Assert.Equal(old, found?.BaseBurnTxHash);
            Assert.Empty(BridgeStoreReads.Full(of));
            Assert.Equal(1, of.Sum(r => r.Records));
            Assert.Empty(BridgeStoreReads.Full(reads.During(() => VBTCBridgeConsumedBurn.IsBurnUsedAnywhere("0x" + Hash()))));
        }
    }
}
