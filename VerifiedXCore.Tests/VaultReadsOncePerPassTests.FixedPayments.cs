using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>Withdrawals fixed on the vault's current key, five coins each and noted, each sharing its last coin with the next one when they are tied.</summary>
        private void PaymentsFixedOnTheCurrentKey(string uid, int payments, bool tied)
        {
            const int each = 5;
            var script = BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
            string RefOf(int i) => $"{3_000_000 + i:x64}|{uid}";
            var coins = new List<string>();
            BtcAttest19_EscapeTests.SeedCoins(uid, script, payments * each + 1, i => 700 + i % 100, (coin, i) =>
            {
                (coin.Status, coin.FreeOf, coin.PinnedToRef, coin.CreatedInHeight) = (VaultCoinStatus.Pinned, null, RefOf(Math.Min(i / each, payments - 1)), 1);
                coins.Add(coin.Outpoint);
            }, "held");
            for (var i = 0; i < payments; i++)
            {
                var own = Enumerable.Range(i * each, tied ? each + 1 : each).ToList();
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = RefOf(i), RequestHash = $"{3_000_000 + i:x64}", SmartContractUID = uid, AmountSats = 3_000, FeeRate = 1, RequestVfxHeight = Tip, State = VaultWithdrawalState.Pinned,
                    DestinationScriptHex = $"0014{i:x40}", Requester = Minter.Address, CoinSats = own.ConvertAll(c => 700L + c % 100), CoinHeights = own.ConvertAll(_ => 1L), CoinsKeyScriptHex = script,
                    Pins = new() { new VaultPin { Txid = $"{4_000_000 + i:x64}", Inputs = own.ConvertAll(c => coins[c]), FeeRate = 1, FeeSats = 500, DestinationSats = 2_500, PinnedAtVfxHeight = Tip } },
                });
            }
        }

        /// <summary>
        /// Bookings on a vault whose key is due, in turns one that settles a fixed request and one that settles a waiting one. Each changes the vault's
        /// fixed rows or coins, and the next one's figure opens the rows that changed, not all the payments fixed on the key, also when shared coins
        /// tie those to each other and to one whose coins are not noted.
        /// </summary>
        [Theory]
        [InlineData(100, false)]
        [InlineData(1_200, false)]
        [InlineData(1_200, true)]
        public async Task ABlockOfBookings_OpensTheRowsThatChange_HoweverManyPaymentsAreFixedOnTheKey(int payments, bool tied)
        {
            const int count = 20;
            await Start();
            using var heights = new KeyListHeights(this);
            var (uid, script) = await VaultOfKeys(1);
            await MineAndReport(Pay(script, 3_000_000_000));
            var ofFixed = await BookingsOfFixedRequests(uid, script, count);
            var (requests, bookings) = await BookingsWithTheirRequests(uid, script, count);
            PaymentsFixedOnTheCurrentKey(uid, payments, tied);
            if (tied)
            {
                var late = BtcAttestStore.Withdrawal($"{3_000_007:x64}|{uid}")!;
                (late.CoinSats, late.CoinHeights, late.CoinsKeyScriptHex) = (null, null, null);
                BtcAttestStore.SaveWithdrawal(late);
            }
            var due = BtcAttestStore.ScriptRowForVault(uid)!;
            due.RekeyDueSinceVfxHeight = Tip;
            BtcAttestStore.SaveScript(due);

            var block = bookings.SelectMany((b, i) => new[] { ofFixed.Bookings[i], b }).ToArray();
            var height = Next(retry: false);
            Assert.True(BtcWithdrawals.ReadSweepFeesAhead(uid, null, height) > 0); // the block before asked for it too
            var opened = 0;
            VaultFixedRows.OpenedForTests = () => Interlocked.Increment(ref opened);
            try { await Apply(height, block); }
            finally { VaultFixedRows.OpenedForTests = null; }
            Console.WriteLine($"{block.Length} bookings beside {payments} fixed payments{(tied ? " tied to each other" : "")}: {opened} rows opened");
            Assert.All(requests.Concat(ofFixed.Requests), r => Assert.Equal(VaultWithdrawalState.Settled, Row(r, uid).State));
            Assert.InRange(opened, 1, 40 * block.Length);
            Assert.Equal(BtcWithdrawals.ReadSweepFeesAhead(uid, null, height + 1, useTotals: false), BtcWithdrawals.ReadSweepFeesAhead(uid, null, height + 1));
        }

        /// <summary>
        /// Withdrawals fixed on many keys of a vault, one each. Whether a key was replaced or given up comes with its totals, so a figure looks up no more
        /// keys for more of them, and it is what a walk over all rows gives: beside a key that was given up, one whose only coin counts nowhere, one
        /// spelled in two ways, and the current key, before and after it is due.
        /// </summary>
        [Fact]
        public async Task PaymentsFixedOnManyKeys_AreAddedUpWithoutLookingTheirKeysUp()
        {
            var looked = new List<long>();
            foreach (var keys in new[] { 10, 200 })
            {
                await Start();
                using var heights = new KeyListHeights(this);
                var (uid, script) = await VaultOfKeys(1);
                await MineAndReport(Pay(script, 3_000_000_000));
                ReplacedKeysSeed.Keys(new[] { uid }, keys, _pool.Select(v => v.Address).ToList(), Tip);
                string KeyOf(int i) => i < keys ? ReplacedKeysSeed.Script(uid, i + 1) : BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
                void Fix(int i, string at)
                {
                    var (ofRequest, coin) = ($"{3_000_000 + i:x64}|{uid}", $"{7_000_000 + i:x64}:0");
                    var spent = i == 3; // as after a rewind: no longer held, and worth less than its input costs
                    BtcAttestStore.SaveCoin(new VaultCoinRow
                    {
                        Outpoint = coin, SmartContractUID = uid, ScriptHex = at, ValueSats = spent ? 60 : 5_000 + i, CreatedInHeight = 1, CreditedAtVfxHeight = 1,
                        Status = spent ? VaultCoinStatus.Unspent : VaultCoinStatus.Pinned, PinnedToRef = spent ? null : ofRequest, FreeOf = spent ? uid : null,
                    }, null);
                    BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                    {
                        Ref = ofRequest, RequestHash = $"{3_000_000 + i:x64}", SmartContractUID = uid, AmountSats = 3_000, FeeRate = 1, RequestVfxHeight = Tip, State = VaultWithdrawalState.Pinned,
                        DestinationScriptHex = $"0014{i:x40}", Requester = Minter.Address, CoinSats = new() { spent ? 60 : 5_000 + i }, CoinHeights = new() { 1 }, CoinsKeyScriptHex = at,
                        Pins = new() { new VaultPin { Txid = $"{4_000_000 + i:x64}", Inputs = new() { coin }, FeeRate = 1, FeeSats = 500, DestinationSats = 2_500, PinnedAtVfxHeight = Tip } },
                    });
                }
                for (var i = 0; i <= keys; i++) Fix(i, KeyOf(i));
                var height = Next(retry: false);
                long Figure()
                {
                    var figure = BtcWithdrawals.ReadSweepFeesAhead(uid, null, height);
                    Assert.Equal(BtcWithdrawals.ReadSweepFeesAhead(uid, null, height, useTotals: false), figure);
                    return figure;
                }
                var all = Figure();
                Assert.True(all > 0);

                var given = BtcAttestStore.ScriptRow(KeyOf(5))!;
                given.StrandedSinceVfxHeight = Tip;
                BtcAttestStore.SaveScript(given);
                var without = Figure();
                Assert.True(without < all, $"{without} without the key that was given up, {all} with it");

                var due = BtcAttestStore.ScriptRowForVault(uid)!;
                due.RekeyDueSinceVfxHeight = Tip;
                BtcAttestStore.SaveScript(due);
                Assert.True(Figure() > without);

                var before = BtcAttestStore.ScriptRowCallsForTests;
                BtcWithdrawals.ReadSweepFeesAhead(uid, null, height);
                looked.Add(BtcAttestStore.ScriptRowCallsForTests - before);

                // A coin that spells its key's script in another way has no totals under it. It is the same key's all the same: one sweep takes
                // both and leaves the dust once, where two would leave it twice.
                before = Figure();
                Fix(keys + 1, KeyOf(8).ToUpperInvariant());
                Assert.Equal(5_000 + keys + 1, Figure() - before);
            }
            Assert.Equal(looked[0], looked[1]);
            Assert.InRange(looked[1], 0, 3);
        }
    }
}
