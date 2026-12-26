using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The vaults' sums of their kept payments are built whole at every start: payments a node kept under a build without the sums (or
    /// written while it stopped between a payment and its sum) are counted again, though the sums' marker is there.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task TheVaultsSums_AreBuiltWholeAtEveryStart_ThoughTheirMarkerIsThere()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 1_000));
            var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).First();
            await MineAndReport(Spending(coin, (Elsewhere(), 300L), (vault.Script, 0L))); // kept, and summed
            Assert.Equal(BtcAttestStore.PaymentSizesForTests().Counted, BtcAttestStore.PaymentSizesForTests().Kept);
            // Payments kept as a build without the sums keeps them: written to the store, the sums not told.
            for (var i = 0; i < 30; i++)
                DbContext.DB_BtcAttest.GetCollection<VaultPaymentRow>(BtcAttestStore.Payments).Insert(new VaultPaymentRow
                {
                    Id = VaultPaymentRow.IdOf(i.ToString("x64"), vault.Uid), Txid = i.ToString("x64"),
                    SmartContractUID = vault.Uid, TxHex = "", Inputs = new List<string> { new string('f', 64) + ":" + i }, InputSats = 2_000, BitcoinHeight = 1, SeenAtVfxHeight = Tip,
                    Outputs = new List<BtcTxOutput> { new() { ScriptHex = Destination.ToHex(), Sats = 546 } },
                });
            Assert.NotEqual(BtcAttestStore.PaymentSizesForTests().Counted, BtcAttestStore.PaymentSizesForTests().Kept);
            // The node starts again: its stores opened, their indexes ensured.
            BtcAttestStore.EnsureIndexes(DbContext.DB_BtcAttest);
            Assert.Equal(BtcAttestStore.PaymentSizesForTests().Counted, BtcAttestStore.PaymentSizesForTests().Kept);
        }
    }
}
