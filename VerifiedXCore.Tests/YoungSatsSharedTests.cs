using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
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
    /// The steps of a block share a vault's young sats (VaultFigureReads). Whoever writes the rows they are made of, on whichever thread, and however
    /// the write ends, a step has the figure that reading the rows anew gives its thread at that moment: <see cref="InAStep"/> is always <see cref="Read"/>.
    /// </summary>
    [Collection("DbContextSequential")]
    public class YoungSatsSharedTests : IDisposable
    {
        private const string Vault = "vault:1", Other = "vault:2", Empty = "vault:3";
        private const long Events = 4_000;

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly (long, long, bool, bool, int?) _prior = (Globals.VaultMadeWithinInputsHeight, Globals.VaultFiguresHeight, Globals.IsTestNet, Globals.TreisUpdating, BtcAttestRules.DepthOverride);
        private int _made;

        public YoungSatsSharedTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"young_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            (Globals.VaultMadeWithinInputsHeight, Globals.VaultFiguresHeight, Globals.IsTestNet, Globals.TreisUpdating, BtcAttestRules.DepthOverride) = (1, 1, false, false, 6);
            DbContext.Initialize();
            Seed(BtcAttestStore.Db);
        }

        public void Dispose()
        {
            (StoreRoom.TransactionEndedForTests, VaultFigureReads.TakenForTests, VaultFigureReads.BeforeTakingForTests) = (null, null, null);
            try { DbContext.CloseDB(); } catch { }
            (Globals.VaultMadeWithinInputsHeight, Globals.VaultFiguresHeight, Globals.IsTestNet, Globals.TreisUpdating, BtcAttestRules.DepthOverride) = _prior;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        // ── Rows ─────────────────────────────────────────────────────────────────────────────────────────────────────

        private static string Script(string vault, int generation) => $"5120{vault[^1]}{generation}".PadRight(68, 'a');

        private void Seed(LiteDatabase db)
        {
            BtcAttestStore.SaveMeta(new AttestationMetaRow { TipHeight = Events + 6, EventsThroughHeight = Events }, db);
            VaultFigures.OnBlockStart(1, db); // what each Bitcoin block credited is kept from here on
            foreach (var vault in new[] { Vault, Other })
            {
                for (var generation = 0; generation < 3; generation++)
                    BtcAttestStore.SaveScript(new VaultDepositScriptRow { ScriptHex = Script(vault, generation), SmartContractUID = vault, KeyUID = $"{vault}-{generation}", Generation = generation, CreatedAtVfxHeight = 1 + generation }, db);
                for (var i = 0; i < 4; i++) Deposit(db, vault);
            }
        }

        private static VaultCoinRow NewCoin(string outpoint, string vault, long sats, long madeIn, int depth) => new()
        {
            Outpoint = outpoint, SmartContractUID = vault, ValueSats = sats, Status = VaultCoinStatus.Unspent, CreatedInHeight = madeIn,
            CreditedAtVfxHeight = 10, RequiredDepthAtCredit = depth, ScriptHex = Script(vault, 0),
        };

        /// <summary>A coin of its own value that waits: each changes the figure.</summary>
        private VaultCoinRow Deposit(LiteDatabase db, string vault = Vault)
        {
            var n = Interlocked.Increment(ref _made);
            var coin = NewCoin($"{n:x64}:0", vault, 1_000_000L + n, Events - n % 20, BtcDepositMaturity.MostRequired);
            BtcAttestStore.SaveCoin(coin, null, db);
            return coin;
        }

        private static ILiteCollection<VaultCoinRow> Coins(LiteDatabase db) => db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins);

        // ── The figure ───────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>As a step of a block has it: in a scope of its own.</summary>
        private static long InAStep(string vault = Vault, LiteDatabase? db = null)
        {
            using var step = VaultFigureReads.Open();
            return BtcDepositMaturity.YoungSats(vault, db);
        }

        /// <summary>The rows read anew: outside a scope nothing is kept nor taken.</summary>
        private static long Read(string vault = Vault, LiteDatabase? db = null) => BtcDepositMaturity.YoungSats(vault, db);

        /// <summary>How many times the rows are read for one step.</summary>
        private static long ReadsOfAStep(string vault = Vault, LiteDatabase? db = null)
        {
            var before = VaultFigureReads.ReadsForTests;
            InAStep(vault, db);
            return VaultFigureReads.ReadsForTests - before;
        }

        private static T OnAnotherThread<T>(Func<T> ask)
        {
            var (answer, error) = (default(T), (Exception?)null);
            var thread = new Thread(() => { try { answer = ask(); } catch (Exception ex) { error = ex; } }) { IsBackground = true };
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromMinutes(1)), "the other thread did not come to its end");
            return error == null ? answer! : throw new InvalidOperationException("on the other thread", error);
        }

        private static void Same(string when, LiteDatabase? db = null, params string[] vaults)
        {
            foreach (var vault in vaults.Length > 0 ? vaults : new[] { Vault, Other, Empty })
            {
                void Compare(string thread)
                {
                    var (step, read) = (InAStep(vault, db), Read(vault, db));
                    Assert.True(step == read, $"{when}, {vault}, {thread}: a step has {step}, the rows give {read}");
                }
                Compare("this thread");
                OnAnotherThread(() => { Compare("another thread"); return 0; });
                Compare("this thread again");
            }
        }

        // ── What is shared ───────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public void ASecondStep_ReadsNoRows_UntilOneOfThemIsWritten()
        {
            using var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            var db = BtcAttestStore.Db;
            Assert.Equal(1, ReadsOfAStep());
            counts.Reset();
            Assert.Equal((0, 0), (ReadsOfAStep(), OnAnotherThread(() => ReadsOfAStep())));
            Assert.Empty(counts.Asked);
            Deposit(db, Other); // the other vault's coin can be in a Bitcoin block with this one's
            Assert.Equal((1, 0), (ReadsOfAStep(), ReadsOfAStep()));
            Same("a coin was written", db);
        }

        /// <summary>Admissions keep their figures for admissions: a step of a block has nothing from them, nor they from a step.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AStepAndAnAdmission_TakeNothingFromEachOther(bool ofANamedStore)
        {
            var db = ofANamedStore ? BtcAttestStore.Db : null;
            long ReadsOfAnAdmission(string vault)
            {
                var before = VaultFigureReads.ReadsForTests;
                using (VaultFigureReads.Open(admission: true)) Assert.Equal(Read(vault, BtcAttestStore.Db), BtcDepositMaturity.YoungSats(vault, db));
                return VaultFigureReads.ReadsForTests - before;
            }
            VaultFigureReads.TakenForTests = (_, _, _) => throw new InvalidOperationException("taken from a step");
            try
            {
                Assert.True(ReadsOfAnAdmission(Vault) > 0);
                Assert.Equal(1, ReadsOfAStep(Vault, db));                 // the admission's was not the step's
                Assert.Equal(1, ReadsOfAStep(Other, db));
                Assert.True(ReadsOfAnAdmission(Other) > 0);               // nor the step's the admission's
            }
            finally { VaultFigureReads.TakenForTests = null; }
            Assert.Equal((0, 0), (ReadsOfAStep(Vault, db), ReadsOfAStep(Other, db)));
        }

        /// <summary>Every kind of coin and of key: the figure asks for no rows but those whose writes are watched.</summary>
        [Fact]
        public void TheFigure_IsMadeOfTheWatchedRowsAlone()
        {
            var db = BtcAttestStore.Db;
            var spent = Deposit(db);
            var by = new string('c', 64);
            BtcAttestStore.SaveCoin(With(spent, c => (c.Status, c.SpentByTxid, c.SpentInHeight) = (VaultCoinStatus.Spent, by, Events - 1)), spent);
            BtcAttestStore.SaveCoin(With(NewCoin(by + ":0", Vault, 500_000, Events - 1, 0), c => c.VaultMade = true), null);                    // change of a coin that waits
            BtcAttestStore.SaveCoin(With(NewCoin(by + ":1", Vault, 40L * 100_000_000, Events - 1, 0), c => c.ScriptHex = null), null);         // by its block's credits, and by the vault's first key
            BtcAttestStore.SaveCoin(With(NewCoin(new string('d', 64) + ":0", Vault, 700_000, Events - 30, 0), c => c.IsCoinbase = true), null);
            using var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            Assert.True(Read() > 40L * 100_000_000);
            Assert.Equal(BtcDepositMaturity.ReadByYoungSats.OrderBy(n => n, StringComparer.Ordinal), counts.Asked.OrderBy(n => n, StringComparer.Ordinal));
        }

        private static VaultCoinRow With(VaultCoinRow coin, Action<VaultCoinRow> change)
        {
            var copy = BsonMapper.Global.ToObject<VaultCoinRow>(BsonMapper.Global.ToDocument(coin));
            change(copy);
            return copy;
        }

        /// <summary>Rows written past their writers, with nothing noted, each by a kind of write of its own.</summary>
        [Theory]
        [InlineData("a coin's value")]
        [InlineData("a coin's value, the table named in capitals")]
        [InlineData("a coin gone")]
        [InlineData("coins by a condition")]
        [InlineData("coins gone by a condition")]
        [InlineData("a coin put in")]
        [InlineData("a coin put in or changed")]
        [InlineData("Bitcoin's height")]
        [InlineData("what a block credited")]
        [InlineData("a key stranded")]
        [InlineData("every coin gone")]
        [InlineData("the table renamed")]
        public void AWriteNobodyNotes_IsInTheNextStep(string write)
        {
            var db = BtcAttestStore.Db;
            BtcAttestStore.SaveCoin(NewCoin(new string('e', 64) + ":0", Vault, 9_000_000, Events - 8, 0), null); // waits by its block's credits alone
            var row = db.GetCollection(VaultFigures.BlockCredits).FindById(Events - 8);
            Same("at the start", db);
            var before = InAStep();
            var coins = Coins(db);
            var coin = coins.FindOne(c => c.SmartContractUID == Vault && c.RequiredDepthAtCredit != 0);
            switch (write)
            {
                case "a coin's value": coin.ValueSats += 7; coins.Update(coin); break;
                case "a coin's value, the table named in capitals":
                    coin.ValueSats += 7;
                    db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins.ToUpperInvariant()).Update(coin);
                    break;
                case "a coin gone": coins.Delete(coin.Outpoint); break;
                case "coins by a condition": coins.UpdateMany("{ ValueSats: $.ValueSats + 1 }", $"$.SmartContractUID = '{Vault}'"); break;
                case "coins gone by a condition": coins.DeleteMany(c => c.SmartContractUID == Vault && c.ValueSats < 9_000_000); break;
                case "a coin put in": coins.Insert(NewCoin(new string('f', 64) + ":0", Vault, 77, Events, BtcDepositMaturity.MostRequired)); break;
                case "a coin put in or changed": coins.Upsert(NewCoin(new string('f', 64) + ":0", Vault, 77, Events, BtcDepositMaturity.MostRequired)); break;
                case "Bitcoin's height":
                    var meta = BtcAttestStore.GetMeta()!;
                    meta.EventsThroughHeight += BtcDepositMaturity.MostRequired;
                    db.GetCollection<AttestationMetaRow>(BtcAttestStore.Meta).Update(meta);
                    break;
                case "what a block credited":
                    row["Sats"] = 500L * 100_000_000; // its coins wait longer now
                    db.GetCollection(VaultFigures.BlockCredits).Update(row);
                    break;
                case "a key stranded":
                    var key = BtcAttestStore.ScriptRow(Script(Vault, 0))!;
                    key.StrandedSinceVfxHeight = 5;
                    db.GetCollection<VaultDepositScriptRow>(BtcAttestStore.Scripts).Update(key);
                    break;
                case "every coin gone": db.DropCollection(BtcAttestStore.Coins); break;
                case "the table renamed": db.RenameCollection(BtcAttestStore.Coins, "elsewhere"); break;
            }
            Assert.NotEqual(before, Read());
            Same(write, db);
            if (write != "the table renamed") return;
            db.RenameCollection("elsewhere", BtcAttestStore.Coins);
            Assert.Equal(before, Read());
            Same("the table under its name again", db);
        }

        [Fact]
        public void ARuleTheFigureGoesBy_ReadsItAgain_WhenItChanges()
        {
            var spent = Deposit(BtcAttestStore.Db);
            var by = new string('c', 64);
            BtcAttestStore.SaveCoin(With(spent, c => (c.Status, c.SpentByTxid, c.SpentInHeight) = (VaultCoinStatus.Spent, by, Events)), spent);
            BtcAttestStore.SaveCoin(NewCoin(by + ":0", Vault, 300_000, Events, 1), null); // waits for the coin its transaction spent, or not
            var waits = InAStep();
            Globals.VaultMadeWithinInputsHeight = long.MaxValue;
            Assert.Equal(waits - 300_000, Read());
            Same("the rule on made coins changed");
            BtcAttestRules.DepthOverride = BtcDepositMaturity.MostRequired;
            Assert.Equal(0, Read());
            Same("the depth changed");
        }

        // ── Writes that end one way or another ───────────────────────────────────────────────────────────────────────

        /// <summary>A block refused as it was judged takes back nothing, on whichever thread: the figure stays.</summary>
        [Fact]
        public void ARefusedBlockThatWroteNothing_LeavesTheFigure()
        {
            InAStep();
            DbContext.Rollback("a refused block");
            Assert.Equal(0, ReadsOfAStep());
            OnAnotherThread(() => { DbContext.Rollback("a block refused on another thread"); return 0; });
            BtcAttestStore.Db.Rollback();
            DbContext.DB_SmartContractStateTrei.Rollback();
            BtcAttestStore.Db.Commit();
            Assert.Equal(0, ReadsOfAStep());
            Same("nothing was taken back");
        }

        /// <summary>What was written with no transaction open is committed: a refusal after it takes none of it back.</summary>
        [Fact]
        public void ARefusalAfterACommittedWrite_KeepsWhatWasWritten()
        {
            var before = InAStep();
            var coin = Deposit(BtcAttestStore.Db);
            DbContext.Rollback("a refused block");
            Assert.Equal(before + coin.ValueSats, Read());
            Same("a refusal after a write");
        }

        /// <summary>
        /// A transaction's rows are its thread's alone while it is open. Its figure is no other thread's, and another's is not its; no step after its end
        /// has either, whether it is committed, taken back with every store's or on this store alone.
        /// </summary>
        [Theory]
        [InlineData("commit", false)]
        [InlineData("rollback of every store", false)]
        [InlineData("rollback of this store", false)]
        [InlineData("commit", true)]
        [InlineData("rollback of every store", true)]
        [InlineData("rollback of this store", true)]
        public void ATransactionsRows_AreItsThreadsAlone_AndItsEndIsInTheNextStep(string end, bool askedOnAnotherThreadFirst)
        {
            var db = BtcAttestStore.Db;
            var before = InAStep();
            Assert.True(db.BeginTrans());
            var added = Deposit(db).ValueSats;
            void Others() => Assert.Equal((before, before), OnAnotherThread(() => (InAStep(), InAStep())));
            if (askedOnAnotherThreadFirst) Others();
            Assert.Equal((before + added, before + added), (InAStep(), InAStep()));
            Others();
            added += Deposit(db).ValueSats;
            Assert.Equal(before + added, InAStep());
            Others();
            if (end == "commit") Assert.True(db.Commit());
            else if (end == "rollback of this store") Assert.True(db.Rollback());
            else DbContext.Rollback("a refused block");
            var after = end == "commit" ? before + added : before;
            if (askedOnAnotherThreadFirst) Assert.Equal(after, OnAnotherThread(() => InAStep()));
            Assert.Equal(after, InAStep());
            Same(end);
            Assert.Equal(0, ReadsOfAStep()); // and it is shared again
        }

        /// <summary>
        /// The end of a transaction moves the version past that of its last write. A step that looked while the transaction was open can have the rows from before it,
        /// and must not take the version it saw then for that of the rows after it.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void TheEndOfATransaction_MovesTheVersionOnceMore(bool commit)
        {
            var rows = new StoreRoom.CollectionRevision("rows");
            using var db = new LiteDatabase(new StoreRoom(new LiteDB.Engine.LiteEngine(new LiteDB.Engine.EngineSettings { DataStream = new System.IO.MemoryStream(), LogStream = new System.IO.MemoryStream() }), rows));
            void Write() => db.GetCollection("rows").Insert(new BsonDocument { ["sats"] = 1 });
            var first = rows.Version;
            Write();
            Assert.True(rows.SameForAll && rows.Version > first);
            Assert.True(db.BeginTrans());
            Write();
            var (meanwhile, same) = OnAnotherThread(() => (rows.Version, rows.SameForAll));
            Assert.False(same);
            Assert.True(commit ? db.Commit() : db.Rollback());
            Assert.True(OnAnotherThread(() => rows.SameForAll) && rows.SameForAll);
            Assert.True(rows.Version > meanwhile, $"{rows.Version} after the end, {meanwhile} after the last write");
        }

        /// <summary>A rollback on a thread that did not write takes nothing back. The writer's rows are still only its own, and still to be committed.</summary>
        [Fact]
        public void ARollbackOnAnotherThread_TakesNothingBackOfAWriters()
        {
            var db = BtcAttestStore.Db;
            var before = InAStep();
            using var written = new ManualResetEventSlim();
            using var goOn = new ManualResetEventSlim();
            long added = 0;
            Exception? error = null;
            var writer = new Thread(() => error = Record.Exception(() =>
            {
                Assert.True(db.BeginTrans());
                added = Deposit(db).ValueSats;
                written.Set();
                Assert.True(goOn.Wait(TimeSpan.FromSeconds(30)));
                Assert.Equal(before + added, InAStep());
                Assert.True(db.Commit());
            })) { IsBackground = true };
            writer.Start();
            try
            {
                Assert.True(written.Wait(TimeSpan.FromSeconds(30)));
                Assert.Equal(before, InAStep());
                DbContext.Rollback("a refused block");
                Assert.False(db.Rollback());
                Assert.Equal((before, before), (InAStep(), Read()));
                // As long as nobody knows how the write ends, each step reads for itself.
                Assert.Equal((1, 1), (ReadsOfAStep(), OnAnotherThread(() => ReadsOfAStep())));
            }
            finally
            {
                goOn.Set();
                writer.Join();
            }
            Assert.Null(error);
            Assert.Equal(before + added, InAStep());
            Same("the writer's commit");
            Assert.Equal(0, ReadsOfAStep());
        }

        /// <summary>A thread that wrote and is gone, its transaction neither committed nor taken back: nobody has its rows, and each step reads for itself.</summary>
        [Fact]
        public void AWriteWhoseTransactionNobodyEnds_IsNoStepsFigure()
        {
            var before = InAStep();
            Assert.Equal(0, ReadsOfAStep());
            var own = OnAnotherThread(() =>
            {
                Assert.True(BtcAttestStore.Db.BeginTrans());
                Deposit(BtcAttestStore.Db);
                return InAStep();
            });
            Assert.True(own > before);
            Assert.Equal((before, before), (InAStep(), Read()));
            DbContext.Rollback("a refused block");                                        // on this thread: it takes nothing of that one back
            Same("a transaction left open");
            Assert.Equal((1, 1), (ReadsOfAStep(), OnAnotherThread(() => ReadsOfAStep())));
        }

        /// <summary>
        /// A write that fails makes the store take the whole transaction back by itself. Nobody has to say so for the steps to have the rows as they are,
        /// and the figure is shared again once that thread ends its transaction, or begins the next.
        /// </summary>
        [Theory]
        [InlineData("rolled back after")]
        [InlineData("committed after")]
        [InlineData("another begun")]
        [InlineData("gone on writing")]
        public void ATransactionTheStoreTookBackItself_LeavesTheRowsAsTheyWere(string then)
        {
            var db = BtcAttestStore.Db;
            var before = InAStep();
            Assert.True(db.BeginTrans());
            var coin = Deposit(db);
            Assert.Equal(before + coin.ValueSats, InAStep());
            Assert.Throws<LiteException>(() => { Coins(db).Insert(coin); }); // it is there already
            Assert.Equal(before, Read());
            Same("taken back by the store");
            switch (then)
            {
                case "rolled back after": Assert.False(db.Rollback()); break;
                case "committed after": Assert.False(db.Commit()); break;
                case "another begun":
                    Assert.True(db.BeginTrans());
                    before += Deposit(db).ValueSats;
                    Assert.Equal(before, InAStep());
                    Assert.True(db.Commit());
                    break;
                case "gone on writing":
                    before += Deposit(db).ValueSats; // each write is committed by itself now
                    Assert.Equal((before, before), (InAStep(), OnAnotherThread(() => InAStep())));
                    Assert.False(db.Rollback());
                    break;
            }
            Assert.Equal(before, InAStep());
            Same(then);
            Assert.Equal(0, ReadsOfAStep());
        }

        /// <summary>A commit that is refused leaves the transaction open: its rows stay its thread's alone until it is taken back.</summary>
        [Fact]
        public void ACommitThatFails_LeavesItsRowsToTheirThread()
        {
            var db = BtcAttestStore.Db;
            var before = InAStep();
            Assert.True(db.BeginTrans());
            var added = Deposit(db).ValueSats;
            using (var open = db.GetCollection(BtcAttestStore.Coins).FindAll().GetEnumerator())
            {
                Assert.True(open.MoveNext());
                Assert.Throws<LiteException>(() => { db.Commit(); });                      // while a query of it is open
            }
            Assert.Equal(before + added, InAStep());
            Assert.Equal((before, before), OnAnotherThread(() => (InAStep(), Read())));
            Assert.True(db.Rollback());
            Assert.Equal(before, InAStep());
            Same("taken back after its commit failed");
            Assert.Equal(0, ReadsOfAStep());
        }

        /// <summary>A failure once the store has ended the transaction: its rows are everybody's, or gone, and the steps share again with nothing more to end.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AFailureOnceTheTransactionHasEnded_LeavesNoMark(bool commit)
        {
            var db = BtcAttestStore.Db;
            var before = InAStep();
            Assert.True(db.BeginTrans());
            var added = Deposit(db).ValueSats;
            StoreRoom.TransactionEndedForTests = () => throw new IOException("no more");
            try { Assert.ThrowsAny<Exception>(() => { if (commit) db.Commit(); else db.Rollback(); }); }
            finally { StoreRoom.TransactionEndedForTests = null; }
            Assert.Equal(commit ? before + added : before, InAStep());
            Same("a failure after the end");
            Assert.Equal((0, 0), (ReadsOfAStep(), OnAnotherThread(() => ReadsOfAStep())));
        }

        /// <summary>A transaction keeps the rows it saw first. What it reads later is no figure for a step after it, nor is a later figure one for it.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ATransactionThatOnlyReads_NeitherTakesNorGives(bool writesOtherRows)
        {
            var db = BtcAttestStore.Db;
            var before = InAStep();
            Assert.True(db.BeginTrans());
            if (writesOtherRows) db.GetCollection("other_rows").Insert(new BsonDocument { ["_id"] = 1 });
            Assert.Equal(before, Read());
            var added = OnAnotherThread(() => Deposit(db).ValueSats);
            Assert.Equal((before + added, 0), OnAnotherThread(() => (InAStep(), ReadsOfAStep())));
            Assert.Equal(before, Read());                                                 // the coins as this transaction saw them first
            Assert.Equal((before, before), (InAStep(), InAStep()));
            Assert.Equal(before + added, OnAnotherThread(() => InAStep()));
            Assert.True(db.Rollback());
            Assert.Equal((before + added, before + added), (InAStep(), Read()));
            Same("after the transaction that read");
        }

        /// <summary>A query left open on the thread holds no other query of it to the rows as they were.</summary>
        [Fact]
        public void AQueryLeftOpen_DoesNotMakeAnOlderFigureTheNextSteps()
        {
            var db = BtcAttestStore.Db;
            var before = InAStep();
            using (var open = db.GetCollection(BtcAttestStore.Coins).FindAll().GetEnumerator())
            {
                Assert.True(open.MoveNext());
                var added = OnAnotherThread(() => Deposit(db).ValueSats);
                Assert.Equal((before + added, before + added), (InAStep(), Read()));
                Assert.Equal(before + added, OnAnotherThread(() => InAStep()));
            }
            Same("the query closed");
        }

        /// <summary>Coins written while a figure is read: it can be made of rows from before and after, and is no other step's.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AFigureReadWhileItsRowsChange_IsNotKept(bool inATransaction)
        {
            using var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            var db = BtcAttestStore.Db;
            var before = Read();
            var (asked, added) = (0, 0L);
            counts.CoinRead = () =>
            {
                if (Interlocked.Increment(ref asked) != 2) return;                          // the coins made lately are open: what follows is read after the write
                added = OnAnotherThread(() =>
                {
                    if (inATransaction) Assert.True(db.BeginTrans());
                    var sats = Deposit(db).ValueSats;
                    if (inATransaction) Assert.True(db.Commit());
                    return sats;
                });
            };
            InAStep();
            counts.CoinRead = null;
            Assert.True(added > 0);
            Assert.Equal(before + added, Read());
            Same("a coin came in while the figure was read", db);
            Assert.Equal(0, ReadsOfAStep());
        }

        /// <summary>
        /// Between the moment a write is committed and the moment the store has said so, a step that began before it can have the older rows. Those that
        /// begin then have the new ones.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AFigureReadUpToACommit_IsNoStepsAfterIt(bool inATransaction)
        {
            AfterWrites engine = null!;
            using var counts = CountedAttestStore.Install((inner, mapper) =>
            {
                var watched = DispatchProxy.Create<ILiteEngine, AfterWrites>();
                (engine = (AfterWrites)(object)watched).Inner = inner;
                return DbContext.OpenAttestation(watched, mapper);
            });
            var db = BtcAttestStore.Db;
            var before = InAStep();
            var coin = Coins(db).FindOne(c => c.SmartContractUID == Vault);
            coin.ValueSats += 500;
            using var reading = new ManualResetEventSlim();
            using var written = new ManualResetEventSlim();
            var asked = 0;
            Exception? error = null;
            var reader = new Thread(() => error = Record.Exception(() => InAStep(Other))) { IsBackground = true };
            long[] inBetween = Array.Empty<long>();
            // The reader has the coins as they were, and ends once the write is committed and not yet said to be.
            void Committed()
            {
                written.Set();
                Assert.True(reader.Join(TimeSpan.FromSeconds(30)));
                inBetween = OnAnotherThread(() => new[] { InAStep(Other), Read(Other), InAStep(), Read() });
            }
            var others = Coins(db).FindOne(c => c.SmartContractUID == Other);
            others.ValueSats += 900;
            Coins(db).Update(others);                                                       // so that no figure of this vault is kept
            var expected = Read(Other) + 40;
            others.ValueSats += 40;
            counts.CoinRead = () =>
            {
                if (Thread.CurrentThread != reader || Interlocked.Increment(ref asked) != 2) return;
                reading.Set();
                Assert.True(written.Wait(TimeSpan.FromSeconds(30)));
            };
            reader.Start();
            Assert.True(reading.Wait(TimeSpan.FromSeconds(30)));
            try
            {
                if (inATransaction)
                {
                    Assert.True(db.BeginTrans());
                    Coins(db).Update(new[] { coin, others });
                    StoreRoom.TransactionEndedForTests = Committed;
                    Assert.True(db.Commit());
                }
                else
                {
                    engine.Written = name => { if (name == BtcAttestStore.Coins) { engine.Written = null; Committed(); } };
                    Coins(db).Update(new[] { coin, others });
                }
            }
            finally
            {
                (StoreRoom.TransactionEndedForTests, engine.Written, counts.CoinRead) = (null, null, null);
                written.Set();
                reader.Join();
            }
            Assert.Null(error);
            Assert.Equal(new[] { expected, expected, before + 500, before + 500 }, inBetween);
            Same("after the commit", db);
        }

        /// <summary>
        /// One step has a coin from before a write and the coins its transaction spent from after it: a figure of no moment. Another step looked at the store before
        /// the write, and looks for an earlier step's figure only once the first has ended, be it before or after the store has said that it was written.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AFigureOfRowsFromBeforeAndAfterAWrite_IsNotForAStepThatLookedBefore(bool endsOnceTheStoreHasSaidSo)
        {
            AfterWrites engine = null!;
            using var counts = CountedAttestStore.Install((inner, mapper) =>
            {
                var watched = DispatchProxy.Create<ILiteEngine, AfterWrites>();
                (engine = (AfterWrites)(object)watched).Inner = inner;
                return DbContext.OpenAttestation(watched, mapper);
            });
            var db = BtcAttestStore.Db;
            // A change of 300 sats that waits only when the coin its transaction spent does.
            var by = new string('c', 64);
            var spent = With(NewCoin(new string('d', 64) + ":0", Empty, 5_000, Events - 5, 1), c => (c.Status, c.SpentByTxid, c.SpentInHeight) = (VaultCoinStatus.Spent, by, Events - 4));
            var change = With(NewCoin(by + ":0", Empty, 300, Events - 4, 1), c => c.VaultMade = true);
            BtcAttestStore.SaveCoin(spent, null);
            BtcAttestStore.SaveCoin(change, null);
            Assert.Equal(0, Read(Empty));
            (spent.RequiredDepthAtCredit, change.ValueSats) = (BtcDepositMaturity.MostRequired, 400);          // from 0 to 400, and never 300

            using var hasTheChange = new ManualResetEventSlim();
            using var written = new ManualResetEventSlim();
            using var looked = new ManualResetEventSlim();
            using var firstEnded = new ManualResetEventSlim();
            var wait = TimeSpan.FromSeconds(30);
            var asked = 0;
            (long First, long Second) had = (-1, -1);
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            Thread Step(Action run)
            {
                var thread = new Thread(() => { if (Record.Exception(run) is { } error) errors.Enqueue(error); }) { IsBackground = true };
                thread.Start();
                return thread;
            }
            Thread first = null!, second = null!;
            counts.CoinRead = () =>
            {
                if (Thread.CurrentThread != first || Interlocked.Increment(ref asked) != 2) return;
                hasTheChange.Set();
                Assert.True(written.Wait(wait));
            };
            VaultFigureReads.BeforeTakingForTests = () =>
            {
                if (Thread.CurrentThread != second) return;
                looked.Set();
                Assert.True(firstEnded.Wait(wait));
            };
            using var known = new ManualResetEventSlim();
            void BothEnd()
            {
                written.Set();
                Assert.True(first.Join(wait));
                firstEnded.Set();
                Assert.True(second.Join(wait));
            }
            try
            {
                first = Step(() => { Assert.True(known.Wait(wait)); had.First = InAStep(Empty); });
                second = Step(() => { Assert.True(hasTheChange.Wait(wait)); had.Second = InAStep(Empty); });
                known.Set();
                Assert.True(looked.Wait(wait));
                if (!endsOnceTheStoreHasSaidSo) engine.Written = name => { engine.Written = null; BothEnd(); };
                Coins(db).Update(new[] { spent, change });
                if (endsOnceTheStoreHasSaidSo) BothEnd();
            }
            finally
            {
                (engine.Written, counts.CoinRead, VaultFigureReads.BeforeTakingForTests) = (null, null, null);
                known.Set(); hasTheChange.Set(); written.Set(); firstEnded.Set();
                first?.Join();
                second?.Join();
            }
            Assert.Empty(errors);
            Assert.Equal((300, 400), had);
            Same("after the write", db);
        }

        /// <summary>Tells once a write has come back from the engine, before the node's own wrapper around it goes on.</summary>
        public class AfterWrites : DispatchProxy, ILogWait
        {
            internal ILiteEngine Inner = null!;
            internal Action<string>? Written;
            public void WaitForLog() => ((ILogWait)Inner).WaitForLog();

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                object? result;
                try { result = method!.Invoke(Inner, args); }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                    throw;
                }
                if (method.Name is nameof(ILiteEngine.Update) or nameof(ILiteEngine.Upsert) or nameof(ILiteEngine.Insert)) Written?.Invoke((string)args![0]!);
                return result;
            }
        }

        // ── Stores ───────────────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async System.Threading.Tasks.Task AWipeAndARestore_AreInTheNextStep()
        {
            var db = BtcAttestStore.Db;
            var before = InAStep();
            StateTreiStatusService.SetSynced(40);
            await StateSnapshotService.UpdateCycleAsync(40);
            var slot = Assert.Single(StateSnapshotService.GetSlots(), s => s.Height == 40);
            using (StateWriteContext.WritingAt(41)) Deposit(db);
            Same("a coin after the copy");
            BtcAttestStore.WipeAll();
            Assert.Equal((0, 0), (InAStep(), Read()));
            Same("wiped");
            Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
            Assert.Equal((before, before), (InAStep(), Read()));
            Same("restored");
        }

        [Fact]
        public void AStoreOpenedAgain_StartsWithNone_AndOneClosedGivesNone()
        {
            var closed = BtcAttestStore.Db;
            var before = InAStep();
            Assert.Equal(0, ReadsOfAStep());
            closed.Dispose();
            var file = VerifiedXCore.Utilities.GetPathUtility.GetDatabasePath() + DbContext.RSRV_DB_BTC_ATTEST;
            using (var alone = new LiteDatabase(file, closed.Mapper))
            {
                var coin = Coins(alone).FindOne(c => c.SmartContractUID == Vault);
                coin.ValueSats += 11;
                Coins(alone).Update(coin);
            }
            Assert.ThrowsAny<Exception>(() => { Read(Vault, closed); });
            Assert.Equal(Record.Exception(() => { Read(Vault, closed); })!.GetType(), Record.Exception(() => { InAStep(Vault, closed); })?.GetType());
            DbContext.DB_BtcAttest = DbContext.OpenAttestation(new LiteEngine(new EngineSettings { Filename = file }), closed.Mapper);
            Assert.Equal((before + 11, before + 11), (InAStep(), Read()));
            Same("opened again");
        }

        [Fact]
        public void TwoStoresWithOneVault_KeepAFigureEach()
        {
            using var second = DbContext.OpenAttestation(new LiteEngine(new EngineSettings { DataStream = new MemoryStream() }), BtcAttestStore.Db.Mapper);
            BtcAttestStore.EnsureIndexes(second);
            Seed(second);
            var (first, other) = (InAStep(), InAStep(Vault, second));
            Assert.NotEqual(first, other);
            Assert.Equal((0, 0), (ReadsOfAStep(), ReadsOfAStep(Vault, second)));
            Assert.True(second.BeginTrans());
            Deposit(second);
            Assert.Equal(0, ReadsOfAStep());                                               // a transaction in one says nothing of the other
            Assert.True(second.Rollback());
            Deposit(second);
            Assert.Equal((0, 1), (ReadsOfAStep(), ReadsOfAStep(Vault, second)));
            Assert.Equal(first, InAStep());
            Same("the first");
            Same("the second", second);
        }

        // ── Histories ────────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>What happens to two vaults' coins and keys and to Bitcoin's height, one random step at a time, through the writers of the store.</summary>
        private sealed class History
        {
            private readonly Random _random;
            private int _made = 1_000_000;
            public readonly Dictionary<string, int> Steps = new(StringComparer.Ordinal);
            public History(Random random) => _random = random;

            private T One<T>(IReadOnlyList<T> of) => of[_random.Next(of.Count)];
            private static AttestationMetaRow MetaOf(LiteDatabase db) => BtcAttestStore.GetMeta(db)!;
            private int Depth() => One(new[] { 0, 0, 6, 12, 36, 100, 144 });
            private long Sats() => _random.Next(12) == 0 ? _random.Next(5, 200) * 100_000_000L : _random.Next(1_000, 9_000_000);
            private List<VaultCoinRow> Of(LiteDatabase db, string vault, params VaultCoinStatus[] states) =>
                BtcAttestStore.CoinsOf(vault, db).Where(c => states.Contains(c.Status)).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList();
            private List<VaultCoinRow> Some(List<VaultCoinRow> of, int most) => of.OrderBy(_ => _random.Next()).Take(1 + _random.Next(most)).ToList();

            public string Step(LiteDatabase db)
            {
                var vault = _random.Next(2) == 0 ? Vault : Other;
                var now = MetaOf(db).EventsThroughHeight;
                var kind = _random.Next(100);
                var name = kind switch
                {
                    < 20 => "deposit", < 42 => "spend", < 50 => "sweep held", < 56 => "sweep given up", < 66 => "key stranded or not", < 80 => "Bitcoin goes on", < 90 => "Bitcoin rewinds",
                    < 95 => "coin in another block", _ => "coin backs or not",
                };
                Steps[name] = Steps.GetValueOrDefault(name) + 1;
                switch (name)
                {
                    case "deposit":
                        for (var n = 1 + _random.Next(3); n > 0; n--)
                        {
                            var coin = NewCoin($"{++_made:x64}:{_random.Next(3)}", vault, Sats(), now - _random.Next(30), Depth());
                            coin.IsCoinbase = _random.Next(10) == 0;
                            coin.ScriptHex = _random.Next(6) == 0 ? null : Script(vault, _random.Next(3));
                            if (_random.Next(12) == 0) coin.CreditedAtVfxHeight = 0;
                            BtcAttestStore.SaveCoin(coin, null, db);
                        }
                        break;
                    case "spend": // into change, some of it a deposit of others that waits all the same
                        if (Of(db, vault, VaultCoinStatus.Unspent, VaultCoinStatus.Pinned) is not { Count: > 0 } held) break;
                        var by = $"{++_made:x64}";
                        var inputs = Some(held, 4);
                        var at = Math.Max(now - _random.Next(4), inputs.Max(c => c.CreatedInHeight));
                        foreach (var coin in inputs)
                            BtcAttestStore.SaveCoin(With(coin, c => (c.Status, c.SpentByTxid, c.SpentInHeight, c.PinnedToRef) = (VaultCoinStatus.Spent, by, at, null)), coin, db);
                        for (var n = _random.Next(3); n > 0; n--)
                            BtcAttestStore.SaveCoin(With(NewCoin($"{by}:{n}", vault, Sats(), at, _random.Next(2) == 0 ? 6 : 0), c => c.VaultMade = _random.Next(4) != 0), null, db);
                        break;
                    case "sweep held":
                        BtcAttestStore.SaveCoinHolders(Some(Of(db, vault, VaultCoinStatus.Unspent), 5).Select(c => (With(c, x => (x.Status, x.PinnedToRef) = (VaultCoinStatus.Pinned, "sweep")), c)).ToList(), db);
                        break;
                    case "sweep given up":
                        BtcAttestStore.SaveCoinHolders(Some(Of(db, vault, VaultCoinStatus.Pinned), 5).Select(c => (With(c, x => (x.Status, x.PinnedToRef) = (VaultCoinStatus.Unspent, null)), c)).ToList(), db);
                        break;
                    case "key stranded or not":
                        var key = BtcAttestStore.ScriptRow(Script(vault, _random.Next(3)), db)!;
                        key.StrandedSinceVfxHeight = key.StrandedSinceVfxHeight == 0 ? 50 : 0;
                        BtcAttestStore.SaveScript(key, db);
                        break;
                    case "Bitcoin goes on": Move(db, now + (_random.Next(5) == 0 ? 60 : _random.Next(1, 8))); break;
                    case "Bitcoin rewinds":
                        var shared = now - _random.Next(1, 12);
                        foreach (var coin in BtcAttestStore.CoinsTouchedAbove(shared, db).OrderBy(c => c.Outpoint, StringComparer.Ordinal))
                            BtcAttestStore.SaveCoin(With(coin, c =>
                            {
                                if (c.SpentInHeight > shared) (c.Status, c.SpentByTxid, c.SpentInHeight) = (VaultCoinStatus.Unspent, null, 0);
                                if (c.CreatedInHeight > shared) c.Status = VaultCoinStatus.Orphaned;
                            }), coin, db);
                        Move(db, shared);
                        break;
                    case "coin in another block":
                        if (Of(db, vault, VaultCoinStatus.Unspent, VaultCoinStatus.Orphaned) is { Count: > 0 } moved)
                        {
                            var coin = One(moved);
                            BtcAttestStore.SaveCoin(With(coin, c => (c.Status, c.CreatedInHeight) = (VaultCoinStatus.Unspent, now - _random.Next(20))), coin, db);
                        }
                        break;
                    case "coin backs or not":
                        if (Of(db, vault, VaultCoinStatus.Unspent) is { Count: > 0 } backing)
                        {
                            var coin = One(backing);
                            BtcAttestStore.SaveCoin(With(coin, c => c.BacksNothing = !c.BacksNothing), coin, db);
                        }
                        break;
                }
                return name;
            }

            private static void Move(LiteDatabase db, long to)
            {
                var meta = MetaOf(db);
                (meta.EventsThroughHeight, meta.TipHeight) = (to, to + 6);
                BtcAttestStore.SaveMeta(meta, db);
            }
        }

        /// <summary>
        /// Two vaults on two stores through random histories, each step written alone or several in a transaction, which is committed, taken back in one way
        /// or another, taken back by the store itself or refused its commit; between them blocks refused before and after a write, a restore and a store opened
        /// again. After every step, and inside the transactions, a step of a block has what the rows give, on this thread and on another.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(6)]
        public async System.Threading.Tasks.Task ThroughARandomHistory_AStepHasWhatTheRowsGive(int seed)
        {
            const int turns = 130;
            var random = new Random(seed);
            var history = new History(random);
            using var second = DbContext.OpenAttestation(new LiteEngine(new EngineSettings { DataStream = new MemoryStream() }), BtcAttestStore.Db.Mapper);
            BtcAttestStore.EnsureIndexes(second);
            Seed(second);
            var (compared, shared, ends) = (0, 0, new Dictionary<string, int>(StringComparer.Ordinal));
            var figures = new HashSet<long>();
            void Check(LiteDatabase db, string when)
            {
                foreach (var vault in new[] { Vault, Other }.OrderBy(_ => random.Next()))
                {
                    void Compare(string thread)
                    {
                        var before = VaultFigureReads.ReadsForTests;
                        var step = InAStep(vault, db);
                        if (VaultFigureReads.ReadsForTests == before) shared++;
                        var read = Read(vault, db);
                        Assert.True(step == read, $"seed {seed}, comparison {compared}, {when}, {vault}, {thread}: a step has {step}, the rows give {read}");
                        compared++;
                        figures.Add(read);
                    }
                    var anotherFirst = random.Next(2) == 0;
                    if (anotherFirst) OnAnotherThread(() => { Compare("another thread"); return 0; });
                    Compare("this thread");
                    if (!anotherFirst) OnAnotherThread(() => { Compare("another thread"); return 0; });
                }
            }
            void Ended(string how) => ends[how] = ends.GetValueOrDefault(how) + 1;

            StateTreiStatusService.SetSynced(40);
            await StateSnapshotService.UpdateCycleAsync(40);
            var slot = Assert.Single(StateSnapshotService.GetSlots(), s => s.Height == 40);
            Check(BtcAttestStore.Db, "at the start");
            for (var turn = 0; turn < turns; turn++)
            {
                var db = random.Next(5) == 0 ? second : BtcAttestStore.Db;
                if (turn is 45 or 90)
                {
                    BtcAttestStore.WipeAll();
                    Check(BtcAttestStore.Db, "wiped");
                    Assert.True(StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                    Check(BtcAttestStore.Db, "restored");
                }
                if (turn % 40 == 25)
                {
                    CountedAttestStore.Install(DbContext.OpenAttestation);
                    db = BtcAttestStore.Db;
                    Check(db, "opened again");
                }
                if (random.Next(4) == 0)
                {
                    DbContext.Rollback("a refused block");
                    Check(db, "a block refused with nothing written");
                }
                if (random.Next(3) == 0)
                {
                    var step = history.Step(db);
                    if (random.Next(3) == 0) DbContext.Rollback("a block refused after a write");
                    Check(db, step);
                    continue;
                }
                Assert.True(db.BeginTrans());
                var steps = new List<string>();
                for (var left = 1 + random.Next(4); left > 0; left--)
                {
                    steps.Add(history.Step(db));
                    if (random.Next(3) != 0) Check(db, "inside a transaction after " + steps[^1]);
                }
                var end = new[] { "commit", "commit", "commit", "rollback", "rollback of every store", "by the store", "by the store, another begun", "commit refused" }[random.Next(8)];
                Ended(end);
                if (end == "commit") Assert.True(db.Commit());
                else if (end == "commit refused")
                {
                    using (var open = db.GetCollection(BtcAttestStore.Coins).FindAll().GetEnumerator())
                    {
                        Assert.True(open.MoveNext());
                        Assert.ThrowsAny<Exception>(() => { db.Commit(); });
                    }
                    Check(db, "after a commit that was refused");
                    Assert.True(db.Rollback());
                }
                else if (end.StartsWith("by the store", StringComparison.Ordinal))
                {
                    var there = Coins(db).FindAll().First();
                    Assert.Throws<LiteException>(() => { Coins(db).Insert(there); });
                    Check(db, "taken back by the store");
                    if (end.EndsWith("begun", StringComparison.Ordinal))
                    {
                        Assert.True(db.BeginTrans());
                        history.Step(db);
                        Check(db, "inside the next transaction");
                    }
                    if (random.Next(2) == 0) db.Rollback(); else db.Commit();
                }
                else if (end == "rollback" || db == second) Assert.True(db.Rollback());
                else DbContext.Rollback("a refused block");
                Check(db, $"{end} of {string.Join(", ", steps)}");
                Assert.Equal((0, 0), (ReadsOfAStep(Vault, db), ReadsOfAStep(Other, db))); // shared again, however it ended
            }
            Check(BtcAttestStore.Db, "at the end");
            Check(second, "the second store at the end");
            Console.WriteLine($"seed {seed}: {compared} figures compared, {shared} of them taken, {figures.Count} different ones; {string.Join(", ", ends.OrderBy(e => e.Key).Select(e => $"{e.Key} {e.Value}"))}; {string.Join(", ", history.Steps.OrderBy(s => s.Key).Select(s => $"{s.Key} {s.Value}"))}");
            Assert.True(compared > 800 && shared > compared / 6 && figures.Count > 60, $"{compared} compared, {shared} taken, {figures.Count} different");
        }

        /// <summary>
        /// One thread writes, alone and in transactions of which some are taken back, while two others go through steps all the time. Whenever nothing
        /// is being written each thread has what the rows give.
        /// </summary>
        [Fact]
        public void StepsBesideAWriter_HaveWhatTheRowsGiveWheneverItRests()
        {
            const int writes = 160, mostAsked = 40_000;
            var random = new Random(77);
            var history = new History(random);
            var db = BtcAttestStore.Db;
            var (stop, asked) = (0, 0);
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            var askers = Enumerable.Range(0, 2).Select(i => new Thread(() =>
            {
                try
                {
                    while (Volatile.Read(ref stop) == 0 && Interlocked.Increment(ref asked) < mostAsked) InAStep(asked % 2 == 0 ? Vault : Other);
                }
                catch (Exception ex) { errors.Enqueue(ex); }
            }) { IsBackground = true }).ToList();
            askers.ForEach(t => t.Start());
            try
            {
                for (var i = 0; i < writes; i++)
                {
                    var together = random.Next(2) == 0 && db.BeginTrans();
                    for (var left = 1 + random.Next(3); left > 0; left--) history.Step(db);
                    if (together) Assert.True(random.Next(3) == 0 ? db.Rollback() : db.Commit());
                    Same($"write {i}", db, Vault, Other);
                }
            }
            finally
            {
                Volatile.Write(ref stop, 1);
                askers.ForEach(t => t.Join());
            }
            Assert.Empty(errors);
            Assert.True(asked > writes, $"{asked} asked");
        }
    }
}
