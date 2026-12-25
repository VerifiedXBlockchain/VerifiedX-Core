using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// The FROST routes that take a public key's signature as their only caller check judge everything that costs no
    /// check first (who is named, the time, the endpoint a session was started from, the start signature the session
    /// already holds), and check a signature only while its source has room: signatures that did not verify are counted
    /// by network, every network without a count of its own shares one count, and past it a request is refused unchecked.
    /// The leader's node, at the address its session was started from, keeps a count of its own. The key ceremony's start
    /// record holds each leader to its share and drops its expired starts from the oldest end. The FROST server listens on its one port only.
    /// Driven through the FROST routes on a test server, each request from the address it names.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private const string StartedFrom = "198.51.100.20";

        private async Task<TestServer> ParticipantServer()
        {
            await Start();
            Globals.IsChainSynced = true;
            Globals.ValidatorAddress = Signers[1].Address;
            VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
            return new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
        }

        private static async Task<(HttpStatusCode Status, string Body)> SendFrom(TestServer server, string from, string method, string path, Action<IHeaderDictionary>? headers = null, string? body = null)
        {
            var context = await server.SendAsync(c =>
            {
                c.Request.Method = method;
                c.Request.Path = path;
                c.Connection.RemoteIpAddress = IPAddress.Parse(from);
                headers?.Invoke(c.Request.Headers);
                if (body != null)
                {
                    var bytes = Encoding.UTF8.GetBytes(body);
                    c.Request.Body = new MemoryStream(bytes);
                    c.Request.ContentLength = bytes.Length;
                    c.Request.ContentType = "application/json";
                }
            });
            using var reader = new StreamReader(context.Response.Body);
            return ((HttpStatusCode)context.Response.StatusCode, await reader.ReadToEndAsync());
        }

        /// <summary>The counts of signatures that did not verify, at a minute of the test's choosing, put back afterwards.</summary>
        private sealed class CountedChecks : IDisposable
        {
            private readonly Func<long> _priorNow = FrostSignatureChecks.NowMs;
            private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Peers> _priorBans = Globals.BannedIPs;
            public long Now = 1_000_000L;
            public CountedChecks()
            {
                FrostSignatureChecks.Clear();
                FrostReadAuth.ForgetVerifiedReads();
                FrostSignatureChecks.NowMs = () => Now;
                Globals.BannedIPs = new System.Collections.Concurrent.ConcurrentDictionary<string, Peers>();
            }
            public void Dispose()
            {
                FrostSignatureChecks.NowMs = _priorNow;
                FrostSignatureChecks.Clear();
                FrostReadAuth.ForgetVerifiedReads();
                Globals.BannedIPs = _priorBans;
            }
        }

        /// <summary>A key ceremony the leader started from <see cref="StartedFrom"/>, held by this participant.</summary>
        private async Task<FrostDKGStartRequest> StartedCeremony(TestServer server)
        {
            var start = LeadersStart(FrostDkgAttestation.NewContractUid());
            start.Network = ConsensusMessageFormatter.NetworkName;
            start.BodySignature = SignedBy(Leader, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
            var (status, body) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            Assert.True(status == HttpStatusCode.OK, body);
            _opened.Add(start.SessionId);
            return start;
        }

        [Fact]
        public async Task ReadsWhoseSignaturesDoNotVerify_AreCounted_AndPastTheCountAreRefusedUnchecked_WithABrowsersHeadersOrWithout()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            var path = $"/frost/dkg/result/{id}";
            // Named for the leader, whose key is public, and signed by another: a full check that fails. A browser's
            // fetch headers kept such a read from ever being banned, and the ban does not keep anyone off this port.
            Action<IHeaderDictionary> Junk(long? at = null) => h =>
            {
                var t = at ?? TimeUtil.GetTime();
                h[FrostReadAuth.CallerHeader] = Leader.Address;
                h[FrostReadAuth.TimestampHeader] = t.ToString();
                h[FrostReadAuth.SignatureHeader] = SignedBy(Unfunded, FrostReadAuth.Message(FrostReadAuth.DkgResult, id, Leader.Address, t));
                h["Sec-Fetch-Site"] = "cross-site";
            };
            Action<IHeaderDictionary> Signed(V by)
            {
                var t = TimeUtil.GetTime();
                var signature = SignedBy(by, FrostReadAuth.Message(FrostReadAuth.DkgResult, id, by.Address, t));
                return h => { h[FrostReadAuth.CallerHeader] = by.Address; h[FrostReadAuth.TimestampHeader] = t.ToString(); h[FrostReadAuth.SignatureHeader] = signature; };
            }

            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, Nth("203.0.113.70", i), "GET", path, Junk())).Status);
            // Past its count, its network is refused unchecked, from any of its addresses.
            var refused = await SendFrom(server, "203.0.113.70", "GET", path, Junk());
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.Status);
            Assert.Contains(FrostSignatureChecks.Busy, refused.Body);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, "203.0.113.71", "GET", path, Junk())).Status);
            // A read whose time is too far from this node's is refused before any check, so it is neither checked nor counted.
            for (var i = 0; i < 2 * FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, "192.0.2.1", "GET", path, Junk(TimeUtil.GetTime() - FrostReadAuth.MaxSkewSeconds - 60))).Status);

            // A held session's reads are counted by their network alone, never in the count other networks share: past
            // their counts, networks are refused unchecked one by one, and a participant on another network is still read.
            var networks = FrostSignatureChecks.FailuresAMinuteFromOthers / FrostSignatureChecks.FailuresPerSourceAMinute;
            for (var n = 1; n < networks; n++)
                for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                    Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, Nth($"203.0.{114 + n}.1", i), "GET", path, Junk())).Status);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, "203.0.115.1", "GET", path, Junk())).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, "192.0.2.1", "GET", path, Junk())).Status);
            var elsewhere = await SendFrom(server, "192.0.2.1", "GET", path, Signed(Holder));
            Assert.NotEqual(HttpStatusCode.Forbidden, elsewhere.Status);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, elsewhere.Status);
            Assert.Empty(Globals.BannedIPs);

            // The leader's node, at the address it started the session from, has a count of its own, and its read is answered.
            var leaders = Signed(Leader);
            var answered = await SendFrom(server, StartedFrom, "GET", path, leaders);
            Assert.NotEqual(HttpStatusCode.Forbidden, answered.Status);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, answered.Status);
            // The same read sent again is not checked again: from a network past its count, it is still the leader's read.
            var again = await SendFrom(server, "203.0.113.70", "GET", path, leaders);
            Assert.NotEqual(HttpStatusCode.Forbidden, again.Status);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, again.Status);

            // A minute on, every count starts again.
            checks.Now += 60_000;
            Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, "203.0.113.70", "GET", path, Junk())).Status);
            var participant = await SendFrom(server, "192.0.2.1", "GET", path, Signed(Holder));
            Assert.NotEqual(HttpStatusCode.Forbidden, participant.Status);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, participant.Status);
        }

        /// <summary>
        /// A place in the counts is taken before a signature is checked: bad reads sent together, with room left for one,
        /// have one checked and the rest refused unchecked. A read whose signature verifies gives its place back.
        /// </summary>
        [Fact]
        public async Task BadReadsSentTogether_WithRoomForOne_HaveOneChecked_AndAReadThatVerifiesGivesItsPlaceBack()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            var path = $"/frost/dkg/result/{id}";
            Action<IHeaderDictionary> Read(V signer)
            {
                var t = TimeUtil.GetTime();
                var signature = SignedBy(signer, FrostReadAuth.Message(FrostReadAuth.DkgResult, id, Holder.Address, t));
                // A browser's fetch headers, so the bad reads are counted without banning anyone.
                return h => { h[FrostReadAuth.CallerHeader] = Holder.Address; h[FrostReadAuth.TimestampHeader] = t.ToString(); h[FrostReadAuth.SignatureHeader] = signature; h["Sec-Fetch-Site"] = "cross-site"; };
            }
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute - 1; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, Nth("203.0.113.70", i), "GET", path, Read(Unfunded))).Status);
            // The participant's own reads from that network verify, and take nothing from what is left.
            for (var i = 0; i < 3; i++)
            {
                var read = await SendFrom(server, "203.0.113.90", "GET", path, Read(Holder));
                Assert.NotEqual(HttpStatusCode.Forbidden, read.Status);
                Assert.NotEqual(HttpStatusCode.TooManyRequests, read.Status);
            }

            var together = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => SendFrom(server, $"203.0.113.{100 + i}", "GET", path, Read(Unfunded))));
            Assert.Equal(1, together.Count(r => r.Status == HttpStatusCode.Forbidden));
            Assert.Equal(15, together.Count(r => r.Status == HttpStatusCode.TooManyRequests));
        }

        [Fact]
        public async Task AReportOfABadShareWhoseSignatureDoesNotVerify_IsCounted_AndPastTheCountRefusedUnchecked()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            FrostSessionStorage.DKGSessions[id].Round1Commitments.TryAdd(Holder.Address, "the accuser's commitment");
            var report = JsonConvert.SerializeObject(new { Accuser = Holder.Address, Signature = SignedBy(Unfunded, "not the report") });
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, Nth("203.0.113.120", i), "POST", $"/frost/dkg/reveal/{id}", body: report)).Status);
            var refused = await SendFrom(server, "203.0.113.120", "POST", $"/frost/dkg/reveal/{id}", body: report);
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.Status);
            Assert.Contains(FrostSignatureChecks.Busy, refused.Body);
        }

        [Fact]
        public async Task AKeyCeremonyAbortWhoseSignatureDoesNotVerify_IsCounted_AndTheLeadersOwnAbortStillEndsIt()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            string Abort(V signer)
            {
                var t = TimeUtil.GetTime();
                return JsonConvert.SerializeObject(new FrostDKGAbortRequest
                {
                    SessionId = id, LeaderAddress = Leader.Address, Timestamp = t, LeaderSignature = SignedBy(signer, FrostDKGAbortRequest.Message(id, Leader.Address, t)),
                });
            }
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, Nth("203.0.113.80", i), "POST", "/frost/dkg/abort", body: Abort(Unfunded))).Status);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, "203.0.113.80", "POST", "/frost/dkg/abort", body: Abort(Unfunded))).Status);
            Assert.False(FrostSessionStorage.DKGSessions[id].IsAborted);

            var (status, body) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/abort", body: Abort(Leader));
            Assert.True(status == HttpStatusCode.OK, body);
            Assert.Contains("\"Aborted\":true", body);
        }

        /// <summary>
        /// A signing session's round headers carry the start signature the session already holds, so it is matched, not
        /// checked again; a legacy vault's session takes its rounds only from the endpoint that started it, judged first;
        /// any other signature is checked within its source's count. So is an abort's.
        /// </summary>
        [Fact]
        public async Task ASigningSessionsHeadersAndAbort_AreJudgedWithoutAChecksCostFirst_AndOtherSignaturesWithinTheCount()
        {
            using var server = await ParticipantServer();
            using var checks = new CountedChecks();
            var t = TimeUtil.GetTime();
            SigningSession Session(string sessionId, bool watched) => new()
            {
                SessionId = sessionId, LeaderAddress = Leader.Address, SignerAddresses = Signers.Select(v => v.Address).ToList(), RequiredThreshold = 51,
                StartTimestamp = t, LeaderStartTimestamp = t, LeaderStartSignature = SignedBy(Leader, $"{sessionId}.{Leader.Address}.{t}"),
                LeaderRemoteIp = "198.51.100.9", StartContentSignature = watched ? "signed-in-full" : null,
            };
            var watchedId = "watched-" + Guid.NewGuid().ToString("N");
            var legacyId = "legacy-" + Guid.NewGuid().ToString("N");
            FrostSessionStorage.SigningSessions[watchedId] = Session(watchedId, watched: true);
            FrostSessionStorage.SigningSessions[legacyId] = Session(legacyId, watched: false);
            Action<IHeaderDictionary> Headers(string sessionId, string signature) => h =>
            {
                h["X-Frost-Leader"] = Leader.Address;
                h["X-Frost-Timestamp"] = t.ToString();
                h["X-Frost-Signature"] = signature;
            };
            try
            {
                // A legacy vault's session, from an address that did not start it: refused before any check, and never counted.
                for (var i = 0; i < 2 * FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                {
                    var (status, body) = await SendFrom(server, "203.0.113.90", "GET", $"/frost/sign/share/{legacyId}", Headers(legacyId, SignedBy(Unfunded, $"{legacyId}.{Leader.Address}.{t}")));
                    Assert.Equal(HttpStatusCode.Forbidden, status);
                    Assert.Contains("did not come from the endpoint", body);
                }

                // A watched vault's session, from anywhere: another signature than the one it holds is checked, and counted.
                for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                    Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, Nth("203.0.113.90", i), "GET", $"/frost/sign/share/{watchedId}", Headers(watchedId, SignedBy(Unfunded, $"{watchedId}.{Leader.Address}.{t}")))).Status);
                Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, "203.0.113.90", "GET", $"/frost/sign/share/{watchedId}", Headers(watchedId, SignedBy(Unfunded, $"{watchedId}.{Leader.Address}.{t}")))).Status);
                // The start signature the session holds is matched as it is, from that network too.
                var matched = await SendFrom(server, "203.0.113.90", "GET", $"/frost/sign/share/{watchedId}", Headers(watchedId, FrostSessionStorage.SigningSessions[watchedId].LeaderStartSignature!));
                Assert.DoesNotContain("Leader auth failed", matched.Body);

                // An abort whose signatures do not verify: counted with the network's other failures, and the session stays.
                string Abort(string sessionId, string leaderSignature, string? content) => JsonConvert.SerializeObject(new FrostSigningAbortRequest
                {
                    SessionId = sessionId, LeaderAddress = Leader.Address, Timestamp = t, LeaderSignature = leaderSignature, ContentSignature = content,
                });
                var startSignature = FrostSessionStorage.SigningSessions[watchedId].LeaderStartSignature!;
                var junkContent = SignedBy(Unfunded, FrostDkgLeaderAuth.SigningAbortMessage(watchedId));
                var busy = await SendFrom(server, "203.0.113.90", "POST", "/frost/sign/abort", body: Abort(watchedId, startSignature, junkContent));
                Assert.Equal(HttpStatusCode.TooManyRequests, busy.Status);
                Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, "203.0.113.91", "POST", "/frost/sign/abort", body: Abort(watchedId, startSignature, null))).Status);   // none carried: refused unchecked
                for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                    Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, Nth("203.0.114.90", i), "POST", "/frost/sign/abort", body: Abort(watchedId, startSignature, junkContent))).Status);
                Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, "203.0.114.90", "POST", "/frost/sign/abort", body: Abort(watchedId, startSignature, junkContent))).Status);
                Assert.True(FrostSessionStorage.SigningSessions.ContainsKey(watchedId));

                // The leader's own abort, from its node: the session ends.
                var (aborted, abortBody) = await SendFrom(server, "198.51.100.9", "POST", "/frost/sign/abort",
                    body: Abort(watchedId, startSignature, SignedBy(Leader, FrostDkgLeaderAuth.SigningAbortMessage(watchedId))));
                Assert.True(aborted == HttpStatusCode.OK, abortBody);
                Assert.False(FrostSessionStorage.SigningSessions.ContainsKey(watchedId));
            }
            finally
            {
                FrostSessionStorage.SigningSessions.TryRemove(watchedId, out _);
                FrostSessionStorage.SigningSessions.TryRemove(legacyId, out _);
            }
        }

        /// <summary>
        /// The start record drops the starts past their time from its oldest end as new ones arrive, never by reading them
        /// all, and holds at most one leader's share of starts for each leader: past it, that leader's new start is refused,
        /// another leader's is not, and no start still in date is forgotten (it would open its ceremony again).
        /// </summary>
        [Fact]
        public void TheStartRecord_DropsExpiredStartsFromItsOldestEnd_AndHoldsEachLeaderToItsShare()
        {
            FrostSessionStorage.ForgetDkgStarts();
            const long t0 = 1_000_000;
            var expired = t0 + 2 * FrostSessionStorage.DKG_START_MAX_AGE_SECONDS + 1;
            var prior = FrostSessionStorage.MaxSeenDkgStartsPerLeader;
            const int perLeader = 40;                                                          // each start is written down, and deleted once past its time
            const int leaders = 20;
            FrostSessionStorage.MaxSeenDkgStartsPerLeader = perLeader;
            try
            {
                for (var i = 0; i < leaders * perLeader; i++)
                    Assert.True(FrostSessionStorage.NoteDkgStart($"s{i}", t0, $"leader{i / perLeader}"));
                Assert.Equal(leaders * perLeader, FrostSessionStorage.SeenDkgStartCount);
                Assert.Equal(FrostSessionStorage.DkgStartsOfLeaderFullReason, FrostSessionStorage.DkgStartRecordRefusal("leader0", t0 + 10));
                Assert.Equal(FrostSessionStorage.DkgStartsOfLeaderFullReason,
                    FrostSessionStorage.DkgStartRefusal(Array.Empty<DKGSession>(), t0 + 10, "fresh-id", t0 + 10, "leader0", "203.0.113.0/24"));
                Assert.Null(FrostSessionStorage.DkgStartRecordRefusal("someone-new", t0 + 10));   // another leader is not held up
                Assert.True(FrostSessionStorage.DkgStartWasSeen("s0"));                            // nothing in date is forgotten
                Assert.False(FrostSessionStorage.NoteDkgStart("s0", t0 + 10, "leader0"));

                // Past their time, they go as the next start arrives, and the leader may start again.
                Assert.Null(FrostSessionStorage.DkgStartRecordRefusal("leader0", expired));
                Assert.True(FrostSessionStorage.NoteDkgStart("after", expired, "leader0"));
                Assert.Equal(1, FrostSessionStorage.SeenDkgStartCount);
                Assert.False(FrostSessionStorage.DkgStartWasSeen("s0"));
            }
            finally { FrostSessionStorage.MaxSeenDkgStartsPerLeader = prior; FrostSessionStorage.ForgetDkgStarts(); }
        }

        /// <summary>A leader's room in the start record is judged as each start is recorded: starts recorded together never pass it.</summary>
        [Fact]
        public async Task StartsRecordedTogether_AtALeadersLimit_AreRecordedOnlyUpToIt()
        {
            FrostSessionStorage.ForgetDkgStarts();
            var prior = FrostSessionStorage.MaxSeenDkgStartsPerLeader;
            FrostSessionStorage.MaxSeenDkgStartsPerLeader = 5;
            try
            {
                const long now = 1_000_000;
                for (var i = 0; i < 4; i++) Assert.True(FrostSessionStorage.NoteDkgStart($"before{i}", now, "leader"));
                using var go = new System.Threading.ManualResetEventSlim(false);
                var tasks = Enumerable.Range(0, 32).Select(i => Task.Run(() =>
                {
                    go.Wait();
                    var noted = FrostSessionStorage.NoteDkgStart($"together{i}", now, "leader", out var refusal);
                    return (noted, refusal);
                })).ToList();
                go.Set();
                var results = await Task.WhenAll(tasks);
                Assert.Equal(1, results.Count(r => r.noted));
                Assert.All(results.Where(r => !r.noted), r => Assert.Equal(FrostSessionStorage.DkgStartsOfLeaderFullReason, r.refusal));
                Assert.Equal(5, FrostSessionStorage.SeenDkgStartCount);
                Assert.True(FrostSessionStorage.NoteDkgStart("another-leaders", now, "another"));
            }
            finally
            {
                FrostSessionStorage.MaxSeenDkgStartsPerLeader = prior;
                FrostSessionStorage.ForgetDkgStarts();
            }
        }

        [Fact]
        public async Task ALeaderPastItsShareOfTheStartRecord_IsRefusedAtTheRoute_AndAnotherLeaderIsNot()
        {
            var client = await Participant();
            var prior = FrostSessionStorage.MaxSeenDkgStartsPerLeader;
            FrostSessionStorage.MaxSeenDkgStartsPerLeader = 1;
            try
            {
                var (first, firstBody) = await Post(client, LeadersStart(FrostDkgAttestation.NewContractUid()));
                Assert.True(first == HttpStatusCode.OK, firstBody);
                var (second, secondBody) = await Post(client, LeadersStart(FrostDkgAttestation.NewContractUid()));
                Assert.Equal(HttpStatusCode.TooManyRequests, second);
                Assert.Contains(FrostSessionStorage.DkgStartsOfLeaderFullReason, secondBody);
                var (other, otherBody) = await Post(client, LeadersStart(FrostDkgAttestation.NewContractUid(), leader: Holder));
                Assert.True(other == HttpStatusCode.OK, otherBody);
            }
            finally { FrostSessionStorage.MaxSeenDkgStartsPerLeader = prior; }
        }

        /// <summary>The FROST server listens on its port only: the TLS listener on the port after it, which no node or tool used, is gone.</summary>
        [Fact]
        public async Task TheFrostServer_ListensOnItsPortOnly()
        {
            var port = FrostConnectionLimitsTests.FreePortPair();
            var limits = new FrostConnectionLimits(() => null);
            using var host = new HostBuilder()
                .ConfigureWebHost(web => web
                    .UseKestrel(options => FrostServer.ConfigureKestrel(options, port, limits))
                    .UseStartup<FrostStartup>())
                .Build();
            await host.StartAsync();
            try
            {
                using (var plain = new TcpClient()) await plain.ConnectAsync(IPAddress.Loopback, port);
                using var next = new TcpClient();
                await Assert.ThrowsAnyAsync<SocketException>(() => next.ConnectAsync(IPAddress.Loopback, port + 1));
            }
            finally { await host.StopAsync(TimeSpan.FromSeconds(2)); }
        }
    }
}
