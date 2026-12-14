using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Under the key-share hold (Globals.KeyShareHoldHeight) an exited bond whose address a vault's current key lists stays
    /// burnable: evidence of an offence at its exit height, carried at the evidence window's end, burns the stake through
    /// ValidateBlock and UpdateTreis, and the burn ends the hold though the key still lists the address.
    /// </summary>
    public partial class SlashingEvidenceTests
    {
        [Fact]
        public async Task UnderTheKeyShareHold_EvidenceAtTheWindowsEnd_BurnsAKeyHoldersExitedStake_AndTheBurnEndsTheHold()
        {
            var prior = (Globals.KeyShareHoldHeight, Globals.SigningRecordBlocks);
            try
            {
                await StartTheChain(3);
                await Advance(4);
                var culprit = _members[^1];
                SetBalance(culprit, 6_000M);
                var exitAt = Tip - 2;
                ExitedAt(culprit, exitAt);
                Globals.SigningRecordBlocks = 6;                    // a short evidence window, so its end is reached here
                Globals.SlashBurnHeight = exitAt;
                Globals.KeyShareHoldHeight = exitAt;
                BtcAttestStore.SaveScript(new VaultDepositScriptRow
                {
                    ScriptHex = "e801", SmartContractUID = "vEvidence", KeyUID = "vEvidence-e801", DepositAddress = "bc1qe801",
                    Holders = _members.Select(m => m.Address).OrderBy(a => a, StringComparer.Ordinal).ToList(), MinSigners = 2, CreatedAtVfxHeight = 1,
                });
                var row = ValidatorBond.Row(culprit.Address)!;
                Assert.Equal(exitAt + ValidatorBond.KeyShareMaxHoldBlocks, ValidatorBond.UnlockHeight(row));
                Assert.True(ValidatorBond.Holds(row, exitAt + ValidatorBond.HoldBlocks));          // past the evidence-window hold

                // The window's last block for an offence at the exit height.
                await Advance((int)(exitAt + SlashingEvidence.WindowBlocks - 1 - Tip));
                Assert.Equal(exitAt + SlashingEvidence.WindowBlocks, Tip + 1);
                var burn = Sent(Signers[0], Pair(culprit, Text(exitAt, 1, 1_000), Text(exitAt, 2, 1_001)));
                var (admitted, admittedWhy) = await TransactionValidatorService.VerifyTX(burn);
                Assert.True(admitted, admittedWhy);
                Assert.True(await Take(Next(burn)));
                Assert.Equal(5_000M, SlashingEvidence.Row(Key(culprit, exitAt))!.Burned);
                Assert.Equal(1_000M, Balance(culprit));
                Assert.Equal(Tip, ValidatorBond.Row(culprit.Address)!.SlashedAtHeight);

                // Burned: nothing is held from the next block, though the key still lists the address.
                row = ValidatorBond.Row(culprit.Address)!;
                Assert.False(ValidatorBond.Holds(row, Tip + 1));
                Assert.Equal(0M, ValidatorBond.LockedAmount(culprit.Address, Tip + 1));
            }
            finally { (Globals.KeyShareHoldHeight, Globals.SigningRecordBlocks) = prior; }
        }
    }
}
