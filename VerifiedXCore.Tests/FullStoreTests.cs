using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Trillium;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A store takes a hundred open queries at a time and refuses the next. That is this node being busy: it blames no block for it, does
    /// not count a block as applied over it, and requests that list contracts leave room for the look-ups of a block.
    /// </summary>
    public partial class FullStoreTests : MembershipChainTestBase
    {
        private readonly bool _api = Startup.APIEnabled;
        private readonly (int, int, int, int, int, int) _room = (StoreRoom.MostOfRequests, StoreRoom.MostOfRequestsInAll, StoreRoom.MostWaiting, StoreRoom.RequestWaitMs, StoreRoom.PatienceMs, VerifiedXCore.Utilities.RequestTurns.Places);
        private readonly long _startFailed = StateData.BlockStartFailedAtHeight;
        private readonly int _doorWait = ContractRequestReads.DoorWaitMs;
        private readonly (long, long, long, long) _heights = (Globals.VaultLedgerHeight, Globals.PathAuditRulesHeight, Globals.ContractBlockReadBudgetHeight, Globals.OneMovePerContractHeight);

        /// <summary>A store is full for good here as soon as a block's work met it so; FullStoreTests.Room.cs has those that are for a moment.</summary>
        public FullStoreTests()
        {
            StoreRoom.PatienceMs = 50;
            StoreRoom.CalmForTests();
        }

        public override void Dispose()
        {
            CloseStores();
            StoreRoom.OpenForTests = null;
            (StoreRoom.MostOfRequests, StoreRoom.MostOfRequestsInAll, StoreRoom.MostWaiting, StoreRoom.RequestWaitMs, StoreRoom.PatienceMs, VerifiedXCore.Utilities.RequestTurns.Places) = _room;
            ChangeOrder.RowReadForTests = null;
            StateData.TxApplyForTests = null;
            SignatureService.BeforeVerifyForTests = null;
            StateData.BlockStartFailedAtHeight = _startFailed;
            Startup.APIEnabled = _api;
            ContractRequestReads.DoorWaitMs = _doorWait;
            (Globals.VaultLedgerHeight, Globals.PathAuditRulesHeight, Globals.ContractBlockReadBudgetHeight, Globals.OneMovePerContractHeight) = _heights;
            base.Dispose();
        }

        /// <summary>So many queries of a store, all it takes unless said otherwise, open until disposed.</summary>
        internal sealed class Full : IDisposable
        {
            private readonly ManualResetEventSlim _done = new();
            private readonly Thread _holder;

            public Full(LiteDB.LiteDatabase store, int queriesOpen = 100)
            {
                var rows = store.GetCollection("rows_of_full_store_tests");
                if (rows.Count() == 0) rows.InsertBulk(Enumerable.Range(1, 3).Select(i => new LiteDB.BsonDocument { ["_id"] = i }));
                using var open = new ManualResetEventSlim();
                Exception? failed = null;
                _holder = new Thread(() =>
                {
                    var queries = new List<IEnumerator<LiteDB.BsonDocument>>();
                    try
                    {
                        for (var i = 0; i < queriesOpen; i++)
                        {
                            queries.Add(rows.Query().ToEnumerable().GetEnumerator());
                            queries[^1].MoveNext();
                        }
                    }
                    catch (Exception ex) { failed = ex; }
                    open.Set();
                    _done.Wait();
                    queries.ForEach(q => q.Dispose());
                }) { IsBackground = true };
                _holder.Start();
                Assert.True(open.Wait(20_000));
                Assert.Null(failed);
            }

            public void Dispose() { _done.Set(); _holder.Join(); }
        }

        private static VfxTx Mint(string uid, V by)
        {
            var tx = new VfxTx
            {
                FromAddress = by.Address, ToAddress = by.Address, TransactionType = TransactionType.NFT_MINT, Timestamp = TimeUtil.GetTime(), Nonce = 0,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = VbtcTestContracts.BuildContractData(uid, by.Address, null), MD5List = "NA" } }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, by.Key, by.Pub);
            return tx;
        }

        private VfxBlock MintBlock(int n) => Relayed(NextBlock(null, null, Mint($"9e{n:x30}:1", Casters[0])));

        private static async Task<bool> Judge(VfxBlock block, bool forTask)
        {
            try { return await Task.Run(() => forTask ? BlockValidatorService.ValidateBlockForTask(block, true) : BlockValidatorService.ValidateBlock(block, false)); }
            catch (NodeStateFaultException) { return false; } // no verdict
        }

        private static void NobodyIsBlamed(VfxBlock block, int counted)
        {
            Assert.False(BlockValidatorService.WasRefusedForItsContents(block.Height, block.Hash));
            Assert.Equal(counted, BlockValidatorService.ConsecutiveTxFailures);
        }

        [Fact]
        public async Task WhileTheStoreIsFull_AValidBlockGetsNoVerdict_AndTheSameBlockIsTakenAfterwards()
        {
            await Start();
            var block = MintBlock(1);
            var counted = BlockValidatorService.ConsecutiveTxFailures;
            using (new Full(DbContext.DB_SmartContractStateTrei))
            {
                for (var i = 0; i < 3; i++) Assert.False(await Judge(block, forTask: false));
                Assert.False(await Judge(block, forTask: true));
                NobodyIsBlamed(block, counted);
            }
            Assert.True(await Judge(block, forTask: true));
            Assert.True(await Judge(block, forTask: false));
            Assert.Equal(block.Hash, Globals.LastBlock.Hash);
        }

        /// <summary>
        /// A check whose own catch answers for the refused query may have let through what other nodes refuse: what a reserve address has on
        /// its way counts as nothing then. The block is neither refused nor taken by it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACheckThatPassedWithoutItsAnswer_IsNoVerdict(bool forTask)
        {
            await Start();
            var block = MintBlock(2);
            var counted = BlockValidatorService.ConsecutiveTxFailures;
            var asked = 0;
            SignatureService.BeforeVerifyForTests = () =>
            {
                if (Interlocked.Increment(ref asked) > 1) return; // the first is the block's own signature, outside any transaction's check
                using var full = new Full(DbContext.DB_Reserve);
                Assert.Equal(0M, ReserveTransactions.GetPendingVBTCTransferTotal("xRBXa", Vault));
            };
            Assert.False(await Judge(block, forTask));
            Assert.True(asked > 1); // the checks after it went on
            NobodyIsBlamed(block, counted);

            SignatureService.BeforeVerifyForTests = null;
            Assert.True(await Judge(block, forTask));
        }

        /// <summary>A step of a block's apply that finds no room leaves the state without its write: the apply is incomplete, whoever caught it.</summary>
        [Theory]
        [InlineData("thrown")]
        [InlineData("swallowed")]
        [InlineData("write")]
        [InlineData(null)]
        public async Task AnApplyStepThatFindsNoRoom_MakesTheApplyIncomplete(string? how)
        {
            await Start();
            void Step(VfxTx _)
            {
                if (how == null) return;
                using var full = new Full(DbContext.DB_SmartContractStateTrei);
                if (how == "thrown") SmartContractStateTrei.GetSmartContractState(Vault);
                else if (how == "swallowed") { try { SmartContractStateTrei.GetSmartContractState(Vault); } catch (Exception) { } }
                else SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei { SmartContractUID = "not:written", ContractData = "x", MinterAddress = "xA", OwnerAddress = "xA" });
            }
            StateData.BlockStartFailedAtHeight = -1;
            StateData.TxApplyForTests = Step;

            var applied = await StateData.UpdateTreis(new VfxBlock { Height = 7, StateRoot = "sr", Transactions = new List<VfxTx> { new() { Hash = "t", FromAddress = "xA", ToAddress = "xB", Amount = 1M } } });

            Assert.Equal(how == null, applied);
            Assert.Equal(how == null ? -1 : 7, StateData.BlockStartFailedAtHeight);
        }

        [Fact]
        public void OnlyTheStoresOwnRefusal_IsAFaultOfThisNode()
        {
            using (new Full(DbContext.DB_SmartContractStateTrei))
            {
                var refused = Assert.Throws<LiteDB.LiteException>(() => SmartContractStateTrei.GetSmartContractState(Vault));
                Assert.True(StateData.IsStoreFull(refused));
                Assert.True(StateData.IsNodeLocalFault(refused));
            }
            Assert.NotNull(SmartContractStateTrei.GetSmartContractState(Vault));
            Assert.False(StateData.IsStoreFull(new InvalidOperationException("Maximum number of transactions reached")));
            Assert.False(StateData.IsNodeLocalFault(new LiteDB.LiteException(0, "Index key must be less than 1023 bytes.")));
        }

        // ── Listings ─────────────────────────────────────────────────────────────────────────────

        /// <summary>The caller's address is taken from a header of the test's.</summary>
        private sealed class FromHeader : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(async (HttpContext context, Func<Task> run) =>
                {
                    if (context.Request.Headers.TryGetValue("From-Address", out var from)) context.Connection.RemoteIpAddress = IPAddress.Parse(from);
                    await run();
                });
                next(app);
            };
        }

        private static TestServer Api() => new(new WebHostBuilder().ConfigureServices(s => s.AddSingleton<IStartupFilter>(new FromHeader())).UseStartup<Startup>());

        private static async Task<(HttpStatusCode Status, string Text)> Ask(TestServer host, string path, string from)
        {
            using var client = host.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("From-Address", from);
            using var answer = await client.SendAsync(request);
            return (answer.StatusCode, await answer.Content.ReadAsStringAsync());
        }

        private static string Owned(string uid, string owner, string? holder = null)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = "x", MinterAddress = owner, OwnerAddress = owner,
                SCStateTreiTokenizationTXes = holder == null ? null : new List<SmartContractStateTreiTokenizationTX> { new() { FromAddress = "+", ToAddress = holder, Amount = 1M } },
            });
            return uid;
        }

        /// <summary>The vaults' ledgers move from the contracts' documents to entries of their own.</summary>
        private static void MoveLedgers()
        {
            Globals.VaultLedgerHeight = 1;
            Assert.True(VaultLedgerStore.MoveAll(Tip + 1) > 0);
        }

        [Theory]
        [InlineData("/wallet/api/nfts/")]
        [InlineData("/scapi/SCV1/GetSmartContractsByAddress/")]
        [InlineData("/wallet/api/vbtc/")]
        public async Task FourHundredListingsAtOnce_LeaveRoomForABlocksLookUps(string listing)
        {
            await Start();
            Startup.APIEnabled = true;
            ContractRequestReads.DoorWaitMs = 60_000; // however long this machine takes for the rest
            var owner = NewKey().Address;
            Owned($"8e{1:x30}:1", owner);
            var block = MintBlock(3);
            using var api = Api();
            using var release = new ManualResetEventSlim();
            var open = 0;
            var judges = new AsyncLocal<bool>();
            ChangeOrder.RowReadForTests = () => // in a listing's query, which stays open meanwhile
            {
                if (judges.Value) return;
                Interlocked.Increment(ref open);
                release.Wait(TimeSpan.FromSeconds(60));
            };
            ThreadPool.GetMinThreads(out var workers, out var io);
            ThreadPool.SetMinThreads(450, io);
            try
            {
                var asked = Enumerable.Range(0, 400).Select(i => Task.Run(() => Ask(api, listing + owner, $"10.{i / 250 + 20}.{i % 250}.1"))).ToList();
                try
                {
                    Assert.True(SpinWait.SpinUntil(() => open >= ContractRequestReads.MostInside && ContractRequestReads.NowForTests.AtDoor == 400 - ContractRequestReads.MostInside, 40_000), $"{open} open, {ContractRequestReads.NowForTests}");
                    Assert.Equal(ContractRequestReads.MostInside, open);
                    judges.Value = true;
                    Assert.NotNull(SmartContractStateTrei.GetSmartContractState(Vault));
                    Assert.True(await Judge(block, forTask: false));
                }
                finally { release.Set(); }
                Assert.All(await Task.WhenAll(asked), a => Assert.Equal(HttpStatusCode.OK, a.Status));
            }
            finally { ThreadPool.SetMinThreads(workers, io); }
        }

        /// <summary>A listing asks one query after another, never one inside another: with room for one in the store it is answered in full.</summary>
        [Theory]
        [InlineData("/wallet/api/nfts/", false)]
        [InlineData("/wallet/api/vbtc/", false)]
        [InlineData("/wallet/api/vbtc/", true)]
        public async Task AListing_HasOneQueryOpenAtATime(string listing, bool ledgersMoved)
        {
            await Start();
            Startup.APIEnabled = true;
            var (address, other) = (NewKey().Address, NewKey().Address);
            var held = Owned($"4e{1:x30}:1", other, holder: address);
            var owned = new[] { Owned($"4e{2:x30}:1", address, holder: other), Owned($"4e{3:x30}:1", address) };
            Owned($"4e{4:x30}:1", other, holder: other);
            if (ledgersMoved) MoveLedgers();
            using var api = Api();
            using var full = new Full(DbContext.DB_SmartContractStateTrei, 99);

            var (status, text) = await Ask(api, listing + address, "10.1.0.1");

            Assert.Equal(HttpStatusCode.OK, status);
            // The owner's come first, then those it holds a balance on.
            Assert.Equal(listing.Contains("vbtc") ? owned.Append(held) : owned, JArray.Parse(text).Select(n => (string)n["scUID"]!));
        }

        /// <summary>A wallet's restore of the vaults an address holds a balance on finds them the same way.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARestoreOfWhatAnAddressHolds_HasOneQueryOpenAtATime(bool ledgersMoved)
        {
            await Start();
            var (address, other) = (NewKey().Address, NewKey().Address);
            var uid = $"3e{1:x30}:1";
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
            {
                SmartContractUID = uid, ContractData = VbtcTestContracts.VaultContractData(uid, other, "bc1q" + uid[..32].PadLeft(38, '4')), MinterAddress = other, OwnerAddress = other,
                SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX> { new() { FromAddress = "+", ToAddress = address, Amount = 1M } },
            });
            Owned($"3e{2:x30}:1", other, holder: other);
            if (ledgersMoved) MoveLedgers();
            using (new Full(DbContext.DB_SmartContractStateTrei, 99))
                await AccountData.RestoreSmartContractsForAddress(address);
            Assert.NotNull(VerifiedXCore.Bitcoin.Models.VBTCContractV2.GetContract(uid));
        }

        /// <summary>
        /// The ledgers move one contract after another, and a move cut short goes on at the next block. In between, a list and a restore find
        /// what an address holds on those that have moved and on those that have not.
        /// </summary>
        [Fact]
        public async Task WhileTheLedgersMove_AListAndARestoreFindAllAnAddressHolds()
        {
            await Start();
            Startup.APIEnabled = true;
            var (address, other) = (NewKey().Address, NewKey().Address);
            var held = Enumerable.Range(1, 3).Select(i =>
            {
                var uid = $"1e{i:x30}:1";
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = uid, ContractData = VbtcTestContracts.VaultContractData(uid, other, "bc1q" + uid[..32].PadLeft(38, '4')), MinterAddress = other, OwnerAddress = other,
                    SCStateTreiTokenizationTXes = new List<SmartContractStateTreiTokenizationTX> { new() { FromAddress = "+", ToAddress = address, Amount = 1M } },
                });
                return uid;
            }).ToList();
            using var api = Api();
            async Task<List<string>> Listed() => JArray.Parse((await Ask(api, "/wallet/api/vbtc/" + address, "10.1.0.1")).Text).Select(n => (string)n["scUID"]!).ToList();
            Assert.Equal(held, await Listed());

            Globals.VaultLedgerHeight = 1;
            SmartContractStateTrei.HeaderReadForTests = uid => { if (uid == held[1]) throw new System.IO.IOException("disk"); };
            try { Assert.Throws<System.IO.IOException>(() => VaultLedgerStore.MoveAll(Tip + 1)); }
            finally { SmartContractStateTrei.HeaderReadForTests = null; }
            Assert.Equal(new[] { true, false, false }, held.Select(uid => SmartContractStateTrei.GetSmartContractState(uid)!.LedgerMoved == true));
            Assert.False(VaultLedgerStore.MovedInThisState());

            Assert.Equal(held, await Listed());
            await AccountData.RestoreSmartContractsForAddress(address);
            Assert.All(held, uid => Assert.NotNull(VerifiedXCore.Bitcoin.Models.VBTCContractV2.GetContract(uid)));

            Assert.Equal(2, VaultLedgerStore.MoveAll(Tip + 1));
            Assert.Equal(held, await Listed());
        }

        /// <summary>
        /// The pass that chooses a block's transactions reads the contract a waiting one names, beside judging it. A store with no room
        /// for that says nothing about the transaction: it stays in the pool and is chosen when there is room.
        /// </summary>
        [Fact]
        public async Task WhileTheStoreIsFull_AWaitingTransactionStaysInThePool_AndIsChosenAfterwards()
        {
            await Start();
            Globals.PathAuditRulesHeight = Globals.ContractBlockReadBudgetHeight = Globals.OneMovePerContractHeight = 1;
            var (owner, to, uid) = (Casters[0], Casters[1].Address, $"2e{1:x30}:1");
            var body = VbtcTestContracts.BuildContractData(uid, owner.Address, null);
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = body, MinterAddress = owner.Address, OwnerAddress = owner.Address });
            var tx = new VfxTx
            {
                FromAddress = owner.Address, ToAddress = to, TransactionType = TransactionType.NFT_TX, Timestamp = TimeUtil.GetTime(),
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Transfer()", ContractUID = uid, ToAddress = to, Data = body, Locators = "NA", MD5List = "NA" } }),
            };
            tx.Fee = FeeCalcService.CalculateTXFee(tx);
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, owner.Key, owner.Pub);
            tx.TransactionRating = await TransactionRatingService.GetTransactionRating(tx);
            Assert.True(MempoolEvictionUtility.TryAdmitAndInsert(tx, TransactionData.GetPool(), out var why), why);

            using (new Full(DbContext.DB_SmartContractStateTrei)) Assert.Empty(await Choose());
            Assert.NotNull(TransactionData.GetPool().FindOne(x => x.Hash == tx.Hash));
            Assert.Equal(tx.Hash, Assert.Single(await Choose()).Hash);

            static async Task<List<VfxTx>> Choose()
            {
                using var clock = ContractClock.ForBlock(TimeUtil.GetTime(), Tip + 1); // as a producer has it
                return await TransactionData.ProcessTxPool();
            }
        }

        /// <summary>A listing reads the address's own contracts and no other's, and gives them in the order they were made.</summary>
        [Fact]
        public async Task AListing_ReadsTheAddresssOwnContractsAlone_InTheOrderTheyWereMade()
        {
            await Start();
            Startup.APIEnabled = true;
            var (owner, other) = (NewKey().Address, NewKey().Address);
            var mine = new List<string>();
            for (var i = 0; i < 150; i++)
            {
                Owned($"7e{i:x30}:1", other);
                if (i % 2 == 0) mine.Add(Owned($"6e{i:x30}:1", owner));
            }
            Owned($"5e{1:x30}:1", owner.ToLowerInvariant()); // the database compares text without regard to case
            var changed = SmartContractStateTrei.GetSmartContractState(mine[0])!;
            changed.LastModifiedHeight = 50; // last in the order of change
            SmartContractStateTrei.GetSCST().UpdateSafe(changed);

            var read = 0;
            ChangeOrder.RowReadForTests = () => Interlocked.Increment(ref read);
            using var api = Api();
            var listed = JObject.Parse((await Ask(api, "/scapi/SCV1/GetSmartContractsByAddress/" + owner, "10.1.0.1")).Text);
            Assert.True((bool)listed["Success"]!);
            Assert.Equal(mine, listed["SCUIDList"]!.Select(u => (string)u!));
            Assert.InRange(read, mine.Count, mine.Count + 10); // where one query ends the next begins

            var wallet = JArray.Parse((await Ask(api, "/wallet/api/nfts/" + owner, "10.1.0.1")).Text);
            Assert.Equal(mine, wallet.Select(n => (string)n["scUID"]!));
            Assert.False((bool)JObject.Parse((await Ask(api, "/scapi/SCV1/GetSmartContractsByAddress/" + NewKey().Address, "10.1.0.1")).Text)["Success"]!);
        }

        /// <summary>A wallet's restore of an address reads the contracts it owns or minted, and no other's.</summary>
        [Fact]
        public async Task ARestore_ReadsTheAddresssOwnContractsAlone()
        {
            await Start();
            var (address, other) = (NewKey().Address, NewKey().Address);
            string Contract(string uid, string minter, string owner, bool managed)
            {
                SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei
                {
                    SmartContractUID = uid, ContractData = VbtcTestContracts.BuildContractData(uid, minter, null, "Picture"), MinterAddress = minter, OwnerAddress = owner, MinterManaged = managed,
                });
                return uid;
            }
            for (var i = 0; i < 300; i++) SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei
            {
                SmartContractUID = $"7f{i:x30}:1", ContractData = "x", MinterAddress = other, OwnerAddress = other, MinterManaged = true,
                SCStateTreiTokenizationTXes = new() { new() { FromAddress = "+", ToAddress = "xHolder" + i, Amount = 1M } },
            });
            var restored = new[] { Contract($"8f{1:x30}:1", address, address, true), Contract($"8f{2:x30}:1", address, other, true), Contract($"8f{3:x30}:1", other, address, true) };
            Contract($"8f{4:x30}:1", address, other, false); // sent on, with nothing left for its minter to do

            var (db, counted) = CountedStore.InPlaceOf(DbContext.DB_SmartContractStateTrei, DbContext.RSRV_DB_SCSTATE_TREI);
            DbContext.DB_SmartContractStateTrei = db;
            await AccountData.RestoreSmartContractsForAddress(address);
            Assert.InRange(counted.Read(DbContext.RSRV_SCSTATE_TREI), 3, 30);
            counted.Clear();
            Assert.Equal(2, SmartContractStateTrei.GetvBTCSmartContracts(address).Count()); // (the lists of what it has)
            Assert.InRange(counted.Read(DbContext.RSRV_SCSTATE_TREI), 2, 10);
            Assert.Equal(restored, VerifiedXCore.Models.SmartContracts.SmartContractMain.SmartContractData.GetSCs().FindAll().Select(c => c.SmartContractUID).OrderBy(u => u, StringComparer.Ordinal));
        }

        /// <summary>A list that is given in parts reads each contract in one of them: a later part does not go over those of the earlier ones again.</summary>
        [Fact]
        public async Task ALaterPartOfAList_ReadsNoContractOfAnEarlierOne()
        {
            await Start();
            var (address, other) = (NewKey().Address, NewKey().Address);
            for (var i = 0; i < 90; i++) SmartContractStateTrei.GetSCST().InsertSafe(new SmartContractStateTrei
            {
                SmartContractUID = $"7f{i:x30}:1", ContractData = "x", MinterAddress = other, OwnerAddress = i % 3 == 0 ? address : other,
                // (a third names it, and a third has so many rows that it is gone over to know)
                SCStateTreiTokenizationTXes = Enumerable.Range(0, i % 3 == 2 ? SmartContractStateTrei.MostRowsNamed + 1 : 1).Select(n => new SmartContractStateTreiTokenizationTX { FromAddress = "+", ToAddress = i % 3 == 1 ? address : "xHolder" + n, Amount = 1M }).ToList(),
            });
            var (db, counted) = CountedStore.InPlaceOf(DbContext.DB_SmartContractStateTrei, DbContext.RSRV_DB_SCSTATE_TREI);
            DbContext.DB_SmartContractStateTrei = db;

            var (listed, read, after) = (new List<long>(), new List<int>(), 0L);
            for (var more = true; more; read.Add(counted.WithCode(DbContext.RSRV_SCSTATE_TREI)))
            {
                counted.Clear();
                var part = SmartContractStateTrei.GetvBTCSmartContracts(address, after).Take(9).ToList();
                listed.AddRange(part.Where(c => c.Contract != null).Select(c => c.Id));
                if (more = part.Count > 0) after = part[^1].Id;
            }
            Assert.Equal(60, listed.Distinct().Count());
            Assert.Equal(60, listed.Count);
            Assert.Equal(Enumerable.Repeat(9, 10).Append(0), read);
        }
    }
}
