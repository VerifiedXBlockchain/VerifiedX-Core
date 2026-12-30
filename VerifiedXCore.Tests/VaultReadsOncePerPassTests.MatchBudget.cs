using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Models;
using Xunit;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From WithdrawalMatchBudgetHeight matching waiting requests to kept payments counts for the block's budget: on a vault the
    /// holder of its key made short, where each request is matched to the payments one by one, a block matches no more than its
    /// budget allows and the rest wait, held back; a held one's cancel is taken and closes it at its vault's turn. Below the height, as before;
    /// and at devnet's heights for the shortfall share and the payout bound, the same results as matching one by one.
    /// </summary>
    public partial class VaultReadsOncePerPassTests
    {
        private VfxTx RequestBy(V from, string vault, long sats, long feeRate)
        {
            var tx = new VfxTx
            {
                Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = from.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_REQUEST,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalRequest()", ContractUID = vault, BTCAddress = BtcDest, Amount = sats / 100_000_000M, FeeRate = feeRate, UniqueId = Guid.NewGuid().ToString("N") }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        private VfxTx TransferTo(string vault, decimal amount, V to)
        {
            var tx = new VfxTx
            {
                Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = to.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_TRANSFER,
                Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = vault, FromAddress = Minter.Address, ToAddress = to.Address, Amount = amount }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, Minter.Key, Minter.Pub);
            return tx;
        }

        private VfxTx Cancel(V from, string vault, string requestHash)
        {
            var tx = new VfxTx
            {
                Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), FromAddress = from.Address, ToAddress = from.Address, Amount = 0.0M, Fee = 0, Nonce = 0,
                TransactionType = TransactionType.VBTC_V2_WITHDRAWAL_CANCEL,
                Data = JsonConvert.SerializeObject(new { Function = "VBTCWithdrawalCancel()", ContractUID = vault, WithdrawalRequestHash = requestHash }),
            };
            tx.Fee = VerifiedXCore.Services.FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = VerifiedXCore.Services.SignatureService.CreateSignature(tx.Hash, from.Key, from.Pub);
            return tx;
        }

        /// <summary>
        /// The reviewer's shape, scaled: kept payments to the requests' address (every fifth pays one), the vault made short when
        /// <paramref name="drainSats"/> (its owner passes vBTC on to a holder, then the key spends the owner's coin elsewhere), then
        /// requests to the address in one block (each at a fee rate of its own), a 30th block and another. Per block, the payments
        /// looked at; the outcome; the requests.
        /// </summary>
        private async Task<(string Outcome, long[] LookedPerBlock, VfxTx[] Requests, string Vault, long ShortSats)> ShortVaultShape(int payments, int requests, long drainSats, Action? beforeRequests = null)
        {
            var vault = await CreateVault(Tip + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 200_000_000));
            var ownerCoin = BtcAttestStore.FreeCoinsOf(vault.Uid).Single();
            await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 200_000L)).ToArray()));
            var txids = new List<string>();
            var i = 0;
            foreach (var coin in BtcAttestStore.FreeCoinsOf(vault.Uid).Where(c => c.Outpoint != ownerCoin.Outpoint).OrderBy(c => c.Outpoint, StringComparer.Ordinal).ToList())
            {
                var outputs = new List<(Script, long)> { (Destination, 546L) };
                if (i++ % 5 == 0) outputs.Add((Destination, 10_000L - 500 - (i * 37) % 400));
                outputs.Add((vault.Script, coin.ValueSats - 500 - outputs.Sum(o => o.Item2)));
                var tx = Spending(coin, outputs.ToArray());
                txids.Add(tx.GetHash().ToString());
                await MineAndReport(tx);
            }
            if (drainSats > 0)
            {
                await ValidThenApply(Tip + 1, TransferTo(vault.Uid, 1.5M, Signers[0]));
                await MineAndReport(Spending(ownerCoin, (Elsewhere(), drainSats), (vault.Script, 200_000_000 - drainSats - 1_000)));
            }
            var shortSats = BtcWithdrawals.ShortfallSatsOf(vault.Uid, Tip + 1);
            beforeRequests?.Invoke();
            // A fee rate of its own for each of the first 48 (the order they are tried in does not fall to their references), then by turns.
            var txs = Enumerable.Range(0, requests).Select(n => drainSats > 0 ? RequestBy(Signers[0], vault.Uid, 10_000, 2 + n % 48) : Request(vault.Uid, 10_000, 2 + n % 48)).ToArray();
            var looked = new long[3];
            var at = BtcWithdrawals.PaymentsLookedAtForTests;
            await ValidThenApply(Next(retry: false), txs);
            looked[0] = BtcWithdrawals.PaymentsLookedAtForTests - at;
            at = BtcWithdrawals.PaymentsLookedAtForTests;
            await Apply(Next(retry: true));
            looked[1] = BtcWithdrawals.PaymentsLookedAtForTests - at;
            at = BtcWithdrawals.PaymentsLookedAtForTests;
            await Apply(Next(retry: false));
            looked[2] = BtcWithdrawals.PaymentsLookedAtForTests - at;
            var payment = BtcAttestStore.PaymentsOf(vault.Uid).ToDictionary(p => p.Txid, StringComparer.Ordinal);
            var refs = txs.Select(t => Row(t, vault.Uid).Ref).ToList();
            var outcome = string.Join("\n", txs.Select(t => Row(t, vault.Uid)).Select(r =>
                    $"{r.State}|{r.ShortfallShareSats}|{(r.SettledTxid is { } settled ? txids.IndexOf(settled) : -1)}|{r.WaitingReason}")
                .Concat(txids.Select(t => $"payment {txids.IndexOf(t)}: {(payment[t].ClaimedByRef is { } by ? refs.IndexOf(by) : -1)}")));
            return (outcome, looked, txs, vault.Uid, shortSats);
        }

        private (long Shared, long Bound, long Match, long Value, long Pin, int? Budget) DevnetMatchHeights() =>
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinsInValueOrderHeight,
             Globals.VaultPinBudgetHeight, BtcWithdrawals.PinCoinReadBudgetForTests);

        private void RestoreMatchHeights((long Shared, long Bound, long Match, long Value, long Pin, int? Budget) prior) =>
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight, Globals.WithdrawalMatchBudgetHeight, Globals.CoinsInValueOrderHeight,
             Globals.VaultPinBudgetHeight, BtcWithdrawals.PinCoinReadBudgetForTests) = prior;

        [Theory]
        [InlineData(0L)]
        [InlineData(60_000_000L)]
        public async Task AtDevnetsShareAndPayoutHeights_KeptPaymentsMatchAsOneByOne_ShortVaultOrNot(long drain)
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            BtcWithdrawals.CheckClaimByAmountForTests = true;
            BtcWithdrawals.ClaimByAmountMismatchesForTests.Clear();
            try
            {
                await Start();
                var indexed = await ShortVaultShape(30, 40, drain);
                BtcWithdrawals.CheckClaimByAmountForTests = false;
                BtcWithdrawals.PaymentIndexOffForTests = true;
                var asBefore = await ShortVaultShape(30, 40, drain);
                BtcWithdrawals.PaymentIndexOffForTests = false;
                if (drain > 0) Assert.True(indexed.ShortSats > 0, "the vault is not short");
                Assert.Empty(BtcWithdrawals.ClaimByAmountMismatchesForTests);
                Assert.Equal(asBefore.Outcome, indexed.Outcome);
                Assert.Contains("Settled|", indexed.Outcome);
            }
            finally
            {
                (BtcWithdrawals.PaymentIndexOffForTests, BtcWithdrawals.CheckClaimByAmountForTests) = (false, false);
                RestoreMatchHeights(prior);
            }
        }

        [Theory]
        [InlineData(0L)]
        [InlineData(60_000_000L)]
        public async Task MatchingKeptPayments_UsesTheKeysThatSelectedTheOutputs(long drain)
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                long before = -1;
                var indexed = await ShortVaultShape(12, 16, drain, () => before = BtcWithdrawals.MatchKeyLookupsForTests);
                Assert.Equal(before, BtcWithdrawals.MatchKeyLookupsForTests);
                Assert.Contains("Settled|", indexed.Outcome);
                Assert.Equal(drain > 0, indexed.ShortSats > 0);
                BtcWithdrawals.PaymentIndexOffForTests = true;
                var walked = await ShortVaultShape(12, 16, drain);
                Assert.Equal(walked.Outcome, indexed.Outcome);
            }
            finally { BtcWithdrawals.PaymentIndexOffForTests = false; RestoreMatchHeights(prior); }
        }

        [Fact]
        public async Task AtDevnetsShareAndPayoutHeights_APaymentSpendingHeldCoinsOfAShortVault_MatchesAsBefore()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var once = await APaymentSpendingManyHeldCoins(10, 30, 40);
                BtcWithdrawals.PaymentIndexOffForTests = true;
                var asBefore = await APaymentSpendingManyHeldCoins(10, 30, 40);
                Assert.Equal(asBefore.Outcome, once.Outcome);
            }
            finally { BtcWithdrawals.PaymentIndexOffForTests = false; RestoreMatchHeights(prior); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OnAShortVault_FromTheHeight_ABlockMatchesNoMoreThanItsBudget_AndBelowItAsBefore(bool fromTheHeight)
        {
            const int payments = 60, requests = 80, budget = 2_000;
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                // The budget's rules from the requests' block on (the vault is made short under the rules before them).
                var shape = await ShortVaultShape(payments, requests, 80_000_000, () =>
                {
                    (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight) = (1, 1);
                    Globals.WithdrawalMatchBudgetHeight = fromTheHeight ? 1 : long.MaxValue;
                    BtcWithdrawals.PinCoinReadBudgetForTests = budget;
                });
                Assert.True(shape.ShortSats > 0, "the vault is not short");
                // Held: still waiting with the budget's reason (a row settled later keeps the reason it last waited for).
                bool IsHeld(VaultWithdrawalRow r) => r.State == VaultWithdrawalState.Waiting && r.WaitingReason == BtcWithdrawals.PinBudgetWaitingReason;
                var held = shape.Requests.Count(r => IsHeld(Row(r, shape.Vault)));
                if (fromTheHeight)
                {
                    // Each request counts its kept payments for the budget: a block matches about budget / payments of them, the rest wait.
                    var mostPerBlock = (budget / (payments + BtcWithdrawals.PinMatchCharge) + 2) * payments;
                    Assert.All(shape.LookedPerBlock, looked => Assert.True(looked <= mostPerBlock, $"{looked} payments looked at in a block, at most {mostPerBlock}"));
                    Assert.True(held > 0, "no request was held back");
                    // A request held back before it was matched can be cancelled: its cancel is taken, and closes it at its vault's turn.
                    var heldOne = shape.Requests.First(r => IsHeld(Row(r, shape.Vault)));
                    var cancel = Cancel(Signers[0], shape.Vault, heldOne.Hash);
                    var (ok, why) = await Verify(cancel, Tip + 1);
                    Assert.True(ok, why);
                    // And the wallet's views say so: cancellable, held back; then, its cancel taken, not cancellable again.
                    Assert.True(BtcVaultView.CanCancel(shape.Vault, heldOne.Hash));
                    var view = Newtonsoft.Json.Linq.JObject.FromObject(BtcVaultView.Withdrawal(shape.Vault, heldOne.Hash)!);
                    Assert.True((bool)view["CanCancel"]!);
                    Assert.True((bool)view["HeldBack"]!);
                    Assert.Contains("held it back", view.ToString());
                    BtcWithdrawals.ApplyCancel(cancel, Tip + 1);
                    Assert.False(BtcVaultView.CanCancel(shape.Vault, heldOne.Hash));
                    view = Newtonsoft.Json.Linq.JObject.FromObject(BtcVaultView.Withdrawal(shape.Vault, heldOne.Hash)!);
                    Assert.False((bool)view["CanCancel"]!);
                    Assert.True((bool)view["CancelTaken"]!);
                    Assert.Contains("was cancelled by its requester", view.ToString());
                    // A row no longer waiting keeps no held height.
                    Assert.All(shape.Requests.Select(r => Row(r, shape.Vault)).Where(r => r.State != VaultWithdrawalState.Waiting), r => Assert.Null(r.HeldSinceVfxHeight));
                }
                else
                {
                    // Below the height every request is matched to every kept payment to its address, whatever the block spent.
                    Assert.True(shape.LookedPerBlock[0] >= (long)requests * payments / 5, $"{shape.LookedPerBlock[0]} payments looked at");
                    var anyHeld = shape.Requests.FirstOrDefault(r => Row(r, shape.Vault) is { State: VaultWithdrawalState.Waiting, WaitingReason: var w } && w == BtcWithdrawals.PinBudgetWaitingReason);
                    if (anyHeld != null)
                    {
                        Assert.True((await Verify(Cancel(Signers[0], shape.Vault, anyHeld.Hash), Tip + 1)).Ok);
                        Assert.True(BtcVaultView.CanCancel(shape.Vault, anyHeld.Hash));
                    }
                }
            }
            finally { RestoreMatchHeights(prior); }
        }

        [Fact]
        public async Task BelowTheHeight_AShortVaultsRequestsMatch_AsBeforeTheBudgetCountedMatching()
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            Globals.WithdrawalMatchBudgetHeight = long.MaxValue;
            try
            {
                await Start();
                var now = await ShortVaultShape(30, 40, 60_000_000);
                BtcWithdrawals.PaymentIndexOffForTests = true;
                var asBefore = await ShortVaultShape(30, 40, 60_000_000);
                Assert.Equal(asBefore.Outcome, now.Outcome);
            }
            finally { BtcWithdrawals.PaymentIndexOffForTests = false; RestoreMatchHeights(prior); }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACancelOfAHeldRow_IsJudgedAtItsOwnBlock_WhenTheBlockIsAppliedAgainWithTheTipOnEitherSideOfTheHeight(bool tipPastTheHeight)
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            var lastBlock = Globals.LastBlock;
            try
            {
                await Start();
                var shape = await ShortVaultShape(60, 80, 80_000_000, () =>
                {
                    (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight) = (1, 1);
                    Globals.WithdrawalMatchBudgetHeight = long.MaxValue;
                    BtcWithdrawals.PinCoinReadBudgetForTests = 2_000;
                });
                var target = shape.Requests.First(r => Row(r, shape.Vault) is { State: VaultWithdrawalState.Waiting } w && w.WaitingReason == BtcWithdrawals.PinBudgetWaitingReason);
                var cancelAt = Tip + 1;
                Globals.WithdrawalMatchBudgetHeight = cancelAt + 50; // the cancel's block is below the height
                var cancel = Cancel(Signers[0], shape.Vault, target.Hash);
                Assert.True((await Verify(cancel, cancelAt)).Ok);
                // Applied again (a replay, a restore) with the tip past the height, or as it is applied live.
                lastBlock = Globals.LastBlock;
                if (tipPastTheHeight) Globals.LastBlock = new VerifiedXCore.Models.Block { Height = cancelAt + 100, Hash = lastBlock.Hash, Timestamp = lastBlock.Timestamp };
                BtcWithdrawals.ApplyCancel(cancel, cancelAt);
                Globals.LastBlock = lastBlock;
                Assert.Equal(VaultWithdrawalState.Cancelled, Row(target, shape.Vault).State);
            }
            finally { Globals.LastBlock = lastBlock; RestoreMatchHeights(prior); }
        }

        [Theory]
        [InlineData(60)]
        [InlineData(200)]
        public async Task AHeldRow_IsTriedWithinAFewBlocks_HoweverManyRowsAreHeldAfterIt(int floodPerBlock)
        {
            var prior = DevnetMatchHeights();
            (Globals.VaultShortfallSharedFromStartHeight, Globals.TakeoverPayoutBoundHeight) = (1, 1);
            try
            {
                await Start();
                var shape = await ShortVaultShape(60, 80, 80_000_000, () =>
                {
                    (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight) = (1, 1);
                    Globals.WithdrawalMatchBudgetHeight = 1;
                    // The vault's share of it (a tenth) is what its rows are matched with in a block.
                    BtcWithdrawals.PinCoinReadBudgetForTests = 20_000;
                });
                // The tracked request, at the lowest fee rate, in a block whose vault share a flood of requests spends first; then a
                // flood in every block after it, each held back once the share is spent.
                var flood = Enumerable.Range(0, 80).Select(n => RequestBy(Signers[0], shape.Vault, 10_000, 40 + n % 8)).ToList();
                var tracked = RequestBy(Signers[0], shape.Vault, 10_000, 1);
                await ValidThenApply(Next(retry: false), flood.Append(tracked).ToArray());
                var trackedRow = Row(tracked, shape.Vault);
                Assert.Equal(BtcWithdrawals.PinBudgetWaitingReason, trackedRow.WaitingReason);
                // Every block's start (but a 30th one's, which tries every waiting row) tries the longest-held row first, in full: so it
                // is tried within as many blocks as rows come before it in that order, whatever the flood after it and whatever order
                // the references (random from run to run) give the rows held with it.
                static (long, long, string) Key(VaultWithdrawalRow r) => (BtcWithdrawals.HeldSince(r) ?? r.RequestVfxHeight, r.RequestVfxHeight, r.Ref);
                var ahead = BtcAttestStore.WithdrawalsHeldByPinBudget()
                    .Count(r => r.Ref != trackedRow.Ref && Comparer<(long, long, string)>.Create((a, b) =>
                        a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : a.Item2 != b.Item2 ? a.Item2.CompareTo(b.Item2) : string.CompareOrdinal(a.Item3, b.Item3))
                        .Compare(Key(r), Key(trackedRow)) < 0);
                var bound = ahead + ahead / (BtcAttestRules.TakeRetryBlocks - 1) + 2;
                var blocks = 0;
                for (; blocks < bound; blocks++)
                {
                    var row = Row(tracked, shape.Vault);
                    if (!(row.State == VaultWithdrawalState.Waiting && row.WaitingReason == BtcWithdrawals.PinBudgetWaitingReason)) break;
                    var more = Enumerable.Range(0, floodPerBlock).Select(n => RequestBy(Signers[0], shape.Vault, 10_000, 40 + n % 8)).ToArray();
                    await ValidThenApply(Next(retry: false), more);
                }
                var tried = Row(tracked, shape.Vault);
                Assert.True(blocks < bound, $"still held after {bound} blocks ({ahead} held before it)");
                Assert.True(BtcAttestStore.WithdrawalsOf(shape.Vault, VaultWithdrawalState.Waiting).Count(w => w.WaitingReason == BtcWithdrawals.PinBudgetWaitingReason) > 50, "the flood is not held");
            }
            finally { RestoreMatchHeights(prior); }
        }

        /// <summary>
        /// Greptile's shape, scaled: so many kept payments to one address that matching one request to them costs more than the
        /// block's whole budget. A request whose matching the budget had room for is tried in full: fixed on the vault's coins,
        /// not held back again by its own matching in every block. The next one, held back by the first's, is tried first at the
        /// next block's start the same way.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARequestWhoseMatchingCostsMoreThanTheBudget_IsStillTried_NotHeldForGood(bool fromTheHeight)
        {
            const int payments = 400, budget = 300;
            var prior = DevnetMatchHeights();
            try
            {
                await Start();
                var vault = await CreateVault(Tip + 1, keyHolders: Signers);
                await MineAndReport(Pay(null, Enumerable.Range(0, payments).Select(_ => (vault.Script, 5_000L)).ToArray()));
                // One Bitcoin block of payments of the vault's key, each sending dust to the requests' address and the rest back.
                await MineAndReport(BtcAttestStore.FreeCoinsOf(vault.Uid).Select(c => Spending(c, (Destination, 546L), (vault.Script, c.ValueSats - 546 - 300))).ToArray());
                Assert.Equal(payments, BtcAttestStore.PaymentsOf(vault.Uid).Count);
                await MineAndReport(Pay(vault.Script, 1_000_000)); // a coin for the requests, and the requester's vBTC
                (Globals.CoinsInValueOrderHeight, Globals.VaultPinBudgetHeight) = (1, 1);
                Globals.WithdrawalMatchBudgetHeight = fromTheHeight ? 1 : long.MaxValue;
                BtcWithdrawals.PinCoinReadBudgetForTests = budget;

                var requests = new[] { Request(vault.Uid, 10_000, 3), Request(vault.Uid, 10_000, 2) };
                await ValidThenApply(Next(retry: false), requests);
                var first = Row(requests[0], vault.Uid);
                Assert.Equal(VaultWithdrawalState.Pinned, first.State);
                await Apply(Next(retry: false));
                Assert.Equal(VaultWithdrawalState.Pinned, Row(requests[1], vault.Uid).State);
                // Counted for the vault's share, which it spends, and for the block's budget up to that share.
                if (fromTheHeight) Assert.True(BtcWithdrawals.VaultMatchUsedForTests(vault.Uid) > budget / 10, "the matching was not counted");
            }
            finally { RestoreMatchHeights(prior); }
        }
    }
}
