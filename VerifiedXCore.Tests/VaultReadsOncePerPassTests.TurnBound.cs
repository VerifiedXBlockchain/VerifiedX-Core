using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A large vault's turn takes at most a fixed number of rows without a standing mark: exit parts first, then the longest waiting. Rows
    /// whose mark stands are passed over; those left keep their place and are taken at the vault's next turn.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task ALargeVaultsTurn_TakesAtMostItsRows_ExitPartsFirst_ThenTheLongestWaiting_TheRestAtItsNextTurn()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.LargeTurnRowsForTests) = (1, 3);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(vault.Script, 1_000));
                var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).First();
                await MineAndReport(Spending(coin, (Elsewhere(), 300L), (vault.Script, 0L))); // a kept payment: the vault large
                Assert.True(BtcWithdrawals.IsLargeVault(vault.Uid, Tip + 1, null));
                while (Tip % BtcAttestRules.TakeRetryBlocks != 3) await Apply(Tip + 1);
                VaultWithdrawalRow Held(long since, bool exit = false)
                {
                    var row = new VaultWithdrawalRow
                    {
                        Ref = $"{Guid.NewGuid():N}|{vault.Uid}", SmartContractUID = vault.Uid, RequestHash = Guid.NewGuid().ToString("N"), Requester = Signers[0].Address,
                        AmountSats = 10_000, FeeRate = 5, RequestVfxHeight = since, State = VaultWithdrawalState.Waiting, IsBridgeExit = exit, ExitBurnHash = exit ? "0x" + Guid.NewGuid().ToString("N") : null,
                        DestinationScriptHex = "0014" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20)).ToLowerInvariant(),
                        WaitingReason = BtcWithdrawals.PinBudgetWaitingReason, HeldSinceVfxHeight = since,
                    };
                    BtcAttestStore.SaveWithdrawal(row);
                    return row;
                }
                // Four ordinary rows held since 10, 20, 30 and 40 blocks ago, and one exit part held since only 5.
                var ordinary = new[] { 10, 20, 30, 40 }.Select(ago => Held(Tip - ago)).ToList();
                var exitPart = Held(Tip - 5, exit: true);
                BtcWithdrawals.LargeTurnsForTests = new();
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000; // nothing fixed: the turn alone
                await Apply(Tip + 1);
                VaultWithdrawalRow Now(VaultWithdrawalRow r) => BtcAttestStore.Withdrawal(r.Ref)!;
                // The exit part and the two longest waiting rows marked; the other two keep their place.
                Assert.NotNull(Now(exitPart).MatchMark);
                Assert.NotNull(Now(ordinary[3]).MatchMark);
                Assert.NotNull(Now(ordinary[2]).MatchMark);
                Assert.Null(Now(ordinary[1]).MatchMark);
                Assert.Null(Now(ordinary[0]).MatchMark);
                Assert.Equal(ordinary[1].HeldSinceVfxHeight, Now(ordinary[1]).HeldSinceVfxHeight);
                // The next turn passes over the marked rows (their marks stand) and takes the two left.
                await Apply(Tip + 1);
                Assert.Equal(2, BtcWithdrawals.LargeTurnsForTests!.Count);
                Assert.All(new[] { ordinary[0], ordinary[1] }, r => Assert.Equal(Tip, Now(r).MatchMark!.Height));
                Assert.All(new[] { ordinary[2], ordinary[3], exitPart }, r => Assert.Equal(Tip - 1, Now(r).MatchMark!.Height));
                // Nothing left without a standing mark: no turn.
                await Apply(Tip + 1);
                Assert.Equal(2, BtcWithdrawals.LargeTurnsForTests!.Count);
            }
            finally
            {
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.LargeTurnRowsForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null, null);
                RestoreMatchHeights(prior);
            }
        }

        [Fact]
        public async Task ARowLeavingWaiting_LosesItsMark_SoReopenedItWaitsForItsVaultsTurn()
        {
            await Start();
            var row = new VaultWithdrawalRow
            {
                Ref = $"{Guid.NewGuid():N}|v", SmartContractUID = "v", RequestHash = "r", AmountSats = 10_000, State = VaultWithdrawalState.Waiting,
                MatchMark = new MatchMark { Height = Tip, ShortSats = 1, BackingSats = 1, KeyRows = 1, Since = Tip },
            };
            BtcAttestStore.SaveWithdrawal(row);
            Assert.NotNull(BtcAttestStore.Withdrawal(row.Ref)!.MatchMark);
            row.State = VaultWithdrawalState.Pinned;
            BtcAttestStore.SaveWithdrawal(row);
            Assert.Null(BtcAttestStore.Withdrawal(row.Ref)!.MatchMark);
        }
    }
}
