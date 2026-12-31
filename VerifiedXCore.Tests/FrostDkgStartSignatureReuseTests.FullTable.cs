using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Where signature checks are counted with the table of sources full: a bonded validator's connection by its settled
    /// address, and an address that has proved a session's key by that session's own record. Any other new source has no count
    /// there and is answered busy. With room in the table every source is counted in it. Driven through the FROST routes on a
    /// test server.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private const string BondedIp = "198.18.7.7";
        private int _sourcesMade;

        /// <summary>The table of sources held to a size a test fills quickly, put back afterwards.</summary>
        private sealed class SmallTable : IDisposable
        {
            private readonly int _prior = FrostSignatureChecks.MaxSources;
            public SmallTable() => FrostSignatureChecks.MaxSources = 100;
            public void Dispose() => FrostSignatureChecks.MaxSources = _prior;
        }

        /// <summary>The server's connection limits with one bonded validator, at <see cref="BondedIp"/>.</summary>
        private static FrostConnectionLimits OneBonded()
        {
            var limits = new FrostConnectionLimits(() => new[] { BondedIp });
            limits.ReadValidators();
            return limits;
        }

        /// <summary>A full table: made-up sources of this minute, one check counted for each, until a new one has no place.</summary>
        private void FullTable()
        {
            for (var made = 0; ; made++)
            {
                Assert.True(made <= 2 * FrostSignatureChecks.MaxSources, "the table is not full");
                var key = "net:made-up-" + _sourcesMade++;
                if (FrostSignatureChecks.TryReserve(new FrostSignatureChecks.Source(key, Shared: false, key)) == null) break;
            }
            Assert.True(FrostSignatureChecks.SourcesForTests() >= FrostSignatureChecks.MaxSources);
        }

        /// <summary><see cref="SendFrom"/> over a connection placed by <paramref name="limits"/>.</summary>
        private static async Task<(HttpStatusCode Status, string Body)> SendPlaced(TestServer server, FrostConnectionLimits limits, string from, string method, string path,
            Action<IHeaderDictionary>? headers = null, string? body = null)
        {
            using var place = limits.TryAdmit(IPAddress.Parse(from));
            Assert.NotNull(place);
            var context = await server.SendAsync(c =>
            {
                c.Request.Method = method;
                c.Request.Path = path;
                c.Connection.RemoteIpAddress = IPAddress.Parse(from);
                c.Features.Set(place!);
                headers?.Invoke(c.Request.Headers);
                if (body == null) return;
                var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                c.Request.Body = new MemoryStream(bytes);
                c.Request.ContentLength = bytes.Length;
                c.Request.ContentType = "application/json";
            });
            using var reader = new StreamReader(context.Response.Body);
            return ((HttpStatusCode)context.Response.StatusCode, await reader.ReadToEndAsync());
        }

        /// <summary>A Round 1 read signed by <paramref name="caller"/>, for its time <paramref name="at"/>.</summary>
        private static Action<IHeaderDictionary> Round1ReadBy(V caller, string session, long at) => h =>
        {
            h[FrostReadAuth.CallerHeader] = caller.Address;
            h[FrostReadAuth.TimestampHeader] = at.ToString();
            h[FrostReadAuth.SignatureHeader] = SignedBy(caller, FrostReadAuth.Message(FrostReadAuth.DkgRound1, session, caller.Address, at));
        };

        /// <summary>A read for <paramref name="caller"/> whose signature does not verify.</summary>
        private Action<IHeaderDictionary> UnverifiedRead(string caller, string op, string session) => h =>
        {
            var at = TimeUtil.GetTime();
            h[FrostReadAuth.CallerHeader] = caller;
            h[FrostReadAuth.TimestampHeader] = at.ToString();
            h[FrostReadAuth.SignatureHeader] = SignedBy(Unfunded, FrostReadAuth.Message(op, session, caller, at));
            h["Sec-Fetch-Site"] = "cross-site"; // answered, not banned
        };

        private static void Refused((HttpStatusCode Status, string Body) answer)
        {
            Assert.True(answer.Status == HttpStatusCode.TooManyRequests, $"{answer.Status} {answer.Body}");
            Assert.Contains(FrostSignatureChecks.Busy, answer.Body);
        }

        [Fact]
        public async Task TableFull_ABondedValidatorsConnection_IsCountedByItsAddress()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            using var table = new SmallTable();
            var limits = OneBonded();
            var validator = Signers[2];
            var session = HeldCeremony(4, alsoParticipating: validator.Address);
            var led = HeldCeremony(4, leader: validator);
            var read = $"/frost/dkg/round1/{session.SessionId}";
            var at = TimeUtil.GetTime();
            FullTable();

            // Other addresses have no count here, whatever they send, and leave the validator's as it is.
            for (var i = 0; i < 2 * FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Refused(await SendPlaced(server, limits, $"198.19.{i}.7", "GET", read, UnverifiedRead(validator.Address, FrostReadAuth.DkgRound1, session.SessionId)));
            Refused(await SendPlaced(server, limits, "198.18.7.8", "GET", read, Round1ReadBy(validator, session.SessionId, at)));

            var (status, body) = await SendPlaced(server, limits, BondedIp, "GET", read, Round1ReadBy(validator, session.SessionId, at + 1));
            Assert.True(status == HttpStatusCode.OK, $"{status} {body}");

            // The start route counts it no more than any new source there.
            Task<(HttpStatusCode Status, string Body)> StartBy(V signer)
            {
                var start = NetworkStart(FrostDkgAttestation.NewContractUid(validator.Address), validator);
                start.BodySignature = SignedBy(signer, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                _opened.Add(start.SessionId);
                return SendPlaced(server, limits, BondedIp, "POST", "/frost/dkg/start", h => h["Sec-Fetch-Site"] = "cross-site", JsonConvert.SerializeObject(start));
            }
            for (var i = 0; i <= FrostSignatureChecks.FailuresPerSourceAMinute; i++) Assert.Equal(HttpStatusCode.Forbidden, (await StartBy(Unfunded)).Status);
            Assert.Equal(0, FrostSignatureChecks.FailedForTests("own:" + BondedIp));

            // Its count is the one it has with room in the table.
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute - 1; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await SendPlaced(server, limits, BondedIp, "GET", read, UnverifiedRead(validator.Address, FrostReadAuth.DkgRound1, session.SessionId))).Status);
            string Abort(DKGSession ended) => JsonConvert.SerializeObject(new FrostDKGAbortRequest
            {
                SessionId = ended.SessionId, LeaderAddress = validator.Address, Timestamp = at,
                LeaderSignature = SignedBy(validator, FrostDKGAbortRequest.Message(ended.SessionId, validator.Address, at)),
            });
            var (aborted, abortBody) = await SendPlaced(server, limits, BondedIp, "POST", "/frost/dkg/abort", body: Abort(led));
            Assert.True(aborted == HttpStatusCode.OK && abortBody.Contains("\"Aborted\":true"), $"{aborted} {abortBody}");
            Assert.Equal(HttpStatusCode.Forbidden, (await SendPlaced(server, limits, BondedIp, "GET", read, UnverifiedRead(validator.Address, FrostReadAuth.DkgRound1, session.SessionId))).Status);
            Refused(await SendPlaced(server, limits, BondedIp, "GET", read, Round1ReadBy(validator, session.SessionId, at + 2)));
            var (started, startBody) = await StartBy(validator); // also with that count used
            Assert.True(started == HttpStatusCode.OK, $"{started} {startBody}");
        }

        [Fact]
        public async Task TableFull_ValidatorsAtOneAddress_ShareItsCount()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            using var table = new SmallTable();
            var limits = OneBonded();
            var session = HeldCeremony(6, alsoParticipating: Signers[2].Address);
            session.ParticipantAddresses[1] = Signers[3].Address;
            var at = TimeUtil.GetTime();
            FullTable();

            var answers = await Task.WhenAll(Enumerable.Range(0, FrostConnectionLimits.PerValidator).Select(i =>
                SendPlaced(server, limits, BondedIp, "GET", $"/frost/dkg/round1/{session.SessionId}", Round1ReadBy(Signers[2 + i % 2], session.SessionId, at + i))));
            Assert.All(answers, a => Assert.True(a.Status == HttpStatusCode.OK, $"{a.Status} {a.Body}"));
        }

        /// <summary>
        /// A web wallet's coordinator, in the ceremony's record from its start on: its first post, its reads, and a new count a
        /// minute later. Other addresses, also one the start came from, and a bonded validator's connection are counted apart.
        /// </summary>
        [Theory]
        [InlineData("203.0.113.50", "203.0.113.51")]
        [InlineData("2001:db8:5:7::50", "2001:db8:5:7::51")]
        public async Task TableFull_ACoordinatorsAddress_IsCountedInTheCeremonysRecord(string coordinatorIp, string neighbour)
        {
            const string relay = "192.0.2.30";
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            using var table = new SmallTable();
            var limits = OneBonded();
            var (start, coordinator) = WebWalletStart();
            var (id, at) = (start.SessionId, TimeUtil.GetTime());
            var result = $"/frost/dkg/result/{id}";
            var unverified = UnverifiedRead(coordinator.Address, FrostReadAuth.DkgResult, id);

            FullTable();
            await SendStart(server, relay, start); // the same start from another address
            await SendStart(server, coordinatorIp, start);
            async Task OthersCountedApart()
            {
                for (var i = 0; i < 2 * FrostSignatureChecks.ChecksThroughPerSessionAMinute; i++)
                    Refused(await SendFrom(server, i == 0 ? neighbour : $"198.19.{i}.1", "GET", result, unverified));
                foreach (var from in new[] { relay, BondedIp })
                {
                    var ofItsOwn = 0;
                    while ((await SendPlaced(server, limits, from, "GET", result, unverified)).Status == HttpStatusCode.Forbidden) ofItsOwn++;
                    Assert.True(ofItsOwn <= FrostSignatureChecks.FailuresPerSourceAMinute, $"{ofItsOwn} checked for {from}");
                }
            }

            await OthersCountedApart();
            const string body = "{}";
            var (posted, postBody) = await SendFrom(server, coordinatorIp, "POST", $"/frost/dkg/round2/{id}",
                h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = coordinator.Sign(FrostDkgLeaderAuth.ContentMessage("ROUND2", id, body)), body);
            Assert.True(posted != HttpStatusCode.TooManyRequests && posted != HttpStatusCode.Forbidden, $"{posted} {postBody}");
            for (var i = 0; i < 3; i++)
            {
                var (status, answer) = await SendFrom(server, coordinatorIp, "GET", result, FreshResultReadBy(coordinator.Address, coordinator.Sign, id, at + i));
                Assert.True(status == HttpStatusCode.Accepted, $"read {i}: {status} {answer}");
            }

            checks.Now += 60_000;
            FullTable();
            await OthersCountedApart();
            var (later, laterBody) = await SendFrom(server, coordinatorIp, "GET", result, FreshResultReadBy(coordinator.Address, coordinator.Sign, id, at + 10));
            Assert.True(later == HttpStatusCode.Accepted, $"a minute later: {later} {laterBody}");

            // Its count is the one it has with room in the table, and a new one a minute later.
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, coordinatorIp, "GET", result, unverified)).Status);
            Refused(await SendFrom(server, coordinatorIp, "GET", result, FreshResultReadBy(coordinator.Address, coordinator.Sign, id, at + 11)));
            checks.Now += 60_000;
            FullTable();
            Assert.Equal(HttpStatusCode.Accepted, (await SendFrom(server, coordinatorIp, "GET", result, FreshResultReadBy(coordinator.Address, coordinator.Sign, id, at + 12))).Status);
        }

        /// <summary>
        /// The coordinator's address has one of the ceremony's eight places, whichever addresses of one network (an IPv6 /64 or /48,
        /// an IPv4 /24) the same start came from before it and after it, also beside a neighbour in its own /24.
        /// </summary>
        [Theory]
        [InlineData("2001:db8:1:1::{0}", 8, null)]
        [InlineData("2001:db8:1:{0}::1", 8, null)]
        [InlineData("192.0.2.{0}", 8, null)]
        [InlineData("192.0.2.{0}", 6, "203.0.113.51")]
        public async Task TableFull_ACoordinatorsAddress_HasItsPlace_BesideManyOfOneNetwork(string network, int addresses, string? neighbour)
        {
            const string coordinatorIp = "203.0.113.50";
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            using var table = new SmallTable();
            var (start, coordinator) = WebWalletStart();
            FullTable();
            for (var i = 1; i <= addresses; i++) await SendStart(server, string.Format(network, i), start);
            if (neighbour != null) await SendStart(server, neighbour, start);
            await SendStart(server, coordinatorIp, start);
            for (var i = 1; i <= 8; i++) await SendStart(server, $"198.51.77.{i}", start);

            var (status, body) = await SendFrom(server, coordinatorIp, "GET", $"/frost/dkg/result/{start.SessionId}",
                FreshResultReadBy(coordinator.Address, coordinator.Sign, start.SessionId, TimeUtil.GetTime()));
            Assert.True(status == HttpStatusCode.Accepted, $"{status} {body}");
        }

        /// <summary>Eight networks with a place each keep them: an address of a ninth has none.</summary>
        [Fact]
        public async Task EightNetworksWithAPlaceEach_KeepThem()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (start, _) = WebWalletStart();
            for (var i = 1; i <= 9; i++) await SendStart(server, $"198.51.{i}.1", start);
            var session = FrostSessionStorage.DKGSessions[start.SessionId];
            for (var i = 1; i <= 9; i++) Assert.Equal(i <= 8, FrostSignatureChecks.IsKeyEndpointForTests(session, $"198.51.{i}.1"));
        }

        [Fact]
        public async Task TableFull_ALeadersAddress_IsCountedInEachSessionsRecord()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            using var table = new SmallTable();
            var (first, second) = ((await StartedCeremony(server)).SessionId, (await StartedCeremony(server)).SessionId);
            var at = TimeUtil.GetTime();
            checks.Now += 60_000;
            FullTable();

            for (var i = 0; i < 5; i++)
            {
                Refused(await SendFrom(server, $"198.19.{i}.1", "GET", $"/frost/dkg/result/{first}", UnverifiedRead(Leader.Address, FrostReadAuth.DkgResult, first)));
                var (status, body) = await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{first}", FreshResultReadBy(Leader.Address, m => SignedBy(Leader, m), first, at + i));
                Assert.True(status == HttpStatusCode.Accepted, $"poll {i}: {status} {body}");
            }
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{first}", UnverifiedRead(Leader.Address, FrostReadAuth.DkgResult, first))).Status);
            Refused(await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{first}", FreshResultReadBy(Leader.Address, m => SignedBy(Leader, m), first, at + 5)));
            Assert.Equal(HttpStatusCode.Accepted, (await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{second}", FreshResultReadBy(Leader.Address, m => SignedBy(Leader, m), second, at + 6))).Status);
        }

        /// <summary>A watched vault's signing session: its leader's Round 2 and abort, from the address it was started from.</summary>
        [Fact]
        public async Task TableFull_ASigningLeadersAddress_IsCountedInTheSessionsRecord()
        {
            const string leaderIp = "198.51.100.9";
            using var server = await ParticipantServer();
            using var checks = new CountedChecks();
            using var table = new SmallTable();
            var t = TimeUtil.GetTime();
            SigningSession Held()
            {
                var id = "watched-" + Guid.NewGuid().ToString("N");
                return FrostSessionStorage.SigningSessions[id] = new SigningSession
                {
                    SessionId = id, LeaderAddress = Leader.Address, SignerAddresses = Signers.Select(v => v.Address).ToList(), RequiredThreshold = 51,
                    StartTimestamp = t, LeaderStartTimestamp = t, LeaderStartSignature = SignedBy(Leader, $"{id}.{Leader.Address}.{t}"),
                    LeaderRemoteIp = leaderIp, StartContentSignature = "signed-in-full",
                };
            }
            var (signing, ending) = (Held(), Held());
            const string set = "{}";
            Task<(HttpStatusCode Status, string Body)> Round2(string from, V signer) => SendFrom(server, from, "POST", $"/frost/sign/round2/{signing.SessionId}", h =>
            {
                h["X-Frost-Leader"] = Leader.Address;
                h["X-Frost-Timestamp"] = t.ToString();
                h["X-Frost-Signature"] = signing.LeaderStartSignature;
                h[FrostDkgLeaderAuth.SigningContentHeader] = SignedBy(signer, FrostDkgLeaderAuth.SigningRound2Message(signing.SessionId, set));
            }, set);
            Task<(HttpStatusCode Status, string Body)> Abort(string from, V signer) => SendFrom(server, from, "POST", "/frost/sign/abort", body: JsonConvert.SerializeObject(new FrostSigningAbortRequest
            {
                SessionId = ending.SessionId, LeaderAddress = Leader.Address, Timestamp = t, LeaderSignature = ending.LeaderStartSignature!,
                ContentSignature = SignedBy(signer, FrostDkgLeaderAuth.SigningAbortMessage(ending.SessionId)),
            }));
            try
            {
                FullTable();
                for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute + 1; i++)
                {
                    Refused(await Round2($"198.19.{i}.1", Unfunded));
                    Refused(await Abort($"198.19.{i}.2", Unfunded));
                }
                Assert.True(FrostSessionStorage.SigningSessions.ContainsKey(ending.SessionId));

                var (round2, round2Body) = await Round2(leaderIp, Leader);
                Assert.True(round2 != HttpStatusCode.TooManyRequests && round2 != HttpStatusCode.Forbidden, $"{round2} {round2Body}");
                var (aborted, abortBody) = await Abort(leaderIp, Leader);
                Assert.True(aborted == HttpStatusCode.OK, $"{aborted} {abortBody}");
                Assert.False(FrostSessionStorage.SigningSessions.ContainsKey(ending.SessionId));
            }
            finally
            {
                FrostSessionStorage.SigningSessions.TryRemove(signing.SessionId, out _);
                FrostSessionStorage.SigningSessions.TryRemove(ending.SessionId, out _);
            }
        }

        /// <summary>The table at the size a node runs with: what it holds when full, and that ended minutes leave it.</summary>
        [Fact]
        public async Task TableFull_AtTheSizeANodeRunsWith_HoldsTheValidatorsConnectionsBesides()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var limits = OneBonded();
            var validator = Signers[2];
            var session = HeldCeremony(4, alsoParticipating: validator.Address);
            var at = TimeUtil.GetTime();
            FullTable();
            Assert.Equal(FrostSignatureChecks.MaxSources, FrostSignatureChecks.SourcesForTests());

            Assert.Equal(HttpStatusCode.OK, (await SendPlaced(server, limits, BondedIp, "GET", $"/frost/dkg/round1/{session.SessionId}", Round1ReadBy(validator, session.SessionId, at))).Status);
            Assert.Equal(HttpStatusCode.Accepted, (await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{session.SessionId}", FreshResultReadBy(Leader.Address, m => SignedBy(Leader, m), session.SessionId, at))).Status);
            Assert.Equal(FrostSignatureChecks.MaxSources + 1, FrostSignatureChecks.SourcesForTests());

            checks.Now += 60_000;
            Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, "198.19.1.1", "GET", $"/frost/dkg/result/{session.SessionId}", UnverifiedRead(Leader.Address, FrostReadAuth.DkgResult, session.SessionId))).Status);
            Assert.Equal(1, FrostSignatureChecks.SourcesForTests());
        }

        /// <summary>A minute begun in a session's record is counted there to its end, also once the table has room; the next one in the table.</summary>
        [Fact]
        public async Task TableWithRoomAgain_ALeadersMinuteInTheSessionsRecord_IsCountedThereToItsEnd()
        {
            const int before = 20;
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            using var table = new SmallTable();
            var id = (await StartedCeremony(server)).SessionId;
            var at = TimeUtil.GetTime();
            checks.Now += 60_000;
            FullTable();
            Task<(HttpStatusCode Status, string Body)> Unverified(string from = StartedFrom) =>
                SendFrom(server, from, "GET", $"/frost/dkg/round1/{id}", UnverifiedRead(Leader.Address, FrostReadAuth.DkgRound1, id));
            Task<(HttpStatusCode Status, string Body)> Verified(long signedAt) => SendFrom(server, StartedFrom, "GET", $"/frost/dkg/round1/{id}", Round1ReadBy(Leader, id, signedAt));

            checks.Now += 30_000;
            for (var i = 0; i < before; i++) Assert.Equal(HttpStatusCode.Forbidden, (await Unverified()).Status);

            // The table's minute ends and a new source finds room; the record's has thirty seconds left.
            checks.Now += 30_000;
            Assert.Equal(HttpStatusCode.Forbidden, (await Unverified("198.19.1.1")).Status);
            Assert.Equal(1, FrostSignatureChecks.SourcesForTests());
            for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, (await Verified(at + i)).Status); // each gives its place back
            for (var i = before; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++) Assert.Equal(HttpStatusCode.Forbidden, (await Unverified()).Status);
            Refused(await Unverified());
            Refused(await Verified(at + 3));
            Assert.Equal(0, FrostSignatureChecks.FailedForTests("own:" + StartedFrom));

            checks.Now += 30_000;
            Assert.Equal(HttpStatusCode.Forbidden, (await Unverified()).Status);
            Assert.Equal(1, FrostSignatureChecks.FailedForTests("own:" + StartedFrom));
        }

        /// <summary>With room in the table, an address that started two ceremonies has one count for both, kept in the table.</summary>
        [Fact]
        public async Task TableWithRoom_CountsALeadersAddressOnceForAllItsSessions()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (first, second) = ((await StartedCeremony(server)).SessionId, (await StartedCeremony(server)).SessionId);
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{first}", UnverifiedRead(Leader.Address, FrostReadAuth.DkgResult, first))).Status);
            Assert.Equal(FrostSignatureChecks.FailuresPerSourceAMinute, FrostSignatureChecks.FailedForTests("own:" + StartedFrom));
            Refused(await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{second}", FreshResultReadBy(Leader.Address, m => SignedBy(Leader, m), second, TimeUtil.GetTime())));
        }
    }
}
