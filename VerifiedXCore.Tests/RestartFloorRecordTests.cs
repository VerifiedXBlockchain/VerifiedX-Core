using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The signing record survives every automatic path, and only the operator lifts the restart floor. A deep reorg
    /// through ForkRecoveryUtility.DeepReorgAsync keeps every claim, election mark and silence; only the three classes that
    /// own them write those collections; and the resume statement is an operator route of the wallet API on this machine,
    /// never a route of the validator port peers reach.
    /// </summary>
    [Collection("DbContextSequential")]
    public class RestartFloorRecordTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly bool _priorResyncing = Globals.IsResyncing;
        private readonly bool _priorStopTimers = Globals.StopAllTimers;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly long _priorCertEnforce = Globals.CertEnforceHeight;
        private readonly long _priorV2 = Globals.SlashableMessageV2Height;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly IHttpClientFactory _priorFactory = Globals.HttpClientFactory;
        private readonly bool _priorApiEnabled = Startup.APIEnabled;
        private readonly System.Security.SecureString? _priorToken = Globals.APIToken;

        public RestartFloorRecordTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"restart_floor_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            AttestationGuard.UseDatabaseStoreForTests();
            SigningRecord.ResetForTests();
        }

        public void Dispose()
        {
            SigningRecord.ResetForTests();
            AttestationGuard.ResetForTests();
            SnapshotRestoreUtility.ClearStateDestroyed();
            try { DbContext.CloseDB(); } catch { }
            Globals.LastBlock = _priorLastBlock;
            Globals.IsResyncing = _priorResyncing;
            Globals.StopAllTimers = _priorStopTimers;
            Globals.IsChainSynced = _priorSynced;
            Globals.CertEnforceHeight = _priorCertEnforce;
            Globals.SlashableMessageV2Height = _priorV2;
            Globals.ValidatorAddress = _priorValidator!;
            Globals.HttpClientFactory = _priorFactory;
            Startup.APIEnabled = _priorApiEnabled;
            Globals.APIToken = _priorToken;
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static Block AddBlock(long height)
        {
            var block = new Block
            {
                Height = height, Hash = $"hash-{height}", PrevHash = $"hash-{height - 1}", StateRoot = $"root-{height}", Timestamp = TimeUtil.GetTime(),
                Transactions = new List<Transaction>(),
            };
            BlockchainData.GetBlocks().InsertSafe(block);
            return block;
        }

        /// <summary>One peer's validator API, serving one block.</summary>
        private sealed class ServesBlock : IHttpClientFactory
        {
            private readonly Block _block;
            public ServesBlock(Block block) => _block = block;
            public HttpClient CreateClient(string name) => new(new Handler(_block));
            private sealed class Handler : HttpMessageHandler
            {
                private readonly Block _block;
                public Handler(Block block) => _block = block;
                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                    Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith($"/GetBlock/{_block.Height}")
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(_block)) }
                        : new HttpResponseMessage(HttpStatusCode.NotFound));
            }
        }

        private static int Count(string collection) => DbContext.DB_Config!.GetCollection(collection).Count();

        // ── §10.7 ─────────────────────────────────────────────────────────────────────────────────────────────────

        [Fact(Timeout = 120_000)]
        public async Task ADeepReorg_KeepsEveryClaim_ElectionMark_AndSilence()
        {
            Block tip = null!;
            for (long h = 1; h <= 30; h++) tip = AddBlock(h);
            Globals.LastBlock = tip;
            Globals.IsChainSynced = true;
            Globals.CertEnforceHeight = long.MaxValue;
            for (long h = 18; h <= 30; h++) Assert.True(AttestationGuard.TryClaim(h, $"hash-{h}"));
            Assert.True(CasterMembershipStore.TryMarkElectionSigned("an-epoch", 0, "a-record", 30, 31, 30));
            Assert.Equal(400, SigningRecord.Silence(400, "a test"));
            var claims = Count("rsrv_attestation_signed");
            Assert.Equal(13, claims);

            // The majority's block at 15, signed by its producer: the reorg rewinds 16 blocks, below every claim.
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            var replacement = new Block { Height = 15, PrevHash = "hash-14", Version = 4, Timestamp = TimeUtil.GetTime(), Validator = AccountData.GetHumanAddress(pub), ChainRefId = "test-chain", Transactions = new List<Transaction>() };
            replacement.MerkleRoot = replacement.MerkleRootOf();
            replacement.Hash = replacement.GetBlockHash();
            replacement.ValidatorSignature = SignatureService.CreateSignature(replacement.Hash, key, pub);
            Assert.Null(ForkRecoveryUtility.ReplacementRefusal(replacement, 15, replacement.Hash));
            Globals.HttpClientFactory = new ServesBlock(replacement);

            await ForkRecoveryUtility.DeepReorgAsync(15, replacement.Hash, "203.0.113.9", "test");

            Assert.True(Globals.LastBlock.Height < 30, "the reorg rewound nothing, so it proves nothing");
            Assert.Null(BlockchainData.GetBlockByHeight(30));
            Assert.Equal(claims, Count("rsrv_attestation_signed"));
            AttestationGuard.ForgetMemoryForTests();
            for (long h = 18; h <= 30; h++) Assert.Equal($"hash-{h}", AttestationGuard.SignedAt(h));
            Assert.Equal("a-record", DbContext.DB_Config!.GetCollection("rsrv_vree_signed").FindById("an-epoch|0")["RecordHash"].AsString);
            Assert.Equal(400, SigningRecord.SilencedThrough());
            Assert.False(CasterMembershipStore.TryMarkElectionSigned("an-epoch", 0, "another-record", Globals.LastBlock.Height, Globals.LastBlock.Height + 1, Globals.LastBlock.Height));
        }

        // ── §10.11: a ratchet ─────────────────────────────────────────────────────────────────────────────────────

        private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
            Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!;

        /// <summary>
        /// A flush that fails leaves the claim or the mark in the database but not known to be on disk: nothing is signed then,
        /// and the next attempt at the same claim flushes it and signs, instead of failing on the stored row for good.
        /// </summary>
        [Fact]
        public void AFailedFlush_RefusesOnce_AndTheSameClaimSucceedsWhenTheFlushDoes()
        {
            Globals.LastBlock = new Block { Height = 40, Hash = "tip" };
            try
            {
                SigningRecord.DurableForTests = () => false;
                Assert.False(AttestationGuard.TryClaim(41, "hash-41"));
                Assert.False(CasterMembershipStore.TryMarkElectionSigned("an-epoch", 0, "a-record", 40, 41, 40));
                // The mark is held now, so a retry would have found it: it is still refused until it is known to be on disk.
                Assert.False(CasterMembershipStore.TryMarkElectionSigned("an-epoch", 0, "a-record", 40, 41, 40));

                SigningRecord.DurableForTests = null;
                Assert.True(AttestationGuard.TryClaim(41, "hash-41"));
                Assert.False(AttestationGuard.TryClaim(41, "another-41"));
                Assert.True(CasterMembershipStore.TryMarkElectionSigned("an-epoch", 0, "a-record", 40, 41, 40));
                Assert.False(CasterMembershipStore.TryMarkElectionSigned("an-epoch", 0, "another-record", 40, 41, 40));
            }
            finally { SigningRecord.DurableForTests = null; }
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void OnlyTheThreeOwners_NameTheClaim_Silence_AndElectionMarkCollections()
        {
            var owners = new[] { "/Services/AttestationGuard.cs", "/Services/SigningRecord.cs", "/Services/CasterMembershipStore.cs" };
            var named = new Regex(@"""rsrv_attestation_signed""|""rsrv_attestation_pruned""|""rsrv_signing_record""|""rsrv_vree_signed""|SigningRecord\.COLLECTION_NAME|GetCollection<\s*(AttestationGuard\.)?SignedHeight\s*>|GetCollection<\s*(AttestationGuard\.)?PrunedBelow\s*>|GetCollection<\s*(SigningRecord\.)?SilenceRow\s*>|GetCollection<\s*(CasterMembershipStore\.)?ElectionSignMark\s*>|""rsrv_finality_repair""|SigningRecord\.RepairCollectionName|GetCollection<\s*(SigningRecord\.)?FinalityRepairRow\s*>");
            var offenders = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoRoot(), "VerifiedXCore"), "*.cs", SearchOption.AllDirectories))
            {
                var path = file.Replace('\\', '/');
                if (path.Contains("/obj/") || path.Contains("/bin/")) continue;
                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                {
                    if (!named.IsMatch(lines[i])) continue;
                    var owner = owners.FirstOrDefault(o => path.EndsWith(o, StringComparison.Ordinal));
                    if (owner == null) offenders.Add($"{path.Substring(path.IndexOf("/VerifiedXCore/", StringComparison.Ordinal) + 1)}:{i + 1}");
                    else seen.Add(owner);
                }
            }
            Assert.True(offenders.Count == 0, "Only AttestationGuard, SigningRecord and CasterMembershipStore write what this node signed:\n  " + string.Join("\n  ", offenders));
            Assert.Equal(owners.Length, seen.Count);   // the pattern still finds each owner's own use
        }

        // ── §10.10: the resume is the operator's route only ───────────────────────────────────────────────────────

        private static async Task<(HttpStatusCode Status, string Body)> Send<TStartup>(string path, string from = "127.0.0.1", bool withToken = true) where TStartup : class
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<TStartup>());
            var context = await server.SendAsync(c =>
            {
                c.Request.Method = "POST";
                c.Request.Path = path;
                c.Request.Host = new HostString("localhost:7292");
                c.Connection.RemoteIpAddress = IPAddress.Parse(from);
                if (withToken) c.Request.Headers[OperatorRoutes.TokenHeader] = OperatorRoutes.Token;
            });
            return ((HttpStatusCode)context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync());
        }

        /// <summary>Also the R-10 mutation "resume reachable by a peer".</summary>
        [Fact]
        public async Task TheResume_IsTheOperatorsRouteOnTheWalletApi_AndNoPeerReachesIt()
        {
            Startup.APIEnabled = true;
            Globals.APIToken = null;
            Globals.ValidatorAddress ??= "xRestartFloorValidator";
            Globals.SlashableMessageV2Height = 1;
            ConsensusMessageFormatter.UseGenesisForTests(new string('0', 64));
            try
            {
                var tip = AddBlock(100);
                Globals.LastBlock = new Block { Height = -1 };
                Globals.IsChainSynced = false;
                    // Transactions an earlier test left to the finalizer are finalized while their database is still open: LiteDB's
                // finalizer throws on a disposed engine and takes the test process down.
                GC.Collect();
                GC.WaitForPendingFinalizers();
            DbContext.CloseDB();
                StartupService.StartupDatabase();
                Globals.LastBlock = tip;
                Globals.IsChainSynced = true;
                SigningRecord.OnSynced(100);
                Assert.Contains("restart floor through height 113", SigningRecord.Refusal(101));

                var route = "/api/V1/ResumeAfterRestart/" + SigningRecord.ResumeStatementPhrase;
                Assert.Equal(HttpStatusCode.Forbidden, (await Send<Startup>(route, from: "203.0.113.7")).Status);   // another machine
                Assert.Equal(HttpStatusCode.Forbidden, (await Send<Startup>(route, withToken: false)).Status);      // no operator token
                Assert.Equal(HttpStatusCode.NotFound, (await Send<StartupP2PCaster>("/valapi/validator/ResumeAfterRestart/" + SigningRecord.ResumeStatementPhrase, from: "203.0.113.7")).Status);
                Assert.Contains("restart floor", SigningRecord.Refusal(101));

                var (status, body) = await Send<Startup>("/api/V1/ResumeAfterRestart/not-restored");
                Assert.Equal(HttpStatusCode.OK, status);
                Assert.False((bool)JObject.Parse(body)["Success"]!);
                Assert.Contains("restart floor", SigningRecord.Refusal(101));

                (status, body) = await Send<Startup>(route);
                Assert.Equal(HttpStatusCode.OK, status);
                Assert.True((bool)JObject.Parse(body)["Success"]!, body);
                Assert.Null(SigningRecord.Refusal(101));
            }
            finally { ConsensusMessageFormatter.ForgetGenesisForTests(); }
        }
    }
}
