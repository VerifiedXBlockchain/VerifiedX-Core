using System;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Vaults with many replaced keys, as blocks before would have left them: under each key one free coin, and one coin a fixed sweep spends whose
    /// value the sweep's row says. Written in bulk, for the tests that count what such a vault's figures read.
    /// </summary>
    internal static class ReplacedKeysSeed
    {
        private const long SweptSats = 6_400;

        public static string Script(string uid, int key) => "5120" + Hash($"key-{uid}-{key}");
        private static string Hash(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        private static string SweptCoin(string uid, int key) => Hash($"swept-{uid}-{key}") + ":0";
        private static string SweepOf(string uid, int key) => $"{BtcWithdrawals.SweepPrefix}{uid}|g{key}@1";

        /// <summary>This many keys older than each vault's current one, all replaced. Their coins are to be written after them.</summary>
        public static void Keys(IReadOnlyCollection<string> vaults, int count, IReadOnlyCollection<string> holders, long height)
        {
            using var stamped = StateWriteContext.WritingAt(height);
            var s3c = vaults.ToDictionary(uid => uid, uid =>
            {
                var current = BtcAttestStore.ScriptRowForVault(uid)!;
                current.Generation = count + 1;
                BtcAttestStore.SaveScript(current);
                return current.S3C;
            });
            BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).InsertBulk(vaults.SelectMany(uid => Enumerable.Range(1, count).Select(i => new VaultDepositScriptRow
            {
                ScriptHex = Script(uid, i), SmartContractUID = uid, KeyUID = $"{uid}-g{i}", Generation = i, Holders = holders.ToList(),
                HealthyHolders = holders.Count, MinSigners = 2, S3C = s3c[uid], RetiredAtVfxHeight = height, LastModifiedHeight = height,
            })).ToList());
            BtcAttestStore.RebuildKeyCoins(); // bulk insertion bypasses SaveScript
            BtcAttestStore.NoteScriptsWritten();
        }

        /// <summary>One free coin under each of those keys.</summary>
        public static void FreeCoins(IEnumerable<string> vaults, int count, long sats) => Insert(vaults.SelectMany(uid => Enumerable.Range(1, count).Select(i => new VaultCoinRow
        {
            Outpoint = Hash($"free-{uid}-{i}") + ":0", SmartContractUID = uid, FreeOf = uid, ScriptHex = Script(uid, i), ValueSats = sats,
            Status = VaultCoinStatus.Unspent, CreatedInHeight = 1, CreditedAtVfxHeight = 1,
        })));

        /// <summary>One fixed sweep of each of those keys, on a coin of its own.</summary>
        public static void Sweeps(IReadOnlyCollection<string> vaults, int count, long height)
        {
            Insert(vaults.SelectMany(uid => Enumerable.Range(1, count).Select(i => new VaultCoinRow
            {
                Outpoint = SweptCoin(uid, i), SmartContractUID = uid, ScriptHex = Script(uid, i), ValueSats = SweptSats,
                Status = VaultCoinStatus.Pinned, PinnedToRef = SweepOf(uid, i), CreatedInHeight = 1, CreditedAtVfxHeight = 1,
            })));
            var to = vaults.ToDictionary(uid => uid, uid => BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex);
            BtcAttestStore.Db.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).InsertBulk(vaults.SelectMany(uid => Enumerable.Range(1, count).Select(i => new VaultWithdrawalRow
            {
                Ref = SweepOf(uid, i), RequestHash = "", SmartContractUID = uid, AmountSats = SweptSats, FeeRate = BtcWithdrawals.SweepMaxFeeRate, RequestVfxHeight = height,
                IsSweep = true, State = VaultWithdrawalState.Pinned, DestinationScriptHex = to[uid], LastModifiedHeight = height,
                CoinSats = new() { SweptSats }, CoinHeights = new() { 1 }, CoinsKeyScriptHex = Script(uid, i),
                Pins = new() { new VaultPin { Txid = Hash($"sweep-{uid}-{i}"), Inputs = new() { SweptCoin(uid, i) }, FeeRate = BtcWithdrawals.SweepMaxFeeRate,
                    FeeSats = 2_000, DestinationSats = SweptSats - 2_000, PinnedAtVfxHeight = height } },
            })).ToList());
            FixedFigures.WorkOutAll(BtcAttestStore.Db); // bulk insertion bypasses SaveWithdrawal
            BtcAttestStore.NoteWritten();
        }

        private static void Insert(IEnumerable<VaultCoinRow> coins)
        {
            BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).InsertBulk(coins.ToList());
            BtcAttestStore.RebuildKeyCoins();
            BtcAttestStore.RebuildHeldByKey(); // bulk insertion bypasses SaveCoin
            BtcAttestStore.NoteWritten();
        }
    }
}
