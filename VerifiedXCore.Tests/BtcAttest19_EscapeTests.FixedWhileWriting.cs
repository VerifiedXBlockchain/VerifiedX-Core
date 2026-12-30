using System;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest19_EscapeTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AReaderKeepsTheFixedRowsUntilTheirMarkChanges(bool fixedNow)
        {
            using var heights = new FixedRowHeights();
            await Start();
            var uid = (await CreateVault(H1 + 1, keyHolders: Signers)).Uid;
            FixedOnOneCoinEach(uid, 4, false, "first");
            var before = KeptFixedRows.Of(uid);
            var row = fixedNow ? BtcAttestStore.Withdrawal("first0|" + uid)! :
                new VaultWithdrawalRow { Ref = "wait|" + uid, SmartContractUID = uid, State = VaultWithdrawalState.Waiting };
            if (fixedNow) row.Pins[0].FeeRate = 31;
            VaultFixedRows? during = null;
            var reads = KeptFixedRows.StoreReadsForTests;
            FixedFigures.FailBetweenForTests = () =>
            {
                var reader = new Thread(() => during = KeptFixedRows.Of(uid));
                reader.Start();
                Assert.True(reader.Join(TimeSpan.FromSeconds(10)));
            };
            try { BtcAttestStore.SaveWithdrawal(row); }
            finally { FixedFigures.FailBetweenForTests = null; }
            Assert.Same(before, during);
            var after = KeptFixedRows.Of(uid);
            if (fixedNow)
            {
                Assert.Equal(31, after.Find(row.Ref)!.Pays);
                Assert.NotEqual(31, before.Find(row.Ref)!.Pays);
            }
            else Assert.Same(before, after);
            Assert.Equal(reads, KeptFixedRows.StoreReadsForTests);
        }
    }
}
