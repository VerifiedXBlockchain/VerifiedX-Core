using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What is kept between asks within a block answers as a fresh read would: whether a vault is large is asked again after a payment is
    /// written at the same height, and the last open payment a row's views always hold is neither claimed nor dropped.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task WhetherAVaultIsLarge_IsReadAgain_WhenAPaymentIsWrittenAtTheSameHeight()
        {
            var prior = DevnetMatchHeights();
            try
            {
                await Start();
                Globals.WithdrawalMatchBudgetHeight = 1;
                BtcWithdrawals.LargeVaultUnitsForTests = 3;
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                var height = Tip + 1;
                Assert.False(BtcWithdrawals.IsLargeVault(vault.Uid, height, null));
                // Three payments of one coin and one output each: 3 payments and 6 items, 4 units, more than 3.
                for (var i = 0; i < 3; i++)
                    BtcAttestStore.SavePayment(new VaultPaymentRow
                    {
                        Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault.Uid}|{i}")).ToString(), SmartContractUID = vault.Uid, TxHex = "",
                        Inputs = new List<string> { new string('a', 64) + ":" + i }, InputSats = 2_000, BitcoinHeight = 1, SeenAtVfxHeight = Tip,
                        Outputs = new List<BtcTxOutput> { new() { ScriptHex = Destination.ToHex(), Sats = 1_000 } },
                    });
                Assert.True(BtcWithdrawals.IsLargeVault(vault.Uid, height, null));
            }
            finally { BtcWithdrawals.LargeVaultUnitsForTests = null; RestoreMatchHeights(prior); }
        }

        [Fact]
        public async Task TheLastOpenPaymentInAViews_IsNeitherClaimedNorDropped()
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            VaultPaymentRow Kept(int i, long bitcoinHeight, string? claimedBy = null, bool dropped = false)
            {
                var row = new VaultPaymentRow
                {
                    Txid = NBitcoin.Crypto.Hashes.DoubleSHA256(System.Text.Encoding.UTF8.GetBytes($"{vault.Uid}|{i}")).ToString(), SmartContractUID = vault.Uid, TxHex = "",
                    Inputs = new List<string> { new string('a', 64) + ":" + i }, InputSats = 20_000, BitcoinHeight = bitcoinHeight, SeenAtVfxHeight = Tip,
                    Outputs = new List<BtcTxOutput> { new() { ScriptHex = "0014" + new string('e', 40), Sats = 10_000 } }, ClaimedByRef = claimedBy, Dropped = dropped,
                };
                BtcAttestStore.SavePayment(row);
                return row;
            }
            // The latest by Bitcoin height is dropped, the one before it claimed: the last open one is the oldest.
            var open = Kept(1, 2);
            Kept(2, 3, claimedBy: "a-row");
            Kept(3, 4, dropped: true);
            var set = KeptPaymentsCache.PackedSeenSince(vault.Uid, 0, Tip + 1, null);
            var views = KeptPaymentsCache.Reduced(set, Destination.ToHex(), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            Assert.Equal(new[] { open.Txid }, views.Select(v => v.Txid));
        }
    }
}
