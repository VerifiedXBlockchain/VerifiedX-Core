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
    /// A start its leader signed in full replaces a session that an unsigned copy opened under the same id. That holds only
    /// for the leader the held session names, and only once the start has passed every check of the route: a start under a
    /// web wallet's session id that names another leader, or one that is refused further on, leaves the held ceremony as
    /// it was. Driven through POST /frost/dkg/start.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostDkgStartHeldSessionTests : BtcAttestTestBase
    {
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly string _priorValidator = Globals.ValidatorAddress;
        private readonly List<string> _opened = new();

        public FrostDkgStartHeldSessionTests() : base(realMainnetRules: false)
        {
            FrostSessionStorage.ForgetDkgStarts();
        }

        public override void Dispose()
        {
            foreach (var id in _opened) FrostSessionStorage.DKGSessions.TryRemove(id, out _);
            FrostSessionStorage.ForgetDkgStarts();
            Globals.IsChainSynced = _priorSynced;
            Globals.ValidatorAddress = _priorValidator;
            VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
            base.Dispose();
        }

        /// <summary>The owner whose web wallet runs the ceremony.</summary>
        private V Owner => Signers[0];

        /// <summary>This node is Signers[1], a participant of every ceremony here, at the tip.</summary>
        private async Task<HttpClient> Participant()
        {
            await Start();
            Globals.IsChainSynced = true;
            Globals.ValidatorAddress = Signers[1].Address;
            VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
            var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            return server.CreateClient();
        }

        private static string SignedBy(V signer, string message) => VerifiedXCore.Services.SignatureService.CreateSignature(message, signer.Key, signer.Pub);

        /// <summary>A web wallet's start: a plain GUID id and only "{sessionId}.{leader}.{timestamp}" signed.</summary>
        private FrostDKGStartRequest WebWalletStart(string uid, V leader)
        {
            var sessionId = Guid.NewGuid().ToString();
            var t = TimeUtil.GetTime();
            return new FrostDKGStartRequest
            {
                SessionId = sessionId, SmartContractUID = uid, LeaderAddress = leader.Address, Timestamp = t,
                LeaderSignature = SignedBy(leader, $"{sessionId}.{leader.Address}.{t}"),
                ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51,
            };
        }

        /// <summary>A start under a given session id that <paramref name="leader"/> signed in full.</summary>
        private FrostDKGStartRequest SignedStart(string sessionId, string uid, V leader, string? leaderSignature = null, List<string>? participants = null, int threshold = 75)
        {
            var t = TimeUtil.GetTime();
            var start = new FrostDKGStartRequest
            {
                SessionId = sessionId, SmartContractUID = uid, LeaderAddress = leader.Address, Timestamp = t,
                LeaderSignature = leaderSignature ?? SignedBy(leader, $"{sessionId}.{leader.Address}.{t}"),
                ParticipantAddresses = participants ?? Signers.Select(s => s.Address).ToList(), RequiredThreshold = threshold,
            };
            start.BodySignature = SignedBy(leader, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
            return start;
        }

        private async Task<(HttpStatusCode Status, string Body)> Post(HttpClient client, FrostDKGStartRequest start)
        {
            var response = await client.PostAsync("/frost/dkg/start", new StringContent(JsonConvert.SerializeObject(start), Encoding.UTF8, "application/json"));
            if (response.IsSuccessStatusCode) lock (_opened) _opened.Add(start.SessionId);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task ARepeatOfAnOpenStart_SharesTheBoundedWaitForTheFirstRecord()
        {
            var client = await Participant();
            var start = WebWalletStart("vault-" + Guid.NewGuid().ToString("N"), Owner);
            var db = VerifiedXCore.Data.DbContext.DB_vBTC;
            var release = NodeShutdownTests.HoldTheLogWriter(db);
            var first = Task.Run(() => Post(client, start));
            Task<(HttpStatusCode Status, string Body)> again;
            bool answered;
            try
            {
                Assert.True(System.Threading.SpinWait.SpinUntil(() => FrostSessionStorage.HeldDkg(start.SessionId) != null &&
                    StoreCheckpointTests.WaitingPages(db) > 0, 3_000));
                again = Task.Run(() => Post(client, start));
                await Task.Delay(300);
                answered = first.IsCompleted || again.IsCompleted;
            }
            finally { release(); }
            Assert.Equal(HttpStatusCode.OK, (await first).Status);
            Assert.Equal(HttpStatusCode.OK, (await again).Status);
            Assert.False(answered);
            Assert.Equal(0, StoreCheckpointTests.WaitingPages(db));
        }

        /// <summary>While the disk does not keep up a new start is not looked at, and the same one is taken once it does. One that is open already is answered as before.</summary>
        [Fact]
        public async Task WhileTheDiskIsFarBehind_NoStartIsWrittenDown_AndTheSameOneIsTakenLater()
        {
            var (client, held, session) = await AWebWalletsCeremonyIsHeld();
            var start = SignedStart(Guid.NewGuid().ToString(), "vault-" + Guid.NewGuid().ToString("N"), Signers[2]);
            var prior = VerifiedXCore.Data.StoreCheckpoint.MostPages;
            try
            {
                VerifiedXCore.Data.StoreCheckpoint.MostPages = 0;    // any log is too long
                var (busy, why) = await Post(client, start);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, busy);
                Assert.Contains(VerifiedXCore.Data.StoreCheckpoint.FarBehind, why);
                Assert.False(FrostSessionStorage.DkgStartWasSeen(start.SessionId));
                Assert.Equal(HttpStatusCode.OK, (await Post(client, held)).Status);
            }
            finally { VerifiedXCore.Data.StoreCheckpoint.MostPages = prior; }
            var (status, body) = await Post(client, start);
            Assert.True(status == HttpStatusCode.OK, body);
            AssertStillHeld(held, session);
        }

        private async Task<(HttpClient Client, FrostDKGStartRequest Held, DKGSession Session)> AWebWalletsCeremonyIsHeld()
        {
            var client = await Participant();
            var held = WebWalletStart("vault-" + Guid.NewGuid().ToString("N"), Owner);
            var (status, body) = await Post(client, held);
            Assert.True(status == HttpStatusCode.OK, body);
            var session = FrostSessionStorage.DKGSessions[held.SessionId];
            Assert.False(session.LeaderSigned);
            return (client, held, session);
        }

        private static void AssertStillHeld(FrostDKGStartRequest held, DKGSession session)
        {
            Assert.True(FrostSessionStorage.DKGSessions.TryGetValue(held.SessionId, out var now));
            Assert.Same(session, now);
            Assert.False(session.IsAborted);
            Assert.False(string.IsNullOrEmpty(session.Round1SecretPackage)); // its secret state is kept
            Assert.Equal(held.LeaderAddress, session.LeaderAddress);
            Assert.True(FrostSessionStorage.DkgStartWasSeen(held.SessionId));
        }

        [Theory]
        [InlineData(false)] // a key nobody has seen before, with a leader signature that verifies for nothing
        [InlineData(true)]  // the same with every signature its own key can give
        public async Task AStartUnderAHeldSessionId_SignedInFullByAnotherLeader_LeavesTheCeremonyInPlace(bool leaderSignatureValid)
        {
            var (client, held, session) = await AWebWalletsCeremonyIsHeld();
            var other = NewKey();
            var start = SignedStart(held.SessionId, held.SmartContractUID, other,
                leaderSignature: leaderSignatureValid ? null : SignedBy(other, "something else"));

            var (status, body) = await Post(client, start);

            Assert.False((int)status < 300, body);
            AssertStillHeld(held, session);
        }

        [Fact]
        public async Task AStartUnderAHeldSessionId_ByAnotherFundedValidator_LeavesTheCeremonyInPlace()
        {
            var (client, held, session) = await AWebWalletsCeremonyIsHeld();

            var (status, body) = await Post(client, SignedStart(held.SessionId, held.SmartContractUID, Signers[2]));

            Assert.False((int)status < 300, body);
            AssertStillHeld(held, session);
        }

        [Fact]
        public async Task TheLeadersOwnSignedStart_RefusedByALaterCheck_LeavesTheHeldSessionInPlace()
        {
            var (client, held, session) = await AWebWalletsCeremonyIsHeld();
            // Signed in full by the session's leader, but this validator is not among its participants.
            var withoutThisNode = Signers.Where(s => s.Address != Globals.ValidatorAddress).Select(s => s.Address).ToList();

            var (status, body) = await Post(client, SignedStart(held.SessionId, held.SmartContractUID, Owner, participants: withoutThisNode));

            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Contains("not in the participant list", body);
            AssertStillHeld(held, session);
        }

        [Fact]
        public async Task TheLeadersOwnSignedStart_WithALeaderSignatureThatDoesNotVerify_LeavesTheHeldSessionInPlace()
        {
            var (client, held, session) = await AWebWalletsCeremonyIsHeld();

            var (status, body) = await Post(client, SignedStart(held.SessionId, held.SmartContractUID, Owner, leaderSignature: SignedBy(Owner, "something else")));

            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Contains("Invalid leader signature", body);
            AssertStillHeld(held, session);
        }

        [Fact]
        public async Task TheLeadersOwnSignedStart_WithOtherContent_StillTakesThePlaceOfTheUnsignedCopy()
        {
            var (client, held, session) = await AWebWalletsCeremonyIsHeld();
            var signed = SignedStart(held.SessionId, held.SmartContractUID, Owner, threshold: 75);

            var (status, body) = await Post(client, signed);

            Assert.True(status == HttpStatusCode.OK, body);
            var now = FrostSessionStorage.DKGSessions[held.SessionId];
            Assert.NotSame(session, now);
            Assert.True(now.LeaderSigned);
            Assert.Equal(75, now.RequiredThreshold);
            Assert.True(session.IsAborted);
        }

        [Fact]
        public void ASignedStart_ReplacesOnlyASessionItsOwnLeaderHolds()
        {
            var held = new DKGSession { SessionId = Guid.NewGuid().ToString(), SmartContractUID = "sc", LeaderAddress = "xOwner", StartBodyHash = "unsigned" };
            Assert.True(FrostSessionStorage.SignedStartReplaces(held, "signed", "xOwner"));
            Assert.False(FrostSessionStorage.SignedStartReplaces(held, "signed", "xOther"));
            Assert.False(FrostSessionStorage.SignedStartReplaces(held, "signed", null));
            Assert.False(FrostSessionStorage.SignedStartReplaces(held, "signed", ""));
            Assert.False(FrostSessionStorage.SignedStartReplaces(new DKGSession { SessionId = "s", StartBodyHash = "unsigned" }, "signed", null)); // a held session naming no leader
        }
    }
}
