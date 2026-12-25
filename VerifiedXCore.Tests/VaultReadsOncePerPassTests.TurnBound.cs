using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>A row that leaves Waiting loses its mark, so reopened it is matched again in its vault's next pass.</summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task ARowLeavingWaiting_LosesItsMark_SoReopenedItWaitsForItsVaultsTurn()
        {
            await Start();
            var row = new VaultWithdrawalRow
            {
                Ref = $"{Guid.NewGuid():N}|v", SmartContractUID = "v", RequestHash = "r", AmountSats = 10_000, State = VaultWithdrawalState.Waiting,
                MatchMark = new MatchMark { Height = Tip, ShortSats = 1, BackingSats = 1, KeyRows = 1, Since = Tip },
            };
            BtcAttestStore.SaveWithdrawal(row);
            Assert.NotNull(BtcAttestStore.Withdrawal(row.Ref)!.MatchMark);
            row.State = VaultWithdrawalState.Pinned;
            BtcAttestStore.SaveWithdrawal(row);
            Assert.Null(BtcAttestStore.Withdrawal(row.Ref)!.MatchMark);
        }
    }
}
