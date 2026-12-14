using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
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
    /// The key-share hold (Globals.KeyShareHoldHeight) read against keys a mined re-key records: an exited bond whose address
    /// a vault's current key lists stays locked until the block after the re-key that retires that key, whichever way the
    /// re-key's block and the holder's spend are judged; and a key made on another branch, recorded retired, never holds it.
    /// </summary>
    public partial class BtcAttest21_VaultRekeyTests
    {
        private sealed class KeyShareHoldGates : IDisposable
        {
            private readonly (long Bond, long Grandfather, long Burn, long KeyShare, long Sibling, long Record) _prior =
                (Globals.ValidatorBondHeight, Globals.ValidatorBondGrandfatherHeight, Globals.SlashBurnHeight, Globals.KeyShareHoldHeight, Globals.SiblingKeyHeight, Globals.SigningRecordBlocks);
            public KeyShareHoldGates() => Globals.SigningRecordBlocks = Globals.SigningRecordStandardBlocks;
            public void Dispose() =>
                (Globals.ValidatorBondHeight, Globals.ValidatorBondGrandfatherHeight, Globals.SlashBurnHeight, Globals.KeyShareHoldHeight, Globals.SiblingKeyHeight, Globals.SigningRecordBlocks) = _prior;
        }

        /// <summary>The bonds start with the validators of the day counted as aged at the first look, and the slashing hold and the key-share hold with them.</summary>
        private static async Task BondsAndHoldsStart()
        {
            Globals.ValidatorBondGrandfatherHeight = Tip;
            Globals.ValidatorBondHeight = Tip + 1;
            Globals.SlashBurnHeight = Tip + 1;
            Globals.KeyShareHoldHeight = Tip + 1;
            await Apply(Tip + 1);
            await Apply(Tip + 1);
        }

        /// <summary>A plain VFX send from <paramref name="from"/>, signed, at its account's nonce.</summary>
        private static VfxTx SendOf(V from, V to, decimal amount)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = to.Address, Amount = amount, Fee = 0,
                Nonce = StateData.GetSpecificAccountStateTrei(from.Address)?.Nonce ?? 0, TransactionType = TransactionType.TX,
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        /// <summary>
        /// The block that carries the re-key retiring the holder's key is judged with that key current, so the holder's spend
        /// is refused in it whether it is judged before the re-key is applied or after; it is taken in the next block.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheReKeysOwnBlock_RefusesTheHoldersSpend_WhicheverIsJudgedFirst(bool spendJudgedFirst)
        {
            using var gates = new KeyShareHoldGates();
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            await BondsAndHoldsStart();
            var stillHere = Signers.Take(3).ToList();
            var gone = Signers[3];
            await ToNextEpoch(stillHere, leaving: new[] { gone });
            Assert.True(BtcAttestStore.ScriptRowForVault(vault.Uid)!.RekeyDueSinceVfxHeight > 0);
            var exitAt = Tip + 1;
            await Apply(exitAt, Lifecycle(gone, TransactionType.VBTC_V2_VALIDATOR_EXIT, exitAt));
            Assert.Equal(exitAt, ValidatorBond.Row(gone.Address)!.ExitHeight);
            Assert.Equal(exitAt + 204_000, ValidatorBond.UnlockHeight(ValidatorBond.Row(gone.Address)!));

            // Past the least hold, with the key still current: held.
            while (Tip < exitAt + ValidatorBond.KeyShareMinHoldBlocks) await ToNextEpoch(stillHere);
            var block = Tip + 1;
            Assert.False((await Verify(SendOf(gone, Minter, 1M), block)).Ok);

            var ceremony = Ceremony(vault.Uid, stillHere, 2, stillHere[0].Address);
            var rekey = RekeyTx(vault.Uid, ceremony.Proof);
            var (rekeyOk, rekeyWhy) = await Verify(rekey, block);
            Assert.True(rekeyOk, rekeyWhy);
            if (spendJudgedFirst)
            {
                var (early, earlyWhy) = await Verify(SendOf(gone, Minter, 1M), block);
                Assert.False(early);
                Assert.Contains("stays bonded until block", earlyWhy);
            }
            await Apply(block, rekey);
            var keys = BtcAttestStore.ScriptRowsForVault(vault.Uid);
            Assert.Equal(block, keys[0].RetiredAtVfxHeight);
            Assert.Equal(ceremony.KeyUid, keys[1].KeyUID);
            KeyHolderIndexOracle.AssertMatchesTheScan();

            // Judged with the re-key applied, the block is still judged as of its parent: the key was current there.
            var (late, lateWhy) = await Verify(SendOf(gone, Minter, 1M), block);
            Assert.False(late);
            Assert.Contains("stays bonded until block", lateWhy);
            var row = ValidatorBond.Row(gone.Address)!;
            Assert.Equal(block + 1, ValidatorBond.UnlockHeight(row));
            Assert.True(ValidatorBond.Holds(row, block));
            Assert.False(ValidatorBond.Holds(row, block + 1));

            var send = SendOf(gone, Minter, 1M);
            var (freed, freedWhy) = await Verify(send, block + 1);
            Assert.True(freed, freedWhy);
            var balance = StateData.GetSpecificAccountStateTrei(gone.Address)!.Balance;
            await Apply(block + 1, send);
            Assert.Equal(balance - 1M - send.Fee, StateData.GetSpecificAccountStateTrei(gone.Address)!.Balance);
        }

        /// <summary>
        /// A key made on another branch is recorded retired in the block that records it, so it is current for no block: an
        /// address only it lists is held for the least hold, not until it is retired; one the current key lists is held.
        /// </summary>
        [Fact]
        public async Task AKeyRecordedRetired_FromAnotherBranch_DoesNotHoldTheStake()
        {
            using var gates = new KeyShareHoldGates();
            Globals.SiblingKeyHeight = 1;
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            // A fifth validator with the stake, so that a key can be made without one of the four that stay.
            var fifth = StateData.GetSpecificAccountStateTrei(Unfunded.Address)!;
            fifth.Balance = 5_000M;
            StateData.GetAccountStateTrei().UpdateSafe(fifth);
            await BondsAndHoldsStart();
            var stillHere = Signers.Take(3).Append(Unfunded).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var k0 = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            Assert.True(k0.RekeyDueSinceVfxHeight > 0);

            // This branch mined a key three of the four made; the branch the network left mined one all four made.
            var (inBoth, onlyOther) = (stillHere[0], stillHere[2]);
            var current = Ceremony(vault.Uid, stillHere.Where(v => v != onlyOther), 2, stillHere[0].Address);
            var other = Ceremony(vault.Uid, stillHere, 3, stillHere[1].Address);
            foreach (var rekey in new[] { RekeyTx(vault.Uid, current.Proof), RekeyTx(vault.Uid, other.Proof) })
            {
                var (ok, why) = await Verify(rekey, Tip + 1);
                Assert.True(ok, why);
                await Apply(Tip + 1, rekey);
            }
            var sibling = BtcAttestStore.ScriptRowsForVault(vault.Uid).Single(k => k.KeyUID == other.KeyUid);
            Assert.Equal(k0.ScriptHex, sibling.SiblingOfScriptHex);
            Assert.Equal(sibling.CreatedAtVfxHeight, sibling.RetiredAtVfxHeight);
            Assert.Contains(onlyOther.Address, sibling.Holders!);
            Assert.DoesNotContain(onlyOther.Address, BtcAttestStore.ScriptRowForVault(vault.Uid)!.Holders!);
            Assert.Equal(current.KeyUid, BtcAttestStore.ScriptRowForVault(vault.Uid)!.KeyUID);
            KeyHolderIndexOracle.AssertMatchesTheScan();

            var exitAt = Tip + 1;
            await Apply(exitAt, Lifecycle(onlyOther, TransactionType.VBTC_V2_VALIDATOR_EXIT, exitAt), Lifecycle(inBoth, TransactionType.VBTC_V2_VALIDATOR_EXIT, exitAt));
            var least = exitAt + ValidatorBond.KeyShareMinHoldBlocks;
            KeyHolderIndexOracle.AssertMatchesTheScan();
            Assert.Equal(least, ValidatorBond.UnlockHeight(ValidatorBond.Row(onlyOther.Address)!));
            Assert.Equal(exitAt + ValidatorBond.KeyShareMaxHoldBlocks, ValidatorBond.UnlockHeight(ValidatorBond.Row(inBoth.Address)!));
            Assert.False((await Verify(SendOf(onlyOther, Minter, 1M), least - 1)).Ok);
            var (freed, freedWhy) = await Verify(SendOf(onlyOther, Minter, 1M), least);
            Assert.True(freed, freedWhy);
            Assert.False((await Verify(SendOf(inBoth, Minter, 1M), least)).Ok);
        }
    }
}
