using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Kept payments held in memory from block to block (KeptPaymentsCache): an ordinary output in about its own size on Bitcoin,
    /// counted at what the heap holds of it; a vault whose payments are too large to keep read once a block, letting nothing kept go.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        /// <summary>A vault with <paramref name="payments"/> kept payments, each spending one of its coins to that many ordinary outputs elsewhere.</summary>
        private async Task<(string Uid, Script Script)> AVaultWithKeptPaymentsOf(int payments, int outputsEach, bool shortScripts = false)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await OwnerBalanceHeld(vault.Uid, vault.Script);
            await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, outputsEach * 600L + 20_000)).ToArray()));
            foreach (var coin in BtcAttestStore.FreeCoinsOf(vault.Uid).Where(c => c.ValueSats == outputsEach * 600L + 20_000).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList())
            {
                var outputs = Enumerable.Range(0, outputsEach)
                    .Select(_ => (shortScripts ? new NBitcoin.Key().PubKey.WitHash.ScriptPubKey : Elsewhere(), 600L)).ToList();
                outputs.Add((vault.Script, coin.ValueSats - outputsEach * 600L - 10_000));
                await MineAndReport(Pay(new[] { OutPointOf(coin) }, outputs.ToArray()));
            }
            Assert.Equal(payments, BtcAttestStore.PaymentsOf(vault.Uid).Count);
            return (vault.Uid, vault.Script);
        }

        /// <summary>A vault's kept set read and its index by destination built, nothing of either left on the caller's stack.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void IndexBuilt(string uid, long from, long vfxHeight) =>
            KeptPaymentsCache.Reduced(KeptPaymentsCache.PackedSeenSince(uid, from, vfxHeight, null), Destination.ToHex(), new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        [Fact]
        public async Task KeptPaymentsInMemory_HoldAnOrdinaryOutputInAboutItsSizeOnBitcoin_CountedAsTheHeapHoldsThem()
        {
            const int payments = 20, outputsEach = 2_000;
            await Start();
            var vault = await AVaultWithKeptPaymentsOf(payments, outputsEach);
            var from = Tip + 1 - BtcAttestRules.RememberedPaymentBlocks;
            KeptPaymentsCache.ClearForTests();
            var read = KeptPaymentsCache.SeenSince(vault.Uid, from, Tip + 1, null);
            Assert.Equal(payments, read.Count);
            read = null;
            // Their index by destination built too: it is counted with them from when they are kept.
            IndexBuilt(vault.Uid, from, Tip + 1);
            KeptPaymentsCache.NextBlockForTests(); // what the block made of them let go: what is kept from block to block stays
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var holding = GC.GetTotalMemory(true);
            var (counted, transactions) = KeptPaymentsCache.SizeForTests;
            KeptPaymentsCache.ClearForTests(); // and what letting it go gives back is what it held (the store's own pages stay as they were)
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            var grown = holding - GC.GetTotalMemory(true);
            Assert.Equal(payments, transactions);
            // 34 bytes an output on Bitcoin (a value, the script's length and 25 bytes of script), and 16 for its entry in the index.
            var perOutput = counted / (double)(payments * (outputsEach + 1));
            Assert.True(perOutput < 61, $"{perOutput:F1} bytes counted an output");
            Assert.True(counted >= grown * 0.9 && counted <= grown * 1.6, $"{counted} bytes counted, it held {grown}");
        }

        [Fact]
        public async Task AVaultsKeptPaymentsTooLargeToKeep_AreReadOnceABlock_AndLetNothingKeptGo()
        {
            await Start();
            var small = await AVaultWithKeptPaymentsOf(2, 50);
            var large = await AVaultWithKeptPaymentsOf(6, 1_000);
            var from = Tip + 1 - BtcAttestRules.RememberedPaymentBlocks;
            KeptPaymentsCache.ClearForTests();
            KeptPaymentsCache.MaxBytesForTests = 60_000; // the small vault's fit, the large one's (some 230 KB) do not
            Assert.Equal(2, KeptPaymentsCache.SeenSince(small.Uid, from, Tip + 1, null).Count);
            var kept = KeptPaymentsCache.SizeForTests;
            Assert.Equal(2, kept.Transactions);
            var reads = KeptPaymentsCache.StoreReadsForTests;
            for (var i = 0; i < 5; i++) Assert.Equal(6, KeptPaymentsCache.SeenSince(large.Uid, from, Tip + 1, null).Count);
            Assert.Equal(reads + 1, KeptPaymentsCache.StoreReadsForTests); // once in the block
            Assert.Equal(kept, KeptPaymentsCache.SizeForTests); // not kept, and nothing kept let go for it
            Assert.Equal(2, KeptPaymentsCache.SeenSince(small.Uid, from, Tip + 1, null).Count);
            Assert.Equal(reads + 1, KeptPaymentsCache.StoreReadsForTests);
            // The next block reads it once again; the small vault's stay kept.
            for (var i = 0; i < 3; i++) Assert.Equal(6, KeptPaymentsCache.SeenSince(large.Uid, from, Tip + 2, null).Count);
            Assert.Equal(2, KeptPaymentsCache.SeenSince(small.Uid, from, Tip + 2, null).Count);
            Assert.Equal(reads + 2, KeptPaymentsCache.StoreReadsForTests);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ManyRequestsOfAVaultWhosePaymentsAreTooLargeToKeep_ReadThemOnceInTheirBlock_SettlingAsReadFromTheStore(bool tooLarge)
        {
            const int requests = 30;
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                var vault = await AVaultWithKeptPaymentsOf(6, 1_000);
                // Payments of its key to the requests' address too, which settle some of them as they are matched.
                await MineAndReport(Pay(null, Enumerable.Range(0, 5).Select(_ => (vault.Script, 300_000L)).ToArray()));
                foreach (var (coin, i) in BtcAttestStore.FreeCoinsOf(vault.Uid).Where(c => c.ValueSats == 300_000).OrderBy(c => c.Outpoint, StringComparer.Ordinal).Select((c, i) => (c, i)).ToList())
                    await MineAndReport(Spending(coin, (Destination, 9_300L - 50 * i), (vault.Script, coin.ValueSats - 600 - (9_300L - 50 * i))));
                KeptPaymentsCache.ClearForTests();
                if (tooLarge) KeptPaymentsCache.MaxBytesForTests = 20_000;
                var txs = Enumerable.Range(0, requests).Select(i => Request(vault.Uid, 10_000, 2 + i)).ToArray();
                var reads = KeptPaymentsCache.StoreReadsForTests;
                await ValidThenApply(Next(retry: false), txs);
                Assert.True(KeptPaymentsCache.StoreReadsForTests - reads <= 1, $"{KeptPaymentsCache.StoreReadsForTests - reads} reads in the requests' block");
                reads = KeptPaymentsCache.StoreReadsForTests;
                await Apply(Next(retry: true)); // every waiting row tried again, matched to the payments as kept
                Assert.Equal(tooLarge ? reads + 1 : reads, KeptPaymentsCache.StoreReadsForTests); // once, or not at all when kept
                Assert.Equal(0, KeptPaymentsCache.BlockReadsForTests); // what the block held for its matching went with it
                var outcome = string.Join("\n", txs.Select(t => Row(t, vault.Uid)).Select(r => $"{r.State}|{r.SettledTxid}|{r.WaitingReason}"));
                Assert.Contains("Settled|", outcome);
                Assert.Equal(tooLarge ? 0 : 11, KeptPaymentsCache.SizeForTests.Transactions);
                Assert.Equal(5, txs.Count(t => Row(t, vault.Uid).State == VaultWithdrawalState.Settled));
            }
            finally { RestoreBudgetHeights(prior); }
        }
    }
}
