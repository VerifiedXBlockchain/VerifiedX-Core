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
    /// withdraw. From the height, too, what a settled payment left of its share goes back to who asked for it once its
    /// Bitcoin transaction is buried: the requester is debited only what it was paid. Driven through VerifyTX and
    /// UpdateTreis, with a vault made short by a deposit Bitcoin dropped after its vBTC was passed on, and no sweep.
    /// </summary>
    public partial class BtcAttest23_PaymentAttributionTests
    {
        /// <summary>A vault that holds 200,000 sats and whose one holder is owed 300,000: Bitcoin dropped a deposit of 100,000. It never swept.</summary>
        private async Task<(string Uid, string Address, NBitcoin.Script Script)> ShortVault()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            await MineAndReport(Pay(vault.Script, 200_000));
            var second = await MineAndReport(Pay(vault.Script, 100_000));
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

        /// <summary>Bitcoin moves on by <paramref name="blocks"/> blocks that the chain reports (a deposit to another vault in the last), and one more VFX block is applied.</summary>
        private async Task BitcoinMovesOn(int blocks)
        {
            var other = await CreateVault(Tip + 1);
            _btc.MineEmpty(blocks - 1);
            await MineAndReport(Pay(other.Script, 10_000));
            await Apply(Tip + 1);
        }

        [Fact]
        public async Task FromTheHeight_AShortVaultThatNeverSwept_PaysAWithdrawalItsPart_AndTheRestComesBackOnceThePaymentIsBuried()
        {
            var prior = Globals.VaultShortfallSharedFromStartHeight;
            Globals.VaultShortfallSharedFromStartHeight = 1;
            BtcAttestRules.ShareReturnBlocksOverride = 6;
            try
            {
                var vault = await ShortVault();

                // Half of what the holder is owed: the vault holds two thirds of its claims, and pays two thirds of it.
                var row = await Withdraw(vault.Uid, 0.0015M);
                Assert.Equal(50_000, row.ShortfallShareSats);
                Assert.Equal(100_000 - row.Pins[0].FeeSats, row.Pins[0].DestinationSats);
                var settledAt = await MineAndReport(BtcTx.Parse(row.Pins[0].TxHex, Network.Main));
                row = BtcAttestStore.Withdrawal(row.Ref)!;
                Assert.Equal(VaultWithdrawalState.Settled, row.State);
                Assert.Equal(100_000, BtcAttestStore.Total(vault.Uid).HeldSats);

                // The third it was not paid is recorded for it, and is nobody's until the payment is buried.
                Assert.Equal(50_000, row.ShareReturnSats);
                Assert.Equal(settledAt + 6, row.ShareReturnDueBitcoinHeight);
                Assert.Equal(0, row.ShareReturnedAtVfxHeight);
                Assert.Equal(50_000, BtcAttestStore.Total(vault.Uid).ShareReturnSats);
                Assert.Equal(0.0015M, await Spendable(vault.Uid, _holder));
                Assert.Equal(-0.001M, await Spendable(vault.Uid, Minter));

                // Buried: it is the holder's vBTC again. The owner's figure never held it.
                await BitcoinMovesOn(6);
                row = BtcAttestStore.Withdrawal(row.Ref)!;
                Assert.True(row.ShareReturnedAtVfxHeight > 0);
                Assert.Equal(0, row.ShareReturnDueBitcoinHeight);
                Assert.Equal(0.002M, await Spendable(vault.Uid, _holder));
                Assert.Equal(-0.001M, await Spendable(vault.Uid, Minter));
                Assert.Equal(50_000, BtcAttestStore.Total(vault.Uid).ShareReturnSats);

                // It goes back once: later blocks credit nothing more.
                await BitcoinMovesOn(2);
                Assert.Equal(0.002M, await Spendable(vault.Uid, _holder));
            }
            finally
            {
                Globals.VaultShortfallSharedFromStartHeight = prior;
                BtcAttestRules.ShareReturnBlocksOverride = null;
            }
        }

        [Fact]
        public async Task FromTheHeight_ASettlementBitcoinUndoesBeforeItIsBuried_TakesTheRecordedShareWithIt()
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
                Assert.Equal(0, BtcAttestStore.Total(vault.Uid).ShareReturnSats);
                Assert.Equal(0.0015M, await Spendable(vault.Uid, _holder));

                // The same transaction confirms again: recorded again, once.
                await MineAndReport(payment);
                row = BtcAttestStore.Withdrawal(row.Ref)!;
                Assert.Equal(VaultWithdrawalState.Settled, row.State);
                Assert.Equal(50_000, row.ShareReturnSats);
                Assert.Equal(50_000, BtcAttestStore.Total(vault.Uid).ShareReturnSats);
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
        /// under an id of its own, once the payment is buried, and the same amount is given back on the part's lock so
        /// that what is minted there stays backed. Until then the exit counts as having paid only what it paid.
        /// </summary>
        [Fact]
        public async Task FromTheHeight_WhatAnExitPartWasNotPaid_IsRefundedToItsBurnerAndGivenBackOnItsLock_OnceThePaymentIsBuried()
        {
            var prior = Globals.VaultShortfallSharedFromStartHeight;
            var priorPartRefund = Globals.ExitPartRefundHeight;
            Globals.VaultShortfallSharedFromStartHeight = 1;
            Globals.ExitPartRefundHeight = 1;                        // an exit names the Base address that burned
            BtcAttestRules.ShareReturnBlocksOverride = 6;
            try
            {
                // The vault holds 200,000 sats against 300,000 owed: 200,000 to the holder and 100,000 locked for the bridge.
                await Start();
                var vault = await CreateVault(H1 + 1, keyHolders: Signers);
                await MineAndReport(Pay(vault.Script, 200_000));
                var second = await MineAndReport(Pay(vault.Script, 100_000));
                await Mine(Transfer(vault.Uid, 0.002M));
                var lockId = await Lock(vault.Uid, 0.001M);
                await Reorganise(second - 1);
                Assert.Equal(-0.001M, await Spendable(vault.Uid, Minter));

                var burn = NewBurn();
                var burner = "0x" + new string('b', 40);
                var data = JObject.Parse(Exit(burn, lockId, vault.Uid, 0.001M).Data);
                data["BaseBurner"] = burner;
                await Mine(SignedBy(Caster, Caster.Address, TransactionType.VBTC_V2_BRIDGE_EXIT_TO_BTC, data, free: true));
                var part = Part(burn, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Pinned, part.State);
                Assert.Equal(33_334, part.ShortfallShareSats);

                await MineAndReport(BtcTx.Parse(part.Pins[0].TxHex, Network.Main));
                part = Part(burn, vault.Uid);
                Assert.Equal(VaultWithdrawalState.Settled, part.State);
                Assert.Equal(33_334, part.ShareReturnSats);
                Assert.Equal(66_666, BtcAttestStore.Total(vault.Uid).SettledExitSats);            // what it paid, not the whole part
                Assert.Equal(0, BtcAttestStore.Total(vault.Uid).ShareReturnSats);                 // that total is the withdrawals'
                Assert.Equal(100_000, VBTCBridgeLockState.GetByLockId(lockId)!.UnlockedAmountSats);
                Assert.Null(VBTCBridgeRefundState.Get(BtcWithdrawals.ShareRefundId(burn, vault.Uid)));

                await BitcoinMovesOn(6);
                var refund = VBTCBridgeRefundState.Get(BtcWithdrawals.ShareRefundId(burn, vault.Uid));
                Assert.NotNull(refund);
                Assert.EndsWith("#" + vault.Uid + "#share", refund!.RefundId);
                Assert.Equal(33_334, refund.AmountSats);
                Assert.Equal(burner, refund.BaseBurner);
                Assert.Equal(BtcWithdrawals.ExitPartShareReason, refund.Reason);
                Assert.Equal(66_666, VBTCBridgeLockState.GetByLockId(lockId)!.UnlockedAmountSats); // the rest is locked again
                Assert.True(Part(burn, vault.Uid).ShareReturnedAtVfxHeight > 0);
                Assert.Equal(-0.001M, await Spendable(vault.Uid, Minter));                         // the owner never held it
            }
            finally
            {
                Globals.VaultShortfallSharedFromStartHeight = prior;
                Globals.ExitPartRefundHeight = priorPartRefund;
                BtcAttestRules.ShareReturnBlocksOverride = null;
            }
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
                Assert.Equal(150_000 - expectedPayoutSats, answer["ExpectedReturnSats"]!.Value<long>()); // below the height nothing is held back here: 0
                Assert.Equal(BtcAttestRules.ShareReturnBlocks, answer["ReturnAfterBitcoinBlocks"]!.Value<int>());
                // A vault the chain does not watch pays the amount: nothing here is known about what it holds.
                Assert.Equal(150_000, BtcWithdrawals.ExpectedPayoutSats("a-vault-the-chain-does-not-watch", 150_000, Tip + 1));
            }
            finally { Globals.VaultShortfallSharedFromStartHeight = prior; }
        }
    }
}
