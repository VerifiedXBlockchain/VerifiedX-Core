using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task PaymentWindow_UsesOnlyTheIndex_AcrossReplacementRollbackAndRestart()
        {
            await Start();
            const string vault = "Vault:1";
            var other = new string('v', 210) + ":2";
            KeptAtHeight(vault, 1, 99, "51", 500);
            KeptAtHeight(vault, 2, 100, "51", 501);
            KeptAtHeight(vault, 3, 100, "51", 502);
            KeptAtHeight(other, 4, 101, "51", 503);
            var counts = CountedAttestStore.Install();
            var db = BtcAttestStore.Db;
            var plan = db.GetCollection(BtcAttestStore.PaymentHeights).Query()
                .Where(BtcAttestStore.PaymentHeightRange(db, vault, 100)).Select("{ exists: ANY(*._id) }").GetPlan();
            Assert.Equal("index", plan["lookup"]["loader"].AsString);
            Assert.StartsWith("INDEX RANGE", plan["index"]["mode"].AsString);
            void Check(string uid, long from)
            {
                var expected = BtcAttestStore.PaymentsOf(uid).Any(p => p.SeenAtVfxHeight >= from);
                counts.Reset();
                Assert.Equal(expected, BtcAttestStore.HasPaymentsSeenSince(uid, from));
                Assert.Equal(0, counts.Queries(BtcAttestStore.Payments));
            }
            foreach (var uid in new[] { vault, "VAULT:1", "va\u200dult:1", other, "|long", "Vault:12" })
                foreach (var from in new long[] { -1, 99, 100, 101, 102 }) Check(uid, from);
            var moved = BtcAttestStore.PaymentsOf(vault).Where(p => p.SeenAtVfxHeight == 100).ToList();
            Assert.Equal(2, moved.Count);
            moved[0].SeenAtVfxHeight = 98;
            BtcAttestStore.SavePayment(moved[0]);
            Check(vault, 100);
            BtcAttestStore.Db.BeginTrans();
            try
            {
                moved[1].SeenAtVfxHeight = 98;
                BtcAttestStore.SavePayment(moved[1]);
                Check(vault, 100);
                Check(vault, 99);
            }
            finally { DbContext.Rollback("test", "restore the payment window"); }
            Check(vault, 100);
            BtcAttestStore.SavePayment(moved[1]);
            counts = CountedAttestStore.Install();
            Check(vault, 100);
            Check(vault, 99);
            Check(other, 101);
        }

        [Fact]
        public async Task PaymentWindow_RefreshesAfterAVaultWriteAndAtTheNextBlock()
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(true);
                const string vault = "Vault:1";
                var height = Tip + BtcAttestRules.RememberedPaymentBlocks;
                var counts = CountedAttestStore.Install();
                BtcWithdrawals.OnBlockStart(height);
                using (new BtcWithdrawals.ApplyingPins(height, null))
                {
                    counts.Reset();
                    Assert.False(BtcWithdrawals.HasPaymentInWindow(vault, height, null));
                    KeptAtHeight("other", 1, Tip, "51", 500);
                    counts.Reset();
                    Assert.False(BtcWithdrawals.HasPaymentInWindow(vault, height, null));
                    Assert.Equal(0, counts.Queries(BtcAttestStore.PaymentHeights));
                    KeptAtHeight("VAULT:1", 2, Tip, "51", 501);
                    counts.Reset();
                    Assert.True(BtcWithdrawals.HasPaymentInWindow(vault, height, null));
                    Assert.True(BtcWithdrawals.HasPaymentInWindow(vault, height, null));
                    Assert.Equal(1, counts.Queries(BtcAttestStore.PaymentHeights));
                }
                BtcWithdrawals.OnBlockStart(height + 1);
                using var next = new BtcWithdrawals.ApplyingPins(height + 1, null);
                Assert.False(BtcWithdrawals.HasPaymentInWindow(vault, height + 1, null));
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ClosingRows_OneWindowReadAndOnePaymentChargePerVault(bool expiry)
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 0.01M, Signers[0]));
                var requests = Enumerable.Range(0, 3).Select(_ => RequestBy(Signers[0], vault.Uid, 10_000, 2)).ToArray();
                await ValidThenApply(Next(retry: false), requests);
                Assert.All(requests, t => Assert.Equal(VaultWithdrawalState.Waiting, Row(t, vault.Uid).State));
                KeptAtHeight(vault.Uid, 1, Tip, "51", 501);
                BudgetFrom(true);
                var height = expiry ? Tip + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1 : Next(retry: false);
                if (height % BtcAttestRules.TakeRetryBlocks == 0) height++;
                var counts = CountedAttestStore.Install();
                if (expiry) await Apply(height);
                else await ValidThenApply(height, requests.Select(t => Cancel(Signers[0], vault.Uid, t.Hash)).ToArray());
                Assert.All(requests, t => Assert.Equal(expiry ? VaultWithdrawalState.Expired : VaultWithdrawalState.Cancelled, Row(t, vault.Uid).State));
                Assert.Equal(1, counts.Documents(BtcAttestStore.Payments));
                Assert.Equal(1, counts.Queries(BtcAttestStore.PaymentHeights));
                Assert.Equal(2 + requests.Length * (BtcWithdrawals.CloseCharge + BtcWithdrawals.PinMatchCharge), BtcWithdrawals.ClosesUsedForTests);
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Fact]
        public async Task ARequestCountsTheWholePaymentReadEvenWhenItExceedsTheVaultShare()
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(vault.Uid, vault.Script);
                KeptWideOn(vault.Uid, 1600, 0);
                BudgetFrom(true, blockBudget: 300);
                var counts = CountedAttestStore.Install();
                var request = Request(vault.Uid, 10_000, 3);
                await ValidThenApply(Next(retry: false), request);
                Assert.Equal(VaultWithdrawalState.Waiting, Row(request, vault.Uid).State);
                Assert.Equal(1, counts.Documents(BtcAttestStore.Payments));
                var units = 1L + (1601 + BtcWithdrawals.OutputsPerUnit - 1) / BtcWithdrawals.OutputsPerUnit + BtcWithdrawals.PinMatchCharge;
                Assert.Equal(units, BtcWithdrawals.VaultMatchUsedForTests(vault.Uid));
                Assert.True(BtcWithdrawals.PinBudgetUsedForTests >= units + BtcWithdrawals.PinTryCharge);
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Fact]
        public async Task AStandingMarkCountsItsKeysOnceAndSurvivesAnUnrelatedKeyWrite()
        {
            var prior = BudgetHeights();
            var large = BtcWithdrawals.LargeVaultUnitsForTests;
            try
            {
                await Start();
                var vault = await VaultOfKeys(4);
                var other = await CreateVault(Tip + 1, keyHolders: Signers);
                var unrelated = BtcAttestStore.ScriptRowForVault(other.Uid)!;
                KeptAtHeight(vault.Uid, 1, Tip, "51", 501);
                var keys = BtcWithdrawals.KeyRowsOf(vault.Uid);
                BudgetFrom(true);
                BtcWithdrawals.LargeVaultUnitsForTests = 1;
                var height = Next(retry: false);
                var counts = CountedAttestStore.Install();
                BtcWithdrawals.OnBlockStart(height);
                using var applying = new BtcWithdrawals.ApplyingPins(height, null);
                var row = new VaultWithdrawalRow
                {
                    Ref = $"{Guid.NewGuid():N}|{vault.Uid}", SmartContractUID = vault.Uid,
                    RequestHash = Guid.NewGuid().ToString("N"), Requester = Signers[0].Address,
                    AmountSats = 100_000, FeeRate = 5, RequestVfxHeight = Tip,
                    State = VaultWithdrawalState.Waiting, DestinationScriptHex = "0014" + new string('a', 40),
                    MatchMark = new MatchMark { Height = height, ShortSats = long.MaxValue / 4,
                        KeyRows = keys.Count, KeyStamp = keys.Stamp, Since = Tip }
                };
                counts.Reset();
                Assert.False(BtcWithdrawals.HeldForVaultTurn(row, height, null));
                var charged = BtcWithdrawals.PinBudgetUsedForTests;
                var read = BtcAttestStore.ScriptRowsForVaultCallsForTests;
                BtcAttestStore.SaveScript(unrelated);
                Assert.False(BtcWithdrawals.HeldForVaultTurn(row, height, null));
                Assert.Equal(read, BtcAttestStore.ScriptRowsForVaultCallsForTests);
                Assert.Equal(1 + keys.Count / BtcWithdrawals.KeyRowsPerUnit, charged);
                Assert.Equal(charged, BtcWithdrawals.PinBudgetUsedForTests);
                Assert.True(counts.Documents(BtcAttestStore.Scripts) >= keys.Count);
                var own = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                BtcAttestStore.SaveScript(own);
                Assert.False(BtcWithdrawals.HeldForVaultTurn(row, height, null));
                Assert.True(BtcAttestStore.ScriptRowsForVaultCallsForTests > read);
            }
            finally
            {
                BtcWithdrawals.LargeVaultUnitsForTests = large;
                RestoreBudgetHeights(prior);
            }
        }

        [Fact]
        public async Task HeldVaults_CountTheFullFirstRead_ThenCheckTheNextWindowWithoutReadingItsPayment()
        {
            var prior = BudgetHeights();
            var startsUsed = BtcWithdrawals.PinBudgetStartsUsedForTests;
            try
            {
                await Start();
                var first = await CreateVault(Tip + 1, keyHolders: Signers);
                var second = await CreateVault(Tip + 1, keyHolders: Signers);
                await OwnerBalanceHeld(first.Uid, first.Script);
                await OwnerBalanceHeld(second.Uid, second.Script);
                BudgetFrom(true, blockBudget: 300);
                while (Tip % BtcAttestRules.TakeRetryBlocks >= BtcAttestRules.TakeRetryBlocks - 3) await Apply(Tip + 1);
                // The first full read must be the wide window. The next three blocks are
                // ordinary ones, and the third draws the vault by height and name.
                var draw = Tip + 3;
                if (string.CompareOrdinal(BtcWithdrawals.TurnOf($"{draw}|{first.Uid}"), BtcWithdrawals.TurnOf($"{draw}|{second.Uid}")) > 0)
                    (first, second) = (second, first);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 300;
                var older = Request(first.Uid, 10_000, 3);
                await ValidThenApply(Tip + 1, older);
                var later = Request(second.Uid, 11_000, 3);
                await ValidThenApply(Tip + 1, later);
                Assert.NotNull(BtcWithdrawals.HeldSince(Row(older, first.Uid)));
                Assert.NotNull(BtcWithdrawals.HeldSince(Row(later, second.Uid)));
                KeptWideOn(first.Uid, 3200, 0);
                KeptWideOn(second.Uid, 4, 1);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                var counts = CountedAttestStore.Install();
                var fresh = Request(second.Uid, 12_000, 3);
                await ValidThenApply(Next(retry: false), fresh);
                Assert.Null(BtcWithdrawals.HeldSince(Row(older, first.Uid)));
                Assert.NotNull(BtcWithdrawals.HeldSince(Row(later, second.Uid)));
                Assert.NotNull(BtcWithdrawals.HeldSince(Row(fresh, second.Uid)));
                Assert.Equal(1, counts.Documents(BtcAttestStore.Payments));
                Assert.Equal(1, counts.Queries(BtcAttestStore.PaymentHeights));
                Assert.True(BtcWithdrawals.StartWorkUsedForTests >= 1 + 3200 / BtcWithdrawals.OutputsPerUnit);
                Assert.Equal(0, BtcWithdrawals.VaultMatchUsedForTests(second.Uid));
            }
            finally
            {
                BtcWithdrawals.PinBudgetStartsUsedForTests = startsUsed;
                RestoreBudgetHeights(prior);
            }
        }
    }
}
