using System;
using System.Collections.Generic;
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
    public partial class ReserveRecoveryInTurnTests
    {
        private static List<ReserveTransactions> WaitingAtTip() => ReserveTransactions.GetReserveTransactionsDb()!
            .FindAll().Where(r => r.ReserveTransactionStatus == ReserveTransactionStatus.Pending).OrderBy(r => r.Hash, StringComparer.Ordinal).ToList();

        private async Task Delayed(int first, int second = 0)
        {
            _seed = () =>
            {
                Holding(Reserve, Recovery, 0, 0, 0, 0);
                Holding(Second, SecondRecovery, 100_000, 0, 0, 0);
            };
            _seed();
            await MineTo(Sends - 1);
            var due = TimeOf(Recovers) - 2;
            var sends = Enumerable.Range(0, first).Select(_ => Tx(TransactionType.TX, Reserve, Payee, 0.1M, unlock: due))
                .Concat(Enumerable.Range(0, second).Select(_ => Tx(TransactionType.TX, Second, Else, 0.1M, unlock: due + 1))).ToArray();
            // The store's insertion order and each node's row IDs must not decide whose money arrives.
            await Mine(sends.Reverse().ToArray());
            await MineTo(Recovers - 1);
            Assert.Equal(first + second, WaitingAtTip().Count);
        }

        [Fact]
        public async Task Settlement_AnotherReserveGetsATurnAndTheSameBlockCannotPayTwice()
        {
            Globals.ReserveSettlementHeight = Rule;
            await Delayed(ReserveSettlement.Units + 88, 1);
            await Mine();
            var left = WaitingAtTip();
            Assert.Equal(89, left.Count);
            Assert.Equal($"{ReserveSettlement.Units:x64}", left.First().Hash);
            Assert.Equal(8.9M, Row(Reserve)!.LockedBalance);
            Assert.Equal(8.9M, Row(Payee)!.LockedBalance);
            Assert.Equal((ReserveSettlement.Units - 1) * 0.1M, Row(Payee)!.Balance);
            Assert.Equal(0.1M, Row(Else)!.Balance);
            await ReserveService.Run();
            Assert.Equal(89, WaitingAtTip().Count);
            await Mine();
            Assert.Empty(WaitingAtTip());
            Assert.Equal((ReserveSettlement.Units + 88) * 0.1M, Row(Payee)!.Balance);
            Assert.Equal(0M, Row(Reserve)!.LockedBalance);
        }

        private static ReserveTransactions Unpaid(int n, string from, long due = 1, TransactionType type = TransactionType.TX) => new()
        {
            Id = Guid.NewGuid(), Hash = $"{n:x64}", Height = 2, FromAddress = from, ToAddress = Payee,
            TransactionType = type, ConfirmTimestamp = due, ReserveTransactionStatus = ReserveTransactionStatus.Pending
        };

        [Theory]
        [InlineData(100, 3)]
        [InlineData(1_000, 27)]
        public void Settlement_OneTurnPerReserveEvenIfAllTheOlderSendersStayBusy(int others, int lastBlock)
        {
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            var world = new WorldTrei();
            // The last reserve's only payment comes after the whole oldest page. Leave every other
            // reserve in place between turns as if each always has another, older payment to send.
            var older = Enumerable.Range(0, ReserveSettlement.Units + others)
                .Select(i => Unpaid(i, $"xRBX{i % others:D8}")).ToArray();
            rows.InsertBulk(older.Reverse());
            var last = Unpaid(older.Length, "xRBXzzzzzzzz", 2);
            rows.Insert(last);
            int blocks = (others + 1 + ReserveSettlement.Turns - 1) / ReserveSettlement.Turns;
            Assert.Equal(lastBlock, blocks);
            for (int i = 1; i <= blocks; i++)
            {
                var selected = ReserveSettlement.ForBlock(rows, 3, world);
                Assert.Equal(ReserveSettlement.Units, selected.Count);
                Assert.Equal(i == blocks, selected.Any(x => x.Hash == last.Hash));
            }
        }

        [Fact]
        public void Settlement_AFigureCountsEveryTime_AndTurnsGetPastHandoversThatStillWait()
        {
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            var world = new WorldTrei();
            int count = ReserveSettlement.Units / ReserveSettlement.WithFigure;
            var waiting = Enumerable.Range(0, 2 * count).Select(i => Unpaid(i, Reserve, 1, TransactionType.SC_TX)).ToArray();
            rows.InsertBulk(waiting);
            var send = Unpaid(waiting.Length, Reserve, 2, TransactionType.VBTC_V2_TRANSFER);
            rows.Insert(send);
            var seen = new HashSet<string>();
            for (int i = 0; i < 10; i++)
            {
                var selected = ReserveSettlement.ForBlock(rows, 3, world);
                Assert.InRange(selected.Count, 1, count);
                foreach (var row in selected) seen.Add(row.Hash);
            }
            Assert.Equal(1 + waiting.Length, seen.Count);
            // A shorter clock must not take a later payment from the other end of the range.
            world.AfterDelayedSend = ChangeOrder.Number(20);
            Assert.DoesNotContain(ReserveSettlement.ForBlock(rows, 2, world), r => r.Hash == send.Hash);
        }

        [Fact]
        public async Task Settlement_BelowTheHeightEveryDuePaymentStillSettles()
        {
            Globals.ReserveSettlementHeight = Recovers + 1;
            await Delayed(ReserveSettlement.Units + 1);
            await Mine();
            Assert.Empty(WaitingAtTip());
            Assert.Null(WorldTrei.GetWorldTreiRecord().ReserveSettledAt);
        }

        [Fact]
        public async Task Settlement_AFewPaymentsStillSettleAsSoonAsTheyAreDue()
        {
            Globals.ReserveSettlementHeight = Rule;
            await Delayed(1, 1);
            await Mine();
            Assert.Empty(WaitingAtTip());
            Assert.Equal(0.1M, Row(Payee)!.Balance);
            Assert.Equal(0.1M, Row(Else)!.Balance);
        }

        [Fact]
        public async Task Settlement_ARestoreAndARebuildAgreeAcrossThePartlyPaidBlock()
        {
            Globals.ReserveSettlementHeight = Rule;
            await Delayed(ReserveSettlement.Units + 13, 2);
            await Mine();
            var half = Globals.LastBlock;
            var halfRows = Rows();
            var turn = WorldTrei.GetWorldTreiRecord().AfterReserve;
            Assert.NotNull(turn);
            Assert.NotEmpty(WaitingAtTip());
            var first = CheckpointCommitment.Compute(half.Height, "");
            StateTreiStatusService.SetSynced(half.Height);
            await StateSnapshotService.UpdateCycleAsync(half.Height, half.Hash);
            Assert.Equal(half.Height, StateSnapshotService.PickVerifiedSlotForRestore(half.Height)?.Height);
            await Mine();
            var tip = Globals.LastBlock;
            Assert.Empty(WaitingAtTip());
            Assert.Contains("turn above", BlockRollbackUtility.WhyNotIncremental(new[] { tip }, half.Height) ?? "");
            var live = Rows();
            var settled = CheckpointCommitment.Compute(tip.Height, "");
            Assert.NotEqual(first, CheckpointCommitment.Compute(half.Height, ""));
            void SameTip()
            {
                Same(live, Rows());
                Assert.Equal(tip.Height, WorldTrei.GetWorldTreiRecord().ReserveSettledAt);
                Assert.Equal(settled, CheckpointCommitment.Compute(tip.Height, ""));
            }

            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(tip.Height), await Log());
            SameTip();
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(half.Height), await Log());
            Same(halfRows, Rows());
            Assert.Equal(first, CheckpointCommitment.Compute(half.Height, ""));
            Assert.Equal(turn, WorldTrei.GetWorldTreiRecord().AfterReserve);
            _blocks.RemoveAt((int)tip.Height);
            Globals.LastBlock = half;
            await Mine();
            SameTip();
            BlockRollbackUtility.StateWipedForTests = () => { Assert.Null(WorldTrei.GetWorldTreiRecord()); _seed(); };
            Assert.True(await BlockRollbackUtility.ResetTreis());
            SameTip();
        }

        [Fact]
        public async Task Settlement_TheMarginCannotRecallWhatWasDueInTheParent()
        {
            Globals.ReserveSettlementHeight = Rule;
            await Delayed(ReserveSettlement.Units + 2);
            await Mine();
            var pending = WaitingAtTip();
            Assert.Equal(2, pending.Count);
            var first = pending[0];
            Assert.True(ClockRules.CallBackPassed(first.ConfirmTimestamp, null, first.ConfirmTimestamp));
            Assert.False(ClockRules.CallBackPassed(first.ConfirmTimestamp, TimeOf(Recovers + 1), 0));
            Assert.True(ClockRules.CallBackPassed(first.ConfirmTimestamp, TimeOf(Recovers + 1), 0, Recovers + 1));
            Assert.False(ClockRules.CallBackPassed(TimeOf(Recovers), TimeOf(Recovers + 1), 0, Recovers + 1));
            Assert.True(ClockRules.CallBackPassed(first.ConfirmTimestamp, first.ConfirmTimestamp + LedgerIntegrityRules.BlockTimeMarginSeconds, 0));
            await Mine(Tx(TransactionType.RESERVE, Reserve, "Reserve_Base", 0, new { Function = "CallBack()", first.Hash }));
            Assert.Empty(WaitingAtTip());
            Assert.Equal(ReserveTransactionStatus.Confirmed, ReserveTransactions.GetTransactions(first.Hash)!.ReserveTransactionStatus);
            Assert.Equal(ReserveTransactionStatus.Confirmed, ReserveTransactions.GetTransactions(pending[1].Hash)!.ReserveTransactionStatus);
            Assert.Equal((ReserveSettlement.Units + 2) * 0.1M, Row(Payee)!.Balance);
            Assert.Equal(0, Row(Payee)!.LockedBalance);
            Assert.Equal(0, Row(Reserve)!.LockedBalance);
        }

        [Fact]
        public async Task Settlement_ARecoveryLeavesBothKindsOfPaymentToTheirPayee()
        {
            Globals.ReserveSettlementHeight = Rule;
            Holding(Reserve, Recovery, 0, 0, 0, 1);
            await MineTo(Sends - 1);
            var due = TimeOf(Recovers) - 2;
            var payments = Enumerable.Range(0, ReserveSettlement.Units + 1)
                .Select(_ => Tx(TransactionType.TX, Reserve, Payee, 0.1M, unlock: due)).ToList();
            var uid = Uid((int)Vaults);
            var send = Tx(TransactionType.VBTC_V2_TRANSFER, Reserve, Payee, 0M,
                new { Function = "TransferVBTCV2()", ContractUID = uid, FromAddress = Reserve, ToAddress = Payee, Amount = 0.1M }, due + 1);
            await Mine(payments.Append(send).ToArray());
            await MineTo(Recovers);
            Assert.Equal(2, WaitingAtTip().Count);
            Assert.Equal(0.1M, ReserveTransactions.GetPendingVBTCTransferTotal(Reserve, uid));
            decimal Balance(string who) => VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(SmartContractStateTrei.GetSmartContractState(uid), who);
            Assert.Equal(0.5M, Balance(Reserve));
            Assert.Equal(0M, Balance(Payee));
            _late = 600;
            await Mine(Recover(Reserve, Recovery));
            await MineToTheEnd();
            Assert.Empty(WaitingAtTip());
            Assert.Equal(0, ReserveTransactions.GetPendingVBTCTransferTotal(Reserve, uid));
            Assert.Equal(0.4M, Balance(Recovery));
            Assert.Equal(0.1M, Balance(Payee));
            Assert.Equal(payments.Count * 0.1M, Row(Payee)!.Balance);
        }

        [Fact]
        public void Settlement_TheTwoBoundedReadsUseTheirIndexesAndTheOrderDoesNotNeedThem()
        {
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            const string byTime = ReserveSettlement.ByTime, byReserve = ReserveSettlement.ByReserve;
            var first = rows.Query().Where(DbQuery.Between(byTime, "0", ChangeOrder.Number(10))).OrderBy(LiteDB.BsonExpression.Create(byTime));
            var turns = rows.Query().Where(DbQuery.GT(byReserve, Reserve + "|g")).OrderBy(LiteDB.BsonExpression.Create(byReserve));
            Assert.Equal("SettlementTime", first.GetPlan()["index"]["name"].AsString);
            Assert.Equal("SettlementReserve", turns.GetPlan()["index"]["name"].AsString);

            var all = Enumerable.Range(0, ReserveSettlement.Units + 20).Select(i => Unpaid(i, Reserve, 1 + i % 3)).ToArray();
            foreach (var row in all) row.Height = 2 + int.Parse(row.Hash[^1].ToString(), System.Globalization.NumberStyles.HexNumber) % 2;
            rows.InsertBulk(all.Reverse());
            rows.Insert(Unpaid(all.Length, Second, 10));   // equality still waits
            var expected = all.OrderBy(r => r.ConfirmTimestamp).ThenBy(r => r.Height).ThenBy(r => r.Hash, StringComparer.Ordinal)
                .Take(ReserveSettlement.Units).Select(r => r.Hash).ToArray();
            string[] Selected() => ReserveSettlement.ForBlock(rows, 10, new WorldTrei()).Select(r => r.Hash).ToArray();
            Assert.Equal(expected, Selected());
            Assert.True(rows.DropIndex("SettlementTime"));
            Assert.True(rows.DropIndex("SettlementReserve"));
            Assert.Equal(expected, Selected());
        }
    }
}
