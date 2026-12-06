using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using VerifiedXCore;
using VerifiedXCore.Controllers;
using VerifiedXCore.Data;
using VerifiedXCore.EllipticCurve;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A liveness check dials a validator at the address it advertised only when that address is a public IPv4 address
    /// and nothing else: a gossiped advertisement, a caster-corroborated list entry and the post-sync sweep never send
    /// a request to this machine, a private or link-local network, or a host, port or path carried in the address.
    /// A validator at a public address is still asked for its version at its validator API and admitted.
    /// </summary>
    [Collection("DbContextSequential")]
    public class ValidatorLivenessAddressTests : IDisposable
    {
        private const long Tip = 500;
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath;
        private readonly Block _priorLastBlock = Globals.LastBlock;
        private readonly ConcurrentBag<Peers> _priorCasters = Globals.BlockCasters;
        private readonly ConcurrentDictionary<string, NetworkValidator> _priorNetVals = Globals.NetworkValidators;
        private readonly string _priorValidator = Globals.ValidatorAddress;
        private readonly int _priorValApiPort = Globals.ValAPIPort;
        private readonly bool _priorSweepComplete = Globals.ValidatorLivenessSweepComplete;
        private readonly long _priorSyncedHeight = Globals.ValidatorListSyncedHeight;
        private readonly bool _priorEncrypted = Globals.IsWalletEncrypted;
        private readonly SecureString _priorPassword = Globals.EncryptPassword;
        private readonly HttpMessageHandler? _priorPeerHandler = NodeHttp.PeerHandlerForTests;
        private readonly string _priorReportedIP = Globals.ReportedIP;
        private readonly LocalListener _local = new LocalListener();

        private readonly (PrivateKey Key, string Pub, string Address) _casterX = NewKey();
        private readonly (PrivateKey Key, string Pub, string Address) _casterY = NewKey();

        public ValidatorLivenessAddressTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"liveness_addr_test_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            _priorCustomPath = Globals.CustomPath;
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.IsWalletEncrypted = false;
            Globals.EncryptPassword = new SecureString();

            Globals.LastBlock = new Block { Height = Tip };
            Globals.ValidatorAddress = "";
            Globals.BlockCasters = new ConcurrentBag<Peers>
            {
                new Peers { ValidatorAddress = _casterX.Address, PeerIP = "198.51.100.7" },
                new Peers { ValidatorAddress = _casterY.Address, PeerIP = "198.51.100.8" },
            };
            Globals.BannedIPs ??= new ConcurrentDictionary<string, Peers>();
            Globals.NetworkValidators = new ConcurrentDictionary<string, NetworkValidator>();
            // A validator API listening on this machine, at the port liveness checks use: answers as a current node.
            Globals.ValAPIPort = _local.Port;
            Globals.ValidatorLivenessSweepComplete = true;
            ValidatorListExchange.ClearPending();
        }

        public void Dispose()
        {
            _local.Dispose();
            NodeHttp.PeerHandlerForTests = _priorPeerHandler;
            Globals.ReportedIP = _priorReportedIP;
            ValidatorListExchange.ClearPending();
            Globals.NetworkValidators = _priorNetVals;
            Globals.LastBlock = _priorLastBlock;
            Globals.BlockCasters = _priorCasters;
            Globals.ValidatorAddress = _priorValidator;
            Globals.ValAPIPort = _priorValApiPort;
            Globals.ValidatorLivenessSweepComplete = _priorSweepComplete;
            Globals.ValidatorListSyncedHeight = _priorSyncedHeight;
            Globals.IsWalletEncrypted = _priorEncrypted;
            Globals.EncryptPassword = _priorPassword;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        /// <summary>Answers every HTTP request with 200 "99.0.0" and counts them.</summary>
        private sealed class LocalListener : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private int _requests;
            public int Port { get; }
            public int Requests => Volatile.Read(ref _requests);

            public LocalListener()
            {
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _ = Task.Run(async () =>
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        TcpClient c;
                        try { c = await _listener.AcceptTcpClientAsync(); } catch { return; }
                        Interlocked.Increment(ref _requests);
                        _ = Task.Run(async () =>
                        {
                            using (c)
                            {
                                try
                                {
                                    var s = c.GetStream();
                                    var buf = new byte[4096];
                                    var sb = new StringBuilder();
                                    while (!sb.ToString().Contains("\r\n\r\n"))
                                    {
                                        var n = await s.ReadAsync(buf, 0, buf.Length);
                                        if (n <= 0) break;
                                        sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                                    }
                                    var resp = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 6\r\nConnection: close\r\n\r\n99.0.0");
                                    await s.WriteAsync(resp, 0, resp.Length);
                                }
                                catch { }
                            }
                        });
                    }
                });
            }

            public void Dispose() { _cts.Cancel(); try { _listener.Stop(); } catch { } }
        }

        /// <summary>Stands in for the network on the peer client: answers 200 "99.0.0" (or what it is given) and records each URL asked.</summary>
        private sealed class RecordingPeer : HttpMessageHandler
        {
            public readonly ConcurrentQueue<Uri> Asked = new ConcurrentQueue<Uri>();
            public HttpStatusCode Status = HttpStatusCode.OK;
            public string Answer = "99.0.0";
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Asked.Enqueue(request.RequestUri!);
                return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Answer) });
            }
        }

        private static (PrivateKey Key, string Pub, string Address) NewKey()
        {
            var key = new PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(key.publicKey().toString()).ToLowerInvariant();
            return (key, pub, AccountData.GetHumanAddress(pub));
        }

        private static (PrivateKey Key, string Pub, string Address) FundedValidator()
        {
            var v = NewKey();
            StateData.GetAccountStateTrei().Insert(new AccountStateTrei { Key = v.Address, Balance = 5_001M, Nonce = 0 });
            return v;
        }

        /// <summary>A validator's signed advertisement, relayed with the given address (the signature does not cover it).</summary>
        private static NetworkValidator Advertisement((PrivateKey Key, string Pub, string Address) v, string ip)
        {
            var msg = $"{v.Address}:{TimeUtil.GetTime()}:{v.Pub}";
            return new NetworkValidator
            {
                Address = v.Address, IPAddress = ip, PublicKey = v.Pub, UniqueName = "v",
                SignatureMessage = msg, Signature = SignatureService.CreateSignature(msg, v.Key, v.Pub),
            };
        }

        private static string NewAdvertiser() => $"203.0.113.{Random.Shared.Next(1, 254)}";

        private static ValidatorController Controller()
        {
            var ctx = new DefaultHttpContext();
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.20");
            return new ValidatorController { ControllerContext = new ControllerContext { HttpContext = ctx } };
        }

        private static ValidatorListExchangeRequest SignedBy((PrivateKey Key, string Pub, string Address) caster, ValidatorListEntry entry)
        {
            var entries = new List<ValidatorListEntry> { entry };
            var req = new ValidatorListExchangeRequest { BlockHeight = Tip, CasterAddress = caster.Address, Validators = entries, Timestamp = TimeUtil.GetTime() };
            req.Signature = SignatureService.CreateSignature(ValidatorListExchange.SigningMessage(caster.Address, req.Timestamp, entries), caster.Key, caster.Pub);
            return req;
        }

        private async Task ReportedByBothCasters((PrivateKey Key, string Pub, string Address) v, string ip)
        {
            var entry = new ValidatorListEntry { Address = v.Address, IPAddress = ip, PublicKey = v.Pub, FirstSeenAtHeight = 1, LastSeen = 1 };
            await Controller().ExchangeValidatorList(SignedBy(_casterX, entry));
            await Controller().ExchangeValidatorList(SignedBy(_casterY, entry));
        }

        // ── Gossiped advertisement (push and pull routes both add through AddValidatorToPool) ──────────────

        [Theory]
        [InlineData("127.0.0.1")]
        [InlineData("127.8.9.10")]
        [InlineData("::ffff:127.0.0.1")]
        [InlineData("0.0.0.0")]
        public async Task Advertisement_AtAnAddressOnThisMachine_IsNotDialed_AndNotAdmitted(string ip)
        {
            var v = FundedValidator();

            Assert.False(await NetworkValidator.AddValidatorToPool(Advertisement(v, ip), NewAdvertiser()));

            Assert.Equal(0, _local.Requests);
            Assert.False(Globals.NetworkValidators.ContainsKey(v.Address));
        }

        [Fact]
        public async Task Advertisement_WhoseAddressCarriesAPortAndPath_IsNotDialed_AndNotAdmitted()
        {
            var v = FundedValidator();
            var ip = $"127.0.0.1:{_local.Port}/api/V1/SendExit#";

            Assert.False(await NetworkValidator.AddValidatorToPool(Advertisement(v, ip), NewAdvertiser()));

            Assert.Equal(0, _local.Requests);
        }

        [Theory]
        [InlineData("10.0.0.5")]
        [InlineData("172.16.4.4")]
        [InlineData("192.168.1.20")]
        [InlineData("169.254.169.254")]
        public async Task Advertisement_AtAPrivateOrLinkLocalAddress_IsNotDialed_AndNotAdmitted(string ip)
        {
            var peer = new RecordingPeer();
            NodeHttp.PeerHandlerForTests = peer;
            var v = FundedValidator();

            Assert.False(await NetworkValidator.AddValidatorToPool(Advertisement(v, ip), NewAdvertiser()));

            Assert.Empty(peer.Asked);
        }

        [Fact]
        public async Task Advertisement_AtAPublicAddress_IsAskedForItsVersionAtTheValidatorApi_AndAdmitted()
        {
            var peer = new RecordingPeer();
            NodeHttp.PeerHandlerForTests = peer;
            var v = FundedValidator();

            Assert.True(await NetworkValidator.AddValidatorToPool(Advertisement(v, "8.8.4.4"), NewAdvertiser()));

            var asked = Assert.Single(peer.Asked);
            Assert.Equal($"http://8.8.4.4:{Globals.ValAPIPort}/valapi/validator/GetWalletVersion", asked.ToString());
        }

        [Theory]
        [InlineData("100.64.0.1")]
        [InlineData("100.100.100.100")]
        [InlineData("100.127.255.254")]
        public async Task Advertisement_InSharedAddressSpace_IsNotDialed_AndNotAdmitted(string ip)
        {
            var peer = new RecordingPeer();
            NodeHttp.PeerHandlerForTests = peer;
            var v = FundedValidator();

            Assert.False(await NetworkValidator.AddValidatorToPool(Advertisement(v, ip), NewAdvertiser()));

            Assert.Empty(peer.Asked);
            Assert.False(Globals.NetworkValidators.ContainsKey(v.Address));
        }

        [Theory]
        [InlineData("100.63.255.1")]
        [InlineData("100.128.0.1")]
        public async Task Advertisement_JustOutsideSharedAddressSpace_IsDialed_AndAdmitted(string ip)
        {
            var peer = new RecordingPeer();
            NodeHttp.PeerHandlerForTests = peer;
            var v = FundedValidator();

            Assert.True(await NetworkValidator.AddValidatorToPool(Advertisement(v, ip), NewAdvertiser()));

            Assert.Single(peer.Asked);
        }

        [Fact]
        public async Task Advertisement_AtThisNodesOwnPublicAddress_IsNotDialed_AndNotAdmitted()
        {
            var peer = new RecordingPeer();
            NodeHttp.PeerHandlerForTests = peer;
            Globals.ReportedIP = "8.8.4.4";
            var v = FundedValidator();

            Assert.False(await NetworkValidator.AddValidatorToPool(Advertisement(v, "8.8.4.4"), NewAdvertiser()));

            Assert.Empty(peer.Asked);
            Assert.False(Globals.NetworkValidators.ContainsKey(v.Address));
        }

        [Fact]
        public async Task PendingEntry_ConfirmedAfterTheSweep_IsPromotedOnlyWhenItAnswersAtItsAddress()
        {
            var peer = new RecordingPeer { Status = HttpStatusCode.ServiceUnavailable };
            NodeHttp.PeerHandlerForTests = peer;
            var v = FundedValidator();

            // Advertised once before the sweep: pending, not dialed.
            Globals.ValidatorLivenessSweepComplete = false;
            Assert.True(await NetworkValidator.AddValidatorToPool(Advertisement(v, "8.8.4.4"), "203.0.113.1"));
            Assert.Empty(peer.Asked);
            Assert.False(Globals.NetworkValidators.ContainsKey(v.Address));

            // After the sweep, a second source confirms it: it is asked for its version, does not answer, stays pending.
            Globals.ValidatorLivenessSweepComplete = true;
            Assert.False(await NetworkValidator.AddValidatorToPool(Advertisement(v, "8.8.4.4"), "203.0.113.2"));
            Assert.Single(peer.Asked);
            Assert.False(Globals.NetworkValidators.ContainsKey(v.Address));

            // Once it answers as a current node, the next confirmation promotes it.
            peer.Status = HttpStatusCode.OK;
            Assert.True(await NetworkValidator.AddValidatorToPool(Advertisement(v, "8.8.4.4"), "203.0.113.3"));
            Assert.True(Globals.NetworkValidators.TryGetValue(v.Address, out var promoted));
            Assert.True(promoted!.IsFullyTrusted);
        }

        [Fact]
        public async Task PendingEntry_WithNoAddress_IsNotPromotedAfterTheSweep()
        {
            var peer = new RecordingPeer();
            NodeHttp.PeerHandlerForTests = peer;
            var v = FundedValidator();

            // Advertised once before the sweep without an address: pending.
            Globals.ValidatorLivenessSweepComplete = false;
            Assert.True(await NetworkValidator.AddValidatorToPool(Advertisement(v, ""), "203.0.113.11"));

            // Confirmed after the sweep by sources that name an address: the stored entry still has none, so it cannot
            // answer a liveness check and stays pending.
            Globals.ValidatorLivenessSweepComplete = true;
            Assert.False(await NetworkValidator.AddValidatorToPool(Advertisement(v, "8.8.4.4"), "203.0.113.12"));
            Assert.False(await NetworkValidator.AddValidatorToPool(Advertisement(v, "8.8.4.4"), "203.0.113.13"));
            Assert.Empty(peer.Asked);
            Assert.False(Globals.NetworkValidators.ContainsKey(v.Address));
        }

        // ── Caster-corroborated list entry (ExchangeValidatorList) ─────────────────────────────────────

        [Fact]
        public async Task CorroboratedEntry_AtAnAddressOnThisMachine_IsNotDialed_AndNotRegistered()
        {
            var v = FundedValidator();

            await ReportedByBothCasters(v, "127.0.0.1");

            Assert.Equal(0, _local.Requests);
            Assert.False(Globals.NetworkValidators.ContainsKey(v.Address));
        }

        [Fact]
        public async Task CorroboratedEntry_AtAPublicAddress_IsDialed_AndRegistered()
        {
            var peer = new RecordingPeer();
            NodeHttp.PeerHandlerForTests = peer;
            var v = FundedValidator();

            await ReportedByBothCasters(v, "8.8.4.4");

            var asked = Assert.Single(peer.Asked);
            Assert.Equal($"http://8.8.4.4:{Globals.ValAPIPort}/valapi/validator/GetWalletVersion", asked.ToString());
            Assert.True(Globals.NetworkValidators.ContainsKey(v.Address));
        }

        // ── Post-sync sweep ────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task Sweep_RemovesAnEntryAtAnAddressOnThisMachine_WithoutDialingIt()
        {
            Globals.ValidatorLivenessSweepComplete = false;
            Globals.NetworkValidators["xLOCAL"] = new NetworkValidator { Address = "xLOCAL", IPAddress = "127.0.0.1", IsFullyTrusted = true };
            Globals.NetworkValidators["xPATH"] = new NetworkValidator { Address = "xPATH", IPAddress = $"127.0.0.1:{_local.Port}/x#", IsFullyTrusted = true };

            await NetworkValidator.RunPostSyncLivenessSweep();

            Assert.Equal(0, _local.Requests);
            Assert.False(Globals.NetworkValidators.ContainsKey("xLOCAL"));
            Assert.False(Globals.NetworkValidators.ContainsKey("xPATH"));
        }

        [Fact]
        public async Task Sweep_KeepsAnEntryThatAnswersWithItsVersion_AndRemovesOneWhoseAnswerIsLongerThanAVersion()
        {
            var current = new RecordingPeer();
            var talkative = new RecordingPeer { Answer = "99.0.0" + new string(' ', 64 * 1024) };
            NodeHttp.PeerHandlerForTests = new ByHost(new Dictionary<string, HttpMessageHandler> { ["8.8.4.4"] = current, ["8.8.8.8"] = talkative });
            Globals.ValidatorLivenessSweepComplete = false;
            Globals.NetworkValidators["xCURRENT"] = new NetworkValidator { Address = "xCURRENT", IPAddress = "8.8.4.4", IsFullyTrusted = true };
            Globals.NetworkValidators["xLONG"] = new NetworkValidator { Address = "xLONG", IPAddress = "8.8.8.8", IsFullyTrusted = true };

            await NetworkValidator.RunPostSyncLivenessSweep();

            Assert.Single(current.Asked);
            Assert.Single(talkative.Asked);
            Assert.True(Globals.NetworkValidators.ContainsKey("xCURRENT"));
            Assert.False(Globals.NetworkValidators.ContainsKey("xLONG"));
        }

        /// <summary>Sends each request to the handler for its host.</summary>
        private sealed class ByHost : DelegatingHandler
        {
            private readonly Dictionary<string, HttpMessageHandler> _byHost;
            public ByHost(Dictionary<string, HttpMessageHandler> byHost) { _byHost = byHost; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                new HttpMessageInvoker(_byHost[request.RequestUri!.Host], disposeHandler: false).SendAsync(request, cancellationToken);
        }
    }
}
