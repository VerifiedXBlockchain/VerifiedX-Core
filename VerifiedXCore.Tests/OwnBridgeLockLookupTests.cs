using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The bridge locks this node made itself are kept for good, and looked up by lock id: by its mints, by its API and once for
    /// each lock a block makes or draws on. A look-up reads the record of its lock, however many there are, and gives the
    /// record that reading all of them gives. (What a block reads: BtcAttest12_BridgeExitTests.OwnLockRecords.)
    /// </summary>
    [Collection("DbContextSequential")]
    public class OwnBridgeLockLookupTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;

        public OwnBridgeLockLookupTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"obl_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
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

        internal static void FillOwnLocks(int records) =>
            BridgeLockRecord.GetCollection().InsertBulk(Enumerable.Range(0, records).Select(_ => new BridgeLockRecord
            {
                LockId = Guid.NewGuid().ToString("N"), SmartContractUID = "vault", OwnerAddress = "xOwner", Amount = 0.001M, AmountSats = 100_000, Status = BridgeLockStatus.Minted,
            }));

        private static BridgeLockRecord Own(string lockId, BridgeLockStatus status = BridgeLockStatus.Locked) =>
            new() { LockId = lockId, SmartContractUID = "vault", OwnerAddress = "xOwner", Amount = 0.001M, AmountSats = 100_000, EvmDestination = "0xaa", Status = status };

        /// <summary>The look-up as it was: the whole store, in the order of the records' ids.</summary>
        private static BridgeLockRecord? ReadingAll(string lockId) => BridgeLockRecord.GetCollection().FindOne(x => x.LockId == lockId);

        [Fact]
        public void EveryLookUpAndWriteByLockId_ReadsOnlyThatLocksRecord()
        {
            Assert.True(BridgeLockRecord.Save(Own("mine")));
            FillOwnLocks(300);
            var reads = BridgeStoreReads.OpenOwnLocks();
            var steps = new (string Name, Action Run)[]
            {
                ("look up", () => Assert.NotNull(BridgeLockRecord.GetByLockId("mine"))),
                ("look up another's", () => Assert.Null(BridgeLockRecord.GetByLockId("not-mine"))),
                ("confirmed in a block", () => Assert.True(BridgeLockRecord.TryMarkVfxLockConfirmed("mine", "tx", 5))),
                ("another's confirmed in a block", () => Assert.False(BridgeLockRecord.TryMarkVfxLockConfirmed("not-mine", "tx", 5))),
                ("status", () => Assert.True(BridgeLockRecord.UpdateStatus("mine", BridgeLockStatus.Minted))),
                ("change", () => Assert.True(BridgeLockRecord.Change("mine", r => r.MintTxNonce = 7))),
                ("save", () => Assert.True(BridgeLockRecord.Save(BridgeLockRecord.GetByLockId("mine")!))),
                ("burn matches", () => Assert.True(BridgeLockRecord.ValidateExitBurnMatchesMinted("mine", "0xAA", 100_000))),
                ("redeeming", () => Assert.True(BridgeLockRecord.TryMarkRedeemingForExit("mine", "0xburn"))),
                ("drawn on in a block", () => BridgeLockRecord.FinalizeFromChainUnlockIfPending("mine")),
                ("another's drawn on in a block", () => BridgeLockRecord.FinalizeFromChainUnlockIfPending("not-mine")),
            };
            foreach (var (name, run) in steps)
            {
                var of = reads.During(run);
                var told = $"{name}:{Environment.NewLine}{string.Join(Environment.NewLine, of)}";
                Assert.True(of.Count > 0, told);
                Assert.True(BridgeStoreReads.Full(of).Count == 0, told);
                Assert.True(of.Sum(r => r.Records) <= of.Count, told);
            }
            var mine = BridgeLockRecord.GetByLockId("mine")!;
            Assert.Equal((BridgeLockStatus.Unlocked, true, 5L, 7L, "0xburn"), (mine.Status, mine.VfxLockConfirmedOnChain, mine.VfxLockBlockHeight, mine.MintTxNonce!.Value, mine.ExitBurnTxHash));
        }

        /// <summary>Lock ids that a block could hold before they were bounded, and what a request may ask for: the record found is the one a full read finds.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)] // on a node that could not make the index
        public void ALookUp_FindsTheRecordAFullReadFinds(bool indexed)
        {
            if (!indexed) Assert.True(BridgeLockRecord.GetCollection().DropIndex(BridgeLockRecord.LockIdIndexName));
            var ids = new List<string>
            {
                "abc", "ABC-2", "twice", "|long", "%", "_", "2026-12-11T10:00:00Z", "'quoted\"", "\u00fc", new string('n', 200), new string('n', 201),
                new string('l', 1_100), new string('l', 1_101), new string('\u4e16', 199), "short" + new string('\u200b', 400), // the database compares as if the last were not there
            };
            foreach (var id in ids) Assert.True(BridgeLockRecord.Save(Own(id)), id);
            BridgeLockRecord.GetCollection().Insert(Own("TWICE")); // the same id to the database: the first by its number is the one
            FillOwnLocks(50);

            var asked = ids.Concat(ids.Select(i => i.ToUpperInvariant())).Concat(ids.Select(i => "  " + i + " "))
                .Concat(new[] { "short", "ab", "abcd", "nothing", "   ", "", new string('l', 1_102), new string('x', 5_000), new string('n', 199) }).ToList();
            foreach (var id in asked)
            {
                var (expected, found) = (ReadingAll(id), BridgeLockRecord.GetByLockId(id));
                Assert.True(expected?.Id == found?.Id, $"{id[..Math.Min(id.Length, 40)]} ({id.Length}): {expected?.Id} by a full read, {found?.Id} found");
            }
            Assert.All(ids, id => Assert.NotNull(BridgeLockRecord.GetByLockId(id)));
            Assert.Null(BridgeLockRecord.GetByLockId(null!));
        }

        /// <summary>The records of a node that ran an earlier build are indexed when its database is opened, a long id among them: at a start, and when it moves to a new chain, which keeps them.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RecordsFromAnEarlierBuild_AreIndexedWhenTheDatabaseIsOpened(bool newChain)
        {
            var store = BridgeLockRecord.GetCollection();
            Assert.True(store.DropIndex(BridgeLockRecord.LockIdIndexName)); // as that build left it
            var longId = new string('l', 3_000);
            store.Insert(Own(longId));
            store.Insert(Own("earlier"));
            FillOwnLocks(300);

            if (newChain) DbContext.MigrateDbNewChainRef();
            else
            {
                DbContext.CloseDB();
                DbContext.Initialize();
            }
            var reads = BridgeStoreReads.OpenOwnLocks();
            foreach (var id in new[] { "earlier", longId })
            {
                var of = reads.During(() => Assert.Equal(id, BridgeLockRecord.GetByLockId(id)?.LockId));
                Assert.Empty(BridgeStoreReads.Full(of));
                Assert.True(of.Sum(r => r.Records) <= 2, string.Join(Environment.NewLine, of));
            }
        }
    }
}
