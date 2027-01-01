using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Moq;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.P2P;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// What the blockcaster hub remembers of a connection: a nonce only once the connection's versions and signature are
    /// good, of headers no longer than a node's own, and each signed set of headers opens one connection only.
    /// </summary>
    [Collection("DbContextSequential")]
    public class CasterHubHandshakeTests : BtcAttestTestBase
    {
        private static readonly ConcurrentDictionary<string, long> Nonces = (ConcurrentDictionary<string, long>)
            typeof(P2PBlockcasterServer).GetField("_usedNonces", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        private readonly V _validator = NewKey();
        private readonly string _priorVersion = Globals.CLIVersion;

        public CasterHubHandshakeTests() : base(realMainnetRules: false)
        {
            Globals.BannedIPs ??= new();
            Globals.P2PCasterDict.Clear();
            Nonces.Clear();
            Globals.CLIVersion = $"{Globals.MajorVer}.{Globals.MinorVer}";
        }

        public override void Dispose()
        {
            Globals.CLIVersion = _priorVersion;
            Globals.P2PCasterDict.Clear();
            Globals.FortisPool.TryRemoveFromKey2(_validator.Address, out _);
            Globals.NetworkValidators.TryRemove(_validator.Address, out _);
            Nonces.Clear();
            base.Dispose();
        }

        /// <summary>The headers a validator's node connects with, signed by it (P2PValidatorClient.ConnectBlockcaster).</summary>
        private Dictionary<string, string> Headers(string? nonce = null, string name = "a validator")
        {
            nonce ??= Convert.ToBase64String(Guid.NewGuid().ToByteArray());
            var time = TimeUtil.GetTime().ToString();
            return new()
            {
                ["address"] = _validator.Address, ["time"] = time, ["uName"] = name, ["publicKey"] = _validator.Pub, ["nonce"] = nonce,
                ["walver"] = Globals.CLIVersion, ["consver"] = Globals.ConsensusVersion.ToString(),
                ["signature"] = SignatureService.CreateSignature($"{_validator.Address}:{time}:{_validator.Pub}:{nonce}", _validator.Key, _validator.Pub),
            };
        }

        /// <summary>A connection from <paramref name="ip"/> with these headers; whether the hub let it in.</summary>
        private static async Task<bool> LetIn(Dictionary<string, string> headers, string ip)
        {
            var http = new DefaultHttpContext();
            foreach (var (name, value) in headers) http.Request.Headers[name] = value;
            var features = new FeatureCollection();
            features.Set(Mock.Of<IHttpConnectionFeature>(x => x.RemoteIpAddress == IPAddress.Parse(ip)));
            features.Set(Mock.Of<IHttpContextFeature>(x => x.HttpContext == http));
            var context = new Mock<HubCallerContext>();
            context.Setup(x => x.Features).Returns(features);
            context.Setup(x => x.ConnectionId).Returns(Guid.NewGuid().ToString());
            var everyone = Mock.Of<IClientProxy>(x => x.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()) == Task.CompletedTask);
            await new P2PBlockcasterServer { Context = context.Object, Clients = Mock.Of<IHubCallerClients>(x => x.Caller == everyone && x.All == everyone) }.OnConnectedAsync();
            return Globals.P2PCasterDict.TryGetValue(ip, out var entry) && ReferenceEquals(entry, context.Object);
        }

        private async Task AValidatorWithItsBalance()
        {
            await Start();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = _validator.Address, Balance = ValidatorService.ValidatorRequiredAmount(), Nonce = 0 });
        }

        [Theory]
        [InlineData("nonce", 65)]
        [InlineData("nonce", 30_000)]
        [InlineData("address", 30_000)]
        [InlineData("publicKey", 30_000)]
        [InlineData("signature", 30_000)]
        [InlineData("walver", 30_000)]
        public async Task HeadersLongerThanANodesOwn_AreTurnedAway_AndNothingOfThemIsKept(string header, int length)
        {
            await AValidatorWithItsBalance();
            var headers = header == "nonce" ? Headers(new string('n', length)) : Headers();   // a long nonce is signed: it is its length that is refused
            if (header != "nonce") headers[header] = new string('1', length);
            Assert.False(await LetIn(headers, "127.0.7.1"));
            Assert.Empty(Nonces);
        }

        [Theory]
        [InlineData("signature", "a signature over nothing of this")]
        [InlineData("walver", "0.0.1")]
        [InlineData("consver", "0")]
        [InlineData("consver", "")]
        public async Task AConnectionThatIsTurnedAway_LeavesNoNonce_AndTheNodeThatOwnsItIsLetIn(string header, string value)
        {
            await AValidatorWithItsBalance();
            var own = Headers();
            var refused = new Dictionary<string, string>(own) { [header] = value };
            Assert.False(await LetIn(refused, "127.0.7.1"));
            Assert.Empty(Nonces);

            Assert.True(await LetIn(own, "127.0.7.2"));
            Assert.Equal($"{_validator.Address}:{own["nonce"]}", Assert.Single(Nonces).Key);
        }

        /// <summary>A validator's name may be of any length when it starts: it is let in as before.</summary>
        [Fact]
        public async Task AValidatorWithALongName_IsLetIn()
        {
            await AValidatorWithItsBalance();
            Assert.True(await LetIn(Headers(name: new string('v', 200)), "127.0.7.1"));
        }

        [Fact]
        public async Task OneSetOfSignedHeaders_OpensOneConnection_HoweverManyComeAtOnce_AndNoneLater()
        {
            await AValidatorWithItsBalance();
            for (var round = 0; round < 5; round++)
            {
                var headers = Headers();
                using var together = new Barrier(8);
                var let = await Task.WhenAll(Enumerable.Range(1, 8).Select(i => Task.Factory.StartNew(() =>
                {
                    together.SignalAndWait();
                    return LetIn(headers, $"127.0.8.{i}");
                }, TaskCreationOptions.LongRunning).Unwrap()));
                Assert.Equal(1, let.Count(x => x));
                Assert.False(await LetIn(headers, "127.0.7.3"));
                Globals.P2PCasterDict.Clear();
            }
        }
    }
}
