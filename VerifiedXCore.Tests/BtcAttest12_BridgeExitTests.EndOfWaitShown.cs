using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What the wallet API says of the end of an exit's waiting part is what the chain then does: the block at which its exit is failed or the part is
    /// refunded, or Bitcoin's block where that decides, and no block where nobody can be refunded.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        /// <summary>The part as the exit's route and as its vault's route show it, which must be alike.</summary>
        private static async Task<(long? Block, string Text)> Shown(string burn, string vault)
        {
            static (long?, string) Said(JToken part) => ((long?)part["ExpiresAtVfxHeight"], (string)part["Summary"]!);
            var exit = JObject.Parse(await new VBTCController().GetBridgeExit(burn));
            Assert.True((bool)exit["Success"]!, (string?)exit["Message"]);
            var said = Said(((JArray)exit["Exit"]!["Parts"]!).Single(p => (string)p["SmartContractUID"]! == vault));
            if (Part(burn, vault).State == VaultWithdrawalState.Waiting)
            {
                var bitcoin = JObject.Parse(await new VBTCController().GetVaultBitcoin(vault))["Bitcoin"]!;
                Assert.Equal(said, Said(((JArray)bitcoin["OpenWithdrawals"]!).Single(w => (string?)w["BaseBurnTxHash"] == Part(burn, vault).ExitBurnHash)));
            }
            return said;
        }

        /// <summary>
        /// Nothing paid: the exit fails after its 360 blocks. With the first part paid by a payment from before the rewind, the other one is refunded at the
        /// block shown, a day after the exit, or after its 360 blocks below the rule's height.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheBlockShown_IsTheOneAPartNeverFixedIsRefundedAt(bool rule)
        {
            using var rules = new ExitRules(rule ? 1 : long.MaxValue);
            using var node = new Carrying(this);
            var (_, second, burn, from, one, _) = await AnExitBackWithoutCoins();
            var (block, text) = await Shown(burn, second);
            Assert.Equal(from + VBTCWithdrawalRequest.EXPIRY_BLOCKS + 1, block);
            Assert.Contains($"cannot be fixed by block {block} it is failed", text);

            await SignAndConfirm(one);
            (block, text) = await Shown(burn, second);
            Assert.Equal(Looks(from + (rule ? BtcAttestRules.HeldForBookingBlocks : VBTCWithdrawalRequest.EXPIRY_BLOCKS) + 1), block);
            Assert.Contains($"by block {block} it is refunded to the exit's burner", text);
            Assert.Equal(rule, text.Contains("own may still confirm"));

            await AdvanceTo(block!.Value - BtcAttestRules.TakeRetryBlocks);
            StillWaits(burn, second);
            Assert.Equal((block, text), await Shown(burn, second));
            await AdvanceTo(block.Value);
            Assert.Equal(block.Value, Part(burn, second).ExitRefundedAtVfxHeight);
            Assert.Null((await Shown(burn, second)).Block);
        }

        /// <summary>A part whose transaction was voided beside a paid one goes by Bitcoin's blocks: refunded once Bitcoin has the block shown. With no burner recorded it goes on waiting, and no end is shown.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ForAVoidedPartOfAPayingExit_BitcoinsBlockIsShown_OrNoEndWithoutABurner(bool withBurner)
        {
            try
            {
                Globals.ExitPartRefundHeight = H1 + 1;
                var (burn, vault, _, _) = await ASplitExitWhoseSecondVaultCannotPay(withBurner);
                (BtcAttestRules.ExitReopenBurialBlocksOverride, BtcAttestRules.ExitPartRefundBlocksOverride) = (10, 10);
                var last = Part(burn, vault).ReopenedAtBitcoinHeight + 20;
                var (block, text) = await Shown(burn, vault);
                Assert.Null(block);
                Assert.Contains(withBurner ? $"by Bitcoin block {last} it is refunded to the exit's burner" : "this part waits until its vault can pay it", text);

                await UntilJustBefore(last);
                await AdvanceTo(Looks(Tip + 1));
                Assert.Equal(VaultWithdrawalState.Waiting, Part(burn, vault).State);
                await Deposit(_paidVault, 10_000);
                await AdvanceTo(Looks(Tip + 1));
                Assert.Equal(withBurner ? VaultWithdrawalState.Void : VaultWithdrawalState.Waiting, Part(burn, vault).State);
            }
            finally { ResetPartRefundGlobals(); }
        }

        /// <summary>A voided exit nothing of which is paid is failed once Bitcoin has the block shown.</summary>
        [Fact]
        public async Task ForAVoidedExitNotPaid_BitcoinsBlockIsShown_AtWhichItFails()
        {
            Globals.ExitPartTakeoverHeight = 1;
            BtcAttestRules.ExitReopenBurialBlocksOverride = 10;
            await Start();
            var vault = await CreateVault(H1 + 1);
            _paidVault = (await CreateVault(H1 + 2)).Script;
            var deposit = await Deposit(vault.Script, 1_000_000);
            var burn = NewBurn();
            await Mine(Exit(burn, BtcDest, (await Lock(vault.Uid, 0.004M), vault.Uid, 0.004M)));
            await Report(_btc.Mine(Pay(new[] { new NBitcoin.OutPoint(deposit, 0) }, (Elsewhere(), 999_000))));
            var last = Part(burn, vault.Uid).ReopenedAtBitcoinHeight + 10;
            var (block, text) = await Shown(burn, vault.Uid);
            Assert.Null(block);
            Assert.Contains($"cannot be fixed again by Bitcoin block {last} it is failed", text);

            await UntilJustBefore(last);
            await AdvanceTo(Part(burn, vault.Uid).RequestVfxHeight + VBTCWithdrawalRequest.EXPIRY_BLOCKS + BtcAttestRules.TakeRetryBlocks);
            Assert.False(Record(burn).IsComplete);
            await Deposit(_paidVault, 10_000);
            await AdvanceTo(Tip + 1);
            Assert.True(Record(burn).IsFailedRecord);
        }

        /// <summary>Bitcoin moves on until one more deposit reaches <paramref name="block"/>: each adds a block and those that bury it.</summary>
        private async Task UntilJustBefore(long block)
        {
            while (BtcAttestStore.GetMeta()!.EventsThroughHeight + BtcAttestRules.Depth + 1 < block) await Deposit(_paidVault, 10_000);
            Assert.True(BtcAttestStore.GetMeta()!.EventsThroughHeight < block);
        }
    }
}
