using System;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight a try counts its vault's figures by the vault's key rows as well (one for every KeyRowsPerUnit),
    /// which the figures and the signing check read; below it the flat charge, as before.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        private async Task<long> UsedByATryOnAVaultOf(int keyRows, bool fromTheHeight, bool own = false)
        {
            await Start();
            BudgetFrom(fromTheHeight);
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            var rows = BtcAttestStore.ScriptRowsForVault(vault.Uid);
            var current = rows[^1];
            if (keyRows > rows.Count)
            {
                var first = current.Generation;
                current.Generation = first + keyRows - rows.Count;
                BtcAttestStore.SaveScript(current);
                for (var g = 0; g < keyRows - rows.Count; g++)
                {
                    var copy = JsonConvert.DeserializeObject<VaultDepositScriptRow>(JsonConvert.SerializeObject(current))!;
                    copy.ScriptHex = "5120" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                    (copy.Generation, copy.KeyUID) = (first + g, current.KeyUID + "." + g);
                    BtcAttestStore.SaveScript(copy);
                }
            }
            Assert.Equal(Math.Max(keyRows, rows.Count), BtcAttestStore.ScriptRowsForVault(vault.Uid).Count);
            while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
            var reference = $"{Guid.NewGuid():N}|{vault.Uid}";
            BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
            {
                Ref = reference, SmartContractUID = vault.Uid, RequestHash = Guid.NewGuid().ToString("N"), Requester = Signers[0].Address,
                AmountSats = 50_000_000, FeeRate = 5, RequestVfxHeight = Tip, State = VaultWithdrawalState.Waiting, WaitingReason = "coins",
                DestinationScriptHex = own ? current.ScriptHex : "0014" + new string('d', 40),
            });
            await Apply(Tip + 1); // a 30th block: the row is tried
            if (own)
            {
                var waiting = BtcAttestStore.Withdrawal(reference)!;
                Assert.Contains("an address of vault", waiting.WaitingReason);
                // Both measurements use this store. Leave no waiting row for the other measurement's retry.
                waiting.State = VaultWithdrawalState.Cancelled;
                BtcAttestStore.SaveWithdrawal(waiting);
            }
            return BtcWithdrawals.PinBudgetUsedForTests;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ATryThatStopsAtItsOwnDestination_CountsKeysBeforeChoosingCoins(bool fromTheHeight)
        {
            var prior = BudgetHeights();
            try
            {
                var few = await UsedByATryOnAVaultOf(1, fromTheHeight, own: true);
                var many = await UsedByATryOnAVaultOf(401, fromTheHeight, own: true);
                Assert.Equal(fromTheHeight ? 400 / BtcWithdrawals.KeyRowsPerUnit : 0L, many - few);
            }
            finally { RestoreBudgetHeights(prior); }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ATrysCountOfItsVaultsFigures_GrowsWithTheVaultsKeyRows_FromTheHeight(bool fromTheHeight)
        {
            var prior = BudgetHeights();
            try
            {
                var few = await UsedByATryOnAVaultOf(1, fromTheHeight);
                var many = await UsedByATryOnAVaultOf(401, fromTheHeight);
                Assert.True(few > 0, "nothing counted");
                // 400 key rows more: at least 100 more from the height; below it only what devnet counts besides (the keys' own sweeps' look-ups).
                if (fromTheHeight) Assert.True(many - few >= 400 / BtcWithdrawals.KeyRowsPerUnit, $"{many - few} more counted for 400 more key rows");
                else Assert.True(many - few < 400 / BtcWithdrawals.KeyRowsPerUnit, $"{many - few} more counted below the height");
            }
            finally { RestoreBudgetHeights(prior); }
        }
    }
}
