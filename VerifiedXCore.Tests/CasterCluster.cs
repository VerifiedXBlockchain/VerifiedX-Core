using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Nodes;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;
using VfxBlock = VerifiedXCore.Models.Block;
using VfxTx = VerifiedXCore.Models.Transaction;
using SignatureService = VerifiedXCore.Services.SignatureService;

namespace VerifiedXCore.Tests
{
    /// <summary>What every node of a <see cref="CasterCluster"/> starts from: the same keys, the same committee, the same tip.</summary>
    public sealed class ClusterSetup
    {
        /// <summary>The caster a node is, by its place in <see cref="CasterKeys"/>; -1: none of them (the test itself, which only makes blocks).</summary>
        public int Self { get; set; } = -1;
        public List<string> CasterKeys { get; set; } = new();
        public List<string> ProducerKeys { get; set; } = new();
        public string PayerKey { get; set; } = "";
        /// <summary>The time of the tip the first block builds on.</summary>
        public long StartedAt { get; set; }
        /// <summary>The committee's record and the block that starts the membership chain with it.</summary>
        public string Record { get; set; } = "";
        public string FirstBlock { get; set; } = "";
        /// <summary>Whether the next height is signed in the form that names the chain, or in the one before it.</summary>
        public bool NamesTheChain { get; set; } = true;
        /// <summary>Whether the next height's block commits to its transactions as they are written (Globals.TransactionsAsWrittenHeight).</summary>
        public bool AsWritten { get; set; }
        /// <summary>Whether the casters' log is on, with which each shows its rounds on the screen.</summary>
        public bool ShowsItsRounds { get; set; }

        public static string CasterIp(int i) => $"10.8.0.{i + 1}";
        public static string ProducerIp(int i) => $"10.7.0.{i + 1}";
    }

    /// <summary>A node at the tip a cluster starts from, with the membership chain started there and certificates required from the next height.</summary>
    public abstract class ClusterGround : MembershipChainTestBase
    {
        private readonly long _priorV2 = Globals.SlashableMessageV2Height, _priorProof = Globals.ReleaseProofHeight, _priorAsWritten = Globals.TransactionsAsWrittenHeight;
        private readonly string _priorAnchorJson = Globals.MembershipAnchorRecordJson;
        private readonly ConcurrentDictionary<string, NetworkValidator> _priorValidators = Globals.NetworkValidators;
        private readonly bool _priorResumed = CasterSeatService.ResumeConfirmed;

        private protected readonly List<V> Producers = new();
        private protected V Payer = null!;

        public override void Dispose()
        {
            Globals.SlashableMessageV2Height = _priorV2;
            Globals.ReleaseProofHeight = _priorProof;
            Globals.TransactionsAsWrittenHeight = _priorAsWritten;
            Globals.MembershipAnchorRecordJson = _priorAnchorJson;
            Globals.NetworkValidators = _priorValidators;
            CasterSeatService.ResumeConfirmed = _priorResumed;
            ConsensusMessageFormatter.ForgetGenesisForTests();
            AttestationGuard.ResetForTests();
            SigningRecord.ResetForTests();
            ProofUtility.ClearProofGenerationCache();
            base.Dispose();
        }

        private protected static string Secret(V key) => key.Key.secret.ToString("x");

        private protected static V FromSecret(string secret)
        {
            var key = new PrivateKey("secp256k1", BigInteger.Parse("0" + secret, System.Globalization.NumberStyles.HexNumber));
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return new V(key, pub, AccountData.GetHumanAddress(pub));
        }

        /// <summary>The casters, <paramref name="producers"/> producers in the order the next height elects them, and the first block.</summary>
        private protected async Task<ClusterSetup> NewSetup(int producers, bool namesTheChain = true, int casters = 5, bool asWritten = false)
        {
            var setup = new ClusterSetup
            {
                CasterKeys = Enumerable.Range(0, casters).Select(_ => Secret(NewKey())).ToList(),
                ProducerKeys = Enumerable.Range(0, producers).Select(_ => Secret(NewKey())).ToList(),
                PayerKey = Secret(NewKey()), StartedAt = TimeUtil.GetTime() - 60, NamesTheChain = namesTheChain, AsWritten = asWritten,
            };
            var committee = setup.CasterKeys.Select(FromSecret).ToList();
            var record = new CasterMembershipRecord
            {
                RecordSeq = 3, EffectiveFromHeight = 50, PrevRecordHash = "none", ChangeType = "Promotion", ChangedAddress = committee[^1].Address,
                Casters = committee.Select((c, i) => new CasterInfo { Address = c.Address, PeerIP = ClusterSetup.CasterIp(i), PublicKey = c.Pub })
                    .OrderBy(c => c.Address, StringComparer.Ordinal).ToList(),
            };
            record.RecordHash = CasterMembershipStore.ComputeRecordHash(record);
            setup.Record = JsonConvert.SerializeObject(Signed(record, committee.Take(casters / 2 + 1)));
            await Stand(setup);
            // Who is elected at the next height goes by the tip's hash: the producers are put in that order.
            var order = setup.ProducerKeys.OrderBy(k => ProofUtility.ComputeVrf(FromSecret(k).Pub, Tip + 1, Globals.LastBlock.Hash).VrfNumber).ToList();
            setup.ProducerKeys = order;
            Producers.Clear();
            Producers.AddRange(order.Select(FromSecret));
            return setup;
        }

        /// <summary>Puts this process's node at the cluster's tip: the block that starts the membership chain, validated and committed.</summary>
        private protected async Task Stand(ClusterSetup setup)
        {
            Casters.Clear();
            Casters.AddRange(setup.CasterKeys.Select(FromSecret));
            Producers.Clear();
            Producers.AddRange(setup.ProducerKeys.Select(FromSecret));
            Payer = FromSecret(setup.PayerKey);
            foreach (var (key, balance) in Casters.Select(c => (c, 10M)).Concat(Producers.Select(p => (p, 5_000M))).Append((Payer, 1_000M)))
                StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key.Address, Balance = balance, Nonce = 0 });
            Globals.NetworkValidators = new ConcurrentDictionary<string, NetworkValidator>();
            for (var i = 0; i < Producers.Count; i++)
                Globals.NetworkValidators[Producers[i].Address] = new NetworkValidator
                {
                    Address = Producers[i].Address, IPAddress = ClusterSetup.ProducerIp(i), PublicKey = Producers[i].Pub, IsFullyTrusted = true,
                    LastSeen = TimeUtil.GetTime(), CheckFailCount = 0,
                };

            await Start();
            Globals.LastBlock.Timestamp = setup.StartedAt;
            StateTreiStatusService.SetSynced(Tip);
            var record = JsonConvert.DeserializeObject<CasterMembershipRecord>(setup.Record)!;
            Hold(record);
            Globals.MembershipChainHeight = Tip + 1;
            Globals.MembershipAnchorRecordHash = record.RecordHash;
            Globals.MembershipAnchorRecordJson = setup.Record;
            MembershipChain.ResetForTests();
            if (setup.FirstBlock.Length == 0)
                setup.FirstBlock = JsonConvert.SerializeObject(BlockBy(Payer, setup.StartedAt + 1, new List<CasterMembershipRecord> { record }));
            var first = JsonConvert.DeserializeObject<VfxBlock>(setup.FirstBlock)!;
            Assert.True(await BlockValidatorService.ValidateBlock(first, false), "the first block was refused: "
                + string.Join(", ", BlockDiagnostics.RollbackSnapshot().Select(r => r.Location).TakeLast(3)));

            CasterSeatService.ResumeConfirmed = true;
            SigningRecord.ResetForTests();
            AttestationGuard.ResetForTests();
            AttestationGuard.UseDatabaseStoreForTests();
            ConsensusMessageFormatter.UseGenesisForTests(new string('0', 64));
            Globals.CertEnforceHeight = Tip + 1;
            Globals.SlashableMessageV2Height = Globals.ReleaseProofHeight = setup.NamesTheChain ? Tip + 1 : long.MaxValue;
            Globals.TransactionsAsWrittenHeight = setup.AsWritten ? Tip + 1 : long.MaxValue;
        }

        /// <summary>The next block, made by <paramref name="producer"/> at <paramref name="time"/> with these transactions.</summary>
        private protected static VfxBlock BlockBy(V producer, long time, List<CasterMembershipRecord>? run = null, params VfxTx[] transactions)
        {
            var (height, prev) = (Tip + 1, Globals.LastBlock.Hash);
            var reward = new VfxTx { FromAddress = "Coinbase_BlkRwd", ToAddress = producer.Address, TransactionType = TransactionType.TX, Timestamp = time, Amount = 0.0M };
            reward.Build();
            var txs = new List<VfxTx> { reward };
            txs.AddRange(transactions);
            var block = new VfxBlock
            {
                Height = height, Version = BlockVersionUtility.GetBlockVersion(height), PrevHash = prev, Timestamp = time, NumOfTx = txs.Count, Validator = producer.Address,
                ValidatorAnswer = ProofUtility.ComputeVrf(producer.Pub, height, VrfSeed.ThirdInput(height, prev) ?? prev).ProofHash,
                ChainRefId = "test-chain", Transactions = txs, MembershipRun = run,
            };
            block.MerkleRoot = block.MerkleRootOf();
            block.Hash = block.GetBlockHash();
            block.ValidatorSignature = SignatureService.CreateSignature(block.Hash, producer.Key, producer.Pub);
            return block;
        }

        /// <summary>A payment from the cluster's payer.</summary>
        private protected VfxTx Payment(string to, decimal amount = 1.5M, long nonce = 0, string? data = null)
        {
            var tx = new VfxTx
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Payer.Address, ToAddress = to, Amount = amount, Fee = data == null ? 0.00001M : 0.01M, Nonce = nonce,
                TransactionType = TransactionType.TX, Data = data,
            };
            tx.Build();
            tx.Signature = SignatureService.CreateSignature(tx.Hash, Payer.Key, Payer.Pub);
            return tx;
        }

        /// <summary>
        /// A block of the first producer's as large as a block may be, and <paramref name="over"/> bytes more: full of payments,
        /// each measured with what a node fills in on it (or not, with <paramref name="asServed"/>), and a text outside the hash
        /// that makes up what is missing.
        /// </summary>
        private protected VfxBlock LargestBlock(int over = 0, bool asServed = false)
        {
            var payments = Enumerable.Range(0, 360).Select(n => Payment(Casters[1].Address, 0.1M, n, new string('y', 28_000))).ToList();
            while (true)
            {
                var block = BlockBy(Producers[0], TimeUtil.GetTime(), null, payments.ToArray());
                block.StateRoot = "";
                var widest = Relayed(block);
                if (!asServed) widest.Transactions = widest.Transactions.Select(TransactionValidatorService.AsCarriedInABlock).ToList();
                var missing = PeerReplyLimits.MaxBlockBytes + over - Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(widest));
                Assert.True(missing >= 0);
                if (missing <= 60_000)
                {
                    block.StateRoot = new string('s', missing);
                    return block;
                }
                payments.Add(Payment(Casters[1].Address, 0.1M, payments.Count, new string('y', 28_000)));
            }
        }

        /// <summary>The same block, by its hash and its producer's signature, with its last transaction's signature spoiled.</summary>
        private protected static VfxBlock Damaged(VfxBlock block)
        {
            var copy = Relayed(block);
            var other = NewKey();
            copy.Transactions.Last().Signature = SignatureService.CreateSignature(copy.Transactions.Last().Hash, other.Key, other.Pub);
            Assert.Equal(block.Hash, copy.GetBlockHash());
            Assert.Equal(block.Height < Globals.TransactionsAsWrittenHeight, copy.HasItsRoot());
            return copy;
        }
    }

    /// <summary>
    /// One caster of a <see cref="CasterCluster"/>: a node in an assembly context of its own, so with its own globals and its
    /// own database, whose real casting loop runs and whose real validator routes answer. It is reached and it reaches out
    /// with plain text only, as the types of one context are not those of another.
    /// </summary>
    public sealed class ClusterCaster : ClusterGround
    {
        private static ClusterCaster? _node;
        private static TestServer? _routes;
        private static HttpClient? _client;

        public static async Task Boot(string setupJson, Func<int, string, string, string?, CancellationToken, Task<(int Status, string Body)>> wire)
        {
            _node = new ClusterCaster();
            var setup = JsonConvert.DeserializeObject<ClusterSetup>(setupJson)!;
            await _node.Stand(setup);
            var self = _node.Casters[setup.Self];
            Globals.CLIVersion = "999.0.0";
            Globals.StopConsoleOutput = Globals.StopValConsoleOutput = !setup.ShowsItsRounds;
            Globals.CasterLogEnabled = setup.ShowsItsRounds || ClusterLogs.Folder != null;
            Globals.BlockTime = 2_000;
            Globals.BlockTimeMin = 1_000;
            Globals.BlockTimeMax = 2_000;
            AccountData.GetAccounts().InsertSafe(new Account { Address = self.Address, PublicKey = self.Pub, PrivateKey = Secret(self), IsValidating = true });
            Globals.ValidatorAddress = self.Address;
            Globals.IsBlockCaster = true;
            Globals.BlockCasters = new ConcurrentBag<Peers>(_node.Casters.Select((c, i) => new Peers
            {
                ValidatorAddress = c.Address, PeerIP = ClusterSetup.CasterIp(i), ValidatorPublicKey = c.Pub, WalletVersion = Globals.CLIVersion, IsValidator = true,
            }));
            Globals.SyncKnownCastersFromBlockCasters();
            Globals.HttpClientFactory = new Wire(setup.Self, wire);
            BlockcasterNode.HubContext = new Hub(setup.Self, wire);
            _routes = new TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            _client = _routes.CreateClient();
        }

        private static Task? _loop;

        /// <summary>Starts the node's own casting loop.</summary>
        public static void Cast() =>
            _loop = (Task)typeof(BlockcasterNode).GetMethod("StartCastingRounds", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;

        /// <summary>The loop ends at its next turn; nothing is answered any more.</summary>
        public static void Stop()
        {
            Globals.ValidatorAddress = "";
            _client?.Dispose();
            _routes?.Dispose();
        }

        public static void Close() => _node?.Dispose();

        /// <summary>Why this caster's loop ended, if it did.</summary>
        public static string? Ended() => _loop?.Exception?.ToString();

        /// <summary>What this caster's validator port answers.</summary>
        public static async Task<(int Status, string Body)> Serve(string method, string pathAndQuery, string? body)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), pathAndQuery);
            if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await _client!.SendAsync(request);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        /// <summary>What a caster this one is connected to pushes.</summary>
        public static Task Hear(string type, string data, string ip) => BlockcasterNode.ProcessData(type, data, ip);

        public static (long Height, string Hash) At() => (Globals.LastBlock.Height, Globals.LastBlock.Hash);

        public static string? SignedAt(long height) => AttestationGuard.SignedAt(height);

        /// <summary>This caster signs a block before the rounds begin.</summary>
        public static void Signs(string block) => Assert.NotNull(AttestationGuard.SignFor(JsonConvert.DeserializeObject<VfxBlock>(block)!, out _));

        public static string Log()
        {
            CasterLogUtility.Flush();
            var folder = Path.GetFullPath(Globals.CustomPath!);
            var file = Directory.GetFiles(folder, "caster*", SearchOption.AllDirectories).FirstOrDefault();
            if (file == null) return "(no log)";
            using var read = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return read.ReadToEnd();
        }

        private sealed class Wire : IHttpClientFactory
        {
            private readonly int _self;
            private readonly Func<int, string, string, string?, CancellationToken, Task<(int, string)>> _wire;
            public Wire(int self, Func<int, string, string, string?, CancellationToken, Task<(int, string)>> wire) => (_self, _wire) = (self, wire);
            public HttpClient CreateClient(string name) => new(new Handler(this)) { Timeout = NodeHttp.FactoryClientTimeout };

            private sealed class Handler : HttpMessageHandler
            {
                private readonly Wire _of;
                public Handler(Wire of) => _of = of;
                protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                {
                    var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
                    var (status, answer) = await _of._wire(_of._self, request.Method.Method, request.RequestUri!.ToString(), body, ct).WaitAsync(ct);
                    if (status == 0) throw new HttpRequestException("no such address");
                    return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(answer, Encoding.UTF8), RequestMessage = request };
                }
            }
        }

        /// <summary>This caster's hub: what it pushes to all its connections goes over the wire as "HUB".</summary>
        private sealed class Hub : IHubContext<P2PBlockcasterServer>, IHubClients, IClientProxy
        {
            private readonly int _self;
            private readonly Func<int, string, string, string?, CancellationToken, Task<(int, string)>> _wire;
            public Hub(int self, Func<int, string, string, string?, CancellationToken, Task<(int, string)>> wire) => (_self, _wire) = (self, wire);
            public IHubClients Clients => this;
            public IGroupManager Groups => throw new NotSupportedException();
            public IClientProxy All => this;
            public Task SendCoreAsync(string method, object?[] args, CancellationToken ct = default)
            {
                if (method == "GetCasterMessage" && args.Length >= 2)
                    _ = _wire(_self, "HUB", (string)args[0]!, (string)args[1]!, CancellationToken.None);
                return Task.CompletedTask;
            }
            public IClientProxy AllExcept(IReadOnlyList<string> excluded) => this;
            public IClientProxy Client(string connectionId) => this;
            public IClientProxy Clients_(IReadOnlyList<string> ids) => this;
            IClientProxy IHubClients<IClientProxy>.Clients(IReadOnlyList<string> connectionIds) => this;
            public IClientProxy Group(string groupName) => this;
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excluded) => this;
            public IClientProxy Groups_(IReadOnlyList<string> names) => this;
            IClientProxy IHubClients<IClientProxy>.Groups(IReadOnlyList<string> groupNames) => this;
            public IClientProxy User(string userId) => this;
            public IClientProxy Users(IReadOnlyList<string> userIds) => this;
        }
    }

    /// <summary>The casters' own logs of a run, written to the folder the variable CLUSTER_LOGS names; off without it.</summary>
    internal static class ClusterLogs
    {
        public static readonly string? Folder = Environment.GetEnvironmentVariable("CLUSTER_LOGS") is { Length: > 0 } f ? f : null;

        public static void Open()
        {
            if (Folder != null) Directory.CreateDirectory(Folder);
        }

        public static void Write(CasterCluster cluster)
        {
            if (Folder == null) return;
            foreach (var i in cluster.Up) File.WriteAllText(Path.Combine(Folder, $"caster-{i}.txt"), cluster.Log(i));
            File.WriteAllLines(Path.Combine(Folder, "wire.txt"), cluster.Wired);
        }
    }

    /// <summary>
    /// Casters that run the node's own casting loop side by side, each in an assembly context of its own, joined by a wire the
    /// test holds: it says what the producers serve to whom and who is silent, and may answer in a caster's place.
    /// </summary>
    internal sealed class CasterCluster : IDisposable
    {
        /// <summary>The node's own code, and what keeps state or types of it, is loaded once a caster; the rest is shared.</summary>
        private sealed class Context : AssemblyLoadContext
        {
            public static readonly string Folder = Path.GetDirectoryName(typeof(CasterCluster).Assembly.Location)!;
            private static readonly HashSet<string> Own = new(StringComparer.OrdinalIgnoreCase) { "VerifiedXCore", "VerifiedXCore.Tests", "LiteDB", "Trillium" };
            public Context(int caster) : base("caster-" + caster, isCollectible: true) { }
            protected override Assembly? Load(AssemblyName name) =>
                Own.Contains(name.Name!) ? LoadFromAssemblyPath(Path.Combine(Folder, name.Name + ".dll")) : null;
        }

        private readonly Dictionary<int, (Context Context, Type Caster)> _casters = new();
        private volatile bool _over;

        /// <summary>What a producer answers a caster that asks it for its block: (producer, caster) → the block's text, or null for none.</summary>
        public Func<int, int, string?> Serves = (_, _) => null;
        /// <summary>What a caster's port gives back: (from, to, path, what the caster itself answers) → the answer that arrives.</summary>
        public Func<int, int, string, Func<Task<(int Status, string Body)>>, Task<(int Status, string Body)>> Answers = (_, _, _, itself) => itself();
        public readonly ConcurrentQueue<string> Wired = new();

        /// <summary>Starts the casters <paramref name="up"/>, each at the setup's tip; the others are silent.</summary>
        public static async Task<CasterCluster> Start(ClusterSetup setup, params int[] up)
        {
            ClusterLogs.Open();
            var cluster = new CasterCluster();
            await Task.WhenAll(up.Select(i => Task.Run(async () =>
            {
                var context = new Context(i);
                var mine = JsonConvert.DeserializeObject<ClusterSetup>(JsonConvert.SerializeObject(setup))!;
                mine.Self = i;
                var caster = context.LoadFromAssemblyPath(Path.Combine(Context.Folder, "VerifiedXCore.Tests.dll")).GetType(typeof(ClusterCaster).FullName!)!;
                lock (cluster._casters) cluster._casters[i] = (context, caster);
                // The routes are found by the assembly's name: in this caster's context.
                using var _ = context.EnterContextualReflection();
                Func<int, string, string, string?, CancellationToken, Task<(int, string)>> wire = cluster.Carry;
                await (Task)Call(caster, nameof(ClusterCaster.Boot), JsonConvert.SerializeObject(mine), wire)!;
            })));
            return cluster;
        }

        private static object? Call(Type caster, string method, params object?[] args)
        {
            try { return caster.GetMethod(method, BindingFlags.Public | BindingFlags.Static)!.Invoke(null, args); }
            catch (TargetInvocationException ex) { throw new InvalidOperationException($"{method}: {ex.InnerException}", ex.InnerException); }
        }

        /// <summary>The casters that run.</summary>
        public int[] Up => _casters.Keys.OrderBy(k => k).ToArray();

        public void Cast()
        {
            foreach (var i in Up) Call(_casters[i].Caster, nameof(ClusterCaster.Cast));
        }

        public (long Height, string Hash) At(int caster) => ((long, string))Call(_casters[caster].Caster, nameof(ClusterCaster.At))!;
        public string? SignedAt(int caster, long height) => (string?)Call(_casters[caster].Caster, nameof(ClusterCaster.SignedAt), height);
        public string Log(int caster) => (string)Call(_casters[caster].Caster, nameof(ClusterCaster.Log))!;
        public void Signs(int caster, string block) => Call(_casters[caster].Caster, nameof(ClusterCaster.Signs), block);

        /// <summary>Asks a caster's own validator port, as another caster would.</summary>
        public Task<(int Status, string Body)> Ask(int caster, string method, string path, string? body = null) =>
            (Task<(int, string)>)Call(_casters[caster].Caster, nameof(ClusterCaster.Serve), method, path, body)!;

        private async Task<(int, string)> Carry(int from, string method, string uri, string? body, CancellationToken ct)
        {
            if (_over) return (0, "");
            if (method == "HUB")
            {
                foreach (var to in _casters.Keys.Where(k => k != from))
                    _ = Task.Run(() => (Task)Call(_casters[to].Caster, nameof(ClusterCaster.Hear), uri, body, ClusterSetup.CasterIp(from))!);
                return (200, "");
            }
            var target = new Uri(uri);
            var path = target.PathAndQuery;
            var place = int.Parse(target.Host.Split('.')[3]) - 1;
            if (target.Host.StartsWith("10.7.0."))
                return (200, path.Contains("/GetWalletVersion") ? "999.0.0" : path.Contains("/ProducerReady") ? "true"
                    : path.Contains("/GetBlockHeight") ? "999999" : path.Contains("/VerifyBlock/") ? Serves(place, from) ?? "0" : "0");
            if (!target.Host.StartsWith("10.8.0.")) return (0, "");
            Wired.Enqueue($"{DateTime.UtcNow:HH:mm:ss.fff} {from}->{place} {method} {path.Replace("/valapi/validator/", "")}");
            return !_casters.ContainsKey(place) ? (0, "") : await Answers(from, place, path, () => Ask(place, method, path, body));
        }

        /// <summary>Waits until every caster named has the height, or the time is over; returns whether they do.</summary>
        public async Task<bool> Reaches(long height, TimeSpan within, params int[] casters)
        {
            var until = DateTime.UtcNow + within;
            while (DateTime.UtcNow < until)
            {
                if (casters.All(i => At(i).Height >= height)) return true;
                foreach (var i in casters)
                    if ((string?)Call(_casters[i].Caster, nameof(ClusterCaster.Ended)) is { } why) throw new InvalidOperationException($"caster {i}'s loop ended: {why}");
                await Task.Delay(100);
            }
            return casters.All(i => At(i).Height >= height);
        }

        public void Dispose()
        {
            _over = true;
            foreach (var (_, (_, caster)) in _casters) try { Call(caster, nameof(ClusterCaster.Stop)); } catch { }
            Thread.Sleep(300);
            foreach (var (_, (context, caster)) in _casters)
            {
                try { Call(caster, nameof(ClusterCaster.Close)); } catch { }
                try { context.Unload(); } catch { }
            }
        }
    }
}
