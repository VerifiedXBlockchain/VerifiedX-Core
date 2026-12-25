using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A start's leader signature covers "{sessionId}.{leader}.{timestamp}", the form a signing start's and a key ceremony
    /// abort's signatures also take. A holder asked to sign by a leader could put that signature on a key ceremony start
    /// under the session id it signed, naming the leader and the UID of the vault the leader was creating: each participant
    /// opened that session and, since a leader's new start replaces its earlier ones, deleted the leader's real ceremony.
    /// The leader's next round then found no session and dropped those participants as failed.
    ///
    /// A start without the leader's signature over the whole start now never replaces, or runs beside, a ceremony its
    /// leader signed in full; it does not take the leader's places for signed starts; and no start runs under a session id
    /// this node holds as a signing session or that reads as an abort's.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class FrostDkgStartSignatureReuseTests : BtcAttestTestBase
    {
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly string _priorValidator = Globals.ValidatorAddress;
        private readonly List<string> _opened = new();

        private readonly Func<TimeSpan, Task> _priorWaitBetweenAttempts = VerifiedXCore.Bitcoin.Services.FrostMPCService.WaitBetweenAttempts;

        public FrostDkgStartSignatureReuseTests() : base(realMainnetRules: false)
        {
            FrostSessionStorage.ForgetDkgStarts();
            VerifiedXCore.Bitcoin.Services.FrostMPCService.WaitBetweenAttempts = _ => Task.CompletedTask;
        }

        public override void Dispose()
        {
            foreach (var id in _opened) FrostSessionStorage.DKGSessions.TryRemove(id, out _);
            FrostSessionStorage.ForgetDkgStarts();
            VerifiedXCore.Bitcoin.Services.FrostMPCService.WaitBetweenAttempts = _priorWaitBetweenAttempts;
            Globals.IsChainSynced = _priorSynced;
            Globals.ValidatorAddress = _priorValidator;
            VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
            base.Dispose();
        }

        private V Leader => Signers[0];
        private V Holder => Signers[2];

        /// <summary>This node is Signers[1], a participant of every ceremony here, at the tip.</summary>
        private async Task<HttpClient> Participant()
        {
            await Start();
            Globals.IsChainSynced = true;
            Globals.ValidatorAddress = Signers[1].Address;
            VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache(); // the registry this fixture's blocks hold
            var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            return server.CreateClient();
        }

        private static string SignedBy(V signer, string message) => VerifiedXCore.Services.SignatureService.CreateSignature(message, signer.Key, signer.Pub);

        /// <summary>A start as the leader's own node sends it: a tagged id and the leader's signature over the whole start.</summary>
        private FrostDKGStartRequest LeadersStart(string uid, V? leader = null)
        {
            leader ??= Leader;
            var timestamp = TimeUtil.GetTime();
            var sessionId = FrostDkgLeaderAuth.NewSessionId(leader.Address);
            var start = new FrostDKGStartRequest
            {
                SessionId = sessionId, SmartContractUID = uid, LeaderAddress = leader.Address, Timestamp = timestamp,
                LeaderSignature = SignedBy(leader, $"{sessionId}.{leader.Address}.{timestamp}"),
                ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51,
            };
            start.BodySignature = SignedBy(leader, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
            return start;
        }

        /// <summary>
        /// A start with only "{sessionId}.{leader}.{timestamp}" signed: a web wallet's creation, an older coordinator's, or
        /// a signing start's signature carried over by someone else.
        /// </summary>
        private FrostDKGStartRequest UnsignedStart(string sessionId, string uid, V leader, string? leaderSignature = null, long? timestamp = null)
        {
            var t = timestamp ?? TimeUtil.GetTime();
            return new FrostDKGStartRequest
            {
                SessionId = sessionId, SmartContractUID = uid, LeaderAddress = leader.Address, Timestamp = t,
                LeaderSignature = leaderSignature ?? SignedBy(leader, $"{sessionId}.{leader.Address}.{t}"),
                ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51,
            };
        }

        private async Task<(HttpStatusCode Status, string Body)> Post(HttpClient client, FrostDKGStartRequest start)
        {
            var response = await client.PostAsync("/frost/dkg/start", new StringContent(JsonConvert.SerializeObject(start), Encoding.UTF8, "application/json"));
            if (response.IsSuccessStatusCode) _opened.Add(start.SessionId);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task ASigningStartsSignature_PutOnAKeyCeremonyStart_LeavesTheLeadersCeremonyInPlace()
        {
            var client = await Participant();
            var uid = "vault-" + Guid.NewGuid().ToString("N");

            // The leader creates a vault: its start reaches this participant first.
            var real = LeadersStart(uid);
            var (realStatus, realBody) = await Post(client, real);
            Assert.True(realStatus == HttpStatusCode.OK, realBody);
            Assert.True(FrostSessionStorage.DKGSessions[real.SessionId].LeaderSigned);

            // Minutes earlier the same leader led a signing ceremony under a GUID and signed "{G}.{leader}.{t}" for it; a
            // holder it asked to sign has that signature and learned the vault's UID from the creation's start.
            var signingSessionId = Guid.NewGuid().ToString();
            var t = TimeUtil.GetTime() - 60;
            var signingStartSignature = SignedBy(Leader, $"{signingSessionId}.{Leader.Address}.{t}");
            var forged = UnsignedStart(signingSessionId, uid, Leader, signingStartSignature, t);

            var (status, body) = await Post(client, forged);

            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.Contains("signed in full", body);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(signingSessionId));
            Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(real.SessionId));      // the leader's ceremony goes on
            Assert.False(FrostSessionStorage.DKGSessions[real.SessionId].IsAborted);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ALeadersAbortSignature_IsNoCeremonysStart(bool finished)
        {
            var client = await Participant();
            var uid = "vault-" + Guid.NewGuid().ToString("N");
            var real = LeadersStart(uid);
            Assert.Equal(HttpStatusCode.OK, (await Post(client, real)).Status);

            // The leader's abort of an earlier attempt S is signed over "ABORT.{S}.{leader}.{t}": the leader message of a
            // start under the session id "ABORT.{S}". Its word that the creation has its key ends with a validator's address: no start's does.
            var (prefix, why) = finished ? ("FINISHED.", "leader signature") : ("ABORT.", "reserved");
            var earlier = FrostDkgLeaderAuth.NewSessionId(Leader.Address);
            var t = TimeUtil.GetTime();
            var abortSignature = SignedBy(Leader, FrostDKGAbortRequest.Message(earlier, Leader.Address, t, finished ? Globals.ValidatorAddress : null));
            var forged = UnsignedStart(prefix + earlier, uid, Leader, abortSignature, t);

            var (status, body) = await Post(client, forged);

            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Contains(why, body);
            Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(real.SessionId));

            // Nor a signing session's, whose start carries the same leader message.
            var signing = new FrostSigningStartRequest { SessionId = prefix + earlier, SmartContractUID = uid, LeaderAddress = Leader.Address, Timestamp = t, LeaderSignature = abortSignature, SignerAddresses = new List<string> { Leader.Address }, RequiredThreshold = 51 };
            using var request = new HttpRequestMessage(HttpMethod.Post, "/frost/sign/start") { Content = new StringContent(JsonConvert.SerializeObject(signing), Encoding.UTF8, "application/json") };
            var answer = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
            Assert.Contains(why, await answer.Content.ReadAsStringAsync());
            if (finished) return;

            // Whose headers are refused before a large body is read.
            FrostSigningPreAuth.Add(request, signing);
            var large = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            large.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.9");
            large.Request.Path = "/frost/sign/start";
            foreach (var header in request.Headers) large.Request.Headers[header.Key] = header.Value.Single();
            Assert.Contains("not a signing session's", FrostSigningPreAuth.Check(large, "203.0.113.0").Refusal);
        }

        [Fact]
        public async Task AnUnsignedStart_UnderASessionIdHeldHereForSigning_OpensNothing()
        {
            var client = await Participant();
            var signingSessionId = Guid.NewGuid().ToString();
            Assert.True(FrostSessionStorage.SigningSessions.TryAdd(signingSessionId, new SigningSession
            {
                SessionId = signingSessionId, LeaderAddress = Leader.Address, StartTimestamp = TimeUtil.GetTime(),
            }));
            try
            {
                var (status, body) = await Post(client, UnsignedStart(signingSessionId, "vault-" + Guid.NewGuid().ToString("N"), Leader));

                Assert.Equal(HttpStatusCode.Conflict, status);
                Assert.Contains("signing session", body);
                Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(signingSessionId));
            }
            finally { FrostSessionStorage.SigningSessions.TryRemove(signingSessionId, out _); }
        }

        [Fact]
        public async Task AnUnsignedCreation_StillOpens_AndAnUnsignedRetryReplacesOnlyItsLeadersUnsignedAttempt()
        {
            var client = await Participant();
            var uid = "vault-" + Guid.NewGuid().ToString("N");

            // A web wallet's creation (or an older coordinator's) is still taken.
            var first = UnsignedStart(Guid.NewGuid().ToString(), uid, Signers[3]);
            var (firstStatus, firstBody) = await Post(client, first);
            Assert.True(firstStatus == HttpStatusCode.OK, firstBody);

            // An older coordinator retries under the same UID with a fresh session id: its stale attempt is replaced.
            var retry = UnsignedStart(Guid.NewGuid().ToString(), uid, Signers[3]);
            var (retryStatus, retryBody) = await Post(client, retry);
            Assert.True(retryStatus == HttpStatusCode.OK, retryBody);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(first.SessionId));
            Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(retry.SessionId));
        }

        [Fact]
        public async Task TheLeadersSignedStart_StillReplacesItsOwnEarlierAttempts()
        {
            var client = await Participant();
            var uid = "vault-" + Guid.NewGuid().ToString("N");
            var unsigned = UnsignedStart(Guid.NewGuid().ToString(), uid, Leader);
            Assert.Equal(HttpStatusCode.OK, (await Post(client, unsigned)).Status);

            var signed = LeadersStart(uid);
            var (status, body) = await Post(client, signed);

            Assert.True(status == HttpStatusCode.OK, body);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(unsigned.SessionId));
            Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(signed.SessionId));
        }

        /// <summary>
        /// An unsigned start already past the route's checks when the leader's signed start lands (the native Round 1 call
        /// runs in between) still replaces only unsigned sessions.
        /// </summary>
        [Fact]
        public void AnUnsignedStartsReplacement_PassesOverASessionItsLeaderSigned()
        {
            var now = TimeUtil.GetTime();
            var uid = "vault-" + Guid.NewGuid().ToString("N");
            var signed = new DKGSession { SessionId = FrostDkgLeaderAuth.NewSessionId("xLeader"), SmartContractUID = uid, LeaderAddress = "xLeader", StartTimestamp = now, LastProgressTimestamp = now, LeaderSigned = true };
            var unsigned = new DKGSession { SessionId = Guid.NewGuid().ToString(), SmartContractUID = uid, LeaderAddress = "xLeader", StartTimestamp = now, LastProgressTimestamp = now };
            foreach (var s in new[] { signed, unsigned }) { Assert.True(FrostSessionStorage.DKGSessions.TryAdd(s.SessionId, s)); _opened.Add(s.SessionId); }

            Assert.True(FrostSessionStorage.HasLeaderSignedDkgForContract(uid, "xLeader", "incoming"));
            Assert.Equal(1, FrostSessionStorage.SupersedeOwnDkgSessions(uid, "xLeader", "incoming", bySignedStart: false));
            Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(signed.SessionId));
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(unsigned.SessionId));
            // The leader's own signed start replaces it.
            Assert.Equal(1, FrostSessionStorage.SupersedeOwnDkgSessions(uid, "xLeader", "incoming", bySignedStart: true));
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(signed.SessionId));
        }

        /// <summary>
        /// The check and the keeping are not one step: the leader's signed start and a carried unsigned start for the same
        /// UID, sent together, could both pass it. Whichever is kept second sees the other, so only the signed one stays.
        /// </summary>
        [Fact]
        public async Task TheLeadersStart_AndACarriedStartSentTogether_LeaveOnlyTheLeaders()
        {
            var client = await Participant();
            for (var round = 0; round < FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER - 1; round++) // one leader, one place a round
            {
                var uid = "vault-" + Guid.NewGuid().ToString("N");
                var real = LeadersStart(uid);
                var carriedId = Guid.NewGuid().ToString();
                var carried = UnsignedStart(carriedId, uid, Leader);

                var answers = await Task.WhenAll(Post(client, real), Post(client, carried));

                Assert.True(answers[0].Status == HttpStatusCode.OK, answers[0].Body);
                Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(real.SessionId));
                Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(carriedId), $"round {round}: the carried start was kept beside the leader's ({answers[1].Status})");
            }
        }

        [Fact]
        public void ASessionKeptAfterTheCheck_LooksAgain_AndOnlyTheSignedOneStays()
        {
            var now = TimeUtil.GetTime();
            var uid = "vault-" + Guid.NewGuid().ToString("N");
            var signed = new DKGSession { SessionId = FrostDkgLeaderAuth.NewSessionId("xLeader"), SmartContractUID = uid, LeaderAddress = "xLeader", StartTimestamp = now, LastProgressTimestamp = now, LeaderSigned = true };
            var carried = new DKGSession { SessionId = Guid.NewGuid().ToString(), SmartContractUID = uid, LeaderAddress = "xLeader", StartTimestamp = now, LastProgressTimestamp = now };
            foreach (var s in new[] { signed, carried }) { Assert.True(FrostSessionStorage.DKGSessions.TryAdd(s.SessionId, s)); _opened.Add(s.SessionId); }

            // The carried one, kept second, removes itself.
            Assert.False(FrostSessionStorage.KeepsItsPlaceAfterStart(carried));
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(carried.SessionId));
            Assert.True(carried.IsAborted);

            // The signed one, kept second, removes the carried one.
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(carried.SessionId, carried));
            Assert.True(FrostSessionStorage.KeepsItsPlaceAfterStart(signed));
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(carried.SessionId));
            Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(signed.SessionId));

            // An unsigned start with no signed ceremony beside it stays.
            var alone = new DKGSession { SessionId = Guid.NewGuid().ToString(), SmartContractUID = "vault-" + Guid.NewGuid().ToString("N"), LeaderAddress = "xLeader", StartTimestamp = now, LastProgressTimestamp = now };
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(alone.SessionId, alone)); _opened.Add(alone.SessionId);
            Assert.True(FrostSessionStorage.KeepsItsPlaceAfterStart(alone));
        }

        [Fact]
        public void StartsWithoutTheLeadersFullSignature_DoNotTakeThePlacesItsSignedStartsNeed()
        {
            var now = TimeUtil.GetTime();
            var sessions = Enumerable.Range(0, FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER).Select(i => new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = "vault-" + i, LeaderAddress = "xLeader",
                StartTimestamp = now, LastProgressTimestamp = now, LeaderSigned = false,
            }).ToList();

            // Copies carried by others fill the leader's places for unsigned starts...
            Assert.Contains("Too many open DKG sessions for this leader",
                FrostSessionStorage.DkgStartRefusal(sessions, now, Guid.NewGuid().ToString(), now, "xLeader", "198.51.100.0/24", leaderSigned: false));
            // ...but not the ones the leader's own signed starts use.
            Assert.Null(FrostSessionStorage.DkgStartRefusal(sessions, now, Guid.NewGuid().ToString(), now, "xLeader", "198.51.100.0/24", leaderSigned: true));
        }
    }
}
