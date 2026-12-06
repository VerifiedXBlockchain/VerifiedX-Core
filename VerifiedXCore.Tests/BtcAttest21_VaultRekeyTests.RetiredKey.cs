using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// After a re-key the old key's coins wait for their sweep. From RetiredKeyHealthHeight a retired key still holding
    /// coins is looked at with the vault's current key: once too few of its holders count to sign, it is marked stranded,
    /// its coins stop backing the vault's vBTC, and the vault takes no new bridge lock. Before the height nothing changes.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>A vault re-keyed by three of its four holders, its 200,000 sats still under the old key, pinned to the sweep.</summary>
        private async Task<(string Vault, VaultDepositScriptRow Old, System.Collections.Generic.List<V> StillHere)> ReKeyedWithCoinsUnderTheOldKey()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
            await Apply(Tip + 1, RekeyTx(vault.Uid, ceremony.Proof));
            var old = BtcAttestStore.ScriptRowsForVault(vault.Uid)[0];
            Assert.True(old.RetiredAtVfxHeight > 0);
            Assert.Equal(200_000, BtcVaultKeys.HeldUnder(old));
            Assert.Equal(0.002M, BtcAttestBalance.DepositBtc(vault.Uid));
            return (vault.Uid, old, stillHere);
        }

        [Fact]
        public async Task FromTheHeight_ARetiredKeyTooFewOfWhoseHoldersAreLeft_BacksNothing_AndItsVaultTakesNoLock()
        {
            var prior = Globals.RetiredKeyHealthHeight;
            try
            {
                var (vault, old, stillHere) = await ReKeyedWithCoinsUnderTheOldKey();
                Globals.RetiredKeyHealthHeight = Tip + 1;
                Assert.Null(BtcVaultKeys.StrandedLockRefusal(vault, Tip + 1));

                // Two of the old key's holders are left; it signs with more.
                await ToNextEpoch(stillHere.Take(2), leaving: stillHere.Skip(2));
                old = BtcAttestStore.ScriptRow(old.ScriptHex)!;
                Assert.True(BtcVaultKeys.MinSigners(old) > 2, $"the old key signs with {BtcVaultKeys.MinSigners(old)}");
                Assert.Equal(2, old.HealthyHolders);
                Assert.True(old.StrandedSinceVfxHeight > 0);
                Assert.Equal(200_000, BtcVaultKeys.StrandedSats(vault));
                Assert.Equal(0M, BtcAttestBalance.DepositBtc(vault));
                Assert.Contains("retired key", BtcVaultKeys.StrandedLockRefusal(vault, Tip + 1) ?? "");
                Assert.Contains("retired key", BtcVaultKeys.BridgeLockKeyRefusal(vault, Tip + 1) ?? "");
                Assert.Equal(0, BtcVaultKeys.BackingSats(vault)); // the figure the shortfall share is worked out from too
            }
            finally { Globals.RetiredKeyHealthHeight = prior; }
        }

        [Fact]
        public async Task BelowTheHeight_ARetiredKeyIsNotLookedAt()
        {
            var prior = Globals.RetiredKeyHealthHeight;
            try
            {
                Globals.RetiredKeyHealthHeight = long.MaxValue;
                var (vault, old, stillHere) = await ReKeyedWithCoinsUnderTheOldKey();
                await ToNextEpoch(stillHere.Take(2), leaving: stillHere.Skip(2));
                old = BtcAttestStore.ScriptRow(old.ScriptHex)!;
                Assert.Equal(0, old.StrandedSinceVfxHeight);
                Assert.Equal(0.002M, BtcAttestBalance.DepositBtc(vault));
                Assert.Null(BtcVaultKeys.StrandedLockRefusal(vault, Tip + 1));
            }
            finally { Globals.RetiredKeyHealthHeight = prior; }
        }
    }
}
