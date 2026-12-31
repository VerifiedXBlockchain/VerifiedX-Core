using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    public partial class BtcAttest08_OwnerBalanceTests
    {
        private async Task WithSettlementRules(bool off, Func<Task> check)
        {
            var prior = (Globals.PathAuditRulesHeight, Globals.PathAuditRulesTimesHeight, Globals.PathAuditRulesPriorBlockTime,
                Globals.PathAuditRulesBlockTime, Globals.VaultLedgerHeight, Globals.VaultFeesBookedHeight, Globals.BlockWriteLimitHeight,
                Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight);
            var wasOff = VaultFigureReads.OffForTests;
            var callback = StateData.SettleRowForTests;
            try
            {
                await Start();
                (Globals.PathAuditRulesHeight, Globals.PathAuditRulesTimesHeight, Globals.PathAuditRulesPriorBlockTime, Globals.PathAuditRulesBlockTime) = (1, 1, 0, 1);
                Globals.VaultFeesBookedHeight = 1;
                Globals.VaultLedgerHeight = Tip + 1;
                await Apply(Tip + 1);
                Assert.True(VaultLedgerStore.MovedInThisState());
                Assert.True(StateData.PathAuditRulesAtTime(1));
                VaultFigureReads.OffForTests = off;
                await check();
            }
            finally
            {
                (Globals.PathAuditRulesHeight, Globals.PathAuditRulesTimesHeight, Globals.PathAuditRulesPriorBlockTime,
                    Globals.PathAuditRulesBlockTime, Globals.VaultLedgerHeight, Globals.VaultFeesBookedHeight, Globals.BlockWriteLimitHeight,
                    Globals.VaultAccountingV3Height, Globals.SweepAndStepAgreeHeight) = prior;
                StateData.SettleRowForTests = callback;
                VaultFigureReads.OffForTests = wasOff;
            }
        }

        private ReserveTransactions WaitingSend(int order, string uid, string owner, decimal amount, long due = 1)
        {
            var row = new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = order.ToString("x64"), FromAddress = owner, ToAddress = _holder.Address,
                TransactionType = TransactionType.VBTC_V2_TRANSFER, ConfirmTimestamp = due, Timestamp = 1, Height = Tip, Signature = "",
                Data = JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = uid, FromAddress = owner, ToAddress = _holder.Address, Amount = amount }),
                ReserveTransactionStatus = ReserveTransactionStatus.Pending,
            };
            ReserveTransactions.GetReserveTransactionsDb()!.InsertSafe(row);
            return row;
        }

        private static ReserveTransactionStatus SavedStatus(ReserveTransactions row) =>
            ReserveTransactions.GetReserveTransactionsDb()!.FindById(row.Id)!.ReserveTransactionStatus;

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public Task SettlementFigures_UseEachVaultOnce_ButReadTheLiveBalanceAndOwner(bool off) =>
            WithSettlementRules(off, async () =>
            {
                var a = await CreateVault(Tip + 1);
                var b = await CreateVault(Tip + 1);
                await Deposit(a.Script, 1_000_000);
                await Deposit(b.Script, 1_000_000);
                var owner = Minter.Address;
                var next = NewKey().Address;
                var rows = new List<ReserveTransactions>
                {
                    WaitingSend(1, a.Uid, owner, 0.006M),
                    WaitingSend(2, a.Uid, owner, 0.005M), // only 0.004 left
                    WaitingSend(3, b.Uid, owner, 0.003M),
                    WaitingSend(4, a.Uid, owner, 0.004M),
                    WaitingSend(5, b.Uid, owner, 0.001M), // by now a former owner
                    WaitingSend(6, b.Uid, next, 0.007M),
                };
                var reads = new List<long>();
                StateData.SettleRowForTests = row =>
                {
                    reads.Add(VaultFigureReads.ReadsInScope);
                    if (row != rows[4]) return;
                    var contract = SmartContractStateTrei.GetSmartContractState(b.Uid)!;
                    StateData.CarryOwnerPosition(contract, next);
                    contract.OwnerAddress = next;
                    SmartContractStateTrei.UpdateSmartContract(contract);
                };
                using var outer = VaultFigureReads.Open(admission: true);
                Assert.True(StateData.DeferredVbtcTransferStillCovered(a.Uid, owner, 0.01M, Tip + 1));
                var before = VaultFigureReads.ReadsInScope;
                Assert.True(await StateData.UpdateTreiFromReserve(rows, Globals.LastBlock));
                Assert.True(VaultFigureReads.InAdmission);
                Assert.Equal(before, VaultFigureReads.ReadsInScope);
                Assert.Equal(off ? new long[] { 0, 3, 6, 9, 12, 12 } : new long[] { 0, 3, 3, 6, 6, 6 }, reads);
                var paid = ReserveTransactionStatus.Confirmed;
                var refused = ReserveTransactionStatus.CalledBack;
                Assert.Equal(new[] { paid, refused, paid, paid, refused, paid }, rows.Select(SavedStatus));
                foreach (var uid in new[] { a.Uid, b.Uid })
                    Assert.Equal(0.01M, VaultLedgerStore.Balance(SmartContractStateTrei.GetSmartContractState(uid), _holder.Address));
            });

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public Task SettlementFigures_RecoveryRedirectsOnlyTheSendsStillCovered(bool paged, bool off) =>
            WithSettlementRules(off, async () =>
            {
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var reserve = "xRBX" + Guid.NewGuid().ToString("N")[..20];
                var recovery = NewKey().Address;
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = reserve, RecoveryAccount = recovery });
                var contract = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                contract.OwnerAddress = reserve;
                SmartContractStateTrei.UpdateSmartContract(contract);
                var due = Globals.LastBlock.Timestamp + 86_400;
                var rows = new[] { 0.006M, 0.005M, 0.004M, 0.001M }.Select((amount, i) => WaitingSend(i + 1, vault.Uid, reserve, amount, due)).ToList();
                var before = VaultFigureReads.ReadsForTests;
                var writes = BtcAttestStore.LedgerWrites;
                if (paged)
                {
                    Globals.BlockWriteLimitHeight = 1;
                    new ReserveRecovery
                    {
                        Id = ReserveRecovery.IdOf(reserve), Reserve = reserve, Recovery = recovery, Open = true,
                        Height = Tip, Timestamp = Globals.LastBlock.Timestamp, Drawn = new string('a', 64)
                    }.Save();
                    await StateData.StepRecoveries(new Block { Height = Tip + 1, Timestamp = Globals.LastBlock.Timestamp + 1, StateRoot = "root" });
                }
                else
                {
                    var recover = typeof(StateData).GetMethod("RecoverReserveAccountTx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                    await (Task)recover.Invoke(null, new object?[] { recovery, reserve, "root", false, Tip + 1, Globals.LastBlock.Timestamp, null })!;
                }
                Assert.All(rows, row => Assert.Equal(ReserveTransactionStatus.Recovered, SavedStatus(row)));
                Assert.Equal(off ? 0 : 3, VaultFigureReads.ReadsForTests - before);
                var after = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                Assert.Equal(recovery, after.OwnerAddress);
                // Two covered sends, then the outgoing owner's debt moves to the new owner. Each writes a pair.
                Assert.Equal(6, BtcAttestStore.LedgerWrites - writes);
                Assert.Equal(0M, VaultLedgerStore.Balance(after, recovery));
                Assert.Equal(0M, VaultLedgerStore.Balance(after, _holder.Address));
            });

        [Fact]
        public Task SettlementFigures_OnlyLedgerWritesLeaveAllThreeFiguresCurrent() =>
            WithSettlementRules(false, async () =>
            {
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 1_000_000);
                var rows = Enumerable.Range(1, 6).Select(i => WaitingSend(i, vault.Uid, Minter.Address, 0.001M)).ToList();
                var reads = new List<long>();
                StateData.SettleRowForTests = row =>
                {
                    reads.Add(VaultFigureReads.ReadsInScope);
                    if (row == rows[1])
                    {
                        var coin = Assert.Single(BtcAttestStore.CoinsOf(vault.Uid));
                        var previous = BtcAttestStore.Coin(coin.Outpoint);
                        coin.CreatedInHeight--;
                        BtcAttestStore.SaveCoin(coin, previous);
                    }
                    if (row == rows[2]) BtcAttestStore.SaveScript(BtcAttestStore.ScriptRowForVault(vault.Uid)!);
                    if (row == rows[3]) BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                    {
                        Ref = "waiting", SmartContractUID = vault.Uid, Requester = Minter.Address, State = VaultWithdrawalState.Waiting
                    });
                };
                Assert.True(await StateData.UpdateTreiFromReserve(rows, Globals.LastBlock));
                Assert.All(rows, row => Assert.Equal(ReserveTransactionStatus.Confirmed, SavedStatus(row)));
                // A coin changes all three. A key saved leaves the young sats, for it is not stranded; a withdrawal changes only the fees. The next ledger pair changes none.
                Assert.Equal(new long[] { 0, 3, 6, 8, 9, 9 }, reads);
            });

        [Fact]
        public async Task SettlementFigures_AnAwaitAndAThrowGiveTheOuterScopeBack()
        {
            using var outer = VaultFigureReads.Open(admission: true);
            var key = Guid.NewGuid().ToString("N");
            long Read(long value) => VaultFigureReads.Read("backing", key, 0, null, () => value);
            Assert.Equal(7, Read(7));
            try
            {
                using var settlement = VaultFigureReads.Open(settling: true);
                Assert.False(VaultFigureReads.InAdmission);
                Assert.Equal(8, Read(8));
                await Task.Yield();
                using var nested = VaultFigureReads.Open();
                Assert.Equal(8, Read(9));
                throw new System.IO.IOException("settling a row");
            }
            catch (System.IO.IOException ex) { Assert.Equal("settling a row", ex.Message); }
            Assert.True(VaultFigureReads.InAdmission);
            Assert.Equal(7, Read(10));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public Task SettlementFigures_AnOrdinaryBlockStillCountsTheLedgerWriteOfANewLock(bool off) =>
            WithSettlementRules(off, async () =>
            {
                var vault = await CreateVault(Tip + 1);
                await Deposit(vault.Script, 2_000_000);
                // A free coin under the retired key needs a sweep. An open lock raises its fee ceiling.
                Globals.VaultAccountingV3Height = Globals.SweepAndStepAgreeHeight = 1;
                var old = BtcAttestStore.ScriptRowForVault(vault.Uid)!;
                old.RetiredAtVfxHeight = Tip;
                BtcAttestStore.SaveScript(old);
                var address = NewTaprootAddress();
                BtcAttestStore.SaveScript(new VaultDepositScriptRow
                {
                    SmartContractUID = vault.Uid, Generation = old.Generation + 1, CreatedAtVfxHeight = Tip,
                    ScriptHex = ScriptOf(address).ToHex(), DepositAddress = address
                });
                using var block = VaultFigureReads.Open();
                var size = BtcCanonicalWithdrawal.VSize(1);
                Assert.Equal(size * BtcWithdrawals.SweepMaxFeeRate, BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip + 1));
                await Apply(Tip + 1, Transfer(vault.Uid, 0.001M), BridgeLock(vault.Uid, 0.002M), Transfer(vault.Uid, 0.003M));
                var reads = VaultFigureReads.ReadsInScope;
                Assert.Equal(size * BtcCanonicalWithdrawal.MaxFeeRate, BtcWithdrawals.SweepFeesAhead(vault.Uid, null, Tip));
                Assert.Equal(reads + 1, VaultFigureReads.ReadsInScope);
                Assert.Equal(0.002M, Assert.Single(VBTCBridgeLockState.OpenLocksOf(vault.Uid)).RemainingAmount);
                var after = SmartContractStateTrei.GetSmartContractState(vault.Uid)!;
                Assert.Equal(0.004M, VaultLedgerStore.Balance(after, _holder.Address));
                Assert.Equal(-0.006M, VaultLedgerStore.Balance(after, Minter.Address));
            });
    }
}
