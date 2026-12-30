using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LiteDB;
using LiteDB.Engine;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Services;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Vaults that spent many coins lately, all of them asked in every block: what a block reads to tell how long their coins wait has an allowance of
    /// its own, each has its turn at a later block's start, and nobody else waits for them. Through blocks as a peer sends them, judged and applied.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        private const int TurnsBudget = 1_500, TurnsAllowance = TurnsBudget / 2; // a vault that spent more than 3 coins waits for its turn

        /// <summary>A vault whose free coins, <paramref name="made"/> of <paramref name="sats"/>, were all made by a payment of <paramref name="spent"/> coins.</summary>
        private async Task<string> VaultThatSpent(int spent, int made, long sats = 20_000, string? named = null)
        {
            while (Tip < H1 + 16) await Apply(Tip + 1);
            var vault = await CreateVault(Tip + 1, keyHolders: Signers, named: named);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            BtcAttest19_EscapeTests.SeedChange(vault.Uid, 1, spent, made, sats);
            return vault.Uid;
        }

        private static async Task PeerBlock(IEnumerable<VfxTx> requests)
        {
            var (taken, why) = await InPeerBlock(NewKey(), requests.ToArray());
            Assert.True(taken, why);
        }

        private static async Task BeforeARetry(int blocks)
        {
            if (StateSnapshotService.RebuildCopy is { } copy) await copy.WaitAsync(TimeSpan.FromMinutes(2));
            while ((Tip + blocks) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
        }

        private static List<VaultWithdrawalRow> WaitingForTheirTurn() =>
            BtcAttestStore.WithdrawalsHeldByPinBudget().Where(w => w.WaitsForCoinReads == true)
                .OrderBy(w => BtcWithdrawals.HeldSince(w)).ThenBy(w => w.RequestVfxHeight).ThenBy(w => w.Ref, StringComparer.Ordinal).ToList();

        /// <summary>
        /// Two vaults, or sixteen, that spent many coins ask in every block for more than their free coins pay, at the highest rates. The requests on another
        /// vault, which spent a few coins, are fixed in their block or the next ones, and the retry of all waiting rows comes to its end.
        /// </summary>
        [Theory]
        [InlineData(2, 1_600)]
        [InlineData(16, 1_600)]
        [InlineData(16, 60)]
        public async Task RequestsBesideVaultsThatSpentManyCoins_AreFixedWithinAFewBlocks_AndTheRetryComesToItsEnd(int large, int spent)
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vaults = new List<string>();
                for (var v = 0; v < large; v++) vaults.Add(await VaultThatSpent(spent, 1));
                var other = await VaultThatSpent(3, 60);
                BtcWithdrawals.PinCoinReadBudgetForTests = TurnsBudget;
                await BeforeARetry(2);
                Task Block(params VfxTx[] with) => PeerBlock(vaults.Select((v, i) => Request(v, 40_000, 60 - i)).Concat(with));
                for (var i = 0; i < 5; i++) await Block();

                var own = Enumerable.Range(0, 10).Select(_ => Request(other, 10_000, 5)).ToArray();
                await Block(own);
                var ended = false;
                for (var i = 0; i < 20; i++)
                {
                    if (i == 6) Assert.All(own, r => Assert.Equal(VaultWithdrawalState.Pinned, Row(r, other).State));
                    ended |= BtcAttestStore.GetMeta()!.RetryPassAfter == null;
                    await Block();
                    Assert.InRange(BtcWithdrawals.CoinWaitsReadForTests, 0, TurnsAllowance + spent + 1);
                }
                Assert.True(ended, "the retry of all waiting rows is still under way");
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>
        /// A request waits for its vault's only coin to be old enough. A vault that spent many coins asks in every block: the next retry of all waiting
        /// rows tries the first again all the same, once Bitcoin has moved on.
        /// </summary>
        [Fact]
        public async Task ARequestWhoseCoinWasTooYoung_IsTriedAgainByTheNextRetry_BesideAVaultThatSpentManyCoins()
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var large = await VaultThatSpent(1_600, 1);
                var other = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(other.Uid, other.Script);
                BtcWithdrawals.PinCoinReadBudgetForTests = TurnsBudget;
                await BeforeARetry(2);
                Task Block(params VfxTx[] with) => PeerBlock(with.Prepend(Request(large, 40_000, 60)));
                for (var i = 0; i < 5; i++) await Block();
                var seen = BtcAttestStore.GetMeta()!.EventsThroughHeight + BtcAttestRules.Depth;
                BtcAttest19_EscapeTests.SeedCoins(other.Uid, BtcAttestStore.ScriptRowForVault(other.Uid)!.ScriptHex, 1, _ => 20_000,
                    (c, _) => (c.CreatedInHeight, c.RequiredDepthAtCredit) = (seen - 2, BtcAttestRules.Depth));
                var own = Request(other.Uid, 10_000, 5);
                await Block(own);
                Assert.Equal((VaultWithdrawalState.Waiting, false), (Row(own, other.Uid).State, BtcWithdrawals.HeldSince(Row(own, other.Uid)) != null));
                await MineAndReport(Pay(BtcAttestStore.ScriptRowForVault(large) is { } script ? NBitcoin.Script.FromHex(script.ScriptHex) : null!, 1_000));

                for (var i = 0; i < BtcAttestRules.TakeRetryBlocks + 5 && Row(own, other.Uid).State == VaultWithdrawalState.Waiting; i++) await Block();

                Assert.Equal(VaultWithdrawalState.Pinned, Row(own, other.Uid).State);
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>
        /// Sixteen vaults, each of which takes a block's allowance alone, hold more old requests than their turns can try, and ask again in every block. A
        /// vault that spent as many and asks once after them has its turn when each of them has had one. A block reads one of them at most. An owner who cancels
        /// and asks again waits from then.
        /// </summary>
        [Fact]
        public async Task VaultsThatSpentManyCoins_HaveTheirTurnsOneAfterTheOther_HoweverManyRequestsTheyHold()
        {
            const int large = 16, spent = 800, old = 60;
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vaults = new List<string>();
                for (var v = 0; v <= large; v++) vaults.Add(await VaultThatSpent(spent, 40));
                var busy = vaults[^1];
                BtcWithdrawals.PinCoinReadBudgetForTests = TurnsBudget;
                await BeforeARetry(28);
                BtcAttestStore.SaveWithdrawals(vaults.Take(large).SelectMany(v => Enumerable.Range(0, old).Select(i => HeldForItsTurn(v, $"old{i}", Tip - 1))).ToList(), null);
                async Task Block(params VfxTx[] requests)
                {
                    await PeerBlock(requests);
                    Assert.InRange(BtcWithdrawals.CoinWaitsReadForTests, Tip % BtcAttestRules.TakeRetryBlocks != 0 ? 1 + spent : 0, 1 + spent);
                }
                var owner = InTheRound(vaults.Take(large)).Last(); // of the vaults that ask in every block, the last in the round
                var again = Request(owner, 10_000, 60);
                await Block(again);
                var asked = Request(busy, 10_000, 5);
                await Block(asked);
                var since = Tip;
                Assert.Equal((true, since), (Row(asked, busy).WaitsForCoinReads, BtcWithdrawals.HeldSince(Row(asked, busy))));
                var newer = Request(owner, 10_000, 61);
                await Block(Cancel(Minter, owner, again.Hash), newer);
                Assert.True(BtcWithdrawals.HeldSince(Row(newer, owner)) > since);

                var turns = new List<string> { BtcAttestStore.GetMeta()!.CoinTurnsAfter! };
                while (Row(asked, busy).State == VaultWithdrawalState.Waiting && Tip - since < 60)
                {
                    await Block(vaults.Take(large).Select(v => Request(v, 10_000, 60)).ToArray());
                    if (Tip % BtcAttestRules.TakeRetryBlocks != 0) turns.Add(BtcAttestStore.GetMeta()!.CoinTurnsAfter!);
                }

                Assert.Equal(VaultWithdrawalState.Pinned, Row(asked, busy).State);
                Assert.Equal(BtcAttestStore.OrderTagOf(busy), turns[^1]);
                Assert.Equal(turns.Count, turns.Distinct().Count());
                Assert.InRange(Tip - since, 1, large + 2); // a turn for each, and a retry's block
                Assert.All(vaults.Take(large), v => Assert.Contains(WaitingForTheirTurn(), w => w.SmartContractUID == v));
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>
        /// Two vaults that spent many coins hold requests, the first by the round's order very many. The other has so many payments kept that a block has room to
        /// match a request of it only before the first one's: it does not lose its turn, but is the first in the next block.
        /// </summary>
        [Fact]
        public async Task AVaultWhoseTurnFindsNoRoom_IsTheFirstInTheNextBlock()
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vaults = InTheRound(new[] { await VaultThatSpent(8, 40), await VaultThatSpent(8, 40) });
                await BeforeARetry(20);
                for (var n = 0; n < 560; n++) BtcAttestStore.SavePayment(BookingPayment(vaults[1], 5_000 + n, 100, Tip, (BookingAddress(77), 14_000)));
                BtcAttestStore.SaveWithdrawals(Enumerable.Range(0, 300).Select(i => HeldForItsTurn(vaults[0], $"old{i}", Tip - 1))
                    .Append(HeldForItsTurn(vaults[1], "one", Tip)).ToList(), null);
                BtcWithdrawals.PinCoinReadBudgetForTests = TurnsBudget;
                VaultWithdrawalRow One() => BtcAttestStore.Withdrawal($"{vaults[1]}|one")!;

                await Apply(Tip + 1);

                Assert.Equal((BtcAttestStore.OrderTagOf(vaults[0]), VaultWithdrawalState.Waiting), (BtcAttestStore.GetMeta()!.CoinTurnsAfter, One().State));
                Assert.NotNull(BtcWithdrawals.HeldSince(One()));
                await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Pinned, One().State);
                Assert.Contains(WaitingForTheirTurn(), w => w.SmartContractUID == vaults[0]);
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>
        /// More requests are held than a block's page takes, on more vaults than a block looks up: the first vault's fill a page alone. The round does not go by
        /// the page: each of the seven vaults, which take a block's allowance each, has one turn in seven blocks, and its request held longest is fixed. Their ids are
        /// of any length: the round is the same on a node whose store keeps them in another order.
        /// </summary>
        [Theory]
        [InlineData("en-US/IgnoreCase")]
        [InlineData("da-DK/IgnoreCase")]
        public async Task TheRoundOfTheVaults_GoesOn_WhateverPageOfTheHeldRequestsABlockHas(string order)
        {
            const int spent = 800, page = TurnsBudget / BtcWithdrawals.PinTryCharge;
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vaults = new List<string>();
                foreach (var id in new[] { "a:1", "a1:1", "aa:1", "aa1:1", "aab:1", "ab:1", "ac:1" }) vaults.Add(await VaultThatSpent(spent, 1, named: id));
                vaults = InTheRound(vaults);
                await BeforeARetry(25);
                BtcAttestStore.SaveWithdrawals(vaults.SelectMany((v, i) => Enumerable.Range(0, i == 0 ? page + 100 : 30).Select(n =>
                    HeldForItsTurn(v, $"{i}-{n}", i == 0 ? Tip - 2 : Tip - 1))).ToList(), null);
                KeepTextInOrder(order);
                (BtcWithdrawals.PinCoinReadBudgetForTests, BtcWithdrawals.TurnVaultsForTests) = (TurnsBudget, 3);

                var turns = new List<string>();
                for (var i = 0; i < vaults.Count; i++)
                {
                    await Apply(Tip + 1);
                    turns.Add(BtcAttestStore.GetMeta()!.CoinTurnsAfter!);
                    Assert.Equal(1 + spent, BtcWithdrawals.CoinWaitsReadForTests);
                    var rows = DbContext.DB_BtcAttest.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).FindAll().Where(w => w.Ref.StartsWith($"{vaults[i]}|{i}-", StringComparison.Ordinal)).ToList();
                    Assert.Equal((VaultWithdrawalState.Pinned, (string?)null), rows.Where(w => w.State != VaultWithdrawalState.Waiting).Select(w => (w.State, w.CoinTurnKey)).Single());
                    Assert.All(rows, w => Assert.Equal(w.WaitsForCoinReads == true, w.CoinTurnKey != null));
                }

                Assert.Equal(vaults.Select(BtcAttestStore.OrderTagOf), turns);
            }
            finally { (BtcWithdrawals.PinCoinReadBudgetForTests, BtcWithdrawals.TurnVaultsForTests) = (null, null); }
        }

        /// <summary>
        /// The vaults whose requests wait for coin reads are looked up from any of them on, each once, and that one last: the same ones, more of them than a block
        /// looks up, whatever the order in which a store keeps their ids, which are of any length, and whether or not it has the index.
        /// </summary>
        [Fact]
        public async Task TheVaultsWhoseTurnItIs_AreTheSame_InWhateverOrderAStoreKeepsTheirIds()
        {
            await Start();
            await BeforeARetry(20);
            var ids = Enumerable.Range(0, 600).Select(n => $"{new[] { "a", "a1", "a1b", "ab", "aa" }[n % 5]}{(n % 3 == 0 ? "" : n.ToString("x"))}:{1 + n}").ToList();
            List<VaultWithdrawalRow> Held() => ids.SelectMany((v, n) => Enumerable.Range(0, 3).Select(i => HeldForItsTurn(v, $"r{i}", Tip - i))).ToList();
            var round = InTheRound(ids);
            var orders = new HashSet<string>();
            foreach (var (order, index) in new[] { ("en-US/IgnoreCase", true), ("en-US/IgnoreCase", false), ("en-US/Ordinal", true), ("da-DK/IgnoreCase", true) })
            {
                using var store = DbContext.OpenAttestation(new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), Collation = new Collation(order) }), DbContext.DB_BtcAttest.Mapper);
                BtcAttestStore.EnsureIndexes(store);
                if (!index) Assert.True(store.GetCollection<VaultWithdrawalRow>(BtcAttestStore.Withdrawals).DropIndex(BtcAttestStore.CoinTurnIndexName));
                BtcAttestStore.SaveWithdrawals(Held(), store);
                orders.Add(string.Join(" ", BtcAttestStore.FirstHeldRowsByVault(500, store).Select(r => r.SmartContractUID)));
                List<string> From(int? vault, int most, string request = "r2") => BtcAttestStore.CoinTurns(false, vault is { } v ? BtcAttestStore.OrderTagOf(round[v]) : null, most, 3, r => r.RequestHash == request, store)
                    .Select(t => t.Row!.SmartContractUID).ToList();
                if (!index)
                {
                    Assert.Equal(round.Skip(598).Concat(round.Take(4)), From(597, 6));
                    continue;
                }

                Assert.Equal(round.Take(500), From(null, 500));
                Assert.Equal(round.Skip(400).Concat(round.Take(300)), From(399, 500));
                Assert.Equal(round, From(599, 700, "r0"));
                Assert.Equal(round.Skip(8).Concat(round.Take(8)), From(7, 700));
                Assert.All(BtcAttestStore.CoinTurns(false, null, 9, 2, r => r.RequestHash == "r0", store), t => Assert.Null(t.Row)); // the third, and two are looked at
            }
            Assert.True(orders.Count > 1); // the stores do keep the ids in different orders
        }

        /// <summary>The requests' round and the exits' are looked up apart, each from its own place on, also when a vault has rows in both.</summary>
        [Fact]
        public async Task TheRoundOfTheExits_IsApartFromTheRequests()
        {
            await Start();
            await BeforeARetry(20);
            var ids = InTheRound(Enumerable.Range(0, 30).Select(n => $"{n:x}a:{1 + n}"));
            BtcAttestStore.SaveWithdrawals(ids.SelectMany((v, n) => new[] { n % 3 != 0 ? HeldForItsTurn(v, "request", Tip) : null, n % 3 != 1 ? AsAnExit(HeldForItsTurn(v, "exit", Tip)) : null })
                .Where(r => r != null).Select(r => r!).ToList(), null);
            List<string> From(bool exits, int? vault) => BtcAttestStore.CoinTurns(exits, vault is { } v ? BtcAttestStore.OrderTagOf(ids[v]) : null, 100, 3, r => true, null)
                .Select(t => $"{(t.Row!.IsBridgeExit ? "exit" : "request")} {t.Row.SmartContractUID}").ToList();
            List<string> Rows(string kind, int without) => ids.Where((_, n) => n % 3 != without).Select(v => $"{kind} {v}").ToList();

            Assert.Equal(Rows("request", 0), From(false, null));
            Assert.Equal(Rows("exit", 1), From(true, null));
            Assert.Equal(Rows("request", 0).Skip(10).Concat(Rows("request", 0).Take(10)), From(false, 14));
            Assert.Equal(Rows("exit", 1).Skip(10).Concat(Rows("exit", 1).Take(10)), From(true, 14));
        }

        /// <summary>The row as the one part of an exit of its own, large enough to bear the doublings of its rate.</summary>
        private static VaultWithdrawalRow AsAnExit(VaultWithdrawalRow row)
        {
            (row.IsBridgeExit, row.RequestHash, row.AmountSats) = (true, row.Ref, 40_000);
            return row;
        }

        /// <summary>
        /// Twelve vaults, each of which takes a block's allowance alone, hold exits, or requests, and one vault more a row of the other kind: it has its turn
        /// within two blocks, whether the page has all the held rows or the round goes by the vaults.
        /// </summary>
        [Theory]
        [InlineData(true, 1)]
        [InlineData(false, 1)]
        [InlineData(true, 60)]
        [InlineData(false, 60)]
        public async Task ManyVaultsWithExits_DoNotKeepARequestFromItsTurn_NorManyWithRequestsAnExit(bool exitsWait, int each)
        {
            const int spent = 800;
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vaults = new List<string>();
                for (var v = 0; v < 13; v++) vaults.Add(await VaultThatSpent(spent, 60, 100_000));
                vaults = InTheRound(vaults); // the one with the other kind is the last in the round
                await BeforeARetry(20);
                var rows = vaults.Take(12).SelectMany(v => Enumerable.Range(0, each).Select(n => HeldForItsTurn(v, $"{n}", Tip - 5))).ToList();
                if (exitsWait) rows.ForEach(r => AsAnExit(r));
                var own = HeldForItsTurn(vaults[^1], "own", Tip);
                rows.Add(exitsWait ? own : AsAnExit(own));
                BtcAttestStore.SaveWithdrawals(rows, null);
                BtcWithdrawals.PinCoinReadBudgetForTests = TurnsBudget;

                for (var i = 0; i < 2; i++)
                {
                    await Apply(Tip + 1);
                    Assert.Equal(1 + spent, BtcWithdrawals.CoinWaitsReadForTests);
                }

                Assert.Equal(VaultWithdrawalState.Pinned, BtcAttestStore.Withdrawal(own.Ref)!.State);
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        private static List<string> InTheRound(IEnumerable<string> vaults) => vaults.OrderBy(BtcAttestStore.OrderTagOf, StringComparer.Ordinal).ToList();

        /// <summary>The block's store orders text so from here on.</summary>
        private static void KeepTextInOrder(string order)
        {
            DbContext.DB_BtcAttest.Rebuild(new RebuildOptions { Collation = new Collation(order) });
            BtcAttestStore.EnsureIndexes(DbContext.DB_BtcAttest);
            Assert.Equal(order, DbContext.DB_BtcAttest.Collation.ToString());
        }

        /// <summary>Whether a vault spent many coins lately is told by the same coins as what is read of it: those spent at the heights before them count for neither.</summary>
        [Fact]
        public async Task ManyCoinsSpent_AreCountedFromTheHeightTheyAreReadFrom()
        {
            await Start();
            await BeforeARetry(20);
            const long above = 500;
            BtcAttest19_EscapeTests.SeedCoins("vault", "51", 12, _ => 1_000, (c, i) =>
                (c.Status, c.FreeOf, c.SpentByTxid, c.SpentInHeight) = (VaultCoinStatus.Spent, null, "spend", i < 5 ? above - 1 : i < 9 ? above : above + 1 + i % 2), "spent");
            Assert.Equal(3, BtcAttestStore.CoinsOfVaultSpentAbove("vault", above).Count);

            Assert.False(BtcAttestStore.SpentMoreAbove("vault", 3, above, null, out var looked));
            Assert.Equal(3, looked);
            Assert.True(BtcAttestStore.SpentMoreAbove("vault", 2, above, null, out looked));
            Assert.Equal(3, looked);
            Assert.True(BtcAttestStore.SpentMoreAbove("vault", 0, above, null, out looked));
            Assert.Equal(1, looked);
        }

        /// <summary>
        /// More requests are held than a block's page takes. The oldest of a vault's have passed their window and are only to be closed, at their page: the vault's
        /// turn goes to the request behind them.
        /// </summary>
        [Fact]
        public async Task RequestsOnlyToBeClosed_DoNotTakeTheTurnOfTheOneBehindThem()
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vaults = InTheRound(new[] { await VaultThatSpent(800, 60), await VaultThatSpent(800, 60) });
                while (Tip < 400) await Apply(Tip + 1);
                await BeforeARetry(20);
                VaultWithdrawalRow Asked(string uid, string name, long at, long since)
                {
                    var row = HeldForItsTurn(uid, name, since);
                    row.RequestVfxHeight = at;
                    return row;
                }
                BtcAttestStore.SaveWithdrawals(Enumerable.Range(0, 40).Select(n => Asked(vaults[0], $"past{n}", Tip - VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EXPIRY_BLOCKS, Tip - 200))
                    .Append(Asked(vaults[0], "own", Tip - 50, Tip - 50))
                    .Concat(Enumerable.Range(0, 1_200).Select(n => Asked(vaults[1], $"old{n}", Tip - 210, Tip - 210))).ToList(), null);
                BtcWithdrawals.PinCoinReadBudgetForTests = TurnsBudget;

                await Apply(Tip + 1);

                Assert.Equal((BtcAttestStore.OrderTagOf(vaults[0]), VaultWithdrawalState.Pinned), (BtcAttestStore.GetMeta()!.CoinTurnsAfter, BtcAttestStore.Withdrawal($"{vaults[0]}|own")!.State));
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>An exit is still held for its vault's turn when its window ends: it has its turn, and is fixed, or failed when no coin of the vault can pay it.</summary>
        [Theory]
        [InlineData(100_000, VaultWithdrawalState.Pinned)]
        [InlineData(5_000_000, VaultWithdrawalState.Expired)]
        public async Task AnExitHeldForItsTurnPastItsWindow_IsFixedOrFailed(long sats, VaultWithdrawalState becomes)
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var vault = await VaultThatSpent(800, 2, 200_000);
                while (Tip < 400) await Apply(Tip + 1);
                await BeforeARetry(1);
                var exit = HeldForItsTurn(vault, "exit", Tip - 5);
                (exit.IsBridgeExit, exit.AmountSats, exit.RequestVfxHeight) = (true, sats, Tip + 1 - VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EXPIRY_BLOCKS);
                BtcAttestStore.SaveWithdrawals(new List<VaultWithdrawalRow> { exit }, null);
                BtcWithdrawals.PinCoinReadBudgetForTests = TurnsBudget;

                for (var i = 0; i < 4; i++) await Apply(Tip + 1);

                Assert.Equal(becomes, BtcAttestStore.Withdrawal(exit.Ref)!.State);
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        private static VaultWithdrawalRow HeldForItsTurn(string uid, string request, long since) => new()
        {
            Ref = $"{uid}|{request}", RequestHash = request, SmartContractUID = uid, Requester = uid, AmountSats = 10_000, FeeRate = 5, RequestVfxHeight = Tip,
            DestinationScriptHex = Elsewhere().ToHex(), State = VaultWithdrawalState.Waiting, WaitingReason = BtcWithdrawals.PinBudgetWaitingReason,
            HeldSinceVfxHeight = since, WaitsForCoinReads = true,
        };

        /// <summary>
        /// A request is kept past its window for the coin of a withdrawal that pays less, until that one has stopped moving. The one retry it is kept for has no
        /// room to try it, or leaves it to its vault's turn because the vault spent many coins, or its vault has very many payments kept: it is held, and
        /// fixed on that coin within the next blocks.
        /// </summary>
        [Theory]
        [InlineData("no room")]
        [InlineData("many coins spent")]
        [InlineData("many payments kept")]
        public async Task ARequestKeptPastItsWindow_ThatTheRetryHolds_IsStillFixed(string why)
        {
            using var rules = new RulesOfCoinsThatWait();
            var prior = BtcAttestRules.StuckPinBlocksOverride;
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 370;
                await Start();
                var others = new List<string>();
                for (var v = 0; v < 4; v++) others.Add(await VaultThatSpent(1, 1));
                var vault = await VaultThatSpent(why == "many coins spent" ? 8 : 1, 1);
                var slow = Request(vault, 10_000, 1);
                await ValidThenApply(Tip + 1, slow);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(slow, vault).State);
                var retry = Tip + 370 + BtcAttestRules.TakeRetryBlocks - 1;
                retry -= retry % BtcAttestRules.TakeRetryBlocks;
                var own = Request(vault, 10_000, 5);
                await ValidThenApply(Tip + 1, own);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(own, vault).State);
                while (Tip < retry - 3) await Apply(Tip + 1);
                Assert.True(Tip > Row(own, vault).RequestVfxHeight + VerifiedXCore.Bitcoin.Models.VBTCWithdrawalRequest.EXPIRY_BLOCKS);
                var seen = BtcAttestStore.GetMeta()!.EventsThroughHeight + BtcAttestRules.Depth;
                foreach (var uid in others)
                    BtcAttest19_EscapeTests.SeedCoins(uid, BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex, 300, _ => 50_000,
                        (c, _) => (c.CreatedInHeight, c.RequiredDepthAtCredit) = (seen - 2, BtcDepositMaturity.MostRequired), tag: "young");
                await PeerBlock(others.Select(uid => Request(uid, 40_000, 60)));
                await Apply(Tip + 1);
                if (why == "many payments kept")
                {
                    var row = Row(own, vault);
                    row.MatchMark = new MatchMark { Since = row.RequestVfxHeight };
                    BtcAttestStore.SaveWithdrawal(row);
                }
                Assert.Equal((VaultWithdrawalState.Waiting, (long?)null), (Row(own, vault).State, BtcWithdrawals.HeldSince(Row(own, vault))));
                BtcWithdrawals.PinCoinReadBudgetForTests = 1_000;

                await Apply(Tip + 1);

                Assert.Equal((retry, (VaultWithdrawalState.Waiting, (long?)retry)), (Tip, (Row(own, vault).State, BtcWithdrawals.HeldSince(Row(own, vault)))));
                for (var i = 0; i < 6 && Row(own, vault).State == VaultWithdrawalState.Waiting; i++) await Apply(Tip + 1);
                Assert.Equal(VaultWithdrawalState.Pinned, Row(own, vault).State);
                Assert.Equal(Row(slow, vault).Pins[^1].Inputs, Row(own, vault).Pins[^1].Inputs);
            }
            finally { (BtcAttestRules.StuckPinBlocksOverride, BtcWithdrawals.PinCoinReadBudgetForTests) = (prior, null); }
        }

        /// <summary>
        /// More vaults than a request's window has blocks, each with one coin spent more than it takes to wait for a turn, all held already: at the
        /// real budget they have their turns within a few blocks, and so has the one that asked last. A turn is counted by the coins, not by the vaults.
        /// </summary>
        [Fact]
        public async Task MoreVaultsThanAWindowHasBlocks_HaveTheirTurnsWithinAFewBlocks()
        {
            const int many = 400, spent = BtcWithdrawals.FewCoins + 1;
            using var rules = new RulesOfCoinsThatWait();
            await Start();
            while (Tip < H1 + 16) await Apply(Tip + 1);
            var like = await CreateVault(Tip + 1, keyHolders: Signers);
            await BeforeARetry(20);
            var rows = new List<VaultWithdrawalRow>();
            for (var v = 0; v < many; v++)
            {
                var uid = $"{like.Uid[..32]}:{v}";
                var script = BtcAttestStore.ScriptRowForVault(like.Uid)!;
                (script.SmartContractUID, script.ScriptHex) = (uid, new NBitcoin.Key().PubKey.GetScriptPubKey(NBitcoin.ScriptPubKeyType.TaprootBIP86).ToHex());
                BtcAttestStore.SaveScript(script);
                BtcAttest19_EscapeTests.SeedChange(uid, 1, spent, 1);
                rows.Add(HeldForItsTurn(uid, $"held{v}", v == many - 1 ? Tip : Tip - 1));
            }
            BtcAttestStore.SaveWithdrawals(rows, null);
            var since = Tip;
            while (WaitingForTheirTurn().Count > 0 && Tip - since < 15)
            {
                await Apply(Tip + 1);
                Assert.InRange(BtcWithdrawals.CoinWaitsReadForTests, 1 + spent, BtcWithdrawals.CoinReadsAllowance + spent + 1);
            }
            Assert.Empty(WaitingForTheirTurn());
            Assert.InRange(Tip - since, 2, 12);
        }

        /// <summary>
        /// Requests that no coin can pay yet come in with every block, more than the retry of all waiting rows has room to try in one: at the real budget on
        /// eight vaults of 2,050 young coins, and at a small one on twenty vaults that spent just as many coins as never wait for a turn. The retry holds what it
        /// has no room for and comes to its end. A request on another vault, whose coin was too young, is fixed by the next retry or a few blocks after.
        /// </summary>
        [Theory]
        [InlineData(8, 2_050, 0, 2, 0)]
        [InlineData(20, 0, 4, 5, 2_000)]
        public async Task ARetryWithMoreComingInThanItHasRoomFor_ComesToItsEnd_AndReachesTheOtherVaults(int vaults, int young, int spent, int each, int budget)
        {
            using var rules = new RulesOfCoinsThatWait();
            try
            {
                await Start();
                var asking = new List<string>();
                for (var v = 0; v < vaults; v++) asking.Add(await VaultThatSpent(Math.Max(1, spent), 1));
                var other = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(other.Uid, other.Script);
                await BeforeARetry(4);
                var seen = BtcAttestStore.GetMeta()!.EventsThroughHeight + BtcAttestRules.Depth;
                void Coins(string uid, int count, int depth) => BtcAttest19_EscapeTests.SeedCoins(uid, BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex, count, _ => 50_000,
                    (c, _) => (c.CreatedInHeight, c.RequiredDepthAtCredit) = (seen - 2, depth), tag: "young");
                foreach (var uid in asking) if (young > 0) Coins(uid, young, BtcDepositMaturity.MostRequired);
                Coins(other.Uid, 1, BtcAttestRules.Depth);
                if (budget > 0) BtcWithdrawals.PinCoinReadBudgetForTests = budget;
                Task Block(params VfxTx[] with) => PeerBlock(asking.SelectMany(v => Enumerable.Range(0, each).Select(_ => Request(v, 40_000, 60))).Concat(with));
                var own = Request(other.Uid, 10_000, 5);
                await Block(own);
                while (BtcWithdrawals.HeldSince(Row(own, other.Uid)) != null) await Block();
                Assert.Equal(VaultWithdrawalState.Waiting, Row(own, other.Uid).State);
                await MineAndReport(Pay(NBitcoin.Script.FromHex(BtcAttestStore.ScriptRowForVault(asking[0])!.ScriptHex), 1_000));

                var since = Tip;
                while (Row(own, other.Uid).State == VaultWithdrawalState.Waiting && Tip - since < BtcAttestRules.TakeRetryBlocks + 20)
                    await Block();
                Assert.Equal(VaultWithdrawalState.Pinned, Row(own, other.Uid).State);
                Assert.InRange(Tip - since, 1, BtcAttestRules.TakeRetryBlocks + 20);
                while (Tip % BtcAttestRules.TakeRetryBlocks < 10) await Block();
                Assert.Null(BtcAttestStore.GetMeta()!.RetryPassAfter);
            }
            finally { BtcWithdrawals.PinCoinReadBudgetForTests = null; }
        }

        /// <summary>A key written says nothing of a coin: what is kept of how long coins wait stays. The vault's young sats, which leave out those of a stranded key, are read again.</summary>
        [Fact]
        public async Task AKeyWritten_LeavesWhatIsKeptOfHowLongCoinsWait_AndNotTheYoungSats()
        {
            using var rules = new RulesOfCoinsThatWait();
            await Start();
            while (Tip < H1 + 16) await Apply(Tip + 1);
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 1_000));
            var seen = BtcAttestStore.GetMeta()!.EventsThroughHeight + BtcAttestRules.Depth;
            BtcAttest19_EscapeTests.SeedCoins(vault.Uid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, 1, _ => 20_000,
                (c, _) => (c.CreatedInHeight, c.RequiredDepthAtCredit) = (seen - 2, BtcAttestRules.Depth));
            using var scope = VaultFigureReads.Open();
            Assert.Equal(20_000, BtcDepositMaturity.YoungSats(vault.Uid));
            var (coins, reads) = (BtcAttestStore.CoinsVersion, VaultFigureReads.ReadsInScope);
            Assert.Equal((20_000, reads), (BtcDepositMaturity.YoungSats(vault.Uid), VaultFigureReads.ReadsInScope));
            var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            key.StrandedSinceVfxHeight = Tip;

            BtcAttestStore.SaveScript(key);

            Assert.Equal(coins, BtcAttestStore.CoinsVersion);
            Assert.Equal(0, BtcDepositMaturity.YoungSats(vault.Uid));
            BtcAttestStore.NoteScriptsWritten(); // a wipe, a restore, a rollback: every row may be another
            Assert.True(BtcAttestStore.CoinsVersion > coins);
        }
    }
}
