using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.Privacy;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Privacy;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a sender's waiting transactions still count for: one that can no longer be paid counts for nothing, a waiting NFT
    /// transfer keeps every later call of that NFT out, and two submitted at the same moment are judged one beside the other.
    /// Each asked of a peer and of the raw route.
    /// </summary>
    public partial class RawSendWaitingOverspendTests
    {
        private static async Task IsSentAndAPeerTakesIt(Transaction tx)
        {
            Assert.True(await APeerTakes(tx));
            await Waits(tx);
            Assert.Contains(tx.Hash, Pooled());
        }

        private static async Task<string> IsRefusedHereAndByAPeer(Transaction tx)
        {
            var before = Pooled();
            Assert.False(await APeerTakes(tx));
            var answer = await Submit(tx);
            Assert.Equal("Fail", (string?)answer["Result"]);
            Assert.StartsWith("Not broadcast", (string?)answer["Message"]);
            Assert.Equal(before, Pooled());
            return (string)answer["Message"]!;
        }

        /// <summary>Mines a transaction this node never held waiting (signed elsewhere): applied to the state, and no longer taken again.</summary>
        private static async Task Mined(params Transaction[] txs)
        {
            var block = new Block { Height = Globals.LastBlock.Height + 1, Hash = Guid.NewGuid().ToString("N"), StateRoot = "root", Timestamp = TimeUtil.GetTime(), Transactions = txs.ToList() };
            Assert.True(await StateData.UpdateTreis(block));
            Globals.LastBlock = block;
        }

        private decimal Holds() => StateData.GetSpecificAccountStateTrei(_sender.Address)!.Balance;

        // ── A waiting payment that can no longer be paid ───────────────────────────────────────────

        [Fact]
        public async Task AMinedPaymentThatLeavesAWaitingOneUnpayable_DoesNotKeepItsSendersNextOut()
        {
            await Waits(Pay(60M, 0));
            await Waits(Pay(10M, 1));
            await Mined(Pay(70M, 2));           // of 120: 50 is left, less a fee
            Assert.InRange(Holds(), 49M, 50M);

            // The 10 that can still be paid counts, the 60 that can not does not.
            Assert.Contains("Submit it again once they are mined", await IsRefusedHereAndByAPeer(Pay(45M, 3)));
            await IsSentAndAPeerTakesIt(Pay(30M, 4));
        }

        /// <summary>It is passed over, not dropped: a payment to its sender can make it payable again, and then it counts.</summary>
        [Fact]
        public async Task AWaitingPaymentThatADepositMakesPayableAgain_CountsAgain()
        {
            var waiting = Pay(60M, 0);
            await Waits(waiting);
            BalanceIsNow(50M);
            Assert.True(await APeerTakes(Pay(30M, 1)));
            Assert.Equal(new[] { waiting.Hash }, Pooled());

            BalanceIsNow(80M);

            await IsRefusedHereAndByAPeer(Pay(30M, 1));
            await IsSentAndAPeerTakesIt(Pay(15M, 1));
        }

        /// <summary>The producer reads its pool the same way: it deleted a payment that is good for one that is not.</summary>
        [Fact]
        public async Task AProducer_KeepsAndProposesAPaymentThatFits_BesideOneThatCanNoLongerBePaid()
        {
            var good = Pay(30M, 0);
            await Waits(good);
            await Waits(Pay(60M, 1));
            BalanceIsNow(50M);

            var proposed = await TransactionData.ProcessTxPool();

            Assert.Equal(good.Hash, Assert.Single(proposed).Hash);
            Assert.Equal(new[] { good.Hash }, Pooled()); // the other was judged and deleted
        }

        [Fact]
        public async Task AWaitingVbtcTransferThatDrawsMoreThanItsSenderNowHolds_DoesNotKeepItsNextOut()
        {
            var good = SendVbtc(0.1M, 0);
            await Waits(good);
            await Waits(SendVbtc(0.6M, 1));
            SaveVault(Vault, VbtcTestContracts.VbtcV2ContractData, 0.5M);

            await IsRefusedHereAndByAPeer(SendVbtc(0.45M, 2));
            var next = SendVbtc(0.3M, 3);
            await IsSentAndAPeerTakesIt(next);
            Assert.Equal(new[] { good.Hash, next.Hash }.OrderBy(h => h, StringComparer.Ordinal), (await TransactionData.ProcessTxPool()).Select(x => x.Hash).OrderBy(h => h, StringComparer.Ordinal));
        }

        /// <summary>The places a sender's waiting transactions take (past a number of them it is refused) are not held by those it can no longer pay.</summary>
        [Fact]
        public async Task WaitingPaymentsThatCanNoLongerBePaid_FillNoneOfTheirSendersPlaces()
        {
            var pool = TransactionData.GetPool();
            for (var i = 0; i <= TransactionRatingService.MostTransfersWaiting; i++) pool.InsertSafe(Pay(2M, i));
            Assert.False(await APeerTakes(Pay(0.5M, 60)));      // as many as may wait, all of them payable
            Assert.Contains("rated F", (string?)(await Submit(Pay(0.5M, 60)))["Message"]);

            BalanceIsNow(1M);

            await IsSentAndAPeerTakesIt(Pay(0.5M, 60));
        }

        [Fact]
        public async Task WaitingVbtcTransfersOfMoreThanTheirSenderNowHolds_FillNoneOfItsPlaces()
        {
            var pool = TransactionData.GetPool();
            for (var i = 0; i < MempoolEvictionUtility.MaxPendingVbtcTransfersPerSender; i++) pool.InsertSafe(SendVbtc(0.02M, i));
            var next = SendVbtc(0.01M, 60);
            Assert.NotNull(MempoolEvictionUtility.SenderLimitRefusal(next));

            SaveVault(Vault, VbtcTestContracts.VbtcV2ContractData, 0.015M);

            await IsSentAndAPeerTakesIt(next);
        }

        /// <summary>
        /// The same for bridge locks and for token transfers, asked of the limit itself. Of locks that can still be mined each
        /// takes its place, in the pool or arriving.
        /// </summary>
        [Fact]
        public async Task WaitingLocksAndTokenTransfersOfMoreThanTheirSenderNowHolds_FillNoneOfItsPlaces()
        {
            Transaction Lock(long nonce) => Signed(TransactionType.VBTC_V2_BRIDGE_LOCK, 0M, nonce, new
            {
                Function = "VBTCBridgeLock()", ContractUID = Vault, FromAddress = _sender.Address, Amount = 0.1M, LockId = Guid.NewGuid().ToString("N"), EvmDestination = "0x" + new string('1', 40),
            });
            var pool = TransactionData.GetPool();
            var locks = Enumerable.Range(0, TransactionValidatorService.MaxPendingBridgeLocksPerSender).Select(i => Lock(i)).ToList();
            locks.ForEach(l => pool.InsertSafe(l));
            Assert.Equal(locks.Count, TransactionData.BridgeLocksAhead(Lock(20)));
            Assert.Equal(locks.Count - 1, TransactionData.BridgeLocksAhead(locks[^1]));
            SaveVault(Vault, VbtcTestContracts.VbtcV2ContractData, 0.05M);
            Assert.Equal(0, TransactionData.BridgeLocksAhead(Lock(20)));

            pool.DeleteAll();
            for (var i = 0; i < 26; i++) pool.InsertSafe(SendTokens(3M, i));
            Assert.Equal(TransactionRating.F, await TransactionRatingService.GetTransactionRating(SendTokens(1M, 30)));
            var accounts = StateData.GetAccountStateTrei();
            var account = accounts.FindOne(x => x.Key == _sender.Address);
            account.TokenAccounts!.Single().Balance = 2M;
            accounts.UpdateSafe(account);
            Assert.Equal(TransactionRating.A, await TransactionRatingService.GetTransactionRating(SendTokens(1M, 30)));
        }

        private Transaction SendTokens(decimal amount, long nonce) => Signed(TransactionType.NFT_TX, 0M, nonce,
            new { Function = "TokenTransfer()", ContractUID = Token, FromAddress = _sender.Address, ToAddress = _other.Address, Amount = amount, TokenTicker = "T", TokenName = "T" });

        [Fact]
        public async Task AWaitingTokenTransferOfMoreThanItsSenderNowHolds_DoesNotKeepItsNextOut()
        {
            await Waits(SendTokens(60M, 0));
            await Waits(SendTokens(10M, 1));
            var accounts = StateData.GetAccountStateTrei();
            var account = accounts.FindOne(x => x.Key == _sender.Address);
            account.TokenAccounts!.Single().Balance = 50M;
            accounts.UpdateSafe(account);

            await IsRefusedHereAndByAPeer(SendTokens(45M, 2));
            await IsSentAndAPeerTakesIt(SendTokens(30M, 3));
        }

        /// <summary>
        /// A reserve account keeps 0.5 VFX, so a waiting payment that would leave it less can not be mined; its Recover() and other
        /// reserve calls are not held to that here. From the nonce rule a waiting transaction below its sender's nonce can not be.
        /// </summary>
        [Fact]
        public void WhatAWaitingRowCanStillTake_IsReadAsTheRulesReadIt()
        {
            const string reserve = "xRBXreserveThatPaysTwice000000000000";
            var accounts = StateData.GetAccountStateTrei();
            accounts.InsertSafe(new AccountStateTrei { Key = reserve, Balance = 10M, Nonce = 5 });
            Transaction Row(decimal amount, long nonce, TransactionType type = TransactionType.TX) =>
                new() { Hash = Guid.NewGuid().ToString("N"), FromAddress = reserve, ToAddress = _other.Address, Amount = amount, Nonce = nonce, TransactionType = type, Timestamp = TimeUtil.GetTime(), Signature = "s" };
            string? With(Transaction waiting)
            {
                TransactionData.GetPool().DeleteAll();
                TransactionData.GetPool().InsertSafe(waiting);
                return TransactionData.PendingOverspendReason(Row(5M, 6));
            }

            Assert.NotNull(With(Row(9.5M, 5)));
            Assert.Null(With(Row(9.6M, 5)));
            Assert.NotNull(With(Row(9.6M, 5, TransactionType.RESERVE)));

            var prior = Globals.TXHeightRule4;
            try
            {
                Assert.NotNull(With(Row(6M, 4)));
                Globals.TXHeightRule4 = 0;
                Assert.Null(With(Row(6M, 4)));
                Assert.NotNull(With(Row(6M, 5)));
            }
            finally { Globals.TXHeightRule4 = prior; }
        }

        /// <summary>A reserve account that holds less than the 0.5 VFX it keeps can still recover: its waiting Recover() keeps a second one of the same time out.</summary>
        [Fact]
        public async Task AWaitingRecoverOfANearlyEmptyReserve_StillCounts()
        {
            const string reserve = "xRBXreserveWithNearlyNothing00000000";
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, Balance = 0.4M, Nonce = 0 });
            var signedAt = TimeUtil.GetTime();
            Transaction Recover(long nonce) => new()
            {
                Hash = Guid.NewGuid().ToString("N"), FromAddress = reserve, ToAddress = "Reserve_Base", Fee = 0.00001M, Nonce = nonce, TransactionType = TransactionType.RESERVE, Timestamp = signedAt, Signature = "s",
                Data = JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = _other.Address, RecoverySigScript = "s", SignatureTime = signedAt }),
            };
            Assert.False(await TransactionData.DoubleSpendReplayCheck(Recover(0)));
            TransactionData.GetPool().InsertSafe(Recover(0));
            Assert.True(await TransactionData.DoubleSpendReplayCheck(Recover(1)));
        }
    }
}
