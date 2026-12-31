using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class VaultReadsOncePerPassTests
    {
        private static long WalkStrandedCoins(string vault, string script) => BtcAttestStore.CoinsOf(vault)
            .Where(c => c.ScriptHex == script && c.Status is VaultCoinStatus.Unspent or VaultCoinStatus.Pinned).Sum(c => c.ValueSats);

        /// <summary>
        /// A withdrawal's two inputs on a key that was replaced and lost its holders: the older one was spent by a payment the chain had not
        /// fixed, the younger one was let go and is free. Bitcoin drops the blocks of both.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AfterARewind_TheBitcoinUnderAStrandedKey_IsWhatARestartedNodeCounts(bool theYoungerInputIsNamedByTheHeldWithdrawal)
        {
            await Start();
            using var write = StateWriteContext.WritingAt(Tip);
            var vault = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid();
            var (old, current) = (OutputKey(901), OutputKey(902));
            var (request, payment) = ($"{1:x64}|{vault}", 3.ToString("x64"));
            string spent = $"{1:x64}:0", free = $"{2:x64}:0";
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { SmartContractUID = vault, ScriptHex = old, Generation = 0, RetiredAtVfxHeight = Tip, StrandedSinceVfxHeight = Tip });
            BtcAttestStore.SaveScript(new VaultDepositScriptRow { SmartContractUID = vault, ScriptHex = current, Generation = 1 });
            BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
            {
                SmartContractUID = vault, Ref = request, RequestVfxHeight = Tip, State = VaultWithdrawalState.Held, HeldForTxid = payment, HeldUntilVfxHeight = Tip + 100, AmountSats = 90_000,
                DestinationScriptHex = OutputKey(903),
                Pins = new() { new() { Txid = 4.ToString("x64"), Inputs = theYoungerInputIsNamedByTheHeldWithdrawal ? new() { spent, free } : new() { spent }, PinnedAtVfxHeight = Tip } },
            });
            BtcAttestStore.SaveCoin(new VaultCoinRow { SmartContractUID = vault, ScriptHex = old, Outpoint = spent, ValueSats = 50_000, CreatedInHeight = 1, Status = VaultCoinStatus.Spent, PinnedToRef = request, SpentInHeight = 120, SpentByTxid = payment }, null);
            BtcAttestStore.SaveCoin(new VaultCoinRow { SmartContractUID = vault, ScriptHex = old, Outpoint = free, ValueSats = 60_000, CreatedInHeight = 100, Status = VaultCoinStatus.Unspent }, null);
            BtcAttestStore.SaveCoin(new VaultCoinRow { SmartContractUID = vault, ScriptHex = current, Outpoint = $"{5:x64}:0", ValueSats = 1_000_000, CreatedInHeight = 1, Status = VaultCoinStatus.Unspent }, null);
            Assert.Equal(60_000, BtcVaultKeys.StrandedSats(vault));
            Assert.Equal(1_000_000, BtcVaultKeys.BackingSats(vault));

            BtcWithdrawals.OnRewind(90, new Transaction { Hash = 6.ToString("x64") }, Tip);
            Assert.Equal(VaultCoinStatus.Orphaned, BtcAttestStore.Coin(free)!.Status);
            Assert.Equal(VaultCoinStatus.Pinned, BtcAttestStore.Coin(spent)!.Status);
            var (walked, stranded, backing) = (WalkStrandedCoins(vault, old), BtcVaultKeys.StrandedSats(vault), BtcVaultKeys.BackingSats(vault));

            // The coin's transaction confirms again on the new branch: credited again, as BtcAttestApply does it.
            var was = BtcAttestStore.Coin(free)!;
            BtcAttestStore.SaveCoin(new VaultCoinRow { SmartContractUID = vault, ScriptHex = old, Outpoint = free, ValueSats = 60_000, CreatedInHeight = 95, Status = VaultCoinStatus.Unspent }, was);
            var (walkedBack, strandedBack, backingBack) = (WalkStrandedCoins(vault, old), BtcVaultKeys.StrandedSats(vault), BtcVaultKeys.BackingSats(vault));

            // A node that restarts counts the table anew (BtcAttestStore.EnsureIndexes).
            BtcAttestStore.RebuildHeldByKey();
            var (restarted, restartedBacking) = (BtcVaultKeys.StrandedSats(vault), BtcVaultKeys.BackingSats(vault));
            Assert.Equal((50_000L, 110_000L), (walked, walkedBack));
            Assert.Equal((1_000_000L, 1_000_000L), (backing, backingBack));
            Assert.Equal((walked, walkedBack), (stranded, strandedBack));
            Assert.Equal((strandedBack, backingBack), (restarted, restartedBacking));
        }
    }
}
