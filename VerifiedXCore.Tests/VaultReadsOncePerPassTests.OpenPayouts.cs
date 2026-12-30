using System;
using System.IO;
using System.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public void OpenPayouts_KeepTheSameRowsAcrossAnIndexBuildAndRollback()
        {
            using var db = new LiteDB.LiteDatabase(new MemoryStream());
            var withdrawals = db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals);
            var address = BookingAddress(12);
            var longScript = new string('a', 86);
            var longVault = new string('b', 205);
            var outputs = BookingPayment("vault", 1, 100, 200,
                (address, 5_000), (address.ToUpperInvariant(), 14_000), (longScript, 17_000),
                (BookingAddress(1), BtcCanonicalWithdrawal.DustSats - 1)).Outputs;

            void Add(string reference, string vault, string script, VaultWithdrawalState state, long floor)
            {
                var row = HeldForBooking(vault, reference, script, 15_000);
                row.State = state;
                row.MinPayoutShareSats = floor;
                withdrawals.Upsert(row);
            }
            Add("waiting", "vault", address, VaultWithdrawalState.Waiting, 14_000);
            Add("fixed", "Vault", address.ToUpperInvariant(), VaultWithdrawalState.Pinned, 5_001);
            Add("held", "vault", address, VaultWithdrawalState.Held, 0);
            Add("later", "vault", address, VaultWithdrawalState.Pinned, 14_001);
            Add("closed", "vault", address, VaultWithdrawalState.Settled, 0);
            Add("elsewhere", "vault", BookingAddress(2), VaultWithdrawalState.Waiting, 0);
            Add("dust", "vault", BookingAddress(1), VaultWithdrawalState.Waiting, 0);
            Add("other", "another", address, VaultWithdrawalState.Waiting, 0);
            Add("long", "vault", longScript.ToUpperInvariant(), VaultWithdrawalState.Waiting, 17_000);
            Add("different", "vault", longScript + "aa", VaultWithdrawalState.Waiting, 0);
            Add("long-vault", longVault, address, VaultWithdrawalState.Held, 1);
            Add("long-both", longVault, longScript, VaultWithdrawalState.Waiting, 0);
            Add("other-long", longVault + "b", address, VaultWithdrawalState.Waiting, 0);

            void Compare()
            {
                foreach (var vault in new[] { "vault", longVault, "empty" })
                    foreach (var includeHeld in new[] { false, true })
                    {
                        var expected = withdrawals.FindAll()
                            .Where(r => db.Collation.Compare(r.SmartContractUID, vault) == 0 &&
                                (r.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned || includeHeld && r.State == VaultWithdrawalState.Held) &&
                                outputs.Any(o => o.Sats >= BtcCanonicalWithdrawal.DustSats && o.Sats >= r.MinPayoutShareSats &&
                                    string.Equals(o.ScriptHex, r.DestinationScriptHex, StringComparison.OrdinalIgnoreCase)))
                            .Select(r => r.Ref).OrderBy(r => r, StringComparer.Ordinal).ToArray();
                        // As a payment's outputs are looked for: an address at a time, up to the most it pays there, whole or in two reads.
                        foreach (var cut in new long[] { -1, 0, 5_000, 5_001, 13_999, 14_000 })
                        {
                            var actual = outputs.Where(o => o.Sats >= BtcCanonicalWithdrawal.DustSats).GroupBy(o => BtcAttestStore.OpenPayoutKeyOf(o.ScriptHex!))
                                .SelectMany(at =>
                                {
                                    var most = at.Max(o => o.Sats);
                                    return BtcAttestStore.OpenPayoutsAt(vault, at.Key, -1, Math.Min(cut, most), includeHeld, db)
                                        .Concat(BtcAttestStore.OpenPayoutsAt(vault, at.Key, Math.Min(cut, most), most, includeHeld, db));
                                }).Where(r => outputs.Any(o => o.Sats >= r.MinPayoutShareSats && string.Equals(o.ScriptHex, r.DestinationScriptHex, StringComparison.OrdinalIgnoreCase))); // long ones share a bucket
                            Assert.Equal(expected, actual.Select(r => r.Ref).OrderBy(r => r, StringComparer.Ordinal));
                        }
                    }
            }

            Compare();
            BtcAttestStore.EnsureIndexes(db);
            Compare();
            Assert.True(db.BeginTrans());
            Add("held", "vault", address, VaultWithdrawalState.Settled, 0);
            Add("later", "vault", address, VaultWithdrawalState.Waiting, 14_000);
            Compare();
            Assert.True(db.Rollback());
            Compare();
            Assert.True(withdrawals.DropIndex(BtcAttestStore.OpenPayoutName));
            Compare();
        }
    }
}
