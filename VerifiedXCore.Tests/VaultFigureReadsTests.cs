using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Per-vault reads that block validation and application make are answered from the vault's own rows, not by stepping
    /// through every vault's: the same rows as the full read, through an index seek.
    /// </summary>
    [Collection("DbContextSequential")]
    public class VaultFigureReadsTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;

        public VaultFigureReadsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"vault_figure_reads_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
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

        private static readonly string LongVault = new string('v', 300) + ":1";
        private static readonly string[] Vaults = { "vault:1", "VAULT:1", "vault:2", "vault", "va‍ult:1", LongVault, LongVault.ToUpperInvariant(), "" };
        private static readonly string[] Asked = Vaults.Concat(new[] { " vault:1", "vault:3", LongVault + "x", "|long", "|none", "‍" }).ToArray();

        private static LiteDB.ILiteCollection<VaultWithdrawalRow> Rows => BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals);

        // ── Shares still owed back ────────────────────────────────────────────────────────────────────────

        /// <summary>The read as it was: every row with a share-return height above 0, any vault, then the vault's kept.</summary>
        private static List<string> OwedFullRead(string scUID)
        {
            var collation = BtcAttestStore.Db.Collation;
            return Rows.Find(LiteDB.Query.GT(nameof(VaultWithdrawalRow.ShareReturnDueBitcoinHeight), 0L))
                .Where(x => x.State == VaultWithdrawalState.Settled && x.ShareReturnSats > 0 && x.ShareReturnedAtVfxHeight == 0
                    && (string.IsNullOrEmpty(scUID) ? string.IsNullOrEmpty(x.SmartContractUID) : !string.IsNullOrEmpty(x.SmartContractUID) && collation.Compare(x.SmartContractUID, scUID) == 0))
                .Select(r => r.Ref).OrderBy(r => r, StringComparer.Ordinal).ToList();
        }

        private static List<string> Owed(string scUID)
        {
            var refs = BtcAttestStore.SharesStillOwed(scUID).Select(r => r.Ref).ToList();
            Assert.Equal(refs.Count, refs.Distinct(StringComparer.Ordinal).Count());
            return refs.OrderBy(r => r, StringComparer.Ordinal).ToList();
        }

        [Fact]
        public void AVaultsOwedShares_AreTheRowsTheFullReadFound()
        {
            var n = 0;
            foreach (var vault in Vaults)
                for (var i = 0; i < 6; i++)
                    BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                    {
                        Ref = $"r{n++}", SmartContractUID = vault, RequestHash = $"h{n}", AmountSats = 1_000, FeeRate = 1, RequestVfxHeight = 100,
                        State = i == 5 ? VaultWithdrawalState.Pinned : VaultWithdrawalState.Settled,
                        ShareReturnSats = i == 4 ? 0 : 50,
                        ShareReturnDueBitcoinHeight = i == 0 ? 0 : 800 + i,
                        ShareReturnedAtVfxHeight = i == 3 ? 7 : 0,
                    });
            // Shares change as they are paid back: the field goes back to 0 and the row leaves the index's vault key.
            foreach (var row in Rows.FindAll().ToList().Where((_, i) => i % 5 == 1))
            {
                row.ShareReturnDueBitcoinHeight = 0;
                BtcAttestStore.SaveWithdrawal(row);
            }

            var found = 0;
            foreach (var vault in Asked)
            {
                var expected = OwedFullRead(vault);
                Assert.Equal(expected, Owed(vault));
                found += expected.Count;
            }
            Assert.True(found > 0);
            Assert.Equal(OwedFullRead(null!), Owed(null!));
        }

        [Fact]
        public void AVaultsOwedShares_AreReadThroughTheirIndex_WithoutOtherVaultsRows()
        {
            for (var i = 0; i < 2_000; i++)
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = $"other{i}", SmartContractUID = $"other:{i}", RequestHash = $"o{i}", AmountSats = 1_000, FeeRate = 1, RequestVfxHeight = 100,
                    State = VaultWithdrawalState.Settled, ShareReturnSats = 50, ShareReturnDueBitcoinHeight = 900,
                });
            var plan = BtcAttestStore.Db.GetCollection(BtcAttestStore.Withdrawals).Query()
                .Where(LiteDB.Query.EQ(BtcAttestStore.OwedShareIndexExpression, "vault:1")).GetPlan();
            Assert.Equal(BtcAttestStore.OwedShareIndexName, plan["index"]["name"].AsString);
            Assert.StartsWith("INDEX SEEK", plan["index"]["mode"].AsString);
            Assert.False(plan.ContainsKey("filters"));
            Assert.Empty(BtcAttestStore.SharesStillOwed("vault:1"));
        }

        // ── Whether a vault UID has any bridge lock ───────────────────────────────────────────────────────

        [Fact]
        public void WhetherAUidHasALock_IsWhatReadingEveryLockFound()
        {
            var locks = VBTCBridgeLockState.GetCollection();
            var n = 0;
            foreach (var vault in Vaults.Where(v => v != "vault:2"))
                for (var i = 0; i < 3; i++)
                    locks.Insert(new VBTCBridgeLockState { LockId = $"lock{n++}", SmartContractUID = vault, OwnerAddress = $"x{n}", IsUnlocked = i == 1, IsBlacklisted = i == 2 });
            locks.Insert(new VBTCBridgeLockState { LockId = "lock-null", SmartContractUID = null!, OwnerAddress = "xnull" });

            foreach (var vault in Asked.Concat(new[] { "vault:2" }))
                Assert.Equal(locks.Exists(x => x.SmartContractUID == vault), VBTCBridgeLockState.AnyOfVault(vault));
            Assert.True(VBTCBridgeLockState.AnyOfVault("VAULT:1"));
            Assert.False(VBTCBridgeLockState.AnyOfVault("vault:2"));
        }

        [Fact]
        public void ADrawableLockMatchesTheOpenLocksWithMoneyLeft_IncludingOlderAndPaddedNames()
        {
            var locks = VBTCBridgeLockState.GetCollection();
            var n = 0;
            foreach (var vault in Vaults.Append("|long"))
                locks.Insert(new VBTCBridgeLockState { LockId = $"lock{++n}", SmartContractUID = vault, Amount = 1, UnlockedAmount = n % 3 });
            var older = DbContext.DB_VBTCWithdrawalRequests.GetCollection(VBTCBridgeLockState.CollectionName);
            older.Insert(new LiteDB.BsonDocument { ["_id"] = "old", ["SmartContractUID"] = "old", ["Amount"] = 1m });
            locks.Insert(new VBTCBridgeLockState { LockId = "padded", SmartContractUID = "short" + new string('\u200b', 205), Amount = 1 });
            foreach (var vault in Asked.Append("short").Append("old"))
                Assert.Equal(VBTCBridgeLockState.OpenLocksOf(vault).Any(l => l.RemainingAmount > 0), VBTCBridgeLockState.HasDrawableLock(vault));
        }

        [Fact]
        public void WhetherAUidHasALock_IsAnIndexSeek()
        {
            VBTCBridgeLockState.GetCollection(); // the store's indexes are made when it is opened
            var plan = DbContext.DB_VBTCWithdrawalRequests.GetCollection(VBTCBridgeLockState.CollectionName).Query()
                .Where(LiteDB.Query.EQ(VBTCBridgeLockState.LockVaultIndexExpression, "vault:1")).GetPlan();
            Assert.Equal(VBTCBridgeLockState.LockVaultIndexName, plan["index"]["name"].AsString);
            Assert.StartsWith("INDEX SEEK", plan["index"]["mode"].AsString);
            Assert.False(plan.ContainsKey("filters"));
        }

        // ── The rows a spend's transaction is pinned to ───────────────────────────────────────────────────

        [Fact]
        public void TheRowsPinnedToATransaction_AreThoseAFullReadOfTheVaultFound()
        {
            var txids = new[] { new string('a', 64), new string('b', 64), new string('A', 64), new string('c', 64) };
            var n = 0;
            foreach (var vault in Vaults)
                foreach (var state in Enum.GetValues<VaultWithdrawalState>())
                    for (var i = 0; i < 2; i++)
                    {
                        var row = new VaultWithdrawalRow { Ref = $"p{n++}", SmartContractUID = vault, RequestHash = $"h{n}", AmountSats = 1_000, FeeRate = 1, RequestVfxHeight = 100, State = state };
                        row.Pins.Add(new VaultPin { Txid = txids[n % 3], Inputs = new List<string> { "x:0" } });
                        if (i == 1) row.Pins.Add(new VaultPin { Txid = txids[(n + 1) % 3], Inputs = new List<string> { "x:1" } });
                        BtcAttestStore.SaveWithdrawal(row);
                    }
            foreach (var vault in Asked)
                foreach (var txid in txids)
                {
                    var full = Enum.GetValues<VaultWithdrawalState>()
                        .SelectMany(state => BtcAttestStore.WithdrawalsOf(vault, state))
                        .Where(r => r.Pins.Any(p => p.Txid == txid)).Select(r => r.Ref).OrderBy(r => r, StringComparer.Ordinal).ToList();
                    var indexed = BtcAttestStore.WithdrawalsPinnedBy(vault, txid).Select(r => r.Ref).OrderBy(r => r, StringComparer.Ordinal).ToList();
                    Assert.Equal(full, indexed);
                }
            Assert.NotEmpty(BtcAttestStore.WithdrawalsPinnedBy("vault:1", txids[0]));
            Assert.Empty(BtcAttestStore.WithdrawalsPinnedBy("vault:1", txids[3]));
        }

        [Fact]
        public void TheRowsPinnedToATransaction_AreAnIndexSeek()
        {
            var plan = BtcAttestStore.Db.GetCollection(BtcAttestStore.Withdrawals).Query()
                .Where(LiteDB.BsonExpression.Create(BtcAttestStore.PinTxidIndexExpression + " ANY = @0", new LiteDB.BsonValue(new string('a', 64)))).GetPlan();
            Assert.Equal(BtcAttestStore.PinTxidIndexName, plan["index"]["name"].AsString);
            Assert.StartsWith("INDEX SEEK", plan["index"]["mode"].AsString);
        }

        // ── A vault's kept payments in the claim window ───────────────────────────────────────────────────

        [Fact]
        public void AVaultsKeptPaymentsSeenSince_AreThoseOfAllItsPaymentsSeenSince()
        {
            var n = 0;
            foreach (var vault in Vaults)
                foreach (var seen in new long[] { 0, 9, 10, 11, 99, 100, 1_000, 123_456_789 })
                    BtcAttestStore.SavePayment(new VaultPaymentRow { Txid = $"{n++:x64}", SmartContractUID = vault, SeenAtVfxHeight = seen, BitcoinHeight = seen });
            foreach (var vault in Asked)
                foreach (var from in new long[] { 0, 10, 11, 100, 101, 123_456_789, 123_456_790, -5 })
                {
                    var expected = BtcAttestStore.PaymentsOf(vault).Where(p => p.SeenAtVfxHeight >= from).Select(p => p.Id).OrderBy(x => x, StringComparer.Ordinal).ToList();
                    var indexed = BtcAttestStore.PaymentsOfSeenSince(vault, from).Select(p => p.Id).ToList();
                    Assert.Equal(indexed.Count, indexed.Distinct(StringComparer.Ordinal).Count());
                    Assert.True(expected.SequenceEqual(indexed.OrderBy(x => x, StringComparer.Ordinal)), $"vault '{vault}' (length {vault?.Length}) from {from}: expected {expected.Count}, got {indexed.Count}");
                }
        }

        [Fact]
        public void AVaultsKeptPaymentsSeenSince_AreAnIndexRange()
        {
            var plan = BtcAttestStore.Db.GetCollection(BtcAttestStore.Payments).Query()
                .Where(LiteDB.Query.Between(BtcAttestStore.PaymentSeenIndexExpression, "vault:1|0000000000000000100", "vault:1|9223372036854775807")).GetPlan();
            Assert.Equal(BtcAttestStore.PaymentSeenIndexName, plan["index"]["name"].AsString);
            Assert.StartsWith("INDEX RANGE", plan["index"]["mode"].AsString);
        }

        // ── A vault's recent coins, and what a Bitcoin block credited ──────────────────────────────────────

        private static VaultCoinRow Coin(string outpoint, string vault, long sats, long height, bool vaultMade = false) =>
            new VaultCoinRow { Outpoint = outpoint, SmartContractUID = vault, ValueSats = sats, CreatedInHeight = height, CreditedAtVfxHeight = 10, VaultMade = vaultMade, Status = VaultCoinStatus.Unspent };

        [Fact]
        public void AVaultsRecentCoins_AreThoseAFullReadFound()
        {
            var n = 0;
            foreach (var vault in Vaults.Where(v => v != "")) // every coin has a vault
                foreach (var height in new long[] { 0, 1, 99, 100, 101, 5_000, 900_000 })
                    BtcAttestStore.SaveCoin(Coin($"{n++:x64}:0", vault, 1_000, height), null);
            foreach (var vault in Asked)
                foreach (var above in new long[] { -1, 0, 99, 100, 4_999, 899_999, 900_000 })
                {
                    var expected = BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).Find(c => c.CreatedInHeight > above)
                        .Where(c => string.Equals(c.SmartContractUID, vault, StringComparison.Ordinal)).Select(c => c.Outpoint).OrderBy(x => x, StringComparer.Ordinal).ToList();
                    var indexed = BtcAttestStore.CoinsOfVaultMadeAbove(vault, above).Select(c => c.Outpoint).ToList();
                    Assert.Equal(indexed.Count, indexed.Distinct(StringComparer.Ordinal).Count());
                    Assert.True(expected.SequenceEqual(indexed.OrderBy(x => x, StringComparer.Ordinal)), $"vault '{vault}' above {above}: expected {expected.Count}, got {indexed.Count}");
                }
        }

        private static long CreditScan(long height) =>
            BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).Find(c => c.CreatedInHeight == height)
                .Where(c => !c.VaultMade && c.Status != VaultCoinStatus.Orphaned).Sum(c => c.ValueSats);

        [Fact]
        public void TheBlockCreditTotals_AreBuiltAtTheHeight_AndFollowEveryCoinWritten()
        {
            var prior = Globals.VaultFiguresHeight;
            try
            {
                Globals.VaultFiguresHeight = 50;
                var coins = new List<VaultCoinRow>();
                for (var i = 0; i < 40; i++)
                {
                    var coin = Coin($"{i:x64}:{i % 3}", $"vault:{i % 4}", 1_000 + i, 800 + i % 5, vaultMade: i % 7 == 0);
                    BtcAttestStore.SaveCoin(coin, null);
                    coins.Add(coin);
                }
                Assert.False(VaultFigures.Built());
                Assert.Null(VaultFigures.CreditSats(800));
                VaultFigures.OnBlockStart(49);
                Assert.False(VaultFigures.Built());
                VaultFigures.OnBlockStart(50);
                Assert.True(VaultFigures.Built());
                for (var h = 799; h <= 806; h++) Assert.Equal(CreditScan(h), BtcDepositMaturity.BlockCreditSats(h));

                // Coins change as Bitcoin moves on: spent, pinned, orphaned by a rewind, credited again, new ones made.
                var rows = BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins);
                foreach (var (coin, i) in coins.Select((c, i) => (c, i)))
                {
                    var previous = rows.FindById(coin.Outpoint);
                    var next = rows.FindById(coin.Outpoint);
                    next.Status = (i % 4) switch { 0 => VaultCoinStatus.Spent, 1 => VaultCoinStatus.Orphaned, 2 => VaultCoinStatus.Pinned, _ => VaultCoinStatus.Unspent };
                    BtcAttestStore.SaveCoin(next, previous);
                }
                foreach (var coin in coins.Where((_, i) => i % 4 == 1).Take(3))
                {
                    var previous = rows.FindById(coin.Outpoint);
                    var next = rows.FindById(coin.Outpoint);
                    next.Status = VaultCoinStatus.Unspent; // confirmed again
                    BtcAttestStore.SaveCoin(next, previous);
                }
                BtcAttestStore.SaveCoin(Coin(new string('f', 64) + ":0", "vault:9", 7_777, 803), null);
                for (var h = 799; h <= 806; h++) Assert.Equal(CreditScan(h), BtcDepositMaturity.BlockCreditSats(h));

                VaultFigures.OnBlockStart(50); // built once: a second start changes nothing
                for (var h = 799; h <= 806; h++) Assert.Equal(CreditScan(h), BtcDepositMaturity.BlockCreditSats(h));
            }
            finally { Globals.VaultFiguresHeight = prior; }
        }

        [Fact]
        public void AVaultsYoungCoins_AreReadWithoutAnotherVaultsDustInTheSameBlock()
        {
            var prior = Globals.VaultFiguresHeight;
            try
            {
                Globals.VaultFiguresHeight = 50;
                BtcAttestStore.SaveMeta(new AttestationMetaRow { CheckpointHeight = 700, TipHeight = 900, EventsThroughHeight = 894 });
                // A large deposit to the victim's vault in Bitcoin block 895, with 6,000 outputs of 330 sats to another vault.
                BtcAttestStore.SaveCoin(Coin(new string('a', 64) + ":0", "victim:1", 20 * 100_000_000L, 895), null);
                BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).InsertBulk(
                    Enumerable.Range(0, 6_000).Select(i => Coin($"{i:x64}:1", "dust:1", 330, 895)));
                VaultFigures.OnBlockStart(50);

                long Measure()
                {
                    var before = GC.GetTotalAllocatedBytes(true);
                    Assert.Equal(20 * 100_000_000L, BtcDepositMaturity.YoungSats("victim:1"));
                    return GC.GetTotalAllocatedBytes(true) - before;
                }
                Measure();
                var withTotals = Measure();
                var before = GC.GetTotalAllocatedBytes(true);
                Assert.Equal(6_000, BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).Find(c => c.CreatedInHeight == 895).Count() - 1);
                var oneRead = GC.GetTotalAllocatedBytes(true) - before;
                // One read of the block's coins is what every young-coin figure of the victim cost before.
                Assert.True(withTotals * 20 < oneRead, $"the victim's young coins allocated {withTotals:N0} bytes; one read of the block's coins allocates {oneRead:N0}");
            }
            finally { Globals.VaultFiguresHeight = prior; }
        }

        /// <summary>
        /// A node that reaches the height already past it (upgraded later, or restored from a slot an older release made)
        /// builds the totals at its next block start: the same totals, as they answer what the rows answer. None of them is
        /// in what a checkpoint commits, so when a node built them changes nothing it commits.
        /// </summary>
        [Fact]
        public void ANodePastTheHeightWithoutTheTotals_BuildsThemAtItsNextBlock()
        {
            var prior = Globals.VaultFiguresHeight;
            try
            {
                Globals.VaultFiguresHeight = 50;
                for (var i = 0; i < 12; i++)
                    BtcAttestStore.SaveCoin(Coin($"{i:x64}:0", $"vault:{i % 3}", 2_000 + i, 900 + i % 4), null);
                Assert.False(VaultFigures.Built());
                VaultFigures.OnBlockStart(57);
                Assert.True(VaultFigures.Built());
                for (var h = 899; h <= 904; h++) Assert.Equal(CreditScan(h), BtcDepositMaturity.BlockCreditSats(h));

                var committed = VerifiedXCore.Services.StateSnapshotService.CommittedTags;
                Assert.DoesNotContain("btccredit", committed);
                Assert.DoesNotContain("btccompleted", committed);
                Assert.DoesNotContain("vclaims", committed);
            }
            finally { Globals.VaultFiguresHeight = prior; }
        }
    }
}
