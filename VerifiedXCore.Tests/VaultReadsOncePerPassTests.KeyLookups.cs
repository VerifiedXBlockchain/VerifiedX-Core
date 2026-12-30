using System;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task ARequestOnEachVault_ChecksTheCurrentKeyAndOneDestination_WithoutListingTheKeys()
        {
            await Start();
            var first = await VaultOfKeys(4);
            var second = await CreateVault(Tip + 1, keyHolders: _pool, isS3C: true);
            await AddKey(second.Uid);
            var vaults = new[] { first.Uid, second.Uid };
            var keys = vaults.ToDictionary(v => v, v => BtcAttestStore.ScriptRowsForVault(v));
            var before = BtcAttestStore.ScriptRowsForVaultCallsForTests;
            using (VaultKeyCheckReads.Open())
            {
                foreach (var uid in vaults)
                {
                    var spelling = uid.ToUpperInvariant();
                    Assert.Equal(keys[uid][^1].ScriptHex, VaultKeyCheckReads.CurrentKey(uid)!.ScriptHex);
                    Assert.Equal(keys[uid][0].CreatedAtVfxHeight, VBTCService.WatchedSince(uid));
                    Assert.Null(BtcWithdrawals.Refusal(Request(uid, 10_000, 2), Tip + 1));
                    foreach (var key in keys[uid])
                    {
                        var address = Script.FromHex(key.ScriptHex).GetDestinationAddress(Network.Main)!.ToString();
                        Assert.Contains("deposit address", BtcWithdrawals.Refusal(Request(uid, 10_000, 2, address), Tip + 1));
                        Assert.Contains("deposit address", BtcWithdrawals.DestinationRefusal(address, new[] { uid }));
                        Assert.True(VaultKeyCheckReads.HasScript(uid, key.ScriptHex));
                        Assert.False(VaultKeyCheckReads.HasScript(vaults.Single(other => other != uid), key.ScriptHex));
                        if (key.ScriptHex.ToUpperInvariant() != key.ScriptHex)
                            Assert.False(VaultKeyCheckReads.HasScript(uid, key.ScriptHex.ToUpperInvariant()));
                        if (VaultKeyCheckReads.Watches(spelling))
                            Assert.True(VaultKeyCheckReads.HasScript(spelling, key.ScriptHex));
                    }
                }
            }
            Assert.Equal(before, BtcAttestStore.ScriptRowsForVaultCallsForTests);
        }

        [Fact]
        public async Task TheTwoEnds_KeepGenerationTiesAndStoreSpelling_WhenAVaultCrossesTheIndexCutoff()
        {
            await Start();
            var shortId = new string('a', 198) + ":1";
            var longId = shortId.Insert(10, "\u00ad");
            void Add(string uid, int generation, char digit, bool sibling = false) =>
                BtcAttestStore.SaveScript(new VaultDepositScriptRow
                {
                    SmartContractUID = uid, Generation = generation, ScriptHex = "5120" + new string(digit, 64),
                    SiblingOfScriptHex = sibling ? new string('0', 64) : null, CreatedAtVfxHeight = generation + 1,
                });
            Add(shortId, 0, '1');
            Add(shortId, 1, 'f', sibling: true);
            Add(shortId, 1, '2');
            Add(longId, 2, 'd');
            Add(longId, 2, 'e', sibling: true);
            using (VaultKeyCheckReads.Open())
            {
                void Check(string uid)
                {
                    var ordered = BtcAttestStore.ScriptRowsForVault(uid);
                    var before = BtcAttestStore.ScriptRowsForVaultCallsForTests;
                    Assert.Equal(ordered[0].ScriptHex, VaultKeyCheckReads.FirstKey(uid)!.ScriptHex);
                    Assert.Equal(ordered[^1].ScriptHex, VaultKeyCheckReads.CurrentKey(uid)!.ScriptHex);
                    Assert.Equal(ordered.Count > 1, BtcAttestStore.EndKey(uid, true, null).Several);
                    Assert.Equal(before, BtcAttestStore.ScriptRowsForVaultCallsForTests);
                }
                Check(shortId);
                Check(longId);
                Add(longId, 3, 'a');
                Add(shortId, 0, '0', sibling: true);
                Check(shortId);
                Check(longId);
            }
        }

        [Fact]
        public async Task AHealthCount_ReadsEachVaultOnceAcrossItsCurrentAndRetiredKeys_AndCountsAgainNextTime()
        {
            await Start();
            var first = await VaultOfKeys(4);
            var second = await CreateVault(Tip + 1, keyHolders: _pool, isS3C: true);
            await AddKey(second.Uid);
            var prior = (Globals.RetiredKeyHealthHeight, Globals.CeremonyLivenessHeight, Globals.SeatRolesHeight, BtcVaultKeys.ReadEveryVaultForTests);
            try
            {
                Globals.RetiredKeyHealthHeight = Globals.CeremonyLivenessHeight = Globals.SeatRolesHeight = 1;
                BtcVaultKeys.ReadEveryVaultForTests = true; // each key asks for its vault: still one lookup a vault
                var keys = new[] { first.Uid, second.Uid }.SelectMany(uid => BtcAttestStore.ScriptRowsForVault(uid)).ToList();
                Assert.Equal(6, keys.Count);
                Assert.Equal(4, keys.Count(k => k.RetiredAtVfxHeight > 0));
                foreach (var height in new[] { Tip + 1, Tip + 2 })
                {
                    var expected = keys.ToDictionary(k => k.ScriptHex, k => BtcVaultKeys.HealthyHoldersAt(k, height));
                    var before = BtcAttestStore.ScriptRowsForVaultCallsForTests;
                    var lookups = BtcVaultKeys.HealthVaultReadsForTests;
                    BtcVaultKeys.CheckHealth(height);
                    Assert.Equal(2, BtcVaultKeys.HealthVaultReadsForTests - lookups);
                    Assert.Equal(before, BtcAttestStore.ScriptRowsForVaultCallsForTests);
                    foreach (var key in keys)
                    {
                        Assert.NotNull(expected[key.ScriptHex]);
                        Assert.Equal(expected[key.ScriptHex], BtcAttestStore.ScriptRow(key.ScriptHex)!.HealthyHolders);
                    }
                }
            }
            finally { (Globals.RetiredKeyHealthHeight, Globals.CeremonyLivenessHeight, Globals.SeatRolesHeight, BtcVaultKeys.ReadEveryVaultForTests) = prior; }
        }

        [Fact]
        public async Task AMoveOfAVaultWithReplacedKeys_ReadsTheTwoEnds_WithoutListingTheKeys()
        {
            await Start();
            var vault = await VaultOfKeys(4);
            var rows = BtcAttestStore.ScriptRowsForVault(vault.Uid);
            var move = VBTCService.BuildS3CVaultMoveTx(vault.Uid, Minter.Address, _pool.Select(p => p.Address));
            move.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(move.Hash, Minter.Key, Minter.Pub);
            var before = BtcAttestStore.ScriptRowsForVaultCallsForTests;
            Assert.Null(BtcVaultKeys.MoveRequestRefusal(move, Tip + 1));
            Assert.Equal(rows[^1].ScriptHex, BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex);
            Assert.Equal(rows[0].CreatedAtVfxHeight, VBTCService.WatchedSince(vault.Uid));
            Assert.Equal(before, BtcAttestStore.ScriptRowsForVaultCallsForTests);
        }
    }
}
