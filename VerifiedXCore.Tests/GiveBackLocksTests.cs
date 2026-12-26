using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a block keeps of a vault's locks for its small give-backs (GiveBackLocks), after each kind of write alone: it is
    /// what the store holds, read again only for what was written. Every answer is compared by GiveBackLocksOracle; the
    /// changes as blocks make them are in BtcAttest12_BridgeExitTests.
    /// </summary>
    [Collection("DbContextSequential")]
    public class GiveBackLocksTests : IDisposable
    {
        private const string Vault = "vault:1";
        private const long BitcoinTip = 900_000;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;

        public GiveBackLocksTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"give_back_locks_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            BtcAttestStore.SaveMeta(new AttestationMetaRow { TipHeight = BitcoinTip });
            GiveBackLocksOracle.Watch();
        }

        public void Dispose()
        {
            var different = GiveBackLocksOracle.StopAndTell();
            GiveBackLocks.Forget();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            Assert.True(different.Count == 0, string.Join(Environment.NewLine, different));
        }

        private static string Hash64() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        private static string Drew(params string[] locks) => JsonConvert.SerializeObject(locks.Select(l => new PoolUnlockAllocation { LockId = l, UnlockAmount = 0.0003M }));

        private static void Lock(string id, long drawnSats = 30_000, string vault = Vault)
        {
            Assert.True(VBTCBridgeLockState.TryInsertFromLockTx(new Transaction { FromAddress = "xHolder", Hash = Hash64() }, vault, id, 0.0006M, 60_000, "0xa"));
            if (drawnSats > 0) Assert.True(VBTCBridgeLockState.ApplyPartialUnlock(id, drawnSats / 100_000_000M, drawnSats));
        }

        private static (VBTCBridgeBtcExitState Exit, VaultWithdrawalRow Part) Exit(string vault, params string[] locks)
        {
            var exit = new VBTCBridgeBtcExitState { BaseBurnTxHash = "0x" + Hash64(), ExitTxHash = Hash64(), ExitVfxHeight = 5, SmartContractUID = vault, AllocationsJson = Drew(locks) };
            Assert.True(VBTCBridgeBtcExitState.TryInsert(exit));
            var part = new VaultWithdrawalRow { Ref = BtcWithdrawals.ExitRefOf(exit, vault), SmartContractUID = vault, RequestHash = exit.ExitTxHash, IsBridgeExit = true, ExitBurnHash = exit.BaseBurnTxHash, State = VaultWithdrawalState.Waiting };
            BtcAttestStore.SaveWithdrawal(part);
            return (exit, part);
        }

        private static VaultCoinRow Paid(VaultWithdrawalRow part, long spentIn)
        {
            part.State = VaultWithdrawalState.Settled;
            part.SettledTxid = Hash64();
            BtcAttestStore.SaveWithdrawal(part);
            var coin = new VaultCoinRow { Outpoint = Hash64() + ":0", SmartContractUID = part.SmartContractUID, ValueSats = 50_000, CreatedInHeight = 1, Status = VaultCoinStatus.Spent, SpentByTxid = part.SettledTxid, SpentInHeight = spentIn, PinnedToRef = part.Ref };
            BtcAttestStore.SaveCoin(coin, null);
            return coin;
        }

        private static string Free(string vault = Vault, long height = 100) => string.Join(",", GiveBackLocks.Of(vault, height).Free);

        [Fact]
        public void EachWriteAlone_IsSeenByTheNextGiveBackOfTheBlock()
        {
            foreach (var id in new[] { "a", "b", "c", "d" }) Lock(id);
            Lock("whole", drawnSats: 0);
            var (exit, part) = Exit(Vault, "b");
            Assert.Equal("a,c,d", Free());                                       // b is an open exit's; nothing is drawn on "whole"

            Assert.True(VBTCBridgeLockState.ApplyPartialUnlock("whole", 0.0001M, 10_000));
            Assert.Equal("a,c,d,whole", Free());
            Assert.True(VBTCBridgeLockState.ApplyPartialUnlock("a", 0.0003M, 30_000));    // drawn whole: closed
            Assert.Equal("c,d,whole", Free());
            Assert.True(VBTCBridgeLockState.BlacklistLock("d", 0M, 0, "test"));
            Assert.Equal("c,whole", Free());
            Assert.Equal("a,d", string.Join(",", GiveBackLocks.Of(Vault, 100).Closed));   // the blacklisted one last
            Lock("e");
            Assert.Equal("c,e,whole", Free());

            // The exit's record alone: what it drew.
            exit.AllocationsJson = Drew("c", "e");
            Assert.True(VBTCBridgeBtcExitState.Update(exit));
            Assert.Equal("b,whole", Free());

            // Paid: it can be taken back until its payment is 500 Bitcoin blocks deep, and the coin alone says when that was.
            var coin = Paid(part, BitcoinTip);
            Assert.Equal("b,whole", Free());
            VaultCoinRow Spent(long at) { var next = JsonConvert.DeserializeObject<VaultCoinRow>(JsonConvert.SerializeObject(coin))!; next.SpentInHeight = at; BtcAttestStore.SaveCoin(next, coin); return next; }
            coin = Spent(BitcoinTip - BtcAttestRules.RewindWindowBlocks);
            Assert.Equal("b,c,e,whole", Free());
            coin = Spent(BitcoinTip - BtcAttestRules.RewindWindowBlocks + 1);
            Assert.Equal("b,whole", Free());

            // The Bitcoin chain alone: grown past the window, taken back to within it, grown again.
            foreach (var (tip, free) in new[] { (BitcoinTip + 1, "b,c,e,whole"), (BitcoinTip - 1, "b,whole"), (BitcoinTip + 2, "b,c,e,whole"), (BitcoinTip, "b,whole") })
            {
                BtcAttestStore.SaveMeta(new AttestationMetaRow { TipHeight = tip });
                Assert.Equal(free, Free());
            }

            // The part's row alone: a share still owed back keeps it, however old; once it is given back the payment decides again.
            part.ShareReturnDueBitcoinHeight = 1; part.ShareReturnSats = 5;
            BtcAttestStore.SaveWithdrawal(part);
            coin = Spent(5);
            Assert.Equal("b,whole", Free());
            part.ShareReturnedAtVfxHeight = 90;
            BtcAttestStore.SaveWithdrawal(part);
            Assert.Equal("b,c,e,whole", Free());

            // A second exit on a lock of the first one's: free only when neither can give back.
            var (other, otherPart) = Exit(Vault, "c", "whole");
            Assert.Equal("b,e", Free());
            otherPart.State = VaultWithdrawalState.Expired;
            BtcAttestStore.SaveWithdrawal(otherPart);
            Assert.Equal("b,c,e,whole", Free());

            // Failed, its record deleted, and made again for the same burn on another lock.
            VBTCBridgeBtcExitState.MarkComplete(other.BaseBurnTxHash, VBTCBridgeBtcExitState.FailedMarkerPrefix + "expired@9");
            Assert.True(VBTCBridgeBtcExitState.DeleteFailedRecord(other.BaseBurnTxHash));
            Assert.True(VBTCBridgeBtcExitState.TryInsert(new VBTCBridgeBtcExitState { BaseBurnTxHash = other.BaseBurnTxHash, ExitTxHash = Hash64(), ExitVfxHeight = 9, AllocationsJson = Drew("e") }));
            BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow { Ref = "exit:again@9|" + Vault, SmartContractUID = Vault, RequestHash = "again", IsBridgeExit = true, ExitBurnHash = other.BaseBurnTxHash, State = VaultWithdrawalState.Pinned });
            Assert.Equal("b,c,whole", Free());
            Assert.True(GiveBackLocksOracle.Compared > 15);
        }

        /// <summary>An exit's record deleted and made again while its part is open, and a coin that no longer names the part it paid.</summary>
        [Fact]
        public void AnExitsRecordAlone_AndTheCoinThatPaidIt_AreSeenByTheNextGiveBack()
        {
            foreach (var id in new[] { "a", "b", "c" }) Lock(id);
            var (exit, part) = Exit(Vault, "b");
            VBTCBridgeBtcExitState.MarkComplete(exit.BaseBurnTxHash, VBTCBridgeBtcExitState.FailedMarkerPrefix + "expired@9");
            Assert.Equal("a,c", Free());
            Assert.True(VBTCBridgeBtcExitState.DeleteFailedRecord(exit.BaseBurnTxHash));
            Assert.Equal("a,b,c", Free());
            Assert.True(VBTCBridgeBtcExitState.TryInsert(new VBTCBridgeBtcExitState { BaseBurnTxHash = exit.BaseBurnTxHash, ExitTxHash = exit.ExitTxHash, ExitVfxHeight = 5, AllocationsJson = Drew("c") }));
            Assert.Equal("a,b", Free());

            var coin = Paid(part, BitcoinTip);
            Assert.Equal("a,b", Free());
            var renamed = JsonConvert.DeserializeObject<VaultCoinRow>(JsonConvert.SerializeObject(coin))!;
            renamed.PinnedToRef = "a withdrawal's";
            BtcAttestStore.SaveCoin(renamed, coin);
            Assert.Equal("a,b,c", Free());

            // The same by the writer of coins of which only the holders changed.
            VaultCoinRow Held(string holder) { var c = JsonConvert.DeserializeObject<VaultCoinRow>(JsonConvert.SerializeObject(coin))!; (c.Status, c.PinnedToRef) = (VaultCoinStatus.Pinned, holder); return c; }
            var (before, after) = (Held(part.Ref), Held("a withdrawal's"));
            BtcAttestStore.SaveCoin(before, renamed);
            Assert.Equal("a,b", Free());
            BtcAttestStore.SaveCoinHolders(new[] { (after, before) });
            Assert.Equal("a,b,c", Free());
        }

        /// <summary>A coin of the vault that names another vault's part: an open one counts for its own vault alone, a paid one as the coin says.</summary>
        [Fact]
        public void AnotherVaultsPart_OnTheVaultsCoin_CountsOnlyAsAPayment()
        {
            Lock("a");
            Lock("b", vault: "other:1");
            var (_, part) = Exit("other:1", "a", "b");
            var coin = new VaultCoinRow { Outpoint = Hash64() + ":0", SmartContractUID = Vault, ValueSats = 1, CreatedInHeight = 1, Status = VaultCoinStatus.Spent, SpentByTxid = Hash64(), SpentInHeight = BitcoinTip, PinnedToRef = part.Ref };
            BtcAttestStore.SaveCoin(coin, null);
            Assert.Equal("a", Free());                                           // read whole
            Assert.Equal("", Free("other:1"));
            BtcAttestStore.SaveCoin(coin, coin);
            BtcAttestStore.SaveWithdrawal(part);
            BtcAttestStore.SaveCoin(coin, coin);
            Assert.Equal("a", Free());                                           // read again
            Assert.Equal("", Free("other:1"));
            part.State = VaultWithdrawalState.Settled;
            part.SettledTxid = coin.SpentByTxid;
            BtcAttestStore.SaveWithdrawal(part);
            Assert.Equal("", Free());
            Assert.Equal("b", Free("other:1"));
            Assert.Equal("", Free(height: 101));
        }

        /// <summary>Two vaults whose UIDs the database takes for one, and one whose UID is too long for its indexes: answered as the store answers.</summary>
        [Fact]
        public void AVault_IsTheOneTheDatabaseTakesItFor()
        {
            var longUid = new string('v', 300);
            Lock("a");
            Lock("b", vault: longUid);
            Exit(longUid, "b");
            Lock("c", vault: longUid);
            Assert.Equal("a", Free());
            Assert.Equal("c", Free(longUid));
            Assert.Equal("a", Free("VAULT:1"));                                   // the same row, asked for in another case
            Lock("d", vault: "VAULT:1");
            Assert.Equal("a,d", Free());
            Exit("VAULT:1", "a");
            Assert.Equal("d", Free());
        }

        /// <summary>Rows replaced behind the writers: a wipe, a snapshot copied back, open writes taken back. And another block.</summary>
        [Fact]
        public void RowsReplacedAtOnce_AreReadAgain()
        {
            Lock("a");
            Lock("b");
            var (_, part) = Exit(Vault, "b");
            Assert.Equal("a", Free());

            Assert.True(DbContext.DB_BtcAttest.BeginTrans());
            part.State = VaultWithdrawalState.Expired;
            BtcAttestStore.SaveWithdrawal(part);
            Assert.Equal("a,b", Free());
            DbContext.Rollback();
            Assert.Equal("a", Free());

            VBTCBridgeLockState.GetCollection().Delete("a");                       // as a wipe or a restore replaces them
            VBTCBridgeLockState.NoteChanged();
            Assert.Equal("", Free());

            BtcAttestStore.WipeAll();
            Assert.Equal("b", Free());

            VBTCBridgeLockState.GetCollection().Delete("b");
            Assert.Equal("", Free(height: 101));                                   // nothing is kept from one block to the next
            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState { LockId = "c", SmartContractUID = Vault, Amount = 1, AmountSats = 1, UnlockedAmount = 1, UnlockedAmountSats = 1 });
            var recording = Globals.BitcoinAttestationRecordHeight;
            try
            {
                Globals.BitcoinAttestationRecordHeight = 1;
                try { BtcAttestApply.OnBlockStart(101); } catch { }                // the same height applied again
                Assert.Equal("c", Free(height: 101));
            }
            finally { Globals.BitcoinAttestationRecordHeight = recording; }
        }

        /// <summary>A read that fails half-way leaves nothing behind: the next one starts from the store.</summary>
        [Fact]
        public void AFailedRead_KeepsNothing()
        {
            Lock("a");
            var (_, part) = Exit(Vault, "a");
            Assert.Equal("", Free());
            GiveBackLocks.AnsweredForTests = (_, _, _) => throw new InvalidOperationException("test");
            part.State = VaultWithdrawalState.Expired;
            BtcAttestStore.SaveWithdrawal(part);
            Assert.Throws<InvalidOperationException>(() => Free());
            GiveBackLocksOracle.Watch();
            Assert.Equal("a", Free());
        }

        /// <summary>Closed locks that can't be read are an error each time they are asked for, never "none".</summary>
        [Fact]
        public void ClosedLocksThatCantBeRead_AreNeverNone()
        {
            Lock("a", drawnSats: 60_000);
            GiveBackLocksOracle.Stop();
            var row = new LiteDB.BsonDocument { ["_id"] = 99, ["LockId"] = "unreadable", ["SmartContractUID"] = Vault, ["IsUnlocked"] = true, ["Amount"] = "no amount" };
            var rows = DbContext.DB_VBTCWithdrawalRequests.GetCollection(VBTCBridgeLockState.CollectionName);
            rows.Insert(row);
            for (var i = 0; i < 2; i++)
                Assert.ThrowsAny<Exception>(() => GiveBackLocks.Of(Vault, 100).Closed.ToList());
            rows.Delete(99);
            Assert.Equal(new[] { "a" }, GiveBackLocks.Of(Vault, 100).Closed);
        }

        /// <summary>A closed lock whose drawn amount is no number of sats: an error each time, not the locks read before it.</summary>
        [Fact]
        public void AClosedLockThatCantBeCounted_LeavesNoneKept_NotThoseReadBeforeIt()
        {
            Lock("a", drawnSats: 60_000);
            GiveBackLocksOracle.Stop();
            var rows = DbContext.DB_VBTCWithdrawalRequests.GetCollection<VBTCBridgeLockState>(VBTCBridgeLockState.CollectionName);
            var id = rows.Insert(new VBTCBridgeLockState { LockId = "beyond", SmartContractUID = Vault, IsUnlocked = true, UnlockedAmount = 100_000_000_000M, UnlockedAmountSats = 60_000 });
            for (var i = 0; i < 2; i++)
                Assert.Throws<OverflowException>(() => GiveBackLocks.Of(Vault, 100).Closed.ToList());
            rows.Delete(id);
            Assert.Equal(new[] { "a" }, GiveBackLocks.Of(Vault, 100).Closed);
        }

        /// <summary>
        /// A block that keeps many vaults looks at a written part for its own vault, for one whose coin paid it and for one that keeps
        /// it already, not for all of them. Each answer is still the store's.
        /// </summary>
        [Fact]
        public void AWrittenPart_IsLookedAtForTheVaultsItConcerns_NotForAllThatAreKept()
        {
            const int vaults = 40;
            static string Uid(int i) => $"vault:{i:D3}";
            var parts = Enumerable.Range(0, vaults).Select(i =>
            {
                Lock($"lock-{i}", vault: Uid(i));
                return Exit(Uid(i), $"lock-{i}").Part;
            }).ToList();
            string[] AllFree() => Enumerable.Range(0, vaults).Select(i => Free(Uid(i))).ToArray();
            Assert.All(AllFree(), free => Assert.Equal("", free));

            var before = GiveBackLocks.PartsLookedAt;
            foreach (var part in parts)
            {
                part.State = VaultWithdrawalState.Expired;
                BtcAttestStore.SaveWithdrawal(part);
            }
            Assert.Equal(Enumerable.Range(0, vaults).Select(i => $"lock-{i}"), AllFree());
            Assert.Equal(vaults, GiveBackLocks.PartsLookedAt - before);                                  // was each part for each vault

            // Paid with a coin of another vault, it counts there; the coin's payment taken back, and in another vault's name, no more.
            var (_, shared) = Exit(Uid(0), "lock-0", "lock-1");
            Assert.Equal(("", "lock-1"), (Free(Uid(0)), Free(Uid(1))));
            shared.State = VaultWithdrawalState.Settled;
            shared.SettledTxid = Hash64();
            BtcAttestStore.SaveWithdrawal(shared);
            var coin = new VaultCoinRow { Outpoint = Hash64() + ":0", SmartContractUID = Uid(1), ValueSats = 1, CreatedInHeight = 1, Status = VaultCoinStatus.Spent, SpentByTxid = shared.SettledTxid, SpentInHeight = BitcoinTip, PinnedToRef = shared.Ref };
            before = GiveBackLocks.PartsLookedAt;
            BtcAttestStore.SaveCoin(coin, null);
            Assert.Equal(("lock-0", ""), (Free(Uid(0)), Free(Uid(1))));
            shared.State = VaultWithdrawalState.Pinned;
            shared.SettledTxid = null;
            shared.SmartContractUID = Uid(2);
            BtcAttestStore.SaveWithdrawal(shared);
            Assert.Equal(("lock-0", "lock-1", "lock-2"), (Free(Uid(0)), Free(Uid(1)), Free(Uid(2))));
            Assert.InRange(GiveBackLocks.PartsLookedAt - before, 2, 6);
        }

        /// <summary>
        /// A vault's recently spent coins through their index: the coins that judging every coin gives, for UIDs the database
        /// compares in its own way (another case, characters it passes over, too long to key) and for any height.
        /// </summary>
        [Fact]
        public void ACoinsVaultAndSpentHeight_FindTheSameCoins_AsJudgingEveryCoin()
        {
            var uids = new[] { Vault, "VAULT:1", "vault:1\u00ad", "\u200bvault:1", "vault:10", "vault:1|", "vault", "|long", "|", "%", new string('v', 200), new string('v', 201), "vault:1" + new string('\u00ad', 250) };
            var heights = new long[] { 0, 1, 9, 10, 11, 99, 100, 101, BitcoinTip, long.MaxValue };
            var coins = BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins);
            foreach (var uid in uids)
                foreach (var h in heights)
                    foreach (var spent in new[] { true, false })
                        coins.Insert(new VaultCoinRow { Outpoint = Hash64() + ":0", SmartContractUID = uid, ValueSats = 1, SpentInHeight = h, SpentByTxid = spent ? Hash64() : null, Status = spent ? VaultCoinStatus.Spent : VaultCoinStatus.Unspent });
            var all = coins.FindAll().ToList();
            var collation = BtcAttestStore.Db.Collation;
            foreach (var asked in uids.Append("").Append("nobody"))
                foreach (var above in heights.SelectMany(h => new[] { h - 1, h }).Append(-500).Distinct())
                    Assert.Equal(all.Where(c => c.SpentByTxid != null && c.SpentInHeight > above && asked != "" && collation.Compare(c.SmartContractUID, asked) == 0).Select(c => c.Outpoint).OrderBy(o => o),
                        BtcAttestStore.CoinsOfVaultSpentAbove(asked, above).Select(c => c.Outpoint).OrderBy(o => o));
        }
    }
}
