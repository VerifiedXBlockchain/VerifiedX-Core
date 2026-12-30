using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A Bitcoin report's coins, and the payments it leaves to be kept, are written in groups of one database transaction each
    /// (BtcAttestStore.CoinsTogether, NewPayments): every row as written one by one, whatever the groups' size, seen by nobody before it is
    /// committed, and after a failure what one by one leaves.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        private sealed record Holding(string Uid, NBitcoin.Script Script);

        private async Task<List<Holding>> VaultsWithFreeCoins(int vaults, int coinsEach)
        {
            var made = new List<Holding>();
            for (var v = 0; v < vaults; v++)
            {
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                made.Add(new Holding(vault.Uid, vault.Script));
            }
            await MineAndReport(Pay(null, made.SelectMany(v => Enumerable.Range(0, coinsEach).Select(n => (v.Script, OneCoin + n))).ToArray()));
            return made;
        }

        private static List<VaultCoinRow> Free(string vault) => BtcAttestStore.CoinsOf(vault).Where(c => c.Status == VaultCoinStatus.Unspent)
            .OrderBy(c => c.ValueSats).ThenBy(c => c.CreatedInHeight).ThenBy(c => c.Outpoint, StringComparer.Ordinal).ToList();

        private static IDisposable WrittenTogether(int? rows)
        {
            BtcAttestStore.WrittenTogetherForTests = rows;
            return new PutBack(() => (BtcAttestStore.WrittenTogetherForTests, BtcAttestStore.BeforeCommitForTests) = (null, null));
        }

        /// <summary>
        /// Random histories over several vaults: transactions that spend coins of many of them, free, held or made in the same Bitcoin block,
        /// that pay what a withdrawal is owed, that a rewind drops and Bitcoin confirms again, with little room to match them in now and then.
        /// Written one by one, in small groups, and by a node that knows little: the same rows after every block.
        /// </summary>
        [Theory]
        [MemberData(nameof(HistoriesWrittenTogether))]
        public async Task ReportsOverManyVaults_LeaveTheSameRowsAfterEveryBlock_HoweverTheirWritesAreGrouped(int seed)
        {
            var prior = SettingsNow();
            using var rules = ClosesInTurns(inTurns: seed % 2 == 0, units: null);
            using var together = WrittenTogether(null);
            BtcAttestRules.ExitReopenBurialBlocksOverride = 2;
            try
            {
                await Start();
                if (BlockchainData.GetBlockByHeight(0) == null)
                    BlockData.GetBlocks().Insert(new VerifiedXCore.Models.Block { Height = 0, Hash = "genesis-" + Guid.NewGuid().ToString("N"), Transactions = new List<VfxTx>() });
                await BeginRecording();
                var rng = new Random(seed);
                var vaults = await VaultsWithFreeCoins(4, 4);
                foreach (var vault in vaults) await Mine(Transfer(vault.Uid, 0.0012M));
                var asked = new List<(string Vault, VfxTx Request)>();
                var (keptTogether, droppedAgain) = (0, 0);
                var onTheBranch = new List<(long Height, BtcTx[] Txs)>();
                for (var step = 0; step < 18; step++)
                {
                    BtcWithdrawals.ReportBudgetForTests = rng.Next(3) switch { 0 => null, 1 => 1 + rng.Next(12), _ => 12 + rng.Next(60) };
                    var kind = rng.Next(100);
                    if (kind < 25)
                    {
                        var vault = vaults[rng.Next(vaults.Count)].Uid;
                        var request = RequestTx(vault, (15_000 + 5_000 * rng.Next(3)) / 100_000_000M, note: $"{step}");
                        var (ok, _) = await Verify(request, Tip + 1);
                        await Apply(Tip + 1, ok ? new[] { request } : Array.Empty<VfxTx>());
                        if (ok) asked.Add((vault, request));
                    }
                    else if (kind < 38 && onTheBranch.Count > 0)
                    {
                        // Bitcoin drops the last blocks, and confirms their transactions again in others.
                        var from = onTheBranch.Count - 1 - rng.Next(Math.Min(2, onTheBranch.Count));
                        var dropped = onTheBranch.Skip(from).ToList();
                        onTheBranch.RemoveRange(from, dropped.Count);
                        await Reorganise(dropped[0].Height - 1);
                        foreach (var (_, txs) in dropped)
                        {
                            if (rng.Next(4) == 0) break;
                            var before = vaults.Sum(v => BtcAttestStore.PaymentsOf(v.Uid).Count(p => p.Dropped));
                            onTheBranch.Add((await MineAndReport(txs), txs));
                            if (vaults.Sum(v => BtcAttestStore.PaymentsOf(v.Uid).Count(p => p.Dropped)) < before) droppedAgain++;
                        }
                    }
                    else
                    {
                        var coins = vaults.SelectMany(v => BtcAttestStore.CoinsOf(v.Uid).Where(c => c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned))
                            .OrderBy(c => c.ValueSats).ThenBy(c => c.CreatedInHeight).ThenBy(c => c.Outpoint, StringComparer.Ordinal).OrderBy(_ => rng.Next()).ToList();
                        var txs = new List<BtcTx>();
                        for (var t = 1 + rng.Next(4); t > 0 && coins.Count > 0; t--)
                        {
                            var owed = asked.Select(a => Row(a.Request, a.Vault)).Where(r => coins.Any(c => c.SmartContractUID == r.SmartContractUID)
                                && r.State is VaultWithdrawalState.Waiting or VaultWithdrawalState.Pinned or VaultWithdrawalState.Held).ToList();
                            if (owed.Count > 0 && rng.Next(3) == 0)
                            {
                                // What one of them is owed, paid with coins of its vault, the change back to it.
                                var row = owed[rng.Next(owed.Count)];
                                var by = coins.Where(c => c.SmartContractUID == row.SmartContractUID).Take(1 + rng.Next(2)).ToList();
                                coins.RemoveAll(by.Contains);
                                txs.Add(PaymentOf(by.Select(c => c.Outpoint), by.Sum(c => c.ValueSats), vaults.Single(v => v.Uid == row.SmartContractUID).Script, row.AmountSats, feeSats: 1_000));
                                continue;
                            }
                            // In turns mostly of one vault: one that spends coins of several is not kept for a later withdrawal.
                            var ofOne = seed % 2 == 0 && rng.Next(4) > 0;
                            var spent = coins.Where(c => !ofOne || c.SmartContractUID == coins[0].SmartContractUID).Take(1 + rng.Next(7)).ToList();
                            coins.RemoveAll(spent.Contains);
                            var total = spent.Sum(c => c.ValueSats);
                            var outputs = new List<(NBitcoin.Script, long)> { (rng.Next(3) == 0 ? Destination : Elsewhere(), 10_000) };
                            var back = rng.Next(2) == 0 && total > 40_000;
                            if (back) outputs.Add((vaults[rng.Next(vaults.Count)].Script, total - 30_000));
                            var tx = Pay(spent.Select(c => At(c.Outpoint)), outputs.ToArray());
                            txs.Add(tx);
                            if (back && rng.Next(2) == 0) txs.Add(Pay(new[] { new OutPoint(tx.GetHash(), 1) }, (Elsewhere(), total - 32_000)));   // made and spent in one report
                        }
                        if (rng.Next(3) == 0) txs.Add(Pay(null, vaults.Select(v => (v.Script, OneCoin + rng.Next(100))).ToArray()));
                        if (txs.Count == 0) { await Apply(Tip + 1); continue; }
                        var kept = vaults.Sum(v => BtcAttestStore.PaymentsOf(v.Uid).Count);
                        onTheBranch.Add((await MineAndReport(txs.ToArray()), txs.ToArray()));
                        keptTogether = Math.Max(keptTogether, vaults.Sum(v => BtcAttestStore.PaymentsOf(v.Uid).Count) - kept);
                    }
                }
                if (Environment.GetEnvironmentVariable("VFX_BTC_FUZZ_SEEDS") == null) // these are chosen to be broad
                {
                    Assert.True(keptTogether >= 3, $"seed {seed}: no report left three payments to be kept");
                    Assert.True(droppedAgain > 0, $"seed {seed}: no payment was dropped and confirmed again");
                    Assert.Contains(asked, a => Row(a.Request, a.Vault).State == VaultWithdrawalState.Settled);
                }

                var blocks = RecordedBlocks!;
                RecordedBlocks = null;
                Func<Task<string>> nothing = () => Task.FromResult("");
                foreach (var (size, knowingLittle) in new (int?, bool)[] { (0, false), (1, false), (2, false), (3, true) })
                {
                    var sized = blocks.Select(b => (b.Block, WithGroupsOf(size, b.Settings))).ToList();
                    var again = await ApplyAgain(sized, RecordedTipBefore, nothing, knowingLittle ? new Random(seed) : null);
                    var unlike = FirstDifference(blocks, RecordedStates, again.States);
                    Assert.True(unlike == null, $"seed {seed}: written {(size == 0 ? "one by one" : $"in groups of {size}")}, the blocks do not leave what they did in the run that made them, at {unlike}");
                }
            }
            finally
            {
                RecordedBlocks = null;
                BtcAttestRules.ExitReopenBurialBlocksOverride = null;
                Use(prior);
            }
        }

        /// <summary>The seeds run every time; VFX_BTC_FUZZ_SEEDS="first-last" draws others, for a wider run by hand.</summary>
        public static IEnumerable<object[]> HistoriesWrittenTogether() =>
            (Environment.GetEnvironmentVariable("VFX_BTC_FUZZ_SEEDS")?.Split('-').Select(int.Parse).ToArray() is { Length: 2 } range
                ? Enumerable.Range(range[0], range[1] - range[0] + 1) : new[] { 1, 3, 8, 10 }).Select(seed => new object[] { seed });

        private static BlockSettings WithGroupsOf(int? rows, BlockSettings settings)
        {
            var now = SettingsNow();
            try
            {
                Use(settings);
                BtcAttestStore.WrittenTogetherForTests = rows;
                return SettingsNow();
            }
            finally { Use(now); }
        }

        /// <summary>A payment out of each of 40 vaults in one Bitcoin block, whose report took a dozen transactions of the database for each vault: now a few for them all.</summary>
        [Theory]
        [InlineData(null, 1, 1)]
        [InlineData(15, 3, 3)]
        public async Task PaymentsOutOfManyVaults_AreWrittenInFewGroups(int? rows, int coinGroups, int paymentGroups)
        {
            const int count = 40;
            using var rules = ClosesInTurns(inTurns: true, units: null);
            await Start();
            var vaults = await VaultsWithFreeCoins(count, 1);
            using var together = WrittenTogether(rows);
            var written = new List<(int Coins, int Payments)>();
            BtcAttestStore.BeforeCommitForTests = () => written.Add((vaults.Count(v => Free(v.Uid).Count == 0), vaults.Sum(v => BtcAttestStore.PaymentsOf(v.Uid).Count)));
            await MineAndReport(vaults.Select(v => SpendOf(new[] { Free(v.Uid).Single().Outpoint })).ToArray());

            Assert.All(vaults, v => Assert.Single(BtcAttestStore.PaymentsOf(v.Uid)));
            Assert.All(vaults, v => Assert.Equal(0, BtcAttestStore.Total(v.Uid).HeldSats));
            var size = rows ?? BtcAttestStore.MostWrittenTogether;
            Assert.Equal(Enumerable.Range(1, coinGroups).Select(g => (Math.Min(count, g * size), 0))
                .Concat(Enumerable.Range(1, paymentGroups).Select(g => (count, Math.Min(count, g * size)))), written);
        }

        /// <summary>
        /// A further coin of a transaction that paid nothing open is matched again, and counted for the report's budget, only when something was
        /// written since the coin before it. When a group is written says nothing of that: the count is the same as one by one, or nodes and
        /// releases with other groups would match a full report's payments differently.
        /// </summary>
        [Theory]
        [InlineData(false)]                                                                                      // the further coin's withdrawal is held for the payment, which is written
        [InlineData(true)]                                                                                       // it is left for its turn: nothing to write, but the group is written before it
        public async Task WhatAReportCounts_IsTheSame_HoweverItsWritesAreGrouped(bool nothingWrittenBetween)
        {
            using var rules = ClosesInTurns(inTurns: true, units: 0);
            using var bookings = Bookings(!nothingWrittenBetween);
            await Start();
            async Task<long> Counted(int? rows)
            {
                var vault = await FixedOnCoinsOfTheirOwn(1, 1);
                await MineAndReport(Pay(vault.Script, 60_000));
                var (free, taken) = (Free(vault.Uid)[0].Outpoint, vault.First.Single());
                using (WrittenTogether(rows)) await MineAndReport(Pay(new[] { free, taken }.Select(At), (Destination, 10_000)));   // the withdrawal's destination, for another amount
                Assert.Equal(nothingWrittenBetween ? VaultWithdrawalState.Pinned : VaultWithdrawalState.Held, Row(vault.Requests.Single(), vault.Uid).State);
                Assert.Equal(2, Assert.Single(BtcAttestStore.PaymentsOf(vault.Uid)).Inputs.Count);
                return BtcWithdrawals.ReportBudgetUsedForTests;
            }
            // The first coin: matched, then the payment kept, one for it and each of its outputs and coins. The further one: its withdrawal asked, and when that was
            // written the payment matched again, to it.
            var expected = BtcWithdrawals.PinMatchCharge + (1 + 1 + 2) + BtcWithdrawals.PinMatchCharge + (nothingWrittenBetween ? 0 : BtcWithdrawals.PinMatchCharge + 1);
            Assert.Equal((expected, expected, expected), (await Counted(0), await Counted(1), await Counted(null)));
        }

        /// <summary>
        /// A write that fails half way leaves what it left one by one: the coins before it written, it and those after it not. A failure the
        /// report's data causes is one every node has, and they must be left alike.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(2)]
        [InlineData(null)]
        public async Task ACoinThatCannotBeWritten_LeavesThoseBeforeIt_AndNothingOfItself(int? rows)
        {
            using var rules = ClosesInTurns(inTurns: true, units: null);
            await Start();
            var vaults = await VaultsWithFreeCoins(4, 1);
            // A fifth, put before the last, whose stored amounts say it holds nothing: spending its coin is refused after the coin's own row is written.
            var held = DbContext.DB_BtcAttest.GetCollection(BtcAttestStore.HeldByKey);
            var others = held.FindAll().Select(d => d["_id"].AsString).ToHashSet();
            vaults.Insert(3, (await VaultsWithFreeCoins(1, 1)).Single());
            var wrong = held.FindAll().Select(d => d["_id"].AsString).Where(id => !others.Contains(id)).ToList();
            Assert.Equal(2, wrong.Count);                                                                        // its key's amount and the coins of that value
            foreach (var id in wrong) held.Delete(id);
            var report = ReportOf(Pay(vaults.Select(v => At(Free(v.Uid).Single().Outpoint)), (Elsewhere(), 100_000)));
            var before = StateOfCoins(vaults);

            using (WrittenTogether(rows)) Assert.Throws<InvalidOperationException>(() => BtcAttestApply.ApplyReport(report, Tip + 1));
            var after = StateOfCoins(vaults);
            Assert.All(new[] { 0, 1, 2 }, v => Assert.Equal((VaultCoinStatus.Spent, 0L, 0L), (Assert.Single(BtcAttestStore.CoinsOf(vaults[v].Uid)).Status, BtcAttestStore.Total(vaults[v].Uid).HeldSats, HeldSats(vaults[v].Uid))));
            Assert.Equal(before.Skip(3), after.Skip(3));
            Assert.False(DbContext.DB_BtcAttest.Rollback());                                                     // no transaction is left open
        }

        private static List<string> StateOfCoins(List<Holding> vaults) => vaults.Select(v =>
            $"{string.Join(", ", BtcAttestStore.CoinsOf(v.Uid).Select(c => $"{c.Outpoint} {c.Status} {c.LastModifiedHeight}"))}; {BtcAttestStore.Total(v.Uid).HeldSats} held, {HeldSats(v.Uid)} by key").ToList();

        /// <summary>What the vault holds by the store's amounts for its key.</summary>
        private static long HeldSats(string vault) => BtcAttestStore.StrandedAmount(vault, new[] { BtcAttestStore.FirstScriptRowForVault(vault)! }, unbacked: false, db: null);

        /// <summary>
        /// A group the store does not commit is written again row by row, and nothing of it twice. For the coins the failure is passed on (the
        /// block's state is not known to be whole on this node); the payments are then complete.
        /// </summary>
        [Theory]
        [InlineData(false)]                                                                                      // the commit fails
        [InlineData(true)]                                                                                       // a write in the group failed before it: the store has taken the group back
        public async Task AGroupThatIsNotCommitted_IsWrittenOneByOne(bool takenBack)
        {
            using var rules = ClosesInTurns(inTurns: true, units: null);
            await Start();
            var vaults = await VaultsWithFreeCoins(5, 2);
            void Fail()
            {
                if (!takenBack) throw new System.IO.IOException("disk full");
                var coins = DbContext.DB_BtcAttest.GetCollection(BtcAttestStore.Coins);
                coins.Insert(coins.FindOne(LiteDB.Query.All()));                                                 // one there already
            }
            using var together = WrittenTogether(null);
            var report = ReportOf(vaults.Select(v => SpendOf(new[] { Free(v.Uid)[0].Outpoint })).Append(Pay(vaults[0].Script, 7_000)).ToArray());   // a deposit too
            BtcAttestStore.BeforeCommitForTests = () => { try { Fail(); } catch (LiteDB.LiteException) { } };   // passed over: the group must not be taken for written
            if (takenBack) Assert.Throws<NodeStateFaultException>(() => BtcAttestApply.ApplyReport(report, Tip + 1));
            else Assert.Throws<System.IO.IOException>(() => BtcAttestApply.ApplyReport(report, Tip + 1));
            Assert.False(DbContext.DB_BtcAttest.Rollback());
            long Left(Holding v) => OneCoin + 1 + (v == vaults[0] ? 7_000 : 0);
            Assert.All(vaults, v => Assert.Equal((Left(v), Left(v), Left(v)), (Free(v.Uid).Sum(c => c.ValueSats), BtcAttestStore.Total(v.Uid).HeldSats, HeldSats(v.Uid))));
            Assert.Equal(7_000, VaultFigures.CreditSats(_btc.Tip - Depth));

            // The same in a report's payments: its coins, one of each vault again, are written (the first group), its payments' group is not.
            var group = 0;
            BtcAttestStore.BeforeCommitForTests = () => { if (++group == 2) Fail(); };
            await MineAndReport(vaults.Select(v => Pay(Free(v.Uid).Select(c => At(c.Outpoint)), (Elsewhere(), 90_000))).ToArray());
            Assert.Equal(2, group);
            Assert.All(vaults, v => Assert.Equal((90_000L, 0L), (Assert.Single(BtcAttestStore.PaymentsOf(v.Uid)).Outputs.Single().Sats, BtcAttestStore.Total(v.Uid).HeldSats)));
            var (kept, counted) = BtcAttestStore.PaymentSizesForTests();
            Assert.Equal(counted, kept);
        }

        /// <summary>
        /// A transaction that spends coins of several vaults is no withdrawal's payment, whatever it pays: each is paid from its own vault's coins alone. Its one output
        /// settled a withdrawal in each of the vaults, and all of it was written with each, or kept for each. Now an open withdrawal goes on to its own transaction, one
        /// whose coin it takes is closed, and none that comes later is settled by it. A transaction out of one vault, in the same report, is a payment as before.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ATransactionWithCoinsOfSeveralVaults_IsNoWithdrawalsPayment(bool inTurns)
        {
            using var rules = ClosesInTurns(inTurns, units: null);
            await Start();
            var vaults = await VaultsWithFreeCoins(3, 6);
            foreach (var v in vaults) await Mine(Transfer(v.Uid, 0.0012M));
            BtcTx Paying(long fee, params VaultCoinRow[] coins) =>
                Pay(coins.Select(c => At(c.Outpoint)), (Destination, 30_000 - fee), (Elsewhere(), coins.Max(c => c.ValueSats) - 30_000));
            var signedFor = vaults.Select(v => RequestTx(v.Uid, 0.0003M)).ToList();                                 // signed before the payments: a chain this node left had them
            async Task<(VaultWithdrawalState, string?)> Asked(VfxTx request, Holding v) { await Mine(request); return Now(request, v); }
            (VaultWithdrawalState, string?) Now(VfxTx request, Holding v) => (Row(request, v.Uid).State, Row(request, v.Uid).SettledTxid);
            var stillFixed = (VaultWithdrawalState.Pinned, (string?)null);

            // An open withdrawal of each of two vaults: one is held on a coin it spends, the other on a coin of its own.
            var open = new[] { RequestTx(vaults[0].Uid, 0.0003M), RequestTx(vaults[1].Uid, 0.0003M) };
            for (var i = 0; i < 2; i++) Assert.Equal(stillFixed, await Asked(open[i], vaults[i]));
            var payment = Paying(1_000, Coin(Row(open[0], vaults[0].Uid).Pins.Single().Inputs.Single()), Free(vaults[1].Uid)[0]);
            var settledAt = await MineAndReport(payment);
            Assert.Equal(inTurns ? (VaultWithdrawalState.Void, null) : (VaultWithdrawalState.Settled, IdOf(payment)), Now(open[0], vaults[0]));
            Assert.Equal(inTurns ? stillFixed : (VaultWithdrawalState.Settled, IdOf(payment)), Now(open[1], vaults[1]));

            // Nothing open that they pay but that one: kept for each vault before the height, for neither from it.
            var (several, single) = (Paying(1_010, Free(vaults[0].Uid)[0], Free(vaults[1].Uid)[0]), Paying(1_020, Free(vaults[2].Uid)[0]));
            await MineAndReport(several, single);
            int Kept(BtcTx tx, Holding v) => BtcAttestStore.PaymentsOf(v.Uid).Count(p => p.Txid == IdOf(tx));
            Assert.Equal((inTurns ? 0 : 1, inTurns ? 0 : 1, 1), (Kept(several, vaults[0]), Kept(several, vaults[1]), Kept(single, vaults[2])));
            Assert.Equal((VaultWithdrawalState.Settled, IdOf(single)), await Asked(signedFor[2], vaults[2]));
            Assert.Equal(inTurns ? stillFixed : (VaultWithdrawalState.Settled, IdOf(several)), await Asked(signedFor[0], vaults[0]));
            foreach (var v in vaults) await Backed(v.Uid);
            if (inTurns)
            {
                await MineAndReport(NewestPaymentOf(open[1], vaults[1].Uid), NewestPaymentOf(signedFor[0], vaults[0].Uid));
                Assert.Equal((VaultWithdrawalState.Settled, VaultWithdrawalState.Settled), (Now(open[1], vaults[1]).Item1, Now(signedFor[0], vaults[0]).Item1));
                return;
            }

            // Bitcoin drops them all and confirms them again after the height: what they settled before it, they settle again. One kept is kept for nobody any more.
            await Reorganise(settledAt - 1);
            Assert.Equal((stillFixed, stillFixed), (Now(open[0], vaults[0]), Now(open[1], vaults[1])));
            Globals.WithdrawalWorkInTurnsHeight = Tip + 1;
            await MineAndReport(payment);
            await MineAndReport(several, single);
            Assert.Equal(((VaultWithdrawalState.Settled, IdOf(payment)), (VaultWithdrawalState.Settled, IdOf(payment))), (Now(open[0], vaults[0]), Now(open[1], vaults[1])));
            Assert.Equal((VaultWithdrawalState.Settled, IdOf(several)), Now(signedFor[0], vaults[0]));
            Assert.Equal(stillFixed, await Asked(signedFor[1], vaults[1]));
            foreach (var v in vaults) await Backed(v.Uid);
        }

        private VfxTx ReportOf(params BtcTx[] txs)
        {
            var height = _btc.Mine(txs);
            _btc.MineEmpty(Depth);
            return Signed(Assert.Single(BtcBlockScanner.BuildForward(_btc.Block(height), height, _btc.HeaderHexes(Meta.TipHeight + 1, height + Depth), BtcAttestRules.EpochOf(Tip + 1))));
        }

        /// <summary>
        /// What other threads read while a group is written and not yet committed is what was there before it. They keep figures until a write is
        /// noted: once it is committed they must read them again.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData(2)]
        public async Task WhatAnotherThreadReadsBeforeAGroupIsCommitted_ItReadsAgainAfterIt(int? rows)
        {
            using var rules = ClosesInTurns(inTurns: true, units: null);
            await Start();
            var vaults = await VaultsWithFreeCoins(5, 2);
            using var together = WrittenTogether(rows);
            using var other = new NodeThread();
            var height = Tip + 1;
            string Figures() => string.Join("\n", vaults.Select(v =>
                $"{BtcVaultKeys.BackingSats(v.Uid)} backing, {KeptPaymentsCache.SeenSince(v.Uid, 0, height, null).Count} payments, {BtcAttestStore.PaymentSizeSince(v.Uid, 0)} sized, "
                + $"large {BtcWithdrawals.IsLargeVault(v.Uid, height, null)}, {VaultFigureReads.LockRefusal(v.Uid, height, null, () => $"{Free(v.Uid).Count} free")}"));
            var scope = other.Run(() => Task.FromResult(VaultFigureReads.Open(admission: true)));
            var meanwhile = new List<string>();
            BtcAttestStore.BeforeCommitForTests = () => meanwhile.Add(other.Run(() => Task.FromResult(Figures())));
            var before = Figures();
            var large = BtcWithdrawals.LargeVaultUnitsForTests;
            try
            {
                BtcWithdrawals.LargeVaultUnitsForTests = 1;
                await MineAndReport(vaults.Select(v => Pay(new[] { At(Free(v.Uid)[0].Outpoint) }, (Elsewhere(), 100_000), (Elsewhere(), 1_000))).ToArray());

                Assert.Equal(rows == null ? 2 : 5, meanwhile.Count); // the last payment is alone
                Assert.Equal(before, meanwhile[0]);
                var after = other.Run(() => Task.FromResult(Figures()));
                KeptPaymentsCache.ClearForTests();
                BtcWithdrawals.ForgetNodeMemoryForTests();
                Assert.Equal(Figures(), after);
                Assert.NotEqual(before, after);
            }
            finally { BtcWithdrawals.LargeVaultUnitsForTests = large; }
        }
    }
}
