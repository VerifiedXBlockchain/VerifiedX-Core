using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>
        /// On a re-keyed vault, from the heights at which its sweep fees are kept back from the owner and booked by the coins of
        /// payments on a moving key, the owner's figure reads the sweep fees ahead again after every fix. Each read looks up the
        /// key of each coin it reads once per script, not once per coin: a block of fixes on a vault of many pinned withdrawals
        /// looks up a few keys a fix, not every pinned coin's again. The figure and the fixes are as before.
        /// </summary>
        [Fact]
        public async Task OnAReKeyedVault_TheSweepFeesAheadLookUpEachKeyOncePerRead_AfterEveryFix()
        {
            var prior = (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight, Globals.VaultShortfallSharedFromStartHeight);
            try
            {
                (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight, Globals.VaultShortfallSharedFromStartHeight) = (1, 1, 1, 1);
                const int pinned = 40, fixes = 10;
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 200_000);
                var stillHere = Signers.Take(3).ToList();
                await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
                var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
                await Mine(RekeyTx(vault.Uid, ceremony.Proof));
                Assert.Equal(2, BtcAttestStore.ScriptRowsForVault(vault.Uid).Count);

                // Under the new key: coins each held by a withdrawal, then free coins, one for each fix of the block.
                await Report(_btc.Mine(Pay(null, Enumerable.Range(0, pinned).Select(_ => (ceremony.Script, 100_000L)).ToArray())));
                await Apply(Tip + 1, Enumerable.Range(0, pinned).Select(_ => Request(vault.Uid, 0.0001M, feeRate: 50)).ToArray());
                await Report(_btc.Mine(Pay(null, Enumerable.Range(0, fixes).Select(_ => (ceremony.Script, 15_000L)).ToArray())));
                var pinnedBefore = BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Count;
                Assert.True(pinnedBefore > pinned);   // with the sweep of the old key's coin

                var block = Enumerable.Range(0, fixes).Select(_ => Request(vault.Uid, 0.0001M, feeRate: 10)).ToArray();
                var height = Tip + 1;
                foreach (var tx in block)
                {
                    var (ok, why) = await Verify(tx, height);
                    Assert.True(ok, why);
                }
                var keys = BtcAttestStore.ScriptRowOfCoinCallsForTests;
                var figures = BtcWithdrawals.OwnerFigureReads;
                await Apply(height, block);
                var keyLookups = BtcAttestStore.ScriptRowOfCoinCallsForTests - keys;
                var ownerFigures = BtcWithdrawals.OwnerFigureReads - figures;

                Assert.All(block, r => Assert.Single(Assert.Single(Row(r, vault.Uid).Pins).Inputs));
                Assert.Equal(pinnedBefore + fixes, BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Count);
                // The owner's figure was read once a fix (each fix moved the store). Each read looked up the new key once among the
                // sweep fees' coins, and the free coins' read after each fix once more: two a fix. Before, the sweep fees looked up
                // every pinned coin's key and every free coin's again, each time.
                Assert.Equal(fixes, ownerFigures);
                Assert.Equal(2 * ownerFigures, keyLookups);
            }
            finally
            {
                (Globals.VaultFeesBookedHeight, Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight, Globals.VaultShortfallSharedFromStartHeight) = prior;
            }
        }
    }
}
