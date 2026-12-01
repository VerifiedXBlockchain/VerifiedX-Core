using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.Models;
using Xunit;
using BtcTx = NBitcoin.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A watched vault that holds less Bitcoin than its holders are owed shares the difference among its payments. From
    /// <see cref="Globals.VaultShortfallSharedFromStartHeight"/> it does so from its first payment, whatever made it short;
    /// below that height only once it has paid a sweep's fee, and until then it pays in full in the order its holders
    /// withdraw. Driven through VerifyTX and UpdateTreis, with a vault made short by a deposit Bitcoin dropped after its
    /// vBTC was passed on, and no sweep.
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

        [Fact]
        public async Task FromTheHeight_AShortVaultThatNeverSwept_PaysEveryWithdrawalTheSamePartOfItsAmount()
        {
            var prior = Globals.VaultShortfallSharedFromStartHeight;
            Globals.VaultShortfallSharedFromStartHeight = 1;
            try
            {
                var vault = await ShortVault();

                // Half of what the holder is owed: it leaves a third in the vault, as the vault holds two thirds of its claims.
                var first = await Withdraw(vault.Uid, 0.0015M);
                Assert.Equal(50_000, first.ShortfallShareSats);
                Assert.Equal(100_000 - first.Pins[0].FeeSats, first.Pins[0].DestinationSats);
                await MineAndReport(BtcTx.Parse(first.Pins[0].TxHex, Network.Main));
                Assert.Equal(VaultWithdrawalState.Settled, BtcAttestStore.Withdrawal(first.Ref)!.State);
                Assert.Equal(100_000, BtcAttestStore.Total(vault.Uid).HeldSats);

                // The other half is paid the same part, and the vault's Bitcoin and its claims come out even.
                var second = await Withdraw(vault.Uid, 0.0015M);
                Assert.Equal(50_000, second.ShortfallShareSats);
                Assert.Equal(100_000 - second.Pins[0].FeeSats, second.Pins[0].DestinationSats);
                await MineAndReport(BtcTx.Parse(second.Pins[0].TxHex, Network.Main));
                Assert.Equal(0, BtcAttestStore.Total(vault.Uid).HeldSats);
                Assert.Equal(0M, await Spendable(vault.Uid, Minter));
                Assert.Equal(0M, await Spendable(vault.Uid, _holder));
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
                // A vault the chain does not watch pays the amount: nothing here is known about what it holds.
                Assert.Equal(150_000, BtcWithdrawals.ExpectedPayoutSats("a-vault-the-chain-does-not-watch", 150_000, Tip + 1));
            }
            finally { Globals.VaultShortfallSharedFromStartHeight = prior; }
        }
    }
}
