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
    /// A large vault's rows are matched in passes, one part a block: a pass takes the vault's longest held rows, at most PassRows; rows
    /// held later join the next pass. A half-done mark stands nowhere until the pass has matched the row to every kept payment. A vault
    /// whose owner moves its key every two blocks does not hold another large vault's row from its turn.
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
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.PassRowsForTests) = (1, 2);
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
                (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.PassRowsForTests, BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.LargeTurnsForTests) = (null, null, null, null);
                RestoreMatchHeights(prior);
            }
        }

        /// <summary>
        /// A large vault (a few kept payments) whose pass takes two rows; `Held` saves a held row on it. The rows enter the turns at the
        /// next block's start (its retry of held rows), and the vault's pass starts in the block after.
        /// </summary>
        private async Task<(Func<long, VaultWithdrawalRow> Held, Func<VaultWithdrawalRow, VaultWithdrawalRow> Now, string Vault, NBitcoin.Script Script)> PassOfTwo(int payments = 1)
        {
            await Start();
            (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight) = (1, 1, 1);
            (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.PassRowsForTests) = (1, 2);
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 1_000L)).ToArray()));
            foreach (var coin in BtcAttestStore.FreeCoinsOf(vault.Uid).ToList())
                await MineAndReport(Spending(coin, (Elsewhere(), 300L), (vault.Script, 0L)));
            Assert.True(BtcWithdrawals.IsLargeVault(vault.Uid, Tip + 1, null));
            while (Tip % BtcAttestRules.TakeRetryBlocks != 3) await Apply(Tip + 1);
            VaultWithdrawalRow Held(long since)
            {
                var row = new VaultWithdrawalRow
                {
                    Ref = $"{Guid.NewGuid():N}|{vault.Uid}", SmartContractUID = vault.Uid, RequestHash = Guid.NewGuid().ToString("N"), Requester = Signers[0].Address,
                    AmountSats = 10_000, FeeRate = 5, RequestVfxHeight = since, State = VaultWithdrawalState.Waiting,
                    DestinationScriptHex = "0014" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20)).ToLowerInvariant(),
                    WaitingReason = BtcWithdrawals.PinBudgetWaitingReason, HeldSinceVfxHeight = since,
                };
                BtcAttestStore.SaveWithdrawal(row);
                return row;
            }
            BtcWithdrawals.PinBudgetStartsUsedForTests = 1_000_000; // nothing fixed: the turn alone
            return (Held, r => BtcAttestStore.Withdrawal(r.Ref)!, vault.Uid, vault.Script);
        }

        private static void ResetPassSizes() =>
            (BtcWithdrawals.LargeVaultUnitsForTests, BtcWithdrawals.PassRowsForTests, BtcWithdrawals.PinBudgetStartsUsedForTests, BtcWithdrawals.TurnUnitsForTests, BtcWithdrawals.LargeTurnsForTests)
                = (null, null, null, null, null);

        [Fact]
        public async Task APass_TakesItsVaultsLongestHeldRows_NotThoseAskedForFirst_TheRestInTheNextPass()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                var (held, now, _, _) = await PassOfTwo();
                // Asked for first but held last: it waits for the next pass.
                var askedFirst = held(Tip - 5);
                askedFirst.RequestVfxHeight = Tip - 40;
                BtcAttestStore.SaveWithdrawal(askedFirst);
                var heldFirst = held(Tip - 12);
                var heldSecond = held(Tip - 10);
                BtcWithdrawals.LargeTurnsForTests = new();
                await Apply(Tip + 1); // the held rows enter the turns
                await Apply(Tip + 1); // the pass: its two rows, matched to every payment
                Assert.Equal(Tip, now(heldFirst).MatchMark!.Height);
                Assert.Equal(Tip, now(heldSecond).MatchMark!.Height);
                Assert.Equal(0, now(heldFirst).MatchMark!.Pass);
                Assert.Null(now(askedFirst).MatchMark);
                await Apply(Tip + 1); // the next pass
                Assert.Equal(Tip, now(askedFirst).MatchMark!.Height);
                Assert.Equal(2, BtcWithdrawals.LargeTurnsForTests!.Count);
            }
            finally { ResetPassSizes(); RestoreMatchHeights(prior); }
        }

        [Fact]
        public async Task APassInParts_MovesItsRowsOn_AndAHalfDoneMarkStandsNowhere_UntilEveryPaymentIsMatched()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                var (held, now, vault, _) = await PassOfTwo(payments: 4);
                var row = held(Tip - 3);
                BtcWithdrawals.TurnUnitsForTests = 2; // one payment of one coin and two outputs a part
                BtcWithdrawals.LargeTurnsForTests = new();
                await Apply(Tip + 1); // into the turns
                var parts = 0;
                while (now(row).MatchMark is not { Pass: 0, Void: false } && parts < 20)
                {
                    await Apply(Tip + 1);
                    parts++;
                    var mark = now(row).MatchMark!;
                    if (mark.Pass > 0)
                    {
                        Assert.False(BtcWithdrawals.MarkStands(now(row), BtcWithdrawals.ShortfallOf(vault, Tip + 1), BtcAttestStore.ScriptRowsForVault(vault).Count));
                        Assert.Equal(VaultWithdrawalState.Waiting, now(row).State);
                    }
                }
                Assert.True(parts >= 4, $"{parts} parts for 4 payments one a part");
                Assert.True(BtcWithdrawals.MarkStands(now(row), BtcWithdrawals.ShortfallOf(vault, Tip + 1), BtcAttestStore.ScriptRowsForVault(vault).Count));
            }
            finally { ResetPassSizes(); RestoreMatchHeights(prior); }
        }
    }
}
