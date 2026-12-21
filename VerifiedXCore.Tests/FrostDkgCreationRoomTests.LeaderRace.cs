using System;
using Newtonsoft.Json;
using System.Threading.Tasks;
using System.Net;
using System.Collections.Generic;
using System.Linq;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A start's per-leader and per-network caps were judged before its session was kept, with no place held for it: starts
    /// of one leader under different session ids at once each passed, and the leader held more places than its cap. Once
    /// kept, a start's places are counted again with it (FrostSessionStorage.SettleLeaderPlaces, one start at a time): of
    /// starts at once, exactly as many as the cap allows keep theirs.
    /// </summary>
    public partial class FrostDkgCreationRoomTests
    {
        [Fact]
        public void StartsOfOneLeaderAtOnce_KeepNoMorePlacesThanItsCap()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            // The leader at its cap less one, then two starts that both passed the check before either was kept.
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER - 1; i++) Place("xRacer", $"10.{i}.0.0/24");
            var first = Place("xRacer", "10.200.0.0/24");
            var second = Place("xRacer", "10.201.0.0/24");

            Assert.True(FrostSessionStorage.SettleLeaderPlaces(first, now) ^ FrostSessionStorage.SettleLeaderPlaces(second, now));
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER,
                FrostSessionStorage.DKGSessions.Values.Count(s => s.LeaderAddress == "xRacer" && FrostSessionStorage.DkgIsUnderWay(s, now)));
            var gaveBack = first.IsAborted ? first : second;
            Assert.True(gaveBack.IsAborted);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(gaveBack.SessionId));
            Assert.Null(gaveBack.Round1SecretPackage);
        }

        [Fact]
        public void StartsFromOneNetworkAtOnce_KeepNoMorePlacesThanItsCap()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE - 1; i++) Place("xLeader" + i, "10.9.0.0/24");
            var first = Place("xNewA", "10.9.0.0/24");
            var second = Place("xNewB", "10.9.0.0/24");

            Assert.True(FrostSessionStorage.SettleLeaderPlaces(first, now) ^ FrostSessionStorage.SettleLeaderPlaces(second, now));
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE,
                FrostSessionStorage.DKGSessions.Values.Count(s => s.SourceIp == "10.9.0.0/24" && FrostSessionStorage.DkgIsUnderWay(s, now)));
        }

        [Fact]
        public void ReKeyStartsOfOneLeaderAtOnce_KeepNoMoreThanTwoPlaces()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            DKGSession Rekey(string vault)
            {
                var s = Place("xSeat", "10.7.0.0/24");
                s.RekeyOf = vault;
                return s;
            }
            Rekey("vaultA");
            var first = Rekey("vaultB");
            var second = Rekey("vaultC");

            Assert.True(FrostSessionStorage.SettleLeaderPlaces(first, now) ^ FrostSessionStorage.SettleLeaderPlaces(second, now));
            Assert.Equal(FrostSessionStorage.MAX_REKEY_DKG_SESSIONS_PER_LEADER,
                FrostSessionStorage.DKGSessions.Values.Count(s => s.LeaderAddress == "xSeat" && FrostSessionStorage.DkgIsUnderWay(s, now)));
        }

        /// <summary>A session an unsigned start of <paramref name="leader"/> opened, as the start route keeps it.</summary>
        private DKGSession UnsignedCopy(string leader, string source)
        {
            var copy = Place(leader, source);
            copy.LeaderSigned = false;
            copy.StartBodyHash = "copy";
            return copy;
        }

        private static DKGSession SignedFor(DKGSession copy, string source) => new()
        {
            SessionId = copy.SessionId, LeaderAddress = copy.LeaderAddress, SourceIp = source, ParticipantAddresses = copy.ParticipantAddresses,
            StartTimestamp = TimeUtil.GetTime(), LastProgressTimestamp = TimeUtil.GetTime(), LeaderSigned = true, StartBodyHash = "signed",
            Round1SecretPackage = "secret",
        };

        /// <summary>
        /// A leader's signed start that replaces an unsigned copy holding its session id is counted with the leader's signed
        /// places by the replacement itself: a leader at its cap of signed places does not gain one by first holding unsigned
        /// sessions and then sending signed starts for them. The copy keeps the place it had.
        /// </summary>
        [Fact]
        public void ASignedStartReplacingAnUnsignedCopy_IsCountedWithItsLeadersSignedPlaces()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER; i++) Place("xFull", $"10.{i}.0.0/24"); // signed, at its cap
            var copy = UnsignedCopy("xFull", "10.50.0.0/24");

            Assert.False(FrostSessionStorage.ReplaceWithSignedStart(SignedFor(copy, "10.51.0.0/24"), "signed", _ => true, now, out var overLeader));
            Assert.True(overLeader);
            Assert.Same(copy, FrostSessionStorage.DKGSessions[copy.SessionId]);                 // the copy keeps its place
            Assert.False(copy.IsAborted);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER,
                FrostSessionStorage.DKGSessions.Values.Count(s => s.LeaderAddress == "xFull" && s.LeaderSigned && FrostSessionStorage.DkgIsUnderWay(s, now)));
        }

        /// <summary>Within its leader's cap a signed start replaces the copy: it holds the place, and the copy is given up.</summary>
        [Fact]
        public void ASignedStartReplacingAnUnsignedCopy_WithinItsCap_TakesItsPlace()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            var copy = UnsignedCopy("xRoom", "10.60.0.0/24");
            var signed = SignedFor(copy, "10.61.0.0/24");

            Assert.True(FrostSessionStorage.ReplaceWithSignedStart(signed, "signed", _ => true, now, out var overLeader));
            Assert.False(overLeader);
            Assert.Same(signed, FrostSessionStorage.DKGSessions[copy.SessionId]);
            Assert.True(copy.IsAborted);
        }

        /// <summary>
        /// While a replacement settles, no other start settles against the place the copy gave up: a start from the copy's
        /// network arriving then is judged after the replacement is refused and the copy put back, and so finds the network
        /// at its cap. Before, it took the copy's place meanwhile, and the copy was put back beside it, one over.
        /// </summary>
        [Fact]
        public async Task AStartArrivingWhileAReplacementIsRefused_IsJudgedWithTheCopyPutBack()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            const string network = "10.70.0.0/24";
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE - 1; i++) Place("xNet" + i, network);
            var copy = UnsignedCopy("xCopier", network);                                       // the network at its cap
            DKGSession? newcomer = null;
            Task<bool>? arriving = null;

            var replaced = FrostSessionStorage.ReplaceWithSignedStart(SignedFor(copy, "10.71.0.0/24"), "signed", kept =>
            {
                // The copy is out of the room now. Another start from its network is kept and settles its places.
                newcomer = Place("xNewcomer", network);
                arriving = Task.Run(() => FrostSessionStorage.SettleLeaderPlaces(newcomer, now));
                System.Threading.Thread.Sleep(300);
                Assert.False(arriving.IsCompleted);                                              // it waits for this replacement
                return false;                                                                    // refused: the copy goes back
            }, now, out _);

            Assert.False(replaced);
            Assert.False(await arriving!);                                                       // the network is at its cap again
            Assert.True(newcomer!.IsAborted);
            Assert.Same(copy, FrostSessionStorage.DKGSessions[copy.SessionId]);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE,
                FrostSessionStorage.DKGSessions.Values.Count(s => s.SourceIp == network && FrostSessionStorage.DkgIsUnderWay(s, now)));
        }

        /// <summary>
        /// Starts at once that each found one place left, taking no other's: the room is counted again as each is kept, and
        /// a start that finds it over its places gives its own back, so the room never ends over its size.
        /// </summary>
        [Fact]
        public void StartsAtOnceForTheLastPlace_LeaveTheRoomAtItsSize()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS - 1; i++) Place("xFill" + (i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER), $"10.{i / 8}.1.0/24");
            var first = Place("xLastA", "10.200.0.0/24");                                        // both saw one place left
            var second = Place("xLastB", "10.201.0.0/24");

            Assert.True(FrostSessionStorage.SettleDkgPlace(null, first, now, out _) ^ FrostSessionStorage.SettleDkgPlace(null, second, now, out _));
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS,
                FrostSessionStorage.DKGSessions.Values.Count(s => FrostSessionStorage.DkgIsUnderWay(s, now) && string.IsNullOrEmpty(s.RekeyOf)));
        }

        /// <summary>
        /// The same start signed in full, arriving after an unsigned copy of it opened the session, makes the session its
        /// leader's only while the leader holds fewer signed places than its cap. A delegated one's places are its coordinator
        /// key's: made the coordinator's, it does not count against the leader's own.
        /// </summary>
        [Fact]
        public void TheSameStartSignedInFull_MakesTheSessionItsLeaders_OnlyWithinItsCap()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER - 1; i++) Place("xNear", $"10.{i}.0.0/24");
            var a = Place("xNear", "10.60.0.0/24"); a.LeaderSigned = false;
            var b = Place("xNear", "10.61.0.0/24"); b.LeaderSigned = false;
            var c = Place("xNear", "10.62.0.0/24"); c.LeaderSigned = false;

            Assert.True(FrostSessionStorage.MakeLeaderSigned(a, "xNear", now));               // the last signed place
            Assert.True(a.LeaderSigned);
            Assert.Equal("xNear", a.ContentSigner);
            Assert.False(FrostSessionStorage.MakeLeaderSigned(b, "xNear", now));              // over the cap: left as it was
            Assert.False(b.LeaderSigned);
            Assert.True(FrostSessionStorage.MakeLeaderSigned(c, "xCoordinator", now));        // the coordinator key's own places
            Assert.Equal("xCoordinator", c.ContentSigner);
        }

        /// <summary>A start of this leader's under an untagged id: signed over its whole content, or by its session and time only.</summary>
        private FrostDKGStartRequest WebStart(V leader, string sessionId, string uid, bool signedInFull)
        {
            var timestamp = TimeUtil.GetTime();
            var start = new FrostDKGStartRequest
            {
                SessionId = sessionId, SmartContractUID = uid, LeaderAddress = leader.Address, Timestamp = timestamp,
                LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{sessionId}.{leader.Address}.{timestamp}", leader.Key, leader.Pub),
                ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51,
            };
            if (signedInFull)
                start.BodySignature = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)), leader.Key, leader.Pub);
            return start;
        }

        private int SignedPlacesOf(string leader) =>
            FrostSessionStorage.DKGSessions.Values.Count(s => s.LeaderAddress == leader && s.LeaderSigned && FrostSessionStorage.DkgIsUnderWay(s, TimeUtil.GetTime()));

        /// <summary>Through /frost/dkg/start: signed starts of one leader at once keep no more places than its cap.</summary>
        [Fact]
        public async Task SignedStartsOfOneLeaderAtOnce_ThroughTheStartRoute_KeepNoMorePlacesThanItsCap()
        {
            var client = await Participant();
            FrostSessionStorage.DKGSessions.Clear();
            var leader = NewKey();
            Holds(leader.Address, 1M);
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER - 1; i++) Place(leader.Address, $"10.{i}.2.0/24");

            var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Post(client, StartBy(leader))));

            Assert.Single(answers, a => a.Status == HttpStatusCode.OK);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER, SignedPlacesOf(leader.Address));
        }

        /// <summary>
        /// Through /frost/dkg/start: a leader at its cap of signed places opens a session with an unsigned start, then sends a
        /// signed start with other content under its id. The signed one is refused for the leader's places, and the unsigned
        /// session keeps its place. Below the cap it replaces it.
        /// </summary>
        [Fact]
        public async Task ASignedReplacement_ThroughTheStartRoute_IsRefusedAtItsLeadersCap_AndTheCopyKeepsItsPlace()
        {
            var client = await Participant();
            FrostSessionStorage.DKGSessions.Clear();
            var leader = NewKey();
            Holds(leader.Address, 1M);
            var sessionId = Guid.NewGuid().ToString();
            var (status, body) = await Post(client, WebStart(leader, sessionId, "vault-" + Guid.NewGuid().ToString("N"), signedInFull: false));
            Assert.True(status == HttpStatusCode.OK, body);
            var copy = FrostSessionStorage.DKGSessions[sessionId];
            var filled = Enumerable.Range(0, FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER).Select(i => Place(leader.Address, $"10.{i}.3.0/24")).ToList();

            (status, body) = await Post(client, WebStart(leader, sessionId, "vault-" + Guid.NewGuid().ToString("N"), signedInFull: true));
            Assert.Equal(HttpStatusCode.TooManyRequests, status);
            Assert.Contains("Too many open DKG sessions for this leader", body);
            Assert.Same(copy, FrostSessionStorage.DKGSessions[sessionId]);
            Assert.False(copy.IsAborted);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER, SignedPlacesOf(leader.Address));

            FrostSessionStorage.AbortDkg(filled[0]);                                              // a place of its own comes free
            (status, body) = await Post(client, WebStart(leader, sessionId, "vault-" + Guid.NewGuid().ToString("N"), signedInFull: true));
            Assert.True(status == HttpStatusCode.OK, body);
            Assert.True(copy.IsAborted);
            Assert.True(FrostSessionStorage.DKGSessions[sessionId].LeaderSigned);
        }

        /// <summary>
        /// Through /frost/dkg/start: the same start signed in full, after an unsigned copy of it opened the session, makes the
        /// session the leader's only within its cap.
        /// </summary>
        [Fact]
        public async Task TheSameStartSignedInFull_ThroughTheStartRoute_IsRefusedAtItsLeadersCap()
        {
            var client = await Participant();
            FrostSessionStorage.DKGSessions.Clear();
            var leader = NewKey();
            Holds(leader.Address, 1M);
            var signed = WebStart(leader, Guid.NewGuid().ToString(), "vault-" + Guid.NewGuid().ToString("N"), signedInFull: true);
            var copy = JsonConvert.DeserializeObject<FrostDKGStartRequest>(JsonConvert.SerializeObject(signed))!;
            copy.BodySignature = null;                                                             // the same content, unsigned
            var (status, body) = await Post(client, copy);
            Assert.True(status == HttpStatusCode.OK, body);
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER; i++) Place(leader.Address, $"10.{i}.4.0/24");

            (status, body) = await Post(client, signed);
            Assert.Equal(HttpStatusCode.TooManyRequests, status);
            Assert.False(FrostSessionStorage.DKGSessions[signed.SessionId].LeaderSigned);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER, SignedPlacesOf(leader.Address));
        }
    }
}
