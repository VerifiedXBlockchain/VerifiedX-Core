using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Look-ups a node makes again and again with a new value (a block's time, a vault, the tip, a payment) leave nothing in
    /// memory for each: the database keeps the text of every condition it has seen, so the value is given as a parameter.
    /// The checkpoints' and the snapshots' look-ups are tested beside theirs (CheckpointAccumulatorTests, StateSnapshotTests).
    /// </summary>
    [Collection("DbContextSequential")]
    public class StoreLookUpMemoryTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;

        public StoreLookUpMemoryTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"lookup_memory_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        [Fact]
        public async Task SettlingReserveRowsAtEachBlocksTime_LeavesNothingBehind()
        {
            var rows = ReserveTransactions.GetReserveTransactionsDb()!;
            rows.Insert(new ReserveTransactions { Id = Guid.NewGuid(), Hash = "later", ConfirmTimestamp = 1_000_000, ReserveTransactionStatus = ReserveTransactionStatus.Pending });
            await DbQueryTests.KeepsNothing(60, async i =>
            {
                Globals.LastBlock = new Block { Height = 10 + i, Timestamp = 1_000 + i * 12 };
                await ReserveService.Run();
            });
            Assert.Equal(ReserveTransactionStatus.Pending, rows.FindAll().Single().ReserveTransactionStatus);
            Assert.Single(ReserveTransactions.DueRows(rows, 1_000_001));
        }

        [Fact]
        public async Task AskingForTheLocksOfManyVaults_LeavesNothingBehind()
        {
            VBTCBridgeLockState.GetCollection().Insert(new VBTCBridgeLockState { LockId = "lock", SmartContractUID = "vault:5", OwnerAddress = "xA" });
            await DbQueryTests.KeepsNothing(60, i =>
            {
                Assert.Equal(i == 5, VBTCBridgeLockState.AnyOfVault($"vault:{i}"));
                Assert.Equal(i == 5 ? 1 : 0, VBTCBridgeLockState.OpenLocksOf($"vault:{i}").Count);
            });
        }

        [Fact]
        public async Task AskingWhichExitsCanStillGiveBackAtEachTip_LeavesNothingBehind()
        {
            await DbQueryTests.KeepsNothing(60, i =>
            {
                BtcAttestStore.SaveMeta(new AttestationMetaRow { TipHeight = 900_000 + i });
                Assert.Empty(VBTCBridgeLockState.DrawnByReversibleExits("vault:1", 100));
            });
        }

        [Fact]
        public async Task LookingForARequestInTheBlocksBelowAHeight_LeavesNothingBehind()
        {
            BlockchainData.GetBlocks().InsertSafe(new Block { Height = 400, Hash = "block-400", PrevHash = "block-399", Transactions = new List<Transaction>() });
            await DbQueryTests.KeepsNothing(60, i => Assert.Null(VBTCWithdrawalStoreRebuildService.TryRecoverRequestRowFromChain("no-such-request", 500 + i)));
        }

        /// <summary>What the settling Bitcoin transaction paid the companion: its own outputs held there, no other's.</summary>
        [Fact]
        public async Task WhatAWithdrawalPaidTheCompanion_IsReadFromItsTransactionsOutputs_AndLeavesNothingBehind()
        {
            static string Txid(int i) => i.ToString("x").PadLeft(64, 'a');
            void Coin(string outpoint, string vault, long sats, VaultCoinStatus status) =>
                BtcAttestStore.Db.GetCollection<VaultCoinRow>(BtcAttestStore.Coins).Insert(new VaultCoinRow { Outpoint = outpoint, SmartContractUID = vault, ValueSats = sats, Status = status });
            for (var i = 0; i < 63; i++)
            {
                Coin(Txid(i) + ":0", "companion:1", 1_000 + i, VaultCoinStatus.Unspent);
                BtcAttestStore.SaveWithdrawal(new VaultWithdrawalRow
                {
                    Ref = BtcWithdrawals.RefOf($"request-{i}", "s3c:1"), SmartContractUID = "s3c:1", RequestHash = $"request-{i}",
                    State = VaultWithdrawalState.Settled, SettledTxid = Txid(i).ToUpperInvariant(),
                });
            }
            Coin(Txid(7) + ":1", "companion:1", 50_000, VaultCoinStatus.Pinned);
            Coin(Txid(7) + ":2", "companion:1", 700_000, VaultCoinStatus.Spent);
            Coin(Txid(7) + ":3", "s3c:1", 9_000_000, VaultCoinStatus.Unspent);

            await DbQueryTests.KeepsNothing(60, i => Assert.Equal((1_000 + i + (i == 7 ? 50_000 : 0)) / 100_000_000M,
                S3CAutoBridgeService.WithdrawalPaidToCompanion("companion:1", "s3c:1", $"request-{i}")));
            Assert.Equal(0M, S3CAutoBridgeService.WithdrawalPaidToCompanion("companion:1", "s3c:1", "no-such-request"));
        }
    }
}
