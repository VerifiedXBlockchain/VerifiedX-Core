using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Below the seats' roles a re-key's participants must hold the validator balance. Block validation judges that against
    /// the block's parent; apply judged it again on the balance after the block's earlier transactions. From SlashBurnHeight
    /// evidence earlier in the block burns a participant's stake, and the re-key validation accepted was skipped at apply
    /// without error. The balance is now read as the parent left it (ValidatorBond.FundedBefore: what the block's evidence
    /// burned is added back), live and on a rebuild alike; a participant unfunded at the parent is still refused, and below
    /// the burn height nothing changes. The burn's writes (the evidence row, the bond's slash, the debit) are made as
    /// SlashingEvidence.OnTransactionApplied makes them, at the start of the re-key's apply (StateData.TxApplyForTests):
    /// evidence of an attestation offence needs the membership chain this fixture does not run, and
    /// SlashingEvidenceTests.ABurnedValidator_IsFundedAsItsBlocksParentLeftIt reads the rows a real burn writes.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>The writes of evidence recorded in the block at <paramref name="height"/> that burns <paramref name="burned"/> from <paramref name="culprit"/>.</summary>
        private static void BurnedBy(V culprit, long height, decimal burned)
        {
            var account = StateData.GetSpecificAccountStateTrei(culprit.Address)!;
            DbContext.DB_BtcAttest.GetCollection<ValidatorEvidenceRow>(SlashingEvidence.Collection).Insert(new ValidatorEvidenceRow
            {
                Key = SlashingEvidence.OffenceKey(culprit.Address, SlashingEvidence.AttestationKind, height - 1), Address = culprit.Address,
                Kind = SlashingEvidence.AttestationKind, MessageHeight = height - 1, TransactionHash = "evidence-" + height, RecordedAtHeight = height,
                Burned = burned, BalanceBeforeDebit = account.Balance, LastModifiedHeight = height,
            });
            ValidatorBond.MarkSlashed(culprit.Address, height, null);
            account.Balance -= burned;
            Assert.True(StateData.GetAccountStateTrei().UpdateSafe(account));
        }

        /// <summary>
        /// A vault whose key is due, the bonds aged, and a re-key by the three validators still running, judged at the next
        /// block against its parent. <paramref name="culpritBalance"/> is the third participant's balance at the parent.
        /// </summary>
        private async Task<(string Vault, V Culprit, VfxRekey Rekey, bool Valid, string Why)> ADueKeyAndItsReKey(decimal culpritBalance)
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            Assert.True(BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight > 0);
            Globals.ValidatorBondGrandfatherHeight = Tip;
            Globals.ValidatorBondHeight = Tip + 1;
            await Apply(Tip + 1);
            await Apply(Tip + 1);
            Assert.All(stillHere, v => Assert.True(ValidatorBond.IsAged(v.Address, Tip + 1)));

            var culprit = stillHere[2];
            var account = StateData.GetSpecificAccountStateTrei(culprit.Address)!;
            account.Balance = culpritBalance;
            Assert.True(StateData.GetAccountStateTrei().UpdateSafe(account));
            var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
            var rekey = RekeyTx(vault.Uid, ceremony.Proof);
            var (ok, why) = await Verify(rekey, Tip + 1);
            return (vault.Uid, culprit, new VfxRekey(rekey, ceremony.KeyUid), ok, why);
        }

        private sealed record VfxRekey(VerifiedXCore.Models.Transaction Tx, string KeyUid);

        private static string Keys(string vault) =>
            string.Join("|", BtcAttestStore.ScriptRowsForVault(vault).Select(k => $"{k.Generation} {k.KeyUID} {k.RetiredAtVfxHeight}"));

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task EvidenceBurningAParticipantEarlierInTheBlock_DoesNotUndoTheReKey_LiveOrRebuilt(bool burnGate)
        {
            var prior = (Globals.RekeyEligibleBeforeBlockHeight, Globals.SlashBurnHeight, Globals.ValidatorBondHeight, Globals.ValidatorBondGrandfatherHeight);
            Globals.RekeyEligibleBeforeBlockHeight = 1;
            Globals.SlashBurnHeight = burnGate ? 1 : long.MaxValue;
            try
            {
                var (vault, culprit, rekey, valid, why) = await ADueKeyAndItsReKey(5_000M);
                Assert.True(valid, why);                                                    // judged against the parent

                // The producer puts evidence burning the third participant's stake before the re-key in the same block.
                var block = Tip + 1;
                StateData.TxApplyForTests = tx => { if (tx.Hash == rekey.Tx.Hash) BurnedBy(culprit, block, 5_000M); };
                await Apply(block, rekey.Tx);
                Assert.Equal(0M, StateData.GetSpecificAccountStateTrei(culprit.Address)!.Balance);
                var active = VBTCValidatorRegistry.GetActiveValidatorsAt(block - 1);
                Assert.DoesNotContain(VBTCValidatorRegistry.FundedOnly(active), v => v.ValidatorAddress == culprit.Address);

                var keys = BtcAttestStore.ScriptRowsForVault(vault);
                if (burnGate)
                {
                    Assert.Equal(2, keys.Count);                                            // replaced, as validation said
                    Assert.Equal(rekey.KeyUid, keys[1].KeyUID);
                    // Judged as its own block's parent left it, the burned participant still counts; from the next block it does not.
                    Assert.Contains(ValidatorBond.CeremonyEligibleBefore(active, block), v => v.ValidatorAddress == culprit.Address);
                    Assert.DoesNotContain(ValidatorBond.CeremonyEligibleBefore(active, block + 1), v => v.ValidatorAddress == culprit.Address);
                }
                else
                    Assert.Single(keys);                                                    // below the gate: read as before

                // A rebuild from the same blocks arrives at the same keys.
                var live = Keys(vault);
                BlockRollbackUtility.WipeChainDerivedState();
                SeedAccounts();
                StateWriteContext.Clear();
                Globals.LastBlock = new VerifiedXCore.Models.Block { Height = H1 - 2 };
                foreach (var b in AppliedBlocks.ToList())
                {
                    Assert.True(await StateData.UpdateTreis(b), $"block {b.Height} did not apply on rebuild");
                    Globals.LastBlock = b;
                }
                Assert.Equal(live, Keys(vault));
            }
            finally
            {
                StateData.TxApplyForTests = null;
                (Globals.RekeyEligibleBeforeBlockHeight, Globals.SlashBurnHeight, Globals.ValidatorBondHeight, Globals.ValidatorBondGrandfatherHeight) = prior;
            }
        }

        [Fact]
        public async Task AParticipantUnfundedAtTheParent_IsStillRefused_WhateverTheBlockBurns()
        {
            var prior = (Globals.RekeyEligibleBeforeBlockHeight, Globals.SlashBurnHeight, Globals.ValidatorBondHeight, Globals.ValidatorBondGrandfatherHeight);
            Globals.RekeyEligibleBeforeBlockHeight = 1;
            Globals.SlashBurnHeight = 1;
            try
            {
                var (vault, culprit, rekey, valid, why) = await ADueKeyAndItsReKey(4_000M);
                Assert.False(valid);
                Assert.Contains($"{culprit.Address} is not an eligible validator", why);

                // Mined anyway with a burn of what it holds before it: the balance added back is still short, and apply refuses it too.
                var block = Tip + 1;
                StateData.TxApplyForTests = tx => { if (tx.Hash == rekey.Tx.Hash) BurnedBy(culprit, block, 4_000M); };
                await Apply(block, rekey.Tx);
                Assert.Single(BtcAttestStore.ScriptRowsForVault(vault));
            }
            finally
            {
                StateData.TxApplyForTests = null;
                (Globals.RekeyEligibleBeforeBlockHeight, Globals.SlashBurnHeight, Globals.ValidatorBondHeight, Globals.ValidatorBondGrandfatherHeight) = prior;
            }
        }
    }
}
