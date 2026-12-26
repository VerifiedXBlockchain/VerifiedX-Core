using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using Network = NBitcoin.Network;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        /// <summary>
        /// Bitcoin drops the blocks that paid two withdrawals of fifty coins, one of them held by another withdrawal too when it was
        /// paid. Both are to be paid again by the same transactions, each of their coins is held for them again, and each row is read
        /// a few times, not again for each of its coins.
        /// </summary>
        [Fact]
        public async Task ARewindOfPaymentsOfManyCoins_FixesThemAgain_AndReadsEachRowAFewTimes()
        {
            await Start();
            const int coins = 50;
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 500_000_000);
            await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                           // holds the only large coin
            AddCoins(vault.Uid, 2 * coins, "asked");
            var asks = new[] { await Mine(Request(vault.Uid, 0.005M, feeRate: 1)), await Mine(Request(vault.Uid, 0.005M, feeRate: 1)) };
            var paid = asks.Select(a => Row(a, vault.Uid)).ToList();
            Assert.All(paid, r => Assert.Equal((VaultWithdrawalState.Pinned, coins), (r.State, r.Pins.Single().Inputs.Count)));
            var shares = AlsoFixedOn(paid[0], "shares", paid[1].Pins[0].Inputs.Take(20).ToArray());
            var before = BtcAttestStore.Total(vault.Uid);

            var at = await MineAndReport(paid.Select(r => BtcTx.Parse(r.Pins[0].TxHex, Network.Main)).ToArray());
            Assert.All(asks, a => Assert.Equal(VaultWithdrawalState.Settled, Row(a, vault.Uid).State));
            Assert.Equal(VaultWithdrawalState.Void, BtcAttestStore.Withdrawal(shares)!.State);

            var counts = CountedAttestStore.Install();
            await Reorganise(at - 1);
            var read = counts.Documents(BtcAttestStore.Withdrawals);

            foreach (var (asked, was) in asks.Zip(paid))
            {
                var row = Row(asked, vault.Uid);
                Assert.Equal((VaultWithdrawalState.Pinned, null, false), (row.State, row.SettledTxid, row.Pins.Single().Dead));
                Assert.Equal((VBTCWithdrawalStatus.Requested, false), (VBTCWithdrawalRequest.GetByTransactionHash(asked.Hash, vault.Uid)!.Status, VBTCWithdrawalRequest.GetByTransactionHash(asked.Hash, vault.Uid)!.IsCompleted));
                Assert.All(was.Pins[0].Inputs, o =>
                {
                    var coin = BtcAttestStore.Coin(o)!;
                    Assert.Equal((VaultCoinStatus.Pinned, row.Ref, null, null, 0L), (coin.Status, coin.PinnedToRef, coin.AlsoPinnedTo, coin.SpentByTxid, coin.SpentInHeight));
                });
            }
            Assert.Equal(VaultWithdrawalState.Void, BtcAttestStore.Withdrawal(shares)!.State);
            var total = BtcAttestStore.Total(vault.Uid);
            Assert.Equal((before.UnspentSats, before.PinnedSats), (total.UnspentSats, total.PinnedSats));
            Assert.InRange(read, 3, 30);                                                                    // was twice for each coin
        }

        /// <summary>
        /// Bitcoin drops the block of a deposit of many coins that withdrawals are fixed on, and has the deposit in a later one: the
        /// rows say the coins' new height, those held by two on both, each row read and written a few times and not for each coin.
        /// </summary>
        [Fact]
        public async Task CoinsConfirmedAgainInAnotherBlock_HaveTheirNewHeightOnEveryRow_AndEachRowIsReadAFewTimes()
        {
            var prior = Globals.CoinsInValueOrderHeight;
            Globals.CoinsInValueOrderHeight = 0;
            try
            {
                await Start();
                const int coins = 50;
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                var deposit = Pay(null, Enumerable.Range(0, 2 * coins).Select(_ => (vault.Script, 10_100L)).ToArray());
                var first = await MineAndReport(deposit);
                var asks = new[] { await Mine(Request(vault.Uid, 0.005M, feeRate: 1)), await Mine(Request(vault.Uid, 0.005M, feeRate: 1)) };
                var fixedOn = asks.Select(a => Row(a, vault.Uid)).ToList();
                Assert.All(fixedOn, r => Assert.Equal((VaultWithdrawalState.Pinned, coins), (r.State, r.Pins.Single().Inputs.Count)));
                var shares = AlsoFixedOn(fixedOn[0], "shares", fixedOn[1].Pins[0].Inputs.Take(20).ToArray());
                await Apply(Tip + 1);                                                                       // what the coins are is noted on the rows
                var references = fixedOn.Select(r => r.Ref).Append(shares).ToList();
                void AllAt(long height) => Assert.All(references, r =>
                {
                    var row = BtcAttestStore.Withdrawal(r)!;
                    Assert.Equal(VaultWithdrawalState.Pinned, row.State);
                    Assert.Equal(Enumerable.Repeat(height, row.LiveCoins().Count), row.CoinHeights);
                });
                AllAt(first);

                await Reorganise(first - 1);
                Assert.All(fixedOn.SelectMany(r => r.Pins[0].Inputs), o => Assert.Equal(VaultCoinStatus.Orphaned, BtcAttestStore.Coin(o)!.Status));
                var counts = CountedAttestStore.Install();
                var again = await MineAndReport(deposit);
                var read = counts.Documents(BtcAttestStore.Withdrawals);

                Assert.True(again > first);
                AllAt(again);
                Assert.All(references, r => Assert.Equal(Tip, BtcAttestStore.Withdrawal(r)!.LastModifiedHeight));
                foreach (var row in fixedOn)
                    Assert.All(row.Pins[0].Inputs.Select((o, i) => (Coin: BtcAttestStore.Coin(o)!, Shared: row == fixedOn[1] && i < 20)), x =>
                        Assert.Equal((VaultCoinStatus.Pinned, again, row.Ref, x.Shared ? shares : null), (x.Coin.Status, x.Coin.CreatedInHeight, x.Coin.PinnedToRef, x.Coin.AlsoPinnedTo?.Single())));
                Assert.InRange(read, 3, 30);                                                                // was at least three times for each coin
            }
            finally { Globals.CoinsInValueOrderHeight = prior; }
        }
    }
}
