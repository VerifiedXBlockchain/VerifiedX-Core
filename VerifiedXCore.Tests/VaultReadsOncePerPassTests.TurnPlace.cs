using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WaitingRowsFindTheirVaultsPlaceOnceInThePass(bool retryAll)
        {
            var prior = DevnetMatchHeights();
            try
            {
                var (held, _, vault, _) = await PassOfTwo();
                for (var i = 0; i < 64; i++) held(Tip);
                BtcWithdrawals.PinBudgetStartsUsedForTests = null;
                var height = retryAll ? Tip + BtcAttestRules.TakeRetryBlocks - Tip % BtcAttestRules.TakeRetryBlocks : Tip + 1;
                var before = BtcAttestStore.TurnLookupsForTests;
                BtcWithdrawals.OnBlockStart(height);
                var reads = BtcAttestStore.TurnLookupsForTests - before;
                Assert.Equal(vault, Assert.Single(BtcAttestStore.FirstInTurns(2)).SmartContractUID);
                Assert.InRange(reads, 1, 2); // one to enter, another if the turn ends and a new leader is needed
            }
            finally { ResetPassSizes(); RestoreMatchHeights(prior); }
        }
    }
}
