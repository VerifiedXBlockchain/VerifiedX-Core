using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        private static List<VaultWithdrawalRow> FixedRows(string uid) => BtcAttestStore.WithdrawalsOf(uid, VaultWithdrawalState.Pinned);

        /// <summary>
        /// Block after block fixes as many withdrawals on one coin each as its budget allows. Each block's start writes what the coins of those before
        /// it are worth, so none is left for a later one.
        /// </summary>
        [Theory]
        [InlineData(false, 1)]
        [InlineData(true, 1)]
        [InlineData(true, 75)] // few coins under each, so that a block fixes more
        public async Task FullBlocksInARow_LeaveNoFixedWithdrawalOfAnEarlierBlockWithoutItsNotes(bool matchingCounted, int vaults)
        {
            const int blocks = 5, asked = 300;
            var prior = (Globals.SweepsInTurnHeight, BudgetHeights());
            try
            {
                await Start();
                BudgetFrom(matchingCounted);
                Globals.SweepsInTurnHeight = 1;
                var uids = new List<string>();
                var each = (blocks * asked + (vaults == 1 ? asked : 0)) / vaults;
                for (var v = 0; v < vaults; v++)
                {
                    var (uid, script) = await VaultOfKeys(1);
                    await MineAndReport(Pay(script, 400_000_000 / vaults)); // what its owner has
                    BtcAttest19_EscapeTests.SeedCoins(uid, BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex, each, i => 25_000 + i % 100, (coin, _) => coin.CreatedInHeight = 1, tag: $"v{v}x");
                    uids.Add(uid);
                }
                List<VaultWithdrawalRow> AllFixed() => uids.SelectMany(FixedRows).ToList();
                var left = new List<(int Fixed, int Without)>();
                for (var i = 0; i < blocks; i++)
                {
                    var height = Tip + 1;
                    await ValidThenApply(height, Enumerable.Range(i * asked, asked).Select(n => Request(uids[vaults == 1 ? 0 : n / each], 20_000, 10)).ToArray());
                    var rows = AllFixed();
                    left.Add((rows.Count(r => r.Pins[0].PinnedAtVfxHeight == height), rows.Count(r => r.CoinSats == null)));
                }
                Console.WriteLine($"matching counted {matchingCounted}, {vaults} vaults: fixed by each block, and without notes after it: {string.Join(", ", left.Select(l => $"{l.Fixed}/{l.Without}"))}");
                Assert.All(left, l => Assert.InRange(l.Fixed, 180, asked - 1)); // the block's budget was spent, not its requests
                Assert.All(AllFixed(), r => Assert.Single(r.Pins.Single().Inputs));
                Assert.All(left, l => Assert.InRange(l.Without, 0, l.Fixed));
            }
            finally
            {
                Globals.SweepsInTurnHeight = prior.SweepsInTurnHeight;
                RestoreBudgetHeights(prior.Item2);
            }
        }

        /// <summary>Below SweepsInTurnHeight a block's start writes the notes it always has: the oldest rows first, until 5,000 units are spent, 25 for a row and 1 for each of its coins.</summary>
        [Fact]
        public async Task BelowTheHeight_ABlockWritesItsNotesUpToTheSameUnits()
        {
            const int count = 420;
            var prior = (Globals.SweepsInTurnHeight, BudgetHeights());
            try
            {
                await Start();
                BudgetFrom(true);
                Globals.SweepsInTurnHeight = long.MaxValue;
                var (uid, script) = await VaultOfKeys(1);
                await MineAndReport(Pay(script, 400_000_000));
                var key = BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
                // Most on one coin, some on two or on forty; asked for in many different blocks.
                static int CoinsOf(int i) => i % 11 == 0 ? 40 : i % 5 == 0 ? 2 : 1;
                string RefOf(int i) => $"note{i:d4}|{uid}";
                var owners = Enumerable.Range(0, count).SelectMany(i => Enumerable.Repeat(i, CoinsOf(i))).ToArray();
                var coins = Enumerable.Range(0, count).Select(_ => new List<(string Outpoint, long Sats)>()).ToArray();
                BtcAttest19_EscapeTests.SeedCoins(uid, key, owners.Length, i => 6_000 + i % 50, (coin, i) =>
                {
                    (coin.Status, coin.FreeOf, coin.PinnedToRef, coin.CreatedInHeight) = (VaultCoinStatus.Pinned, null, RefOf(owners[i]), 3_000 + i % 7);
                    coins[owners[i]].Add((coin.Outpoint, coin.ValueSats));
                }, tag: "noted");
                for (var i = 0; i < count; i++)
                    BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                    {
                        Ref = RefOf(i), RequestHash = $"note{i:d4}", SmartContractUID = uid, AmountSats = coins[i].Sum(c => c.Sats), FeeRate = 10, RequestVfxHeight = 1 + i * 7 % 13,
                        State = VaultWithdrawalState.Pinned, DestinationScriptHex = DestinationHex, Requester = Minter.Address,
                        Pins = new() { new VaultPin { Txid = $"{i:x64}", Inputs = coins[i].Select(c => c.Outpoint).ToList(), FeeRate = 10, FeeSats = 1_540, DestinationSats = coins[i].Sum(c => c.Sats) - 1_540, PinnedAtVfxHeight = Tip } },
                    });
                var waiting = Enumerable.Range(0, count).OrderBy(i => 1 + i * 7 % 13).ThenBy(i => RefOf(i), StringComparer.Ordinal).ToList();
                var written = new List<int>();
                while (waiting.Count > 0)
                {
                    var units = 0; // the row that crosses the limit is still written, none after it
                    var expected = waiting.TakeWhile(i =>
                    {
                        var fits = units < 5_000;
                        units += 25 + CoinsOf(i);
                        return fits;
                    }).ToList();
                    waiting.RemoveRange(0, expected.Count);
                    written.Add(expected.Count);
                    await Apply(Tip + 1);
                    var noted = FixedRows(uid).Where(r => r.CoinSats != null).Select(r => r.Ref).ToHashSet(StringComparer.Ordinal);
                    Assert.Equal(count - waiting.Count, noted.Count);
                    Assert.All(expected, i => Assert.Contains(RefOf(i), noted));
                    Assert.True(written.Count < 20);
                }
                Console.WriteLine($"rows noted by each block: {string.Join(", ", written)}");
                Assert.True(written.Count >= 3);
                Assert.All(FixedRows(uid), r =>
                {
                    Assert.Equal(r.LiveCoins().Select(o => BtcAttestStore.Coin(o)!.ValueSats), r.CoinSats);
                    Assert.Equal(r.LiveCoins().Select(o => BtcAttestStore.Coin(o)!.CreatedInHeight), r.CoinHeights);
                    Assert.Equal(key, r.CoinsKeyScriptHex);
                });
            }
            finally
            {
                Globals.SweepsInTurnHeight = prior.SweepsInTurnHeight;
                RestoreBudgetHeights(prior.Item2);
            }
        }
    }
}
