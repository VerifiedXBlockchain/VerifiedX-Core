using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// From Globals.SignedReserveWaitHeight a reserve's payment is its payee's once it qualifies by the signed dates: until then blocks, pools, proposals and the raw route take
    /// the CallBack() that takes it back, and a Recover() takes it back too. No checkpoint is signed in these tests, so no payment settles from the height.
    /// </summary>
    public partial class ProducerBlockRoomTests
    {
        private static void SignedWaitFrom(long from, bool settleInTurns)
        {
            Globals.SignedReserveWaitHeight = from;
            Globals.ReserveSettlementHeight = settleInTurns ? from : long.MaxValue;
        }

        private async Task WithSignedWaits(Func<Task> act)
        {
            var prior = (Globals.ReserveSettlementHeight, Globals.SignedReserveWaitHeight, Globals.PathAuditRulesHeight, Globals.BlockWriteLimitHeight, Globals.CsReportV3RulesHeight);
            var priorTimes = (Globals.PathAuditRulesTimesHeight, Globals.PathAuditRulesPriorBlockTime, Globals.PathAuditRulesBlockTime);
            try
            {
                await Start();
                Globals.PathAuditRulesHeight = 1;
                SignedWaitFrom(long.MaxValue, false);
                (Globals.PathAuditRulesTimesHeight, Globals.PathAuditRulesPriorBlockTime, Globals.PathAuditRulesBlockTime) = (1, 0, 1); // the payments fall due under them
                await act();
            }
            finally
            {
                (Globals.ReserveSettlementHeight, Globals.SignedReserveWaitHeight, Globals.PathAuditRulesHeight, Globals.BlockWriteLimitHeight, Globals.CsReportV3RulesHeight) = prior;
                (Globals.PathAuditRulesTimesHeight, Globals.PathAuditRulesPriorBlockTime, Globals.PathAuditRulesBlockTime) = priorTimes;
            }
        }

        /// <summary>A payment whose time came an hour ago, still waiting.</summary>
        private async Task<Transaction> Due(Reserve r, decimal amount)
        {
            var payment = (await OnTheirWay(r, amount))[0];
            var row = ReserveTransactions.GetTransactions(payment.Hash)!;
            row.ConfirmTimestamp = Now - 3_600;
            ReserveTransactions.GetReserveTransactionsDb()!.UpdateSafe(row);
            return payment;
        }

        private static ReserveTransactionStatus StatusOf(string hash) => ReserveTransactions.GetTransactions(hash)!.ReserveTransactionStatus;

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task APaymentPastItsTime_CanBeCalledBackUntilItSettles_FromTheHeight(bool settleInTurns) => await WithSignedWaits(async () =>
        {
            const string passed = "This TX had passed by its block's time and can no longer be called back.";
            var r = AReserve();
            var payment = await Due(r, 900M);
            var call = CallsBack(r, payment);
            SignedWaitFrom(Tip + 2, settleInTurns);
            Assert.Equal((false, passed), await TransactionValidatorService.VerifyTX(call, false, true, false, null, false, Tip + 1, Now));
            Assert.True(MempoolEvictionUtility.PastItsDeadline(call, Now));
            SignedWaitFrom(Tip + 1, settleInTurns);
            Assert.True((await TransactionValidatorService.VerifyTX(call, false, true, false, null, false, Tip + 1, Now)).Item1);
            Assert.True(await ChainTakes());
            Assert.Equal(ReserveTransactionStatus.Pending, StatusOf(payment.Hash));

            Assert.False(MempoolEvictionUtility.PastItsDeadline(call, Now));
            Assert.Null(ClockRules.ProducerRefusal(call));
            Assert.Null(new ProposalPrecheck(Tip + 1).DeadReason(call));
            var body = JObject.Parse(JsonConvert.SerializeObject(call));
            body["Data"] = JToken.Parse(call.Data!);
            Assert.DoesNotContain("not verified", await new TXV1Controller().VerifyRawTransaction(body));
            Assert.True(await PeerTakes(call));
            Assert.Contains((await CraftAndRelay()).Transactions, t => t.Hash == call.Hash);
            Assert.Equal((ReserveTransactionStatus.CalledBack, 1000M - payment.Fee - call.Fee), (StatusOf(payment.Hash), StateOf(r.Address).Balance));

            // What no longer waits cannot be called back, and a call that waits for it leaves the pool.
            var again = CallsBack(r, payment, 0.0002M);
            Assert.True(MempoolEvictionUtility.PastItsDeadline(again, Now));
            Assert.False((await TransactionValidatorService.VerifyTX(again, false, true, false, null, false, Tip + 1, Now)).Item1);
        });

        /// <summary>Below the height the payment settles by the date of the next block; from it a Recover() takes back what waits, whether it does all in its block or goes on in the next ones.</summary>
        [Theory]
        [InlineData(true, true, false)]
        [InlineData(true, true, true)]
        [InlineData(true, false, false)]
        [InlineData(true, false, true)]
        [InlineData(false, true, false)]
        [InlineData(false, false, false)]
        public async Task ARecovery_TakesBackAPaymentPastItsTime_FromTheHeight(bool rule, bool inTurns, bool settleInTurns) => await WithSignedWaits(async () =>
        {
            (Globals.BlockWriteLimitHeight, Globals.CsReportV3RulesHeight) = (inTurns ? 1 : long.MaxValue, 1);
            var r = AReserve();
            var payment = await Due(r, 900M);
            Assert.True(StateData.PathAuditRulesAtTime(Now - 3_600));
            // A vault that an earlier recovery hands over later is no payment: it goes to the recovery address, and the reserve cannot call it back.
            var handover = StateData.HandoverHash + "1";
            if (rule)
            {
                SignedWaitFrom(Tip + 1, settleInTurns);
                ReserveTransactions.GetReserveTransactionsDb()!.InsertSafe(new ReserveTransactions { Id = Guid.NewGuid(), FromAddress = r.Address, ToAddress = r.Recovery.Address, Hash = handover, Height = 1,
                    ConfirmTimestamp = Now - 3_600, TransactionType = TransactionType.SC_TX, Data = "[{\"Function\":\"Transfer()\",\"ContractUID\":\"" + new string('a', 32) + ":1\"}]", ReserveTransactionStatus = ReserveTransactionStatus.Pending });
                var call = CallsBack(r, new Transaction { Hash = handover });
                foreach (var inABlock in new[] { true, false })
                    Assert.Equal((false, "A call-back names a transaction hash in hex."), await TransactionValidatorService.VerifyTX(call, false, inABlock, false, null, false, inABlock ? Tip + 1 : null, inABlock ? Now : null));
            }
            var recovery = Recover(r);
            Assert.True(await ChainTakes(recovery));
            for (var i = 0; i < 3; i++) Assert.True(await ChainTakes());
            Assert.Equal(rule ? ReserveTransactionStatus.Recovered : ReserveTransactionStatus.Confirmed, StatusOf(payment.Hash));
            if (rule) Assert.Equal(ReserveTransactionStatus.Confirmed, StatusOf(handover));
            Assert.Equal((rule ? 1000M : 100M) - payment.Fee - recovery.Fee, StateOf(r.Recovery.Address).Balance);
            Assert.Equal(rule ? 0M : 900M, StateData.GetSpecificAccountStateTrei(payment.ToAddress)?.Balance ?? 0M);
        });
    }
}
