using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using LiteDB;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The store keeps its read and write buffers in a pool, eight of each size class. One it makes with none left has the full size of its
    /// class: made of just the length asked for, and kept, it was too short for the next longer text, which was neither written nor read.
    /// And whatever its engine throws at a read or a write is a fault of this node, of any type, unless it refuses what is to be written.
    /// </summary>
    public partial class StoreBufferPoolTests : MembershipChainTestBase
    {
        private readonly bool _api = Startup.APIEnabled;
        private readonly long _startFailed = StateData.BlockStartFailedAtHeight;

        public override void Dispose()
        {
            StateData.TxApplyForTests = null;
            StateData.SettleRowForTests = null;
            SignatureService.BeforeVerifyForTests = null;
            BlockValidatorService.BlockGuardForTests = null;
            StateData.BlockStartFailedAtHeight = _startFailed;
            Startup.APIEnabled = _api;
            base.Dispose();
        }

        private static SmartContractStateTrei Contract(int n, int chars) =>
            new() { SmartContractUID = $"7e{n:x30}:1", ContractData = new string('x', chars), MinterAddress = "xA", OwnerAddress = "xA" };

        private static int CharsHeld(int n) => SmartContractStateTrei.GetSmartContractState(Contract(n, 0).SmartContractUID)?.ContractData.Length ?? 0;

        // ── The pool ─────────────────────────────────────────────────────────────────────────────

        private static readonly Type Pool = typeof(LiteDatabase).Assembly.GetType("LiteDB.Engine.BufferPool")!;
        private static byte[] Rent(int bytes) => (byte[])Pool.GetMethod("Rent")!.Invoke(null, new object[] { bytes })!;
        private static void Return(byte[] buffer) => Pool.GetMethod("Return")!.Invoke(null, new object[] { buffer });

        /// <summary>The next buffer the store takes for a text of so many bytes is one byte too short, until disposed or used.</summary>
        private sealed class TooShort : IDisposable
        {
            private readonly int _bytes;
            public TooShort(int bytes)
            {
                _bytes = bytes;
                Rent(bytes); // room for it
                Return(new byte[bytes - 1]);
            }

            public void Dispose()
            {
                foreach (var whole in Enumerable.Range(0, 9).Select(_ => Rent(_bytes)).ToList().Where(b => b.Length >= _bytes)) Return(whole);
            }
        }

        [Fact]
        public void ABufferMadeWithNoneLeft_HasTheFullSizeOfItsClass()
        {
            for (var full = 16; full <= 1 << 20; full *= 2)
            {
                var taken = Enumerable.Range(0, 9).Select(_ => Rent(full / 2 + 1)).ToList();
                Assert.All(taken, b => Assert.Equal(full, b.Length));
                taken.ForEach(Return);
            }
            Assert.Equal((1 << 20) + 1, Rent((1 << 20) + 1).Length); // of no class: made for each, and not kept
        }

        [Fact]
        public async Task AfterManyReadsOfALongTextAtOnce_ALongerOneIsStillWrittenAndRead()
        {
            await Start();
            Startup.APIEnabled = true;
            using var api = new TestServer(new WebHostBuilder().UseStartup<Startup>());
            SmartContractStateTrei.SaveSmartContract(Contract(1, 140_000));
            SmartContractStateTrei.SaveSmartContract(Contract(2, 250_000)); // of the same size class
            using var lost = new DbExtensions.FailureScope(StateData.IsNodeLocalFault, StateData.StateCollections()); // as a block's apply watches its writes
            for (var round = 0; round < 8; round++)
            {
                await Task.WhenAll(Enumerable.Range(0, 60).Select(_ => Task.Run(async () =>
                {
                    using var client = api.CreateClient();
                    for (var i = 0; i < 4; i++) { using var a = await client.GetAsync("/scapi/SCV1/GetSmartContractsState/" + Contract(1, 0).SmartContractUID); }
                })));
                Assert.Equal(250_000, CharsHeld(2));
                SmartContractStateTrei.SaveSmartContract(Contract(10 + round, 250_000));
                Assert.Equal(250_000, CharsHeld(10 + round));
            }
            Assert.Equal(0, lost.Count);
        }

        /// <summary>A sorted query takes a buffer of the largest class for as long as it is open, whatever it sorts.</summary>
        [Fact]
        public async Task AfterMoreSortedQueriesAtOnceThanThePoolHasBuffers_ALongTextIsStillWrittenAndRead()
        {
            await Start();
            var rows = DbContext.DB_SmartContractStateTrei.GetCollection("rows_of_buffer_tests");
            rows.InsertBulk(Enumerable.Range(1, 3).Select(i => new BsonDocument { ["_id"] = i, ["a"] = -i }));
            var open = Enumerable.Range(0, 9).Select(_ =>
            {
                var sorted = rows.Query().OrderBy("a").ToEnumerable().GetEnumerator();
                Assert.True(sorted.MoveNext());
                return sorted;
            }).ToList();
            open.Take(7).ToList().ForEach(q => q.Dispose());
            open[8].Dispose(); // the one with none left: its buffer is the next one taken
            open[7].Dispose();

            SmartContractStateTrei.SaveSmartContract(Contract(1, 900_000));
            Assert.Equal(900_000, CharsHeld(1));
        }

        // ── What the engine throws ───────────────────────────────────────────────────────────────

        /// <summary>A write or a read the engine fails at leaves a block's apply incomplete, whoever caught it there.</summary>
        [Theory]
        [InlineData("write")]
        [InlineData("read")]
        [InlineData("read, swallowed")]
        [InlineData("write refused for its content")]
        [InlineData("none")]
        public async Task AnApplyStepTheEngineFailsAt_MakesTheApplyIncomplete(string step)
        {
            await Start();
            SmartContractStateTrei.SaveSmartContract(Contract(1, 200_000));
            var contracts = SmartContractStateTrei.GetSCST();
            StateData.TxApplyForTests = _ =>
            {
                if (step == "none") return;
                if (step == "write refused for its content") // its id is there already: refused on every node alike
                {
                    var again = Contract(3, 10);
                    again.Id = SmartContractStateTrei.GetSmartContractState(Contract(1, 0).SmartContractUID).Id;
                    contracts.InsertSafe(again);
                    return;
                }
                using var pool = new TooShort(200_000);
                if (step == "write") contracts.InsertSafe(Contract(2, 200_000));
                else if (step == "read") CharsHeld(1);
                else Assert.ThrowsAny<ArgumentException>(() => CharsHeld(1));
            };
            StateData.BlockStartFailedAtHeight = -1;

            var applied = await StateData.UpdateTreis(new VfxBlock { Height = 7, StateRoot = "sr", Transactions = new List<VfxTx> { new() { Hash = "t", FromAddress = "xA", ToAddress = "xB", Amount = 1M } } });

            var whole = step is "none" or "write refused for its content";
            Assert.Equal(whole, applied);
            Assert.Equal(whole ? -1 : 7, StateData.BlockStartFailedAtHeight);
            Assert.Equal(0, CharsHeld(2));
        }

        /// <summary>
        /// As above, for what a block writes after its transactions: the world record and the pools whose hash it carries. The step answers for
        /// a failed read by writing nothing, so no write fails, and the block counted as applied in full.
        /// </summary>
        [Theory]
        [InlineData("none")]
        [InlineData("the world record")]
        [InlineData("a shielded pool")]
        public async Task AReadTheEngineFailsAtAfterTheTransactions_MakesTheApplyIncomplete(string which)
        {
            await Start();
            var prior = StateData.StateAppliedThrough;
            try
            {
                async Task<bool> Apply(long height) =>
                    await StateData.UpdateTreis(new VfxBlock { Height = height, StateRoot = $"root{height}", Transactions = new List<VfxTx> { new() { Hash = $"t{height}", FromAddress = "xA", ToAddress = "xB", Amount = 1M } } });
                VerifiedXCore.Privacy.PrivacyDbContext.PoolState().Insert(new VerifiedXCore.Models.Privacy.ShieldedPoolState { AssetType = "VFX" });
                StateData.NoteStateAppliedThrough(5);
                Assert.True(await Apply(6));
                Assert.NotEmpty(WorldTrei.GetWorldTreiRecord().ShieldedStateRoot);
                if (which == "the world record") DamageOnDisk(DbContext.RSRV_DB_WSTATE_TREI, DbContext.RSRV_WSTATE_TREI, WorldTrei.GetWorldTreiRecord().Id);
                if (which == "a shielded pool")
                    DamageOnDisk(DbContext.RSRV_DB_PRIVACY, VerifiedXCore.Privacy.PrivacyDbContext.PRIV_POOL_STATE, VerifiedXCore.Privacy.PrivacyDbContext.PoolState().FindAll().Single().Id);
                StateData.BlockStartFailedAtHeight = -1;

                Assert.Equal(which == "none", await Apply(7));
                Assert.Equal(which == "none" ? -1 : 7, StateData.BlockStartFailedAtHeight);
                Assert.Equal(which == "none" ? 7 : 6, StateData.StateAppliedThrough);
            }
            finally { StateData.NoteStateAppliedThrough(prior); }
        }

        /// <summary>And for a reserve payment that falls due, which is settled outside a block's apply.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AReadTheEngineFailsAtInASettlement_MarksTheStateIncomplete(bool fails)
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            SmartContractStateTrei.SaveSmartContract(Contract(1, 200_000));
            var due = new ReserveTransactions
            {
                Id = Guid.NewGuid(), Hash = "due", FromAddress = "xRBXsender", ToAddress = "xB", Amount = 1M, Height = 20, ConfirmTimestamp = 1,
                TransactionType = TransactionType.TX, ReserveTransactionStatus = ReserveTransactionStatus.Pending,
            };
            ReserveTransactions.GetReserveTransactionsDb()!.Insert(due);
            StateData.SettleRowForTests = _ =>
            {
                if (!fails) return;
                using var pool = new TooShort(200_000);
                Assert.ThrowsAny<ArgumentException>(() => CharsHeld(1)); // and the step goes on
            };
            Assert.Equal(!fails, await StateData.UpdateTreiFromReserve(new List<ReserveTransactions> { due }, new VfxBlock { Height = 21, Timestamp = 100 }));
            Assert.Equal(fails, StateTreiStatusService.NeedsRepair());
        }

        private VfxTx Mint(string uid)
        {
            var by = Casters[0];
            var tx = new VfxTx
            {
                FromAddress = by.Address, ToAddress = by.Address, TransactionType = TransactionType.NFT_MINT, Timestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), Nonce = 0,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = VbtcTestContracts.BuildContractData(uid, by.Address, null), MD5List = "NA" } }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Key, by.Pub);
            return tx;
        }

        /// <summary>
        /// A read the engine fails at while a block is judged, in a transaction's rules or in the block's own guards, is no verdict on it,
        /// whatever a catch on the way made of it.
        /// </summary>
        [Theory]
        [InlineData("rules", false)]
        [InlineData("rules, swallowed", false)]
        [InlineData("rules, swallowed", true)]
        [InlineData("guard, swallowed", false)]
        public async Task AReadTheEngineFailsAt_IsNoVerdictOnABlock(string where, bool forTask)
        {
            await Start();
            SmartContractStateTrei.SaveSmartContract(Contract(1, 200_000));
            var block = Relayed(NextBlock(null, null, Mint($"9e{1:x30}:1")));
            var (counted, tip) = (BlockValidatorService.ConsecutiveTxFailures, Tip);
            async Task<bool> Judge()
            {
                try { return forTask ? await BlockValidatorService.ValidateBlockForTask(block, true) : await BlockValidatorService.ValidateBlock(block, false); }
                catch (NodeStateFaultException) { return false; } // no verdict
            }
            var asked = 0;
            void Read()
            {
                asked++;
                using var pool = new TooShort(200_000);
                if (where == "rules") CharsHeld(1);
                else Assert.ThrowsAny<ArgumentException>(() => CharsHeld(1));
            }
            var signatures = 0;
            if (where == "guard, swallowed") BlockValidatorService.BlockGuardForTests = _ => { Read(); return null; };
            else SignatureService.BeforeVerifyForTests = () => { if (Interlocked.Increment(ref signatures) > 1) Read(); }; // the first is the block's own
            Assert.False(await Judge());
            Assert.True(asked > 0);
            Assert.Equal(tip, Tip);
            Assert.False(BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash));
            Assert.Equal(counted, BlockValidatorService.ConsecutiveTxFailures);

            SignatureService.BeforeVerifyForTests = null;
            BlockValidatorService.BlockGuardForTests = null;
            Assert.True(await Judge());
        }

        /// <summary>
        /// What the engine throws at a query is noted as it is thrown, of any type (a damaged row here, of a type no other rule names) and
        /// whoever catches it. At a write only the write's own caller hears of it.
        /// </summary>
        [Fact]
        public void AQueryTheEngineFailsAt_IsNotedWhoeverCatchesIt()
        {
            var made = new MemoryStream();
            using (var store = new LiteDatabase(made)) store.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1, ["marked"] = "x" });
            var bytes = made.ToArray();
            var type = bytes.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes("marked")) - 1;
            Assert.Equal(2, bytes[type]); // a text
            bytes[type] = 0x55; // nothing there is
            var file = new MemoryStream();
            file.Write(bytes);
            using var db = new LiteDatabase(file);

            using (var watch = NodeStateFaultException.Watching())
            {
                var thrown = Assert.Throws<NotSupportedException>(() => db.GetCollection("rows").FindAll().ToList());
                Assert.True(StateData.IsNodeLocalFault(thrown));
                Assert.True(watch.StoreFailed);
                Assert.Same(thrown, watch.Seen?.InnerException);
            }
            using (var watch = NodeStateFaultException.Watching())
            using (new TooShort(200_000))
            {
                var lost = Assert.ThrowsAny<ArgumentException>(() => db.GetCollection("others").Insert(new BsonDocument { ["_id"] = 1, ["text"] = new string('x', 200_000) }));
                Assert.True(StateData.IsNodeLocalFault(lost));
                Assert.Null(watch.Seen);
            }
        }

        // ── What this node keeps for itself ──────────────────────────────────────────────

        /// <summary>
        /// Damages one stored row on the disk, so that the store's engine fails at it from here on, and opens the store again. With
        /// <paramref name="page"/> the page the row is in is gone, so that no other row can be written in its place either.
        /// </summary>
        internal static void DamageOnDisk(string file, string collection, BsonValue id, bool page = false)
        {
            var store = typeof(DbContext).GetProperty(file switch
            {
                DbContext.RSRV_DB_ASTATE_TREI => nameof(DbContext.DB_AccountStateTrei),
                DbContext.RSRV_DB_WALLET_NAME => nameof(DbContext.DB_Wallet),
                DbContext.RSRV_DB_VBTC => nameof(DbContext.DB_vBTC),
                DbContext.RSRV_DB_WSTATE_TREI => nameof(DbContext.DB_WorldStateTrei),
                DbContext.RSRV_DB_PRIVACY => nameof(DbContext.DB_Privacy),
                DbContext.RSRV_DB_BTC_ATTEST => nameof(DbContext.DB_BtcAttest),
                _ => nameof(DbContext.DB_Config),
            })!;
            var db = (LiteDatabase)store.GetValue(null)!;
            var rows = db.GetCollection(collection);
            var row = rows.FindById(id) ?? new BsonDocument { ["_id"] = id };
            row["marked"] = "x";
            rows.Upsert(row);
            db.Dispose(); // written through to the file
            var path = VerifiedXCore.Utilities.GetPathUtility.GetDatabasePath() + file;
            var bytes = File.ReadAllBytes(path);
            var mark = new byte[] { 2 }.Concat(System.Text.Encoding.ASCII.GetBytes("marked\0")).ToArray(); // a text, by this name
            var damaged = 0;
            for (int at; (at = bytes.AsSpan().IndexOf(mark)) >= 0; damaged++)
                if (page) bytes.AsSpan(at / 8192 * 8192, 8192).Clear();
                else bytes[at] = 0x55; // of no type there is
            Assert.True(damaged > 0);
            File.WriteAllBytes(path, bytes);
            db = new LiteDatabase(new StoreRoom(new LiteDB.Engine.LiteEngine(new LiteDB.Engine.EngineSettings { Filename = path })), db.Mapper);
            store.SetValue(null, db);
            if (page) Assert.ThrowsAny<Exception>(() => db.GetCollection(collection).Upsert(new BsonDocument { ["_id"] = id }));
            else Assert.Throws<NotSupportedException>(() => db.GetCollection(collection).FindById(id));
        }

        /// <summary>Leaves one stored row readable for the engine, with a text where its class has a number: the mapper fails at it from here on.</summary>
        internal static void Misshape(LiteDatabase db, string collection, BsonValue id, string number)
        {
            var row = db.GetCollection(collection).FindById(id) ?? new BsonDocument { ["_id"] = id };
            row[number] = "not a number";
            db.GetCollection(collection).Upsert(row);
        }

        /// <summary>
        /// A row of this node's own that is damaged stays damaged. Its reader has an answer for that, and the node goes on taking blocks
        /// with it: no verdict on any would be a node that stands still for good.
        /// </summary>
        [Theory]
        [InlineData("none")]
        [InlineData("the state's status")]
        [InlineData("the state's status, with a mark that waits to be written")]
        [InlineData("the committee's record")]
        public async Task ADamagedRecordOfThisNodesOwn_KeepsNoBlockWaiting(string which)
        {
            await Start();
            if (which.StartsWith("the state's status"))
            {
                StateTreiStatusService.SetSynced(Tip);
                Assert.NotNull(StateTreiStatusService.GetStatus());
                DamageOnDisk(DbContext.RSRV_DB_ASTATE_TREI, "state_trei_status", 1);
                ProbationWhileRunningTests.StartAgain();
                if (which != "the state's status") // a process that starts after an improper stop: each block asks for the record again
                {
                    typeof(StateData).GetField("_stateAppliedThrough", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, -1L);
                    StateTreiStatusService.SetFailed("Improper shutdown");
                }
                Assert.True(StateTreiStatusService.CannotBeRead());
            }
            else if (which == "the committee's record")
            {
                // The committee is the one the chain carries; this node's own copy is asked only whether it changed meanwhile.
                var anchor = Record(3, 50, "prev", Casters.Take(4), "Promotion", Casters[3].Address);
                Hold(anchor);
                Globals.MembershipChainHeight = Tip + 1;
                Globals.MembershipAnchorRecordHash = anchor.RecordHash;
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { anchor })), false));
                Assert.True(MembershipChain.ActiveAt(Tip + 1));
                DamageOnDisk(DbContext.RSRV_DB_CONFIG, "rsrv_caster_membership", 3L);
                CasterMembershipStore.InvalidateCache();
                Assert.Throws<NotSupportedException>(() => CasterMembershipStore.GetCurrent());
            }
            for (var i = 0; i < 3; i++)
            {
                var tip = Tip;
                Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(which == "the committee's record" ? Casters.Take(3) : null, null)), false));
                Assert.Equal(tip + 1, Tip);
            }
        }

        /// <summary>
        /// What a step of a block's apply notes in this node's own records is no part of the state: with a row of them damaged the block is
        /// applied in full all the same.
        /// </summary>
        [Theory]
        [InlineData("the wallet's record of a vault", false)]
        [InlineData("the wallet's record of a vault", true)]
        [InlineData("the wallet's record of a vault, open again", false)]
        [InlineData("the wallet's record of a vault, open again", true)]
        [InlineData("a bridge lock's record", false)]
        [InlineData("a bridge lock's record", true)]
        [InlineData("a bridge lock's record, unlocked", false)]
        [InlineData("a bridge lock's record, unlocked", true)]
        [InlineData("a transaction's status", false)]
        [InlineData("a transaction's status", true)]
        [InlineData("the queue of votes", false)]
        [InlineData("the queue of votes", true)]
        public async Task ADamagedRecordOfThisNodesOwn_LeavesTheApplyWhole(string which, bool misshapen)
        {
            await Start();
            var paid = new VBTCWithdrawalRequest { SmartContractUID = Vault, TransactionHash = "t1", RequestorAddress = "xA", BTCDestination = "b" };
            void NoteOnLocalRecord(string step, params object[] with) =>
                typeof(VerifiedXCore.Bitcoin.Attestation.BtcWithdrawals).GetMethod(step, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, with);
            var (file, collection, note) = which switch
            {
                "the wallet's record of a vault" => (DbContext.RSRV_DB_VBTC, DbContext.RSRV_VBTC_V2_CONTRACTS, (Action)(() => NoteOnLocalRecord("NoteOnLocalRecord", paid, true))),
                "the wallet's record of a vault, open again" => (DbContext.RSRV_DB_VBTC, DbContext.RSRV_VBTC_V2_CONTRACTS, () => NoteOnLocalRecord("NoteOnLocalRecordReopened", paid)),
                "a bridge lock's record" => (DbContext.RSRV_DB_VBTC, BridgeLockRecord.GetCollection().Name, () => BridgeLockRecord.TryMarkVfxLockConfirmed("lock-1", "t1", 7)),
                "a bridge lock's record, unlocked" => (DbContext.RSRV_DB_VBTC, BridgeLockRecord.GetCollection().Name, () => BridgeLockRecord.FinalizeFromChainUnlockIfPending("lock-1")),
                "a transaction's status" => (DbContext.RSRV_DB_WALLET_NAME, DbContext.RSRV_TRANSACTIONS, () => TransactionData.UpdateTxStatusForAllByHash("t1", TransactionStatus.CalledBack).GetAwaiter().GetResult()),
                _ => (DbContext.RSRV_DB_CONFIG, DbContext.RSRV_ADJ_BENCH_QUEUE, () => AdjVoteInQueue.SaveToQueue(new TopicTrei { TopicDescription = "{\"RBXAddress\":\"xA\"}" })),
            };
            BridgeLockRecord.GetCollection().Insert(new BridgeLockRecord { LockId = "lock-1", SmartContractUID = Vault });
            VBTCContractV2.GetDb().Insert(new VBTCContractV2 { SmartContractUID = Vault, OwnerAddress = "xA" });
            var store = file == DbContext.RSRV_DB_VBTC ? DbContext.DB_vBTC : file == DbContext.RSRV_DB_WALLET_NAME ? DbContext.DB_Wallet : DbContext.DB_Config;
            if (which == "a transaction's status") store.GetCollection(collection).Insert(new BsonDocument { ["Hash"] = "t1" });
            if (which == "the queue of votes") store.GetCollection(collection).Insert(new BsonDocument { ["RBXAddress"] = "xA" });
            var id = store.GetCollection(collection).FindAll().First()["_id"];
            if (!misshapen) DamageOnDisk(file, collection, id);
            else
            {
                Misshape(store, collection, id, collection switch
                {
                    DbContext.RSRV_VBTC_V2_CONTRACTS => nameof(VBTCContractV2.ProofBlockHeight),
                    DbContext.RSRV_TRANSACTIONS => nameof(VfxTx.Amount),
                    DbContext.RSRV_ADJ_BENCH_QUEUE => nameof(AdjVoteInQueue.DateVotingStarted),
                    _ => nameof(BridgeLockRecord.CreatedAtUtc),
                });
                Assert.ThrowsAny<Exception>(() => _ = collection switch
                {
                    DbContext.RSRV_VBTC_V2_CONTRACTS => VBTCContractV2.GetDb().FindAll().Count(),
                    DbContext.RSRV_TRANSACTIONS => TransactionData.GetAll().FindAll().Count(),
                    DbContext.RSRV_ADJ_BENCH_QUEUE => AdjVoteInQueue.GetAdjVoteInQueue().FindAll().Count(),
                    _ => BridgeLockRecord.GetCollection().FindAll().Count(),
                });
            }

            var noted = 0;
            StateData.TxApplyForTests = _ => { note(); noted++; };
            StateData.BlockStartFailedAtHeight = -1;
            Assert.True(await StateData.UpdateTreis(new VfxBlock { Height = 7, StateRoot = "sr", Transactions = new List<VfxTx> { new() { Hash = "t", FromAddress = "xA", ToAddress = "xB", Amount = 1M } } }));
            Assert.Equal(1, noted);
            Assert.Equal(-1, StateData.BlockStartFailedAtHeight);
        }

        /// <summary>As above, for what is read of this node's own when a block carries an election or stands against a term's end.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ADamagedRecordOfThisNodesOwn_IsAnsweredForByItsReader(bool misshapen)
        {
            await Start();
            void Answered<T>(string collection, BsonValue id, string number, Action read)
            {
                if (misshapen) Misshape(DbContext.DB_Config, collection, id, number);
                else DamageOnDisk(DbContext.RSRV_DB_CONFIG, collection, id);
                using var watch = NodeStateFaultException.Watching();
                read();
                Assert.False(watch.StoreFailed, collection);
                Assert.Null(watch.Seen);
                Assert.ThrowsAny<Exception>(() => DbContext.DB_Config.GetCollection<T>(collection).FindById(id));
                Assert.NotNull(watch.Seen); // any other read of it is noted
                Assert.Equal(!misshapen, watch.StoreFailed);
            }
            Answered<VreeElection.BlockArrival>(VreeElection.ArrivalCollection, 7L, "At", () => Assert.Null(VreeElection.ArrivalAt(7)));
            Answered<Finality.AcceptedFinalRow>("rsrv_finality_accepted", 1, "Height", () => Assert.Null(Finality.AcceptedFinalHeight()));
        }

        private sealed class Row
        {
            public int Id { get; set; }
            public string? Text { get; set; }
            public string Throws => Text == "throws" ? throw new InvalidOperationException("what the row says") : "";
        }

        /// <summary>What a store refuses for what is to be written, and what a value makes its mapper or an index's expression throw, is the same on every node.</summary>
        [Fact]
        public void WhatIsWritten_IsNoFaultOfThisNode()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var col = db.GetCollection("rows");
            col.EnsureIndex("text", "$.Text");
            col.Insert(new BsonDocument { ["_id"] = 1 });
            void Refused(Action write)
            {
                using var watch = NodeStateFaultException.Watching();
                var ex = Xunit.Record.Exception(write);
                Assert.NotNull(ex);
                Assert.False(StateData.IsNodeLocalFault(ex), ex!.ToString());
                Assert.True(StateData.IsTransactionDataFault(ex));
                Assert.Null(watch.Seen);
            }
            Refused(() => col.Insert(new BsonDocument { ["_id"] = 1 }));                                        // there already
            Refused(() => col.Insert(new BsonDocument { ["_id"] = 2, ["Text"] = new string('x', 2_000) }));     // a key too long
            Refused(() => col.Insert(new BsonDocument { ["_id"] = BsonValue.Null }));                           // no id
            Refused(() => col.Insert(new BsonDocument { ["_id"] = 3, ["a\0b"] = 1 }));                          // no field name
            Refused(() => db.GetCollection<Row>("mapped").Insert(new[] { new Row { Id = 1, Text = "throws" } })); // mapped while the engine writes
            Refused(() => col.Insert(new BsonDocument { ["_id"] = 4, ["Text"] = new BsonArray(Enumerable.Range(0, 3_000).Select(i => new BsonValue(i))) }));
            col.Insert(new BsonDocument { ["_id"] = 5, ["Long"] = new string('x', 2_000) });
            Refused(() => col.Query().OrderBy("$.Long").ToList());                                              // a sort key too long
            col.Update(new BsonDocument { ["_id"] = 5, ["Long"] = new string('x', 19 * 65_536) });              // longer than all there is to sort in
            Refused(() => col.Query().OrderBy("$.Long").ToList());
            Assert.Equal(new[] { 1, 5 }, col.FindAll().Select(d => d["_id"].AsInt32).OrderBy(i => i));
        }
    }
}
