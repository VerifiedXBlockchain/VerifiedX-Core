using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A large vault's turn takes its rows in the order its vault is chosen by: how long each has waited for a turn (its last turn, else
    /// when it was held, else asked for), exit parts first, and the row the vault was chosen by always among them. A row whose mark fell
    /// void (its vault's key moved) goes behind the rows that had no turn, so a vault whose owner moves its key every two blocks cannot
    /// keep the turn with rows that are taken again and again while the row that chose it never is.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        [Fact]
        public async Task AVaultWhoseOwnerMovesItsKeyEveryTwoBlocks_DoesNotHoldAnotherLargeVaultsRowFromItsTurn()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var a = await VaultOfKeys(1);
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.LargeTurnRowsForTests) = (1, 2);
                BtcWithdrawals.LargeTurnsForTests = new();
                await MineAndReport(Pay(a.Script, 100_000_000));
                await ValidThenApply(Tip + 1, TransferTo(a.Uid, 0.5M, Signers[2]));
                var ac = BtcAttestStore.FreeCoinsOf(a.Uid).Single();
                await MineAndReport(Spending(ac, (Elsewhere(), 100_000_000 - 1_000)));
                var v = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, 4).Select(_ => (v.Script, 25_000_000L)).ToArray()));
                await ValidThenApply(Tip + 1, TransferTo(v.Uid, 0.5M, Signers[1]));
                var vc = BtcAttestStore.FreeCoinsOf(v.Uid).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList();
                var pay = Spending(vc[0], (Destination, 10_000_000 - 1_000), (v.Script, vc[0].ValueSats - 10_000_000));
                await MineAndReport(pay);
                Assert.True(BtcWithdrawals.IsLargeVault(a.Uid, Tip + 1, null));
                Assert.True(BtcWithdrawals.IsLargeVault(v.Uid, Tip + 1, null));
                while (Tip % BtcAttestRules.TakeRetryBlocks != 3) await Apply(Tip + 1);
                async Task Rekey(params VfxTx[] extra)
                {
                    var move = VerifiedXCore.Bitcoin.Services.VBTCService.BuildS3CVaultMoveTx(a.Uid, Minter.Address, _pool.Select(p => p.Address));
                    move.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(move.Hash, Minter.Key, Minter.Pub);
                    await ValidThenApply(Tip + 1, move);
                    var rekey = BtcAttestTxValidator.Create(VerifiedXCore.Models.TransactionType.VBTC_V2_VAULT_REKEY,
                        new BtcRekey { ContractUID = a.Uid, DKGProof = Ceremony(BtcAttestStore.ScriptRowForVault(a.Uid)!, a.Uid) }.ToCanonicalJson());
                    await ValidThenApply(Tip + 1, extra.Prepend(rekey).ToArray());
                }
                // Twice a turn's rows on A, a few blocks later one more, then the honest row on V; A's key moved every two blocks from then.
                var old = Enumerable.Range(0, 4).Select(_ => RequestBy(Signers[2], a.Uid, 100_000, 5)).ToArray();
                await ValidThenApply(Tip + 1, old);
                for (var i = 0; i < 3; i++) await Apply(Tip + 1);
                var later = RequestBy(Signers[2], a.Uid, 100_000, 5);
                await Rekey(later);
                var honest = RequestBy(Signers[1], v.Uid, 10_000_000, 5);
                await Rekey(honest);
                var from = Tip;
                while (Tip < from + 40 && Row(honest, v.Uid).State == VaultWithdrawalState.Waiting) await Rekey();
                var row = Row(honest, v.Uid);
                Assert.True(row.State == VaultWithdrawalState.Settled, $"the other vault's row is {row.State} after {Tip - from} blocks; turns: A {BtcWithdrawals.LargeTurnsForTests.Count(t => t.Vault == a.Uid)}, V {BtcWithdrawals.LargeTurnsForTests.Count(t => t.Vault == v.Uid)}");
                Assert.Equal(pay.GetHash().ToString(), row.SettledTxid);
                Assert.True(Tip - from <= 10, $"settled after {Tip - from} blocks");
                Assert.NotNull(Row(later, a.Uid).MatchMark); // A's later row was reached too
            }
            finally
            {
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.LargeTurnRowsForTests, BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.LargeTurnsForTests) = (null, null, null, null);
                RestoreMatchHeights(prior);
            }
        }

        /// <summary>A large vault whose turn takes two rows; `Held` saves a held row on it, with a mark that fell void or none.</summary>
        private async Task<(Func<long, bool, bool, VaultWithdrawalRow> Held, Func<VaultWithdrawalRow, VaultWithdrawalRow> Now)> TurnOfTwo()
        {
            await Start();
            (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
            (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.LargeTurnRowsForTests) = (1, 2);
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 1_000));
            var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).First();
            await MineAndReport(Spending(coin, (Elsewhere(), 300L), (vault.Script, 0L)));
            Assert.True(BtcWithdrawals.IsLargeVault(vault.Uid, Tip + 1, null));
            while (Tip % BtcAttestRules.TakeRetryBlocks != 3) await Apply(Tip + 1);
            VaultWithdrawalRow Held(long since, bool exit, bool voidMark)
            {
                var row = new VaultWithdrawalRow
                {
                    Ref = $"{Guid.NewGuid():N}|{vault.Uid}", SmartContractUID = vault.Uid, RequestHash = Guid.NewGuid().ToString("N"), Requester = Signers[0].Address,
                    AmountSats = 10_000, FeeRate = 5, RequestVfxHeight = since, State = VaultWithdrawalState.Waiting, IsBridgeExit = exit, ExitBurnHash = exit ? "0x" + Guid.NewGuid().ToString("N") : null,
                    DestinationScriptHex = "0014" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20)).ToLowerInvariant(),
                    WaitingReason = BtcWithdrawals.PinBudgetWaitingReason, HeldSinceVfxHeight = since,
                    // A mark from a turn two blocks ago that fell void when the vault's key moved (the vault had one key row more then).
                    MatchMark = !voidMark ? null : new MatchMark { Height = Tip - 2, ShortSats = 1, BackingSats = 1, KeyRows = 99, Since = since, Void = true },
                };
                BtcAttestStore.SaveWithdrawal(row);
                return row;
            }
            BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000; // nothing fixed: the turn alone
            return (Held, r => BtcAttestStore.Withdrawal(r.Ref)!);
        }

        [Fact]
        public async Task ATurn_TakesTheRowsThatHadNoTurn_BeforeThoseWhoseMarkFellVoid()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                var (held, now) = await TurnOfTwo();
                var marked = new[] { 40, 39, 38, 37 }.Select(ago => held(Tip - ago, false, true)).ToList();
                var later = new[] { 20, 19 }.Select(ago => held(Tip - ago, false, false)).ToList();
                await Apply(Tip + 1);
                // Both rows that never had a turn; those whose mark fell void wait for the next.
                Assert.All(later, r => Assert.Equal(Tip, now(r).MatchMark!.Height));
                Assert.All(marked, r => Assert.True(now(r).MatchMark!.Void));
                await Apply(Tip + 1);
                Assert.Equal(2, marked.Count(r => now(r).MatchMark!.Height == Tip));
            }
            finally
            {
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.LargeTurnRowsForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null, null);
                RestoreMatchHeights(prior);
            }
        }

        [Fact]
        public async Task ATurnFilledByExitParts_StillTakesTheRowItsVaultWasChosenBy()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                var (held, now) = await TurnOfTwo();
                // Two exit parts held after the ordinary row: the vault is chosen by the ordinary row, the exit parts come first.
                var exits = new[] { 5, 4 }.Select(ago => held(Tip - ago, true, false)).ToList();
                var chooser = held(Tip - 20, false, false);
                await Apply(Tip + 1);
                Assert.Equal(Tip, now(chooser).MatchMark!.Height);
                Assert.Equal(1, exits.Count(r => now(r).MatchMark?.Height == Tip));
            }
            finally
            {
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.LargeTurnRowsForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null, null);
                RestoreMatchHeights(prior);
            }
        }

        [Fact]
        public async Task ATurnsRows_AreTakenByWhenTheyWereHeld_NotWhenTheyWereAskedFor()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.LargeTurnRowsForTests) = (1, 2);
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(vault.Script, 1_000));
                var coin = BtcAttestStore.FreeCoinsOf(vault.Uid).First();
                await MineAndReport(Spending(coin, (Elsewhere(), 300L), (vault.Script, 0L)));
                while (Tip % BtcAttestRules.TakeRetryBlocks != 3) await Apply(Tip + 1);
                VaultWithdrawalRow Held(long asked, long held)
                {
                    var row = new VaultWithdrawalRow
                    {
                        Ref = $"{Guid.NewGuid():N}|{vault.Uid}", SmartContractUID = vault.Uid, RequestHash = Guid.NewGuid().ToString("N"), Requester = Signers[0].Address,
                        AmountSats = 10_000, FeeRate = 5, RequestVfxHeight = asked, State = VaultWithdrawalState.Waiting,
                        DestinationScriptHex = "0014" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20)).ToLowerInvariant(),
                        WaitingReason = BtcWithdrawals.PinBudgetWaitingReason, HeldSinceVfxHeight = held,
                    };
                    BtcAttestStore.SaveWithdrawal(row);
                    return row;
                }
                // Of three rows, a turn of two takes the two held first; the one asked for first but held last waits.
                var askedFirst = Held(Tip - 40, Tip - 5);
                var heldFirst = Held(Tip - 30, Tip - 12);
                var heldSecond = Held(Tip - 20, Tip - 10);
                BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000;
                await Apply(Tip + 1);
                Assert.NotNull(BtcAttestStore.Withdrawal(heldFirst.Ref)!.MatchMark);
                Assert.NotNull(BtcAttestStore.Withdrawal(heldSecond.Ref)!.MatchMark);
                Assert.Null(BtcAttestStore.Withdrawal(askedFirst.Ref)!.MatchMark);
            }
            finally
            {
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.LargeTurnRowsForTests, BtcWithdrawals.PinBudgetStartsUsedForTests) = (null, null, null);
                RestoreMatchHeights(prior);
            }
        }
    }
}
