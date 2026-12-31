using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>Whose backups of key shares a node keeps and returns: the holders of the keys that have coins, told without reading a coin.</summary>
    public partial class BtcVaultKeysHolderIndexTests
    {
        /// <summary>The holders of keys with coins as they were read before: every key's row, and for each the coins of its vault.</summary>
        private static HashSet<string> WithCoinsByTheCoins()
        {
            var holders = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll().ToList())
                if (BtcVaultKeys.HeldUnder(key) > 0) holders.UnionWith(BtcVaultKeys.HoldersToKeep(BtcVaultKeys.Holders(key)));
            return holders;
        }

        private static VaultCoinRow HeldCoin(string outpoint, string vault, string? script, VaultCoinStatus status = VaultCoinStatus.Unspent, long sats = 5_000) => new()
        {
            Outpoint = outpoint, SmartContractUID = vault, ScriptHex = script, ValueSats = sats, Status = status, CreatedInHeight = 1,
        };

        /// <summary>
        /// Keys and coins at random: current and replaced keys, due for a new one or not, with and without coins, a vault whose first key has its
        /// holders from its contract, names of vaults that differ in case, coins without a script. The holders are those the coins give. After a
        /// key's change that is so at once; a coin alone does not renew the answer, so it is forgotten there.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void TheHoldersOfKeysWithCoins_AreThoseTheCoinsGive_WhateverWroteThem(int seed)
        {
            var vaults = new[] { "aa:1", "AA:1", "contract:1", "zz:1", "v:" + new string('a', 210) };
            ContractOf("contract:1", false, "h1", "h7", "h8");
            var scripts = Enumerable.Range(0, 20).Select(i => new[] { "aa", "a1", "0f", "ff" }[i % 4] + i.ToString("x2")).ToArray();
            var random = new Random(seed);
            FrostHolderIdentity.ForgetForTests();
            int some = 0, ofTheContract = 0, none = 0;
            try
            {
                for (var step = 0; step < 250; step++)
                {
                    if (random.Next(3) == 0)
                    {
                        var script = scripts[random.Next(scripts.Length)];
                        var key = BtcAttestStore.ScriptRow(script) ?? Key(script, random.Next(3) == 0 ? "contract:1" : vaults[random.Next(vaults.Length)], createdAt: random.Next(5, 40));
                        key.Generation = random.Next(6);
                        key.Holders = key.SmartContractUID == "contract:1" && random.Next(2) == 0 ? new List<string>()
                            : Enumerable.Range(0, random.Next(1, 3)).Select(_ => Seats[random.Next(Seats.Length)]).ToList();
                        key.RetiredAtVfxHeight = random.Next(2) == 0 ? 0 : 50;
                        key.RekeyDueSinceVfxHeight = key.RetiredAtVfxHeight == 0 && random.Next(3) == 0 ? 45 : 0;
                        BtcAttestStore.SaveScript(key);
                    }
                    else
                    {
                        var outpoint = random.Next(12).ToString("x64") + ":0";
                        var script = random.Next(5) == 0 ? null : scripts[random.Next(scripts.Length)];
                        var vault = random.Next(4) > 0 && script != null && BtcAttestStore.ScriptRow(script) is { } its ? its.SmartContractUID : vaults[random.Next(vaults.Length)];
                        BtcAttestStore.SaveCoin(HeldCoin(outpoint, vault, script, random.Next(2) == 0 ? VaultCoinStatus.Unspent : (VaultCoinStatus)random.Next(5),
                            random.Next(3) == 0 ? 1 : 5_000), BtcAttestStore.Coin(outpoint));
                        FrostHolderIdentity.ForgetForTests();
                    }
                    var byCoins = WithCoinsByTheCoins();
                    Assert.True(byCoins.SetEquals(FrostHolderIdentity.LiveHolders()), $"step {step}: the coins give {string.Join(",", byCoins)}, the amounts {string.Join(",", FrostHolderIdentity.LiveHolders())}");
                    foreach (var address in Seats.Append("nobody")) Assert.Equal(byCoins.Contains(address), FrostHolderIdentity.HoldsLiveKey(address));
                    if (byCoins.Count == 0) none++; else some++;
                    if (byCoins.Contains("h8") && byCoins.Contains("h7") && byCoins.Contains("h1")) ofTheContract++;
                }
            }
            finally { FrostHolderIdentity.ForgetForTests(); }
            Assert.True(some > 150 && none > 3 && ofTheContract > 5, $"{some} with holders, {ofTheContract} with a contract's, {none} with none");
        }

        /// <summary>An address that holds no share of any key is told so with nothing read of the store, however many keys and coins there are.</summary>
        [Fact]
        public void AnAddressWithoutAShare_IsAnsweredFromMemory()
        {
            for (var i = 0; i < 60; i++)
            {
                Save(Key("aa" + i.ToString("x4"), "v" + i % 5, 10, i < 5 ? 0 : 50, "h" + i % 9, "other" + i));
                BtcAttestStore.SaveCoin(HeldCoin(i.ToString("x64") + ":0", "v" + i % 5, "aa" + i.ToString("x4")), null);
            }
            using var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            FrostHolderIdentity.ForgetForTests();
            try
            {
                BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db);
                counts.Reset();
                for (var i = 0; i < 200; i++) Assert.False(FrostHolderIdentity.HoldsLiveKey("stranger" + i));
                foreach (var table in new[] { BtcAttestStore.Scripts, BtcAttestStore.Coins, BtcAttestStore.HeldByKey }) Assert.Equal(0, counts.Documents(table));
                // One that holds a share: no coin, no key's row, and the amounts of the keys at most once each, however often it asks.
                for (var i = 0; i < 200; i++) Assert.True(FrostHolderIdentity.HoldsLiveKey("h" + i % 9));
                Assert.Equal((0, 0), (counts.Documents(BtcAttestStore.Scripts), counts.Documents(BtcAttestStore.Coins)));
                Assert.InRange(counts.Documents(BtcAttestStore.HeldByKey), 1, 60);
            }
            finally { FrostHolderIdentity.ForgetForTests(); }
        }

        /// <summary>Whoever asks while the holders are worked out waits for that and does not have it done beside it: one reading, begun after they all asked, answers them all.</summary>
        [Fact]
        public void ManyWhoAskAtOnce_ShareOneReading()
        {
            const int keys = 80, asking = 24;
            for (var i = 0; i < keys; i++)
            {
                Save(Key("aa" + i.ToString("x4"), "v" + i % 5, 10, i < 5 ? 0 : 50, "holder", "other" + i));
                BtcAttestStore.SaveCoin(HeldCoin(i.ToString("x64") + ":0", "v" + i % 5, "aa" + i.ToString("x4")), null);
            }
            using var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            FrostHolderIdentity.ForgetForTests();
            var gate = typeof(FrostHolderIdentity).GetField("_liveGate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            try
            {
                BtcVaultKeys.KeyHolderIndex.Of(BtcAttestStore.Db);
                counts.Reset();
                var answers = new bool[asking];
                var threads = Enumerable.Range(0, asking).Select(i => new Thread(() => answers[i] = FrostHolderIdentity.LiveHolders(fresh: true).Contains("holder")) { IsBackground = true }).ToList();
                lock (gate) // as while another's answer is worked out
                {
                    threads.ForEach(t => t.Start());
                    bool Waits(Thread t) => (t.ThreadState & ThreadState.WaitSleepJoin) != 0;
                    for (int i = 0, inARow = 0; i < 3_000 && inARow < 5; i++) { Thread.Sleep(10); inARow = threads.All(Waits) ? inARow + 1 : 0; }
                    Assert.All(threads, t => Assert.True(Waits(t)));
                    Assert.Equal(0, counts.Documents(BtcAttestStore.HeldByKey));
                }
                threads.ForEach(t => Assert.True(t.Join(TimeSpan.FromSeconds(60))));
                Assert.All(answers, Assert.True);
                Assert.Equal((0, 0), (counts.Documents(BtcAttestStore.Scripts), counts.Documents(BtcAttestStore.Coins)));
                Assert.Equal(keys, counts.Documents(BtcAttestStore.HeldByKey));

                // Whoever asks after that reading for one as of now has another.
                Assert.Contains("holder", FrostHolderIdentity.LiveHolders(fresh: true));
                Assert.Equal(2 * keys, counts.Documents(BtcAttestStore.HeldByKey));
            }
            finally { FrostHolderIdentity.ForgetForTests(); }
        }

        /// <summary>A vault's new key counts as soon as it is recorded, not only once the last answer is a minute old.</summary>
        [Fact]
        public void AKeyThatHasJustChanged_IsSeenAtOnce()
        {
            FrostHolderIdentity.ForgetForTests();
            try
            {
                Save(Key("aa01", "v1", 10, 0, "h1"));
                BtcAttestStore.SaveCoin(HeldCoin("a:0", "v1", "aa01"), null);
                Assert.True(FrostHolderIdentity.HoldsLiveKey("h1"));
                Assert.False(FrostHolderIdentity.HoldsLiveKey("h2"));

                BtcAttestStore.SaveCoin(HeldCoin("b:0", "v2", "bb01"), null); // paid before its key is recorded
                Save(Key("bb01", "v2", 20, 0, "h2"));
                Assert.True(FrostHolderIdentity.HoldsLiveKey("h2"));

                Retire("aa01", 30);
                Save(Key("aa02", "v1", 30, 0, "h3"));
                Assert.True(FrostHolderIdentity.HoldsLiveKey("h1"));  // the replaced key still has the coin
                Assert.False(FrostHolderIdentity.HoldsLiveKey("h3")); // the new one has none
                BtcAttestStore.SaveCoin(HeldCoin("a:0", "v1", "aa01", VaultCoinStatus.Spent), BtcAttestStore.Coin("a:0"));
                BtcAttestStore.SaveCoin(HeldCoin("c:0", "v1", "aa02"), null);
                Assert.Contains("h3", FrostHolderIdentity.LiveHolders(fresh: true));
                Assert.True(FrostHolderIdentity.HoldsLiveKey("h3"));
                Assert.False(FrostHolderIdentity.HoldsLiveKey("h1"));
            }
            finally { FrostHolderIdentity.ForgetForTests(); }
        }
    }
}
