using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A request that may take coins from withdrawals that stopped moving must outbid every live transaction of each one it
    /// takes from, by real sizes. Each holder's transactions are checked once, not once for every coin of it the request
    /// would spend, and each transaction's size is worked out once while its row is held: requests that wait against a
    /// withdrawal of many coins and raises no longer size its transactions again and again. The holders are read once per
    /// read of the vault's pinned withdrawals, not once per coin they hold. The same requests wait, for the same reason.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        [Fact]
        public async Task RequestsAgainstAStoppedWithdrawalOfManyCoinsAndRaises_SizeEachTransactionOnce_AndReadEachHolderOnce()
        {
            const int waiting = 10;
            var prior = Globals.ReplacementRealSizeHeight;
            try
            {
                Globals.ReplacementRealSizeHeight = 1;                 // real sizes are compared
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 2_000_000);
                await Mine(Request(vault.Uid, 0.001M, feeRate: 100));  // the owner's balance, never taken by these
                // The first holds 31 coins of 1,250 sats at 10 sat/vB, raised seven times: eight live transactions.
                var smalls = Pay(null, Enumerable.Range(0, 31).Select(_ => (vault.Script, 1_250L)).ToArray());
                await MineAndReport(smalls);
                var first = await Mine(Request(vault.Uid, 0.0003875M, feeRate: 10));
                for (var rate = 11; rate <= 17; rate++) await Mine(Bump(vault.Uid, first.Hash, rate));
                Assert.Equal(8, Row(first, vault.Uid).Pins.Count(p => !p.Dead));
                // The second holds one coin of 10,000 sats at 17 sat/vB, its outpoint after all of the first's: the first of at most
                // 64 payments whose transaction id sorts after the first's (each does with even odds).
                var single = Enumerable.Range(0, 64).Select(_ => Pay(vault.Script, 10_000))
                    .First(t => string.CompareOrdinal(t.GetHash().ToString(), smalls.GetHash().ToString()) > 0);
                await MineAndReport(single);
                var second = await Mine(Request(vault.Uid, 0.0001M, feeRate: 17));
                Assert.Empty(BtcAttestStore.FreeCoinsOf(vault.Uid));
                await AdvanceTo(Row(second, vault.Uid).Pins.Single().PinnedAtVfxHeight + Stuck - 1);
                if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);

                // Requests of 48,000 sats at 20 sat/vB: each would spend the second's coin and the first's 31, pays enough fee to
                // replace both, outbids the first's eight transactions by real sizes and not the second's. They wait.
                var requests = Enumerable.Range(0, waiting).Select(_ => Request(vault.Uid, 0.00048M, feeRate: 20)).ToArray();
                var height = Tip + 1;
                foreach (var tx in requests)
                {
                    var (ok, why) = await Verify(tx, height);
                    Assert.True(ok, why);
                }
                var sizes = BtcCanonicalWithdrawal.SignedSizesForTests;
                await Apply(height, requests);
                var sized = BtcCanonicalWithdrawal.SignedSizesForTests - sizes;
                Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Waiting, Row(r, vault.Uid).State));
                // Each request's own transaction once, and the holders' nine once for the pass.
                Assert.Equal(waiting + 9, sized);

                // The retry: the same, and each holder row read once.
                var retryHeight = (Tip / BtcAttestRules.TakeRetryBlocks + 1) * BtcAttestRules.TakeRetryBlocks;
                await AdvanceTo(retryHeight - 1);
                var counts = CountedAttestStore.Install();
                sizes = BtcCanonicalWithdrawal.SignedSizesForTests;
                await Apply(retryHeight);
                sized = BtcCanonicalWithdrawal.SignedSizesForTests - sizes;
                Assert.All(requests, r => Assert.Equal(VaultWithdrawalState.Waiting, Row(r, vault.Uid).State));
                Assert.Equal(waiting + 9, sized);
                // The pass read every waiting row and the vault's pinned rows once each: fewer rows than the first's 31 coins.
                // Read again for every coin it holds, the first's row alone was read 31 times.
                var rows = counts.Documents(BtcAttestStore.Withdrawals);
                Assert.True(rows < 31, $"{rows} withdrawal rows read in the retry");
            }
            finally { Globals.ReplacementRealSizeHeight = prior; }
        }
    }
}
