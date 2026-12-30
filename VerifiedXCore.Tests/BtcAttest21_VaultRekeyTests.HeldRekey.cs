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
using VfxBlock = VerifiedXCore.Models.Block;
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

        /// <summary>
        /// Whether a held re-key stands is kept for as long as the tip is the same, but not an answer this node's own store had no room for
        /// or failed at: the next one of the vault that comes is measured against the one held, as if nothing had been.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AHeldReKeyThisNodeCouldNotJudge_IsJudgedAgain(bool storeFull)
        {
            var (vault, here, _) = await DueVaultWithAnInvalidRekeyHeld();
            await Hold(RekeyTx(vault, Ceremony(vault, here, 2, here[0].Address).Proof));
            var fails = false;
            DbContext.DB_BtcAttest = WatchedStore.InPlaceOf(DbContext.DB_BtcAttest, DbContext.RSRV_DB_BTC_ATTEST, (call, _) =>
            {
                if (fails && call == "Query") throw storeFull ? new LiteDB.LiteException(0, StateData.StoreFullMessage) : new System.IO.IOException("The device is not ready.");
            });
            fails = true;
            Assert.False(BtcAttestTxValidator.RekeyInMempool(vault, Tip + 1));
            fails = false;

            var another = RekeyTx(vault, Ceremony(vault, here, 2, here[1].Address).Proof);
            var (admitted, why) = await TransactionValidatorService.VerifyTX(another);
            Assert.False(admitted);
            Assert.Contains("A re-key of this vault is already in the mempool", why);
            // And what was judged is kept as before.
            var (_, checks) = await CountingChecks(() => Task.FromResult(BtcAttestTxValidator.RekeyInMempool(vault, Tip + 1)));
            Assert.Equal(0, checks);
        }

        /// <summary>
        /// A held re-key is judged at the height it would be mined at, the tip's next block, not at the tip. Here the tip
        /// block carries the exit of one of its ceremony's participants: judged at the tip the re-key still stands (the
        /// validators active before that block are counted), in the next block it does not.
        /// </summary>
        [Fact]
        public async Task AHeldReKeyThatStandsAtTheTipButNotInTheNextBlock_DoesNotKeepAValidOneOut_NorTheNextLeaderFromLeading()
        {
            var priorEligible = BtcVaultKeyService.Eligible;
            var priorLead = BtcVaultKeyService.LeadRekey;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await Deposit(vault.Script, 100_000);
                var here = Signers.Take(3).ToList();
                await ToNextEpoch(here, leaving: Signers.Skip(3));
                Assert.True(BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight > 0);

                var held = RekeyTx(vault.Uid, Ceremony(vault.Uid, here, 2, here[0].Address).Proof);
                var (heldOk, heldWhy) = await TransactionValidatorService.VerifyTX(held);
                Assert.True(heldOk, heldWhy);
                await Hold(held);

                // The next block: one of the three leaves, and a validator that now holds the balance announces itself.
                var account = StateData.GetAccountStateTrei().FindOne(x => x.Key == Unfunded.Address);
                account.Balance = 5_000M;
                StateData.GetAccountStateTrei().UpdateSafe(account);
                var h = Tip + 1;
                BlockchainData.GetBlocks().InsertSafe(new VfxBlock
                {
                    Height = h, Hash = $"h{h}-{Guid.NewGuid():N}",
                    Transactions = new List<VfxTx> { Lifecycle(here[2], TransactionType.VBTC_V2_VALIDATOR_EXIT, h), Lifecycle(Unfunded, TransactionType.VBTC_V2_VALIDATOR_HEARTBEAT, h) },
                });
                await Apply(h);

                Assert.True(BtcRekey.TryParse(held.Data, out var heldRekey, out _));
                Assert.Null(BtcVaultKeys.Refusal(heldRekey!, Tip, out _));                                  // at the tip it still stands
                Assert.Contains("is not an eligible validator", BtcVaultKeys.Refusal(heldRekey!, Tip + 1, out _)); // in the block it would be mined in it does not

                var now = here.Take(2).Append(Unfunded).ToList();
                var valid = RekeyTx(vault.Uid, Ceremony(vault.Uid, now, 2, here[0].Address).Proof);
                var (admitted, why) = await TransactionValidatorService.VerifyTX(valid);
                Assert.True(admitted, why);

                // And the validator whose turn it is leads the vault's ceremony: the held re-key is no reason to wait.
                var eligible = now.Select(s => s.Address).OrderBy(a => a, StringComparer.Ordinal).ToList();
                BtcVaultKeyService.Eligible = _ => eligible;
                BtcVaultKeyService.LeadRekey = (v, k, me) => Task.FromResult((false, "not run in this test"));
                BtcVaultKeyService.ForgetAttempts();
                var holder = BtcVaultKeyService.TurnHolder(BtcAttestStore.ScriptRowForVault(vault.Uid)!, Tip, eligible)!;
                Assert.Equal(new[] { vault.Uid }, await BtcVaultKeyService.TickAsync(holder, Tip));
            }
            finally
            {
                BtcVaultKeyService.Eligible = priorEligible;
                BtcVaultKeyService.LeadRekey = priorLead;
                BtcVaultKeyService.ForgetAttempts();
            }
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
