using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// An exit whose parts are pinned with its holder's cancel taken (from WithdrawalMatchBudgetHeight; written directly, as no order
    /// reaches it now): no signer may sign any of its parts.
    /// </summary>
    public partial class BtcAttest12_BridgeExitTests
    {
        [Fact]
        public async Task AnExitPinnedWithItsCancelTaken_MayNotBeSignedOnAnyOfItsParts()
        {
            var prior = (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride);
            var marigold = MarigoldExitRulesFromOne();
            try
            {
                BtcWithdrawalSigner.SettleBlocksOverride = 10;
                await Start();
                if (VerifiedXCore.Data.BlockchainData.GetBlockByHeight(0) == null)
                    VerifiedXCore.Data.BlockData.GetBlocks().Insert(new VerifiedXCore.Models.Block { Height = 0, Hash = "genesis-" + System.Guid.NewGuid().ToString("N"), Transactions = new System.Collections.Generic.List<VerifiedXCore.Models.Transaction>() });
                SeatTheCommittee();
                Globals.BridgeBurnRefundHeight = Tip + 1;
                var a = await CreateVault(Tip + 1);
                var b = await CreateVault(Tip + 1);
                await Deposit(a.Script, 1_000_000);
                await Deposit(b.Script, 1_000_000);
                var lockA = await Lock(a.Uid, 0.002M);
                var lockB = await Lock(b.Uid, 0.002M);
                var burn = NewBurn();
                AttestHoldersBurn(burn);
                Globals.ExitHolderControlHeight = Tip + 1;
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.ExitCancelBeforePinHeight, Globals.VreeActivationHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1, 1, 1);
                while (IsLook(Tip + 1) || IsLook(Tip + 2) || IsLook(Tip + 3)) await Apply(Tip + 1);
                // The exit fixed on both vaults' coins; then its holder's cancel taken on both parts, written directly: no order reaches a
                // pinned part with a taken cancel now (a settlement spends it, and a held exit is never fixed while it is taken).
                await Mine(HoldersExit(burn, (lockA, a.Uid, 0.002M), (lockB, b.Uid, 0.002M)));
                foreach (var v in new[] { a.Uid, b.Uid })
                {
                    var flagged = Part(burn, v);
                    flagged.CancelRequestedAtVfxHeight = Tip;
                    BtcAttestStore.SaveWithdrawal(flagged);
                }
                var parts = new[] { a.Uid, b.Uid }.Select(v => Part(burn, v)).ToList();
                Assert.True(parts.All(p => p.State == VaultWithdrawalState.Pinned), string.Join("; ", parts.Select(p => $"{p.State} {p.WaitingReason} flag {p.CancelRequestedAtVfxHeight}")));
                Assert.All(parts, p => Assert.NotNull(p.CancelRequestedAtVfxHeight));
                var heldCoins = parts.SelectMany(p => p.Pins.Where(x => !x.Dead).SelectMany(x => x.Inputs)).Distinct().ToList();
                Assert.All(heldCoins, c => Assert.Equal(VaultCoinStatus.Pinned, BtcAttestStore.Coin(c)!.Status));
                // No signer may sign a part of it.
                Assert.All(parts, p => Assert.Contains("cancel is taken", BtcWithdrawals.MaySignExit(Record(burn), p.SmartContractUID, p.Pins.Last(x => !x.Dead).Txid).Reason));

            }
            finally
            {
                (Globals.VaultPinBudgetHeight, Globals.CoinsInValueOrderHeight, Globals.WithdrawalMatchBudgetHeight, Globals.VreeActivationHeight,
                    Globals.ExitHolderControlHeight, Globals.ExitCancelBeforePinHeight, BtcWithdrawalSigner.SettleBlocksOverride) = prior;
                marigold();
            }
        }
    }
}
