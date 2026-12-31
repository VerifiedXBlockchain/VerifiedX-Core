using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task SweepCoinsAreReadBeforeTheirKeys()
        {
            var prior = Globals.SweepAndStepAgreeHeight;
            try
            {
                await Start();
                Globals.SweepAndStepAgreeHeight = 1;
                var vault = await VaultOfKeys(1);
                await AddKey(vault.Uid);
                // Supply the coin after the rekey, which would otherwise pin it in a sweep.
                using var write = StateWriteContext.WritingAt(Tip);
                BtcAttestStore.SaveCoin(new VaultCoinRow
                {
                    SmartContractUID = vault.Uid, ScriptHex = vault.Script.ToHex(), ValueSats = 100_000,
                    Outpoint = $"{1:x64}:0", Status = VaultCoinStatus.Unspent,
                }, null);
                var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal(vault.Script.ToHex(), Assert.Single(BtcAttestStore.SweepCoins(vault.Uid, current.ScriptHex, null)).ScriptHex);
                using var counts = CountedAttestStore.Install();
                var before = BtcAttestStore.ScriptRowOfCoinCallsForTests;
                var fee = BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1);
                Assert.True(fee > 0);
                Assert.Equal(0, BtcAttestStore.ScriptRowOfCoinCallsForTests - before);
                Assert.Equal(0, counts.Documents(BtcAttestStore.Coins));
                Assert.Equal(fee, BtcWithdrawals.ReadSweepFeesAhead(vault.Uid, null, Tip + 1, useTotals: false));
                Assert.Equal(1, BtcAttestStore.ScriptRowOfCoinCallsForTests - before);
                Assert.Equal(1, counts.Documents(BtcAttestStore.Coins));
                Assert.Equal(0, counts.OverlappingQueries);
                Assert.Equal(0, counts.OpenReaders);
            }
            finally { Globals.SweepAndStepAgreeHeight = prior; }
        }

        [Fact]
        public async Task WatchingAndKeepingBackSweepFees_RequireOnlyTheEndOfTheKeyList()
        {
            await Start();
            var vault = await VaultOfKeys(8);
            var expected = BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1);
            var counts = CountedAttestStore.Install();
            Assert.False(BtcAttestBalance.IsAttestedVault("missing"));
            using (VaultKeyCheckReads.Open())
                for (var i = 0; i < 20; i++)
                    Assert.True(BtcAttestBalance.IsAttestedVault(vault.Uid));
            Assert.Equal(expected, BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1));
            Assert.InRange(counts.Documents(BtcAttestStore.Scripts), 1, 4);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AReportRetriesInFeeOrder_AndLeavesTheRestForTheRegularPass(bool fromTheHeight)
        {
            var prior = BudgetHeights();
            try
            {
                await Start();
                BudgetFrom(fromTheHeight);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                if ((Tip + 1) % BtcAttestRules.TakeRetryBlocks == 0) await Apply(Tip + 1);
                var script = BtcAttestStore.ScriptRowForVault(vault.Uid)!.ScriptHex;
                var refs = Enumerable.Range(1, 97).Select(i => $"{i:D4}|{vault.Uid}").ToArray();
                StateWriteContext.SetHeight(Tip);
                try
                {
                    for (var i = 0; i < refs.Length; i++)
                        BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                        {
                            Ref = refs[i], SmartContractUID = vault.Uid, RequestHash = Guid.NewGuid().ToString("N"), Requester = Signers[0].Address,
                            AmountSats = 50_000, FeeRate = i + 1, RequestVfxHeight = Tip, State = VaultWithdrawalState.Waiting,
                            WaitingReason = "coins", DestinationScriptHex = script,
                        });
                }
                finally { StateWriteContext.Clear(); }
                BudgetFrom(fromTheHeight, blockBudget: 50);
                var read = BtcAttestStore.WaitingRowsReadForTests;
                await MineAndReport(Pay(vault.Script, 1_000));
                var visited = BtcAttestStore.WaitingRowsReadForTests - read;
                VaultWithdrawalRow At(string reference) => BtcAttestStore.Withdrawal(reference)!;
                Assert.Contains("an address of vault", At(refs[^1]).WaitingReason);
                if (fromTheHeight)
                {
                    Assert.InRange(visited, 1, 32);
                    Assert.All(refs.Take(refs.Length - 1), reference => Assert.Equal("coins", At(reference).WaitingReason));
                    BudgetFrom(true);
                    await Apply(Next(retry: true));
                }
                Assert.All(refs, reference => Assert.Contains("an address of vault", At(reference).WaitingReason));
            }
            finally { RestoreBudgetHeights(prior); }
        }
    }
}
