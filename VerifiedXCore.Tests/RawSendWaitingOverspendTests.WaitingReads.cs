using System;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a sender's next transaction costs a node does not grow with the vault creations, withdrawal requests and contract calls it
    /// has waiting: each is read once while it waits, whatever blocks come meanwhile. A sender may have any number of the first two
    /// waiting, and what they take still counts against what it holds. Asked of the hub method peers call and of the raw route.
    /// </summary>
    public partial class RawSendWaitingOverspendTests
    {
        private Transaction Creation(int i, int padding = 0) => Signed(TransactionType.VBTC_V2_CONTRACT_CREATE, 0M, i,
            new[] { new { Function = "Mint()", ContractUID = i.ToString("x32") + ":1790600000", Data = "not a contract", Note = new string('p', padding) } }, _sender.Address);

        private Transaction Request(decimal amount, int i, int padding = 0) => Signed(TransactionType.VBTC_V2_WITHDRAWAL_REQUEST, 0M, i,
            new { Function = "VBTCWithdrawalRequest()", ContractUID = Vault, BTCAddress = "tb1qw508d6qejxtdg4y5r3zarvary0c5xw7kxpjzsx", Amount = amount, FeeRate = 1, Note = new string('p', padding) }, _sender.Address);

        private static readonly TransactionType[] CallTypes = { TransactionType.NFT_TX, TransactionType.NFT_SALE, TransactionType.SC_TX, TransactionType.TKNZ_TX, TransactionType.FTKN_TX };

        /// <summary>A contract call no rule knows, which waits like any other: of each kind in turn, as each has a limit of its own.</summary>
        private Transaction OtherCall(int i, int padding) => Signed(CallTypes[i % CallTypes.Length], 0M, i, new { Function = "Other()", ContractUID = Nft, Note = new string('p', padding) }, _sender.Address);

        private static void NextBlock() => Globals.LastBlock = new Block { Height = Globals.LastBlock.Height + 1, Timestamp = TimeUtil.GetTime() };

        /// <summary>Runs with withdrawal requests that take their vBTC from <paramref name="debitFrom"/> on, several of a vault side by side.</summary>
        private static async Task WithRequests(long debitFrom, Func<Task> run)
        {
            var (escrow, together) = (Globals.WithdrawalEscrowHeight, Globals.VbtcWithdrawalConcurrencyHeight);
            (Globals.WithdrawalEscrowHeight, Globals.VbtcWithdrawalConcurrencyHeight) = (debitFrom, 1);
            try { await run(); }
            finally { (Globals.WithdrawalEscrowHeight, Globals.VbtcWithdrawalConcurrencyHeight) = (escrow, together); }
        }

        [Theory]
        [InlineData("creations")]
        [InlineData("requests")]
        [InlineData("calls")]
        public Task ASendersNextTransactionAfterABlock_ReadsNoneOfItsWaitingOnesAgain(string kind) => WithRequests(1, async () =>
        {
            // Keep all 65 arrivals within the sender's byte allowance.
            const int chars = 10_000;
            Transaction Next(int i) => kind == "creations" ? Creation(i, chars) : kind == "requests" ? Request(0.001M, i, chars) : OtherCall(i, chars);
            for (var i = 0; i < 60; i++)        // more than a sender may have waiting of a kind with a limit
                Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(Next(i), TransactionData.GetPool(), out var refused), refused);

            async Task<long> ReadBy(Func<Task> arrival)
            {
                var before = SameBlockDebitGuard.WaitingReadsForTests;
                await arrival();
                return SameBlockDebitGuard.WaitingReadsForTests - before;
            }
            NextBlock();
            Assert.Equal(60, await ReadBy(async () => Assert.True(await ArrivesFromAPeer(Next(100)))));

            NextBlock();
            Assert.Equal(1, await ReadBy(async () => Assert.True(await ArrivesFromAPeer(Next(101)))));    // the one that came in since
            NextBlock();
            Assert.Equal(1, await ReadBy(() => Waits(Next(102))));
            NextBlock();
            Assert.Equal(1, await ReadBy(async () => Assert.True(await ArrivesFromAPeer(Pay(1M, 103)))));
            NextBlock();
            Assert.Equal(0, await ReadBy(() => Waits(Pay(1M, 104))));
            Assert.Equal(65, Pooled().Length);
        });

        [Fact]
        public Task WhatWaitingRequestsTake_CountsInLaterBlocks_AgainstWhatTheirSenderThenHolds() => WithRequests(1, async () =>
        {
            Assert.True(await ArrivesFromAPeer(Request(0.7M, 0)));      // of the 1.2 vBTC the sender holds
            for (var block = 0; block < 3; block++)
            {
                NextBlock();
                await IsRefusedHereAndByAPeer(Request(0.6M, 10 + block));
                Assert.True(await APeerTakes(Request(0.5M, 20 + block)));
            }

            SaveVault(Vault, VbtcTestContracts.VbtcV2ContractData, 1.3M);
            NextBlock();
            await IsSentAndAPeerTakesIt(Request(0.6M, 30));
        });

        [Fact]
        public Task ARequestReadBeforeRequestsTakeTheirVbtc_CountsFromTheHeightTheyDo() => WithRequests(Globals.LastBlock.Height + 2, async () =>
        {
            Assert.True(await ArrivesFromAPeer(Request(0.7M, 0)));
            Assert.True(await APeerTakes(Request(0.6M, 1)));            // the next block takes nothing for either
            NextBlock();
            Assert.False(await APeerTakes(Request(0.6M, 2)));
            Assert.True(await APeerTakes(Request(0.5M, 3)));
        });

        [Fact]
        public async Task TheFeesOfWaitingCreations_CountInLaterBlocks()
        {
            for (var i = 0; i < 3; i++) Assert.True(await ArrivesFromAPeer(Creation(i)));
            var fees = TransactionData.GetPool().FindAll().Sum(x => x.Fee);
            var pay = Pay(1M, 10);
            for (var block = 0; block < 2; block++)
            {
                NextBlock();
                BalanceIsNow(fees + 1M);                                // the payment's own fee is not left
                await IsRefusedHereAndByAPeer(pay);
                BalanceIsNow(fees + 1M + pay.Fee);
                Assert.True(await APeerTakes(pay));
            }
        }
    }
}
