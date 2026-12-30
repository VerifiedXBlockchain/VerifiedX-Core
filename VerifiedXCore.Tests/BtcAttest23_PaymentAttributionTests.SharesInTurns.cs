using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The shares short vaults still owe are paid back in turns from <see cref="Globals.WithdrawalWorkInTurnsHeight"/>: a block does a share of the
    /// work, the next ones go on from where it stopped, and once the round is done the vaults and their holders have what one block paying it
    /// all back gave them. Below the height one 30th block pays back everything that is due. Driven through VerifyTX and UpdateTreis.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        /// <summary>What reading a share and paying it back to a withdrawal's requester counts.</summary>
        private const int OneShare = BtcWithdrawals.ShareReadCharge + BtcWithdrawals.PinFixCharge;
        /// <summary>The same with working its vault's surplus out: what the first share of a vault counts in a block.</summary>
        private const int FirstShare = OneShare + BtcWithdrawals.PinVaultCharge;

        /// <summary>The devnet's rules on withdrawals from block 1, shares due six Bitcoin blocks after their payment, a block's share of the work <paramref name="units"/>. Undone when disposed.</summary>
        private static IDisposable SharesInTurns(bool inTurns, long? units)
        {
            var back = MarigoldExitRulesFromOne();
            var prior = (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight, Globals.WithdrawalWorkInTurnsHeight, Globals.VaultAccountingV3Height);
            (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight, Globals.WithdrawalWorkInTurnsHeight) = (1, 1, 1, inTurns ? 1 : long.MaxValue);
            BtcAttestRules.ShareReturnBlocksOverride = 6;
            BtcWithdrawals.ShareTurnUnitsForTests = units;
            return new PutBack(() =>
            {
                BtcWithdrawals.ShareTurnUnitsForTests = null;
                BtcAttestRules.ShareReturnBlocksOverride = null;
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight, Globals.WithdrawalMatchBudgetHeight, Globals.WithdrawalWorkInTurnsHeight, Globals.VaultAccountingV3Height) = prior;
                back();
            });
        }

        private sealed class PutBack : IDisposable
        {
            private readonly Action _back;
            public PutBack(Action back) => _back = back;
            public void Dispose() => _back();
        }

        /// <summary>A vault that owes a share to each of its withdrawals, all paid in one Bitcoin block, and the deposit that covers them all once Bitcoin confirms it again.</summary>
        private sealed record Owing(string Uid, NBitcoin.Script Script, List<string> Refs, BtcTx Dropped);

        /// <summary>
        /// A vault that holds two thirds of the 60,000 sats each of <paramref name="shares"/> withdrawals is owed (Bitcoin dropped the deposit of the
        /// rest): each paid 40,000 less its fee from a coin of its own, all in one Bitcoin block, and owed the other 20,000.
        /// </summary>
        private async Task<Owing> OwingVault(int shares)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(null, Enumerable.Range(0, shares).Select(_ => (vault.Script, 40_000L)).ToArray()));
            var dropped = Pay(vault.Script, 20_000L * shares);
            var second = await MineAndReport(dropped);
            await Mine(Transfer(vault.Uid, 0.0006M * shares));
            await Reorganise(second - 1);
            var requests = Enumerable.Range(0, shares).Select(_ => RequestTx(vault.Uid, 0.0006M)).ToArray();
            foreach (var request in requests)
            {
                var (ok, why) = await Verify(request, Tip + 1);
                Assert.True(ok, why);
            }
            await Apply(Tip + 1, requests);
            var rows = requests.Select(r => Row(r, vault.Uid)).ToList();
            Assert.All(rows, r => Assert.Equal((VaultWithdrawalState.Pinned, 20_000L), (r.State, r.ShortfallShareSats)));
            await MineAndReport(rows.Select(r => BtcTx.Parse(r.Pins.Single().TxHex, Network.Main)).ToArray());
            Assert.All(rows, r => Assert.Equal((VaultWithdrawalState.Settled, 20_000L), (BtcAttestStore.Withdrawal(r.Ref)!.State, BtcAttestStore.Withdrawal(r.Ref)!.ShareReturnSats)));
            return new Owing(vault.Uid, vault.Script, rows.Select(r => r.Ref).ToList(), dropped);
        }

        private static int PaidBack(Owing vault) => vault.Refs.Count(r => BtcAttestStore.Withdrawal(r)!.ShareReturnedAtVfxHeight > 0);

        /// <summary>What the vault and its holder are left with: every total of the vault, what the holder and the owner can spend, and each share's record.</summary>
        private async Task<string> LeftWith(Owing vault)
        {
            var total = BtcAttestStore.Total(vault.Uid);
            var rows = vault.Refs.Select(r => BtcAttestStore.Withdrawal(r)!).Select(r => $"{r.State} {r.ShareReturnSats} {r.ShareReturnedAtVfxHeight > 0} {r.ShareReturnDueBitcoinHeight} {r.ShareTurnKey}");
            return $"held {total.HeldSats}, owed {total.ShareOwedSats}, returned {total.ShareReturnSats}, holder {await Spendable(vault.Uid, _holder)}, owner {await Spendable(vault.Uid, Minter)}\n" + string.Join("\n", rows);
        }

        /// <summary>Bitcoin moves on past the shares' wait; the next block is a 30th one, which starts a round.</summary>
        private async Task ToTheRound()
        {
            await BuryShares();
            while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
        }

        private async Task BuryShares()
        {
            var other = await CreateVault(Tip + 1);
            _btc.MineEmpty(6);
            await MineAndReport(Pay(other.Script, 10_000));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task MoreSharesThanABlocksPart_ArePaidBackByTheNextBlocks_TheOldestPlacesFirst_AndEndAsPaidBackAtOnce(bool inTurns)
        {
            const int shares = 7, aBlock = 3;
            using var rules = SharesInTurns(inTurns, FirstShare + (aBlock - 1) * OneShare);
            await Start();
            var vault = await OwingVault(shares);
            await MineAndReport(vault.Dropped);
            await ToTheRound();
            Assert.Equal(0, PaidBack(vault));

            await Apply(Tip + 1);
            if (!inTurns)
            {
                Assert.Equal(shares, PaidBack(vault));                                                             // one block did it all
                Assert.All(vault.Refs, r => Assert.Null(BtcAttestStore.Withdrawal(r)!.ShareTurnKey));
                Assert.Null(BtcAttestStore.GetMeta()!.ShareRoundAfter);
                return;
            }
            var order = vault.Refs.OrderBy(BtcAttestStore.OrderTagOf, StringComparer.Ordinal).ToList();              // all due at the same Bitcoin block
            for (var block = 1; block <= 3; block++)
            {
                if (block > 1) await Apply(Tip + 1);
                var paid = Math.Min(shares, block * aBlock);
                Assert.Equal(order.Take(paid).OrderBy(r => r), vault.Refs.Where(r => BtcAttestStore.Withdrawal(r)!.ShareReturnedAtVfxHeight > 0).OrderBy(r => r));
                Assert.Equal(20_000L * paid, BtcAttestStore.Total(vault.Uid).ShareReturnSats);
                Assert.Equal(20_000L * (shares - paid), BtcAttestStore.Total(vault.Uid).ShareOwedSats);
                Assert.True(BtcWithdrawals.ShareUnitsForTests <= FirstShare + (aBlock - 1) * OneShare, $"{BtcWithdrawals.ShareUnitsForTests} units in a block");
            }
            Assert.Null(BtcAttestStore.GetMeta()!.ShareRoundAfter);                                                 // the round ended
            var inTurn = await LeftWith(vault);

            // The same shares on another vault, paid back by one block: the same is left.
            BtcWithdrawals.ShareTurnUnitsForTests = long.MaxValue;
            var atOnce = await OwingVault(shares);
            await MineAndReport(atOnce.Dropped);
            await ToTheRound();
            await Apply(Tip + 1);
            Assert.Equal(shares, PaidBack(atOnce));
            Assert.Equal(await LeftWith(atOnce), inTurn);

            // Paid back once: further rounds credit nothing more.
            await ToTheRound();
            await Apply(Tip + 1);
            Assert.Equal(inTurn, await LeftWith(vault));
        }

        /// <summary>A vault whose surplus does not cover its first share is passed over without reading the others, and the vaults after it have their turn.</summary>
        [Fact]
        public async Task TheSharesOfAVaultThatCannotPayThemYet_AreNotRead_AndHoldNoOtherVaultUp()
        {
            const int shares = 12;
            using var rules = SharesInTurns(inTurns: true, units: null);
            await Start();
            var vaults = new[] { await OwingVault(shares), await OwingVault(shares), await OwingVault(shares) }
                .OrderBy(v => BtcAttestStore.OrderTagOf(v.Uid), StringComparer.Ordinal).ToList();                     // the vaults' order in a round
            await MineAndReport(vaults[2].Dropped);                                                               // only the last can pay
            await ToTheRound();
            var read = BtcAttestStore.SharesReadForTests;
            await Apply(Tip + 1);
            Assert.Equal((0, 0, shares), (PaidBack(vaults[0]), PaidBack(vaults[1]), PaidBack(vaults[2])));
            Assert.True(BtcAttestStore.SharesReadForTests - read <= 2 + 2 * shares, $"{BtcAttestStore.SharesReadForTests - read} shares read");

            // The shares passed over are still owed, and paid back once their vault can.
            await MineAndReport(vaults[0].Dropped);
            await ToTheRound();
            await Apply(Tip + 1);
            Assert.Equal((shares, 0), (PaidBack(vaults[0]), PaidBack(vaults[1])));
        }

        /// <summary>A surplus that covers some of a vault's shares pays the first ones, however many blocks that takes, and none ahead of the first it does not cover.</summary>
        [Fact]
        public async Task ASurplusThatRunsOutInTheMiddle_PaysTheFirstOnes_AndTheRestWaitForMore()
        {
            const int shares = 5;
            using var rules = SharesInTurns(inTurns: true, units: 1);                                             // the least: a share a block
            await Start();
            var vault = await OwingVault(shares);
            await MineAndReport(Pay(vault.Script, 50_000));                                                       // two of 20,000 and a half
            await ToTheRound();
            for (var paid = 1; paid <= 4; paid++)
            {
                await Apply(Tip + 1);
                Assert.Equal(Math.Min(paid, 2), PaidBack(vault));
            }
            Assert.Null(BtcAttestStore.GetMeta()!.ShareRoundAfter);
            Assert.Equal(60_000, BtcAttestStore.Total(vault.Uid).ShareOwedSats);
            await MineAndReport(vault.Dropped);
            await ToTheRound();
            for (var paid = 3; paid <= shares; paid++)
            {
                await Apply(Tip + 1);
                Assert.Equal(paid, PaidBack(vault));
            }
        }

        /// <summary>Shares owed since before the height have no place yet: they are given one, a block's share of the work at a time, before any is paid back.</summary>
        [Fact]
        public async Task SharesOwedSinceBeforeTheHeight_AreGivenTheirPlaces_AndPaidBackInTheSameOrder()
        {
            const int shares = 40;                                                                                // more than are given a place at a time
            using var rules = SharesInTurns(inTurns: false, units: 32 * (BtcWithdrawals.ShareReadCharge + BtcWithdrawals.PinCoinWriteCharge));
            await Start();
            var vault = await OwingVault(shares);
            await MineAndReport(vault.Dropped);
            await BuryShares();
            while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
            Assert.All(vault.Refs, r => Assert.Null(BtcAttestStore.Withdrawal(r)!.ShareTurnKey));

            Globals.WithdrawalWorkInTurnsHeight = Tip + 1;
            await Apply(Tip + 1);
            Assert.Equal((0, 32), (PaidBack(vault), vault.Refs.Count(r => BtcAttestStore.Withdrawal(r)!.ShareTurnKey != null)));
            Assert.Equal("0", BtcAttestStore.GetMeta()!.ShareRoundAfter);
            await Apply(Tip + 1);
            var paid = PaidBack(vault);
            Assert.InRange(paid, 1, 7);                                                                           // the other eight placed, and what was left of the block's part
            Assert.Equal(vault.Refs.OrderBy(BtcAttestStore.OrderTagOf, StringComparer.Ordinal).Take(paid).OrderBy(r => r),
                vault.Refs.Where(r => BtcAttestStore.Withdrawal(r)!.ShareReturnedAtVfxHeight > 0).OrderBy(r => r));
            for (var block = 0; block < 12; block++) await Apply(Tip + 1);
            Assert.Equal(shares, PaidBack(vault));
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).ShareOwedSats);
        }

        /// <summary>A Bitcoin rewind in the middle of a round undoes the payments whose shares are still owed: those lose their places, and the ones paid back stay so.</summary>
        [Fact]
        public async Task ABitcoinRewindInTheMiddleOfARound_TakesTheSharesStillOwedOutOfIt()
        {
            const int shares = 4;
            using var rules = SharesInTurns(inTurns: true, units: 1);
            await Start();
            var vault = await OwingVault(shares);
            var settledAt = BtcAttestStore.Withdrawal(vault.Refs[0])!.ShareReturnDueBitcoinHeight - 6;
            await MineAndReport(vault.Dropped);
            await ToTheRound();
            await Apply(Tip + 1);
            await Apply(Tip + 1);
            Assert.Equal(2, PaidBack(vault));
            Assert.NotNull(BtcAttestStore.GetMeta()!.ShareRoundAfter);

            await Reorganise(settledAt - 1);
            var paidBack = vault.Refs.Where(r => BtcAttestStore.Withdrawal(r)!.ShareReturnedAtVfxHeight > 0).ToList();
            Assert.Equal(3, paidBack.Count);                                                                       // one more at that block's start
            Assert.All(vault.Refs, r => Assert.Equal((VaultWithdrawalState.Pinned, null), (BtcAttestStore.Withdrawal(r)!.State, BtcAttestStore.Withdrawal(r)!.ShareTurnKey)));
            await Apply(Tip + 1);
            Assert.Null(BtcAttestStore.GetMeta()!.ShareRoundAfter);                                                 // nothing is left to do in it
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).ShareOwedSats);

            // Paid by the same transactions again: only the shares not paid back before are owed again.
            await MineAndReport(vault.Refs.Select(r => BtcTx.Parse(BtcAttestStore.Withdrawal(r)!.Pins.Single().TxHex, Network.Main)).ToArray());
            Assert.All(vault.Refs, r => Assert.Equal(paidBack.Contains(r), BtcAttestStore.Withdrawal(r)!.ShareTurnKey == null));
        }

        /// <summary>An exit part's share its locks do not take back stays owed and is tried again in the next round; the shares after it are paid back meanwhile.</summary>
        [Fact]
        public async Task AShareItsLocksDoNotTake_HoldsNoneAfterItUp_AndIsTriedAgainInTheNextRound()
        {
            using var rules = SharesInTurns(inTurns: true, units: 1);                                             // a share a block
            await Start();
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 200_000));
            var dropped = Pay(vault.Script, 100_000);
            var second = await MineAndReport(dropped);
            await Mine(Transfer(vault.Uid, 0.002M));
            var lockId = await Lock(vault.Uid, 0.001M);
            await Reorganise(second - 1);
            var burn = NewBurn();
            await Mine(Exit(burn, lockId, vault.Uid, 0.001M));
            await MineAndReport(BtcTx.Parse(Part(burn, vault.Uid).Pins.Single().TxHex, Network.Main));
            var withdrawal = await Withdraw(vault.Uid, 0.002M);
            await MineAndReport(BtcTx.Parse(withdrawal.Pins.Single().TxHex, Network.Main));
            var share = BtcAttestStore.Withdrawal(withdrawal.Ref)!.ShareReturnSats;
            Assert.True(Part(burn, vault.Uid).ShareReturnDueBitcoinHeight < BtcAttestStore.Withdrawal(withdrawal.Ref)!.ShareReturnDueBitcoinHeight); // the exit's is first
            Assert.True(share > 0);

            // The lock's record says nothing is drawn on it: it takes nothing back.
            void Drawn(long sats)
            {
                var held = VBTCBridgeLockState.GetByLockId(lockId)!;
                (held.UnlockedAmountSats, held.UnlockedAmount, held.IsUnlocked) = (sats, sats / 100_000_000M, sats == held.AmountSats);
                Assert.True(VBTCBridgeLockState.GetCollection().Update(held));
            }
            Drawn(0);
            await MineAndReport(dropped);
            await ToTheRound();
            await Apply(Tip + 1);                                                                                 // the exit's: refused
            Assert.Equal((0L, 0L), (Part(burn, vault.Uid).ShareReturnedAtVfxHeight, BtcAttestStore.Withdrawal(withdrawal.Ref)!.ShareReturnedAtVfxHeight));
            await Apply(Tip + 1);                                                                                 // the withdrawal's, after it
            Assert.Equal((0L, Tip), (Part(burn, vault.Uid).ShareReturnedAtVfxHeight, BtcAttestStore.Withdrawal(withdrawal.Ref)!.ShareReturnedAtVfxHeight));
            Assert.Equal(share, BtcAttestStore.Total(vault.Uid).ShareReturnSats);
            await Apply(Tip + 1);
            Assert.Null(BtcAttestStore.GetMeta()!.ShareRoundAfter);

            Drawn(100_000);
            await ToTheRound();
            await Apply(Tip + 1);
            Assert.Equal(Tip, Part(burn, vault.Uid).ShareReturnedAtVfxHeight);
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).ShareOwedSats);
            Assert.True(VBTCBridgeLockState.GetByLockId(lockId)!.UnlockedAmountSats < 100_000);
        }

        /// <summary>
        /// Random histories of vaults that owe shares, paid back a few a block while their deposits come and go: a node that applies the blocks
        /// again, and one restarted, restored from snapshots and holding its rows in another order now and then, hold the same after every block.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task TwoNodes_PayTheSameSharesBackInTheSameBlocks_HoweverLittleTheSecondKnows(int seed)
        {
            var prior = SettingsNow();
            using var rules = SharesInTurns(inTurns: true, units: FirstShare + OneShare);
            try
            {
                await Start();
                if (VerifiedXCore.Data.BlockchainData.GetBlockByHeight(0) == null)
                    VerifiedXCore.Data.BlockData.GetBlocks().Insert(new VerifiedXCore.Models.Block { Height = 0, Hash = "genesis-" + Guid.NewGuid().ToString("N"), Transactions = new List<VfxTx>() });
                await BeginRecording();
                var rng = new Random(seed);
                var vaults = new List<Owing>();
                for (var v = 0; v < 3; v++) vaults.Add(await OwingVault(3 + rng.Next(5)));
                await BuryShares();
                long lastDeposit = 0;
                for (var step = 0; step < 14; step++)
                {
                    var kind = rng.Next(100);
                    if (kind < 45) lastDeposit = await MineAndReport(Pay(vaults[rng.Next(vaults.Count)].Script, 20_000L * (1 + rng.Next(4)) + 1));
                    else if (kind < 60 && lastDeposit > 0)
                    {
                        await Reorganise(lastDeposit - 1);                                                         // Bitcoin drops the last deposit again
                        lastDeposit = 0;
                    }
                    else
                    {
                        while ((Tip + 1) % BtcAttestRules.TakeRetryBlocks != 0) await Apply(Tip + 1);
                        for (var b = 0; b < 1 + rng.Next(6); b++) await Apply(Tip + 1);
                    }
                }
                var paidIn = vaults.SelectMany(v => v.Refs).Select(r => BtcAttestStore.Withdrawal(r)!.ShareReturnedAtVfxHeight).Where(h => h > 0).ToHashSet();
                Assert.True(paidIn.Count > 2, $"shares were paid back in only {paidIn.Count} blocks");
                var blocks = RecordedBlocks!;
                RecordedBlocks = null;
                Func<Task<string>> nothing = () => Task.FromResult("");
                var plain = await ApplyAgain(blocks, RecordedTipBefore, nothing, null);
                var unlike = FirstDifference(blocks, RecordedStates, plain.States);
                Assert.True(unlike == null, $"seed {seed}: applied again, the blocks do not leave what they did in the run that made them, at {unlike}");
                var little = await ApplyAgain(blocks, RecordedTipBefore, nothing, new Random(seed));
                var found = FirstDifference(blocks, plain.AfterEach, little.AfterEach);
                Assert.True(found == null, $"seed {seed}: the node that knows little differs at {found}\n  its steps: {string.Join("; ", little.Steps)}");
            }
            finally { RecordedBlocks = null; Use(prior); }
        }
    }
}
