using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        [Theory]
        [InlineData(64, 2)]
        [InlineData(65, 3)]
        [InlineData(512, 16)]
        [InlineData(513, 17)]
        [InlineData(95294, 2978)]
        public async Task TheWholeTransactionCounts_EvenWhenThereIsOnlyOneOutput(int bytes, long items)
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            var payment = new VaultPaymentRow
            {
                Txid = new string('d', 64), SmartContractUID = vault.Uid, TxHex = new string('0', bytes * 2),
                Inputs = new List<string> { new string('a', 64) + ":0" }, InputSats = 11_000, BitcoinHeight = 1, SeenAtVfxHeight = Tip,
                Outputs = new List<BtcTxOutput> { new() { ScriptHex = Destination.ToHex(), Sats = 10_000 } },
            };
            var prior = (Globals.WithdrawalMatchBudgetHeight, BtcWithdrawals.LargeVaultUnitsForTests);
            try
            {
                Globals.WithdrawalMatchBudgetHeight = Tip + 1;
                StateWriteContext.SetHeight(Tip);
                try { BtcAttestStore.SavePayment(payment); }
                finally { StateWriteContext.Clear(); }
                var units = 1 + (items + 15) / 16;
                BtcWithdrawals.LargeVaultUnitsForTests = units - 1;
                Assert.False(BtcWithdrawals.IsLargeVault(vault.Uid, Tip, null));
                Assert.True(BtcWithdrawals.IsLargeVault(vault.Uid, Tip + 1, null));
                BtcWithdrawals.LargeVaultUnitsForTests = units;
                Assert.False(BtcWithdrawals.IsLargeVault(vault.Uid, Tip + 1, null));
                Assert.Equal((1L, items), BtcAttestStore.PaymentSizeSince(vault.Uid, 0));
                var sizes = DbContext.DB_BtcAttest.GetCollection<BtcAttestStore.PaymentSizeRow>(BtcAttestStore.PaymentSizes);
                sizes.DeleteAll();
                sizes.Upsert(new BtcAttestStore.PaymentSizeRow { Id = "~builtWithScriptLengths" });
                BtcAttestStore.EnsurePaymentSizes();
                Assert.Equal((1L, items), BtcAttestStore.PaymentSizeSince(vault.Uid, 0));
                KeptPaymentsCache.ClearForTests();
                for (var pass = 0; pass < 2; pass++)
                    Assert.Equal(items, KeptPaymentsCache.PackedSeenSince(vault.Uid, 0, Tip + 1, null).Items);
                Assert.NotNull(KeptPaymentsCache.ChangedSince(vault.Uid, Tip - 1, 0, units, null, out var used));
                Assert.Equal(units, used);
                Assert.Null(KeptPaymentsCache.ChangedSince(vault.Uid, Tip - 1, 0, units - 1, null, out used));
                Assert.Equal(units, used);
                Assert.Equal(payment.TxHex, BtcAttestStore.Payment(payment.Txid, vault.Uid)!.TxHex);
            }
            finally { (Globals.WithdrawalMatchBudgetHeight, BtcWithdrawals.LargeVaultUnitsForTests) = prior; }
        }

        [Theory]
        [InlineData(42, 0)]
        [InlineData(43, 1)]
        [InlineData(74, 1)]
        [InlineData(75, 2)]
        [InlineData(1066, 32)]
        public async Task TheStoredAndPackedPayment_CountTheSameScriptBytes(int bytes, long extra)
        {
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            var script = new string('a', bytes * 2);
            var payment = new VaultPaymentRow
            {
                Txid = new string('b', 64), SmartContractUID = vault.Uid, TxHex = "",
                Inputs = new List<string> { new string('a', 64) + ":0" }, InputSats = 200_000, BitcoinHeight = 1, SeenAtVfxHeight = Tip,
                Outputs = new List<BtcTxOutput>
                {
                    new() { ScriptHex = script, Sats = 9_000 },
                    new() { ScriptHex = Destination.ToHex(), Sats = 10_000 },
                },
            };
            StateWriteContext.SetHeight(Tip);
            try { BtcAttestStore.SavePayment(payment); }
            finally { StateWriteContext.Clear(); }
            var items = 3 + extra;
            Assert.Equal((1L, items), BtcAttestStore.PaymentSizeSince(vault.Uid, 0));
            BtcAttestStore.RebuildPaymentSizes();
            Assert.Equal((1L, items), BtcAttestStore.PaymentSizeSince(vault.Uid, 0));
            KeptPaymentsCache.ClearForTests();
            for (var pass = 0; pass < 2; pass++)
            {
                var set = KeptPaymentsCache.PackedSeenSince(vault.Uid, 0, Tip + 1, null);
                Assert.Equal(items, set.Items);
                var view = Assert.Single(KeptPaymentsCache.Reduced(set, Destination.ToHex(), new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
                var paid = Assert.Single(view.Outputs.Where(o => o.ScriptHex == Destination.ToHex()));
                Assert.Same(payment.Outputs[1], KeptPaymentsCache.WholeOutputOf(view, payment, paid));
            }
            var units = 1 + (items + 15) / 16;
            Assert.NotNull(KeptPaymentsCache.ChangedSince(vault.Uid, Tip - 1, 0, units, null, out var used));
            Assert.Equal(units, used);
            Assert.Null(KeptPaymentsCache.ChangedSince(vault.Uid, Tip - 1, 0, units - 1, null, out used));
            Assert.Equal(units, used);
            var matching = KeptPaymentsCache.ViewOf(payment);
            Assert.Equal(19_000L, matching.Outputs.Sum(o => o.Sats));
            Assert.Equal(extra == 0 ? script : "", matching.Outputs[0].ScriptHex);
            Assert.Equal(script, BtcAttestStore.Payment(payment.Txid, vault.Uid)!.Outputs[0].ScriptHex);
        }
    }
}
