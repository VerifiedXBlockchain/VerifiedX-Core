using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A watched vault that holds less Bitcoin than its holders are owed shares the difference among its payments. From
    /// <see cref="Globals.VaultShortfallSharedFromStartHeight"/> it does so from its first payment, whatever made it short;
    /// below that height only once it has paid a sweep's fee, and until then it pays in full in the order its holders
    /// withdraw. From the height, too, what a payment was not paid is recorded as owed to who asked for it, behind every
    /// holder's claim: it is paid back, oldest first, once the vault holds more than it owes. Driven through VerifyTX and
    /// UpdateTreis, with a vault made short by a deposit Bitcoin dropped after its vBTC was passed on, and no sweep.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        /// <summary>The deposit Bitcoin dropped from the short vault: confirmed again, the vault holds what it owes.</summary>
        private BtcTx _droppedDeposit = null!;

        /// <summary>A vault that holds 200,000 sats and whose one holder is owed 300,000: Bitcoin dropped a deposit of 100,000. It never swept.</summary>
        private async Task<(string Uid, string Address, NBitcoin.Script Script)> ShortVault()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 200_000));
            _droppedDeposit = Pay(vault.Script, 100_000);
            var second = await MineAndReport(_droppedDeposit);
            await Mine(Transfer(vault.Uid, 0.003M));                 // the owner passes on all it was credited
            await Reorganise(second - 1);                            // and Bitcoin drops the second deposit
            Assert.Equal(200_000, BtcAttestStore.Total(vault.Uid).HeldSats);
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).SweepFeeSats);
            Assert.Equal(-0.001M, await Spendable(vault.Uid, Minter));
            Assert.Equal(0.003M, await Spendable(vault.Uid, _holder));
            return vault;
        }

        private async Task<VaultWithdrawalRow> Withdraw(string vault, decimal amount)
        {
            var request = await Mine(RequestTx(vault, amount));
            var row = Row(request, vault);
            Assert.Equal(VaultWithdrawalState.Pinned, row.State);
            return row;
        }

        /// <summary>
        /// Bitcoin moves on by <paramref name="blocks"/> blocks that the chain reports (a deposit to another vault in the
        /// last), and VFX blocks are applied through the next one in which recorded shares are paid back.
        /// </summary>
        private async Task ToThePayBackBlockAfter(int blocks)
        {
            var other = await CreateVault(Tip + 1);
            _btc.MineEmpty(blocks - 1);
            await MineAndReport(Pay(other.Script, 10_000));
            do await Apply(Tip + 1); while (Tip % BtcAttestRules.TakeRetryBlocks != 0);
        }

        /// <summary>Two withdrawals of 150,000 from the short vault, one after the other, each settled. Returns their rows.</summary>
        private async Task<(VaultWithdrawalRow First, VaultWithdrawalRow Second)> TwoWithdrawalsOfHalf(string vault)
        {
            var first = await Withdraw(vault, 0.0015M);
            await MineAndReport(BtcTx.Parse(first.Pins[0].TxHex, Network.Main));
            var second = await Withdraw(vault, 0.0015M);
            await MineAndReport(BtcTx.Parse(second.Pins[0].TxHex, Network.Main));
            return (BtcAttestStore.Withdrawal(first.Ref)!, BtcAttestStore.Withdrawal(second.Ref)!);
        }

        [Fact]
        public async Task FromTheHeight_AShortVaultThatNeverSwept_PaysEveryWithdrawalTheSamePartOfItsAmount_InWhateverOrder()
        {
            var prior = Globals.VaultShortfallSharedFromStartHeight;
            Globals.VaultShortfallSharedFromStartHeight = 1;
            try
            {
                var vault = await ShortVault();

                // The vault holds two thirds of its claims: the first half withdrawn is paid two thirds, and so is the second.
                var (first, second) = await TwoWithdrawalsOfHalf(vault.Uid);
                Assert.Equal(50_000, first.ShortfallShareSats);
                Assert.Equal(100_000 - first.Pins[0].FeeSats, first.Pins[0].DestinationSats);
                Assert.Equal(50_000, second.ShortfallShareSats);
                Assert.Equal(100_000 - second.Pins[0].FeeSats, second.Pins[0].DestinationSats);

                // The vault's Bitcoin and its claims come out even. What each was not paid is recorded as owed, and is
                // nobody's vBTC while the vault does not hold it.
                Assert.Equal(0, BtcAttestStore.Total(vault.Uid).HeldSats);
                Assert.Equal(0M, await Spendable(vault.Uid, _holder));
                Assert.Equal(50_000, first.ShareReturnSats);
                Assert.Equal(50_000, second.ShareReturnSats);
                Assert.Equal(0, first.ShareReturnedAtVfxHeight);
                Assert.Equal(0, BtcAttestStore.Total(vault.Uid).ShareReturnSats);
                // What is owed back comes off what the owner can spend: the next 100,000 the vault holds are not the owner's.
                Assert.Equal(100_000, BtcAttestStore.Total(vault.Uid).ShareOwedSats);
                Assert.Equal(-0.001M, await Spendable(vault.Uid, Minter));
            }
            finally { Globals.VaultShortfallSharedFromStartHeight = prior; }
        }

        /// <summary>
        /// What is owed back is paid out of the vault's surplus, and a payback is spendable at once. A fresh large deposit is
        /// not yet buried as deep as its value asks (DepositMaturityHeight): it pays nothing back until it is, or a Bitcoin
        /// reorganisation could undo it after its vBTC had been paid out.
        /// </summary>
        [Fact]
        public async Task AYoungDeposit_PaysNothingBack_UntilItIsDeepEnough()
        {
            var prior = Globals.VaultShortfallSharedFromStartHeight;
            var priorMaturity = Globals.DepositMaturityHeight;
            Globals.VaultShortfallSharedFromStartHeight = 1;
            BtcAttestRules.ShareReturnBlocksOverride = 6;
            try
            {
                var vault = await ShortVault();
                var (first, _) = await TwoWithdrawalsOfHalf(vault.Uid);
                await ToThePayBackBlockAfter(6);
                Assert.Equal(0, BtcAttestStore.Withdrawal(first.Ref)!.ShareReturnedAtVfxHeight);

                Globals.DepositMaturityHeight = Tip + 1;
                var at = await MineAndReport(Pay(vault.Script, 20 * 100_000_000L));          // 20 BTC: twelve blocks deep
                Assert.True(BtcAttestStore.Total(vault.Uid).HeldSats > 0);
                await ToThePayBackBlockAfter(1);
                Assert.Equal(0, BtcAttestStore.Withdrawal(first.Ref)!.ShareReturnedAtVfxHeight);
                Assert.Equal(0M, await Spendable(vault.Uid, _holder));

                await ToThePayBackBlockAfter(12);
                Assert.True(BtcAttestStore.GetMeta()!.EventsThroughHeight + BtcAttestRules.Depth >= at + 12);
                Assert.True(BtcAttestStore.Withdrawal(first.Ref)!.ShareReturnedAtVfxHeight > 0);
                Assert.Equal(0.001M, await Spendable(vault.Uid, _holder));
            }
            finally
            {
                Globals.VaultShortfallSharedFromStartHeight = prior;
                Globals.DepositMaturityHeight = priorMaturity;
                BtcAttestRules.ShareReturnBlocksOverride = null;
            }
        }

        [Fact]
        public async Task FromTheHeight_WhatWithdrawalsWereNotPaid_IsPaidBackOnceTheVaultHoldsMoreThanItOwes_AndNotBefore()
        {
            var prior = Globals.VaultShortfallSharedFromStartHeight;
            Globals.VaultShortfallSharedFromStartHeight = 1;
            BtcAttestRules.ShareReturnBlocksOverride = 6;
            try
            {
                var vault = await ShortVault();
                var (first, second) = await TwoWithdrawalsOfHalf(vault.Uid);

                // Buried, but the vault holds nothing over what it owes: nothing is paid back.
                await ToThePayBackBlockAfter(6);
                Assert.Equal(0M, await Spendable(vault.Uid, _holder));
                Assert.Equal(0, BtcAttestStore.Withdrawal(first.Ref)!.ShareReturnedAtVfxHeight);

                // The dropped deposit confirms again: the vault holds 100,000 it owes nobody, and both are paid back out
                // of it before any of it is the owner's.
                await MineAndReport(_droppedDeposit);
                Assert.Equal(0M, await Spendable(vault.Uid, Minter));             // not the owner's to spend meanwhile
                await ToThePayBackBlockAfter(1);
                Assert.Equal(0.001M, await Spendable(vault.Uid, _holder));
                Assert.Equal(0M, await Spendable(vault.Uid, Minter));
                Assert.Equal(0, BtcAttestStore.Total(vault.Uid).ShareOwedSats);
                Assert.True(BtcAttestStore.Withdrawal(first.Ref)!.ShareReturnedAtVfxHeight > 0);
                Assert.True(BtcAttestStore.Withdrawal(second.Ref)!.ShareReturnedAtVfxHeight > 0);
                Assert.Equal(100_000, BtcAttestStore.Total(vault.Uid).ShareReturnSats);

                // Paid back once: later blocks credit nothing more.
                await ToThePayBackBlockAfter(1);
                Assert.Equal(0.001M, await Spendable(vault.Uid, _holder));
            }
            finally
            {
                Globals.VaultShortfallSharedFromStartHeight = prior;
                BtcAttestRules.ShareReturnBlocksOverride = null;
            }
        }

        [Fact]
        public async Task FromTheHeight_ASurplusThatCoversOnlyTheOldestRecord_PaysThatOneBack_AndTheNextWaits()
        {
            var prior = Globals.VaultShortfallSharedFromStartHeight;
            Globals.VaultShortfallSharedFromStartHeight = 1;
            BtcAttestRules.ShareReturnBlocksOverride = 6;
            try
            {
                var vault = await ShortVault();
                var (first, second) = await TwoWithdrawalsOfHalf(vault.Uid);
                await ToThePayBackBlockAfter(6);

                // 60,000 arrive: enough for the first record of 50,000, not for the second as well.
                await MineAndReport(Pay(vault.Script, 60_000));
                await ToThePayBackBlockAfter(1);

                Assert.True(BtcAttestStore.Withdrawal(first.Ref)!.ShareReturnedAtVfxHeight > 0);
                Assert.Equal(0, BtcAttestStore.Withdrawal(second.Ref)!.ShareReturnedAtVfxHeight);
                Assert.Equal(0.0005M, await Spendable(vault.Uid, _holder));
                // The 10,000 left over are held for the record still owed, not the owner's.
                Assert.Equal(50_000, BtcAttestStore.Total(vault.Uid).ShareOwedSats);
                Assert.Equal(-0.0004M, await Spendable(vault.Uid, Minter));
            }
            finally
            {
                Globals.VaultShortfallSharedFromStartHeight = prior;
                BtcAttestRules.ShareReturnBlocksOverride = null;
            }
        }

        [Fact]
        public async Task FromTheHeight_ASettlementBitcoinUndoes_TakesTheRecordedShareWithIt()
        {
            var prior = Globals.VaultShortfallSharedFromStartHeight;
            Globals.VaultShortfallSharedFromStartHeight = 1;
            try
            {
                var vault = await ShortVault();
                var row = await Withdraw(vault.Uid, 0.0015M);
                var payment = BtcTx.Parse(row.Pins[0].TxHex, Network.Main);
                var settledAt = await MineAndReport(payment);
                Assert.Equal(50_000, BtcAttestStore.Withdrawal(row.Ref)!.ShareReturnSats);

                // Bitcoin drops the block that paid it: pinned again, nothing recorded, nothing credited.
                await Reorganise(settledAt - 1);
                row = BtcAttestStore.Withdrawal(row.Ref)!;
                Assert.Equal(VaultWithdrawalState.Pinned, row.State);
                Assert.Equal(0, row.ShareReturnSats);
                Assert.Equal(0, row.ShareReturnDueBitcoinHeight);
                Assert.Equal(0.0015M, await Spendable(vault.Uid, _holder));

                // The same transaction confirms again: recorded again, once.
                await MineAndReport(payment);
                row = BtcAttestStore.Withdrawal(row.Ref)!;
                Assert.Equal(VaultWithdrawalState.Settled, row.State);
                Assert.Equal(50_000, row.ShareReturnSats);
            }
            finally { Globals.VaultShortfallSharedFromStartHeight = prior; }
        }

        [Fact]
        public async Task BelowTheHeight_AShortVaultThatNeverSwept_PaysInFullInTheOrderItsHoldersWithdraw()
        {
            Assert.Equal(long.MaxValue, Globals.VaultShortfallSharedFromStartHeight);
            var vault = await ShortVault();

            var first = await Withdraw(vault.Uid, 0.0015M);
            Assert.Equal(0, first.ShortfallShareSats);
            Assert.Equal(150_000 - first.Pins[0].FeeSats, first.Pins[0].DestinationSats);
            await MineAndReport(BtcTx.Parse(first.Pins[0].TxHex, Network.Main));
            Assert.Equal(0, BtcAttestStore.Withdrawal(first.Ref)!.ShareReturnSats);
            Assert.Equal(0, BtcAttestStore.Total(vault.Uid).ShareReturnSats);
        }

        [Fact]
        public async Task FromTheHeight_AVaultThatHoldsWhatItsHoldersAreOwed_PaysInFull()
        {
            var prior = Globals.VaultShortfallSharedFromStartHeight;
            Globals.VaultShortfallSharedFromStartHeight = 1;
            try
            {
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await MineAndReport(Pay(vault.Script, 200_000));
                await Mine(Transfer(vault.Uid, 0.002M));
                Assert.Equal(0M, await Spendable(vault.Uid, Minter));

                var row = await Withdraw(vault.Uid, 0.0015M);
                Assert.Equal(0, row.ShortfallShareSats);
                Assert.Equal(150_000 - row.Pins[0].FeeSats, row.Pins[0].DestinationSats);
            }
            finally { Globals.VaultShortfallSharedFromStartHeight = prior; }
        }

        /// <summary>
        /// A payment the vault's key made for a request the chain does not hold yet (signed on a chain this node has
        /// left) is kept. It paid the request's amount less its share; the request mined later takes it, and is not fixed
        /// and paid again on other coins.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_ARequestMinedAfterItsPaymentWasMade_TakesThePaymentMadeForItsShare()
        {
            var prior = Globals.VaultShortfallSharedFromStartHeight;
            Globals.VaultShortfallSharedFromStartHeight = 1;
            try
            {
                var vault = await ShortVault();
                var coin = Assert.Single(BtcAttestStore.FreeCoinsOf(vault.Uid));
                var signedElsewhere = PaymentOf(new[] { coin.Outpoint }, 200_000, vault.Script, 100_000, feeSats: 1_000);
                await MineAndReport(signedElsewhere);
                Assert.NotNull(BtcAttestStore.Payment(signedElsewhere.GetHash().ToString(), vault.Uid));

                var request = await Mine(RequestTx(vault.Uid, 0.0015M));

                var row = Row(request, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Settled, row.State);
                Assert.Equal(signedElsewhere.GetHash().ToString(), row.SettledTxid);
                Assert.Empty(BtcAttestStore.WithdrawalsOf(vault.Uid, VaultWithdrawalState.Pinned));
                Assert.Equal(100_000, BtcAttestStore.Total(vault.Uid).HeldSats);
                Assert.Equal(50_000, row.ShareReturnSats);                               // what that payment did not pay of its amount
            }
            finally { Globals.VaultShortfallSharedFromStartHeight = prior; }
        }

        /// <summary>
        /// A kept payment that paid less than a waiting request is owed after its share does not settle it: what the
        /// payment took out of the vault is not counted as part of the shortfall the request shares.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_APaymentSmallerThanARequestIsOwed_DoesNotSettleIt()
        {
            var prior = Globals.VaultShortfallSharedFromStartHeight;
            Globals.VaultShortfallSharedFromStartHeight = 1;
            try
            {
                var vault = await ShortVault();
                var coin = Assert.Single(BtcAttestStore.FreeCoinsOf(vault.Uid));
                // Made for a request of 100,000 and its share: 66,666 before the fee. The request that is mined asks 150,000.
                var forAnother = PaymentOf(new[] { coin.Outpoint }, 200_000, vault.Script, 66_666, feeSats: 1_000);
                await MineAndReport(forAnother);

                var request = await Mine(RequestTx(vault.Uid, 0.0015M));

                var row = Row(request, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Pinned, row.State);
                Assert.Null(row.SettledTxid);
                Assert.Null(BtcAttestStore.Payment(forAnother.GetHash().ToString(), vault.Uid)!.ClaimedByRef);
            }
            finally { Globals.VaultShortfallSharedFromStartHeight = prior; }
        }

        /// <summary>
        /// A bridge exit has no account on VFX: what its part was not paid of its share is refunded to its burner on Base,
        /// under an id of its own, once the vault holds more than it owes, and the same amount is given back on the part's
        /// lock so that what is minted there stays backed. With no burner recorded it is given back on the lock alone.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FromTheHeight_WhatAnExitPartWasNotPaid_IsRefundedToItsBurnerAndGivenBackOnItsLock_OnceTheVaultHoldsIt(bool withBurner)
        {
            var prior = Globals.VaultShortfallSharedFromStartHeight;
            var priorPartRefund = Globals.ExitPartRefundHeight;
            Globals.VaultShortfallSharedFromStartHeight = 1;
            Globals.ExitPartRefundHeight = 1;                        // an exit may name the Base address that burned
            BtcAttestRules.ShareReturnBlocksOverride = 6;
            try
            {
                // The vault holds 200,000 sats against 300,000 owed: 200,000 to the holder and 100,000 locked for the bridge.
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await MineAndReport(Pay(vault.Script, 200_000));
                var dropped = Pay(vault.Script, 100_000);
                var second = await MineAndReport(dropped);
                await Mine(Transfer(vault.Uid, 0.002M));
                var lockId = await Lock(vault.Uid, 0.001M);
                await Reorganise(second - 1);
                Assert.Equal(-0.001M, await Spendable(vault.Uid, Minter));

                var burn = NewBurn();
                var burner = "0x" + new string('b', 40);
                var data = JObject.Parse(Exit(burn, lockId, vault.Uid, 0.001M).Data);
                if (withBurner) data["BaseBurner"] = burner;
                await Mine(SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, data, free: true));
                var part = Part(burn, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Pinned, part.State);
                Assert.Equal(33_334, part.ShortfallShareSats);

                // Settled: the exit counts for its whole part, as the shortfall closes with it; the rest is recorded.
                await MineAndReport(BtcTx.Parse(part.Pins[0].TxHex, Network.Main));
                part = Part(burn, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Settled, part.State);
                Assert.Equal(33_334, part.ShareReturnSats);
                Assert.Equal(100_000, BtcAttestStore.Total(vault.Uid).SettledExitSats);
                Assert.Equal(100_000, VBTCBridgeLockState.GetByLockId(lockId)!.UnlockedAmountSats);

                // Buried, and still short: nothing is refunded.
                await ToThePayBackBlockAfter(6);
                Assert.Null(VBTCBridgeRefundState.Get(BtcWithdrawals.ShareRefundId(burn, vault.Uid)));
                Assert.Equal(0, Part(burn, vault.Uid).ShareReturnedAtVfxHeight);

                // The dropped deposit confirms again: the vault holds what the part was not paid.
                await MineAndReport(dropped);
                await ToThePayBackBlockAfter(1);
                Assert.True(Part(burn, vault.Uid).ShareReturnedAtVfxHeight > 0);
                Assert.Equal(66_666, VBTCBridgeLockState.GetByLockId(lockId)!.UnlockedAmountSats); // the rest is locked again
                Assert.Equal(66_666, BtcAttestStore.Total(vault.Uid).SettledExitSats);              // and the exit paid that much less
                Assert.Equal(0, BtcAttestStore.Total(vault.Uid).ShareReturnSats);                   // that total is the withdrawals'
                var refund = VBTCBridgeRefundState.Get(BtcWithdrawals.ShareRefundId(burn, vault.Uid));
                if (!withBurner)
                {
                    Assert.Null(refund);                                                            // nobody to refund
                    return;
                }
                Assert.NotNull(refund);
                Assert.EndsWith("#" + vault.Uid + "#share", refund!.RefundId);
                Assert.Equal(33_334, refund.AmountSats);
                Assert.Equal(burner, refund.BaseBurner);
                Assert.Equal(BtcWithdrawals.ExitPartShareReason, refund.Reason);
            }
            finally
            {
                Globals.VaultShortfallSharedFromStartHeight = prior;
                Globals.ExitPartRefundHeight = priorPartRefund;
                BtcAttestRules.ShareReturnBlocksOverride = null;
            }
        }

        /// <summary>An exit names its burner from ExitPartRefundHeight, and its unpaid share is refunded to that address: the networks' heights are declared in that order.</summary>
        [Fact]
        public void TheShortfallHeight_IsDeclaredNoEarlierThanTheHeightAnExitNamesItsBurnerFrom()
        {
            Assert.True(Globals.ExitPartRefundTestnetHeight <= Globals.VaultShortfallSharedFromStartTestnetHeight);
            Assert.True(Globals.CustomTestNetLateRulesHeight <= Globals.CustomTestNetDecemberRulesHeight);
        }

        /// <summary>The route that hands a withdrawal request out to be signed says what the vault would pay it as it stands.</summary>
        [Theory]
        [InlineData(true, 100_000)]
        [InlineData(false, 150_000)]
        public async Task TheRequestHandedOutToSign_SaysWhatTheVaultWouldPay(bool fromTheHeight, long expectedPayoutSats)
        {
            var prior = Globals.VaultShortfallSharedFromStartHeight;
            Globals.VaultShortfallSharedFromStartHeight = fromTheHeight ? 1 : long.MaxValue;
            try
            {
                var vault = await ShortVault();

                var answer = JObject.Parse(await new VBTCController().GetRawRequestWithdrawalTxData(new VBTCWithdrawalPayload
                {
                    SmartContractUID = vault.Uid, RequestorAddress = _holder.Address, BTCAddress = BtcDest, Amount = 0.0015M, FeeRate = 10,
                }));

                Assert.True(answer["Success"]!.Value<bool>(), answer.ToString());
                Assert.Equal(150_000, answer["AmountSats"]!.Value<long>());
                Assert.Equal(expectedPayoutSats, answer["ExpectedPayoutSats"]!.Value<long>());
                Assert.Equal(150_000 - expectedPayoutSats, answer["OwedBackSats"]!.Value<long>()); // below the height nothing is held back here: 0
                Assert.True(answer["OwedBackPaidOnlyFromSurplus"]!.Value<bool>());
                Assert.Equal(BtcAttestRules.ShareReturnBlocks, answer["OwedBackNoSoonerThanBitcoinBlocks"]!.Value<int>());
                // A vault the chain does not watch pays the amount: nothing here is known about what it holds.
                Assert.Equal(150_000, BtcWithdrawals.ExpectedPayoutSats("a-vault-the-chain-does-not-watch", 150_000, Tip + 1));
            }
            finally { Globals.VaultShortfallSharedFromStartHeight = prior; }
        }
    }
}
