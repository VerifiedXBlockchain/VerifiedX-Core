using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Models.SmartContracts;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class ReserveRecoveryInTurnTests
    {
        [Fact]
        public async Task Settlement_TheLocksRemainUntilEachPaymentGoesOut()
        {
            Globals.ReserveSettlementHeight = Rule;
            Holding(Reserve, Recovery, 0, 0, 0, 0);
            await MineTo(Sends - 1);
            for (int i = 0; i < 4; i++)
                await Mine(Enumerable.Range(0, ReserveSettlement.Units + (i == 0 ? 3 : 0))
                    .Select(_ => Tx(TransactionType.TX, Reserve, Payee, 0.1M, unlock: TimeOf(Recovers) - 2)).ToArray());
            await Mine();
            await Mine(Recover(Reserve, Recovery));
            await Mine();
            Assert.Empty(AllOpen());
            Assert.NotEmpty(WaitingAtTip());
            Assert.Equal(WaitingAtTip().Sum(x => x.Amount), Row(Reserve)!.LockedBalance);
            Assert.Equal(Row(Reserve)!.LockedBalance, Row(Payee)!.LockedBalance);
            await Mine();
            await Mine();
            Assert.Empty(WaitingAtTip());
            Assert.Equal((ReserveSettlement.Units * 4 + 3) * 0.1M, Row(Payee)!.Balance);
            Assert.Equal(0, Row(Reserve)!.LockedBalance);
        }

        [Fact]
        public async Task Settlement_RecoveryWaitsForADueContractAndVaultBeforeMovingTheRest()
        {
            Globals.ReserveSettlementHeight = Rule;
            _seed = () => Holding(Reserve, Recovery, 0, 1, 0, 1);
            _seed();
            await MineTo(Sends - 1);
            var due = TimeOf(Recovers) - 2;
            var payments = Enumerable.Range(0, 3 * ReserveSettlement.Units)
                .Select(_ => Tx(TransactionType.TX, Reserve, Else, 0.01M, unlock: due - 1)).ToList();
            var uid = Uid((int)Vaults);
            var contract = Uid((int)Contracts);
            var send = Tx(TransactionType.VBTC_V2_TRANSFER, Reserve, Payee, 0M,
                new { Function = "TransferVBTCV2()", ContractUID = uid, FromAddress = Reserve, ToAddress = Payee, Amount = 0.1M }, due);
            var nft = Tx(TransactionType.NFT_TX, Reserve, Payee, 0M,
                new[] { new { Function = "Transfer()", ContractUID = contract, ToAddress = Payee } }, due);
            await Mine(payments.Append(send).Append(nft).ToArray());
            await MineTo(Recovers);
            await Mine(Recover(Reserve, Recovery));
            var mid = Globals.LastBlock;
            StateTreiStatusService.SetSynced(mid.Height);
            await StateSnapshotService.UpdateCycleAsync(mid.Height, mid.Hash);
            await Mine();
            Assert.NotEmpty(AllOpen());
            await MineToTheEnd();
            var tip = Globals.LastBlock;
            decimal Balance(string who) => VerifiedXCore.Bitcoin.Attestation.VaultLedgerStore.Balance(SmartContractStateTrei.GetSmartContractState(uid), who);
            void Paid()
            {
                Assert.Equal(ReserveTransactionStatus.Confirmed, ReserveTransactions.GetTransactions(send.Hash)!.ReserveTransactionStatus);
                Assert.Equal(ReserveTransactionStatus.Confirmed, ReserveTransactions.GetTransactions(nft.Hash)!.ReserveTransactionStatus);
                Assert.Equal(Payee, SmartContractStateTrei.GetSmartContractState(contract).OwnerAddress);
                Assert.Equal(0.1M, Balance(Payee));
                Assert.Equal(0.4M, Balance(Recovery));
            }
            Paid();
            Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(tip.Height), await Log());
            Paid();
            BlockRollbackUtility.StateWipedForTests = () => { Assert.Null(WorldTrei.GetWorldTreiRecord()); _seed(); };
            Assert.True(await BlockRollbackUtility.ResetTreis());
            Paid();
        }

        [Fact]
        public void Settlement_AHandoverThatWaitedForDepositsCanStillBeRecovered()
        {
            var recovery = new ReserveRecovery { Height = Rule + 1, PayBefore = TimeOf(Rule), Timestamp = TimeOf(Rule + 1) };
            var transfer = Unpaid(1, Reserve, TimeOf(Rule) - 1, TransactionType.NFT_TX);
            Assert.False(StateData.TakesBack(recovery, transfer));
            transfer.WaitedForCoins = true;
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            rows.Insert(transfer);
            Assert.True(StateData.TakesBack(recovery, rows.FindById(transfer.Id)));
            transfer.WaitedForCoins = false;
            transfer.ConfirmTimestamp = TimeOf(Rule);
            Assert.True(StateData.TakesBack(recovery, transfer));
        }

        [Fact]
        public async Task Settlement_APendingContractAfterItsTurnCanBeRecoveredAfterRewindAndRebuild()
        {
            Globals.ReserveSettlementHeight = Rule;
            _seed = () => Holding(Reserve, Recovery, 0, 1, 0, 0);
            _seed();
            await MineTo(Sends - 1);
            var send = Tx(TransactionType.NFT_TX, Reserve, Payee, 0M,
                new[] { new { Function = "Transfer()", ContractUID = Uid((int)Contracts), ToAddress = Payee } }, TimeOf(Recovers + 1) - 2);
            await Mine(send);
            await MineTo(Recovers);
            var before = Globals.LastBlock;
            StateTreiStatusService.SetSynced(before.Height);
            await StateSnapshotService.UpdateCycleAsync(before.Height, before.Hash);
            Assert.Equal(before.Height, StateSnapshotService.PickVerifiedSlotForRestore(before.Height)?.Height);
            ReserveTransactions Row() => ReserveTransactions.GetTransactions(send.Hash)!;
            Assert.False(Row().WaitedForCoins);
            StateData.SettleRowForTests = r => { if (r.Hash == send.Hash) throw new FormatException("unreadable transfer"); };
            try
            {
                await Mine();
                var turn = Globals.LastBlock;
                Assert.True(Row().WaitedForCoins);
                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(before.Height), await Log());
                Assert.False(Row().WaitedForCoins);
                // Restoring to the parent removed the later block. Replay it from the same slot.
                BlockchainData.GetBlocks().InsertSafe(turn);
                Globals.LastBlock = turn;
                Assert.True(await SnapshotRestoreUtility.TryRestoreAsync(turn.Height), await Log());
                Assert.True(Row().WaitedForCoins);
                Globals.LastBlock = turn;
                BlockRollbackUtility.StateWipedForTests = () => _seed();
                Assert.True(await BlockRollbackUtility.ResetTreis());
                Assert.True(Row().WaitedForCoins);
                await Mine(Recover(Reserve, Recovery));
                await MineToTheEnd();
                Assert.Equal(ReserveTransactionStatus.Recovered, Row().ReserveTransactionStatus);
            }
            finally { StateData.SettleRowForTests = null; }
        }

        [Theory]
        [InlineData(1, 1)]
        [InlineData(4, 4)]
        public void Settlement_OnlyDueReservesTakeTurns(int each, int last)
        {
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            rows.InsertBulk(Enumerable.Range(0, 2 * ReserveSettlement.Units).Select(i => Unpaid(i, Reserve)));
            rows.InsertBulk(Enumerable.Range(0, 5000 * each).Select(i => Unpaid(10_000 + i, $"xRBXidle{i / each:D8}", 3)));
            var due = Unpaid(40_000, "xRBXzzzz", 2);
            rows.Insert(due);
            var world = new WorldTrei();
            for (var block = 1; block <= last; block++)
            {
                var selected = ReserveSettlement.ForBlock(rows, 3, world);
                Assert.All(selected, r => Assert.True(r.ConfirmTimestamp < 3));
                if (selected.Any(r => r.Hash == due.Hash)) return;
            }
            Assert.True(false, $"The due sender should have had a turn by block {last}.");
        }
    }
}
