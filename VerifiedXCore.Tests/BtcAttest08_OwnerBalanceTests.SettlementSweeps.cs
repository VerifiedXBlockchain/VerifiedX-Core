using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest08_OwnerBalanceTests
    {
        /// <summary>
        /// One hundred delayed sends of vault owners that fall due together. Each vault's figure needs what every replaced key of it holds. A sweep
        /// fixed on each of those keys changes the figure, and not how much is read for it, however many keys the vaults have in all.
        /// </summary>
        [Theory]
        [InlineData(20, 1_000)]
        [InlineData(100, 50)]
        public Task ABatchOfSendsOverManyVaults_ReadsNoMoreOfTheirKeysWithASweepFixedOnEach(int vaults, int keys) => WithSettlementRules(false, async () =>
        {
            const int sends = 100;
            const decimal sat = 0.00000001M;
            Globals.VaultAccountingV3Height = Globals.SweepAndStepAgreeHeight = 1;
            var uids = new List<string>();
            for (var i = 0; i < vaults; i++)
            {
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 100_000_000);
                uids.Add(vault.Uid);
            }
            ReplacedKeysSeed.Keys(uids, keys, Signers.Select(v => v.Address).ToList(), Tip);
            ReplacedKeysSeed.FreeCoins(uids, keys, 1_500); // too small to move alone
            var counts = CountedAttestStore.Install(DbContext.OpenAttestation);
            long Plain(string uid) => BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 1, useTotals: false);

            // What the owner has by the plain walk. The last send of a vault asks for all that is left, or for one sat more.
            var fees = uids.ToDictionary(uid => uid, Plain);
            var order = 1;
            async Task<(long Coins, long Keys, long Transactions, long Walks)> Batch(string step)
            {
                var due = new List<(ReserveTransactions Row, bool Covered)>();
                foreach (var turn in Enumerable.Range(1, sends / vaults))
                    foreach (var (uid, i) in uids.Select((uid, i) => (uid, i)))
                    {
                        if (turn < sends / vaults) { due.Add((WaitingSend(order++, uid, Minter.Address, 0.0001M), true)); continue; }
                        var kept = BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 1);
                        var left = VBTCService.AttestedOwnerSpendable(SmartContractStateTrei.GetSmartContractState(uid)!, Minter.Address, Tip + 1)
                            + (kept - fees[uid]) * sat - 0.0001M * (turn - 1);
                        // Half the vaults keep most of it, so that the next batch has something to send.
                        due.Add((WaitingSend(order++, uid, Minter.Address, i % 2 == 0 ? left + sat : 0.0001M), i % 2 != 0));
                    }
                counts.Reset();
                var (coins, walks) = (BtcAttestStore.FreeCoinsVisitedForTests, BtcCanonicalWithdrawal.SweepWalksForTests);
                Assert.True(await StateData.UpdateTreiFromReserve(due.Select(d => d.Row).ToList(), Globals.LastBlock));
                var read = (BtcAttestStore.FreeCoinsVisitedForTests - coins, counts.Documents(BtcAttestStore.KeyCoins), counts.Transactions, BtcCanonicalWithdrawal.SweepWalksForTests - walks);
                Console.WriteLine($"{vaults} vaults of {keys} keys, {step}: {due.Count} sends went through {read.Item1} free coins and {read.Item2} rows of keys, began {read.Item3} transactions and grouped {read.Item4} keys");
                Assert.Equal(due.Select(d => d.Covered ? ReserveTransactionStatus.Confirmed : ReserveTransactionStatus.CalledBack), due.Select(d => SavedStatus(d.Row)));
                Assert.All(uids, uid => Assert.Equal(fees[uid], BtcWithdrawals.ReadSweepFeesAhead(uid, null, Tip + 1)));
                return read;
            }

            var without = await Batch("no sweep fixed");
            Assert.True(without.Keys >= vaults * keys);
            ReplacedKeysSeed.Sweeps(uids, keys, Tip);
            fees = uids.ToDictionary(uid => uid, Plain);
            Assert.All(uids, uid => Assert.True(fees[uid] > 0));
            foreach (var step in new[] { "a sweep fixed on each key", "the same again" })
            {
                var with = await Batch(step);
                Assert.InRange(with.Coins, 0, without.Coins + sends);
                Assert.InRange(with.Walks, 0, without.Walks + sends);
                Assert.InRange(with.Transactions, 0, without.Transactions + sends);
                Assert.InRange(with.Keys, 0, without.Keys + without.Keys / 4);
            }
            Assert.All(uids, uid => Assert.Equal(fees[uid], Plain(uid)));
        });
    }
}
