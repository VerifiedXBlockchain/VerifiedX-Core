using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using NBitcoin;
using VerifiedXCore.Bitcoin.ElectrumX;
using VerifiedXCore.Models;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The Electrum client talks only to a server whose certificate the system trust store and the host name vouch for,
    /// or to one presenting exactly the certificate pinned for it. Driven through the client and the server pool against
    /// a local TLS server, and through Config.ProcessConfig for where pins come from.
    /// </summary>
    [Collection("GlobalCasterState")]
    public class ElectrumCertificateTests : IDisposable
    {
        private const string BalanceReply = "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"confirmed\":150000000,\"unconfirmed\":0}}\n";

        private readonly Dictionary<FieldInfo, object?> _priorFields;
        private readonly Dictionary<PropertyInfo, object?> _priorProperties;
        private readonly StunServer[] _priorStun = Globals.STUNServers.ToArray();

        public ElectrumCertificateTests()
        {
            _priorFields = typeof(Globals).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => !f.IsLiteral && !f.IsInitOnly)
                .ToDictionary(f => f, f => f.GetValue(null));
            // ProcessConfig also sets properties (the server list, the Bitcoin network and its address formats).
            _priorProperties = typeof(Globals).GetProperties(BindingFlags.Public | BindingFlags.Static)
                .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0)
                .ToDictionary(p => p, p => p.GetValue(null));
        }

        public void Dispose()
        {
            foreach (var (field, value) in _priorFields)
                field.SetValue(null, value);
            foreach (var (property, value) in _priorProperties)
                property.SetValue(null, value);
            Globals.STUNServers = new ConcurrentBag<StunServer>(_priorStun);
        }

        private static IDestination SomeAddress() => new Key().PubKey.GetAddress(ScriptPubKeyType.Segwit, Network.Main);

        // ---------------------------------------------------------------- client against a TLS server

        [Theory]
        [InlineData("localhost")]          // the right name, but nothing vouches for the certificate
        [InlineData("another.example")]    // and a certificate made out to another host
        public async Task SelfSignedServer_WithoutAPin_IsRefused_BeforeAnyRequestIsSent(string certificateName)
        {
            using var server = new TlsServer(certificateName, BalanceReply);
            var client = new Client("localhost", server.Port, true);

            var balance = await client.GetBalance(SomeAddress());

            Assert.False(client.LastCallAnswered);
            Assert.False(client.LastCallSucceeded);
            Assert.Equal(0M, balance.Confirmed);
            // The reason names the certificate seen, so an operator who expects it can pin it.
            Assert.Contains(server.Fingerprint, client.LastFailure);
            Assert.False(await server.GotARequest());
        }

        [Fact]
        public async Task SelfSignedServer_WithItsCertificatePinned_Connects()
        {
            using var server = new TlsServer("localhost", BalanceReply);
            var client = new Client("localhost", server.Port, true, server.Fingerprint);

            var balance = await client.GetBalance(SomeAddress());

            Assert.True(client.LastCallSucceeded, client.LastFailure);
            Assert.Equal(150000000M, balance.Confirmed);
        }

        [Fact]
        public async Task APin_AcceptsTheFingerprintAsToolsPrintIt_UppercaseWithColons()
        {
            using var server = new TlsServer("localhost", BalanceReply);
            var printed = string.Join(":", Enumerable.Range(0, 32).Select(i => server.Fingerprint.Substring(i * 2, 2).ToUpperInvariant()));
            var client = new Client("localhost", server.Port, true, printed);

            await client.GetBalance(SomeAddress());

            Assert.True(client.LastCallSucceeded, client.LastFailure);
        }

        [Fact]
        public async Task ServerPresentingAnotherCertificateThanThePinnedOne_IsRefused()
        {
            using var pinned = new TlsServer("localhost", BalanceReply);
            using var impostor = new TlsServer("localhost", BalanceReply);
            var client = new Client("localhost", impostor.Port, true, pinned.Fingerprint);

            await client.GetBalance(SomeAddress());

            Assert.False(client.LastCallAnswered);
            Assert.False(await impostor.GotARequest());
        }

        [Fact]
        public async Task Pool_UsesTheServersPin_AndCoolsDownAServerItCannotTrust()
        {
            using var server = new TlsServer("localhost", BalanceReply);
            using var untrusted = new TlsServer("localhost", BalanceReply);
            var good = new ClientSettings { Host = "localhost", Port = server.Port, UseSsl = true, CertSha256 = server.Fingerprint };
            var bad = new ClientSettings { Host = "localhost", Port = untrusted.Port, UseSsl = true };

            var (ok, balance) = await ElectrumServerPool.AttemptAsync(good, c => c.GetBalance(SomeAddress()));
            var (badOk, _) = await ElectrumServerPool.AttemptAsync(bad, c => c.GetBalance(SomeAddress()));

            Assert.True(ok);
            Assert.Equal(150000000M, balance.Confirmed);
            Assert.False(badOk);
            Assert.Equal(1UL, bad.FailCount);
            Assert.True(bad.CooldownUntilUtc > DateTime.UtcNow);
        }

        /// <summary>
        /// The attempt's bound covers connecting and asking together, the client's own bounds are for each of the two. So a
        /// server slow to connect and then silent outlasts the attempt, and its connection must not outlast it too.
        /// </summary>
        [Fact]
        public async Task Pool_ACallThatWasGivenUp_LeavesNoConnectionOpen()
        {
            using var server = new TlsServer("localhost", reply: null, handshakeAfterMs: 1500);
            var settings = new ClientSettings { Host = "localhost", Port = server.Port, UseSsl = true, CertSha256 = server.Fingerprint };

            var (ok, _) = await ElectrumServerPool.AttemptAsync(settings, c => c.GetBalance(SomeAddress()), TimeSpan.FromSeconds(2));

            Assert.False(ok);
            Assert.Equal(1UL, settings.FailCount);
            await Task.WhenAny(server.Served, Task.Delay(1000)); // left alone it stays open for another 1.5 seconds
            Assert.True(server.Served.IsCompleted, "the connection is still open");
            Assert.True(await server.Served, "the server was never asked");
        }

        // ---------------------------------------------------------------- the decision itself

        [Fact]
        public void CertificateTheSystemVouchesFor_IsAccepted_PinnedOrNot()
        {
            var seen = new string('a', 64);
            Assert.True(Client.CertificateAccepted(null, seen, SslPolicyErrors.None));
            Assert.True(Client.CertificateAccepted(new string('b', 64), seen, SslPolicyErrors.None));
        }

        [Theory]
        [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch)]
        [InlineData(SslPolicyErrors.RemoteCertificateChainErrors)]
        [InlineData(SslPolicyErrors.RemoteCertificateNotAvailable)]
        public void CertificateWithAnyValidationError_IsRefused_UnlessItIsThePinnedOne(SslPolicyErrors errors)
        {
            var seen = new string('a', 64);
            Assert.False(Client.CertificateAccepted(null, seen, errors));
            Assert.False(Client.CertificateAccepted("", seen, errors));
            Assert.False(Client.CertificateAccepted(new string('b', 64), seen, errors));
            Assert.False(Client.CertificateAccepted(seen, null, errors));
            Assert.False(Client.CertificateAccepted("aa", "aa", errors)); // not a SHA-256 fingerprint
            Assert.True(Client.CertificateAccepted(seen, seen, errors));
        }

        // ---------------------------------------------------------------- where pins come from

        [Fact]
        public void ConfiguredServers_TakeAnOptionalFingerprintAfterThePort()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;
            var fingerprint = new string('c', 64);
            var printed = string.Join(":", Enumerable.Repeat("CC", 32));

            Config.Config.ProcessConfig(new Config.Config
            {
                ElectrumServers = $"plain.example:50002,https://pinned.example:50002:{fingerprint},printed.example:50002:{printed},mistyped.example:50002:abc123"
            });

            var servers = Globals.ClientSettings.ToDictionary(s => s.Host);
            Assert.Equal(4, servers.Count);
            Assert.Null(servers["plain.example"].CertSha256);
            Assert.Equal(50002, servers["pinned.example"].Port);
            Assert.Equal(fingerprint, servers["pinned.example"].CertSha256);
            Assert.Equal(fingerprint, servers["printed.example"].CertSha256);
            Assert.Null(servers["mistyped.example"].CertSha256);
        }

        [Fact]
        public void BuiltInMainnetServers_AreValidatedNormallyOrPinned()
        {
            Globals.IsTestNet = false;
            Globals.IsCustomTestNet = false;

            Config.Config.ProcessConfig(new Config.Config());

            var pins = Globals.ClientSettings.ToDictionary(s => s.Host, s => s.CertSha256);
            Assert.Equal(6, pins.Count);
            // Certificates from a public authority: no pin.
            Assert.Null(pins["electrum.blockstream.info"]);
            Assert.Null(pins["electrum.diynodes.com"]);
            // Self-signed: each pinned to a whole SHA-256 fingerprint.
            foreach (var host in new[] { "bitcoin.lu.ke", "electrum.emzy.de", "electrum.bitaroo.net", "fulcrum.sethforprivacy.com" })
                Assert.Matches("^[0-9a-f]{64}$", pins[host]);
        }

        [Fact]
        public void TestnetServers_AreValidatedNormally()
        {
            Globals.IsTestNet = true;
            Globals.IsCustomTestNet = false;

            Config.Config.ProcessConfig(new Config.Config { TestNet = true });

            Assert.NotEmpty(Globals.ClientSettings);
            Assert.All(Globals.ClientSettings, s => Assert.Null(s.CertSha256));
        }

        /// <summary>A one-connection TLS server with a self-signed certificate: answers one request line with a fixed reply.</summary>
        internal sealed class TlsServer : IDisposable
        {
            private readonly TcpListener _listener = TcpListener.Create(0); // both address families: "localhost" may resolve to either
            private readonly X509Certificate2 _certificate;
            private readonly Task<bool> _served;

            public int Port { get; }
            public string Fingerprint { get; }

            /// <summary>Ends when the server is done with its client: true when it was asked something.</summary>
            public Task<bool> Served => _served;

            /// <summary>Without a <paramref name="reply"/> it stays silent until the client closes the connection.</summary>
            public TlsServer(string certificateName, string? reply, int handshakeAfterMs = 0)
            {
                using var key = RSA.Create(2048);
                var request = new CertificateRequest($"CN={certificateName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                var names = new SubjectAlternativeNameBuilder();
                names.AddDnsName(certificateName);
                request.CertificateExtensions.Add(names.Build());
                using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
                // Through PKCS#12 so the private key is usable by a server-side SslStream on every platform.
                _certificate = new X509Certificate2(made.Export(X509ContentType.Pfx));
                Fingerprint = Convert.ToHexString(SHA256.HashData(_certificate.RawData)).ToLowerInvariant();

                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _served = Task.Run(async () =>
                {
                    try
                    {
                        using var socket = await _listener.AcceptTcpClientAsync();
                        using var tls = new SslStream(socket.GetStream(), false);
                        await Task.Delay(handshakeAfterMs);
                        await tls.AuthenticateAsServerAsync(_certificate);
                        var asked = new StreamReader(tls, Encoding.UTF8);
                        var line = await asked.ReadLineAsync();
                        if (line == null)
                            return false;
                        if (reply == null)
                        {
                            try { await asked.ReadLineAsync(); } catch (IOException) { /* closed without a goodbye */ }
                            return true;
                        }
                        var bytes = Encoding.UTF8.GetBytes(reply);
                        await tls.WriteAsync(bytes, 0, bytes.Length);
                        await tls.FlushAsync();
                        await Task.Delay(500);
                        return true;
                    }
                    catch { return false; /* handshake refused by the client, or the listener stopped */ }
                });
            }

            /// <summary>Whether a client got as far as sending a request.</summary>
            public async Task<bool> GotARequest()
            {
                var finished = await Task.WhenAny(_served, Task.Delay(3000));
                return finished == _served && await _served;
            }

            public void Dispose()
            {
                _listener.Stop();
                _certificate.Dispose();
            }
        }
    }
}
