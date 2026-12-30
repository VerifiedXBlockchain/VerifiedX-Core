using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What matching holds outside the cache's limit is let go when the block ends: the views of the last destination a kept vault was
    /// asked for, and a large vault's payments since a mark, which are held with the block's other reads within the block's limit. What is
    /// matched, read from the state and counted is the same however little the block may hold.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        private static void KeptTo(string vault, int count, string scriptHex, long seenAt, int from)
        {
            for (var i = from; i < from + count; i++)
                BtcAttestStore.SavePayment(new VaultPaymentRow
                {
                    Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault}|{i}")).ToString(), SmartContractUID = vault, TxHex = "",
                    Inputs = new List<string> { new string('a', 64) + ":" + i }, InputSats = 2_000, BitcoinHeight = 1, SeenAtVfxHeight = seenAt,
                    Outputs = new List<BtcTxOutput> { new() { ScriptHex = scriptHex, Sats = 1_000 } },
                });
        }

        [Fact]
        public async Task TheViewsOfAKeptVaultsLastDestination_AreLetGoWhenTheBlockEnds_AndMadeAgainTheSame()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            var destination = "0014" + new string('d', 40);
            KeptTo(vault.Uid, 50, destination, Tip, 0);
            KeptPaymentsCache.ClearForTests();
            var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var set = KeptPaymentsCache.PackedSeenSince(vault.Uid, 0, Tip + 1, null);
            var views = KeptPaymentsCache.Reduced(set, destination, own);
            Assert.Equal(50, views.Count);
            Assert.Equal(1, KeptPaymentsCache.SetsWithViewsForTests);
            Assert.Same(views, KeptPaymentsCache.Reduced(set, destination, own)); // within the block, the same views
            KeptPaymentsCache.BlockEnded();
            Assert.Equal(0, KeptPaymentsCache.SetsWithViewsForTests);
            Assert.Same(set, KeptPaymentsCache.PackedSeenSince(vault.Uid, 0, Tip + 2, null)); // the payments stay kept
            var again = KeptPaymentsCache.Reduced(set, destination, own);
            Assert.NotSame(views, again);
            Assert.Equal(views.Select(v => (v.Txid, string.Join(",", v.Outputs.Select(o => $"{o.ScriptHex}:{o.Sats}")))),
                again.Select(v => (v.Txid, string.Join(",", v.Outputs.Select(o => $"{o.ScriptHex}:{o.Sats}")))));
        }

        /// <summary>A vault's kept set read, and the views of one destination made of it; only a weak reference to the set is given back.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static WeakReference ViewsMadeOf(string vault, string destination, long vfxHeight)
        {
            var set = KeptPaymentsCache.PackedSeenSince(vault, 0, vfxHeight, null);
            Assert.NotEmpty(KeptPaymentsCache.Reduced(set, destination, new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
            return new WeakReference(set);
        }

        /// <summary>
        /// A kept vault's set let go of within a block, to keep the cache within its limit, is let go of with the views of its last
        /// destination at once, not at the block's end: no set the limit no longer counts stays in memory for the rest of the block.
        /// </summary>
        [Fact]
        public async Task AKeptSetLetGoOfWithinABlock_LetsGoOfItsViewsAtOnce_NotAtTheBlocksEnd()
        {
            await Start();
            var first = await CreateVault(Tip + 1, keyHolders: Signers);
            var second = await CreateVault(Tip + 1, keyHolders: Signers);
            var destination = "0014" + new string('d', 40);
            KeptTo(first.Uid, 200, destination, Tip, 0);
            KeptTo(second.Uid, 200, destination, Tip, 1_000);
            KeptPaymentsCache.ClearForTests();
            var weak = ViewsMadeOf(first.Uid, destination, Tip + 1);
            Assert.Equal(1, KeptPaymentsCache.SetsWithViewsForTests);
            // Room for one of the two only: the second read lets the first go.
            KeptPaymentsCache.MaxBytesForTests = KeptPaymentsCache.SizeForTests.Bytes * 3 / 2;
            KeptPaymentsCache.PackedSeenSince(second.Uid, 0, Tip + 1, null);
            Assert.Equal(0, KeptPaymentsCache.SetsWithViewsForTests);
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Assert.False(weak.IsAlive, "the first vault's set, let go of, is still held with its views until the block ends");
        }

        /// <summary>
        /// What a kept set worked out of its vault's own keys (the key scripts twice over, which the cache's limit does not count) is let go
        /// when the block ends, while the set itself stays kept; the next block works it out again, to the same views.
        /// </summary>
        [Fact]
        public async Task AKeptSetsSumsOfTheVaultsOwnKeys_AreLetGoWhenTheBlockEnds()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            var destination = "0014" + new string('d', 40);
            KeptTo(vault.Uid, 5, destination, Tip, 0);
            KeptPaymentsCache.ClearForTests();
            var own = BtcAttestStore.ScriptRowsForVault(vault.Uid).Select(k => k.ScriptHex).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var set = KeptPaymentsCache.PackedSeenSince(vault.Uid, 0, Tip + 1, null);
            var views = KeptPaymentsCache.Reduced(set, destination, own);
            Assert.Equal(1, KeptPaymentsCache.SetsHoldingOwnKeysForTests);
            KeptPaymentsCache.BlockEnded();
            Assert.Equal(0, KeptPaymentsCache.SetsHoldingOwnKeysForTests);
            Assert.Same(set, KeptPaymentsCache.PackedSeenSince(vault.Uid, 0, Tip + 2, null)); // the payments stay kept
            Assert.Equal(views.Select(v => string.Join(",", v.Outputs.Select(o => $"{o.ScriptHex}:{o.Sats}"))),
                KeptPaymentsCache.Reduced(set, destination, own).Select(v => string.Join(",", v.Outputs.Select(o => $"{o.ScriptHex}:{o.Sats}"))));
        }

        [Fact]
        public async Task AClaimOnAnotherVault_KeepsThePaymentsSinceAMark_AndAClaimOnThisOneReadsAgain()
        {
            var prior = DevnetMatchHeights();
            var units = BtcWithdrawals.LargeVaultUnitsForTests;
            try
            {
                await Start();
                (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                BtcWithdrawals.LargeVaultUnitsForTests = 20;
                var first = await CreateVault(Tip + 1, keyHolders: Signers);
                var other = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(first.Script, 1_000));
                var height = Tip + 1;
                var elsewhere = "0014" + new string('c', 40);
                VerifiedXCore.Data.StateWriteContext.SetHeight(Tip);
                try
                {
                    KeptTo(first.Uid, 30, elsewhere, Tip, 0);
                    KeptTo(other.Uid, 1, elsewhere, Tip, 0);
                }
                finally { VerifiedXCore.Data.StateWriteContext.Clear(); }
                Assert.True(BtcWithdrawals.IsLargeVault(first.Uid, height, null));
                var keysAtMark = BtcWithdrawals.KeyRowsOf(first.Uid);
                VaultWithdrawalRow RequestAtMark() => new()
                {
                    Ref = $"{Guid.NewGuid():N}|{first.Uid}", SmartContractUID = first.Uid, RequestHash = Guid.NewGuid().ToString("N"),
                    Requester = Signers[0].Address, AmountSats = 100_000, FeeRate = 5, RequestVfxHeight = Tip,
                    State = VaultWithdrawalState.Waiting, DestinationScriptHex = "0014" + new string('a', 40),
                    MatchMark = new MatchMark { Height = Tip, ShortSats = long.MaxValue / 4, BackingSats = 0, KeyRows = keysAtMark.Count, KeyStamp = keysAtMark.Stamp, Since = Tip },
                };
                void Claim(string uid)
                {
                    var payment = BtcAttestStore.PaymentsOf(uid).First();
                    payment.ClaimedByRef = $"{Guid.NewGuid():N}|{uid}";
                    VerifiedXCore.Data.StateWriteContext.SetHeight(height);
                    try { BtcAttestStore.SavePayment(payment); }
                    finally { VerifiedXCore.Data.StateWriteContext.Clear(); }
                }
                KeptPaymentsCache.ClearForTests();
                var before = KeptPaymentsCache.StoreReadsForTests;
                Assert.False(BtcWithdrawals.HeldForVaultTurn(RequestAtMark(), height, null));
                Assert.Equal(before + 1, KeptPaymentsCache.StoreReadsForTests);
                Claim(other.Uid);
                Assert.False(BtcWithdrawals.HeldForVaultTurn(RequestAtMark(), height, null));
                Assert.Equal(before + 1, KeptPaymentsCache.StoreReadsForTests);
                Claim(first.Uid);
                Assert.False(BtcWithdrawals.HeldForVaultTurn(RequestAtMark(), height, null));
                Assert.Equal(before + 2, KeptPaymentsCache.StoreReadsForTests);
                KeptPaymentsCache.ForgetAll();
                Assert.False(BtcWithdrawals.HeldForVaultTurn(RequestAtMark(), height, null));
                Assert.Equal(before + 3, KeptPaymentsCache.StoreReadsForTests);

                // Moving two scripts between vaults leaves the count unchanged but invalidates the old mark.
                var oldKey = BtcAttestStore.ScriptRowForVault(first.Uid)!;
                var replacement = BtcAttestStore.ScriptRowForVault(other.Uid)!;
                (oldKey.SmartContractUID, replacement.SmartContractUID) = (other.Uid, first.Uid);
                VerifiedXCore.Data.StateWriteContext.SetHeight(height);
                try
                {
                    BtcAttestStore.SaveScript(oldKey);
                    BtcAttestStore.SaveScript(replacement);
                    var changed = BtcWithdrawals.KeyRowsOf(first.Uid);
                    Assert.Equal(keysAtMark.Count, changed.Count);
                    Assert.NotEqual(keysAtMark.Stamp, changed.Stamp);
                    var row = RequestAtMark();
                    Assert.True(BtcWithdrawals.HeldForVaultTurn(row, height, null));
                    Assert.True(row.MatchMark!.Void);
                }
                finally { VerifiedXCore.Data.StateWriteContext.Clear(); }
            }
            finally
            {
                BtcWithdrawals.LargeVaultUnitsForTests = units;
                KeptPaymentsCache.ClearForTests();
                BtcWithdrawals.ForgetLargeVaultReads();
                RestoreMatchHeights(prior);
            }
        }

        /// <summary>A large vault with two held rows marked at two heights, and payments written since each mark; its rows tried at a block's start.</summary>
        private async Task<(string Outcome, long Claims, long Peak, int HeldAfter)> MarkedRowsTried(long? blockLimit)
        {
            await Start();
            (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
            BtcWithdrawals.LargeVaultUnitsForTests = 20;
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 1_000));
            while (Tip < 40) await Apply(Tip + 1);
            while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
            var (older, newer) = (Tip - 20, Tip - 10);
            var elsewhere = "0014" + new string('c', 40);
            void At(long height, int count, int from)
            {
                VerifiedXCore.Data.StateWriteContext.SetHeight(height);
                try { KeptTo(vault.Uid, count, elsewhere, height, from); }
                finally { VerifiedXCore.Data.StateWriteContext.Clear(); }
            }
            At(Tip - 30, 30, 0);  // before both marks
            At(older, 6, 30);     // since the older mark only
            At(newer, 4, 36);     // since both
            Assert.True(BtcWithdrawals.IsLargeVault(vault.Uid, Tip + 1, null));
            var keysAtMark = BtcWithdrawals.KeyRowsOf(vault.Uid);
            var refs = new List<string>();
            foreach (var (mark, heldSince) in new[] { (newer, Tip - 5), (older, Tip - 4) })
            {
                var row = new VaultWithdrawalRow
                {
                    Ref = $"{refs.Count}{Guid.NewGuid():N}|{vault.Uid}", SmartContractUID = vault.Uid, RequestHash = Guid.NewGuid().ToString("N"), Requester = Signers[0].Address,
                    AmountSats = 100_000, FeeRate = 5, RequestVfxHeight = Tip - 6, State = VaultWithdrawalState.Waiting,
                    WaitingReason = BtcWithdrawals.PinBudgetWaitingReason, HeldSinceVfxHeight = heldSince,
                    DestinationScriptHex = "0014" + new string((char)('a' + refs.Count), 40),
                    MatchMark = new MatchMark { Height = mark, ShortSats = long.MaxValue / 4, BackingSats = 0, KeyRows = keysAtMark.Count, KeyStamp = keysAtMark.Stamp, Since = heldSince },
                };
                BtcAttestStore.SaveWithdrawal(row);
                refs.Add(row.Ref);
            }
            KeptPaymentsCache.ClearForTests();
            KeptPaymentsCache.BlockMaxBytesForTests = blockLimit;
            var claims = BtcWithdrawals.ClaimsMatchedForTests;
            await Apply(Tip + 1); // the held rows tried at its start, each matched to the payments since its mark
            claims = BtcWithdrawals.ClaimsMatchedForTests - claims;
            var outcome = string.Join("\n", refs.Select(r => BtcAttestStore.Withdrawal(r)!).Select(r => $"{r.State}|{r.WaitingReason}|{r.MatchMark?.Height}|{r.MatchMark?.Void}"));
            return (outcome, claims, KeptPaymentsCache.BlockPeakBytesForTests, KeptPaymentsCache.BlockReadsForTests);
        }

        [Fact]
        public async Task ALargeVaultsPaymentsSinceAMark_AreHeldWithTheBlocksReads_WithinItsLimit_AndLetGoWhenItEnds()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                var held = await MarkedRowsTried(null);
                Assert.True(held.Claims >= 2, $"{held.Claims} rows matched");
                Assert.True(held.Peak > 0, "the payments since the marks were not counted with the block's reads");
                Assert.Equal(0, held.HeldAfter); // let go when the block ended
                var none = await MarkedRowsTried(1); // nothing may be held: each is read again when asked
                Assert.Equal(held.Outcome, none.Outcome);
                Assert.Equal(held.Claims, none.Claims);
                Assert.True(none.Peak <= 1, $"{none.Peak} bytes held over a limit of 1");
            }
            finally
            {
                (BtcWithdrawals.LargeVaultUnitsForTests, KeptPaymentsCache.BlockMaxBytesForTests) = (null, null);
                RestoreMatchHeights(prior);
            }
        }
    }
}
