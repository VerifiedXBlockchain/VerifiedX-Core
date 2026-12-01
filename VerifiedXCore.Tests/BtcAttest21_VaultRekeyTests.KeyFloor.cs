using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From BridgeVaultKeyFloorHeight a vault backs vBTC.b only while its key is as strong as the bridge's own rule: it
    /// signs with the re-key count of its holders and has not thinned out. A public key made at a bare majority falls due
    /// for replacement, takes no new bridge lock meanwhile, and its re-key takes a creation's 90% of the eligible validators.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private VfxTx LockTx(string vault) => SignedBy(Minter, Minter.Address, TransactionType.VBTC_V2_BRIDGE_LOCK,
            new { Function = "VBTCBridgeLock()", ContractUID = vault, LockId = Guid.NewGuid().ToString("N"), Amount = 0.001M, AmountSats = 100_000L, EvmDestination = "0x000000000000000000000000000000000000dEaD" });

        private const string TakesNoLock = "takes no bridge lock until it has a new key";

        [Fact]
        public async Task FromTheKeyFloor_AKeyBelowTheRekeyCount_IsDue_TakesNoBridgeLock_AndItsReKeyTakesACreationsParticipation()
        {
            var prior = Globals.BridgeVaultKeyFloorHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 300_000);

                // A key of five holders that signs with three, as a 51% creation made it; the fifth holder has gone.
                var key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                key.Holders = Signers.Select(s => s.Address).Append(NewKey().Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                key.MinSigners = 3;
                BtcAttestStore.SaveScript(key);
                Assert.Equal(4, FrostDkgAttestation.RekeyThreshold(5));

                // Before the height: four of five count, three sign, one to spare. Not due, and a lock is not refused for its key.
                await ToNextEpoch(Signers);
                key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal(4, key.HealthyHolders);
                Assert.Equal(0, key.RekeyDueSinceVfxHeight);
                var (_, before) = await Verify(LockTx(vault.Uid), Tip + 1);
                Assert.DoesNotContain(TakesNoLock, before ?? "");

                // From the height: a lock is refused at once, and the next count finds the key due.
                Globals.BridgeVaultKeyFloorHeight = Tip + 1;
                await Refused(LockTx(vault.Uid), "fewer than the 4 a vault backing vBTC.b needs");
                await ToNextEpoch(Signers);
                key = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal(Tip, key.RekeyDueSinceVfxHeight);
                Assert.Null(BtcVaultKeys.CannotSignRefusal(vault.Uid));                 // it still signs: withdrawals go on

                // Its re-key takes a creation's share of the eligible validators, not 67%: three of the four are too few.
                await Refused(RekeyTx(vault.Uid, Ceremony(vault.Uid, Signers.Take(3), FrostDkgAttestation.RekeyThreshold(3), Signers[0].Address).Proof),
                    "at least 4 of the 4 eligible validators are required");
                var ceremony = Ceremony(vault.Uid, Signers, FrostDkgAttestation.RekeyThreshold(4), Signers[0].Address);
                var rekey = RekeyTx(vault.Uid, ceremony.Proof);
                var (ok, why) = await Verify(rekey, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, rekey);

                // The new key has the count, is not due, and the vault takes locks again as far as its key goes.
                var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                Assert.Equal(1, current.Generation);
                Assert.Equal(FrostDkgAttestation.RekeyThreshold(4), current.MinSigners);
                Assert.Null(BtcVaultKeys.BridgeLockKeyRefusal(vault.Uid, Tip + 1));
                await ToNextEpoch(Signers);
                Assert.Equal(0, BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight);
            }
            finally { Globals.BridgeVaultKeyFloorHeight = prior; }
        }

        /// <summary>A key at the count whose holders have thinned past what it can spare is due, and takes no lock until replaced.</summary>
        [Fact]
        public async Task FromTheKeyFloor_ADueKeyTakesNoBridgeLock()
        {
            var prior = Globals.BridgeVaultKeyFloorHeight;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 300_000);
                await ToNextEpoch(Signers.Take(3), leaving: Signers.Skip(3));            // three of four: due, still signs
                Assert.True(BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight > 0);

                var (_, before) = await Verify(LockTx(vault.Uid), Tip + 1);
                Assert.DoesNotContain(TakesNoLock, before ?? "");                       // before the height a due key took locks
                Globals.BridgeVaultKeyFloorHeight = Tip + 1;
                await Refused(LockTx(vault.Uid), "has been due for replacement since block");
            }
            finally { Globals.BridgeVaultKeyFloorHeight = prior; }
        }
    }
}
