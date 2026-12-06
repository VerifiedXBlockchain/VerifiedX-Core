using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The membership pulls ask, and push missing records to, only peers at an address: text in the held record's caster
    /// list (record validation does not check an address's form) or a peer's answer that is not an IP address is not
    /// dialled. Through CasterDiscoveryService.FetchAndAdoptMembershipAsync, as both periodic pulls run it.
    /// </summary>
    [Collection("DbContextSequential")]
    public class MembershipPullPeerAddressTests : IDisposable
    {
        private const string Peer = "10.6.0.1";
        private const string Straggler = "10.6.0.2";

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly IHttpClientFactory _priorFactory = Globals.HttpClientFactory;
        private readonly IReadOnlyList<long> _priorHeads = CasterDiscoveryService.LastObservedPeerHeads;
        private readonly string? _priorValidatorAddress = Globals.ValidatorAddress;
        // Adopting a record moves the certificate height and reconciles the caster list to the record.
        private readonly long _priorCertHeight = Globals.CertEnforceHeight;
        private readonly ConcurrentBag<Peers> _priorCasters = Globals.BlockCasters;
        private readonly bool _priorIsBlockCaster = Globals.IsBlockCaster;
        private readonly List<(PrivateKey Key, string Pub, string Address)> _seedSigners = new();
        private readonly Recorder _recorder = new();

        public MembershipPullPeerAddressTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"membership_pull_addr_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            CasterMembershipStore.InvalidateCache();
            Globals.LastBlock = new Block { Height = 5_000 };
            Globals.ValidatorAddress ??= "xMembershipPullAddrValidator";
            for (var i = 0; i < CasterMembershipStore.GenesisMinSeedSignatures; i++)
            {
                var key = new PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                _seedSigners.Add((key, pub, AccountData.GetHumanAddress(pub)));
                Globals.BootstrapCasterAddresses.Add(_seedSigners[^1].Address);
            }
            Globals.HttpClientFactory = _recorder;
        }

        public void Dispose()
        {
            foreach (var s in _seedSigners) Globals.BootstrapCasterAddresses.Remove(s.Address);
            Globals.HttpClientFactory = _priorFactory;
            CasterDiscoveryService.SetObservedPeerHeadsForTests(_priorHeads.ToArray());
            Globals.LastBlock = _priorLastBlock;
            Globals.ValidatorAddress = _priorValidatorAddress;
            Globals.CertEnforceHeight = _priorCertHeight;
            Globals.BlockCasters = _priorCasters;
            Globals.SyncKnownCastersFromBlockCasters();
            Globals.IsBlockCaster = _priorIsBlockCaster;
            CasterMembershipStore.InvalidateCache();
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            CasterMembershipStore.InvalidateCache();
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private CasterMembershipRecord SignedGenesis(long height)
        {
            var genesis = CasterMembershipStore.BuildGenesisRecord(height);
            var payload = CasterMembershipStore.CanonicalPayload(genesis);
            genesis.Signatures = _seedSigners
                .Select(s => new RecordSignature { SignerAddress = s.Address, Signature = SignatureService.CreateSignature(payload, s.Key, s.Pub) })
                .ToList();
            return genesis;
        }

        [Fact]
        public async Task A_peer_listed_by_a_text_that_is_not_an_address_is_not_asked_and_one_at_an_address_is()
        {
            await CasterDiscoveryService.FetchAndAdoptMembershipAsync(
                new List<string> { "evil.example", "10.6.0.1:9999/x?", "", Peer }, reconcileWhenUnchanged: false, observeHeads: true);

            var hosts = _recorder.Requests.Select(r => r.Uri.Host).ToList();
            Assert.Equal(new[] { Peer }, hosts);
            Assert.Equal("/valapi/validator/GetMembershipRecord/-2", _recorder.Requests.Single().Uri.AbsolutePath);
        }

        [Fact]
        public async Task Missing_records_are_pushed_to_a_straggler_at_an_address_and_not_to_text_that_is_not_one()
        {
            // The node holds a record; one peer answers it holds none (a straggler), and a peer's carried answer names
            // itself by a text that is not an address.
            _recorder.Answer = JsonConvert.SerializeObject(new MembershipRecordResponse { HeadSeq = 0, Records = new List<CasterMembershipRecord> { SignedGenesis(2_000) } });
            await CasterDiscoveryService.FetchAndAdoptMembershipAsync(new List<string> { Peer }, reconcileWhenUnchanged: false);
            Assert.Equal(0, CasterMembershipStore.GetCurrent()?.RecordSeq);

            _recorder.Answer = JsonConvert.SerializeObject(new MembershipRecordResponse { HeadSeq = -1, Records = new List<CasterMembershipRecord>() });
            _recorder.Requests.Clear();
            await CasterDiscoveryService.FetchAndAdoptMembershipAsync(new List<string> { Straggler }, reconcileWhenUnchanged: false,
                carried: ("evil.example", -1, new List<CasterMembershipRecord>()));

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && !_recorder.Requests.Any(r => r.Method == HttpMethod.Post)) await Task.Delay(20);
            await Task.Delay(300); // a push to the other one, were it made, has had its moment
            var posts = _recorder.Requests.Where(r => r.Method == HttpMethod.Post).ToList();
            Assert.NotEmpty(posts);
            Assert.All(posts, p => Assert.Equal(Straggler, p.Uri.Host));
            Assert.All(posts, p => Assert.Equal("/valapi/validator/AnnounceMembershipRecord", p.Uri.AbsolutePath));
            Assert.DoesNotContain(_recorder.Requests, r => r.Uri.Host != Straggler);
        }

        /// <summary>Records every request; answers a pull with <see cref="Answer"/> (none: not found) and a push with OK.</summary>
        private sealed class Recorder : IHttpClientFactory
        {
            public readonly ConcurrentQueue<(HttpMethod Method, Uri Uri)> Requests = new();
            public volatile string? Answer;
            public HttpClient CreateClient(string name) => new(new Handler(this));

            private sealed class Handler : HttpMessageHandler
            {
                private readonly Recorder _owner;
                public Handler(Recorder owner) => _owner = owner;

                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                {
                    _owner.Requests.Enqueue((request.Method, request.RequestUri!));
                    if (request.Method == HttpMethod.Post || _owner.Answer == null)
                        return Task.FromResult(new HttpResponseMessage(request.Method == HttpMethod.Post ? HttpStatusCode.OK : HttpStatusCode.NotFound));
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_owner.Answer, Encoding.UTF8, "application/json") });
                }
            }
        }
    }
}
