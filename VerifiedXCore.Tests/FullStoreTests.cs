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
    public class FullStoreTests : MembershipChainTestBase
    {
        private readonly bool _api = Startup.APIEnabled;
        private readonly long _startFailed = StateData.BlockStartFailedAtHeight;

        public override void Dispose()
        {
            ChangeOrder.RowReadForTests = null;
            StateData.TxApplyForTests = null;
            SignatureService.BeforeVerifyForTests = null;
            StateData.BlockStartFailedAtHeight = _startFailed;
            Startup.APIEnabled = _api;
            base.Dispose();
        }

        /// <summary>A hundred queries of a store, open until disposed.</summary>
        private sealed class Full : IDisposable
        {
            private readonly ManualResetEventSlim _done = new();
            private readonly Thread _holder;

            public Full(LiteDB.LiteDatabase store)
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
                        for (var i = 0; i < 100; i++)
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

        private static string Owned(string uid, string owner)
        {
            SmartContractStateTrei.SaveSmartContract(new SmartContractStateTrei { SmartContractUID = uid, ContractData = "x", MinterAddress = owner, OwnerAddress = owner });
            return uid;
        }

        [Theory]
        [InlineData("/wallet/api/nfts/")]
        [InlineData("/scapi/SCV1/GetSmartContractsByAddress/")]
        public async Task FourHundredListingsAtOnce_LeaveRoomForABlocksLookUps(string listing)
        {
            await Start();
            Startup.APIEnabled = true;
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
                    Assert.True(SpinWait.SpinUntil(() => open >= ContractRequestReads.MostInside && ContractRequestReads.NowForTests.AtDoor == 400 - ContractRequestReads.MostInside, 9_000), $"{open} open, {ContractRequestReads.NowForTests}");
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
    }
}
