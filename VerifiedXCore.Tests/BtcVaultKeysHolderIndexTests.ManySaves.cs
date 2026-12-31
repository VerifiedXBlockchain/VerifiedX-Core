using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The index of the vault keys after more saves than are kept beside it, and asked while keys are being saved: no save, however many there
    /// are and whenever one comes, has every key row read again.
    /// </summary>
    public partial class BtcVaultKeysHolderIndexTests
    {
        private sealed class FewApart : IDisposable
        {
            private readonly int _prior = BtcVaultKeys.KeyHolderIndex.MostSavedApart;
            public FewApart(int most) => BtcVaultKeys.KeyHolderIndex.MostSavedApart = most;
            public void Dispose() => BtcVaultKeys.KeyHolderIndex.MostSavedApart = _prior;
        }

        /// <summary>A new count of its holders, as the check of the keys' holders saves, for every key several times over.</summary>
        [Fact]
        public void ANewCountOfTheirHolders_LeavesTheIndexRight_HoweverManyKeysAreSaved()
        {
            using var few = new FewApart(2);
            using var counts = WithTheIndexBuilt();
            var made = BtcVaultKeys.KeyHolderIndex.MadeForTests;
            for (var count = 1; count <= 3; count++)
            {
                for (var i = 1; i <= OtherKeys; i++)
                {
                    var key = Key(i.ToString("x4"), "v" + i, 10, 0, "holder" + i);
                    (key.HealthyHolders, key.HealthCheckedAtVfxHeight) = (count, 100 * count);
                    Save(key);
                }
                if (count == 2) continue; // two counts between questions
                Assert.Null(LedgerIntegrityRules.CreatedUidWasNeverWatched("feed:1"));
                Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("holder7", 11, 60));
            }
            Assert.Equal(0, counts.AllScriptReads);
            Assert.Equal(3 * OtherKeys + 2, counts.Documents(BtcAttestStore.Scripts)); // the rows the saves replaced, and each creation's own look for its name
            Assert.Equal(made, BtcVaultKeys.KeyHolderIndex.MadeForTests);
            AssertAsBuiltWhole(BtcAttestStore.Db);
        }

        /// <summary>Many keys with the same holders, each read from its row and saved again: a name is kept once for all of them, and none when they are taken over.</summary>
        [Fact]
        public void KeysSavedAgain_ShareTheNamesOfTheirHolders()
        {
            const int keys = 1_000;
            var holders = Enumerable.Range(0, 100).Select(i => "holder" + i.ToString("d3")).ToArray();
            var db = BtcAttestStore.Db;
            var scripts = Enumerable.Range(1, keys).Select(i => i.ToString("x4")).ToList();
            db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).InsertBulk(scripts.Select((s, i) => Key(s, "v" + i, 10, 0, holders)));
            BtcVaultKeys.KeyHolderIndex.Of(db);
            for (var round = 0; round < 2; round++)
            {
                foreach (var script in scripts)
                {
                    var key = BtcAttestStore.ScriptRow(script)!;
                    key.RekeyDueSinceVfxHeight = 50 + round;
                    BtcAttestStore.SaveScript(key);
                }
                var (noted, names) = BtcVaultKeys.KeyHolderIndex.NotedForTests(db);
                Assert.Equal((keys, holders.Length), (noted.Count, names));
                Assert.All(noted, key => Assert.Equal(holders, key));
                Assert.Equal(holders.Length, noted.SelectMany(key => key!).Distinct(ReferenceEqualityComparer.Instance).Count());
                BtcVaultKeys.KeyHolderIndex.Of(db);
                (noted, names) = BtcVaultKeys.KeyHolderIndex.NotedForTests(db);
                Assert.Equal((0, 0), (noted.Count, names));
            }
            AssertAsBuiltWhole(db);
        }

        /// <summary>Keys that all differ from the index afterwards: it is brought up to date with a part of them as they are saved.</summary>
        [Theory]
        [InlineData(2)]
        [InlineData(4_096)]
        public void KeysThatChange_AreTakenOver_HoweverManyAreSaved(int apart)
        {
            using var few = new FewApart(apart);
            using var counts = WithTheIndexBuilt();
            var made = BtcVaultKeys.KeyHolderIndex.MadeForTests;
            for (var i = 1; i <= OtherKeys; i++)
            {
                Save(Key(i.ToString("x4"), "v" + i, 10, 40, "holder" + i));
                Save(Key("a" + i.ToString("x4"), "v" + i, 40, 0, "next" + i % 5));
            }
            var whileSaving = BtcVaultKeys.KeyHolderIndex.MadeForTests - made;
            if (apart == 2) Assert.InRange(whileSaving, 2, 10); // a quarter of the keys each time
            else Assert.Equal(0, whileSaving);
            Assert.Equal(41, BtcVaultKeys.FirstBlockNotListing("holder9", 11, 60));
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("next3", 41, 60));
            Assert.Equal(0, counts.AllScriptReads);
            Assert.Equal(OtherKeys, counts.Documents(BtcAttestStore.Scripts));
            AssertAsBuiltWhole(BtcAttestStore.Db);
        }

        /// <summary>The saves go on when the index can't be brought up to date by one of them, and the next question reads every key once.</summary>
        [Fact]
        public void AnIndexThatCannotTakeTheKeysOver_FailsNoSave_AndIsReadAnew()
        {
            using var few = new FewApart(2);
            using var counts = WithTheIndexBuilt();
            var tried = 0;
            try
            {
                BtcVaultKeys.KeyHolderIndex.TakingOverForTests = () => { tried++; throw new InvalidOperationException("no index"); };
                for (var i = 1; i <= OtherKeys; i++) Save(Key(i.ToString("x4"), "v" + i, 10, 40, "holder" + i));
            }
            finally { BtcVaultKeys.KeyHolderIndex.TakingOverForTests = null; }
            Assert.Equal(1, tried);
            Assert.Equal(0, counts.AllScriptReads);
            Assert.Equal(41, BtcVaultKeys.FirstBlockNotListing("holder9", 11, 60));
            Assert.Equal(41, BtcVaultKeys.FirstBlockNotListing("holder64", 11, 60));
            Assert.Equal(1, counts.AllScriptReads);
            AssertAsBuiltWhole(BtcAttestStore.Db);
        }

        /// <summary>A save that comes to an end while a question waits: the question is answered with it, and reads nothing.</summary>
        [Fact]
        public void AQuestionBesideASave_WaitsForIt_AndReadsNoKey()
        {
            using var counts = WithTheIndexBuilt();
            var (prior, saver) = (StoreRoom.TransactionEndedForTests, Environment.CurrentManagedThreadId);
            Exception? error = null;
            Thread? asker = null;
            try
            {
                StoreRoom.TransactionEndedForTests = () => // the row is stored, and the save not yet noted
                {
                    if (asker != null || Environment.CurrentManagedThreadId != saver) return;
                    asker = new Thread(() => error = Record.Exception(() =>
                    {
                        Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("second", 11, 60));
                        Assert.Equal(11, BtcVaultKeys.FirstBlockNotListing("holder2", 11, 60));
                    })) { IsBackground = true };
                    asker.Start();
                    Assert.True(SpinWait.SpinUntil(() => (asker.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(10)));
                };
                Save(Key("0002", "v2", 10, 0, "second"));
            }
            finally { StoreRoom.TransactionEndedForTests = prior; }
            Assert.True(asker!.Join(TimeSpan.FromSeconds(30)));
            Assert.Null(error);
            Assert.Equal(0, counts.AllScriptReads);
            Assert.Equal(1, counts.Documents(BtcAttestStore.Scripts)); // the row the save replaced
            AssertAsBuiltWhole(BtcAttestStore.Db);
        }

        /// <summary>Keys saved while every row is read for the first index: they are taken over at the end, and the index is kept.</summary>
        [Fact]
        public void KeysSavedWhileEveryRowIsRead_AreInTheIndexKept()
        {
            for (var i = 1; i <= OtherKeys; i++) Save(Key(i.ToString("x4"), "v" + i, 10, 0, "holder" + i));
            using var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            var prior = StoreRoom.OpenForTests;
            var saved = false;
            try
            {
                StoreRoom.OpenForTests = name =>
                {
                    if (saved || name != BtcAttestStore.Scripts) return;
                    saved = true;
                    var saver = new Thread(() =>
                    {
                        Save(Key("0002", "v2", 10, 0, "second"));
                        Save(Key("0003", "v3", 10, 30, "holder3"));
                        Save(Key("bb01", "v3", 30, 0, "third"));
                    }) { IsBackground = true };
                    saver.Start();
                    Assert.True(saver.Join(TimeSpan.FromSeconds(30)));
                };
                using (StoreRoom.ForARequest("asker")) Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("second", 11, 60));
            }
            finally { StoreRoom.OpenForTests = prior; }
            Assert.True(saved);
            Assert.Equal(1, counts.AllScriptReads);
            Assert.Equal(11, BtcVaultKeys.FirstBlockNotListing("holder2", 11, 60));
            Assert.Equal(31, BtcVaultKeys.FirstBlockNotListing("holder3", 11, 60));
            Assert.Equal(long.MaxValue, BtcVaultKeys.FirstBlockNotListing("third", 31, 60));
            Assert.Equal(1, counts.AllScriptReads);
            AssertAsBuiltWhole(BtcAttestStore.Db);
        }

        /// <summary>
        /// One thread writes keys as blocks do (saves that change what the index has and saves that don't, several in a transaction, some rolled
        /// back; in half the runs also writes that are no saves, and all keys taken out), two ask. Every answer is that of all the rows at one
        /// moment of the question, and where only saves wrote, no row was read for any.
        /// </summary>
        [Theory]
        [InlineData(1, 1, false)]
        [InlineData(2, 1, true)]
        [InlineData(3, 4_096, false)]
        [InlineData(4, 4_096, true)]
        public void AnswersBesideWrites_AreThoseOfTheRowsAtAMomentOfTheQuestion(int seed, int apart, bool otherWritesToo)
        {
            using var few = new FewApart(apart);
            var random = new Random(seed);
            var names = Enumerable.Range(0, 9).Select(i => "h" + i).ToList();
            var rows = new Dictionary<string, VaultDepositScriptRow>(StringComparer.Ordinal);
            VaultDepositScriptRow Some()
            {
                var script = "k" + random.Next(40).ToString("x2");
                var key = Key(script, "v" + random.Next(12), random.Next(5, 40), 0, Enumerable.Range(0, random.Next(1, 5)).Select(_ => "h" + random.Next(9)).ToArray());
                if (rows.TryGetValue(script, out var was) && random.Next(4) > 0) (key.SmartContractUID, key.CreatedAtVfxHeight, key.Holders) = (was.SmartContractUID, was.CreatedAtVfxHeight, was.Holders);
                key.RetiredAtVfxHeight = random.Next(3) == 0 ? key.CreatedAtVfxHeight + random.Next(0, 30) : 0;
                key.RekeyDueSinceVfxHeight = random.Next(3) == 0 ? 50 : 0;
                return key;
            }
            string Expected()
            {
                long Gap(string name)
                {
                    var at = 11L;
                    foreach (var key in rows.Values.Where(k => k.Holders!.Contains(name)).OrderBy(k => k.CreatedAtVfxHeight))
                    {
                        if (key.RetiredAtVfxHeight > 0 && key.CreatedAtVfxHeight + 1 > key.RetiredAtVfxHeight) continue;
                        if (key.CreatedAtVfxHeight + 1 > at) break;
                        if (key.RetiredAtVfxHeight == 0) return long.MaxValue;
                        if ((at = Math.Max(at, key.RetiredAtVfxHeight + 1)) >= 60) return 60;
                    }
                    return at;
                }
                return string.Join(",", names.Select(Gap));
            }

            for (var i = 0; i < 40; i++)
            {
                var key = Some();
                Save(rows[key.ScriptHex] = key);
            }
            using var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            var (db, scripts) = (BtcAttestStore.Db, BtcAttestStore.Db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts));
            BtcVaultKeys.KeyHolderIndex.Of(db);
            counts.Reset();

            const int steps = 1_500;
            var states = new string[steps + 1];
            states[0] = Expected();
            int begun = 0, ended = 0, asked = 0;
            var wrong = new ConcurrentQueue<string>();
            var askers = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
            {
                try
                {
                    while (Volatile.Read(ref ended) < steps)
                    {
                        var from = Volatile.Read(ref ended);
                        var index = BtcVaultKeys.KeyHolderIndex.Of(db);
                        var answer = string.Join(",", names.Select(n => index.FirstGap(n, 11, 60)));
                        var to = Volatile.Read(ref begun);
                        if (!states[from..(to + 1)].Contains(answer)) wrong.Enqueue($"{from} to {to}: {answer}, not one of {string.Join(" | ", states[from..(to + 1)])}");
                        Interlocked.Increment(ref asked);
                    }
                }
                catch (Exception ex) { wrong.Enqueue(ex.ToString()); }
            }) { IsBackground = true }).ToList();
            askers.ForEach(t => t.Start());
            for (var step = 1; step <= steps; step++)
            {
                var what = random.Next(otherWritesToo ? 24 : 20);
                Action write;
                if (what < 9 && rows.Count > 0)
                {
                    var same = rows.Values.ElementAt(random.Next(rows.Count));
                    write = () => { same.HealthyHolders = random.Next(1, 100_000); BtcAttestStore.SaveScript(same); };
                }
                else if (what < 20)
                {
                    var key = Some();
                    rows[key.ScriptHex] = key;
                    write = () => BtcAttestStore.SaveScript(key);
                }
                else if (what == 20)
                {
                    var key = Some(); // of a block refused
                    write = () => { Assert.True(db.BeginTrans()); BtcAttestStore.SaveScript(key); DbContext.Rollback("BtcVaultKeysHolderIndexTests", "refused"); };
                }
                else if (what == 21)
                {
                    var (one, two) = (Some(), Some());
                    (rows[one.ScriptHex], rows[two.ScriptHex]) = (one, one.ScriptHex == two.ScriptHex ? one : two);
                    write = () => { Assert.True(db.BeginTrans()); if (one.ScriptHex != two.ScriptHex) BtcAttestStore.SaveScript(two); BtcAttestStore.SaveScript(one); db.Commit(); };
                }
                else if (what == 22 || random.Next(8) > 0)
                {
                    var key = Some();
                    rows[key.ScriptHex] = key;
                    write = () => scripts.Upsert(key);
                }
                else
                {
                    rows.Clear();
                    write = () => scripts.DeleteAll();
                }
                states[step] = Expected();
                Volatile.Write(ref begun, step);
                write();
                Volatile.Write(ref ended, step);
            }
            askers.ForEach(t => Assert.True(t.Join(TimeSpan.FromSeconds(60))));
            Assert.True(wrong.IsEmpty, string.Join("\n", wrong.Take(3)));
            Assert.InRange(asked, 100, int.MaxValue);
            Assert.Equal(states[steps], string.Join(",", names.Select(n => BtcVaultKeys.FirstBlockNotListing(n, 11, 60))));
            if (!otherWritesToo) Assert.Equal(0, counts.AllScriptReads);
            AssertAsBuiltWhole(db);
        }
    }
}
