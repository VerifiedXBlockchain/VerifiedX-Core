using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A key ceremony's share batch is answered once the session's gate is given back, so a caller that does not read its
    /// answer keeps nothing from the leader's request for the result; and the endpoint that started a session has result
    /// places of its own, beside those of its network.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostDkgAnswerOutsideGateTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly string? _priorValidator = Globals.ValidatorAddress;
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly bool _priorEncrypted = Globals.IsWalletEncrypted;
        private readonly SecureString _priorPassword = Globals.EncryptPassword;
        private readonly Block _priorTip = Globals.LastBlock;
        private readonly ConcurrentDictionary<string, Peers>? _priorBanned = Globals.BannedIPs;
        private readonly long _priorSignedStart = Globals.CeremonyStartSignedHeight;
        private readonly long _now = TimeUtil.GetTime();
        private readonly Account _me;
        private readonly EllipticCurve.PrivateKey _leader = new("secp256k1");
        private readonly string _leaderPub;
        private readonly string _leaderAddress;

        public FrostDkgAnswerOutsideGateTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"dkganswergate_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            // The result is asked for unsigned here, as below the signed-start height, by addresses nobody has banned.
            Globals.LastBlock = new Block { Height = -1 };
            Globals.BannedIPs = new ConcurrentDictionary<string, Peers>();
            Globals.CeremonyStartSignedHeight = long.MaxValue;
            DbContext.Initialize();
            Globals.IsWalletEncrypted = false;
            Globals.EncryptPassword = new SecureString();
            Globals.FrostFFIAvailable = true;
            _me = AccountData.CreateNewAccount(skipSave: true);
            _me.IsValidating = true;
            AccountData.GetAccounts().Insert(_me);
            Globals.ValidatorAddress = _me.Address;
            _leaderPub = "04" + Convert.ToHexString(_leader.publicKey().toString()).ToLowerInvariant();
            _leaderAddress = AccountData.GetHumanAddress(_leaderPub);
        }

        public void Dispose()
        {
            try { DbContext.CloseDB(); } catch { }
            Globals.ValidatorAddress = _priorValidator;
            Globals.FrostFFIAvailable = _priorLibrary;
            Globals.IsWalletEncrypted = _priorEncrypted;
            Globals.EncryptPassword = _priorPassword;
            Globals.CustomPath = _priorCustomPath;
            Globals.LastBlock = _priorTip;
            Globals.BannedIPs = _priorBanned!;
            Globals.CeremonyStartSignedHeight = _priorSignedStart;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>Records whether the session's gate was free when the route first wrote its answer.</summary>
        private sealed class GateAtWrite : Stream
        {
            private readonly Stream _inner;
            private readonly SemaphoreSlim _gate;
            public int? FreeAtFirstWrite;
            public GateAtWrite(Stream inner, SemaphoreSlim gate) { _inner = inner; _gate = gate; }
            private void Note() => FreeAtFirstWrite ??= _gate.CurrentCount;
            public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) { Note(); await _inner.WriteAsync(buffer, offset, count, token); }
            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) { Note(); await _inner.WriteAsync(buffer, token); }
            public override void Write(byte[] buffer, int offset, int count) { Note(); _inner.Write(buffer, offset, count); }
            public override Task FlushAsync(CancellationToken token) => _inner.FlushAsync(token);
            public override void Flush() => _inner.Flush();
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }

        private sealed class WatchAnswers : IStartupFilter
        {
            private readonly SemaphoreSlim _gate;
            public GateAtWrite? Last;
            public WatchAnswers(SemaphoreSlim gate) => _gate = gate;
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use((context, rest) => { context.Response.Body = Last = new GateAtWrite(context.Response.Body, _gate); return rest(); });
                next(app);
            };
        }

        private DKGSession NewSession() => new()
        {
            SessionId = Guid.NewGuid().ToString(), SmartContractUID = "sc", LeaderAddress = _leaderAddress, StartTimestamp = _now, LastProgressTimestamp = _now,
            ParticipantAddresses = new List<string> { _me.Address, "xV2", "xV3" }, RequiredThreshold = 67, MyParticipantIndex = 1, Round2Secret = "secret",
            StartRemoteIp = "10.0.0.5",
        };

        private string Batch(DKGSession session, string myId) => JsonConvert.SerializeObject(new
        {
            LeaderAddress = _leaderAddress, Timestamp = _now,
            LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{session.SessionId}.{_leaderAddress}.{_now}", _leader, _leaderPub),
            AllGeneratedShares = new JObject { ["xV2"] = new JObject { [myId] = FrostShareCrypto.Prefix + "AAAA" }.ToString(Formatting.None) },
        });

        private static async Task<(HttpStatusCode Status, string Body)> Send(TestServer server, string method, string path, string? body = null, string from = "10.0.0.5")
        {
            var ctx = await server.SendAsync(c =>
            {
                c.Request.Method = method;
                c.Request.Path = path;
                c.Connection.RemoteIpAddress = IPAddress.Parse(from);
                if (body != null)
                {
                    c.Request.ContentType = "application/json";
                    c.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
                }
            });
            using var reader = new StreamReader(ctx.Response.Body);
            return ((HttpStatusCode)ctx.Response.StatusCode, await reader.ReadToEndAsync());
        }

        [Fact]
        public async Task AShareBatchAnswer_IsWrittenWithTheSessionsGateFree()
        {
            var session = NewSession();
            var watch = new WatchAnswers(session.Gate);
            using var server = new TestServer(new WebHostBuilder().ConfigureServices(s => s.AddSingleton<IStartupFilter>(watch)).UseStartup<FrostStartup>());
            var myId = FrostStartup.BuildAddressToIdentifierMap(session.ParticipantAddresses)[_me.Address];
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            try
            {
                // Taken (and the dealer reported): answered 200 once the gate is given back.
                var first = await Send(server, "POST", $"/frost/dkg/shares/{session.SessionId}", Batch(session, myId));
                Assert.Equal(HttpStatusCode.OK, first.Status);
                Assert.Equal(1, watch.Last!.FreeAtFirstWrite);
                Assert.True(session.Reported);

                // The same batch sent again: "settled", also answered with the gate free.
                var again = await Send(server, "POST", $"/frost/dkg/shares/{session.SessionId}", Batch(session, myId));
                Assert.Equal(HttpStatusCode.Conflict, again.Status);
                Assert.Contains("settled", again.Body);
                Assert.Equal(1, watch.Last!.FreeAtFirstWrite);
                Assert.Equal(1, session.Gate.CurrentCount);
            }
            finally { FrostSessionStorage.DKGSessions.TryRemove(session.SessionId, out _); }
        }

        /// <summary>A dealer's entry relayed as an object, not as the text the dealer made, is not opened: the batch carries no share for this validator.</summary>
        [Fact]
        public async Task AShareBatchWhoseEntryIsAnObject_IsRefused_AndTheSameEntryAsText_IsTaken()
        {
            var session = NewSession();
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var myId = FrostStartup.BuildAddressToIdentifierMap(session.ParticipantAddresses)[_me.Address];
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            try
            {
                var asObject = JsonConvert.SerializeObject(new
                {
                    LeaderAddress = _leaderAddress, Timestamp = _now,
                    LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{session.SessionId}.{_leaderAddress}.{_now}", _leader, _leaderPub),
                    AllGeneratedShares = new JObject { ["xV2"] = new JObject { [myId] = FrostShareCrypto.Prefix + "AAAA" } },
                });
                var refused = await Send(server, "POST", $"/frost/dkg/shares/{session.SessionId}", asObject);
                Assert.Equal(HttpStatusCode.Conflict, refused.Status);
                Assert.Contains("not addressed to this validator", refused.Body); // refused before the session's lock is taken
                Assert.False(session.Reported);

                var taken = await Send(server, "POST", $"/frost/dkg/shares/{session.SessionId}", Batch(session, myId));
                Assert.Equal(HttpStatusCode.OK, taken.Status);
            }
            finally { FrostSessionStorage.DKGSessions.TryRemove(session.SessionId, out _); }
        }

        [Fact]
        public async Task TheStartEndpoint_HasResultPlacesOfItsOwn_AndItsNetworkKeepsTheLimit()
        {
            var session = NewSession();
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            var network = RemoteIp.Group(IPAddress.Parse("10.0.0.6"));
            try
            {
                // Another caller in the coordinator's /24 holds both of that network's places.
                for (var i = 0; i < DKGSession.MAX_RESULT_ASKS_PER_SOURCE; i++) Assert.True(session.EnterResultAsk(network));

                // The coordinator, from the endpoint that started the session, is still answered.
                var leader = await Send(server, "GET", $"/frost/dkg/result/{session.SessionId}", from: "10.0.0.5");
                Assert.Equal(HttpStatusCode.Accepted, leader.Status);

                // Anybody else in that network is not.
                var neighbour = await Send(server, "GET", $"/frost/dkg/result/{session.SessionId}", from: "10.0.0.6");
                Assert.Equal(HttpStatusCode.TooManyRequests, neighbour.Status);
                // The network's places are as they were: the coordinator's answer took none of them.
                Assert.Equal(DKGSession.MAX_RESULT_ASKS_PER_SOURCE, session.ResultAsksInFlight(network));
            }
            finally
            {
                for (var i = 0; i < DKGSession.MAX_RESULT_ASKS_PER_SOURCE; i++) session.LeaveResultAsk(network);
                FrostSessionStorage.DKGSessions.TryRemove(session.SessionId, out _);
            }
        }
    }
}
