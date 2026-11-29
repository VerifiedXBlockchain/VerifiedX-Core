using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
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
    /// A peer's answer to a membership pull is read up to a length and judged by its shape before any of it is turned into
    /// objects. It used to be read whole, whatever its length, and parsed with no bound, by a pull that asks every connected
    /// peer once a minute. A record's signature list is bounded by the validator set, not by the committee: an election
    /// carries two thirds of the electorate's signatures, and with more than 96 electors one was refused as a request body.
    /// Through CasterDiscoveryService.FetchAndAdoptMembershipAsync, as both periodic pulls run it, over HTTP, and through the
    /// validator API's own host.
    /// </summary>
    [Collection("DbContextSequential")]
    public class MembershipReplyBoundsTests : IDisposable
    {
        private const string Peer = "10.6.0.1";
        private const string Refused = "The request body is refused";

        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly long _priorCertHeight = Globals.CertEnforceHeight;
        private readonly IHttpClientFactory _priorFactory = Globals.HttpClientFactory;
        private readonly IReadOnlyList<long> _priorHeads = CasterDiscoveryService.LastObservedPeerHeads;
        private readonly int _priorLimit = CasterDiscoveryService.MaxMembershipReplyBytes;
        private readonly string? _priorValidatorAddress = Globals.ValidatorAddress;
        private readonly List<(PrivateKey Key, string Pub, string Address)> _seedSigners = new();

        public MembershipReplyBoundsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"membership_reply_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            CasterMembershipStore.InvalidateCache();
            Globals.LastBlock = new Block { Height = 5_000 };
            Globals.ValidatorAddress ??= "xMembershipReplyValidator";
            for (var i = 0; i < CasterMembershipStore.GenesisMinSeedSignatures; i++)
            {
                var key = new PrivateKey("secp256k1");
                var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
                var address = AccountData.GetHumanAddress(pub);
                _seedSigners.Add((key, pub, address));
                Globals.BootstrapCasterAddresses.Add(address);
            }
        }

        public void Dispose()
        {
            foreach (var s in _seedSigners) Globals.BootstrapCasterAddresses.Remove(s.Address);
            CasterDiscoveryService.MaxMembershipReplyBytes = _priorLimit;
            Globals.HttpClientFactory = _priorFactory;
            CasterDiscoveryService.SetObservedPeerHeadsForTests(_priorHeads.ToArray()); // the pulls here observe heads; later tests read them
            Globals.LastBlock = _priorLastBlock;
            Globals.CertEnforceHeight = _priorCertHeight;
            Globals.ValidatorAddress = _priorValidatorAddress;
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

        private static string Answer(params CasterMembershipRecord[] records) =>
            JsonConvert.SerializeObject(new MembershipRecordResponse { HeadSeq = records.Max(r => r.RecordSeq), Records = records.ToList() });

        private static Task Pull(string answer, bool announceLength = true)
        {
            Globals.HttpClientFactory = new OneAnswerFactory(answer, announceLength);
            return CasterDiscoveryService.FetchAndAdoptMembershipAsync(new List<string> { Peer }, reconcileWhenUnchanged: false, observeHeads: true);
        }

        private static long HeldSeq() => CasterMembershipStore.GetCurrent()?.RecordSeq ?? -1;

        [Fact]
        public async Task An_answer_longer_than_the_limit_is_not_read_whether_or_not_it_announces_its_length()
        {
            var answer = Answer(SignedGenesis(2_000));
            CasterDiscoveryService.MaxMembershipReplyBytes = Encoding.UTF8.GetByteCount(answer) - 1;

            await Pull(answer, announceLength: true);
            Assert.Equal(-1, HeldSeq());
            await Pull(answer, announceLength: false);   // sent in pieces: the limit is counted as it arrives
            Assert.Equal(-1, HeldSeq());

            CasterDiscoveryService.MaxMembershipReplyBytes = Encoding.UTF8.GetByteCount(answer);
            await Pull(answer, announceLength: false);
            Assert.Equal(0, HeldSeq());                  // the same answer, within the limit, is adopted
        }

        [Fact]
        public async Task An_answer_holding_more_signatures_than_any_validator_set_signs_is_refused_before_it_is_parsed()
        {
            var genesis = SignedGenesis(2_000);
            var padded = SignedGenesis(2_000);
            padded.Signatures.AddRange(Enumerable.Range(0, BoundedJson.ValidatorItems).Select(i => new RecordSignature { SignerAddress = "x" + i, Signature = "s" }));

            await Pull(Answer(padded));
            Assert.Equal(-1, HeldSeq());
            Assert.Contains("list holds more than", BoundedJson.Refusal(Answer(padded), CasterDiscoveryService.MembershipReplyShape, typeof(MembershipRecordResponse)));

            await Pull(Answer(genesis));
            Assert.Equal(0, HeldSeq());
        }

        [Fact]
        public void An_answer_that_is_not_one_object_of_records_is_refused()
        {
            Assert.Null(CasterDiscoveryService.ParseMembershipReply("0"));
            Assert.Null(CasterDiscoveryService.ParseMembershipReply("[" + string.Join(",", Enumerable.Repeat("{}", 1000)) + "]"));
            Assert.Null(CasterDiscoveryService.ParseMembershipReply(new string('[', 64) + new string(']', 64)));
            Assert.NotNull(CasterDiscoveryService.ParseMembershipReply(Answer(SignedGenesis(2_000))));
        }

        [Fact]
        public async Task A_ratified_election_with_more_signatures_than_a_committee_reaches_the_announce_route()
        {
            static string Election(int signatures) => JsonConvert.SerializeObject(new CasterMembershipRecord
            {
                RecordSeq = 9, EffectiveFromHeight = 9_000, ChangeType = VreeElection.EmergencyElectionChangeType, PrevRecordHash = "p", RecordHash = "h", EpochHash = "e",
                Casters = Enumerable.Range(0, 5).Select(i => new CasterInfo { Address = "xc" + i, PeerIP = "10.0.0." + i, PublicKey = "pk" }).ToList(),
                Signatures = Enumerable.Range(0, signatures).Select(i => new RecordSignature { SignerAddress = "xe" + i, Signature = "s" }).ToList(),
            });

            using var server = new TestServer(new WebHostBuilder().UseStartup<StartupP2PCaster>());
            var honest = await server.CreateClient().PostAsync("/valapi/Validator/AnnounceMembershipRecord", new StringContent(Election(200), Encoding.UTF8, "application/json"));
            Assert.DoesNotContain(Refused, await honest.Content.ReadAsStringAsync());   // two thirds of 300 electors

            var tooMany = await server.CreateClient().PostAsync("/valapi/Validator/AnnounceMembershipRecord", new StringContent(Election(BoundedJson.ValidatorItems + 1), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
            Assert.Contains(Refused, await tooMany.Content.ReadAsStringAsync());
        }

        /// <summary>Answers every request with one body, announcing its length or sending it in pieces.</summary>
        private sealed class OneAnswerFactory : IHttpClientFactory
        {
            private readonly string _answer;
            private readonly bool _announceLength;
            public OneAnswerFactory(string answer, bool announceLength) { _answer = answer; _announceLength = announceLength; }
            public HttpClient CreateClient(string name) => new(new Handler(_answer, _announceLength));

            private sealed class Handler : HttpMessageHandler
            {
                private readonly string _answer;
                private readonly bool _announceLength;
                public Handler(string answer, bool announceLength) { _answer = answer; _announceLength = announceLength; }

                protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                {
                    var bytes = Encoding.UTF8.GetBytes(_answer);
                    HttpContent content = _announceLength ? new ByteArrayContent(bytes) : new StreamContent(new Unseekable(new MemoryStream(bytes)));
                    if (!_announceLength) Assert.Null(content.Headers.ContentLength);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
                }
            }

            /// <summary>A stream whose length cannot be read, as a body sent in pieces.</summary>
            private sealed class Unseekable : Stream
            {
                private readonly Stream _inner;
                public Unseekable(Stream inner) => _inner = inner;
                public override bool CanRead => true;
                public override bool CanSeek => false;
                public override bool CanWrite => false;
                public override long Length => throw new NotSupportedException();
                public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
                public override void Flush() { }
                public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, 7));
                public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
                public override void SetLength(long value) => throw new NotSupportedException();
                public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            }
        }
    }
}
