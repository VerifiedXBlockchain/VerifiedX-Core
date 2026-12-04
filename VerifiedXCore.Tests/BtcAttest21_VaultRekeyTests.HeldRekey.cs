using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The mempool and the block proposer keep one re-key a vault. A re-key held in the mempool counts as that one only
    /// while it is still valid: one that can no longer be mined does not keep a valid re-key of the same vault out of
    /// the mempool, does not make the proposer drop it, and does not stop a validator leading the vault's ceremony.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>A due vault, and in the mempool a re-key of it that is not valid (its ceremony proof does not hold).</summary>
        private async Task<(string Vault, List<V> Here, VfxTx Invalid)> DueVaultWithAnInvalidRekeyHeld(long secondsFromNow = 0)
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 100_000);
            var here = Signers.Take(3).ToList();
            await ToNextEpoch(here, leaving: Signers.Skip(3));
            Assert.True(BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight > 0);

            var proof = FrostDkgAttestation.ParseProof(Ceremony(vault.Uid, here, 2, here[0].Address).Proof)!;
            proof.Attestations[0].Signature = proof.Attestations[1].Signature;
            var broken = FrostDkgAttestation.BuildProof(proof.ContractUID, proof.GroupPublicKey, proof.TaprootAddress, proof.Owner, proof.Threshold, proof.Participants, proof.Attestations, proof.PublicKeyPackageHash);
            var invalid = BtcAttestTxValidator.Create(TransactionType.VBTC_V2_VAULT_REKEY,
                new BtcRekey { ContractUID = vault.Uid, DKGProof = broken }.ToCanonicalJson(), TimeUtil.GetTime() + secondsFromNow);
            Assert.False((await Verify(invalid, Tip + 1)).Ok);
            await Hold(invalid);
            return (vault.Uid, here, invalid);
        }

        private static async Task Hold(VfxTx tx)
        {
            tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx); // as the node does on receipt
            TransactionData.GetPool().InsertSafe(tx);
        }

        [Fact]
        public async Task AHeldReKeyThatIsNoLongerValid_DoesNotKeepAValidOneOut_AndAValidOneStillDoes()
        {
            var (vault, here, _) = await DueVaultWithAnInvalidRekeyHeld();

            var valid = RekeyTx(vault, Ceremony(vault, here, 2, here[0].Address).Proof);
            var (admitted, why) = await TransactionValidatorService.VerifyTX(valid);
            Assert.True(admitted, why);
            await Hold(valid);

            // One re-key a vault, as before: another leader's valid re-key waits behind the valid one held.
            var another = RekeyTx(vault, Ceremony(vault, here, 2, here[1].Address).Proof);
            var (second, secondWhy) = await TransactionValidatorService.VerifyTX(another);
            Assert.False(second);
            Assert.Contains("A re-key of this vault is already in the mempool", secondWhy);
            // The one held is still judged valid at its own turn in a block proposal.
            Assert.True((await TransactionValidatorService.VerifyTX(valid)).Item1);
        }

        [Theory]
        [InlineData(-5)] // the invalid one comes first in the pool
        [InlineData(5)]  // the valid one does
        public async Task TheBlockProposer_TakesTheValidReKey_AndDropsOnlyTheInvalidOne(long invalidSecondsFromNow)
        {
            var (vault, here, invalid) = await DueVaultWithAnInvalidRekeyHeld(invalidSecondsFromNow);
            var valid = RekeyTx(vault, Ceremony(vault, here, 2, here[0].Address).Proof);
            await Hold(valid);

            var chosen = await TransactionData.ProcessTxPool();

            Assert.Equal(valid.Hash, Assert.Single(chosen).Hash);
            var pool = TransactionData.GetPool();
            Assert.NotNull(pool.FindOne(x => x.Hash == valid.Hash));
            Assert.Null(pool.FindOne(x => x.Hash == invalid.Hash));

            await Apply(Tip + 1, chosen.ToArray());
            Assert.Equal(2, BtcAttestStore.ScriptRowsForVault(vault).Count); // the vault has its new key
        }

        [Fact]
        public async Task AValidatorLeadsADueVaultsCeremony_WhenTheOnlyReKeyHeldIsInvalid_AndNotWhenAValidOneIsHeld()
        {
            var priorEligible = BtcVaultKeyService.Eligible;
            var priorLead = BtcVaultKeyService.LeadRekey;
            try
            {
                var (vault, here, _) = await DueVaultWithAnInvalidRekeyHeld();
                var eligible = here.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                BtcVaultKeyService.Eligible = _ => eligible;
                BtcVaultKeyService.LeadRekey = (v, k, me) => Task.FromResult((false, "not run in this test"));
                BtcVaultKeyService.ForgetAttempts();
                var key = BtcAttestStore.ScriptRowForVault(vault)!;
                var holder = BtcVaultKeyService.TurnHolder(key, Tip, eligible)!;

                Assert.Equal(new[] { vault }, await BtcVaultKeyService.TickAsync(holder, Tip));

                BtcVaultKeyService.ForgetAttempts();
                await Hold(RekeyTx(vault, Ceremony(vault, here, 2, here[0].Address).Proof));
                Assert.Empty(await BtcVaultKeyService.TickAsync(holder, Tip));
            }
            finally
            {
                BtcVaultKeyService.Eligible = priorEligible;
                BtcVaultKeyService.LeadRekey = priorLead;
                BtcVaultKeyService.ForgetAttempts();
            }
        }
    }
}
