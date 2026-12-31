using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The keys past a holder's exit (BtcVaultKeys.HeldPastExit) come from the index and the amounts kept per key, and are the ones every
    /// key row and the coins give; <see cref="PastExitByEveryRow"/> is that read, kept as it was.
    /// </summary>
    public partial class BtcVaultKeysHolderIndexTests
    {
        private const long LeftAt = 1_000, FirstStep = LeftAt + BtcVaultKeys.UnsweptResponseBlocks, SecondStep = LeftAt + BtcVaultKeys.UnsweptPublishBlocks;

        private static List<BtcVaultKeys.KeyPastExit> PastExitByEveryRow(long height, LiteDatabase db)
        {
            var found = new List<BtcVaultKeys.KeyPastExit>();
            var departed = ValidatorBond.AllRows(db).Where(b => !b.Released && b.ExitHeight > 0 && height - b.ExitHeight >= BtcVaultKeys.UnsweptResponseBlocks)
                .ToDictionary(b => b.Address, b => b.ExitHeight, StringComparer.Ordinal);
            if (departed.Count == 0) return found;
            var coins = db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins);
            foreach (var vault in db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll().ToList().GroupBy(k => k.SmartContractUID).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                if (VBTCChainView.GetVault(vault.Key)?.Feature?.IsS3C == true) continue;
                var uid = vault.Key;
                var held = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var coin in coins.Find(c => c.FreeOf == uid).Concat(coins.Find(c => c.SmartContractUID == uid && c.Status == VaultCoinStatus.Pinned))
                             .Where(c => c.SmartContractUID == uid && c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned)
                             .GroupBy(c => c.Outpoint, StringComparer.Ordinal).Select(g => g.First()).ToList())
                    if (coin.SmartContractUID == uid && BtcAttestStore.ScriptRowOfCoin(coin, db)?.ScriptHex is { } script)
                        held[script] = held.GetValueOrDefault(script) + coin.ValueSats;
                foreach (var key in vault.OrderBy(k => k.Generation))
                {
                    var holder = BtcVaultKeys.Holders(key).Where(departed.ContainsKey).OrderBy(h => departed[h]).ThenBy(h => h, StringComparer.Ordinal).FirstOrDefault();
                    var sats = held.GetValueOrDefault(key.ScriptHex);
                    if (holder == null || (key.RetiredAtVfxHeight > 0 && sats == 0)) continue;
                    found.Add(new BtcVaultKeys.KeyPastExit(key.SmartContractUID, key.ScriptHex, key.DepositAddress, key.Generation, key.RetiredAtVfxHeight > 0,
                        holder, departed[holder], sats, height - departed[holder] >= BtcVaultKeys.UnsweptPublishBlocks));
                }
            }
            return found;
        }

        private static void Leaves(LiteDatabase db, string holder, long exit, bool released = false) =>
            db.GetCollection<ValidatorBondRow>(ValidatorBond.Collection).Upsert(new ValidatorBondRow { Address = holder, BondedAtHeight = 2, FundedSinceHeight = 2, ExitHeight = exit, Released = released });

        private static void ContractOf(string vault, bool ofItsOwner, params string[] holders) => SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
        {
            SmartContractUID = vault, MinterAddress = "xMinter", OwnerAddress = "xMinter",
            ContractData = VbtcTestContracts.VaultContractData(vault, "xMinter", "bc1q0002", isS3C: ofItsOwner, snapshot: holders),
        });

        /// <summary>
        /// Vaults at random, one of its owner, one whose first key was recorded without holders and two whose names differ in case alone;
        /// keys current and retired, with coins and without; coins free, pinned, spent, without a script and before their key; holders who
        /// left at three heights, one of them back out of its bond. The same keys in the same order, with the amounts looked up by key and read in one pass.
        /// </summary>
        [Theory]
        [InlineData("en-US/IgnoreCase", 1)]
        [InlineData("da-DK/IgnoreCase", 2)]
        [InlineData("en-US/None", 3)]
        [InlineData(null, 4)]
        public void TheKeysPastAnExit_AreThoseEveryRowGives(string? order, int seed)
        {
            var prior = (Globals.UnsweptResponseHeight, BtcAttestStore.MostAmountsById);
            var vaults = new[] { "aa:1", "AA:1", "own:1", "contract:1", "v:" + new string('a', 210), "zz:1" };
            var scripts = Enumerable.Range(0, 30).Select(i => new[] { "aa", "a1", "0f", "ff" }[i % 4] + i.ToString("x2")).ToArray();
            var random = new Random(seed);
            ContractOf("own:1", true, Seats);
            ContractOf("contract:1", false, "h1", "h2", "h7");
            Assert.True(VBTCChainView.GetVault("own:1")!.Feature!.IsS3C);
            Assert.False(VBTCChainView.GetVault("contract:1")!.Feature!.IsS3C);
            var db = OpenHeld("past.db", order);
            int given = 0, retired = 0, published = 0, ofTheContract = 0, byAnEarlier = 0;
            try
            {
                Globals.UnsweptResponseHeight = 0;
                foreach (var (holder, i) in new[] { "h3", "h1", "h5", "h7" }.Select((h, i) => (h, i))) Leaves(db, holder, LeftAt + 10 * (i / 2));
                Leaves(db, "h2", LeftAt - 5, released: true);
                Leaves(db, "h4", LeftAt + 60_000);
                void Check()
                {
                    foreach (var height in new[] { FirstStep - 1, FirstStep, FirstStep + 10, SecondStep, SecondStep + 10, SecondStep + 60_000 })
                    {
                        var rows = PastExitByEveryRow(height, db);
                        foreach (var most in new[] { 0, 1_024 })
                        {
                            BtcAttestStore.MostAmountsById = most;
                            Assert.Equal(rows, BtcVaultKeys.HeldPastExit(height, db));
                        }
                        foreach (var vault in vaults.Where(_ => order?.EndsWith("None") == true)) // elsewhere the call for one vault finds the other spelling's keys too
                            Assert.Equal(rows.Where(k => k.SmartContractUID == vault).OrderBy(k => k.ScriptHex, StringComparer.Ordinal),
                                BtcVaultKeys.HeldPastExit(height, db, vault).OrderBy(k => k.ScriptHex, StringComparer.Ordinal)); // it reads keys of one generation in its index's order
                        given += rows.Count;
                        retired += rows.Count(k => k.Retired);
                        published += rows.Count(k => k.Published);
                        ofTheContract += rows.Count(k => k.SmartContractUID == "contract:1" && !(BtcAttestStore.ScriptRow(k.ScriptHex, db)!.Holders?.Count > 0));
                        byAnEarlier += rows.Count(k => BtcVaultKeys.Holders(BtcAttestStore.ScriptRow(k.ScriptHex, db)!).First() != k.Holder);
                    }
                }
                Check(); // nothing stored
                for (var round = 0; round < 60; round++)
                {
                    for (var n = random.Next(1, 6); n > 0; n--)
                    {
                        if (random.Next(2) == 0)
                        {
                            var at = random.Next(scripts.Length);
                            var script = scripts[at];
                            var key = BtcAttestStore.ScriptRow(script, db) ?? Key(script, vaults[at % vaults.Length], createdAt: random.Next(5, 40));
                            key.DepositAddress = "bc1q" + script;
                            key.Generation = random.Next(5);
                            key.Holders = key.SmartContractUID == "contract:1" && random.Next(2) == 0 ? new List<string>()
                                : Enumerable.Range(0, random.Next(1, 5)).Select(_ => Seats[random.Next(Seats.Length)]).ToList();
                            key.RetiredAtVfxHeight = random.Next(3) == 0 ? 0 : 50;
                            BtcAttestStore.SaveScript(key, db);
                            continue;
                        }
                        var outpoint = random.Next(40).ToString("x64") + ":0";
                        var under = random.Next(scripts.Length);
                        BtcAttestStore.SaveCoin(new VaultCoinRow
                        {
                            Outpoint = outpoint, SmartContractUID = vaults[(random.Next(5) == 0 ? random.Next(vaults.Length) : under) % vaults.Length], ValueSats = random.Next(3) == 0 ? 1 : random.Next(300, 90_000),
                            ScriptHex = random.Next(5) == 0 ? null : scripts[under], Status = (VaultCoinStatus)random.Next(5),
                            BacksNothing = random.Next(3) == 0, CreatedInHeight = 1,
                        }, BtcAttestStore.Coin(outpoint, db), db);
                    }
                    Check();
                }
            }
            finally
            {
                (Globals.UnsweptResponseHeight, BtcAttestStore.MostAmountsById) = prior;
                db.Dispose();
            }
            Assert.True(retired > 100 && published > 100 && ofTheContract > 50 && byAnEarlier > 100, $"{given} keys given: {retired} retired, {published} published, {ofTheContract} by their contract, {byAnEarlier} whose first holder is another");
        }

        /// <summary>
        /// On the block 150,000 or 204,000 after an exit the notices of a block read the rows of the keys told and no others: not every key,
        /// nor the keys the one who left had a share of and whose coins are gone.
        /// </summary>
        [Theory]
        [InlineData(FirstStep, 1_024)]
        [InlineData(SecondStep, 1_024)]
        [InlineData(FirstStep, 0)]
        public void ABlockOnWhichAKeyReachesAStep_ReadsOnlyTheKeysTold(long height, int byId)
        {
            var prior = (Globals.UnsweptResponseHeight, BtcAttestStore.MostAmountsById);
            try
            {
                (Globals.UnsweptResponseHeight, BtcAttestStore.MostAmountsById) = (0, byId);
                for (var i = 1; i <= 200; i++) Save(Key("bb" + i.ToString("x4"), "swept" + i % 5, 10, 50, "leaver", "other" + i));
                Save(Key("aa01", "vA", 10, 50, "leaver"));
                Save(Key("aa02", "vA", 50, 0, "stays"));
                Save(Key("aa03", "vB", 10, 0, "stays", "leaver"));
                BtcAttestStore.SaveCoin(new VaultCoinRow { Outpoint = "a:0", SmartContractUID = "vA", ScriptHex = "aa01", ValueSats = 700, Status = VaultCoinStatus.Unspent }, null);
                Leaves(BtcAttestStore.Db, "leaver", LeftAt);
                using var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
                BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db); // the index is made
                var all = PastExitByEveryRow(height, BtcAttestStore.Db);
                SeatNotices.PrimeIfNeeded(height - 1); // what a node held at its start is not told
                counts.Reset();

                var told = SeatNotices.AfterCommit(height);

                Assert.Equal(new[] { "aa01", "aa03" }, all.Select(k => k.ScriptHex));
                Assert.Equal(2, told.Count(line => line.Contains("is still not swept") || line.Contains("is not swept")));
                Assert.Equal(0, counts.AllScriptReads);
                Assert.InRange(counts.Documents(BtcAttestStore.Scripts), 2, 4); // the two keys told
                Assert.Equal(0, counts.Documents(BtcAttestStore.Coins));
            }
            finally { (Globals.UnsweptResponseHeight, BtcAttestStore.MostAmountsById) = prior; }
        }
    }
}
