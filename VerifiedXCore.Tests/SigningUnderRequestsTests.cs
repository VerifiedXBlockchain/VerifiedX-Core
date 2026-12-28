using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using Xunit.Abstractions;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What a validator needs to sign is not kept waiting by requests to its validator port: whether it may sign
    /// (<see cref="SigningRecord.Refusal"/>), whether its committee still stands (<see cref="VreeService.StandDownReason"/>,
    /// <see cref="CasterMembershipStore.GetCurrent"/>), the claim of a height and the signature made (<see cref="AttestationGuard"/>).
    /// </summary>
    [Collection("DbContextSequential")]
    public class SigningUnderRequestsTests : MembershipChainTestBase
    {
        private const string MembershipRows = "rsrv_caster_membership";
        private readonly ITestOutputHelper _out;
        private readonly long _priorV2 = Globals.SlashableMessageV2Height, _priorProof = Globals.ReleaseProofHeight, _priorVree = Globals.VreeActivationHeight;
        private readonly ConcurrentDictionary<string, Peers> _priorBanned = Globals.BannedIPs;
        private readonly bool _priorResumed = CasterSeatService.ResumeConfirmed;

        private VfxBlock _signed = null!;
        private List<CasterMembershipRecord> _records = null!;
        /// <summary>Bodies anyone can post, by route.</summary>
        private List<(string Route, string Body)> _posts = null!;

        public SigningUnderRequestsTests(ITestOutputHelper output) => _out = output;

        public override void Dispose()
        {
            StoreRoom.OpenForTests = null;
            SigningRecord.DurableForTests = null;
            Globals.SlashableMessageV2Height = _priorV2;
            Globals.ReleaseProofHeight = _priorProof;
            Globals.VreeActivationHeight = _priorVree;
            Globals.BannedIPs = _priorBanned;
            CasterSeatService.ResumeConfirmed = _priorResumed;
            ConsensusMessageFormatter.ForgetGenesisForTests();
            AttestationGuard.ResetForTests();
            SigningRecord.ResetForTests();
            base.Dispose();
        }

        /// <summary>A caster of a committee whose history holds <paramref name="records"/> records, with its own block at the next height signed.</summary>
        private async Task Ready(int records, int transactions)
        {
            await Start();
            StateTreiStatusService.SetSynced(Tip);
            var committee = Casters.Take(4).ToList();
            var self = committee[0];
            var signatures = Signed(Record(1, 1, "none", committee, "Promotion"), committee.Take(3)).Signatures;
            var stored = DbContext.DB_Config!.GetCollection<CasterMembershipRecord>(MembershipRows);
            _records = new List<CasterMembershipRecord>();
            for (var seq = 1; seq < records; seq++) // (none at 0: a genesis asks for certificates from its height on)
            {
                var r = Record(seq, 1 + seq / 100, _records.LastOrDefault()?.RecordHash ?? "none", committee, "Promotion");
                r.Signatures = signatures;
                stored.Upsert(r.RecordSeq, r);
                _records.Add(r);
            }
            var prev = _records.LastOrDefault()?.RecordHash ?? "none";
            var anchor = Signed(Record(records, 50, prev, committee, "Promotion", committee[3].Address), committee.Take(3));
            _records.Add(anchor);
            Hold(anchor);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = anchor.RecordHash;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(null, new List<CasterMembershipRecord> { anchor })), false));

            AccountData.GetAccounts().InsertSafe(new Account { Address = self.Address, PublicKey = self.Pub, PrivateKey = self.Key.secret.ToString("x"), IsValidating = true });
            Globals.ValidatorAddress = self.Address;
            Globals.IsBlockCaster = true;
            Globals.BlockCasters = new ConcurrentBag<Peers>(committee.Select((c, i) => new Peers { ValidatorAddress = c.Address, PeerIP = "10.9.9." + i }));
            Globals.BannedIPs = new ConcurrentDictionary<string, Peers>();
            CasterSeatService.ResumeConfirmed = true;
            SigningRecord.ResetForTests();
            AttestationGuard.UseDatabaseStoreForTests();
            ConsensusMessageFormatter.UseGenesisForTests(new string('0', 64));
            Globals.SlashableMessageV2Height = Tip + 1;
            Globals.ReleaseProofHeight = Tip + 1;
            Globals.VreeActivationHeight = 1;
            _signed = NextBlock(null, null, Enumerable.Range(0, transactions).Select(i =>
            {
                var tx = new VfxTx { FromAddress = "a" + i, ToAddress = "b", Timestamp = i + 1, Data = new string('x', 2_000) };
                tx.Build();
                return tx;
            }).ToArray());
            var mine = AttestationGuard.SignFor(_signed, out var why);
            Assert.True(mine != null, why);

            // Records a node has to judge before it refuses them: a copy of the newest that looks like the better one of two, and a
            // reset of the committee. Their signatures are no signatures. And the attestation of another member, sent on.
            CasterMembershipRecord sibling;
            var effective = 51;
            do sibling = Record(records, effective++, prev, committee, "Promotion", committee[3].Address);
            while (!CasterMembershipStore.IsCanonicalSibling(anchor, sibling));
            var reset = Record(records + 1, Tip + 5, anchor.RecordHash, committee, CasterMembershipStore.BootstrapResetChangeType);
            foreach (var r in new[] { sibling, reset })
                r.Signatures = committee.Select(c => new RecordSignature { SignerAddress = c.Address, Signature = anchor.Signatures[0].Signature }).ToList();
            var others = new SubmitAttestationRequest
            {
                BlockHeight = _signed.Height, BlockHash = _signed.Hash, WinnerAddress = _signed.Validator, PrevHash = _signed.PrevHash, CasterAddress = committee[1].Address,
                Text = mine!.Text, Signature = SignatureService.CreateSignature(mine.Text, committee[1].Key, committee[1].Pub),
            };
            _posts = new List<(string, string)>
            {
                ("AnnounceMembershipRecord", JsonConvert.SerializeObject(sibling)), ("AnnounceMembershipRecord", JsonConvert.SerializeObject(reset)),
                ("AnnounceMembershipRecord", JsonConvert.SerializeObject(anchor)), ("SubmitAttestation", JsonConvert.SerializeObject(others)),
            };
        }

        /// <summary>Every GET route of the port, those to come too, asked about the next block, the tip and a member.</summary>
        private List<string> Gets()
        {
            var routes = new List<string>();
            foreach (var action in typeof(ValidatorController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (action.GetCustomAttribute<HttpGetAttribute>() == null || action.GetCustomAttribute<RouteAttribute>()?.Template is not { } route) continue;
                foreach (var height in route.Contains('{') ? new[] { Tip + 1, Tip, 1, -1 } : new[] { 0L })
                    routes.Add(Regex.Replace(route, @"\{\**(\w+)\??\}", m =>
                        action.GetParameters().Single(p => p.Name == m.Groups[1].Value).ParameterType == typeof(string) ? Casters[1].Address : height.ToString()));
            }
            Assert.Contains("Health", routes);
            Assert.Contains($"GetSignedBlock/{Tip + 1}", routes);
            Assert.Contains("GetMembershipRecord/-1", routes);
            return routes;
        }

        private static async Task<HttpStatusCode> Ask(HttpClient client, string route, string? body = null, CancellationToken left = default)
        {
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, "/valapi/Validator/" + route);
            if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var answer = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, left);
            // Read as a caller elsewhere would: what it does with the answer is not this node's work.
            using var read = await answer.Content.ReadAsStreamAsync();
            var piece = ArrayPool<byte>.Shared.Rent(32 * 1024);
            while (await read.ReadAsync(piece, left) > 0) { }
            ArrayPool<byte>.Shared.Return(piece);
            return answer.StatusCode;
        }

        /// <summary>Counts the requests a host is at work on; at its end it waits for the last, so that no store is closed under one.</summary>
        private sealed class Inside : IStartupFilter, IDisposable
        {
            private int _requests;
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(async (HttpContext _, Func<Task> rest) =>
                {
                    Interlocked.Increment(ref _requests);
                    try { await rest(); } finally { Interlocked.Decrement(ref _requests); }
                });
                next(app);
            };
            public void Dispose() => Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _requests) == 0, 60_000), "a request does not end");
        }

        private static readonly string[] Steps = { "may it sign", "does its committee stand", "its signature again", "the claim of a height" };

        /// <summary>What a validator does to sign, one step after the other; how long each took.</summary>
        private long[] SignOnce(long freeHeight, Action<string>? at = null)
        {
            long Took(int step, Action act)
            {
                at?.Invoke(Steps[step]);
                var took = Stopwatch.StartNew();
                act();
                return took.ElapsedMilliseconds;
            }
            return new[]
            {
                Took(0, () => Assert.Null(SigningRecord.Refusal(Tip + 1))),
                Took(1, () => { VreeService.StandDownReason(Tip + 1); Assert.Equal(_records[^1].RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash); }),
                Took(2, () => Assert.NotNull(AttestationGuard.SignFor(_signed, out _))),
                Took(3, () => Assert.True(AttestationGuard.TryClaim(freeHeight, "hash-" + freeHeight))),
            };
        }

        /// <summary>
        /// 400 callers at once, with a history of 1,000 records and blocks of 800 KB, while records change and blocks come in: each step
        /// of signing takes less than a second. On a thread pool that has grown, and on one as a node starts with, where callers that
        /// wait for what the validator holds must not keep the threads it needs itself.
        /// </summary>
        [Theory]
        [InlineData("the history and health", true)]
        [InlineData("the history and health", false)]
        [InlineData("a signed block", true)]
        [InlineData("a signed block", false)]
        [InlineData("announced records", true)]
        [InlineData("attestations sent on", true)]
        [InlineData("every route", true)]
        [InlineData("every route", false)]
        public async Task AValidatorSignsWithinASecond_Whatever400CallersAsk(string load, bool grown)
        {
            await Ready(records: 1_000, transactions: 400);
            var chain = new List<CasterMembershipRecord> { _records[^1] };
            var big = Relayed(_signed);
            big.Height = 1;
            var blocks = BlockchainData.GetBlocks();
            blocks.DeleteManySafe(b => b.Height == 1);
            blocks.InsertSafe(big);
            var asks = load switch
            {
                "the history and health" => new[] { "GetMembershipRecord/-1", "GetMembershipRecord/1", "Health" }.Select(r => (r, (string?)null)).ToList(),
                "a signed block" => new List<(string, string?)> { ($"GetSignedBlock/{Tip + 1}", null) },
                "announced records" => _posts.Take(3).Select(p => (p.Route, (string?)p.Body)).ToList(),
                "attestations sent on" => _posts.Skip(3).Select(p => (p.Route, (string?)p.Body)).ToList(),
                _ => Gets().Select(r => (r, (string?)null)).Concat(_posts.Select(p => (p.Route, (string?)p.Body))).ToList(),
            };
            using var inside = new Inside();
            using var host = new TestServer(new WebHostBuilder().ConfigureServices(s => s.AddSingleton<IStartupFilter>(inside)).UseStartup<StartupP2PCaster>());
            using var client = host.CreateClient();
            ThreadPool.GetMinThreads(out var workers, out var io);
            ThreadPool.SetMinThreads(grown ? 450 : Environment.ProcessorCount + RequestTurns.Places, io); // (as ValidatorService.CasterApiKestrel has it)
            using var stop = new CancellationTokenSource();
            long answers = 0, given = 0;
            var callers = Enumerable.Range(0, 400).Select(i => Task.Run(async () =>
            {
                for (var n = i; !stop.IsCancellationRequested; n++)
                {
                    try { if (await Ask(client, asks[n % asks.Count].Item1, asks[n % asks.Count].Item2, stop.Token) is HttpStatusCode.OK or HttpStatusCode.Conflict) Interlocked.Increment(ref given); } catch { }
                    Interlocked.Increment(ref answers);
                }
            })).ToList();
            try
            {
                await Task.Delay(700);
                // A busy machine can hold up any thread for a moment: once in three it must do.
                var longest = new long[Steps.Length];
                var height = 0L;
                for (var round = 0; round < 3; round++)
                {
                    longest = new long[Steps.Length];
                    var (step, failed) = ("", (Exception?)null);
                    var own = new Thread(() =>
                    {
                        try
                        {
                            CasterMembershipStore.InvalidateCache(); // as after a change of the records
                            for (var all = Stopwatch.StartNew(); all.ElapsedMilliseconds < 1_500 && height < Tip - 1; Thread.Sleep(20))
                            {
                                CasterMembershipStore.FollowChain(chain, Tip + 1); // as after a block
                                longest = longest.Zip(SignOnce(++height, s => step = s), Math.Max).ToArray();
                            }
                        }
                        catch (Exception ex) { failed = ex; }
                    }) { IsBackground = true, Priority = ThreadPriority.AboveNormal }; // (the callers take this machine's time too)
                    own.Start();
                    Assert.True(own.Join(20_000), $"{load}: the validator waits still: {step}");
                    Assert.True(failed == null, $"{load}: {step}: {failed}");
                    _out.WriteLine($"{load}, {(grown ? "a grown pool" : "a pool as at the start")}, {Interlocked.Read(ref given)} of {Interlocked.Read(ref answers)} answers: {string.Join(", ", Steps.Zip(longest, (s, ms) => $"{s} {ms} ms"))}");
                    if (longest.All(ms => ms < 1_000)) break;
                }
                Assert.True(longest.All(ms => ms < 1_000), $"{load}: {string.Join(", ", Steps.Zip(longest, (s, ms) => $"{s} {ms} ms"))}");
                Assert.True(Interlocked.Read(ref given) > 0, "the callers are not answered");
            }
            finally
            {
                stop.Cancel();
                await Task.WhenAll(callers);
                ThreadPool.SetMinThreads(workers, io);
            }
        }

        /// <summary>
        /// Requests that wait for a lock the validator signs under leave this node its threads: it needs one as it signs (LiteDB writes on
        /// a thread of the pool), and did they hold them all, each would wait for the other.
        /// </summary>
        [Fact]
        public async Task RequestsThatWaitForTheValidator_LeaveTheNodeItsThreads()
        {
            await Ready(records: 3, transactions: 1);
            var mut = typeof(AttestationGuard).GetField("Mut", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            using var host = new TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            using var client = host.CreateClient();
            Assert.Equal(HttpStatusCode.OK, await Ask(client, $"GetSignedBlock/{Tip + 1}"));
            ThreadPool.GetMinThreads(out var workers, out var io);
            ThreadPool.SetMinThreads(Environment.ProcessorCount + RequestTurns.Places, io);
            var asked = new List<Task<HttpStatusCode>>();
            try
            {
                var free = false;
                for (var round = 0; round < 3 && !free; round++) // (a busy machine, as above)
                {
                    var signs = new Thread(() =>
                    {
                        lock (mut)
                        {
                            for (var i = 0; i < 400; i++) asked.Add(Task.Factory.StartNew(() => Ask(client, $"GetSignedBlock/{Tip + 1}"), CancellationToken.None, TaskCreationOptions.PreferFairness, TaskScheduler.Default).Unwrap());
                            Thread.Sleep(300);
                            free = Task.Factory.StartNew(() => { }, CancellationToken.None, TaskCreationOptions.PreferFairness, TaskScheduler.Default).Wait(400);
                        }
                    }) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
                    signs.Start();
                    signs.Join();
                    Assert.All(await Task.WhenAll(asked).WaitAsync(TimeSpan.FromSeconds(60)), status => Assert.Equal(HttpStatusCode.OK, status));
                }
                Assert.True(free, "no thread is left for the validator");
            }
            finally { ThreadPool.SetMinThreads(workers, io); }
        }

        /// <summary>
        /// The same without a clock: a request of each route is stopped in each store it reads, and meanwhile the validator signs. A
        /// route that reads a store with a lock in hand that a signature needs fails here, one that is yet to be written too.
        /// </summary>
        [Fact]
        public async Task AValidatorSigns_WhileARequestOfAnyRouteIsStoppedInAStoreItReads()
        {
            await Ready(records: 3, transactions: 1);
            SigningRecord.DurableForTests = () => true; // a flush waits for every open read of its store, by design
            using var host = new TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            using var client = host.CreateClient();
            var (waits, stopped, height) = (new List<string>(), 0, 0L);
            foreach (var (route, body) in Gets().Select(r => (r, (string?)null)).Concat(_posts.Select(p => (p.Route, (string?)p.Body))))
            {
                // Nothing a request keeps is kept yet, and what the node itself loads first it has loaded.
                void Afresh()
                {
                    CasterMembershipStore.InvalidateCache();
                    CasterMembershipStore.GetCurrent();
                    AttestationGuard.ForgetMemoryForTests();
                    AttestationGuard.SignedAt(1);
                    typeof(HeldClaimResolver).GetField("_given", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
                }
                var reads = new ConcurrentQueue<string>();
                StoreRoom.OpenForTests = reads.Enqueue;
                Afresh();
                await Ask(client, route, body);
                // Each read in turn; of a store read over and over the first three.
                foreach (var (store, nth) in reads.GroupBy(c => c).SelectMany(g => Enumerable.Range(1, Math.Min(3, g.Count())).Select(n => (g.Key, n))))
                {
                    using var inside = new ManualResetEventSlim();
                    using var goOn = new ManualResetEventSlim();
                    var read = 0;
                    StoreRoom.OpenForTests = c => { if (c == store && Interlocked.Increment(ref read) == nth) { inside.Set(); goOn.Wait(30_000); } };
                    Afresh();
                    var asked = Task.Run(() => Ask(client, route, body));
                    try
                    {
                        while (!inside.Wait(20) && !asked.IsCompleted) { }
                        if (!inside.IsSet) continue; // what it read it keeps now
                        stopped++;
                        var step = "";
                        var signs = Task.Run(() => SignOnce(height = height % (Tip - 2) + 1, s => step = s));
                        if (await Task.WhenAny(signs, Task.Delay(3_000)) == signs) await signs;
                        else waits.Add($"{route} in {store} ({nth}): {step}");
                    }
                    finally
                    {
                        goOn.Set();
                        await asked;
                    }
                }
            }
            Assert.True(waits.Count == 0, "Signing waits for\n  " + string.Join("\n  ", waits));
            _out.WriteLine($"answers: stopped {stopped} times");
            Assert.InRange(stopped, 15, int.MaxValue); // the routes are still asked, and still read
        }

        /// <summary>
        /// The newest record is read without the store's lock, but never in the middle of a change: from the moment the lock's holder
        /// replaces it, whoever asks waits until the change is done.
        /// </summary>
        [Fact]
        public async Task TheNewestRecord_IsReadWhileTheLockIsHeld_ButNotInTheMiddleOfAChange()
        {
            await Ready(records: 3, transactions: 1);
            var mut = typeof(CasterMembershipStore).GetField("Mut", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var newest = CasterMembershipStore.GetCurrent()!;
            using var step = new Barrier(2);
            var holder = Task.Run(() =>
            {
                lock (mut)
                {
                    step.SignalAndWait();
                    step.SignalAndWait();
                    CasterMembershipStore.InvalidateCache();
                    CasterMembershipStore.GetCurrent(); // its own look, within the change, does not end it
                    step.SignalAndWait();
                    step.SignalAndWait();
                }
            });
            step.SignalAndWait();
            Assert.Same(newest, await Task.Run(CasterMembershipStore.GetCurrent).WaitAsync(TimeSpan.FromSeconds(10)));
            step.SignalAndWait();
            step.SignalAndWait();
            var asked = Task.Run(CasterMembershipStore.GetCurrent);
            Assert.NotSame(asked, await Task.WhenAny(asked, Task.Delay(300)));
            step.SignalAndWait();
            await holder;
            Assert.Equal(newest.RecordHash, (await asked)!.RecordHash);
        }

        /// <summary>
        /// While the records are replaced by the peers' history nobody is given the old newest record, which would be read together
        /// with the new ones; and where it fails, the old ones are read again.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheNewestRecord_IsNotGiven_WhileTheHistoryIsReplaced(bool fails)
        {
            await Ready(records: 4, transactions: 1);
            var (newest, kept) = (CasterMembershipStore.GetCurrent()!, CasterMembershipStore.AsStored);
            var theirs = CasterMembershipStore.GetSince(-1);
            theirs[^1].RecordHash = new string('e', 64);
            Task<CasterMembershipRecord?>? asked = null;
            var answeredMeanwhile = false;
            var history = new HistoryRead(theirs, () =>
            {
                if (asked != null) return; // (it is read again once it is stored)
                asked = Task.Run(CasterMembershipStore.GetCurrent);
                answeredMeanwhile = asked.Wait(300);
                if (fails) throw new InvalidOperationException("the store fails");
            });
            Assert.Equal(!fails, CasterMembershipStore.ReplaceHistory(history, 2, newest.RecordHash, Globals.LastBlock.Height, Globals.LastBlock.Hash, out var reason));
            Assert.Equal(fails, reason.Contains("the store fails"));
            Assert.False(answeredMeanwhile);
            var hash = fails ? newest.RecordHash : theirs[^1].RecordHash;
            Assert.Equal(hash, (await asked!.WaitAsync(TimeSpan.FromSeconds(10)))!.RecordHash);
            Assert.Equal(hash, CasterMembershipStore.GetCurrent()!.RecordHash);
            Assert.Equal(hash, CasterMembershipStore.GetBySeq(newest.RecordSeq)!.RecordHash);
            Assert.NotEqual(kept, CasterMembershipStore.AsStored);
        }

        /// <summary>Records of a peer that tell when they are read.</summary>
        private sealed class HistoryRead : IReadOnlyList<CasterMembershipRecord>
        {
            private readonly List<CasterMembershipRecord> _records;
            private readonly Action _read;
            public HistoryRead(List<CasterMembershipRecord> records, Action read) => (_records, _read) = (records, read);
            public CasterMembershipRecord this[int index] => _records[index];
            public int Count => _records.Count;
            public IEnumerator<CasterMembershipRecord> GetEnumerator() { _read(); return _records.GetEnumerator(); }
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        /// <summary>
        /// The start of the committee's term is looked for once for each change of the records, however far back it lies, and the
        /// answer is the one a walk through the records gives.
        /// </summary>
        [Fact]
        public async Task TheTermIsWalkedOnce_AndAsTheRecordsStand()
        {
            await Ready(records: 40, transactions: 1);
            var reads = 0;
            StoreRoom.OpenForTests = c => { if (c == MembershipRows) Interlocked.Increment(ref reads); };
            string? Asked(long height, out int read)
            {
                reads = 0;
                using var request = StoreRoom.ForARequest("a");
                var why = VreeService.StandDownReason(height);
                read = reads;
                return why;
            }
            CasterMembershipStore.InvalidateCache();
            CasterMembershipStore.GetCurrent();
            Assert.Null(Asked(Tip + 1, out var first));
            Assert.InRange(first, 1, 5); // all forty at once
            Assert.Null(Asked(Tip + 1, out var second));
            Assert.InRange(second, 0, 5);

            // An election far below, its term long over: the committee it began stands down.
            var elected = _records[4];
            elected.ChangeType = VreeElection.EmergencyElectionChangeType;
            elected.EffectiveFromHeight = 5;
            elected.LapseHeight = 10;
            DbContext.DB_Config!.GetCollection<CasterMembershipRecord>(MembershipRows).Update(elected.RecordSeq, elected);
            CasterMembershipStore.InvalidateCache();
            var height = 10 + VreeElection.HandoverBlocks;
            Assert.False(VreeElection.Lapsed(CasterMembershipStore.GetForHeight(height), height, CasterMembershipStore.GetBySeq));
            foreach (var h in new[] { height, height + 1, Tip + 1 })
                Assert.Equal(VreeElection.Lapsed(CasterMembershipStore.GetForHeight(h), h, CasterMembershipStore.GetBySeq), Asked(h, out _) != null);
            Assert.True(VreeElection.Lapsed(CasterMembershipStore.GetForHeight(Tip + 1), Tip + 1, CasterMembershipStore.GetBySeq));
            Assert.Contains("term is over", Asked(Tip + 1, out _));
        }

        /// <summary>A block that changes no record leaves what is kept of them; a change that fails half way does not.</summary>
        [Fact]
        public async Task WhatIsKeptOfTheRecords_OutlastsABlock_ButNotAChangeThatFailed()
        {
            await Ready(records: 5, transactions: 1);
            (Globals.VreeActivationHeight, Globals.SlashableMessageV2Height, Globals.ReleaseProofHeight) = (_priorVree, _priorV2, _priorProof);
            var kept = CasterMembershipStore.AsStored;
            var tip = Tip;
            Assert.True(await BlockValidatorService.ValidateBlock(Relayed(NextBlock(Casters.Take(3), null)), false, skipCasterCheck: true));
            Assert.Equal(tip + 1, Tip);
            Assert.Equal(kept, CasterMembershipStore.AsStored);

            var (newest, before) = (_records[^1], CasterMembershipStore.GetBySeq(4)!);
            Assert.Equal(newest.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);
            before.RecordSeq = 5; // what it puts back in place of the newest, and then it fails
            Assert.Throws<NullReferenceException>(() => { CasterMembershipStore.RestoreRecordsFrom(newest, new List<CasterMembershipRecord> { before, null! }); });
            Assert.NotEqual(kept, CasterMembershipStore.AsStored);
            Assert.Equal(before.RecordHash, CasterMembershipStore.GetCurrent()!.RecordHash);

            // A record that is refused, or cannot even be judged, changes nothing, whoever announces it.
            kept = CasterMembershipStore.AsStored;
            var garbled = Record(5, Tip + 5, newest.PrevRecordHash, Casters.Take(4), CasterMembershipStore.BootstrapResetChangeType);
            garbled.Casters = new List<CasterInfo> { null! };
            Assert.Throws<NullReferenceException>(() => { CasterMembershipStore.TryAppend(garbled, out _); });
            garbled.RecordSeq = 6;
            Assert.ThrowsAny<Exception>(() => { if (!CasterMembershipStore.TryAppend(garbled, out var why)) throw new InvalidOperationException(why); });
            Assert.Equal(kept, CasterMembershipStore.AsStored);
        }

        /// <summary>Where the genesis that switches certificates on could not be read, at the first look or as it was adopted, the next look at the records does it.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CertificatesAreSwitchedOn_ByTheNextLook_WhereTheFirstFailed(bool adopted)
        {
            await Start();
            var seeds = Casters.Take(CasterMembershipStore.GenesisMinSeedSignatures).ToList();
            seeds.ForEach(s => Globals.BootstrapCasterAddresses.Add(s.Address));
            var genesis = Signed(CasterMembershipStore.BuildGenesisRecord(7), seeds);
            var enforced = Globals.CertEnforceHeight;
            try
            {
                CasterMembershipStore.ClearAllForOperatorReset(); // (nothing is switched on)
                if (!adopted) DbContext.DB_Config!.GetCollection<CasterMembershipRecord>(MembershipRows).Insert(0L, genesis);
                CasterMembershipStore.InvalidateCache();
                var looks = 0;
                StoreRoom.OpenForTests = c => { if (c == MembershipRows && ++looks == 2) throw new InvalidOperationException("the store fails"); };
                using (StoreRoom.ForARequest("a"))
                    Assert.Throws<InvalidOperationException>(() => { if (adopted) CasterMembershipStore.TryAppend(genesis, out _); else CasterMembershipStore.GetCurrent(); });
                Assert.Equal(long.MaxValue, Globals.CertEnforceHeight);
                Assert.NotNull(CasterMembershipStore.GetCurrent());
                Assert.Equal(7, Globals.CertEnforceHeight);
            }
            finally
            {
                StoreRoom.OpenForTests = null;
                seeds.ForEach(s => Globals.BootstrapCasterAddresses.Remove(s.Address));
                CasterMembershipStore.ClearAllForOperatorReset();
                Globals.CertEnforceHeight = enforced;
            }
        }

        /// <summary>The history is written out once for each change of the records, and an answer is what it was: the records after the one asked for.</summary>
        [Fact]
        public async Task TheHistoryIsAnsweredAsStored_AfterEveryChange()
        {
            await Ready(records: 5, transactions: 1);
            using var host = new TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            using var client = host.CreateClient();
            var reads = 0;
            StoreRoom.OpenForTests = c => { if (c == MembershipRows) Interlocked.Increment(ref reads); };

            async Task IsAsStored(int newest)
            {
                foreach (var since in new long[] { long.MinValue, -2, -1, 0, 1, 2, 4, 5, 6, long.MaxValue })
                {
                    using var answer = await client.GetAsync($"/valapi/Validator/GetMembershipRecord/{since}");
                    Assert.Equal("text/plain; charset=utf-8", answer.Content.Headers.ContentType!.ToString());
                    var stored = CasterMembershipStore.GetSince(since);
                    Assert.Equal(JsonConvert.SerializeObject(new MembershipRecordResponse { HeadSeq = newest, Records = stored }), await answer.Content.ReadAsStringAsync());
                }
            }

            await IsAsStored(5);
            Assert.Equal(1, reads);
            // The next record, as a member announces it: refused first, which changes nothing.
            var next = Next(_records[^1], Casters.Take(3), "Demotion", Casters[3].Address, CasterMembershipStore.ComputeRotationEffectiveHeight(50, Tip));
            var forged = JsonConvert.DeserializeObject<CasterMembershipRecord>(JsonConvert.SerializeObject(next))!;
            forged.Signatures.RemoveAt(0);
            Assert.Equal(HttpStatusCode.Conflict, await Ask(client, "AnnounceMembershipRecord", JsonConvert.SerializeObject(forged)));
            reads = 0;
            await IsAsStored(5);
            Assert.Equal(0, reads);
            Assert.True(CasterMembershipStore.TryAppend(next, out var why), why);
            await IsAsStored(6);
            Assert.Equal(1, reads);
            // And one that is taken away again.
            Assert.True(CasterMembershipStore.RestoreRecordsFrom(next, new List<CasterMembershipRecord>()));
            await IsAsStored(5);
            CasterMembershipStore.ClearAllForOperatorReset();
            await IsAsStored(-1);
        }

        /// <summary>What this caster signed is given as one kept text while it stands, and anew once it is another.</summary>
        [Fact]
        public async Task ASignedBlockIsGivenAsItStands()
        {
            await Ready(records: 3, transactions: 2);
            var reads = 0;
            StoreRoom.OpenForTests = c => { if (c == "rsrv_attestation_signed_block") Interlocked.Increment(ref reads); };
            byte[] Given() { using var request = StoreRoom.ForARequest("a"); return HeldClaimResolver.OwnText(Tip + 1); }
            string AsItStands() => JsonConvert.SerializeObject(HeldClaimResolver.Own(Tip + 1));

            var first = Given();
            Assert.Contains(_signed.Hash, Encoding.UTF8.GetString(first));
            Assert.Equal(AsItStands(), Encoding.UTF8.GetString(first));
            reads = 0;
            Assert.Same(first, Given());
            Assert.Equal(0, reads);
            Assert.Equal(JsonConvert.SerializeObject(new HeldClaimResolver.Answer { Height = Tip + 2 }), Encoding.UTF8.GetString(HeldClaimResolver.OwnText(Tip + 2)));

            // Given up, and another block signed there.
            Globals.ReleaseProofHeight = long.MaxValue;
            Assert.True(AttestationGuard.Release(_signed.Height, _signed.Hash));
            var later = Relayed(_signed);
            later.Timestamp += 10;
            later.Hash = later.GetBlockHash();
            Assert.True(AttestationGuard.SignFor(later, out var why) != null, why);
            var second = Encoding.UTF8.GetString(Given());
            Assert.Contains(later.Hash, second);
            Assert.Equal(AsItStands(), second);
        }

        /// <summary>
        /// The signing record is told from memory and asks no store, and what it says is what is on disk: a silence whose flush failed
        /// is read back, and another database has rows of its own.
        /// </summary>
        [Fact]
        public async Task TheSigningRecordIsToldFromMemory_AsItIsOnDisk()
        {
            await Ready(records: 3, transactions: 1);
            var reads = new ConcurrentBag<string>();
            StoreRoom.OpenForTests = reads.Add;
            void AsksNoRow(Action ask)
            {
                reads.Clear();
                using (StoreRoom.ForARequest("a")) ask();
                Assert.DoesNotContain(reads, c => c is SigningRecord.COLLECTION_NAME or SigningRecord.RepairCollectionName);
            }

            Assert.Null(SigningRecord.Refusal(Tip + 1));
            AsksNoRow(() => { Assert.Null(SigningRecord.Refusal(Tip + 1)); Assert.Equal(0, SigningRecord.SilencedThroughReported()); Assert.Equal(0, SigningRecord.SilencedThrough()); });

            Assert.Equal(Tip + 5, SigningRecord.Silence(Tip + 5, "a silence"));
            AsksNoRow(() => { Assert.Contains("a silence", SigningRecord.Refusal(Tip + 1)); Assert.Equal(Tip + 5, SigningRecord.SilencedThroughReported()); });

            // In the store, but the flush failed: not known to be on disk, so read there, and it holds.
            SigningRecord.DurableForTests = () => false;
            Assert.Equal(-1, SigningRecord.Silence(Tip + 9, "a longer one"));
            SigningRecord.DurableForTests = null;
            Assert.Contains("a longer one", SigningRecord.Refusal(Tip + 9));
            AsksNoRow(() => Assert.Contains("a longer one", SigningRecord.Refusal(Tip + 9)));

            var config = DbContext.DB_Config;
            try
            {
                DbContext.DB_Config = new LiteDB.LiteDatabase(new System.IO.MemoryStream());
                Assert.Null(SigningRecord.Refusal(Tip + 1));
                Assert.True(SigningRecord.RequireFinalityRepair(1, "another state", "a test"));
                Assert.Contains("another state", SigningRecord.Refusal(Tip + 1));
                DbContext.DB_Config.Dispose();
                DbContext.DB_Config = null!;
                Assert.NotNull(SigningRecord.Refusal(Tip + 1)); // no database: it cannot say, and does not sign
            }
            finally { DbContext.DB_Config = config; }
            Assert.Contains("a longer one", SigningRecord.Refusal(Tip + 1));
        }
    }
}
