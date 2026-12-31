using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Whether a validator that left is still held for its key shares (BtcVaultKeys.ListedThrough) while a block saves keys: the answer is
    /// the one the rows give, and the block's own keys do not have the index brought up to date for each validator that comes back.
    /// </summary>
    public partial class BtcVaultKeysHolderIndexTests
    {
        /// <summary>Read from the rows as they are, block by block.</summary>
        private static bool ListedInEachBlock(string address, long from, long through, LiteDatabase db)
        {
            var spans = db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindAll().Where(k => BtcVaultKeys.Holders(k).Contains(address))
                .Select(k => (First: k.CreatedAtVfxHeight + 1, Last: k.RetiredAtVfxHeight == 0 ? long.MaxValue : k.RetiredAtVfxHeight)).ToList();
            for (var block = from; block <= through; block++)
                if (!spans.Any(s => s.First <= block && block <= s.Last)) return false;
            return true;
        }

        private static List<string> SomeNames(Random random) => Enumerable.Range(0, random.Next(1, 5)).Select(_ => "h" + random.Next(9)).ToList();

        /// <summary>
        /// Blocks of what blocks do to keys: a vault's first key, a key replaced, one made on another branch recorded beside it, and a new
        /// count of a key's holders. None changes an answer for its own block, and after the first question none has another index made.
        /// </summary>
        [Theory]
        [InlineData("en-US/IgnoreCase", false)]
        [InlineData("en-US/IgnoreCase", true)]
        [InlineData("da-DK/IgnoreCase", false)]
        [InlineData("da-DK/IgnoreCase", true)]
        public void TheKeysABlockSaves_ChangeNoAnswerForThatBlock(string order, bool someWithoutHolders)
        {
            using var db = DbContext.OpenAttestation(new LiteEngine(new EngineSettings { Filename = Path.Combine(_tempRoot, "blocks.db"), Collation = new Collation(order) }), DbContext.DB_BtcAttest.Mapper);
            var random = new Random(1293);
            var used = new HashSet<string>();
            string Unused() { string s; do s = string.Concat(Enumerable.Range(0, 5).Select(_ => "09abcdef"[random.Next(8)])); while (!used.Add(s)); return s; }
            var names = Enumerable.Range(0, 9).Select(i => "h" + i).Append("nobody").ToList();
            var (current, listed, notListed) = (new List<VaultDepositScriptRow>(), 0, 0);
            for (var height = 10L; height < 90; height++)
            {
                Dictionary<(string, long), bool> Answers() => names.SelectMany(n => new[] { 11, height - 20, height - 3, height }.Where(f => f <= height).Distinct().Select(f => (n, f)))
                    .ToDictionary(q => q, q => BtcVaultKeys.ListedThrough(q.n, q.f, height, db));
                var parent = Answers();
                foreach (var ((name, from), answer) in parent)
                {
                    Assert.Equal(ListedInEachBlock(name, from, height, db), answer);
                    if (answer) listed++; else notListed++;
                }
                var made = BtcVaultKeys.KeyHolderIndex.MadeForTests;
                for (var saves = random.Next(1, 6); saves > 0; saves--)
                {
                    var what = random.Next(4);
                    if (what == 0 || current.Count == 0)
                    {
                        var first = Key(Unused(), "v" + current.Count, height);
                        first.Holders = someWithoutHolders && random.Next(4) == 0 ? new List<string>() : SomeNames(random);
                        BtcAttestStore.SaveScript(first, db);
                        current.Add(first);
                    }
                    else
                    {
                        var at = random.Next(current.Count);
                        var key = db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).FindById(current[at].ScriptHex);
                        if (what == 3) (key.HealthyHolders, key.RekeyDueSinceVfxHeight) = (random.Next(5), height);
                        else
                        {
                            var next = Key(Unused(), key.SmartContractUID, height, retiredAt: what == 1 ? 0 : height);
                            (next.Holders, next.Generation) = (SomeNames(random), key.Generation + 1);
                            if (what == 1) (key.RetiredAtVfxHeight, current[at]) = (height, next);
                            else next.SiblingOfScriptHex = key.ScriptHex;
                            BtcAttestStore.SaveScript(next, db);
                        }
                        BtcAttestStore.SaveScript(key, db);
                    }
                    Assert.Equal(parent, Answers());
                }
                Assert.Equal(made, BtcVaultKeys.KeyHolderIndex.MadeForTests);
            }
            Assert.True(listed > 200 && notListed > 200, $"{listed} listed, {notListed} not");
        }

        /// <summary>Any other change of the keys, for blocks long past or yet to come, is in the next answer.</summary>
        [Theory]
        [InlineData("en-US/IgnoreCase", false)]
        [InlineData("en-US/IgnoreCase", true)]
        [InlineData("da-DK/IgnoreCase", true)]
        public void AKeySavedForOtherBlocks_IsInTheNextAnswer(string order, bool someWithoutHolders)
        {
            using var db = DbContext.OpenAttestation(new LiteEngine(new EngineSettings { Filename = Path.Combine(_tempRoot, "any.db"), Collation = new Collation(order) }), DbContext.DB_BtcAttest.Mapper);
            var (random, scripts) = (new Random(12930), db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts));
            var kept = 0;
            for (var round = 0; round < 400; round++)
            {
                for (var n = random.Next(1, 4); n > 0; n--)
                {
                    var script = "k" + random.Next(24);
                    var key = scripts.FindById(script) ?? Key(script, "v" + random.Next(12), createdAt: random.Next(5, 40));
                    if (key.Holders == null || random.Next(6) == 0) key.Holders = someWithoutHolders && random.Next(10) == 0 ? new List<string>() : SomeNames(random);
                    if (random.Next(8) == 0) key.SmartContractUID = "v" + random.Next(12);
                    if (random.Next(8) == 0) key.CreatedAtVfxHeight = random.Next(5, 40);
                    key.RetiredAtVfxHeight = random.Next(3) == 0 ? key.CreatedAtVfxHeight + random.Next(0, 30) : 0;
                    if (random.Next(20) == 0) scripts.Upsert(key);
                    else BtcAttestStore.SaveScript(key, db);
                }
                if (random.Next(20) == 0 && scripts.FindAll().FirstOrDefault() is { } gone) scripts.Delete(gone.ScriptHex);
                var made = BtcVaultKeys.KeyHolderIndex.MadeForTests;
                for (var asked = 0; asked < 6; asked++)
                {
                    var (name, from) = ("h" + random.Next(9), random.Next(5, 45));
                    var through = from + random.Next(0, 25);
                    Assert.Equal(ListedInEachBlock(name, from, through, db), BtcVaultKeys.ListedThrough(name, from, through, db));
                }
                if (made == BtcVaultKeys.KeyHolderIndex.MadeForTests) kept++;
                Assert.True(BtcVaultKeys.ListedThrough("nobody", 20, 19, db)); // no block asked for
            }
            Assert.InRange(kept, 10, 390); // both: the index of before used on, and brought up to date
        }

        /// <summary>A block of re-keys and validators that come back, one of each in turn: one index at most, and each saved key read once for it.</summary>
        [Fact]
        public void ValidatorsThatComeBackBetweenReKeys_HaveNoIndexMadeForEach()
        {
            var prior = (Globals.ValidatorBondHeight, Globals.KeyShareHoldHeight);
            try
            {
                Globals.ValidatorBondHeight = Globals.KeyShareHoldHeight = 1;
                const long exit = 100;
                var height = exit + ValidatorBond.LeastWaitAfter(exit) + 1;
                using var counts = WithTheIndexBuilt();
                var bonds = BtcAttestStore.Db.GetCollection<ValidatorBondRow>(ValidatorBond.Collection);
                var made = BtcVaultKeys.KeyHolderIndex.MadeForTests;
                const int pairs = 20;
                for (var i = 1; i <= pairs; i++)
                {
                    // holder i's key is replaced in this very block, in which it is still current: held. Nobody lists the other.
                    foreach (var name in new[] { "holder" + i, "back" + i }) bonds.Insert(new ValidatorBondRow { Address = name, BondedAtHeight = 20, ExitHeight = exit });
                    Save(Key(i.ToString("x4"), "v" + i, 10, height, "holder" + i));
                    Save(Key("ff" + i.ToString("x4"), "v" + i, height, 0, "back" + i));
                    foreach (var name in new[] { "holder" + i, "back" + i })
                        ValidatorBond.OnTransactionApplied(new Transaction { TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = name }, height);
                }
                for (var i = 1; i <= pairs; i++)
                {
                    Assert.Equal((height, 0L), (ValidatorBond.Row("back" + i)!.BondedAtHeight, ValidatorBond.Row("back" + i)!.ExitHeight));
                    Assert.Equal(20, ValidatorBond.Row("holder" + i)!.BondedAtHeight);
                }
                Assert.Equal(made, BtcVaultKeys.KeyHolderIndex.MadeForTests);
                Assert.Equal(pairs + 2 * pairs, counts.Documents(BtcAttestStore.Scripts)); // the rows the saves replaced, and the keys saved
                Assert.False(ValidatorBond.Holds(new ValidatorBondRow { Address = "holder1", BondedAtHeight = 20, ExitHeight = exit }, height + 1)); // the block after
                Assert.True(ValidatorBond.Holds(new ValidatorBondRow { Address = "back1", BondedAtHeight = 20, ExitHeight = height - ValidatorBond.LeastWaitAfter(exit) + 1 }, height + 1));
                Assert.Equal(made + 1, BtcVaultKeys.KeyHolderIndex.MadeForTests);
            }
            finally { (Globals.ValidatorBondHeight, Globals.KeyShareHoldHeight) = prior; }
        }
    }
}
