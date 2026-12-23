using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From CoinsInValueOrderHeight a withdrawal that takes coins of stopped ones chooses them from all of them, whatever the vault's
    /// others hold, by what each fixed withdrawal's row says its coins are worth, and reads only the coins it chooses. That is
    /// written on the row at a block's start, once for as long as the withdrawal is fixed on them.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        /// <summary>Gives the vault another key: the coins it holds stay under the one before it, which is replaced.</summary>
        private static void ReplaceTheKey(string uid)
        {
            var (first, current) = (BtcAttestStore.ScriptRowForVault(uid)!, BtcAttestStore.ScriptRowForVault(uid)!);
            (current.ScriptHex, current.Generation, current.KeyUID) = (ScriptOf(NewTaprootAddress()).ToHex(), first.Generation + 1, $"{uid}-g{first.Generation + 1}");
            BtcAttestStore.SaveScript(current);
            first.RetiredAtVfxHeight = 1;
            BtcAttestStore.SaveScript(first);
        }

        /// <summary>Another withdrawal for each of these of <see cref="StoppedWithdrawals"/>, fixed on the same coins at another rate.</summary>
        private static void TakenOver(string uid, int count, long rate, long pinnedAt)
        {
            for (var h = 0; h < count; h++)
            {
                var row = BtcAttestStore.Withdrawal($"held-{h}|{uid}")!;
                var inputs = row.Pins[0].Inputs;
                (row.Ref, row.RequestHash, row.FeeRate) = ($"over-{h}|{uid}", $"over-{h}", rate);
                (row.Pins[0].FeeRate, row.Pins[0].PinnedAtVfxHeight, row.Pins[0].Txid) = (rate, pinnedAt, $"{h + 1_000:x64}");
                BtcAttestStore.SaveWithdrawal(row);
                foreach (var outpoint in inputs)
                {
                    var (coin, was) = (BtcAttestStore.Coin(outpoint)!, BtcAttestStore.Coin(outpoint)!);
                    coin.AlsoPinnedTo = new List<string> { row.Ref };
                    BtcAttestStore.SaveCoin(coin, was);
                }
            }
        }

        /// <summary>
        /// A request the coins of a few stopped withdrawals can pay, on a vault of many others: ones it cannot take, ones worth less,
        /// ones at many lower rates. It is fixed in its own block, on the coins chosen when every one the vault holds is read, and
        /// its block reads a few of them.
        /// </summary>
        [Theory]
        [InlineData("better coins on a replaced key")]
        [InlineData("better coins taken over at a higher rate")]
        [InlineData("better coins taken over by one still moving")]
        [InlineData("sixty lower rates")]
        [InlineData("one large coin each beside small ones")]
        [InlineData("one coin each beside small ones at four rates")]
        [InlineData("one coin each beside better ones at five higher rates")]
        public async Task ARequestSomeStoppedWithdrawalsCanPay_IsFixedInItsBlock_WhateverTheOthersHold(string others)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.HeldRowsBudgetForTests);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 5;
                await Start();
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = 0;
                BtcWithdrawals.HeldRowsBudgetForTests = 500;
                var uid = (await CreateVault(H1 + 1, keyHolders: Signers)) is var vault ? vault.Uid : "";
                await Deposit(vault.Script, 50_000_000);
                await Mine(Request(uid, 0.001M, feeRate: 100));                                              // holds the only large coin
                while (Tip % BtcAttestRules.TakeRetryBlocks is > 15 or < 6) await Apply(Tip + 1);
                var (amount, rate) = (0.00045M, 5);
                switch (others)
                {
                    case "better coins on a replaced key":
                        StoppedWithdrawals(uid, 60, sats: 2_000);
                        ReplaceTheKey(uid);
                        StoppedWithdrawals(uid, 1, sats: 1_000, tag: "pays");
                        break;
                    case "better coins taken over at a higher rate":
                    case "better coins taken over by one still moving":
                        StoppedWithdrawals(uid, 60, sats: 2_000);
                        TakenOver(uid, 60, rate: others.EndsWith("moving") ? 2 : 10, pinnedAt: others.EndsWith("moving") ? Tip : 1);
                        StoppedWithdrawals(uid, 1, sats: 1_000, tag: "pays");
                        break;
                    case "sixty lower rates":
                        for (var r = 1; r <= 60; r++) StoppedWithdrawals(uid, 1, sats: 60 * r + 20, rate: r, tag: $"at{r}");
                        StoppedWithdrawals(uid, 1, sats: 30_000, rate: 61, tag: "pays");
                        (amount, rate) = (0.014M, 450);
                        break;
                    case "one large coin each beside small ones":
                        StoppedWithdrawals(uid, 60, sats: 20_500);
                        StoppedWithdrawals(uid, 5, sats: 330, tag: "pays");
                        for (var h = 0; h < 5; h++)
                        {
                            var outpoint = BtcAttestStore.Withdrawal($"pays-{h}|{uid}")!.Pins[0].Inputs[7];
                            var (coin, was) = (BtcAttestStore.Coin(outpoint)!, BtcAttestStore.Coin(outpoint)!);
                            coin.ValueSats = 1_000_000;
                            BtcAttestStore.SaveCoin(coin, was);
                        }
                        (amount, rate) = (0.046M, 60);
                        break;
                    case "one coin each beside small ones at four rates":
                        foreach (var r in new[] { 1, 2, 4, 5 }) StoppedWithdrawals(uid, 15, sats: 330, rate: r, tag: $"at{r}");
                        StoppedWithdrawals(uid, 50, sats: 20_000, rate: 3, tag: "pays", coins: 1);
                        (amount, rate) = (0.009M, 12);
                        break;
                    case "one coin each beside better ones at five higher rates":
                        for (var r = 13; r <= 17; r++) StoppedWithdrawals(uid, 12, sats: 25_000, rate: r, tag: $"at{r}");
                        StoppedWithdrawals(uid, 50, sats: 20_000, rate: 3, tag: "pays", coins: 1);
                        (amount, rate) = (0.009M, 12);
                        break;
                }
                do await Apply(Tip + 1);                                                                     // what the coins are worth is written, some of it by a second block
                while (BtcAttestStore.WithdrawalsWithCoinsToNote(1).Count > 0);
                var request = Request(uid, amount, feeRate: rate);
                Globals.CoinsInValueOrderHeight = long.MaxValue;
                var fromAll = BtcCanonicalWithdrawal.BuildTaking(uid, ScriptOf(BtcDest).ToHex(), (long)(amount * 100_000_000M), rate, Tip + 1, out _, out var why);
                Assert.True(fromAll != null, why);
                Globals.CoinsInValueOrderHeight = 0;
                var counts = CountedAttestStore.Install();
                await Apply(Tip + 1, request);

                var row = Row(request, uid);
                Assert.True(row.State == VaultWithdrawalState.Pinned, row.WaitingReason);
                Assert.Equal(fromAll!.Txid, row.Pins.Single().Txid);
                Assert.All(row.Pins.Single().Inputs, o => Assert.StartsWith("pays-", BtcAttestStore.Coin(o)!.PinnedToRef));
                Assert.InRange(counts.Documents(BtcAttestStore.Coins), 1, 400);                               // of three thousand and more
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.HeldRowsBudgetForTests) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }

        /// <summary>
        /// What a fixed withdrawal's coins are worth is written on its row by the first block's start from the height, once: a fee
        /// raise on the same coins keeps it. Before the height nothing is written, and the row is stored as it was. It goes when the
        /// withdrawal is paid, and is written again when a Bitcoin reorganisation drops the payment.
        /// </summary>
        [Fact]
        public async Task WhatAFixedWithdrawalsCoinsAreWorth_IsOnItsRow_FromTheHeight_WhileItIsFixedOnThem()
        {
            var prior = Globals.CoinsInValueOrderHeight;
            try
            {
                await Start();
                Globals.CoinsInValueOrderHeight = long.MaxValue;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 300_000);
                await Deposit(vault.Script, 200_000);
                var request = await Mine(Request(vault.Uid, 0.004M, feeRate: 10));
                VaultWithdrawalRow Now() => Row(request, vault.Uid);
                bool Stored() => BtcAttestStore.Db.GetCollection(BtcAttestStore.Withdrawals).FindById(Now().Ref) is var doc
                    && new[] { "CoinSats", "CoinHeights", "CoinsKeyScriptHex" }.Any(doc.ContainsKey);
                void OnItsRow()
                {
                    var coins = Now().LiveCoins().Select(o => BtcAttestStore.Coin(o)!).ToList();
                    Assert.Equal(new long[] { 300_000, 200_000 }, Now().CoinSats);
                    Assert.Equal(coins.Select(c => c.ValueSats), Now().CoinSats);
                    Assert.Equal(coins.Select(c => c.CreatedInHeight), Now().CoinHeights);
                    Assert.Equal(BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex, Now().CoinsKeyScriptHex);
                }

                Globals.CoinsInValueOrderHeight = Tip + 2;
                await Apply(Tip + 1);
                Assert.False(Stored());
                await Apply(Tip + 1);
                OnItsRow();
                var written = Now().LastModifiedHeight;
                Assert.Equal(Tip, written);
                await Apply(Tip + 1);
                Assert.Equal(written, Now().LastModifiedHeight);

                await Mine(Bump(vault.Uid, request.Hash, 40));
                Assert.Equal(2, Now().Pins.Count);
                OnItsRow();

                var paidAt = await Confirm(Now().Pins[1]);
                Assert.Equal(VaultWithdrawalState.Settled, Now().State);
                Assert.False(Stored());
                await Reorganise(paidAt - 1);
                Assert.Equal(VaultWithdrawalState.Pinned, Now().State);
                await Apply(Tip + 1);
                OnItsRow();
            }
            finally { Globals.CoinsInValueOrderHeight = prior; }
        }

        /// <summary>
        /// A Bitcoin reorganisation puts a deposit in a later block while a withdrawal is fixed on it: the row says the new height
        /// from the report that shows it, as the coin does.
        /// </summary>
        [Fact]
        public async Task TheHeightACoinWasMadeAt_ChangesOnTheRowFixedOnIt_WhenBitcoinPutsItInAnotherBlock()
        {
            var prior = Globals.CoinsInValueOrderHeight;
            try
            {
                await Start();
                Globals.CoinsInValueOrderHeight = 0;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                var first = await Deposit(vault.Script, 300_000);
                var second = await Deposit(vault.Script, 200_000);
                var request = await Mine(Request(vault.Uid, 0.004M, feeRate: 10));
                await Apply(Tip + 1);
                var (kept, was) = (Coin(first, 0).CreatedInHeight, Coin(second, 0).CreatedInHeight);
                Assert.Equal(new[] { kept, was }, Row(request, vault.Uid).CoinHeights);

                await Reorganise(was - 1);
                Assert.Equal(VaultCoinStatus.Orphaned, Coin(second, 0).Status);
                var now = await MineAndReport(second);
                Assert.True(now > was);
                Assert.Equal((VaultCoinStatus.Pinned, now), (Coin(second, 0).Status, Coin(second, 0).CreatedInHeight));
                Assert.Equal(new[] { kept, now }, Row(request, vault.Uid).CoinHeights);
                Assert.Equal(new long[] { 300_000, 200_000 }, Row(request, vault.Uid).CoinSats);
            }
            finally { Globals.CoinsInValueOrderHeight = prior; }
        }

        /// <summary>
        /// Many withdrawals fixed before the height: a block writes what the coins of a share of them are worth, the oldest first, and
        /// the blocks after it go on until each row has it. It reads about as many of them as it writes, not all that are left. A
        /// request is fixed on their coins from the first of those blocks on, written yet or not.
        /// </summary>
        [Fact]
        public async Task ManyWithdrawalsFixedBeforeTheHeight_AreNotedByTheBlocksAfterIt_TheOldestFirst()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.NotedPerBlockForTests);
            try
            {
                BtcAttestRules.StuckPinBlocksOverride = 5;
                await Start();
                Globals.VaultPinBudgetHeight = 0;
                Globals.CoinsInValueOrderHeight = long.MaxValue;
                BtcWithdrawals.NotedPerBlockForTests = 100;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 50_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                        // holds the only large coin
                while (Tip % BtcAttestRules.TakeRetryBlocks is > 10 or < 1) await Apply(Tip + 1);
                const int many = 60;
                StoppedWithdrawals(vault.Uid, many);
                for (var h = 0; h < many; h++)
                {
                    var row = BtcAttestStore.Withdrawal($"held-{h}|{vault.Uid}")!;
                    row.RequestVfxHeight = 100 - h / 3;                                                      // the last are the oldest, three of each block
                    BtcAttestStore.SaveWithdrawal(row);
                }
                int[] Noted() => Enumerable.Range(0, many).Where(h => BtcAttestStore.Withdrawal($"held-{h}|{vault.Uid}")!.CoinSats?.Count == 50).ToArray();
                Globals.CoinsInValueOrderHeight = Tip + 2;
                await Apply(Tip + 1);
                Assert.Empty(Noted());
                var counts = CountedAttestStore.Install();
                await Apply(Tip + 1);
                Assert.InRange(counts.Documents(BtcAttestStore.Withdrawals), 2, 20);
                Assert.Equal(new[] { 57, 58 }, Noted());                                                     // two of fifty coins, and what each row counts; of one block's by reference
                var early = Request(vault.Uid, 0.00025M, feeRate: 5);
                Globals.CoinsInValueOrderHeight = long.MaxValue;
                var fromAll = BtcCanonicalWithdrawal.BuildTaking(vault.Uid, ScriptOf(BtcDest).ToHex(), 25_000, 5, Tip + 1, out _, out var why);
                Assert.True(fromAll != null, why);
                Globals.CoinsInValueOrderHeight = 0;
                await Mine(early);
                Assert.Equal(fromAll!.Txid, Row(early, vault.Uid).Pins.Single().Txid);
                Assert.Equal(new[] { 54, 57, 58, 59 }, Noted());
                for (var block = 0; block < many / 2; block++) await Apply(Tip + 1);
                Assert.Equal(many, Noted().Length);
                Assert.Empty(BtcAttestStore.WithdrawalsWithCoinsToNote(1));

                var request = await Mine(Request(vault.Uid, 0.00025M, feeRate: 5));
                Assert.Equal(VaultWithdrawalState.Pinned, Row(request, vault.Uid).State);
            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, BtcWithdrawals.NotedPerBlockForTests) = prior;
                BtcAttestRules.StuckPinBlocksOverride = null;
            }
        }
    }
}
