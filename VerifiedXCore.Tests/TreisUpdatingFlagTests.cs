using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Services;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// AddBlock waits while Globals.TreisUpdating is set, so UpdateTreis must clear it however the apply ends.
    /// </summary>
    [Collection("DbContextSequential")]
    public class TreisUpdatingFlagTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly bool _priorFlag;

        public TreisUpdatingFlagTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"tuf_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            _priorFlag = Globals.TreisUpdating;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
        }

        public void Dispose()
        {
            Globals.TreisUpdating = _priorFlag;
            StateWriteContext.Clear();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        [Fact]
        public async Task ApplyThatThrows_StillClearsTreisUpdating()
        {
            // A block with no transaction list makes the apply throw part-way through.
            var block = new Block { Height = 5, StateRoot = "sr", Transactions = null! };

            await Assert.ThrowsAnyAsync<Exception>(() => StateData.UpdateTreis(block));
            Assert.False(Globals.TreisUpdating);
        }

        [Fact]
        public async Task AnApplyThatThrows_AfterTheBlockIsCommitted_CountsAsIncomplete()
        {
            // Block validation applies a committed block through this: a throw is an incomplete apply (false), which the
            // caller flags, instead of escaping to a catch that only logged.
            var block = new Block { Height = 5, StateRoot = "sr", Transactions = null! };

            Assert.False(await BlockValidatorService.ApplyStateAsync(block));
            Assert.False(Globals.TreisUpdating);
            Assert.True(await BlockValidatorService.ApplyStateAsync(new Block { Height = 6, StateRoot = "sr", Transactions = new List<Transaction>() }));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AStorageFaultInOneTransaction_IsReportedAsAFailedStep_ADataFaultIsNot(bool storageFault)
        {
            var prior = StateData.BlockStartFailedAtHeight;
            try
            {
                StateData.BlockStartFailedAtHeight = -1;
                StateData.TxApplyForTests = _ => throw (storageFault ? new System.IO.IOException("disk") : new InvalidOperationException("what the transaction says"));
                var block = new Block { Height = 7, StateRoot = "sr", Transactions = new List<Transaction> { new Transaction { Hash = "t", FromAddress = "xA", ToAddress = "xB", Amount = 1M } } };

                // A storage fault leaves this node without what the block wrote: the apply is incomplete. A throw caused by
                // what the transaction says happens on every node alike, so the apply is as complete as anywhere else.
                Assert.Equal(!storageFault, await StateData.UpdateTreis(block));

                Assert.Equal(storageFault ? 7 : -1, StateData.BlockStartFailedAtHeight);
            }
            finally
            {
                StateData.TxApplyForTests = null;
                StateData.BlockStartFailedAtHeight = prior;
            }
        }

        /// <summary>
        /// A transaction's apply that throws for its data does not make the block's apply incomplete: an integer too large
        /// for a later conversion (an OverflowException the step's own filter did not list) left every node's state marked
        /// unfinished, so no node signed the next block. Faults of the node or its environment still do.
        /// </summary>
        [Theory]
        [InlineData("overflow", true)]
        [InlineData("format", true)]
        [InlineData("io", false)]
        [InlineData("node-state", false)]
        [InlineData("http", false)]
        [InlineData("cancelled", false)]
        public async Task OnlyAFaultOfTheNodeOrItsEnvironment_MakesTheApplyIncomplete(string fault, bool applied)
        {
            Exception Fault() => fault switch
            {
                "overflow" => new OverflowException("Value was either too large or too small for an Int32."),
                "format" => new FormatException("what the transaction says"),
                "io" => new System.IO.IOException("disk"),
                "node-state" => new NodeStateFaultException("this node lost a row"),
                "http" => new System.Net.Http.HttpRequestException("no answer"),
                _ => new OperationCanceledException(),
            };
            var prior = StateData.BlockStartFailedAtHeight;
            try
            {
                StateData.BlockStartFailedAtHeight = -1;
                StateData.TxApplyForTests = _ => throw Fault();
                var block = new Block { Height = 8, StateRoot = "sr", Transactions = new List<Transaction> { new Transaction { Hash = "t8", FromAddress = "xA", ToAddress = "xB", Amount = 1M } } };

                Assert.Equal(applied, await StateData.UpdateTreis(block));
                Assert.Equal(applied, await BlockValidatorService.ApplyStateAsync(new Block { Height = 9, StateRoot = "sr", Transactions = new List<Transaction> { new Transaction { Hash = "t9", FromAddress = "xA", ToAddress = "xB", Amount = 1M } } }));
            }
            finally
            {
                StateData.TxApplyForTests = null;
                StateData.BlockStartFailedAtHeight = prior;
            }
        }

        /// <summary>
        /// An account row of this node's store that no longer reads is a fault of this node, not of the transaction that
        /// touches it: the read throws as one, and the block's apply is incomplete, though a throw the transaction's own data
        /// causes is not. A key too long for any row to carry reads as no account.
        /// </summary>
        [Fact]
        public async Task AnAccountRowThatNoLongerReads_IsAFaultOfThisNode_NotOfTheTransaction()
        {
            DbContext.DB_AccountStateTrei.GetCollection(DbContext.RSRV_ASTATE_TREI)
                .Insert(new LiteDB.BsonDocument { ["Key"] = "xDamaged", ["Balance"] = "not a number", ["Nonce"] = 0 });

            Assert.Throws<NodeStateFaultException>(() => StateData.GetSpecificAccountStateTrei("xDamaged"));
            Assert.Null(StateData.GetSpecificAccountStateTrei(new string('x', 2_000)));

            var block = new Block { Height = 10, StateRoot = "sr", Transactions = new List<Transaction> { new Transaction { Hash = "t10", FromAddress = "xA", ToAddress = "xDamaged", Amount = 1M } } };
            Assert.False(await StateData.UpdateTreis(block));
        }

        /// <summary>
        /// A stored row that no longer reads back into its class is a fault of this node, whichever reader meets it: its
        /// exception came from the store's decoding. Inside a block's apply the block is then incomplete; taken for the
        /// transaction's own fault, the step counted as done though its write was skipped. The same exception type thrown for
        /// a transaction's data is still the transaction's fault.
        /// </summary>
        [Fact]
        public async Task AStateRowThatNoLongerReads_IsAFaultOfThisNode_AtAnyReader()
        {
            DbContext.DB_SmartContractStateTrei.GetCollection(DbContext.RSRV_SCSTATE_TREI)
                .Insert(new LiteDB.BsonDocument { ["SmartContractUID"] = "damaged:uid", ["Nonce"] = "not a number" });
            var thrown = Record.Exception(() => SmartContractStateTrei.GetSmartContractState("damaged:uid"));
            Assert.NotNull(thrown);
            Assert.True(StateData.IsNodeLocalFault(thrown));
            Assert.False(StateData.IsTransactionDataFault(thrown));
            Assert.True(StateData.IsTransactionDataFault(new FormatException("what the transaction says")));

            var prior = StateData.BlockStartFailedAtHeight;
            try
            {
                StateData.TxApplyForTests = _ => SmartContractStateTrei.GetSmartContractState("damaged:uid");
                var block = new Block { Height = 11, StateRoot = "sr", Transactions = new List<Transaction> { new Transaction { Hash = "t11", FromAddress = "xA", ToAddress = "xB", Amount = 1M } } };
                Assert.False(await StateData.UpdateTreis(block));
            }
            finally
            {
                StateData.TxApplyForTests = null;
                StateData.BlockStartFailedAtHeight = prior;
            }

        }

        /// <summary>
        /// A step whose own catch answers for a stored row that no longer decodes (as a rule's catch-all does) does not hide it:
        /// the fault is noted where it is thrown, so a judgement watching for this node's faults (VerifyTX) reaches no verdict
        /// and the block's apply is incomplete. A data fault swallowed the same way is still nobody's.
        /// </summary>
        [Fact]
        public async Task AStoreDecodeFailureACatchSwallows_IsStillAFaultOfThisNode()
        {
            DbContext.DB_SmartContractStateTrei.GetCollection(DbContext.RSRV_SCSTATE_TREI)
                .Insert(new LiteDB.BsonDocument { ["SmartContractUID"] = "swallowed:uid", ["Nonce"] = "not a number" });
            static void ReadAndSwallow() { try { SmartContractStateTrei.GetSmartContractState("swallowed:uid"); } catch (Exception) { } }
            static void DataFaultSwallowed() { try { throw new FormatException("what the transaction says"); } catch (Exception) { } }

            using (var watch = NodeStateFaultException.Watching())
            {
                DataFaultSwallowed();
                Assert.Null(watch.Seen);
                ReadAndSwallow();
                Assert.NotNull(watch.Seen);
            }

            var prior = StateData.BlockStartFailedAtHeight;
            try
            {
                StateData.TxApplyForTests = _ => DataFaultSwallowed();
                Assert.True(await StateData.UpdateTreis(new Block { Height = 12, StateRoot = "sr", Transactions = new List<Transaction> { new Transaction { Hash = "t12", FromAddress = "xA", ToAddress = "xB", Amount = 1M } } }));
                StateData.TxApplyForTests = _ => ReadAndSwallow();
                Assert.False(await StateData.UpdateTreis(new Block { Height = 13, StateRoot = "sr", Transactions = new List<Transaction> { new Transaction { Hash = "t13", FromAddress = "xA", ToAddress = "xB", Amount = 1M } } }));
            }
            finally
            {
                StateData.TxApplyForTests = null;
                StateData.BlockStartFailedAtHeight = prior;
            }
        }

        /// <summary>
        /// Validation reaches no verdict on a transaction whose rule meets a stored row that no longer decodes, though the rule's
        /// own catch answers for it (the vBTC transfer's check refuses whatever it catches): the transaction is neither refused
        /// for its data nor its block for its contents. The same transfer naming a contract with no row is refused as before.
        /// </summary>
        [Fact]
        public async Task ValidationReachesNoVerdict_OnATransactionWhoseRuleMeetsADamagedRow()
        {
            var key = new VerifiedXCore.EllipticCurve.PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            var from = AccountData.GetHumanAddress(pub);
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = from, Balance = 100M, Nonce = 0 });
            DbContext.DB_SmartContractStateTrei.GetCollection(DbContext.RSRV_SCSTATE_TREI)
                .Insert(new LiteDB.BsonDocument { ["SmartContractUID"] = "damaged:vault", ["Nonce"] = "not a number" });
            Transaction Transfer(string uid)
            {
                var tx = new Transaction
                {
                    Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), FromAddress = from, ToAddress = from, Amount = 0M, Fee = 0.00001M, Nonce = 0,
                    TransactionType = TransactionType.VBTC_V2_TRANSFER,
                    Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { Function = "TransferVBTCV2()", ContractUID = uid, ToAddress = from, Amount = 0.0001M }),
                };
                tx.Build();
                tx.Signature = SignatureService.CreateSignature(tx.Hash, key, pub);
                return tx;
            }

            await Assert.ThrowsAsync<NodeStateFaultException>(() => TransactionValidatorService.VerifyTX(Transfer("damaged:vault")));
            var (ok, _) = await TransactionValidatorService.VerifyTX(Transfer("no:such:vault"));
            Assert.False(ok);
        }

        /// <summary>
        /// A write the *Safe wrappers swallow inside a block's apply: on a collection of the state and from this node's
        /// storage it makes the apply incomplete; a throw the transaction's data could cause, or one on a collection that
        /// is not state, changes nothing.
        /// </summary>
        private static async Task<(bool Applied, long FailedAt)> ApplyWithSwallowedWrite(Action? write, long height)
        {
            var prior = StateData.BlockStartFailedAtHeight;
            try
            {
                StateData.BlockStartFailedAtHeight = -1;
                StateData.TxApplyForTests = _ => write?.Invoke();
                var block = new Block { Height = height, StateRoot = "sr", Transactions = new List<Transaction> { new Transaction { Hash = $"t{height}", FromAddress = "xA", ToAddress = "xB", Amount = 1M } } };
                var applied = await StateData.UpdateTreis(block);
                return (applied, StateData.BlockStartFailedAtHeight);
            }
            finally
            {
                StateData.TxApplyForTests = null;
                StateData.BlockStartFailedAtHeight = prior;
            }
        }

        [Fact]
        public async Task AStorageFaultSwallowedOnAStateCollection_MakesTheApplyIncomplete()
        {
            var (applied, failedAt) = await ApplyWithSwallowedWrite(
                () => StateData.GetAccountStateTrei().Command<bool, AccountStateTrei>(() => throw new IOException("disk")), 8);
            Assert.False(applied);
            Assert.Equal(8, failedAt);
        }

        [Fact]
        public async Task ADataFault_OrAFaultOffTheStateCollections_ChangesNothing()
        {
            var baseline = await ApplyWithSwallowedWrite(null, 9);

            var dataFault = await ApplyWithSwallowedWrite(
                () => StateData.GetAccountStateTrei().Command<bool, AccountStateTrei>(() => throw new InvalidOperationException("what the transaction says")), 10);
            Assert.Equal(baseline.Applied, dataFault.Applied);
            Assert.Equal(-1, dataFault.FailedAt);

            var offList = await ApplyWithSwallowedWrite(
                () => DbContext.DB_AccountStateTrei.GetCollection("some_other_collection").Command<bool, LiteDB.BsonDocument>(() => throw new IOException("disk")), 11);
            Assert.Equal(baseline.Applied, offList.Applied);
            Assert.Equal(-1, offList.FailedAt);
        }

        [Fact]
        public async Task AnIntegrityFaultSwallowedOnAContractUpdate_MakesTheApplyIncomplete()
        {
            // An unwatched vault's ledger is written through SmartContractStateTrei.UpdateSmartContract (UpdateSafe); LiteDB's
            // page-integrity check fails as a plain Exception, which the wrapper swallows.
            var (applied, failedAt) = await ApplyWithSwallowedWrite(
                () => DbContext.DB_SmartContractStateTrei.GetCollection<SmartContractStateTrei>(DbContext.RSRV_SCSTATE_TREI)
                    .Command<bool, SmartContractStateTrei>(() => throw new Exception(StateData.LiteDbEnsurePrefix + "page type must be data page")), 13);
            Assert.False(applied);
            Assert.Equal(13, failedAt);
        }

        [Fact]
        public async Task AStorageFaultSwallowedOnTheShieldedPool_MakesTheApplyIncomplete()
        {
            var (applied, failedAt) = await ApplyWithSwallowedWrite(
                () => VerifiedXCore.Privacy.PrivacyDbContext.Nullifiers().Command<bool, VerifiedXCore.Models.Privacy.NullifierRecord>(() => throw new IOException("disk")), 12);
            Assert.False(applied);
            Assert.Equal(12, failedAt);
        }

        /// <summary>Reserve settlement runs outside UpdateTreis and counts the same faults on its own.</summary>
        private static async Task<bool> SettleWithSwallowedWrite(Action write)
        {
            var row = new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = $"r{Guid.NewGuid():N}", FromAddress = "xRBXsender", ToAddress = "xB", Amount = 1M, Height = 20,
                ConfirmTimestamp = 1, TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
            };
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(row);
            try
            {
                StateData.SettleRowForTests = _ => write();
                return await StateData.UpdateTreiFromReserve(new List<ReserveTransactions> { row }, new Block { Height = 21, Timestamp = 100 });
            }
            finally { StateData.SettleRowForTests = null; }
        }

        [Fact]
        public async Task ReserveSettlement_AStorageFaultSwallowedOnTheState_MarksItIncomplete()
        {
            Assert.False(await SettleWithSwallowedWrite(() => StateData.GetAccountStateTrei().Command<bool, AccountStateTrei>(() => throw new IOException("disk"))));
            Assert.True(StateTreiStatusService.NeedsRepair());
        }

        [Fact]
        public async Task ReserveSettlement_ADataFault_MarksNothing()
        {
            Assert.True(await SettleWithSwallowedWrite(() => StateData.GetAccountStateTrei().Command<bool, AccountStateTrei>(() => throw new InvalidOperationException("what the row says"))));
            Assert.False(StateTreiStatusService.NeedsRepair());
        }

        /// <summary>
        /// The wallet's own record of a vault is on some nodes only: one refused for its size leaves the block, or the reserve
        /// settlement, applied in full, as on a node that has none. A fault of the disk on it counts, and so does a refusal for
        /// size on a row of the chain's in the same database.
        /// </summary>
        [Fact]
        public async Task TheWalletsRecordOfAVault_RefusedForItsSize_LeavesTheBlockAndTheSettlementApplied_ADiskFaultDoesNot()
        {
            static Exception TooLarge() => new LiteDB.LiteException(0, "Document size exceed 1 limit");
            static Action OnTheWalletsRecord(Func<Exception> fault) => () => DbContext.DB_vBTC.GetCollection<VerifiedXCore.Bitcoin.Models.VBTCContractV2>(DbContext.RSRV_VBTC_V2_CONTRACTS)
                .Command<bool, VerifiedXCore.Bitcoin.Models.VBTCContractV2>(() => throw fault());
            static Action OnTheChainsRow(Func<Exception> fault) => () => DbContext.DB_vBTC.GetCollection<VerifiedXCore.Bitcoin.Models.VBTCValidator>(DbContext.RSRV_VBTC_V2_VALIDATORS)
                .Command<bool, VerifiedXCore.Bitcoin.Models.VBTCValidator>(() => throw fault());
            static Exception Disk() => new IOException("disk");

            Assert.Equal((true, -1), await ApplyWithSwallowedWrite(OnTheWalletsRecord(TooLarge), 14));
            Assert.Equal((true, -1), await ApplyWithSwallowedWrite(OnTheWalletsRecord(() => new InvalidOperationException("not written", TooLarge())), 14));
            Assert.True(await SettleWithSwallowedWrite(OnTheWalletsRecord(TooLarge)));
            Assert.False(StateTreiStatusService.NeedsRepair());

            Assert.Equal((false, 15), await ApplyWithSwallowedWrite(OnTheChainsRow(TooLarge), 15));
            Assert.Equal((false, 16), await ApplyWithSwallowedWrite(OnTheWalletsRecord(Disk), 16));
            Assert.False(await SettleWithSwallowedWrite(OnTheWalletsRecord(Disk)));
            Assert.True(StateTreiStatusService.NeedsRepair());
        }

        [Fact]
        public async Task NormalApply_ReturnsTrue_AndClearsTreisUpdating()
        {
            var block = new Block { Height = 5, StateRoot = "sr", Transactions = new List<Transaction>() };

            Assert.True(await StateData.UpdateTreis(block));
            Assert.False(Globals.TreisUpdating);
        }
    }
}
