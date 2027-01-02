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
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What the look-up by hash (TXV1Controller.GetTransactionStatus) says of a transaction and the chain: in a block, final, past its time, and what
    /// became of a reserve's payment. Blocks are applied as above, with the seats' votes.
    /// </summary>
    public partial class FinalityTests
    {
        private static async Task<JObject> StatusOf(string hash, long? fromBlock = null) => JObject.Parse(await new TXV1Controller().GetTransactionStatus(hash, fromBlock));

        private static Transaction Payment(long timestamp, TransactionType type = TransactionType.TX)
        {
            if (StateData.GetSpecificAccountStateTrei("RSenderOfTheseTests") == null)
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = "RSenderOfTheseTests", Balance = 1_000M });
            var tx = new Transaction { Timestamp = timestamp, FromAddress = "RSenderOfTheseTests", ToAddress = Payee, Amount = 1M, Fee = 0.00001M, Nonce = Random.Shared.Next(), TransactionType = type, Data = type == TransactionType.TX ? null! : "{}", Signature = "signed" };
            tx.Build();
            return tx;
        }

        /// <summary>The heights a test sets for the look-up, and what a node holds in memory of its last blocks; put back after it.</summary>
        private static async Task WithTheLookUp(long enforce, Func<Task> act)
        {
            var prior = (Globals.FinalityEnforceHeight, Globals.PathAuditRulesHeight, TransactionLookUp.SearchLimit, Globals.MemBlocks);
            try
            {
                (Globals.FinalityEnforceHeight, Globals.PathAuditRulesHeight, Globals.MemBlocks) = (enforce, 1, new());
                TxHashGuard.BlockTimes.Clear();
                // The blocks before those of these tests: a node holds its chain from the first one.
                BlockchainData.GetBlocks().InsertBulkSafe(Enumerable.Range(1, 599).Select(h => new Block { Height = h, Hash = Hex(h), Timestamp = Stamp(h), Transactions = new List<Transaction>() }));
                await act();
            }
            finally
            {
                (Globals.FinalityEnforceHeight, Globals.PathAuditRulesHeight, TransactionLookUp.SearchLimit, Globals.MemBlocks) = prior;
                TxHashGuard.BlockTimes.Clear();
            }
        }

        private static void Is(JObject answer, string status, long? height, long? onTop, long? final)
        {
            Assert.Equal((status, height, onTop, final), ((string?)answer["Status"], (long?)answer["Height"], (long?)answer["BlocksOnTop"], (long?)answer["LastFinalHeight"]));
            Assert.Equal((height != null, status == "Final"), ((bool)answer["IsInBlock"]!, (bool)answer["IsFinal"]!));
            if (height is { } at) Assert.Equal(Hex(at), (string?)answer["BlockHash"]);
        }

        /// <summary>
        /// Final is a transaction in a block at or below the last final checkpoint, once finality binds this chain: before that it is in a block, with
        /// those on top of it, whatever the votes recorded. Found in memory, by the block to begin from, and by what the wallet has of it.
        /// </summary>
        [Theory]
        [InlineData("memory")]
        [InlineData("fromBlock")]
        [InlineData("wallet")]
        [InlineData("record")]
        public async Task InABlock_IsFinalOnlyAtOrBelowTheLastFinalCheckpoint(string foundBy) => await WithTheLookUp(long.MaxValue, async () =>
        {
            await ApplyThrough(604);
            var (below, at, above) = (Payment(Stamp(600)), Payment(Stamp(600)), Payment(Stamp(600)));
            foreach (var (height, tx) in new[] { (605L, below), (610L, at), (611L, above) })
            {
                await ApplyThrough(height - 1);
                await Apply(height, tx);
                if (foundBy == "memory") TxHashGuard.Add(Globals.LastBlock, Globals.LastBlock);
                if (foundBy == "wallet") TransactionData.GetAll().InsertSafe(new Transaction { Hash = tx.Hash, Timestamp = tx.Timestamp, FromAddress = tx.FromAddress, ToAddress = tx.ToAddress, Height = height });
                if (foundBy == "record") { SendRecord.Sending(tx); SendRecord.Heard(tx.Hash, new P2PClient.RelayAnswers(0, 0, 1)); }
            }
            async Task Are(string first, string second, string third, long? final)
            {
                long? from = foundBy == "fromBlock" ? 600 : null;
                Is(await StatusOf(below.Hash, from), first, 605, Globals.LastBlock.Height - 605, final);
                Is(await StatusOf(at.Hash, from), second, 610, Globals.LastBlock.Height - 610, final);
                Is(await StatusOf(above.Hash, from), third, 611, Globals.LastBlock.Height - 611, final);
            }
            await Are("InBlock", "InBlock", "InBlock", null);
            await ApplyThrough(621);
            await Apply(622, VotesTx(_seats.Take(3).Select(s => Vote(s, 60, 61)).ToArray()));
            await ApplyThrough(631);
            await Apply(632, VotesTx(_seats.Take(3).Select(s => Vote(s, 61, 62)).ToArray()));
            await Are("InBlock", "InBlock", "InBlock", null); // recorded, and nothing keeps to it yet
            Assert.Contains("finality is not active on this chain yet", (string?)(await StatusOf(above.Hash, 600))["Message"]);
            Globals.FinalityEnforceHeight = 634;
            await Are("InBlock", "InBlock", "InBlock", null);
            Globals.FinalityEnforceHeight = 633;
            await Are("Final", "Final", "InBlock", 610);
            Assert.Contains("the last final block is 610", (string?)(await StatusOf(above.Hash, 600))["Message"]);
        });

        /// <summary>A height is not enough: a wallet or the memory of the last blocks that puts a transaction at a final height where the chain holds others has it in no block.</summary>
        [Fact]
        public async Task AFinalHeight_WhoseBlockHoldsAnotherTransaction_MakesNothingFinal() => await WithTheLookUp(600, async () =>
        {
            await ApplyThrough(604);
            await Apply(605, Payment(Stamp(600)));
            await FinalThrough610();
            var other = Payment(Stamp(600));
            TransactionData.GetAll().InsertSafe(new Transaction { Hash = other.Hash, Timestamp = other.Timestamp, FromAddress = other.FromAddress, ToAddress = other.ToAddress, Height = 605, TransactionStatus = TransactionStatus.Success });
            Globals.MemBlocks[other.Hash] = 605;
            var answer = await StatusOf(other.Hash, 600);
            Is(answer, "Unknown", null, null, 610);
            Assert.True(Finality.IsFinal(605));
        });

        /// <summary>A block that is taken back holds nothing any more.</summary>
        [Fact]
        public async Task AfterARollback_ItIsInNoBlock() => await WithTheLookUp(600, async () =>
        {
            await ApplyThrough(604);
            var tx = Payment(Stamp(600));
            await Apply(605, tx);
            SendRecord.Sending(tx);
            SendRecord.Heard(tx.Hash, new P2PClient.RelayAnswers(1, 0, 0));
            TxHashGuard.Add(Globals.LastBlock, Globals.LastBlock);
            Is(await StatusOf(tx.Hash), "InBlock", 605, 0, 600);

            BlockchainData.GetBlocks().DeleteManySafe(b => b.Height == 605);
            Globals.LastBlock = BlockchainData.GetBlockByHeight(604)!; // (the memory of it is cleared a moment later)
            Is(await StatusOf(tx.Hash), "TakenByPeers", null, null, 600);

            Globals.MemBlocks.Clear();
            TxHashGuard.BlockTimes.Clear();
            await Apply(605);
            await Apply(606, tx);
            Is(await StatusOf(tx.Hash), "InBlock", 606, 0, 600);
        });

        /// <summary>A search from a block goes on over several answers, and finds it in the end; without one only the last blocks are looked at.</summary>
        [Fact]
        public async Task AnOlderOne_IsFoundFromABlock_OverSeveralAnswers() => await WithTheLookUp(600, async () =>
        {
            await ApplyThrough(624);
            var tx = Payment(Stamp(600));
            await Apply(625, tx);
            await ApplyThrough(640);
            var none = await StatusOf(tx.Hash);
            Is(none, "Unknown", null, null, 600);
            Assert.Contains("give a block from before it was sent", (string?)none["Message"]);

            TransactionLookUp.SearchLimit = TimeSpan.Zero;
            var (from, answers) = (601L, 0);
            for (; answers < 10; answers++)
            {
                var answer = await StatusOf(tx.Hash, from);
                if ((bool)answer["IsInBlock"]!) { Is(answer, "InBlock", 625, 15, 600); break; }
                Assert.Equal((from, from + 9, from + 10), ((long)answer["SearchedFrom"]!, (long)answer["SearchedThrough"]!, (long)answer["ContinueFrom"]!));
                Assert.Contains($"fromBlock={from + 10}", (string?)answer["Message"]);
                from += 10;
            }
            Assert.Equal(2, answers);
            var past = await StatusOf(tx.Hash, 626);
            while (past["ContinueFrom"]!.Type != JTokenType.Null) past = await StatusOf(tx.Hash, (long)past["ContinueFrom"]!);
            Is(past, "Unknown", null, null, 600);
            Assert.Equal(640, (long)past["SearchedThrough"]!);
        });

        /// <summary>
        /// One in no block is past its time only once a final block is: until then a block that takes it can still replace those it is missing from. Nothing
        /// is said where a block it could be in is missing here, before the time was a rule of the block's, or of a withdrawal request, which has more time.
        /// </summary>
        [Theory]
        [InlineData("")]
        [InlineData("a block is missing")]
        [InlineData("before the rule")]
        [InlineData("a withdrawal request")]
        public async Task OneNoBlockTookInItsTime_IsExpired_OnceAFinalBlockIsPastIt(string but) => await WithTheLookUp(600, async () =>
        {
            async Task Dated(long height, params Transaction[] txs)
            {
                var block = new Block { Height = height, Hash = Hex(height), PrevHash = Hex(height - 1), StateRoot = "root" + height, Timestamp = Stamp(height) + (height > 612 ? 4_000 : 0), Transactions = txs.ToList() };
                BlockchainData.GetBlocks().InsertSafe(block);
                Assert.True(await StateData.UpdateTreis(block));
                Globals.LastBlock = block;
            }
            if (but == "before the rule") Globals.PathAuditRulesHeight = 700;
            var type = but == "a withdrawal request" ? TransactionType.VBTC_V2_WITHDRAWAL_REQUEST : TransactionType.TX;
            var (tx, refused, mined) = (Payment(Stamp(605), type), Payment(Stamp(605), type), Payment(Stamp(605)));
            SendRecord.Sending(tx);
            SendRecord.Heard(tx.Hash, new P2PClient.RelayAnswers(1, 0, 0));
            SendRecord.Sending(refused);
            SendRecord.Heard(refused.Hash, new P2PClient.RelayAnswers(0, 2, 0));
            SendRecord.Sending(mined);
            for (var h = 600L; h <= 621; h++) await Dated(h, h == 612 ? new[] { mined } : Array.Empty<Transaction>());
            await Dated(622, VotesTx(_seats.Take(3).Select(s => Vote(s, 60, 61)).ToArray()));
            for (var h = 623L; h <= 631; h++) await Dated(h);
            await Dated(632, VotesTx(_seats.Take(3).Select(s => Vote(s, 61, 62)).ToArray()));
            for (var h = 633L; h <= 641; h++) await Dated(h);
            if (but == "a block is missing") BlockchainData.GetBlocks().DeleteManySafe(b => b.Height == 611);

            var waiting = await StatusOf(tx.Hash);
            Is(waiting, "TakenByPeers", null, null, 610);
            if (but == "") Assert.Contains("ended 29 block(s) ago, and no block of this chain holds it. No final block is past that time yet", (string?)waiting["Message"]);
            await Dated(642, VotesTx(_seats.Take(3).Select(s => Vote(s, 62, 63)).ToArray()));
            Assert.Equal(62, Finality.LastFinal()!.Epoch);

            Is(await StatusOf(tx.Hash), but == "" ? "Expired" : "TakenByPeers", null, null, 620);
            // (Refused by all, one of them may have kept it all the same, and the block that is missing here have taken it.)
            Is(await StatusOf(refused.Hash), but == "" ? "Expired" : but == "a block is missing" ? "Unknown" : "Refused", null, null, 620);
            Is(await StatusOf(mined.Hash, but == "a block is missing" ? 600 : null), "Final", 612, 30, 620);
            if (but == "a block is missing")
            {
                // Missing where the search for the first block that could hold it looks, and where it does not.
                Assert.Contains("Not every block that could hold it was searched: which blocks", (string?)(await StatusOf(tx.Hash))["Message"]);
                BlockchainData.GetBlocks().InsertSafe(new Block { Height = 611, Hash = Hex(611), Timestamp = Stamp(611), Transactions = new List<Transaction>() });
                Is(await StatusOf(tx.Hash), "Expired", null, null, 620);
                BlockchainData.GetBlocks().DeleteManySafe(b => b.Height == 607);
                Assert.Contains("this node misses a block that could", (string?)(await StatusOf(tx.Hash))["Message"]);
                Is(await StatusOf(tx.Hash), "TakenByPeers", null, null, 620);
                Is(await StatusOf(refused.Hash), "Unknown", null, null, 620);
                Assert.Contains("this node misses a block that could", (string?)(await StatusOf(Hex(9_999), 600))["Message"]);
            }
            Globals.FinalityEnforceHeight = long.MaxValue; // no block is final then, so none is said to be past it
            Is(await StatusOf(tx.Hash), "TakenByPeers", null, null, null);
        });

        /// <summary>A reserve's payment is final before it is paid: the two are said apart. Paid, called back, recovered, each as the chain did it.</summary>
        [Theory]
        [InlineData("Paid")]
        [InlineData("CalledBack")]
        [InlineData("Recovered")]
        public async Task AReservesPayment_IsFinal_AndStillPending_UntilItsOutcome(string outcome) => await WithTheLookUp(600, async () => await AsAValidator(false, async () =>
        {
            Globals.ReserveRecoverRulesHeight = 600;
            var account = StateData.GetSpecificAccountStateTrei(ReserveAddress)!;
            account.RecoveryAccount = "RRecoveryOfTheseTests";
            StateData.GetAccountStateTrei().UpdateSafe(account);
            async Task<(string? Status, string? Kind, string? Outcome)> Now(Transaction tx)
            {
                var answer = await StatusOf(tx.Hash, 600);
                return ((string?)answer["Status"], (string?)answer["Outcome"]?["Kind"], (string?)answer["Outcome"]?["Status"]);
            }
            while (Globals.LastBlock.Height < 640) await Next(_clock += Block10Minutes);
            var payment = SentIn(_clock);
            await Next(_clock, payment);
            Assert.Equal(("InBlock", "ReservePayment", "Pending"), await Now(payment));
            for (var i = 0; i < 60; i++) await Next(_clock += Block10Minutes);
            Assert.Equal(("Final", "ReservePayment", "Pending"), await Now(payment));
            Assert.Equal(payment.UnlockTime, (long)(await StatusOf(payment.Hash, 600))["Outcome"]!["DueAt"]!);

            if (outcome == "Paid") while (!Settled(payment)) await Next(_clock += Block10Minutes);
            else await Next(_clock += Block10Minutes, new Transaction
            {
                FromAddress = ReserveAddress, ToAddress = "Reserve_Base", TransactionType = TransactionType.RESERVE, Timestamp = _clock, Signature = "signed", Hash = Hex(9001),
                Data = outcome == "CalledBack" ? JsonConvert.SerializeObject(new { Function = "CallBack()", payment.Hash }) : JsonConvert.SerializeObject(new { Function = "Recover()", RecoveryAddress = "RRecoveryOfTheseTests", RecoverySigScript = "s" }),
            });
            Assert.Equal(("Final", "ReservePayment", outcome), await Now(payment));
            if (outcome != "Recovered") return;
            // A Recover() names its receipt; this one was neither sent from here nor of a reserve of this wallet.
            Assert.Equal(("InBlock", "Recovery", "Unknown"), await Now(new Transaction { Hash = Hex(9001) }));
        }));

        /// <summary>
        /// A block is stored and its transactions are known as mined a moment before it is applied. What became of one is not said in between: its
        /// answer waits for the apply. One with nothing to follow is answered at once. Where the apply failed the answer says that there is no record.
        /// </summary>
        [Fact]
        public async Task BetweenABlockAndItsApply_TheOutcomeWaits() => await WithTheLookUp(600, async () => await AsAValidator(false, async () =>
        {
            while (Globals.LastBlock.Height < 640) await Next(_clock += Block10Minutes);
            Transaction payment = SentIn(_clock), plain = Payment(_clock);
            var block = new Block { Height = 641, Hash = Hex(641), PrevHash = Hex(640), StateRoot = "root641", Timestamp = _clock, Transactions = new List<Transaction> { payment, plain } };
            foreach (var tx in block.Transactions) tx.Height = block.Height;
            BlockchainData.GetBlocks().InsertSafe(block);
            Globals.LastBlock = block;
            BlockValidatorService.UpdateMemBlocks(block);

            var asked = Task.Run(() => StatusOf(payment.Hash));
            Is(await StatusOf(plain.Hash), "InBlock", 641, 0, 610);
            await Task.Delay(300);
            Assert.False(asked.IsCompleted);
            StateTreiStatusService.SetIncompleteApply("a write of that block failed");
            try { Assert.Equal(("InBlock", "Unknown"), ((string?)(await asked)["Status"], (string?)(await asked)["Outcome"]!["Status"])); }
            finally { StateTreiStatusService.SetSynced(640); }

            asked = Task.Run(() => StatusOf(payment.Hash));
            await Task.Delay(300);
            Assert.False(asked.IsCompleted);
            Assert.True(await BlockValidatorService.ApplyAndSettleAsync(block));
            Assert.Equal(("InBlock", "Pending"), ((string?)(await asked)["Status"], (string?)(await asked)["Outcome"]!["Status"]));
        }));
    }
}
