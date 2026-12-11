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
    }
}
