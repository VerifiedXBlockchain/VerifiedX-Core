using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.KeyClassRecordedHeight the count of the vault keys' holders goes through at most BtcVaultKeys.HealthRowsPerBlock key
    /// rows a block, in script order, its place kept in the state: begun in a block that counted every key before, it goes on block by
    /// block, and a key is written (due, stranded) in the block that counts it. The same on every node and every way of applying the
    /// blocks again; a chain with fewer keys than a block counts falls due in the same blocks as below the height.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        private sealed class SliceSettings : IDisposable
        {
            private readonly (long Class, long Liveness, long Retired, long CheckBlock, int? Rows) _prior =
                (Globals.KeyClassRecordedHeight, Globals.CeremonyLivenessHeight, Globals.RetiredKeyHealthHeight, Globals.CheckBlockHealthHeight, BtcVaultKeys.HealthRowsPerBlockForTests);

            public SliceSettings(int? rowsPerBlock, long fromHeight = 1)
            {
                Globals.KeyClassRecordedHeight = fromHeight;
                Globals.CeremonyLivenessHeight = Globals.RetiredKeyHealthHeight = Globals.CheckBlockHealthHeight = 1;
                BtcVaultKeys.HealthRowsPerBlockForTests = rowsPerBlock;
            }

            public void Dispose() =>
                (Globals.KeyClassRecordedHeight, Globals.CeremonyLivenessHeight, Globals.RetiredKeyHealthHeight, Globals.CheckBlockHealthHeight, BtcVaultKeys.HealthRowsPerBlockForTests) = _prior;
        }

        private static List<VaultDepositScriptRow> AllKeys() =>
            BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll().OrderBy(k => k.ScriptHex, StringComparer.Ordinal).ToList();

        /// <summary>The block that counts each key of a count begun at <paramref name="since"/>, by its place in script order.</summary>
        private static Dictionary<string, long> CountedIn(long since, int rowsPerBlock) =>
            AllKeys().Select((k, i) => (k.ScriptHex, Block: since + i / rowsPerBlock)).ToDictionary(x => x.ScriptHex, x => x.Block, StringComparer.Ordinal);

        [Fact]
        public async Task ABlocksCount_ReadsAtMostItsRowsOfKeys_HoweverManyKeysThereAre()
        {
            await Start();
            using var settings = new SliceSettings(40);
            var holders = Signers.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
            for (var v = 0; v < 60; v++)
            {
                var uid = FrostDkgAttestation.NewContractUid();
                for (var g = 0; g <= 4; g++)
                {
                    var address = NewTaprootAddress();
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow
                    {
                        ScriptHex = ScriptOf(address).ToHex(), SmartContractUID = uid, DepositAddress = address, CreatedAtVfxHeight = Tip, Generation = g,
                        KeyUID = g == 0 ? uid : uid + ":" + g, Holders = holders.ToList(), MinSigners = 3, RetiredAtVfxHeight = g < 4 ? Tip : 0, S3C = v % 2 == 0,
                    });
                }
            }
            Assert.Equal(300, AllKeys().Count);
            while ((Tip + 1) % BtcVaultKeys.HealthCheckBlocks != 0) await Apply(Tip + 1);
            var since = Tip + 1;
            var counted = CountedIn(since, 40);
            var most = 0L;
            for (var b = 0; b < 12; b++)
            {
                var before = BtcVaultKeys.HealthRowsReadForTests;
                await Apply(Tip + 1);
                most = Math.Max(most, BtcVaultKeys.HealthRowsReadForTests - before);
            }
            Assert.InRange(most, 1, 41);                                            // a block's part, and the one after it to see where it ends
            // Every key counted once, in the block its place gives it: 300 keys, 40 a block, from the check block on.
            Assert.All(AllKeys(), k => Assert.Equal(counted[k.ScriptHex], k.HealthCheckedAtVfxHeight));
            var pass = BtcAttestStore.GetMeta()!.Health!;
            Assert.Equal((0L, (string?)null, since + 7), (pass.Since, pass.After, pass.At));
        }

        /// <summary>
        /// A holder of every key leaves, so the count saves each key it comes to, far more than are kept beside the index of the keys. A mint in a
        /// block behind five such blocks, and one a node takes into its mempool beside five more, have no key row read for them.
        /// </summary>
        [Fact]
        public async Task AMint_BehindTheCountOfManyKeys_OrBesideIt_HasNoKeyReadAgain()
        {
            await Start();
            while (Tip < H1 + 16) await Apply(Tip + 1);
            PoolAnnouncesItself();
            const int rows = 20;
            using var settings = new SliceSettings(rows);
            var most = BtcVaultKeys.KeyHolderIndex.MostSavedApart;
            VfxTx Mint()
            {
                var uid = $"{Guid.NewGuid():N}:{TimeUtil.GetTime()}";
                var tx = new VfxTx
                {
                    Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0M, Nonce = 0, TransactionType = TransactionType.NFT_MINT,
                    Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = VbtcTestContracts.BuildContractData(uid, Minter.Address, null), MD5List = "NA" } }),
                };
                tx.Fee = FeeCalcService.CalculateTXFee(tx);
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
                return tx;
            }
            async Task Minted(string when)
            {
                var (taken, why) = await InPeerBlock(NewKey(), Mint());
                Assert.True(taken, $"{when}: {why}");
            }
            try
            {
                BtcVaultKeys.KeyHolderIndex.MostSavedApart = 5;
                var holders = Signers.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                for (var v = 0; v < 10; v++)
                {
                    var uid = FrostDkgAttestation.NewContractUid();
                    for (var g = 0; g < 30; g++)
                    {
                        var address = NewTaprootAddress();
                        BtcAttestStore.SaveScript(new VaultDepositScriptRow
                        {
                            ScriptHex = ScriptOf(address).ToHex(), SmartContractUID = uid, DepositAddress = address, CreatedAtVfxHeight = Tip, Generation = g,
                            KeyUID = g == 0 ? uid : uid + ":" + g, Holders = holders.ToList(), MinSigners = 3, HealthyHolders = 4, RetiredAtVfxHeight = g < 29 ? Tip : 0,
                        });
                    }
                }
                ValidatorExitAt(Tip + 2, Signers[3]);
                while ((Tip + 1) % BtcVaultKeys.HealthCheckBlocks != 0) await Apply(Tip + 1);
                await Minted("before the count");                                  // the first question reads every key
                int Counted() => AllKeys().Count(k => k.HealthyHolders == 3);
                var (before, whole) = (Counted(), BtcVaultKeys.KeyHolderIndex.WholeForTests);

                for (var b = 0; b < 5; b++) await Apply(Tip + 1);
                await Minted("behind five blocks of the count");
                Assert.Equal(whole, BtcVaultKeys.KeyHolderIndex.WholeForTests);
                var behind = Counted();
                Assert.InRange(behind - before, 5 * rows - 5, 7 * rows);

                var admitted = Task.Run(async () =>
                {
                    var said = new List<(bool, string)>();
                    for (var i = 0; i < 10; i++) said.Add(await TransactionValidatorService.VerifyTX(Mint()));
                    return said;
                });
                for (var b = 0; b < 5; b++) await Apply(Tip + 1);
                Assert.All(await admitted, a => Assert.True(a.Item1, a.Item2));
                Assert.Equal(whole, BtcVaultKeys.KeyHolderIndex.WholeForTests);
                Assert.InRange(Counted() - behind, 5 * rows - 5, 7 * rows);
            }
            finally { BtcVaultKeys.KeyHolderIndex.MostSavedApart = most; }
        }

        [Fact]
        public async Task AKeyFallsDue_AndARetiredOneIsStranded_InTheBlockThatCountsIt_OnEveryWayOfApplyingTheBlocks()
        {
            await Start();
            while (Tip < H1 + 16) await Apply(Tip + 1);
            PoolAnnouncesItself();
            const int rows = 3;
            using var settings = new SliceSettings(rows);
            var vaults = new List<string>();
            for (var i = 0; i < 6; i++) vaults.Add((await CreateVault(Tip + 1, keyHolders: Signers, isS3C: i % 2 == 0)).Uid);
            await AddKey(vaults[0]);                                                // its first key, held by the four signers, retired
            await BeginRecording();
            ValidatorExitAt(Tip + 2, Signers[2]);                                   // two of the four signers leave: 2 of 4 count, 3 sign
            ValidatorExitAt(Tip + 3, Signers[3]);
            while (Tip < 305) await Apply(Tip + 1);
            var recorded = RecordedBlocks!;
            RecordedBlocks = null;

            Assert.Equal(7, AllKeys().Count);                                       // the count begun at 200 goes through them in 200 to 202
            var retired = BtcAttestStore.ScriptRowsForVault(vaults[0]).Single(k => k.RetiredAtVfxHeight > 0);
            Assert.Equal(200 + AllKeys().FindIndex(k => k.ScriptHex == retired.ScriptHex) / rows, retired.StrandedSinceVfxHeight);
            foreach (var uid in vaults.Skip(1))
            {
                var key = BtcAttestStore.ScriptRowForVault(uid)!;
                Assert.Equal((2, 200 + AllKeys().FindIndex(k => k.ScriptHex == key.ScriptHex) / rows), (key.HealthyHolders, key.RekeyDueSinceVfxHeight));
            }
            Assert.True(AllKeys().Select(k => k.RekeyDueSinceVfxHeight + k.StrandedSinceVfxHeight).Distinct().Count() > 1); // not all in one block

            // Applied again from the state before (as a rebuild), and by a node that knows little: snapshots restored and blocks applied again.
            var (_, _, again) = await ApplyAgain(recorded, RecordedTipBefore, () => Task.FromResult(""), null);
            Assert.Null(FirstDifference(recorded, RecordedStates, again));
            var (afterEach, steps, knowingLittle) = await ApplyAgain(recorded, RecordedTipBefore, () => Task.FromResult(""), new Random(5));
            Assert.DoesNotContain(afterEach, s => s.StartsWith("applied again after the restore"));
            Assert.Null(FirstDifference(recorded, RecordedStates, knowingLittle));
            Assert.Contains(steps, s => s.Contains("back to"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AChainWithFewerKeysThanABlockCounts_FallsDueInTheCheckBlock_AsBelowTheHeight(bool fromTheHeight)
        {
            await Start();
            using var settings = new SliceSettings(null, fromTheHeight ? 1 : long.MaxValue);
            var vaults = new List<string>();
            for (var i = 0; i < 3; i++) vaults.Add((await CreateVault(Tip + 1, keyHolders: Signers, isS3C: i == 0)).Uid);
            ValidatorExitAt(Tip + 2, Signers[3]);
            while (Tip < 301) await Apply(Tip + 1);
            Assert.All(vaults, uid => Assert.Equal((3, 200L), (BtcAttestStore.ScriptRowForVault(uid)!.HealthyHolders, BtcAttestStore.ScriptRowForVault(uid)!.RekeyDueSinceVfxHeight)));
            var pass = BtcAttestStore.GetMeta()!.Health;
            if (fromTheHeight) Assert.Equal((0L, 300L), (pass!.Since, pass.At));
            else Assert.Null(pass);
        }

        [Fact]
        public async Task TheCountsPlace_IsCommitted_AndAMetaBelowTheHeightIsStoredAsBefore()
        {
            await Start();
            using var settings = new SliceSettings(2, fromHeight: 250);
            for (var i = 0; i < 5; i++) await CreateVault(Tip + 1, keyHolders: Signers);
            while (Tip < 200) await Apply(Tip + 1);
            LiteDB.BsonDocument Meta() => BtcAttestStore.Db.GetCollection(BtcAttestStore.Meta).FindById(AttestationMetaRow.TheId);
            Assert.False(Meta().ContainsKey("Health"));                             // the count at 200 is below the height
            while (Tip < 301) await Apply(Tip + 1);                                 // a count begun at 300, two keys a block
            var stored = Meta();
            Assert.Equal(300, stored["Health"]["Since"].AsInt64);
            Assert.Equal(AllKeys()[3].ScriptHex, stored["Health"]["After"].AsString);
            var commitment = CheckpointCommitment.Compute(Tip, "").Commitment;
            stored["Health"]["After"] = AllKeys()[1].ScriptHex;
            BtcAttestStore.Db.GetCollection(BtcAttestStore.Meta).Update(stored);
            Assert.NotEqual(commitment, CheckpointCommitment.Compute(Tip, "").Commitment);
        }

        [Fact]
        public async Task WhetherAKeyCanSign_IsJudgedOnTheCountOfItsOwnBlock_BeforeAndAfterThatBlocksStart()
        {
            await Start();
            const int rows = 2;
            using var settings = new SliceSettings(rows);
            var vaults = new List<string>();
            for (var i = 0; i < 6; i++) vaults.Add((await CreateVault(Tip + 1, keyHolders: Signers)).Uid);
            ValidatorExitAt(Tip + 2, Signers[2]);                                   // two of four left: the keys cannot sign once counted
            ValidatorExitAt(Tip + 3, Signers[3]);
            while (Tip < 199) await Apply(Tip + 1);
            var order = AllKeys().Select(k => k.SmartContractUID).ToList();
            for (var h = 200L; h < 203; h++)                                        // the first count that sees them gone
            {
                var countedHere = order.Skip((int)(h - 200) * rows).Take(rows).ToHashSet();
                var countedBefore = order.Take((int)(h - 200) * rows).ToHashSet();
                foreach (var uid in vaults)
                    Assert.Equal(countedHere.Contains(uid) || countedBefore.Contains(uid), BtcVaultKeys.CannotSignRefusal(uid, h) != null);
                await Apply(h);
                // After its start the block judges on what its start stored: the same.
                foreach (var uid in vaults)
                    Assert.Equal(countedHere.Contains(uid) || countedBefore.Contains(uid), BtcVaultKeys.CannotSignRefusal(uid, h) != null);
            }
        }
    }
}
