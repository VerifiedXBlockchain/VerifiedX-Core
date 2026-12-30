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
    /// What a reserve account's CallBack() may cost and must leave (TransactionValidatorService.CallBackCostRefusal), so that the reserve can always
    /// pay for the Recover() that brings everything back: in a block from Globals.CallBackCostHeight, in a mempool and a proposal at every height.
    /// </summary>
    public partial class ProducerBlockRoomTests
    {
        private const string CostsTooMuch = "A CallBack() pays a fee of at most 0.01 VFX.", LeavesTooLittle = "A CallBack() leaves its Reserve Account at least 0.01 VFX, for a Recover().";

        private static AccountStateTrei StateOf(string address) => StateData.GetSpecificAccountStateTrei(address)!;

        private static void Holds(Reserve r, decimal balance)
        {
            var row = StateOf(r.Address);
            row.Balance = balance;
            StateData.GetAccountStateTrei().UpdateSafe(row);
        }

        /// <summary>A transaction signed with the reserve's own key, at the fee its signer likes; the smallest when none is given.</summary>
        private static Transaction OfReserve(Reserve r, TransactionType type, string to, decimal amount, object? data = null, decimal? fee = null)
        {
            var tx = new Transaction
            {
                Timestamp = Now, FromAddress = r.Address, ToAddress = to, Amount = amount.ToNormalizeDecimal(), Nonce = 0, TransactionType = type,
                UnlockTime = type == TransactionType.TX ? TimeUtil.GetReserveTime() : 0, Data = data == null ? null : JsonConvert.SerializeObject(data),
            };
            tx.Fee = fee?.ToNormalizeDecimal() ?? FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, r.Vault.Priv, r.Vault.Pub);
            return tx;
        }

        private static Transaction CallsBack(Reserve r, Transaction payment, decimal? fee = null) =>
            OfReserve(r, TransactionType.RESERVE, "Reserve_Base", 0M, new { Function = "CallBack()", payment.Hash }, fee);

        private async Task<bool> ChainTakes(params Transaction[] transactions) =>
            await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, null, transactions)), false);

        /// <summary>Payments of the reserve that wait for their time, each in the chain.</summary>
        private async Task<List<Transaction>> OnTheirWay(Reserve r, params decimal[] amounts)
        {
            var payments = amounts.Select(a => OfReserve(r, TransactionType.TX, AKey().Address, a)).ToList();
            foreach (var some in payments.Chunk(20)) Assert.True(await ChainTakes(some));
            return payments;
        }

        private async Task WithTheRuleFrom(Func<long> height, Func<Task> act)
        {
            var prior = (Globals.CallBackCostHeight, Globals.PathAuditRulesHeight);
            try
            {
                await Start();
                (Globals.CallBackCostHeight, Globals.PathAuditRulesHeight) = (height(), 1);
                await act();
            }
            finally { (Globals.CallBackCostHeight, Globals.PathAuditRulesHeight) = prior; }
        }

        /// <summary>
        /// From the height a block's CallBack() costs at most 0.01 VFX and leaves at least as much, what it brings back included: 0.00000001 VFX here. A block below
        /// it is judged as before.
        /// </summary>
        [Theory]
        [InlineData("0.01", "0.02", null)]
        [InlineData("0.01", "0.01999999", null)]
        [InlineData("0.01", "0.01999998", LeavesTooLittle)]
        [InlineData("0.01000001", "900", CostsTooMuch)]
        [InlineData("0.99", "900", CostsTooMuch)]
        [InlineData("0.00001", "0.01000999", null)]
        [InlineData("0.00001", "0.01000998", LeavesTooLittle)]
        [InlineData("0.00001", "0.00001", LeavesTooLittle)]
        public async Task ABlocksCallBack_IsHeldToWhatItCostsAndLeaves_FromTheHeight(string fee, string balance, string? refusal) => await WithTheRuleFrom(() => long.MaxValue, async () =>
        {
            var r = AReserve();
            var payments = await OnTheirWay(r, 0.00000001M, 0.00000001M);
            var (held, costs) = (decimal.Parse(balance, System.Globalization.CultureInfo.InvariantCulture), decimal.Parse(fee, System.Globalization.CultureInfo.InvariantCulture));
            foreach (var (payment, below) in payments.Zip(new[] { true, false }))
            {
                Holds(r, held);
                var call = CallsBack(r, payment, costs);
                Globals.CallBackCostHeight = below ? Tip + 2 : Tip + 1;
                // A mempool and a proposal hold it to that on both sides of the height.
                Assert.Equal((refusal, refusal == null, refusal), (new ProposalPrecheck(Tip + 1).DeadReason(call),
                    (await TransactionValidatorService.VerifyTX(call)).Item1, refusal == null ? null : (await TransactionValidatorService.VerifyTX(call)).Item2));

                var (valid, why) = await TransactionValidatorService.VerifyTX(call, false, true, false, null, false, Tip + 1, Now);
                Assert.Equal((below || refusal == null, below ? null : refusal), (valid, valid ? null : why));
                Assert.Equal(valid, await ChainTakes(call));
                Assert.Equal(valid ? held - costs + payment.Amount : held, StateOf(r.Address).Balance);
            }
        });

        /// <summary>
        /// Someone else has the reserve's key: they send all it may spend and then empty it with call-backs of small payments of their own, in blocks they choose. The
        /// owner's Recover() can still be paid for, and brings everything back. Without the rule one such call left nothing to pay with.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WhoeverHasTheReservesKey_CannotLeaveItTooLittleForARecover(bool rule) => await WithTheRuleFrom(() => rule ? Tip + 1 : long.MaxValue, async () =>
        {
            var r = AReserve();
            var small = await OnTheirWay(r, Enumerable.Repeat(0.0000005M, 60).ToArray());
            var stolen = (await OnTheirWay(r, decimal.Round(StateOf(r.Address).Balance - 0.5001M, 6)))[0];
            Assert.InRange(StateOf(r.Address).Balance, 0.5M, 0.51M);

            Assert.False(await ChainTakes(small.Take(2).Select(p => CallsBack(r, p, 0.01M)).ToArray()));  // two in one block leave the 0.5 VFX between them
            var calls = 0;
            foreach (var payment in small)
            {
                var left = StateOf(r.Address).Balance;
                if (await ChainTakes(CallsBack(r, payment, rule ? 0.01M : left))) calls++;       // the dearest there is
                else break;
            }
            Assert.Equal(rule ? 49 : small.Count, calls);                                             // without it each one takes what the one before gave back
            Assert.Equal(rule, StateOf(r.Address).Balance >= 0.01M);

            var recovery = Recover(r);
            Assert.Equal((rule, rule ? 1_000 : 0), (await ChainTakes(recovery), (int)Math.Ceiling(StateData.GetSpecificAccountStateTrei(r.Recovery.Address)?.Balance ?? 0M)));
            Assert.Equal(rule ? ReserveTransactionStatus.Recovered : ReserveTransactionStatus.Pending, ReserveTransactions.GetTransactions(stolen.Hash).ReserveTransactionStatus);
        });

        /// <summary>
        /// Peers, the raw route and a proposal take no CallBack() that costs too much or leaves too little, though a block below the height may have it. A wallet's own, at
        /// the smallest fee, goes through; one that waits while its reserve is emptied is dropped.
        /// </summary>
        [Fact]
        public async Task PoolsRoutesAndProposals_TakeNoSuchCallBack_AtAnyHeight() => await WithTheRuleFrom(() => long.MaxValue, async () =>
        {
            async Task<string> Raw(Transaction tx)
            {
                var body = JObject.Parse(JsonConvert.SerializeObject(tx));
                body["Data"] = JToken.Parse(tx.Data!);
                Assert.Contains("Transaction was not verified.", await new TXV1Controller().SendRawTransaction(body));
                return await new TXV1Controller().VerifyRawTransaction(body);                    // the one that says why
            }
            var r = AReserve();
            var payments = await OnTheirWay(r, 0.0000001M, 6M, 0.0000001M);

            var dear = CallsBack(r, payments[0], 0.0101M);
            Assert.False(await PeerTakes(dear));
            Assert.Contains(CostsTooMuch, await Raw(dear));
            Assert.True((await TransactionValidatorService.VerifyTX(dear, false, true, false, null, false, Tip + 1, Now)).Item1);
            Holds(r, 0.0100001M);
            var last = CallsBack(r, payments[0]);
            Assert.False(await PeerTakes(last));
            Assert.Contains(LeavesTooLittle, await Raw(last));
            Assert.Equal(0, TransactionData.GetPool().Count());

            Holds(r, 900M);
            var own = CallsBack(r, payments[1]);
            Assert.True(own.Fee < 0.0001M);
            Assert.True(await PeerTakes(own));
            Assert.Contains((await CraftAndRelay()).Transactions, t => t.Hash == own.Hash);

            var waits = CallsBack(r, payments[2]);
            Assert.True(await PeerTakes(waits));
            Holds(r, 0.0100001M);
            Assert.DoesNotContain((await CraftAndRelay()).Transactions, t => t.Hash == waits.Hash);
            Assert.Equal(0, TransactionData.GetPool().Count(x => x.Hash == waits.Hash));
        });

        /// <summary>
        /// The owner of a reserve that someone else emptied down to what call-backs must leave takes the large payment back, with no need of the recovery account: pools, a
        /// proposal and a block take the CallBack(), though it could not be paid for and leave as much without what it brings back.
        /// </summary>
        [Fact]
        public async Task TheOwner_TakesALargePaymentBack_HoweverLittleTheReserveHasLeft() => await WithTheRuleFrom(() => Tip + 1, async () =>
        {
            var r = AReserve();
            var stolen = (await OnTheirWay(r, 999.4M))[0];
            Holds(r, 0.0100001M);
            var own = CallsBack(r, stolen);
            Assert.Null(new ProposalPrecheck(Tip + 1).DeadReason(own));
            Assert.True(await PeerTakes(own));
            Assert.Contains((await CraftAndRelay()).Transactions, t => t.Hash == own.Hash);
            Assert.Equal(0.0100001M - own.Fee + 999.4M, StateOf(r.Address).Balance);
            Assert.Equal(ReserveTransactionStatus.CalledBack, ReserveTransactions.GetTransactions(stolen.Hash).ReserveTransactionStatus);
        });

        /// <summary>A CallBack() of what brings no VFX back (a contract's transfer), or that names no payment, has to leave the reserve enough by itself.</summary>
        [Theory]
        [InlineData(TransactionType.TX, true)]
        [InlineData(TransactionType.NFT_TX, false)]
        [InlineData(TransactionType.VBTC_V2_TRANSFER, false)]
        [InlineData(null, false)]
        public async Task ACallBackThatBringsNoVfxBack_LeavesEnoughByItself(TransactionType? type, bool taken) => await WithTheRuleFrom(() => Tip + 1, async () =>
        {
            var r = AReserve();
            var payment = (await OnTheirWay(r, 5M))[0];
            var row = ReserveTransactions.GetTransactions(payment.Hash)!;
            row.TransactionType = type ?? TransactionType.TX;
            ReserveTransactions.GetReserveTransactionsDb()!.UpdateSafe(row);
            foreach (var hash in type == null ? new[] { "", null } : new[] { payment.Hash })
                foreach (var (balance, enough) in new[] { (0.0100001M, taken), (0.0101M, true) })
                {
                    Holds(r, balance);
                    var call = OfReserve(r, TransactionType.RESERVE, "Reserve_Base", 0M, new { Function = "CallBack()", Hash = hash });
                    var why = enough ? null : LeavesTooLittle;
                    var pool = await TransactionValidatorService.VerifyTX(call);
                    var block = await TransactionValidatorService.VerifyTX(call, false, true, false, null, false, Tip + 1, Now);
                    Assert.Equal((why, enough, why, enough, why), (new ProposalPrecheck(Tip + 1).DeadReason(call), pool.Item1, pool.Item1 ? null : pool.Item2, block.Item1, block.Item1 ? null : block.Item2));
                }
        });

        /// <summary>What a CallBack() must leave pays for the largest Recover() a mempool takes, several times over.</summary>
        [Fact]
        public void WhatACallBackLeaves_PaysForTheLargestRecover()
        {
            var largest = SameBlockDebitGuard.MostRecoverChars + 2 * RecoveryTokens.MaxNames * (RecoveryTokens.MaxIdLength + 4) + 2_000;
            Assert.True(10 * FeeCalcService.CalculateFeeForBytes(largest) < TransactionValidatorService.CallBackRest);
        }
    }
}
