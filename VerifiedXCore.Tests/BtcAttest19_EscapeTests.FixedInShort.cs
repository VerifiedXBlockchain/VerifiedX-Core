using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What the transactions of a withdrawal fixed on coins say is kept in short beside its row (<see cref="FixedWithdrawal"/>). A block that
    /// looks through all of a vault's, or every vault's exit parts and sweeps, reads that; a row with its transactions is read only
    /// when its own coins or fee are the matter. What is fixed is the same.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        private static string Json(object? of) => Newtonsoft.Json.JsonConvert.SerializeObject(of);
        private static ILiteCollection<BsonDocument> StoredWithdrawals => BtcAttestStore.Db.GetCollection(BtcAttestStore.Withdrawals);

        private static ILiteCollection<FixedFigures> KeptInShort => BtcAttestStore.Db.GetCollection<FixedFigures>(FixedFigures.Collection);
        private static FixedFigures InShort(VaultWithdrawalRow row) => KeptInShort.FindById(row.Ref);

        /// <summary>What is kept is what every row fixed on coins says in full, and nothing of any other; read in short, a vault's are its fixed ones.</summary>
        private static void EveryRowSaysTheSameInShort(string uid)
        {
            Assert.Equal(BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Pinned).OrderBy(r => r.Ref, StringComparer.Ordinal).Select(r => Json(FixedFigures.Of(r))),
                KeptInShort.FindAll().OrderBy(f => f.Ref, StringComparer.Ordinal).Select(f => Json(f)));
            Assert.Equal(BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).OrderBy(r => r.Ref, StringComparer.Ordinal).Select(r => Json(FixedWithdrawal.Of(r))),
                FixedWithdrawal.OfVault(uid).OrderBy(r => r.Ref, StringComparer.Ordinal).Select(r => Json(r)));
        }

        private static VaultPin PinnedAgain(VaultPin pin, bool release = false, bool dead = false) => new()
        {
            Txid = new string('b', 64), Inputs = pin.Inputs.ToList(), FeeRate = pin.FeeRate, FeeSats = pin.FeeSats, DestinationSats = pin.DestinationSats,
            PinnedAtVfxHeight = pin.PinnedAtVfxHeight, IsRelease = release, Dead = dead,
        };

        /// <summary>
        /// The rows without anything kept in short, as where that could not be worked out; or after a start, what is kept having gone
        /// stale before it: a release that does not know it wrote the rows meanwhile.
        /// </summary>
        private static void AsAnotherReleaseLeftThem(bool started)
        {
            if (!started)
            {
                KeptInShort.DeleteAll();
                FixedFigures.NoteAllWorkedOut(false);
            }
            else
            {
                var stale = KeptInShort.FindAll().ToList();
                KeptInShort.Delete(stale[0].Ref);
                foreach (var says in stale.Skip(1))
                {
                    (says.Transactions, says.Pays, says.Coins, says.MovingSince, says.NewestAt) = (7, 999, new List<string> { "elsewhere:0" }, 0, 0);
                    KeptInShort.Update(says);
                }
                KeptInShort.Insert(new FixedFigures { Ref = "gone|since", Pays = 1 });
                VerifiedXCore.Data.DbContext.CloseDB();
                VerifiedXCore.Data.DbContext.Initialize();
            }
            BtcAttestStore.NoteWritten();
        }

        /// <summary>
        /// Sixty stopped withdrawals of fifty coins, and three whose coins pay a request: a block with a request nothing can pay, one with
        /// the request those three pay, and the block that tries the waiting ones again read a few rows with their transactions. The
        /// request is fixed on the coins that reading every row whole gives, and the block counts as much, whatever release saved the rows.
        /// </summary>
        [Theory]
        [InlineData("this release")]
        [InlineData("nothing kept")]
        [InlineData("another release, and a start since")]
        public async Task ABlock_ReadsTheTransactionsOfTheWithdrawalsWhoseCoinsItTakes_AndNotOfEveryFixedOne(string savedBy)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 5;
                await Start();
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = (0, 0);
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                        // holds the only large coin
                while (Tip % BtcAttestRules.TakeRetryBlocks is > 10 or < 1) await Apply(Tip + 1);
                const int many = 60;
                StoppedWithdrawals(vault.Uid, many);
                StoppedWithdrawals(vault.Uid, 3, sats: 20_000, tag: "pays", coins: 2);
                // One was given up, after two transactions that a reorganisation took: the block counts those three too.
                var given = BtcAttestStore.Withdrawal($"held-0|{vault.Uid}")!;
                given.Pins.InsertRange(0, Enumerable.Range(0, 2).Select(_ => PinnedAgain(given.Pins[0], dead: true)));
                given.Pins.Add(PinnedAgain(given.Pins[^1], release: true));
                BtcAttestStore.SaveWithdrawal(given);
                do await Apply(Tip + 1);
                while (BtcAttestStore.WithdrawalsWithCoinsToNote(1).Count > 0);
                EveryRowSaysTheSameInShort(vault.Uid);
                if (savedBy != "this release") AsAnotherReleaseLeftThem(started: savedBy == "another release, and a start since");
                var inShort = savedBy != "nothing kept";

                var counts = CountedAttestStore.Install();
                async Task<long> WholeRowsOf(params VfxTx[] txs)
                {
                    counts.Reset();
                    await Apply(Tip + 1, txs);
                    return counts.WithTransactions;
                }
                var unpayable = Request(vault.Uid, 0.02M, feeRate: 20);
                var read = await WholeRowsOf(unpayable);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(unpayable, vault.Uid).State);
                Assert.True(inShort ? read < 5 : read >= many, $"{read} rows with their transactions for one nothing can pay");
                Assert.Equal(many + 3 + 1 + 3 + (many * 50 + 3 * 2 + 1 + 3 * 50) / BtcWithdrawals.HeldCoinsPerUnit, BtcWithdrawals.HeldRowsUsedForTests);

                var payable = Request(vault.Uid, 0.0009M, feeRate: 10);
                Globals.CoinsInValueOrderHeight = long.MaxValue;
                var fromAll = BtcCanonicalWithdrawal.BuildTaking(vault.Uid, ScriptOf(BtcDest).ToHex(), 90_000, 10, Tip + 1, out _, out var why);
                Assert.True(fromAll != null, why);
                Globals.CoinsInValueOrderHeight = 0;
                read = await WholeRowsOf(payable);
                Assert.Equal(fromAll!.TxHex, Row(payable, vault.Uid).Pins.Single().TxHex);
                Assert.All(fromAll.Inputs, o => Assert.StartsWith("pays-", BtcAttestStore.Coin(o)!.PinnedToRef));
                Assert.True(inShort ? read < 15 : read >= many, $"{read} rows with their transactions for one that three others pay");

                await AdvanceTo((Tip / BtcAttestRules.TakeRetryBlocks + 1) * BtcAttestRules.TakeRetryBlocks - 1);
                read = await WholeRowsOf();
                Assert.True(inShort ? read < 10 : read >= many, $"{read} rows with their transactions to try the waiting one again");
                Assert.Equal(VaultWithdrawalState.Waiting, Row(unpayable, vault.Uid).State);
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// A request past its window is kept while a withdrawal that pays less is still moving, which every block's start asks of the
        /// vault's fixed ones: of forty, none is read with its transactions.
        /// </summary>
        [Fact]
        public async Task ARequestKeptPastItsWindow_IsKeptWithoutReadingTheTransactionsOfTheFixedOnes()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = (int)VBTCWithdrawalRequest.EXPIRY_BLOCKS + 100;
                await Start();
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = (0, 0);
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                        // holds the only large coin
                StoppedWithdrawals(vault.Uid, 40, pinnedAt: Tip);
                var request = await Mine(Request(vault.Uid, 0.02M, feeRate: 20));
                var last = Row(request, vault.Uid).RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS;
                await AdvanceTo(last + 3);
                Assert.NotEqual(0, (Tip + 1) % BtcAttestRules.TakeRetryBlocks);
                var counts = CountedAttestStore.Install();
                await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(request, vault.Uid).State);
                Assert.InRange(counts.Documents(BtcAttestStore.Withdrawals), 40, 200);                       // what each says in short
                Assert.True(counts.WithTransactions < 10, $"{counts.WithTransactions} rows with their transactions");
                await AdvanceTo(Tip + 100 + BtcAttestRules.TakeRetryBlocks);
                Assert.Equal(VaultWithdrawalState.Expired, Row(request, vault.Uid).State);
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// Every 30th block raises the fees of the stopped exit parts and sweeps: found among forty withdrawals that are neither, and only
        /// those whose turn it is and that may still be raised are read with their transactions. The same are raised, by as much,
        /// whatever release saved the rows and without the index.
        /// </summary>
        [Theory]
        [InlineData("this release")]
        [InlineData("nothing kept")]
        [InlineData("another release, and a start since")]
        [InlineData("this release, without the index")]
        [InlineData("this release, one row's figures not written after it")]
        public async Task TheFeesRaisedByRule_AreFoundWithoutReadingEveryFixedWithdrawal(string savedBy)
        {
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 10;
                await Start();
                await AdvanceTo(BtcWithdrawals.SweepStuckBlocks + 1);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var another = await CreateVault(Tip + 1, keyHolders: Signers);
                StoppedWithdrawals(vault.Uid, 40);
                await AdvanceTo((Tip / BtcAttestRules.TakeRetryBlocks + 1) * BtcAttestRules.TakeRetryBlocks - 1);
                var cap = BtcCanonicalWithdrawal.MaxFeeRate;
                void ByRule(string uid, string tag, long rate, long pinnedAt, bool sweep = false, Action<VaultWithdrawalRow>? shape = null)
                {
                    StoppedWithdrawals(uid, 1, sats: 10_000_000, rate: rate, pinnedAt: pinnedAt, tag: tag, coins: 2);
                    var row = BtcAttestStore.Withdrawal($"{tag}-0|{uid}")!;
                    (row.IsBridgeExit, row.IsSweep, row.AmountSats) = (!sweep, sweep, 20_000_000);
                    shape?.Invoke(row);
                    BtcAttestStore.SaveWithdrawal(row);
                }
                ByRule(vault.Uid, "due", 10, 1);
                ByRule(another.Uid, "duetoo", 3, 1, shape: r => r.Pins.AddRange(Enumerable.Range(0, 20).Select(_ => PinnedAgain(r.Pins[0], dead: true))));    // dead ones do not count
                ByRule(another.Uid, "sweep", 5, 1, sweep: true);
                ByRule(vault.Uid, "fresh", 10, Tip);
                ByRule(vault.Uid, "raisedsince", 10, 1, shape: r => { r.Pins.Add(PinnedAgain(r.Pins[0])); (r.Pins[1].FeeRate, r.Pins[1].PinnedAtVfxHeight) = (15, Tip); });   // by its holder, less than double
                ByRule(vault.Uid, "highest", cap / 2 + 1, 1);
                ByRule(vault.Uid, "mostraised", 10, 1, shape: r => r.Pins.AddRange(Enumerable.Range(1, BtcWithdrawals.MaxPins - 1).Select(_ => PinnedAgain(r.Pins[0]))));
                // The next fee, 20 sat/vB on two coins, would leave less than an output, or than the holder asked for at least; or just that much.
                var fee = 20 * BtcCanonicalWithdrawal.VSize(2);
                for (var i = 0; i < 15; i++)
                {
                    ByRule(vault.Uid, $"toosmall{i}", 10, 1, shape: r => r.AmountSats = fee + BtcCanonicalWithdrawal.DustSats - 1);
                    ByRule(another.Uid, $"belowleast{i}", 10, 1, shape: r => (r.ShortfallShareSats, r.MinPayoutShareSats) = (1_000, 20_000_000 - 1_000 - fee + 1));
                }
                ByRule(vault.Uid, "evenleast", 10, 1, shape: r => (r.ShortfallShareSats, r.MinPayoutShareSats) = (1_000, 20_000_000 - 1_000 - fee));
                ByRule(vault.Uid, "evensmall", 10, 1, shape: r => r.AmountSats = fee + BtcCanonicalWithdrawal.DustSats);
                var inShort = savedBy != "nothing kept";
                if (!savedBy.StartsWith("this release")) AsAnotherReleaseLeftThem(started: savedBy == "another release, and a start since");
                if (savedBy.EndsWith("not written after it"))
                {
                    var due = BtcAttestStore.Withdrawal($"due-0|{vault.Uid}")!;
                    due.Pins[0].PinnedAtVfxHeight = Tip;
                    BtcAttestStore.SaveWithdrawal(due);
                    due.Pins[0].PinnedAtVfxHeight = 1;
                    FixedFigures.FailBetweenForTests = () => throw new System.IO.IOException("disk full");
                    Assert.Throws<System.IO.IOException>(() => BtcAttestStore.SaveWithdrawal(due));
                    FixedFigures.FailBetweenForTests = null;
                }
                var before = BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Pinned).ToDictionary(r => r.Ref, r => r.Pins.Count);

                var counts = CountedAttestStore.Install();
                if (savedBy.EndsWith("without the index")) Assert.True(StoredWithdrawals.DropIndex(FixedWithdrawal.RaisedByRuleIndexName));
                counts.Reset();
                await Apply(Tip + 1);
                var (read, whole, coinsRead) = (counts.Documents(BtcAttestStore.Withdrawals), counts.WithTransactions, counts.Documents(BtcAttestStore.Coins));
                Assert.Equal(new[] { ("due", 20L), ("duetoo", 6L), ("evenleast", 20L), ("evensmall", 20L), ("sweep", 10L) }, BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Pinned)
                    .Where(r => r.Pins.Count != before[r.Ref]).Select(r => (r.RequestHash[..^2], r.Pins[^1].FeeRate)).OrderBy(r => r.Item1, StringComparer.Ordinal));
                foreach (var raised in BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Pinned).Where(r => r.Pins.Count != before[r.Ref]))
                {
                    Assert.Equal(Json(FixedFigures.Of(raised)), Json(InShort(raised)));
                    Assert.Equal((raised.Pins[0].Inputs.Count, raised.Pins[^1].FeeRate * BtcCanonicalWithdrawal.VSize(2), Tip), (raised.Pins[^1].Inputs.Intersect(raised.Pins[0].Inputs).Count(), raised.Pins[^1].FeeSats, raised.Pins[^1].PinnedAtVfxHeight));
                }
                if (inShort) Assert.True(whole <= 5 * 3, $"{whole} rows with their transactions");               // each as it is raised, and as it is saved
                Assert.True(read < (inShort ? 60 : 100) && coinsRead <= 5 * 2 * 2, $"{read} withdrawals and {coinsRead} coins read");
            }
            finally { BtcAttestRules.StuckPinBlocksOverride = null; }
        }

        /// <summary>
        /// Forty exit parts past their time whose fee the rule can still raise, and two it cannot: a request gets the coins of one of
        /// those two, and one nothing can pay waits. What stops each of the forty from being taken is told without its transactions being read.
        /// </summary>
        [Fact]
        public async Task ExitPartsThatMayStillBeRaised_AreLookedThroughWithoutReadingTheirTransactions()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitPartTakeoverHeight);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 5;
                await Start();
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitPartTakeoverHeight) = (0, 0, 1);
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                        // holds the only large coin
                void Exit(string tag, long amount, long least)
                {
                    StoppedWithdrawals(vault.Uid, 1, sats: 30_000, rate: 10, tag: tag, coins: 2);
                    var part = BtcAttestStore.Withdrawal($"{tag}-0|{vault.Uid}")!;
                    (part.IsBridgeExit, part.AmountSats, part.MinPayoutShareSats) = (true, amount, least);
                    BtcAttestStore.SaveWithdrawal(part);
                }
                while (Tip % BtcAttestRules.TakeRetryBlocks is > 10 or < 1) await Apply(Tip + 1);
                var next = 20 * BtcCanonicalWithdrawal.VSize(2);
                for (var i = 0; i < 40; i++) Exit($"a{i}", 50_000, i % 2 == 0 ? 0 : 50_000 - next);
                Exit("small", next + BtcCanonicalWithdrawal.DustSats - 1, 0);
                Exit("least", 50_000, 50_000 - next + 1);
                do await Apply(Tip + 1);
                while (BtcAttestStore.WithdrawalsWithCoinsToNote(1).Count > 0);
                Assert.True(Tip % BtcAttestRules.TakeRetryBlocks is > 0 and < BtcAttestRules.TakeRetryBlocks - 3);   // no block that raises them yet

                var counts = CountedAttestStore.Install();
                var unpayable = Request(vault.Uid, 0.02M, feeRate: 45);
                var payable = Request(vault.Uid, 0.0005M, feeRate: 45);
                await Apply(Tip + 1, unpayable);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(unpayable, vault.Uid).State);
                Assert.True(counts.WithTransactions < 5, $"{counts.WithTransactions} rows with their transactions for one nothing can pay");
                counts.Reset();
                await Apply(Tip + 1, payable);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(payable, vault.Uid).State);
                Assert.All(Row(payable, vault.Uid).Pins.Single().Inputs, o => Assert.Matches("^(small|least)", BtcAttestStore.Coin(o)!.PinnedToRef));
                Assert.True(counts.WithTransactions < 15, $"{counts.WithTransactions} rows with their transactions for one that two others pay");
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitPartTakeoverHeight) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// An exit part that can be raised no further gives up the coins of its newest transaction, and the block counts the read of those:
        /// as many with an earlier transaction on thirty others. One with a coin that is no longer there gives up neither.
        /// </summary>
        [Fact]
        public async Task AnExitPart_IsToldByTheCoinsOfItsNewestTransaction_AndNotOfItsEarlierOnes()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitPartTakeoverHeight);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 5;
                await Start();
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitPartTakeoverHeight) = (0, 0, 1);
                var (plain, earlier, gone) = (await CreateVault(H1 + 1, keyHolders: Signers), await CreateVault(H1 + 2, keyHolders: Signers), await CreateVault(H1 + 3, keyHolders: Signers));
                foreach (var vault in new[] { plain, earlier, gone })
                {
                    await Deposit(vault.Script, 50_000_000);
                    await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                    // holds the only large coin
                }
                while (Tip % BtcAttestRules.TakeRetryBlocks is > 10 or < 1) await Apply(Tip + 1);
                foreach (var vault in new[] { plain, earlier, gone })
                {
                    StoppedWithdrawals(vault.Uid, 1, sats: 30_000, rate: 10, tag: "part", coins: 2);
                    var part = BtcAttestStore.Withdrawal($"part-0|{vault.Uid}")!;
                    (part.IsBridgeExit, part.AmountSats) = (true, 20 * BtcCanonicalWithdrawal.VSize(2) + BtcCanonicalWithdrawal.DustSats - 1);
                    if (vault == earlier)
                    {
                        part.Pins.Insert(0, PinnedAgain(part.Pins[0]));
                        part.Pins[0].Inputs = Enumerable.Range(0, 30).Select(i => $"{i:x64}:0").ToList();
                    }
                    BtcAttestStore.SaveWithdrawal(part);
                    if (vault != gone) continue;
                    var orphaned = BtcAttestStore.Coin(part.Pins[0].Inputs[0])!;
                    orphaned.Status = VaultCoinStatus.Orphaned;
                    BtcAttestStore.SaveCoin(orphaned, null);
                }
                do await Apply(Tip + 1);
                while (BtcAttestStore.WithdrawalsWithCoinsToNote(1).Count > 0);

                async Task<(VaultWithdrawalState, long)> Asked(string uid)
                {
                    var request = Request(uid, 0.0002M, feeRate: 45);
                    await Apply(Tip + 1, request);
                    return (Row(request, uid).State, BtcWithdrawals.PinBudgetUsedForTests);
                }
                var (state, counted) = await Asked(plain.Uid);
                Assert.Equal(VaultWithdrawalState.Pinned, state);
                Assert.True(counted > 2, $"{counted} counted");
                Assert.Equal((VaultWithdrawalState.Pinned, counted), await Asked(earlier.Uid));
                Assert.Equal(VaultWithdrawalState.Waiting, (await Asked(gone.Uid)).Item1);
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitPartTakeoverHeight) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// Through the life of a withdrawal, what is kept in short is what its row says: fixed, raised, taken over, given up, paid (nothing is
        /// kept then), fixed again when a Bitcoin reorganisation drops the payment, a block's writes taken back, the state wiped and a
        /// snapshot copied back. What is read of the row besides stands before its transactions. None of it is in a state commitment.
        /// </summary>
        [Fact]
        public async Task WhatARowSaysInShort_IsWhatItSaysInFull_AfterEverythingThatHappensToIt()
        {
            var prior = Globals.CoinsInValueOrderHeight;
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 5;
                await Start();
                Globals.CoinsInValueOrderHeight = 0;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 500_000);
                void Same() => EveryRowSaysTheSameInShort(vault.Uid);

                var slow = await Mine(Request(vault.Uid, 0.002M, feeRate: 5));
                Same();
                var stored = StoredWithdrawals.FindById(Row(slow, vault.Uid).Ref).Keys.ToList();
                foreach (var asked in FixedWithdrawal.ReadOfARow) Assert.InRange(stored.IndexOf(asked), 0, stored.IndexOf(nameof(VaultWithdrawalRow.Pins)) - 1);
                await Apply(Tip + 1);
                Same();
                await Mine(Bump(vault.Uid, slow.Hash, 10));
                Assert.Equal((2, 10L), (InShort(Row(slow, vault.Uid)).LivePayments, InShort(Row(slow, vault.Uid)).Pays));
                Same();

                await AdvanceTo(Tip + 6);
                var fast = await Mine(Request(vault.Uid, 0.0025M, feeRate: 40));
                Assert.Equal(VaultWithdrawalState.Pinned, Row(fast, vault.Uid).State);
                Same();
                var given = await Mine(Release(vault.Uid, fast.Hash, 90));
                Assert.Equal((1, 2), (InShort(Row(fast, vault.Uid)).LivePayments, InShort(Row(fast, vault.Uid)).Transactions));
                Same();

                var paidAt = await Confirm(Row(fast, vault.Uid).Pins[0]);
                Assert.Equal(VaultWithdrawalState.Settled, Row(fast, vault.Uid).State);
                Same();
                await Reorganise(paidAt - 1);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(fast, vault.Uid).State);
                Same();
                await Apply(Tip + 1);
                Same();

                BtcAttestStore.Db.BeginTrans();
                var takenBack = Row(fast, vault.Uid);
                takenBack.Pins.ForEach(p => p.Dead = true);
                BtcAttestStore.SaveWithdrawal(takenBack);
                Assert.Null(InShort(takenBack).Pays);
                VerifiedXCore.Data.DbContext.Rollback("test", "a block's writes taken back");
                Assert.NotNull(InShort(takenBack).Pays);
                Same();

                // What is kept cannot be written after its row: the row is read whole from then on, and also when a later write of both is taken back.
                var before = InShort(Row(fast, vault.Uid));
                var changed = Row(fast, vault.Uid);
                changed.Pins.Add(new VaultPin { Txid = "later", Inputs = changed.Pins[^1].Inputs.ToList(), FeeRate = 200, PinnedAtVfxHeight = Tip });
                FixedFigures.FailBetweenForTests = () => throw new System.IO.IOException("disk full");
                Assert.Throws<System.IO.IOException>(() => BtcAttestStore.SaveWithdrawal(changed));
                FixedFigures.FailBetweenForTests = null;
                void ReadWhole() => Assert.Equal((200L, Json(before)), (FixedWithdrawal.OfVault(vault.Uid).Single(w => w.Ref == changed.Ref).Pays, Json(InShort(changed))));
                ReadWhole();
                BtcAttestStore.Db.BeginTrans();
                takenBack = Row(fast, vault.Uid);
                takenBack.Pins[^1].FeeRate = 300;
                BtcAttestStore.SaveWithdrawal(takenBack);
                Assert.Equal(300, InShort(takenBack).Pays);
                VerifiedXCore.Data.DbContext.Rollback("test", "a block's writes taken back");
                ReadWhole();
                changed.Pins.RemoveAt(changed.Pins.Count - 1);
                BtcAttestStore.SaveWithdrawal(changed);
                Same();

                string Commitment() => VerifiedXCore.Services.CheckpointCommitment.Compute(Tip, "p").Commitment;
                var (committed, kept) = (Commitment(), KeptInShort.FindAll().OrderBy(f => f.Ref, StringComparer.Ordinal).Select(f => Json(f)).ToList());
                await VerifiedXCore.Services.StateSnapshotService.UpdateCycleAsync(Tip);
                var slot = VerifiedXCore.Services.StateSnapshotService.GetSlots().Single(x => x.Height == Tip);
                VerifiedXCore.Utilities.BlockRollbackUtility.WipeChainDerivedState();
                Assert.Equal(0, KeptInShort.Count());
                Assert.True(VerifiedXCore.Services.StateSnapshotService.RestoreSlotToLive(slot.SlotId));
                Same();
                Assert.Equal(kept, KeptInShort.FindAll().OrderBy(f => f.Ref, StringComparer.Ordinal).Select(f => Json(f)));
                Assert.NotEmpty(kept);
                Assert.Equal(committed, Commitment());
                KeptInShort.DeleteAll();
                Assert.Equal(committed, Commitment());
            }
            finally
            {
                FixedFigures.FailBetweenForTests = null;
                Globals.CoinsInValueOrderHeight = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// Read in short, a vault's fixed withdrawals are those its rows give, for every UID that asks and every shape a row can have: no live
        /// transaction, none at all, coins of two keys, no destination, a UID too long to key, two UIDs the database compares as one. They come
        /// in the order of the rows, also where only some have anything kept.
        /// </summary>
        [Theory]
        [InlineData("this release")]
        [InlineData("nothing kept")]
        [InlineData("another release, and a start since")]
        public async Task EveryFixedWithdrawalOfAVault_IsReadInShort_AsItsRowSays(string savedBy)
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var uids = new[] { vault.Uid, vault.Uid.ToUpperInvariant(), new string('v', 230), new string('v', 230) + "w", "other:1" };
            var shapes = new Action<VaultWithdrawalRow>[]
            {
                _ => { },
                r => r.Pins.Clear(),
                r => r.Pins.ForEach(p => p.Dead = true),
                r => r.Pins[^1].IsRelease = true,
                r => (r.IsBridgeExit, r.Pins[^1].Inputs) = (true, new List<string> { "again:0", "again:1" }),
                r => (r.IsSweep, r.Pins[^1].FeeRate) = (true, 0),
                r => r.State = VaultWithdrawalState.Waiting,
                r => (r.CoinSats, r.CoinHeights, r.CoinsKeyScriptHex) = (new List<long> { 5, 6 }, new List<long> { 7, 8 }, "51"),
                r => r.DestinationScriptHex = "",
                r => r.DestinationScriptHex = null!,
            };
            for (var u = 0; u < uids.Length; u++)
                for (var s = 0; s < shapes.Length; s++)
                {
                    var row = new VaultWithdrawalRow
                    {
                        Ref = $"r{s}|{u}", RequestHash = $"r{s}", SmartContractUID = uids[u], FeeRate = 3 + s, RequestVfxHeight = 40 + s, State = VaultWithdrawalState.Pinned,
                        Pins = Enumerable.Range(0, 3).Select(p => new VaultPin
                        {
                            Txid = $"{u}{s}{p}", TxHex = "00", Inputs = p == 1 ? new List<string> { "dead:0" } : new List<string> { "a:0", "b:1" }, Dead = p == 1,
                            FeeRate = 4 << p, FeeSats = 100 + p, ChangeSats = 7 * p, PinnedAtVfxHeight = 50 + 10 * p,
                        }).ToList(),
                        AmountSats = 900 + s, ShortfallShareSats = 40, MinPayoutShareSats = 30 + s, DestinationScriptHex = "52",
                    };
                    shapes[s](row);
                    BtcAttestStore.SaveWithdrawal(row);
                }
            if (savedBy != "this release") AsAnotherReleaseLeftThem(started: savedBy == "another release, and a start since");
            void AsTheRowsSay() => Assert.All(uids.Append("").Append("nobody:1"), uid =>
                Assert.Equal(BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned).Select(r => Json(FixedWithdrawal.Of(r))), FixedWithdrawal.OfVault(uid).Select(r => Json(r))));
            AsTheRowsSay();
            Assert.Equal(9, FixedWithdrawal.OfVault(uids[2]).Count);
            for (var u = 0; u < uids.Length; u++)
                for (var s = 0; s < shapes.Length; s += 3) KeptInShort.Delete($"r{s}|{u}");
            AsTheRowsSay();
            FixedWithdrawal Shape(int s) => FixedWithdrawal.OfVault(uids[2]).Single(w => w.Ref.StartsWith($"r{s}|"));
            var plain = Shape(0);
            Assert.Equal((3, 5, 2, 50L, 16L), (plain.Says.Transactions, plain.Says.CoinsNamed, plain.Says.LivePayments, plain.Says.FirstAt, plain.Pays));
            Assert.Equal((70L, 102L, 14L, 70L), (plain.Says.NewestAt, plain.Says.NewestFeeSats, plain.Says.NewestChangeSats, plain.Says.MovingSince));
            Assert.Equal((uids[2], "52", 860L, 30L, false, false), (plain.SmartContractUID, plain.DestinationScriptHex, plain.PayableSats, plain.MinPayoutShareSats, plain.IsBridgeExit, plain.IsSweep));
            Assert.Equal(new[] { "a:0", "b:1" }, plain.Coins);
            Assert.Equal(plain.Coins, plain.NewestCoins);
            Assert.Equal((0, null, null), (Shape(1).Says.Transactions, Shape(1).Says.FirstAt, Shape(1).Pays));
            Assert.Equal((3, 0, null), (Shape(2).Says.Transactions, Shape(2).Says.LivePayments, Shape(2).Pays));
            Assert.Equal((1, 16L, 50L), (Shape(3).Says.LivePayments, Shape(3).Pays, Shape(3).Says.MovingSince));
            Assert.Equal((true, "again:0 again:1", "a:0 again:0 again:1 b:1"), (Shape(4).IsBridgeExit, string.Join(" ", Shape(4).NewestCoins), string.Join(" ", Shape(4).Coins.OrderBy(c => c, StringComparer.Ordinal))));
            Assert.Equal((true, 8L), (Shape(5).IsSweep, Shape(5).Pays));                                      // its row's rate, where the transaction has none
            Assert.Equal(BtcAttestStore.WithdrawalsInState(VaultWithdrawalState.Pinned).Where(r => r.IsBridgeExit || r.IsSweep).Select(r => Json(FixedWithdrawal.Of(r))).OrderBy(r => r, StringComparer.Ordinal),
                FixedWithdrawal.RaisedByRule().Select(r => Json(r)).OrderBy(r => r, StringComparer.Ordinal));
        }
    }
}
