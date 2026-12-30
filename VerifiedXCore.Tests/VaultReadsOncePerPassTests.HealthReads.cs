using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The keys' health count takes a key's vault class from the key's row, which keeps it from Globals.KeyClassRecordedHeight. For a key
    /// recorded before, it reads the vault only when the class can change what the key counts: for a holder that counts otherwise by it (one
    /// that has exited while the bonds apply and its bond still holds, or one the seats heard from that is not active). Otherwise no vault is
    /// read, on a running node and on one just started, whose vaults' code would each be run again. Which keys fall due, and in which
    /// blocks, is what reading every vault gave.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>Forgets what this node keeps of vaults, as a start does.</summary>
        private static void ForgetVaultsAsAStartDoes()
        {
            foreach (var kept in new[] { typeof(VBTCChainView), typeof(VBTCService) }.SelectMany(t => t.GetFields(BindingFlags.NonPublic | BindingFlags.Static))
                         .Where(f => f.FieldType.Name.StartsWith("ConcurrentDictionary") || f.FieldType.Name.StartsWith("TwoGenerationCache")))
                kept.FieldType.GetMethod("Clear")!.Invoke(kept.GetValue(null), null);
        }

        private static List<VaultDepositScriptRow> AllKeysNow() => BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll().ToList();

        /// <summary>What the count stored on every key, as text, in one order.</summary>
        private static string KeyHealth() => string.Join("\n", BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll()
            .OrderBy(k => k.ScriptHex, StringComparer.Ordinal)
            .Select(k => $"{k.ScriptHex} {k.HealthyHolders} {k.HealthCheckedAtVfxHeight} {k.RekeyDueSinceVfxHeight} {k.RekeyDueSinceTimestamp} {k.StrandedSinceVfxHeight} {string.Join(",", k.EligibleWhenDue ?? new List<string>())}"));

        /// <summary>A check at <paramref name="height"/>: the vaults it read, and the vaults whose code it ran.</summary>
        private static (long Reads, int CodeRuns) CheckCounting(long height, bool justStarted = false, bool everyVault = false)
        {
            if (justStarted) ForgetVaultsAsAStartDoes();
            var runs = 0;
            var prior = (VBTCChainView.ShorteningForTests, BtcVaultKeys.ReadEveryVaultForTests);
            VBTCChainView.ShorteningForTests = () => Interlocked.Increment(ref runs);
            BtcVaultKeys.ReadEveryVaultForTests = everyVault;
            try
            {
                var before = BtcVaultKeys.HealthVaultReadsForTests;
                BtcVaultKeys.CheckHealth(height, null, 1_760_000_000 + height);
                return (BtcVaultKeys.HealthVaultReadsForTests - before, runs);
            }
            finally { (VBTCChainView.ShorteningForTests, BtcVaultKeys.ReadEveryVaultForTests) = prior; }
        }

        [Fact]
        public async Task AHealthCount_ReadsTheVaultOfAKeyRecordedBeforeTheHeight_OnlyForAHolderThatCountsOtherwiseByItsClass()
        {
            await Start();
            var listing = new List<string>();
            for (var i = 0; i < 6; i++) listing.Add((await CreateVault(Tip + 1, keyHolders: Signers, isS3C: i % 2 == 0)).Uid);
            var notListing = (await CreateVault(Tip + 1, keyHolders: Signers.Skip(1), isS3C: true)).Uid;
            var leaver = Signers[0];
            var prior = (Globals.CeremonyLivenessHeight, Globals.RetiredKeyHealthHeight, Globals.ValidatorBondHeight);
            try
            {
                Globals.CeremonyLivenessHeight = Globals.RetiredKeyHealthHeight = 1;
                var h = Tip + 1;

                // Every holder an active validator: the class changes nothing, and no vault is read, nor its code run after a start.
                Assert.Equal((0L, 0), CheckCounting(h));
                Assert.Equal((0L, 0), CheckCounting(h + 1));
                Assert.Equal((0L, 0), CheckCounting(h + 2, justStarted: true));
                var counted = KeyHealth();
                // Reading every vault, as the count did, gives the same: nothing more is written.
                Assert.Equal(7L, CheckCounting(h + 3, everyVault: true).Reads);
                Assert.Equal(counted, KeyHealth());
                Assert.All(listing.Append(notListing), uid => Assert.Equal(BtcVaultKeys.Holders(BtcAttestStore.ScriptRowForVault(uid)!).Count, BtcAttestStore.ScriptRowForVault(uid)!.HealthyHolders));

                // One holder exits while its bond still holds: it counts for an S3C key and not for a public one, so each vault whose key
                // lists it is read, once; the other is not.
                Globals.ValidatorBondHeight = 1;
                var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                foreach (var v in Signers)
                    bonds.Upsert(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = v == leaver ? h : 0 });
                Assert.Equal((6L, 0), CheckCounting(h + 4));
                var afterExit = KeyHealth();
                for (var i = 0; i < listing.Count; i++)
                {
                    var key = BtcAttestStore.ScriptRowForVault(listing[i])!;
                    Assert.Equal(i % 2 == 0 ? 4 : 3, key.HealthyHolders);
                }
                Assert.Equal(3, BtcAttestStore.ScriptRowForVault(notListing)!.HealthyHolders);
                Assert.Equal(7L, CheckCounting(h + 5, everyVault: true).Reads);
                Assert.Equal(afterExit, KeyHealth());

                // Just started: only those six are read again, and only their code is run.
                Assert.Equal((6L, 6), CheckCounting(h + 6, justStarted: true));
                Assert.Equal(afterExit, KeyHealth());
                Assert.All(BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll(), k => Assert.Null(k.S3C));
            }
            finally { (Globals.CeremonyLivenessHeight, Globals.RetiredKeyHealthHeight, Globals.ValidatorBondHeight) = prior; }
        }

        [Fact]
        public async Task AKeyRecordedFromTheHeight_KeepsItsVaultsClass_AndItsCountReadsNoVault_ThoughAHolderCountsOtherwiseByIt()
        {
            await Start();
            while (Tip < H1 + 16) await Apply(Tip + 1);
            PoolAnnouncesItself();                                                  // the validators an owner's move names
            var prior = (Globals.CeremonyLivenessHeight, Globals.RetiredKeyHealthHeight, Globals.ValidatorBondHeight, Globals.KeyClassRecordedHeight);
            try
            {
                Globals.CeremonyLivenessHeight = Globals.RetiredKeyHealthHeight = 1;
                var before = (await CreateVault(Tip + 1, keyHolders: Signers, isS3C: true)).Uid;  // the block below the height
                Globals.KeyClassRecordedHeight = Tip + 1;
                var vaults = new List<string>();
                for (var i = 0; i < 4; i++) vaults.Add((await CreateVault(Tip + 1, keyHolders: Signers, isS3C: i % 2 == 0)).Uid);
                await AddKey(vaults[0]);                                            // an owner's move: its new key, and the replaced one
                Assert.Null(BtcAttestStore.ScriptRowForVault(before)!.S3C);
                for (var i = 0; i < vaults.Count; i++)
                    Assert.All(BtcAttestStore.ScriptRowsForVault(vaults[i]), k => Assert.Equal(i % 2 == 0, k.S3C));
                Assert.Equal(2, BtcAttestStore.ScriptRowsForVault(vaults[0]).Count);

                // A holder exits while its bond holds: it counts for an S3C key alone. Only the vault recorded before the height is read.
                Globals.ValidatorBondHeight = 1;
                var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                var h = Tip + 1;
                foreach (var v in Signers.Concat(_pool))
                    bonds.Upsert(new ValidatorBondRow { Address = v.Address, BondedAtHeight = 1, FundedSinceHeight = 1, ExitHeight = v == Signers[0] ? h : 0 });
                Assert.Equal((1L, 0), CheckCounting(h));
                Assert.Equal((1L, 1), CheckCounting(h + 1, justStarted: true));
                var counted = KeyHealth();
                for (var i = 1; i < vaults.Count; i++)
                    Assert.Equal(i % 2 == 0 ? 4 : 3, BtcAttestStore.ScriptRowForVault(vaults[i])!.HealthyHolders);
                Assert.Equal(4, BtcAttestStore.ScriptRowsForVault(vaults[0]).Single(k => k.RetiredAtVfxHeight > 0).HealthyHolders);

                // Reading every vault for its class, whatever the rows keep, writes nothing more.
                Assert.Equal(5L, CheckCounting(h + 2, everyVault: true).Reads);
                Assert.Equal(counted, KeyHealth());
            }
            finally { (Globals.CeremonyLivenessHeight, Globals.RetiredKeyHealthHeight, Globals.ValidatorBondHeight, Globals.KeyClassRecordedHeight) = prior; }
        }

        [Fact]
        public async Task AKeyRowBelowTheHeight_IsStoredAndCommittedAsBefore_AndOneFromItDiffersByTheClassAlone()
        {
            await Start();
            var prior = Globals.KeyClassRecordedHeight;
            try
            {
                var below = BtcAttestStore.ScriptRowForVault((await CreateVault(Tip + 1, keyHolders: Signers, isS3C: false)).Uid)!.ScriptHex;
                Globals.KeyClassRecordedHeight = Tip + 1;
                var from = BtcAttestStore.ScriptRowForVault((await CreateVault(Tip + 1, keyHolders: Signers, isS3C: false)).Uid)!.ScriptHex;
                BtcVaultKeys.CheckHealth(Tip + 1);                                  // both saved again
                foreach (var row in BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll().ToList())
                    BtcAttestStore.SaveScript(row);
                LiteDB.BsonDocument BsonOf(string script) => BtcAttestStore.Db.GetCollection(BtcAttestStore.Scripts).FindById(script);

                Assert.False(BsonOf(below).ContainsKey("S3C"));
                Assert.DoesNotContain("S3C", CheckpointCommitment.CanonicalRow(BsonOf(below)));
                // A public vault's false is stored and committed: a row without the field is one recorded below the height.
                Assert.False(BsonOf(from)["S3C"].AsBoolean);
                var stored = BsonOf(from);
                var commitment = CheckpointCommitment.Compute(Tip, "").Commitment;
                var asCommitted = CheckpointCommitment.CanonicalRow(stored);
                stored.Remove("S3C");
                Assert.Equal(asCommitted.Replace("\"S3C\":false,", ""), CheckpointCommitment.CanonicalRow(stored));
                BtcAttestStore.Db.GetCollection(BtcAttestStore.Scripts).Update(stored);
                Assert.NotEqual(commitment, CheckpointCommitment.Compute(Tip, "").Commitment);
            }
            finally { Globals.KeyClassRecordedHeight = prior; }
        }

        /// <summary>A validator's exit, in the stored block at <paramref name="height"/> that the registry reads (as the fixture's registrations are).</summary>
        private static void ValidatorExitAt(long height, V who)
        {
            BlockchainData.GetBlocks().Insert(new Block
            {
                Height = height, Hash = $"exit{height}-{Guid.NewGuid():N}",
                Transactions = new List<VfxTx>
                {
                    new()
                    {
                        TransactionType = TransactionType.VBTC_V2_VALIDATOR_EXIT, FromAddress = who.Address, ToAddress = who.Address, Hash = "exit-" + who.Address,
                        Data = JsonConvert.SerializeObject(new { ValidatorAddress = who.Address }),
                    },
                },
            });
            VBTCValidatorRegistry.InvalidateCache();
        }

        [Fact]
        public async Task TheSameKeysFallDueInTheSameBlocks_WhetherACountReadsEveryVaultOrOnlyThoseItNeeds()
        {
            await Start();
            var history = await VaultOfKeys(2);                                     // a vault with a replaced key
            var vaults = new List<string> { history.Uid };
            for (var i = 0; i < 4; i++) vaults.Add((await CreateVault(Tip + 1, keyHolders: Signers, isS3C: i % 2 == 0)).Uid);
            var moved = vaults[1];                                                  // S3C, its owner moves it below
            var prior = (Globals.CeremonyLivenessHeight, Globals.RetiredKeyHealthHeight, Globals.RekeyDueTimeHeight, Globals.RekeyDueTimeBackfillHeight, Globals.ValidatorBondHeight, Globals.KeyClassRecordedHeight);
            var priorEvery = BtcVaultKeys.ReadEveryVaultForTests;
            try
            {
                Globals.CeremonyLivenessHeight = Globals.RetiredKeyHealthHeight = 1;
                Globals.RekeyDueTimeHeight = 350;                                   // keys due at 200 and 300 keep no time ...
                Globals.RekeyDueTimeBackfillHeight = 450;                           // ... and take one at 450, a check block of its own
                Globals.ValidatorBondHeight = 400;                                  // the bonds start: an exit can then count for an S3C key alone
                Globals.KeyClassRecordedHeight = 300;                               // keys recorded from here keep their vault's class
                BtcVaultKeys.ReadEveryVaultForTests = true;                         // the recording reads every vault, as the count did
                await BeginRecording();
                var readsBefore = BtcVaultKeys.HealthVaultReadsForTests;
                ValidatorExitAt(251, Signers[3]);                                    // a holder of the four signers' keys leaves (read from 252 on)
                while (Tip < 320) await Apply(Tip + 1);
                await AddKey(moved);                                                // the owner's move and its new key
                var keptS3C = (await CreateVault(Tip + 1, keyHolders: Signers, isS3C: true)).Uid;   // keys that keep their class and list
                var keptPublic = (await CreateVault(Tip + 1, keyHolders: Signers)).Uid;             // the holder that exits with its bond held
                while (Tip < 520) await Apply(Tip + 1);
                OutsideABlock(() =>                                                 // a holder exits while its bond still holds
                {
                    var bonds = DbContext.DB_BtcAttest.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                    var bond = bonds.FindById(Signers[0].Address);
                    bond.ExitHeight = 520;
                    bonds.Upsert(bond);
                });
                while (Tip < 701) await Apply(Tip + 1);                             // past the epoch's first block (H1 + 600)
                var everyVaultReads = BtcVaultKeys.HealthVaultReadsForTests - readsBefore;
                var recorded = RecordedBlocks!;
                RecordedBlocks = null;

                var keys = BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll().ToList();
                Assert.Contains(keys, k => k.RekeyDueSinceVfxHeight == 300 && k.RekeyDueSinceTimestamp > 0); // due before the time was kept: backfilled
                Assert.Contains(keys, k => k.RetiredAtVfxHeight > 0 && k.HealthCheckedAtVfxHeight > 0);
                Assert.True(BtcAttestStore.ScriptRowsForVault(moved).Count == 2);
                Assert.True(BtcAttestStore.ScriptRowForVault(moved)!.S3C == true);
                // From 300 a count that read a key's vault for its class (here every vault, as reading every vault did) kept it on the row.
                Assert.All(keys.Where(k => k.CreatedAtVfxHeight < 300), k => Assert.Equal(VBTCChainView.GetVault(k.SmartContractUID)!.Feature.IsS3C, k.S3C));
                // Kept classes where they decide the count: the exited holder counts for the S3C key alone.
                Assert.Equal((true, 3), (BtcAttestStore.ScriptRowForVault(keptS3C)!.S3C == true, BtcAttestStore.ScriptRowForVault(keptS3C)!.HealthyHolders));
                Assert.Equal((false, 2), (BtcAttestStore.ScriptRowForVault(keptPublic)!.S3C == true, BtcAttestStore.ScriptRowForVault(keptPublic)!.HealthyHolders));
                // The exited holder counts for the S3C key the four signers hold, not for the public ones.
                Assert.Equal(3, BtcAttestStore.ScriptRowForVault(vaults[3])!.HealthyHolders);
                Assert.Equal(2, BtcAttestStore.ScriptRowForVault(vaults[2])!.HealthyHolders);

                BtcVaultKeys.ReadEveryVaultForTests = false;
                readsBefore = BtcVaultKeys.HealthVaultReadsForTests;
                var (_, _, states) = await ApplyAgain(recorded, RecordedTipBefore, () => Task.FromResult(""), null);
                // The same counts, due and stranded marks after every block. A row's kept class, and the write that keeps it, come in the
                // block whose count first reads that vault's class, which reading every vault does sooner: those two are set apart.
                static List<string> ButTheKeptClass(List<string> all) => all.Select(state => string.Join("\n", state.Split('\n').Select(line => line.StartsWith(BtcAttestStore.Scripts + " ")
                    ? System.Text.RegularExpressions.Regex.Replace(line, "\"(S3C|LastModifiedHeight)\":[^,}]*,?", "") : line))).ToList();
                Assert.Null(FirstDifference(recorded, ButTheKeptClass(RecordedStates), ButTheKeptClass(states)));
                Assert.All(AllKeysNow().Where(k => k.CreatedAtVfxHeight < 300 && k.RetiredAtVfxHeight == 0 && k.Holders!.Contains(Signers[0].Address)),
                    k => Assert.Equal(VBTCChainView.GetVault(k.SmartContractUID)!.Feature.IsS3C, k.S3C));
                // Every vault at each check, against: at the first check after the bonded exit (600), the four vaults with a key recorded
                // before 300 that lists the exited holder, read once for their class and keeping it. None at 700, nor those recorded since.
                Assert.Equal(35L + 10L, everyVaultReads);                        // and the two vaults made at 323, at the five checks after
                Assert.Equal(4L, BtcVaultKeys.HealthVaultReadsForTests - readsBefore);
            }
            finally
            {
                RecordedBlocks = null;
                BtcVaultKeys.ReadEveryVaultForTests = priorEvery;
                (Globals.CeremonyLivenessHeight, Globals.RetiredKeyHealthHeight, Globals.RekeyDueTimeHeight, Globals.RekeyDueTimeBackfillHeight, Globals.ValidatorBondHeight, Globals.KeyClassRecordedHeight) = prior;
            }
        }
    }
}
