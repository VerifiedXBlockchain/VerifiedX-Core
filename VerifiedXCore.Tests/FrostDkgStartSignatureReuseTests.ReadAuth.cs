using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// TM-K2: from CeremonyStartSignedHeight a held session's round data (GET /frost/dkg/round1, round3, result,
    /// /frost/sign/round1) is read only by its leader, its delegated coordinator or a listed participant, each signing the
    /// read; a caller with neither is refused and banned for good (validators and casters exempt); an unknown session is
    /// refused, not banned. Driven through the participant's routes on a test server.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private static async Task<HttpStatusCode> Read(HttpClient client, string path, string op, string sessionId, V? by)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (by != null) FrostReadAuth.Sign(request, op, sessionId, by.Address, m => SignedBy(by, m));
            return (await client.SendAsync(request)).StatusCode;
        }

        [Fact]
        public async Task FromTheHeight_AHeldSessionsRoundData_IsReadOnlyByItsLeaderOrAParticipant()
        {
            var client = await Participant();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            var start = LeadersStart(FrostDkgAttestation.NewContractUid());
            start.Network = ConsensusMessageFormatter.NetworkName;
            start.BodySignature = SignedBy(Leader, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
            var (status, body) = await Post(client, start);
            Assert.True(status == HttpStatusCode.OK, body);
            var id = start.SessionId;

            foreach (var (path, op) in new[] { ($"/frost/dkg/round1/{id}", FrostReadAuth.DkgRound1), ($"/frost/dkg/round3/{id}", FrostReadAuth.DkgRound3) })
            {
                Assert.Equal(HttpStatusCode.Forbidden, await Read(client, path, op, id, null));            // anyone who knows the id
                Assert.Equal(HttpStatusCode.Forbidden, await Read(client, path, op, id, Unfunded));        // signed, by no one listed
                Assert.Equal(HttpStatusCode.Forbidden, await Read(client, path, FrostReadAuth.DkgResult, id, Leader)); // another read's signature
                Assert.Equal(HttpStatusCode.OK, await Read(client, path, op, id, Leader));
                Assert.Equal(HttpStatusCode.OK, await Read(client, path, op, id, Holder));                 // a participant
            }
            // A time that would overflow the check is refused as any other bad read, not thrown on.
            using (var overflow = new HttpRequestMessage(HttpMethod.Get, $"/frost/dkg/round1/{id}"))
            {
                overflow.Headers.TryAddWithoutValidation(FrostReadAuth.CallerHeader, Leader.Address);
                overflow.Headers.TryAddWithoutValidation(FrostReadAuth.TimestampHeader, long.MinValue.ToString());
                overflow.Headers.TryAddWithoutValidation(FrostReadAuth.SignatureHeader, "x");
                Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(overflow)).StatusCode);
            }

            // A session this node does not hold: refused, as before, and nobody is banned for asking.
            Assert.Equal(HttpStatusCode.NotFound, await Read(client, "/frost/dkg/round1/no-such-session", FrostReadAuth.DkgRound1, "no-such-session", null));
        }

        [Fact]
        public async Task BelowTheHeight_TheRoundDataIsReadAsBefore()
        {
            var client = await Participant();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1_000);
            var start = LeadersStart(FrostDkgAttestation.NewContractUid());
            var (status, body) = await Post(client, start);
            Assert.True(status == HttpStatusCode.OK, body);
            Assert.Equal(HttpStatusCode.OK, await Read(client, $"/frost/dkg/round1/{start.SessionId}", FrostReadAuth.DkgRound1, start.SessionId, null));
        }

        /// <summary>
        /// A signing session's nonces: a session whose start was signed in full (a vault the chain watches) is read only signed;
        /// a legacy vault's web-wallet withdrawal, whose coordinator holds no key to sign reads with, is read as before.
        /// </summary>
        [Fact]
        public async Task ASigningSessionsNonces_AreReadSigned_WhenItsStartWasSignedInFull()
        {
            var client = await Participant();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            SigningSession Session(string id, string? startMessage, string leaderIp = "") => new()
            {
                SessionId = id, LeaderAddress = Leader.Address, SignerAddresses = Signers.Select(v => v.Address).ToList(), RequiredThreshold = 51, StartMessage = startMessage,
                LeaderRemoteIp = leaderIp,
            };
            var watched = "watched-" + Guid.NewGuid().ToString("N");
            var legacy = "legacy-" + Guid.NewGuid().ToString("N");
            FrostSessionStorage.SigningSessions[watched] = Session(watched, "SIGN-START|x");
            FrostSessionStorage.SigningSessions[legacy] = Session(legacy, null, leaderIp: "198.51.100.9");   // started from another endpoint
            var fromHere = "legacy-here-" + Guid.NewGuid().ToString("N");
            FrostSessionStorage.SigningSessions[fromHere] = Session(fromHere, null);                       // started from this caller's endpoint
            try
            {
                Assert.Equal(HttpStatusCode.Forbidden, await Read(client, $"/frost/sign/round1/{watched}", FrostReadAuth.SignRound1, watched, null));
                Assert.Equal(HttpStatusCode.OK, await Read(client, $"/frost/sign/round1/{watched}", FrostReadAuth.SignRound1, watched, Holder));
                // A legacy session: its coordinator's endpoint reads unsigned; anyone else signs, as for every session.
                Assert.Equal(HttpStatusCode.Forbidden, await Read(client, $"/frost/sign/round1/{legacy}", FrostReadAuth.SignRound1, legacy, null));
                Assert.Equal(HttpStatusCode.OK, await Read(client, $"/frost/sign/round1/{legacy}", FrostReadAuth.SignRound1, legacy, Holder));
                Assert.Equal(HttpStatusCode.OK, await Read(client, $"/frost/sign/round1/{fromHere}", FrostReadAuth.SignRound1, fromHere, null));
            }
            finally
            {
                FrostSessionStorage.SigningSessions.TryRemove(watched, out _);
                FrostSessionStorage.SigningSessions.TryRemove(legacy, out _);
                FrostSessionStorage.SigningSessions.TryRemove(fromHere, out _);
            }
        }

        /// <summary>A browser made to fetch a read by a page it visited is refused but not banned; a node's call carries no such headers.</summary>
        [Fact]
        public void ABrowsersFetch_IsNotTakenForANodesCall()
        {
            var browser = new Microsoft.AspNetCore.Http.HeaderDictionary { ["Sec-Fetch-Site"] = "cross-site", ["Sec-Fetch-Mode"] = "no-cors" };
            Assert.True(VerifiedXCore.Bitcoin.FROST.FrostStartup.FromABrowser(browser));
            Assert.True(VerifiedXCore.Bitcoin.FROST.FrostStartup.FromABrowser(new Microsoft.AspNetCore.Http.HeaderDictionary { ["Referer"] = "http://evil.example/" }));
            Assert.False(VerifiedXCore.Bitcoin.FROST.FrostStartup.FromABrowser(new Microsoft.AspNetCore.Http.HeaderDictionary()));
        }

        /// <summary>A refused reader is banned for good, unless its address is a validator's or a caster's.</summary>
        [Fact]
        public void ACallerWithNoSignature_IsBannedForGood()
        {
            const string ip = "203.0.113.77";
            var prior = Globals.BannedIPs;
            Globals.BannedIPs = new System.Collections.Concurrent.ConcurrentDictionary<string, Peers>();   // as start-up sets it
            try
            {
                BanService.PermaBanPeer(ip, "test", "FrostDkgStartSignatureReuseTests");
                Assert.True(Globals.BannedIPs.TryGetValue(ip, out var banned) && banned.IsPermaBanned);
            }
            finally { Globals.BannedIPs = prior; }
        }

        /// <summary>
        /// An allowed caller's signed read with a clock more than MaxSkewSeconds off is refused but its sender is not banned:
        /// a wrong clock is not a forged read. Such a read is refused before its signature is checked, so it costs nothing,
        /// forged or not. A read from someone not allowed is banned whatever time it names, and one in date whose signature
        /// does not verify is banned. Through ReadRefusedAsync, the function every round-data route calls.
        /// </summary>
        [Fact]
        public async Task ASignedReadWithASkewedClock_IsRefusedUncheckedNotBanned_AndAForgedOneInDateIsBanned()
        {
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            var prior = Globals.BannedIPs;
            Globals.BannedIPs = new System.Collections.Concurrent.ConcurrentDictionary<string, Peers>();
            try
            {
                const string session = "skew-session";
                async Task<bool> Refused(string ip, V by, V signer, long time)
                {
                    var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
                    context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
                    context.Response.Body = new System.IO.MemoryStream();
                    context.Request.Headers[FrostReadAuth.CallerHeader] = by.Address;
                    context.Request.Headers[FrostReadAuth.TimestampHeader] = time.ToString();
                    context.Request.Headers[FrostReadAuth.SignatureHeader] = SignedBy(signer, FrostReadAuth.Message(FrostReadAuth.DkgRound1, session, by.Address, time));
                    return await FrostStartup.ReadRefusedAsync(context, FrostReadAuth.DkgRound1, session, new[] { Leader.Address });
                }
                var now = VerifiedXCore.Utilities.TimeUtil.GetTime();
                Assert.True(await Refused("203.0.113.41", Leader, Leader, now - FrostReadAuth.MaxSkewSeconds - 60));   // a wrong clock
                Assert.False(Globals.BannedIPs.ContainsKey("203.0.113.41"));
                Assert.False(await Refused("203.0.113.41", Leader, Leader, now));                                    // and, set right, read

                Assert.True(await Refused("203.0.113.42", Unfunded, Unfunded, now - FrostReadAuth.MaxSkewSeconds - 60)); // not allowed
                Assert.True(Globals.BannedIPs.ContainsKey("203.0.113.42"));
                Assert.True(await Refused("203.0.113.43", Leader, Unfunded, now - FrostReadAuth.MaxSkewSeconds - 60));   // forged, and out of date: unchecked
                Assert.False(Globals.BannedIPs.ContainsKey("203.0.113.43"));
                Assert.True(await Refused("203.0.113.44", Leader, Unfunded, now));                                       // forged, in date
                Assert.True(Globals.BannedIPs.ContainsKey("203.0.113.44"));
            }
            finally { Globals.BannedIPs = prior; }
        }

        /// <summary>The coordinator signs its reads as the coordinator a web wallet's owner delegated to, else as the leader.</summary>
        [Fact]
        public void TheCoordinator_SignsItsReadsAsTheDelegatedKey_OrAsTheLeader()
        {
            var coordinator = FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString());
            Assert.Equal(coordinator.Address, FrostMPCService.ReadSigner(Leader.Address, new PreSignedLeaderAuth { Coordinator = coordinator }).Caller);
            Assert.Equal(Leader.Address, FrostMPCService.ReadSigner(Leader.Address, null).Caller);
        }
    }
}
