using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault's young sats, backing and sweep fees are read once per vault for one operation while the store is not
    /// written: a block's owner debits each read them all again, and with many recent coins each read is slow. The
    /// verdicts are those of reading every time; a write in between reads them again.
    /// </summary>
    public partial class BtcAttest19_EscapeTests
    {
        [Fact]
        public async Task ABlocksOwnerDebits_ReadTheVaultsFiguresOnce_WithTheVerdictsOfReadingEachTime()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 150_000);
            for (var i = 0; i < 4; i++) await Deposit(vault.Script, 20_000);       // recent coins
            var transfers = Enumerable.Range(0, 8).Select(i => Transfer(vault.Uid, 0.00002M * (i + 1), _other)).ToList();
            var height = Tip + 1;

            async Task<(string[] Verdicts, long Reads)> Judge(bool memo)
            {
                VaultFigureReads.OffForTests = !memo;
                try
                {
                    using var scope = VaultFigureReads.Open();                     // as a block's validation opens it
                    var verdicts = new string[transfers.Count];
                    for (var i = 0; i < transfers.Count; i++)
                    {
                        var (ok, why) = await Verify(transfers[i], height);
                        verdicts[i] = ok ? "ok" : why;
                    }
                    return (verdicts, VaultFigureReads.ReadsInScope);
                }
                finally { VaultFigureReads.OffForTests = false; }
            }

            var each = await Judge(memo: false);
            var once = await Judge(memo: true);
            Assert.Equal(each.Verdicts, once.Verdicts);
            Assert.Contains("ok", once.Verdicts);
            Assert.True(each.Reads >= transfers.Count, $"{each.Reads} reads without the memo");
            Assert.True(once.Reads <= 3, $"{once.Reads} reads with it");               // each figure of the vault once

            // A write to the store in between: read again.
            using (VaultFigureReads.Open())
            {
                var young = BtcDepositMaturity.YoungSats(vault.Uid);
                Assert.Equal(young, BtcDepositMaturity.YoungSats(vault.Uid));
                Assert.Equal(1, VaultFigureReads.ReadsInScope);
                BtcAttestStore.SaveMeta(BtcAttestStore.GetMeta()!);
                Assert.Equal(young, BtcDepositMaturity.YoungSats(vault.Uid));
                Assert.Equal(2, VaultFigureReads.ReadsInScope);
            }
        }
    }
}
