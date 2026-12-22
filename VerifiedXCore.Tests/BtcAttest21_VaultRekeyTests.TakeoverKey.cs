using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest21_VaultRekeyTests
    {
        /// <summary>
        /// A withdrawal fixed on the replaced key's coin that has stopped moving: a request on the vault that pays more is not
        /// fixed on that coin, neither in its own block nor at the retry, as a payment spends the coins of the current key
        /// only. The sweep takes the coin, and the request waits for coins under the current key.
        /// </summary>
        [Fact]
        public async Task ARequestPayingMore_IsNotFixedOnAStoppedWithdrawalsCoinUnderAReplacedKey()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await Deposit(vault.Script, 200_000);
            var stopping = await Mine(Request(vault.Uid, 0.0005M, feeRate: 40));
            var oldPin = Assert.Single(Row(stopping, vault.Uid).Pins);

            var stillHere = Signers.Take(3).ToList();
            await ToNextEpoch(stillHere, leaving: Signers.Skip(3));
            var ceremony = Ceremony(vault.Uid, stillHere, 2, Signers[0].Address);
            await Mine(RekeyTx(vault.Uid, ceremony.Proof));
            var current = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
            Assert.Equal(ceremony.Script.ToHex(), current.ScriptHex);
            Assert.NotEqual(current.ScriptHex, BtcVaultKeys.KeyOfCoins(oldPin.Inputs)!.ScriptHex);

            // Requested at a rate above its own (and below the sweep's double), once it has stopped moving where a block
            // before the next retry allows; the retry, which comes before the sweeps of its block, tries it again.
            var stopped = BtcWithdrawals.MovingSince(Row(stopping, vault.Uid)) + BtcAttestRules.StuckPinBlocks;
            var looks = stopped % BtcAttestRules.TakeRetryBlocks == 0 ? stopped : stopped + BtcAttestRules.TakeRetryBlocks - stopped % BtcAttestRules.TakeRetryBlocks;
            await AdvanceTo((stopped < looks ? stopped : looks - 1) - 1);
            var later = await Mine(Request(vault.Uid, 0.0005M, feeRate: 60));
            Assert.Equal(VaultWithdrawalState.Waiting, Row(later, vault.Uid).State);
            Assert.Null(BtcAttestStore.Coin(oldPin.Inputs[0])!.AlsoPinnedTo);
            Assert.Empty(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));

            // At the retry it is still not fixed on the old key's coin. The sweep takes it.
            await AdvanceTo(looks);
            var waiting = Row(later, vault.Uid);
            Assert.Equal(VaultWithdrawalState.Waiting, waiting.State);
            Assert.Empty(waiting.Pins);
            var sweep = Assert.Single(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned).Where(w => w.IsSweep));
            Assert.Equal(oldPin.Inputs, sweep.Pins[0].Inputs);
            Assert.Equal(new[] { Row(stopping, vault.Uid).Ref, sweep.Ref },
                BtcWithdrawals.HoldersOf(BtcAttestStore.Coin(oldPin.Inputs[0])!, null).Select(h => h.Ref));
        }
    }
}
