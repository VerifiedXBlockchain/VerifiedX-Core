using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;
using SignatureService = VerifiedXCore.Services.SignatureService;
using VfxTx = VerifiedXCore.Models.Transaction;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator asking its peers for its key backups signs one request for each peer, naming it, under a message of
    /// its own. The peer it names answers it; any other peer it is carried to refuses it, so it cannot be used to collect
    /// the validator's backups from peers it was not sent to. A request from a build before this one (signed over
    /// "frost-recovery.{address}.{timestamp}" for every peer) is refused, and that signature no longer starts a key
    /// ceremony or a signing session under the session id "frost-recovery". The requests are the ones the node's own
    /// recovery sends (caught by a listener standing in for the peers), delivered to the real routes.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostBackupRecoveryRequestTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly int _priorPort = Globals.FrostValidatorPort;
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly Block? _priorLastBlock = Globals.LastBlock;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly PrivateKey _key = new("secp256k1");
        private readonly string _pub;
        private readonly string _requester;
        private readonly HttpListener _peers = new();
        private readonly List<string> _requests = new();
        private readonly CancellationTokenSource _stop = new();
        private const string Vault = "vault-recover:1";

        public FrostBackupRecoveryRequestTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"recoverreq_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.FrostFFIAvailable = true;
            _pub = "04" + Convert.ToHexString(_key.publicKey().toString()).ToLowerInvariant();
            _requester = AccountData.GetHumanAddress(_pub);
            AccountData.GetAccounts().InsertSafe(new Account { Address = _requester, PublicKey = _pub, PrivateKey = _key.secret.ToString("x") });

            // The requester is an active validator: its REGISTER is in the last block.
            var tip = new Block
            {
                Height = 60, Hash = "h60-" + Guid.NewGuid().ToString("N"),
                Transactions = new List<VfxTx> { new VfxTx
                {
                    TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = _requester, ToAddress = _requester, Hash = "reg-requester",
                    Data = JsonConvert.SerializeObject(new { ValidatorAddress = _requester, IPAddress = "10.0.7.3", FrostPublicKey = _pub, IsS3C = false }),
                } },
            };
            BlockchainData.GetBlocks().InsertSafe(tip);
            Globals.LastBlock = tip;
            Globals.IsChainSynced = true;
            VBTCValidatorRegistry.InvalidateCache();

            // The copy of the requester's backup this node keeps as a peer.
            Assert.True(FrostPeerKeyBackup.SaveBackup(new FrostPeerKeyBackup
            {
                OwnerAddress = _requester, SmartContractUID = Vault, EncryptedBlob = "v2:" + Convert.ToBase64String(new byte[100]),
                PlaintextHash = new string('a', 64), GroupPublicKey = "02" + new string('d', 64), StoredTimestamp = TimeUtil.GetTime(),
            }));

            // The peers the requester asks: every request is kept, and each answers that it holds nothing.
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Globals.FrostValidatorPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            _peers.Prefixes.Add($"http://127.0.0.1:{Globals.FrostValidatorPort}/");
            _peers.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try { context = await _peers.GetContextAsync(); } catch { return; }
                    using var reader = new StreamReader(context.Request.InputStream);
                    var body = await reader.ReadToEndAsync();
                    lock (_requests) _requests.Add(body);
                    var bytes = Encoding.UTF8.GetBytes("{\"Success\":true,\"Backups\":[]}");
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
            });
        }

        public void Dispose()
        {
            _stop.Cancel();
            try { _peers.Stop(); } catch { }
            Globals.FrostValidatorPort = _priorPort;
            Globals.FrostFFIAvailable = _priorLibrary;
            Globals.IsChainSynced = _priorSynced;
            Globals.LastBlock = _priorLastBlock!;
            Globals.ValidatorAddress = _priorValidator!;
            FrostSessionStorage.DKGSessions.TryRemove(FrostDkgLeaderAuth.LegacyRecoverySessionId, out _);
            VBTCValidatorRegistry.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>
        /// The requests the requester's own recovery sends, one for each peer it asks, with the peer each is signed for
        /// ("any peer" for a request whose signature names none).
        /// </summary>
        private async Task<List<(string For, string Body)>> RequestsTheRecoverySends()
        {
            await FrostKeyBackupService.RecoverKeysFromPeers(_requester, new List<VBTCValidator>
            {
                new() { ValidatorAddress = "xPeerA", IPAddress = "127.0.0.1" },
                new() { ValidatorAddress = "xPeerB", IPAddress = "127.0.0.1" },
            });
            List<string> sent;
            lock (_requests) sent = _requests.ToList();
            Assert.Equal(2, sent.Count);
            return sent.Select(body => (new[] { "xPeerA", "xPeerB" }.FirstOrDefault(peer =>
            {
                var r = JObject.Parse(body);
                return SignatureService.VerifySignature(_requester, FrostKeyBackupService.BuildRecoverySignMessage(_requester, peer, r["Timestamp"]!.ToObject<long>(), (string?)r["Nonce"]), r["Signature"]!.ToString());
            }) ?? "any peer", body)).ToList();
        }

        /// <summary>A request as a build before this one signed it, for every peer alike.</summary>
        private string OlderBuildsRequest(out long timestamp, out string signature)
        {
            timestamp = TimeUtil.GetTime();
            signature = SignatureService.CreateSignature($"frost-recovery.{_requester}.{timestamp}", _key, _pub);
            return JsonConvert.SerializeObject(new { RequesterAddress = _requester, Timestamp = timestamp, Signature = signature });
        }

        private static async Task<(HttpStatusCode Status, JObject Body)> AskAs(string thisNode, string request)
        {
            Globals.ValidatorAddress = thisNode;
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var answer = await server.CreateClient().PostAsync("/frost/backup/recover", new StringContent(request, Encoding.UTF8, "application/json"));
            return (answer.StatusCode, JObject.Parse(await answer.Content.ReadAsStringAsync()));
        }

        [Fact]
        public async Task A_recovery_request_carried_to_a_peer_it_was_not_sent_to_is_refused_and_returns_no_backup()
        {
            var sentToA = (await RequestsTheRecoverySends()).First(r => r.For != "xPeerB").Body;

            var (status, body) = await AskAs("xPeerB", sentToA);

            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Null(body["Backups"]);

            // Nor is an earlier build's request, signed for every peer alike, answered.
            var (olderStatus, olderBody) = await AskAs("xPeerB", OlderBuildsRequest(out _, out _));
            Assert.Equal(HttpStatusCode.Forbidden, olderStatus);
            Assert.Null(olderBody["Backups"]);
        }

        [Fact]
        public async Task An_older_builds_recovery_signature_starts_no_key_ceremony_or_signing_session_under_its_session_id()
        {
            OlderBuildsRequest(out var timestamp, out var signature);
            var start = JsonConvert.SerializeObject(new FrostDKGStartRequest
            {
                SessionId = FrostDkgLeaderAuth.LegacyRecoverySessionId, SmartContractUID = "vault-ceremony:1", LeaderAddress = _requester,
                Timestamp = timestamp, LeaderSignature = signature, ParticipantAddresses = new List<string> { _requester }, RequiredThreshold = 51,
            });
            Globals.ValidatorAddress = "xPeerA";

            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var answer = await server.CreateClient().PostAsync("/frost/dkg/start", new StringContent(start, Encoding.UTF8, "application/json"));

            Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
            Assert.Contains("reserved", await answer.Content.ReadAsStringAsync());
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(FrostDkgLeaderAuth.LegacyRecoverySessionId));

            var signingStart = JsonConvert.SerializeObject(new
            {
                SessionId = FrostDkgLeaderAuth.LegacyRecoverySessionId, SmartContractUID = "vault-ceremony:1", LeaderAddress = _requester,
                Timestamp = timestamp, LeaderSignature = signature, SignerAddresses = new List<string> { _requester }, RequiredThreshold = 51,
            });
            var signing = await server.CreateClient().PostAsync("/frost/sign/start", new StringContent(signingStart, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, signing.StatusCode);
            Assert.Contains("reserved", await signing.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task The_peer_a_request_names_returns_the_requesters_backups_and_an_older_peer_refuses_it()
        {
            var sent = await RequestsTheRecoverySends();
            var sentToA = sent.Single(r => r.For == "xPeerA").Body;
            Assert.Single(sent, r => r.For == "xPeerB");

            var (status, body) = await AskAs("xPeerA", sentToA);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(Vault, body["Backups"]!.Single()["SmartContractUID"]!.ToString());

            // A peer on an earlier build checks the signature over its own message, which this one is not: it refuses.
            var r = JObject.Parse(sentToA);
            Assert.False(SignatureService.VerifySignature(_requester, $"frost-recovery.{_requester}.{r["Timestamp"]}", r["Signature"]!.ToString()));

            // The request carries a nonce of its own under its signature, so the peer answers it once: the same request
            // sent again is refused. A peer that knows no nonces checks the message without it, and refuses.
            Assert.True(FrostPeerKeyBackup.IsRecoveryNonce((string?)r["Nonce"]));
            Assert.NotEqual((string?)r["Nonce"], (string?)JObject.Parse(sent.Single(x => x.For == "xPeerB").Body)["Nonce"]);
            var (again, againBody) = await AskAs("xPeerA", sentToA);
            Assert.Equal(HttpStatusCode.Conflict, again);
            Assert.Null(againBody["Backups"]);
            Assert.False(SignatureService.VerifySignature(_requester, FrostKeyBackupService.BuildRecoverySignMessage(_requester, "xPeerA", r["Timestamp"]!.ToObject<long>()), r["Signature"]!.ToString()));
        }
    }
}
