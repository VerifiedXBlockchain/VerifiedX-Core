using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Moq;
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
using VerifiedXCore.P2P;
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
        /// A transfer of vBTC or tokens its sender no longer holds is not mined, so its fee is not taken either: added to a payment
        /// in VFX, it kept out one that fits. While it is covered its fee counts.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheFeeOfAWaitingTransferItsSenderNoLongerCovers_DoesNotKeepItsPaymentsOut(bool vbtc)
        {
            var transfer = vbtc ? SendVbtc(0.6M, 0) : SendTokens(60M, 0);
            transfer.Fee = 20.5M;
            transfer.Build();
            transfer.Signature = SignatureService.CreateSignature(transfer.Hash, _sender.Key, _sender.Pub);
            await Waits(transfer);
            var payment = Pay(110M, 1);         // of 120
            await IsRefusedHereAndByAPeer(payment);

            var accounts = StateData.GetAccountStateTrei();
            var account = accounts.FindOne(x => x.Key == _sender.Address);
            account.TokenAccounts!.Single().Balance = 50M;
            accounts.UpdateSafe(account);
            SaveVault(Vault, VbtcTestContracts.VbtcV2ContractData, 0.5M);

            await IsSentAndAPeerTakesIt(payment);
            await IsRefusedHereAndByAPeer(Pay(15M, 2)); // the payment counts
            Assert.False(await TransactionData.DoubleSpendReplayCheck(payment, skipDebitGuard: true)); // a producer deleted it
            Assert.Equal(payment.Hash, Assert.Single(await TransactionData.ProcessTxPool()).Hash);
        }

        /// <summary>A vault whose record this node can not read: its transfer still counts, and a payment that does not fit beside it is not answered as sent.</summary>
        [Fact]
        public async Task APaymentThatDoesNotFit_IsRefused_WhenWhatAWaitingTransferDrawsOnCanNotBeRead()
        {
            await Waits(SendVbtc(0.1M, 0));
            await Waits(Pay(60M, 1));
            var records = DbContext.DB_SmartContractStateTrei.GetCollection(DbContext.RSRV_SCSTATE_TREI);
            var record = records.FindOne(LiteDB.Query.EQ(nameof(SmartContractStateTrei.SmartContractUID), Vault));
            record[nameof(SmartContractStateTrei.Nonce)] = "no number";
            records.Update(record);
            Assert.ThrowsAny<Exception>(() => SmartContractStateTrei.GetSmartContractState(Vault));

            await IsRefusedHereAndByAPeer(Pay(70M, 2));
            await Assert.ThrowsAnyAsync<Exception>(() => TransactionData.DoubleSpendReplayCheck(Pay(70M, 2), skipDebitGuard: true)); // a producer gets no verdict
        }

        /// <summary>A producer asks it of every transaction in its pool: what their sender holds is read once for all of them, however many overspend.</summary>
        [Fact]
        public async Task WhatASenderHolds_IsReadOnce_ForAllItsTransactionsAskedAtOneTime()
        {
            await Waits(SendVbtc(0.1M, 0));
            await Waits(SendTokens(10M, 1));
            var reads = new List<SameBlockDebitGuard.DebitKey>();
            var held = new SameBlockDebitGuard.State(key => { reads.Add(key); return SameBlockDebitGuard.PolicyBalance(key); });

            for (var i = 2; i < 6; i++) Assert.True(await TransactionData.DoubleSpendReplayCheck(Pay(120M, i), skipDebitGuard: true, held: held)); // with a fee more than it holds

            Assert.Equal(3, reads.Count); // its VFX, its vBTC on the vault, its tokens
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
            Assert.True(TransactionData.DoubleSpendReplayCheck(Row(5M, 6), skipDebitGuard: true).Result); // a producer reads it so too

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

        // ── A second call of an NFT its sender already moves ───────────────────────────────────────

        [Theory]
        [InlineData("Transfer()", TransactionType.NFT_TX, "Transfer()", TransactionType.NFT_TX)]
        [InlineData("Transfer()", TransactionType.NFT_TX, "Burn()", TransactionType.NFT_BURN)]
        [InlineData("Burn()", TransactionType.NFT_BURN, "Transfer()", TransactionType.NFT_TX)]
        public async Task SendRawTransaction_ASecondMoveOfAnNftWhoseFirstWaits_AnswersNotBroadcast_AsPeersRefuseIt(string first, TransactionType firstType, string second, TransactionType secondType)
        {
            var waiting = CallNft(first, firstType, 0);
            await Waits(waiting);

            var message = await IsRefusedHereAndByAPeer(CallNft(second, secondType, 1));

            Assert.Contains(waiting.Hash, message);
            Assert.DoesNotContain("again", message); // once the first is mined the sender no longer has it
            Assert.Equal(waiting.Hash, Assert.Single(await TransactionData.ProcessTxPool()).Hash); // proposed: beside a second one neither was
        }

        private Transaction Offer(string contract) => Signed(TransactionType.NFT_SALE, 0M, 1, new { Function = "M_Sale_Start()", ContractUID = contract, NextOwner = _other.Address, SoldFor = 1M });

        /// <summary>
        /// Which calls of one contract follow another of its sender's that waits. The two that are mined one after the other, a
        /// Transfer() after an Update(), stay possible; what can not follow is refused, whatever the case its contract is written in.
        /// </summary>
        [Fact]
        public async Task ACallOfAContract_IsRefusedBesideAWaitingOneItCanNotFollow_AndNoOther()
        {
            async Task<bool> Follows(Transaction waiting, Transaction next)
            {
                TransactionData.GetPool().DeleteAll();
                TransactionData.GetPool().InsertSafe(waiting);
                var refused = await TransactionData.DoubleSpendReplayCheck(next);
                Assert.Equal(refused, TransactionData.PendingOverspendReason(next) != null);
                Assert.False(await TransactionData.DoubleSpendReplayCheck(next, skipDebitGuard: true)); // a producer has its own rule for the pair, which deletes neither
                return !refused;
            }
            Transaction Call(string function, long nonce, string contract = Nft) => Signed(TransactionType.NFT_TX, 0M, nonce, new[] { new { Function = function, ContractUID = contract } });
            const string other = "8f7f7f7f7f7f7f7f7f7f7f7f7f7f7f7f:1790500004";

            Assert.False(await Follows(Call("Transfer()", 0), Call("Update()", 1)));
            Assert.False(await Follows(Call("Transfer()", 0), Call("Transfer()", 1, Nft.ToUpperInvariant())));
            Assert.False(await Follows(Call("Transfer()", 0), Offer(Nft)));
            Assert.False(await Follows(Offer(Nft), Call("Transfer()", 2)));

            Assert.True(await Follows(Call("Update()", 0), Call("Transfer()", 1)));
            Assert.True(await Follows(Call("Update()", 0), Call("Update()", 1)));
            Assert.False(await Follows(Offer(Nft), Call("Update()", 2)));
            Assert.True(await Follows(Offer(Nft), Call("Update()", 2, other)));
            Assert.True(await Follows(Call("Transfer()", 0), Call("Transfer()", 1, other)));
            Assert.True(await Follows(Call("Transfer()", 0), Signed(TransactionType.NFT_SALE, 0M, 1, new { Function = "Sale_Cancel()", ContractUID = Nft })));
            Assert.True(await Follows(Call("Transfer()", 0), Pay(1M, 1)));

            // One whose fee can no longer be paid holds nothing back.
            var unpaid = Call("Transfer()", 0);
            var fee = unpaid.Fee;
            BalanceIsNow(fee / 2);
            var cheaper = Call("Burn()", 1);
            cheaper.Fee = fee / 4;
            Assert.True(await Follows(unpaid, cheaper));
        }

        /// <summary>A producer dropped a waiting offer of an NFT for an Update() of it that came later, though both had been answered as sent.</summary>
        [Fact]
        public async Task SendRawTransaction_AnUpdateOfAnNftWhoseOfferWaits_AnswersNotBroadcast_AndTheOfferIsProposed()
        {
            var offer = Signed(TransactionType.NFT_SALE, 0M, 0, new
            {
                Function = "M_Sale_Start()", ContractUID = Nft, NextOwner = _other.Address, SoldFor = 1M, KeySign = Guid.NewGuid().ToString("N"), Locators = "l", MD5List = "m",
            });
            await Waits(offer);

            await IsRefusedHereAndByAPeer(CallNft("Update()", TransactionType.NFT_TX, 1));

            Assert.Equal(offer.Hash, Assert.Single(await TransactionData.ProcessTxPool()).Hash);
        }

        /// <summary>A token owner's waiting call names a ticker that is no text: no reason to refuse its token transfer.</summary>
        [Fact]
        public async Task SendRawTransaction_ATokenTransferBesideAWaitingTokenCallWhoseTickerIsNoText_IsSentAndAPeerTakesIt()
        {
            var token = SmartContractStateTrei.GetSmartContractState(Token)!;
            token.TokenDetails!.ContractOwner = _sender.Address;
            SmartContractStateTrei.UpdateSmartContract(token);
            var pause = Signed(TransactionType.NFT_TX, 0M, 0, new { Function = "TokenPause()", ContractUID = Token, FromAddress = _sender.Address, Pause = true, TokenTicker = new { a = 1 } }, "Token_Base");
            await Waits(pause);

            var send = SendToken(1);
            await IsSentAndAPeerTakesIt(send);

            await TransactionData.ProcessTxPool();
            Assert.Contains(send.Hash, Pooled()); // the producer deleted it
        }

        // ── Submitted at the same moment ───────────────────────────────────────────────────────────

        /// <summary>Holds each of the first <paramref name="together"/> submissions, once judged, until all of them are.</summary>
        private static async Task<T[]> AtOnce<T>(int together, params Func<Task<T>>[] submissions)
        {
            using var judged = new Barrier(together);
            var arrived = 0;
            TransactionData.BeforeSubmittedAdmittedForTests = () => { if (Interlocked.Increment(ref arrived) <= together) judged.SignalAndWait(TimeSpan.FromSeconds(20)); };
            try { return await Task.WhenAll(submissions.Select(s => Task.Run(s))); }
            finally { TransactionData.BeforeSubmittedAdmittedForTests = null; }
        }

        [Fact]
        public async Task TwoPaymentsSubmittedAtOnceThatDoNotFitTogether_OneIsAnsweredAsSent()
        {
            BalanceIsNow(100M);
            var (first, second) = (Pay(60M, 0), Pay(60M, 1));

            var answers = await AtOnce(2, () => Submit(first), () => Submit(second));

            var sent = Assert.Single(answers, a => (string?)a["Result"] == "Success");
            var refused = Assert.Single(answers, a => (string?)a["Result"] == "Fail");
            Assert.StartsWith("Not broadcast: together with", (string?)refused["Message"]);
            Assert.Equal((string?)sent["Hash"], Assert.Single(Pooled()));
        }

        /// <summary>The same of what peers send, each judged and then held until both are.</summary>
        private static async Task<bool[]> ArriveAtOnce(params Transaction[] txs)
        {
            using var judged = new Barrier(txs.Length);
            var arrived = 0;
            TransactionData.BeforeReceivedAdmittedForTests = () => { if (Interlocked.Increment(ref arrived) <= txs.Length) judged.SignalAndWait(TimeSpan.FromSeconds(20)); };
            try { return await Task.WhenAll(txs.Select(tx => Task.Run(() => ArrivesFromAPeer(tx)))); }
            finally { TransactionData.BeforeReceivedAdmittedForTests = null; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TwoOfOneSenderArrivingFromPeersAtOnceThatNoBlockTakesTogether_OneWaits(bool ofOneNft)
        {
            BalanceIsNow(100M);
            var two = ofOneNft
                ? new[] { CallNft("Transfer()", TransactionType.NFT_TX, 0), CallNft("Burn()", TransactionType.NFT_BURN, 1) }
                : new[] { Pay(60M, 0), Pay(60M, 1) };

            var taken = await ArriveAtOnce(two);

            Assert.Single(taken, x => x);
            Assert.Equal(two[Array.IndexOf(taken, true)].Hash, Assert.Single(Pooled()));
        }

        [Fact]
        public async Task PaymentsOfOneSenderArrivingFromPeersAtOnceThatFit_AllWait()
        {
            var payments = Enumerable.Range(0, 3).Select(i => Pay(10M + i / 10M, i)).ToArray();

            Assert.All(await ArriveAtOnce(payments), Assert.True);
            Assert.Equal(payments.Length, Pooled().Length);
        }

        /// <summary>More at once than a judgement would be repeated for if each repeat were counted against it, by as many peers as a validator has.</summary>
        [Fact]
        public async Task ManyPaymentsOfOneSenderArrivingFromPeersAtOnceThatFit_AllWait()
        {
            var payments = Enumerable.Range(0, 24).Select(i => Pay(1M + i / 10M, i)).ToArray();

            Assert.All(await ArriveAtOnce(payments), Assert.True);
            Assert.Equal(payments.Length, Pooled().Length);
        }

        /// <summary>
        /// Two peers bring one transaction, and another of its sender's comes in after the first copy: the second copy is the one that
        /// waits already. Judged again, or compared with what waits only then, it was refused beside the other one, and the hub deleted
        /// the copy that waited.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task ASecondCopyArrivingWhileItsSendersNextComesIn_LeavesTheFirstWaiting(bool atTheValidatorHub, bool beforeItIsCompared)
        {
            var update = CallNft("Update()", TransactionType.NFT_TX, 0);
            var next = CallNft("Transfer()", TransactionType.NFT_TX, 1);
            void BothComeIn()
            {
                (TransactionData.BeforeReceivedComparedForTests, TransactionData.BeforeReceivedAdmittedForTests) = (null, null);
                foreach (var tx in new[] { update, next }) Assert.True(ArrivesFromAPeer(tx, atTheValidatorHub).GetAwaiter().GetResult());
            }
            if (beforeItIsCompared) TransactionData.BeforeReceivedComparedForTests = BothComeIn;
            else TransactionData.BeforeReceivedAdmittedForTests = BothComeIn;
            try { Assert.True(await ArrivesFromAPeer(update, atTheValidatorHub)); }
            finally { (TransactionData.BeforeReceivedComparedForTests, TransactionData.BeforeReceivedAdmittedForTests) = (null, null); }

            Assert.Equal(new[] { update.Hash, next.Hash }.OrderBy(h => h, StringComparer.Ordinal), Pooled());
        }

        /// <summary>One that got into a block while its second copy was compared with what waits is not taken for a waiting one: it goes out of the pool, as before.</summary>
        [Fact]
        public async Task ASecondCopyOfOneMinedMeanwhile_IsRefused_AndTheFirstLeavesThePool()
        {
            var update = CallNft("Update()", TransactionType.NFT_TX, 0);
            TransactionData.BeforeReceivedComparedForTests = () =>
            {
                TransactionData.BeforeReceivedComparedForTests = null;
                Assert.True(ArrivesFromAPeer(update).GetAwaiter().GetResult());
                Globals.MemBlocks[update.Hash] = Globals.LastBlock.Height;
            };
            try { Assert.False(await ArrivesFromAPeer(update)); }
            finally
            {
                TransactionData.BeforeReceivedComparedForTests = null;
                Globals.MemBlocks.TryRemove(update.Hash, out _);
            }
            Assert.Empty(Pooled());
        }

        /// <summary>One this node sends itself, put in the pool while a peer's is judged, is judged beside too.</summary>
        [Fact]
        public async Task APaymentArrivingFromAPeer_WhileThisNodeSendsAnotherOfItsSender_IsJudgedBesideIt()
        {
            BalanceIsNow(100M);
            var own = Pay(60M, 0);
            TransactionData.BeforeReceivedAdmittedForTests = () =>
            {
                TransactionData.BeforeReceivedAdmittedForTests = null;
                Assert.True(TransactionData.AddToPool(own).GetAwaiter().GetResult());
            };
            try { Assert.False(await ArrivesFromAPeer(Pay(60M, 1))); }
            finally { TransactionData.BeforeReceivedAdmittedForTests = null; }
            Assert.Equal(own.Hash, Assert.Single(Pooled()));
        }

        [Fact]
        public async Task ManyPaymentsSubmittedAtOnceThatFit_AreAllSent()
        {
            var payments = Enumerable.Range(0, 8).Select(i => Pay(10M + i / 10M, i)).ToArray();

            var answers = await AtOnce(payments.Length, payments.Select(p => (Func<Task<JObject>>)(() => Submit(p))).ToArray());

            Assert.All(answers, a => Assert.True((string?)a["Result"] == "Success", a.ToString(Formatting.None)));
            Assert.Equal(payments.Length, Pooled().Length);
        }

        private async Task<RawVBTCTxSubmission> BuiltVbtc(VBTCController api, decimal amount)
        {
            var built = JObject.Parse(await api.GetRawTransferVBTCData(new VBTCTransferPayload { FromAddress = _sender.Address, ToAddress = _other.Address, SmartContractUID = Vault, Amount = amount }));
            Assert.True((bool?)built["Success"] == true, built.ToString(Formatting.None));
            var hash = (string)built["Hash"]!;
            return new RawVBTCTxSubmission { Hash = hash, Signature = SignatureService.CreateSignature(hash, _sender.Key, _sender.Pub), PublicKey = _sender.Pub };
        }

        [Fact]
        public async Task TwoVbtcTransfersSubmittedAtOnceThatDoNotFitTogether_OneIsAnsweredAsSent_AndTheOthersBuildIsKept()
        {
            var api = new VBTCController();
            var (first, second) = (await BuiltVbtc(api, 0.7M), await BuiltVbtc(api, 0.8M)); // of 1.2

            var answers = await AtOnce(2, async () => JObject.Parse(await api.SendRawTransferVBTCTx(first)), async () => JObject.Parse(await api.SendRawTransferVBTCTx(second)));

            var sent = Assert.Single(answers, a => (bool)a["Success"]!);
            Assert.StartsWith("Not broadcast: together with", (string?)Assert.Single(answers, a => !(bool)a["Success"]!)["Message"]);
            Assert.Equal((string?)sent["Hash"], Assert.Single(Pooled()));
            var refused = (string?)sent["Hash"] == first.Hash ? second : first;
            Assert.Null(TransactionData.GetTxByHash(refused.Hash));    // nothing of it is in the wallet

            // Once the other is gone, the same build is sent.
            TransactionData.GetPool().DeleteAll();
            var again = JObject.Parse(await api.SendRawTransferVBTCTx(refused));
            Assert.True((bool)again["Success"]!, again.ToString(Formatting.None));
        }

        /// <summary>A reserve account with 10 VFX and 1 vBTC, and its transfer of 0.5 built by the raw route and signed.</summary>
        private async Task<(string Address, RawVBTCTxSubmission Build)> BuiltVbtcOfAReserve(VBTCController api)
        {
            var (key, pub, _) = NewKey();
            while (!ReserveAccount.GetHumanAddress(pub).StartsWith("xRBX")) (key, pub, _) = NewKey();
            var reserve = ReserveAccount.GetHumanAddress(pub);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, Balance = 10M, Nonce = 0 });
            var vault = SmartContractStateTrei.GetSmartContractState(Vault)!;
            vault.SCStateTreiTokenizationTXes!.Add(new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = reserve, Amount = 1M });
            SmartContractStateTrei.UpdateSmartContract(vault);
            var built = JObject.Parse(await api.GetRawTransferVBTCData(new VBTCTransferPayload { FromAddress = reserve, ToAddress = _other.Address, SmartContractUID = Vault, Amount = 0.5M }));
            Assert.True((bool?)built["Success"] == true, built.ToString(Formatting.None));
            var hash = (string)built["Hash"]!;
            return (reserve, new RawVBTCTxSubmission { Hash = hash, Signature = SignatureService.CreateSignature(hash, key, pub), PublicKey = pub });
        }

        /// <summary>Runs <paramref name="submit"/> and waits until this node has sent the transaction <paramref name="hash"/> to those connected to it.</summary>
        private static async Task<JObject> IsSentOut(string hash, Func<Task<string>> submit)
        {
            var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var all = new Mock<IClientProxy>();
            all.Setup(x => x.SendCoreAsync("GetMessage", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                .Callback((string _, object?[] args, CancellationToken _) => { if (args.OfType<Transaction>().Any(x => x.Hash == hash)) sent.TrySetResult(); })
                .Returns(Task.CompletedTask);
            var hub = new Mock<IHubContext<P2PAdjServer>>();
            hub.Setup(x => x.Clients.All).Returns(all.Object);
            var prior = ClientCallService.HubContext;
            ClientCallService.HubContext = hub.Object;
            try
            {
                var answer = JObject.Parse(await submit());
                await Task.WhenAny(sent.Task, Task.Delay(TimeSpan.FromSeconds(5)));
                Assert.True(sent.Task.IsCompleted, $"not sent out: {answer.ToString(Formatting.None)}");
                return answer;
            }
            finally { ClientCallService.HubContext = prior; }
        }

        /// <summary>The raw transfer of a reserve account: one this node holds pays the fee from its balance in the wallet, once; one held elsewhere has none here.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARawTransferOfAReserve_IsSent_AndTakesItsFeeFromTheBalanceOfOneHeldHere(bool heldHere)
        {
            var api = new VBTCController();
            var (reserve, build) = await BuiltVbtcOfAReserve(api);
            await ReserveAccount.SaveReserveAccount(new ReserveAccount { Address = heldHere ? reserve : "xRBXanotherReserveOfThisWallet000000", PublicKey = build.PublicKey, AvailableBalance = 10M });

            var answer = await IsSentOut(build.Hash, () => api.SendRawTransferVBTCTx(build));

            Assert.True((bool)answer["Success"]!, answer.ToString(Formatting.None));
            Assert.Equal(build.Hash, Assert.Single(Pooled()));
            Assert.Equal(build.Hash, TransactionData.GetTxByHash(build.Hash)?.Hash);
            var fee = TransactionData.GetPool().FindOne(x => x.Hash == build.Hash).Fee;
            Assert.True(fee > 0M);
            var account = Assert.Single(ReserveAccount.GetReserveAccounts()!);
            Assert.Equal((heldHere ? 10M - fee : 10M, 0M), (account.AvailableBalance, account.LockedBalance));
        }

        [Fact]
        public async Task OneBuildSubmittedTwiceAtOnce_IsSentOnce()
        {
            var api = new VBTCController();
            var build = await BuiltVbtc(api, 0.7M);

            var answers = await AtOnce(2, async () => JObject.Parse(await api.SendRawTransferVBTCTx(build)), async () => JObject.Parse(await api.SendRawTransferVBTCTx(build)));

            Assert.Single(answers, a => (bool)a["Success"]!);
            Assert.Contains("already submitted", (string?)Assert.Single(answers, a => !(bool)a["Success"]!)["Message"]);
            Assert.Equal(build.Hash, Assert.Single(Pooled()));
        }

        /// <summary>A vBTC route answered "broadcast" also when this node's own mempool did not take the transaction, and used up the build.</summary>
        [Fact]
        public async Task SendRawTransferVBTCTx_WhenTheMempoolDoesNotTakeIt_SaysSo_AndKeepsTheBuild()
        {
            var api = new VBTCController();
            var build = await BuiltVbtc(api, 0.1M);
            var pool = TransactionData.GetPool();
            for (var i = 0; i < MempoolEvictionUtility.MaxPendingVbtcTransfersPerSender; i++) pool.InsertSafe(SendVbtc(0.0001M, i));

            var refused = JObject.Parse(await api.SendRawTransferVBTCTx(build));

            Assert.False((bool)refused["Success"]!);
            Assert.Contains("vBTC transfers waiting to be mined", (string?)refused["Message"]);
            Assert.DoesNotContain(build.Hash, Pooled());
            Assert.Null(TransactionData.GetTxByHash(build.Hash));
            pool.DeleteAll();
            var sent = JObject.Parse(await api.SendRawTransferVBTCTx(build));
            Assert.True((bool)sent["Success"]!, sent.ToString(Formatting.None));
            Assert.Equal(build.Hash, Assert.Single(Pooled()));
        }

        [Fact]
        public async Task TwoShieldsSubmittedAtOnceThatDoNotFitTogether_OneIsAnsweredAsSent()
        {
            Globals.PrivateTxProofRulesHeight = 999_999_999_999; // a shield without a proof: this is about its sender's VFX
            var to = ShieldedHdDerivation.DeriveShieldedKeyMaterial(string.Concat(Enumerable.Repeat("01", 64)), ShieldedAddressConstants.DefaultBip44CoinType, 21);
            RawPrivateTxSubmission Built(decimal amount)
            {
                var build = PrivateRawTxService.BuildShield(_sender.Address, to.ZfxAddress, amount, null, null, DbContext.DB_Privacy, Globals.LastBlock.Height + 1);
                Assert.True(build.Success, build.Message);
                return new RawPrivateTxSubmission { Hash = build.Hash!, Signature = SignatureService.CreateSignature(build.Hash!, _sender.Key, _sender.Pub) };
            }
            var (first, second) = (Built(70M), Built(80M)); // of 120
            var api = new PrivacyV1Controller();
            // A wrong signature for a build does not replace the right one another submission of it brings.
            Assert.True(PrivateRawTxService.TryGetPending(first.Hash, out var one) && PrivateRawTxService.TryGetPending(first.Hash, out var two) && !ReferenceEquals(one, two));

            var answers = await AtOnce(2, async () => JObject.Parse(await api.SendRawPrivateTx(first)), async () => JObject.Parse(await api.SendRawPrivateTx(second)));

            Assert.Single(answers, a => (bool)a["Success"]!);
            Assert.StartsWith("Not broadcast: together with", (string?)Assert.Single(answers, a => !(bool)a["Success"]!)["Message"]);
            Assert.Single(Pooled());
        }

        /// <summary>
        /// What a transfer draws on can not be read as it is judged beside its sender's waiting ones: that is no word on the transfer.
        /// It is neither sent nor answered as sent, and the same one is taken once the node reads again.
        /// </summary>
        [Fact]
        public async Task ATransferThisNodeCanNotJudgeNow_IsAnsweredNotBroadcast_AndSentWhenSubmittedAgain()
        {
            await Waits(SendVbtc(0.7M, 0));
            var over = SendVbtc(0.7M, 1);
            var state = DbContext.DB_SmartContractStateTrei;
            (string? Refused, bool Added) answer;
            try
            {
                answer = await TransactionData.AdmitSubmitted(over, () =>
                {
                    DbContext.DB_SmartContractStateTrei = null!;
                    return Task.FromResult<string?>(null);
                });
            }
            finally { DbContext.DB_SmartContractStateTrei = state; }

            Assert.StartsWith("Not broadcast: this node could not check it", answer.Refused);
            Assert.False(answer.Added);
            Assert.DoesNotContain(over.Hash, Pooled());
            await IsRefusedHereAndByAPeer(over);
            await IsSentAndAPeerTakesIt(SendVbtc(0.4M, 1));
        }

        /// <summary>A transaction submitted again while it waits is answered as sent, as before, whatever came to wait after it.</summary>
        [Fact]
        public async Task ATransactionSubmittedAgainWhileItWaits_IsAnsweredAsSent()
        {
            var first = Pay(60M, 0);
            await Waits(first);
            await Waits(Pay(50M, 1));
            BalanceIsNow(100M);
            await Waits(first);
            Assert.Equal(2, Pooled().Length);

            // Signed anew, as a signer that draws a new nonce for each signature does.
            var signature = first.Signature;
            first.Signature = Resigned(first.Hash, first.Signature);
            await Waits(first);
            Assert.Equal(2, Pooled().Length);
            Assert.Equal(signature, TransactionData.GetPool().FindOne(x => x.Hash == first.Hash).Signature);

            // It still waits, and goes out once a deposit covers it: not answered as failed though its sender now holds less.
            BalanceIsNow(40M);
            await Waits(first);
            Assert.Equal(2, Pooled().Length);
        }

        /// <summary>The same when it comes in from a peer, or is mined, while it is judged here, whatever then refuses it.</summary>
        [Fact]
        public async Task ATransactionThatIsSentWhileItIsJudged_IsAnsweredAsSent()
        {
            var tx = Pay(60M, 0);
            var answer = await TransactionData.AdmitSubmitted(tx, () =>
            {
                TransactionData.GetPool().InsertSafe(tx);
                BalanceIsNow(10M);
                return Task.FromResult<string?>(null);
            });
            Assert.Equal((null, false), answer);

            // Mined under rules that read its amount otherwise than the next block does.
            var prior = Globals.CanonicalInputHeight;
            var old = Signed(TransactionType.VBTC_V2_TRANSFER, 0M, 1, new { Function = "TransferVBTCV2()" });
            old.Amount = 0M;
            old.Build();
            old.Amount = 0.0M;
            Globals.CanonicalInputHeight = Globals.LastBlock.Height;
            Globals.MemBlocks[old.Hash] = Globals.LastBlock.Height - 1;
            try { Assert.Equal((null, false), await TransactionData.AdmitSubmitted(old, () => Task.FromResult<string?>("refused"))); }
            finally
            {
                Globals.CanonicalInputHeight = prior;
                Globals.MemBlocks.TryRemove(old.Hash, out _);
            }
        }

        private string Resigned(string hash, string before)
        {
            var again = VerifiedXCore.EllipticCurve.Ecdsa.sign(hash, _sender.Key).toBase64() + "." + before.Split('.')[1];
            Assert.NotEqual(before, again);
            return again;
        }

        /// <summary>
        /// A caller whose first submission timed out submits again: told that it failed, or that there is no build, it would
        /// build and send a second payment.
        /// </summary>
        [Fact]
        public async Task ATransactionSubmittedAgainAfterItIsMined_IsNotAnsweredAsFailed()
        {
            var api = new VBTCController();
            var (payment, build) = (Pay(60M, 0), await BuiltVbtc(api, 0.7M));
            await Waits(payment);
            Assert.True((bool)JObject.Parse(await api.SendRawTransferVBTCTx(build))["Success"]!);

            async Task AlreadySubmitted() => Assert.Equal($"Transaction {build.Hash} was already submitted.", (string?)JObject.Parse(await api.SendRawTransferVBTCTx(build))["Message"]);
            await AlreadySubmitted();
            foreach (var hash in new[] { payment.Hash, build.Hash }) Globals.MemBlocks[hash] = Globals.LastBlock.Height;
            try
            {
                TransactionData.GetPool().DeleteAll();
                await Mined(payment); // it leaves less than it takes: judged again, it would be refused for its sender's balance
                Assert.InRange(Holds(), 0M, 60M);
                var again = await Submit(payment);
                Assert.Equal(("Success", payment.Hash), ((string?)again["Result"], (string?)again["Hash"]));
                await AlreadySubmitted();
                Assert.Empty(Pooled());

                // Another transaction that names a mined one's hash was never sent.
                var forged = Pay(1M, 5);
                forged.Hash = payment.Hash;
                Assert.Equal("Fail", (string?)(await Submit(forged))["Result"]);
                var unshield = new Transaction
                {
                    Hash = payment.Hash, FromAddress = PrivacyConstants.ShieldedPoolAddress, ToAddress = _other.Address, Amount = 500M, Fee = 0.1M, Data = "{}",
                    TransactionType = TransactionType.VFX_UNSHIELD, Timestamp = TimeUtil.GetTime(), Signature = "x",
                };
                Assert.Equal("Fail", (string?)(await Submit(unshield))["Result"]);
            }
            finally { foreach (var hash in new[] { payment.Hash, build.Hash }) Globals.MemBlocks.TryRemove(hash, out _); }

            var unknown = new RawVBTCTxSubmission { Hash = new string('a', 64), Signature = build.Signature, PublicKey = build.PublicKey };
            Assert.StartsWith("No pending transaction found", (string?)JObject.Parse(await api.SendRawTransferVBTCTx(unknown))["Message"]);
        }

        /// <summary>It waits in the mempool and goes out: a fault in this node's own wallet records does not make the answer "not sent".</summary>
        [Fact]
        public async Task ASubmittedTransactionThatWaits_IsAnsweredAsSent_WhenThisNodesWalletCanNotRecordIt()
        {
            var api = new VBTCController();
            var build = await BuiltVbtc(api, 0.7M);
            TransactionData.BeforeSubmittedAdmittedForTests = () => DbContext.DB_Wallet.Dispose();
            JObject answer;
            try { answer = await IsSentOut(build.Hash, () => api.SendRawTransferVBTCTx(build)); }
            finally { TransactionData.BeforeSubmittedAdmittedForTests = null; }

            Assert.True((bool)answer["Success"]!, answer.ToString(Formatting.None));
            Assert.Equal(build.Hash, Assert.Single(Pooled()));
        }

        /// <summary>The same of a reserve's transfer, whose account is looked up in the wallet: it is sent out at once all the same.</summary>
        [Fact]
        public async Task ASubmittedReserveTransferThatWaits_IsAnsweredAsSent_WhenThisNodesWalletCanNotBeRead()
        {
            var api = new VBTCController();
            var (_, build) = await BuiltVbtcOfAReserve(api);

            TransactionData.BeforeSubmittedAdmittedForTests = () => DbContext.DB_Wallet.Dispose();
            JObject answer;
            try { answer = await IsSentOut(build.Hash, () => api.SendRawTransferVBTCTx(build)); }
            finally { TransactionData.BeforeSubmittedAdmittedForTests = null; }

            Assert.True((bool)answer["Success"]!, answer.ToString(Formatting.None));
            Assert.Equal(build.Hash, Assert.Single(Pooled()));
        }

        /// <summary>All shielded transactions name one sender: another person's, coming in while one is judged, is no reason to judge it again.</summary>
        [Fact]
        public async Task AShieldedTransaction_IsJudgedOnce_HoweverManyOfOthersComeIn()
        {
            Transaction Private() => new()
            {
                Hash = Guid.NewGuid().ToString("N"), FromAddress = PrivacyConstants.ShieldedPoolAddress, ToAddress = PrivacyConstants.ShieldedPoolAddress, Fee = 0.1M, Data = "{}",
                TransactionType = TransactionType.VFX_PRIVATE_TRANSFER, Timestamp = TimeUtil.GetTime(), Signature = PrivacyConstants.PlonkSignatureSentinel,
            };
            var judged = 0;
            TransactionData.BeforeSubmittedAdmittedForTests = () => TransactionData.GetPool().InsertSafe(Private());
            try { await TransactionData.AdmitSubmitted(Private(), () => { judged++; return Task.FromResult<string?>(null); }); }
            finally { TransactionData.BeforeSubmittedAdmittedForTests = null; }
            Assert.Equal(1, judged);
        }

        // ── What it is advised ─────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task SendRawTransaction_ThatOverspendsByItself_BesideAnUnrelatedWaitingPayment_IsNotToldToSubmitItAgain()
        {
            await Waits(Pay(1M, 0));
            var sigInput = "raw" + Guid.NewGuid().ToString("N")[..8];
            var input = new VBTCTransferInput
            {
                SCUID = V1Vault, FromAddress = _sender.Address, Amount = 5M,
                Signature = SignatureService.CreateSignature(sigInput + _other.Address + _sender.Address, _sender.Key, _sender.Pub),
            };

            var message = await IsRefusedHereAndByAPeer(Signed(TransactionType.TKNZ_TX, 0M, 1, new { Function = "TransferCoinMulti()", Inputs = new[] { input, input }, Amount = 10M, SignatureInput = sigInput }));

            Assert.StartsWith("Not broadcast: by itself it would overspend", message);
            Assert.DoesNotContain("again", message);
        }

        /// <summary>A reserve registers once: a second Register() beside a waiting one is not told to come again.</summary>
        [Fact]
        public async Task ASecondRegisterOfAReserve_IsNotToldToSubmitItAgain()
        {
            var prior = Globals.PathAuditRulesHeight;
            Globals.PathAuditRulesHeight = 0;
            try
            {
                const string reserve = "xRBXreserveThatRegistersTwice0000000";
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, Balance = 10M, Nonce = 0 });
                Transaction Register(long nonce) => new()
                {
                    Hash = Guid.NewGuid().ToString("N"), FromAddress = reserve, ToAddress = "Reserve_Base", Amount = 0M, Fee = 0.00001M, Nonce = nonce, TransactionType = TransactionType.RESERVE,
                    Timestamp = TimeUtil.GetTime(), Signature = "s", Data = JsonConvert.SerializeObject(new { Function = "Register()", RecoveryAddress = _other.Address }),
                };
                TransactionData.GetPool().InsertSafe(Register(0));
                var (refused, _) = await TransactionData.AdmitSubmitted(Register(1), () => Task.FromResult<string?>(null));
                Assert.StartsWith("Not broadcast: ", refused);
                Assert.Contains("more than once", refused);
                Assert.DoesNotContain("again", refused);
            }
            finally { Globals.PathAuditRulesHeight = prior; }
        }
    }
}
