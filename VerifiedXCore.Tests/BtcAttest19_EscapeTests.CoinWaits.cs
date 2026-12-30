using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Extensions;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A coin a vault made waits for every coin its payment spent. What tells that is read once a block for each vault, however many
    /// requests ask, and from CoinWaitsCountedHeight it counts for the block's budget. Through the node's own block apply.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        /// <summary>
        /// Free coins of the vault as its own payments leave them: each of <paramref name="payments"/> spent <paramref name="spent"/> of the
        /// vault's coins ten Bitcoin blocks ago and made <paramref name="made"/> new ones.
        /// </summary>
        internal static void SeedChange(string uid, int payments, int spent, int made, long sats = 20_000)
        {
            var height = Meta.EventsThroughHeight + BtcAttestRules.Depth - 10;
            var script = BtcAttestStore.ScriptRowForVault(uid)!.ScriptHex;
            string Payment(int p) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{uid}-{p}"))).ToLowerInvariant();
            SeedCoins(uid, script, payments * spent, _ => 1_000, (c, i) =>
                (c.Status, c.FreeOf, c.SpentByTxid, c.SpentInHeight, c.CreatedInHeight, c.RequiredDepthAtCredit) = (VaultCoinStatus.Spent, null, Payment(i / spent), height, height - 10, BtcAttestRules.Depth), "spent");
            SeedCoins(uid, script, payments * made, i => sats + i, (c, i) =>
                (c.Outpoint, c.VaultMade, c.CreatedInHeight, c.RequiredDepthAtCredit) = ($"{Payment(i / made)}:{i % made}", true, height, BtcAttestRules.Depth), "made");
        }

        /// <summary>
        /// Ten requests on a vault whose coins one payment of many coins made: their block fixes each and reads the many once. From the
        /// height those of a vault that spent few count once for the budget, the others for an allowance of their own, and the same when what
        /// the node held is let go between two rows.
        /// </summary>
        [Theory]
        [InlineData(1_000, 0)]
        [InlineData(BtcWithdrawals.FewCoins, 1 + BtcWithdrawals.FewCoins)]
        public async Task RequestsOnCoinsOnePaymentMade_ReadWhatItSpentOnce_AndCountItOnce_FromTheHeight(int spent, int forTheBudget)
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight);
            try
            {
                await Start();
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = Globals.WithdrawalMatchBudgetHeight = 0;
                const int asked = 10;
                async Task<(long Read, long Counted, string Fixed)> Block(bool counted, bool letGo)
                {
                    Globals.CoinWaitsCountedHeight = counted ? Tip : long.MaxValue;
                    var vault = await CreateVault(Tip < H1 + 1 ? H1 + 1 : Tip + 1, keyHolders: Signers);
                    await Deposit(vault.Script, 5_000_000);
                    await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                     // holds the only large coin
                    SeedChange(vault.Uid, 1, spent, 60);                                                        // more than a request looks at from the largest down
                    var requests = Enumerable.Range(0, asked).Select(i => Request(vault.Uid, 0.0001M, feeRate: 10)).ToArray();
                    var counts = CountedAttestStore.Install();
                    BtcWithdrawals.DropKeptBetweenRowsForTests = letGo;
                    try { await Apply(Tip + 1, requests); }
                    finally { BtcWithdrawals.DropKeptBetweenRowsForTests = false; }
                    Assert.Equal(1 + spent, BtcWithdrawals.CoinWaitsReadForTests);
                    var rows = requests.Select(r => Row(r, vault.Uid)).ToList();
                    Assert.All(rows, r => Assert.Equal(VaultWithdrawalState.Pinned, r.State));
                    return (counts.Documents(BtcAttestStore.Coins), BtcWithdrawals.PinBudgetUsedForTests, string.Join(",", rows.Select(r => r.Pins.Single().Inputs.Single().Split(':')[1]).OrderBy(o => int.Parse(o))));
                }
                var before = await Block(counted: false, letGo: false);
                var from = await Block(counted: true, letGo: false);
                var readAgain = await Block(counted: true, letGo: true);

                Assert.InRange(from.Read, spent, spent + 1_000);
                Assert.Equal(before.Read, from.Read);
                Assert.True(readAgain.Read > from.Read, "nothing was let go");
                Assert.Equal(before.Counted + forTheBudget, from.Counted);
                Assert.Equal(from.Counted, readAgain.Counted);
                Assert.Equal("0,1,2,3,4,5,6,7,8,9", from.Fixed);                                               // the smallest that cover it, one each
                Assert.Equal(before.Fixed, from.Fixed);
                Assert.Equal(from.Fixed, readAgain.Fixed);
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight) = prior; }
        }

        /// <summary>
        /// What one vault's coins wait for takes more than a block's whole budget to read. Its requests and another vault's are fixed in
        /// that block all the same. Requests it leaves waiting are fixed by the blocks after, though each of those reads as much again.
        /// </summary>
        [Fact]
        public async Task CoinsThatTakeMoreThanABlocksBudgetToTell_HoldBackNeitherAnotherVaultNorTheirOwnForGood()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight, BtcWithdrawals.PinCoinReadBudgetForTests);
            try
            {
                await Start();
                Globals.VaultPinBudgetHeight = Globals.CoinsInValueOrderHeight = Globals.WithdrawalMatchBudgetHeight = Globals.CoinWaitsCountedHeight = 0;
                var (large, other) = (await CreateVault(H1 + 1, keyHolders: Signers), await CreateVault(Tip + 1, keyHolders: Signers));
                foreach (var vault in new[] { large, other })
                {
                    await Deposit(vault.Script, 5_000_000);
                    await Mine(Request(vault.Uid, 0.001M, feeRate: 100));                                     // holds the only large coin
                }
                SeedChange(large.Uid, 5, 300, 12);
                SeedCoins(other.Uid, BtcAttestStore.ScriptRowForVault(other.Uid)!.ScriptHex, 20, _ => 20_000);
                BtcWithdrawals.PinCoinReadBudgetForTests = 1_500;                                              // the five payments' coins and their vault are 1,501
                VfxTx Ask(string uid) => Request(uid, 0.0001M, feeRate: 10);
                var (own, another) = (Enumerable.Range(0, 3).Select(_ => Ask(large.Uid)).ToList(), Ask(other.Uid));
                await Apply(Tip + 1, own.Append(another).ToArray());
                Assert.Equal(1_501, BtcWithdrawals.CoinWaitsReadForTests);
                Assert.InRange(BtcWithdrawals.PinBudgetUsedForTests, 1, 1_500);                                // counted apart from the budget
                int Fixed() => own.Count(r => Row(r, large.Uid).State == VaultWithdrawalState.Pinned);
                Assert.Equal((3, VaultWithdrawalState.Pinned), (Fixed(), Row(another, other.Uid).State));

                var more = Enumerable.Range(0, 9).Select(_ => Ask(large.Uid)).ToArray();
                own.AddRange(more);
                await Apply(Tip + 1, more);
                Assert.InRange(Fixed(), 4, own.Count - 1);
                for (var block = 0; block < more.Length && Fixed() < own.Count; block++)
                {
                    var before = Fixed();
                    await Apply(Tip + 1);
                    Assert.True(Fixed() > before || Tip % BtcAttestRules.TakeRetryBlocks == 0, "a block fixed none of them"); // held rows have no turn in that one
                }
                Assert.Equal(own.Count, Fixed());
            }
            finally { (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinWaitsCountedHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior; }
        }
    }
}
