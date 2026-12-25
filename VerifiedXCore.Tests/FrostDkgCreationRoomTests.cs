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
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator joins at most 200 vault creations' key ceremonies at once. Anyone holding one creation's fee may lead
    /// one, so fresh keys from a few dozen networks took every place and renewed them every two minutes: an honest
    /// creation's start was answered "no room", its coordinator left that validator out, and a creation that needs nine
    /// in ten validators (or every member of an S3C pool) failed for as long as the starts kept coming.
    ///
    /// When every place is taken, a start whose leader holds more on chain for each place than another leader takes that
    /// leader's place; one that holds no more is refused as before. Driven through /frost/dkg/start on a participant.
    /// </summary>
    [Collection("DbContextSequential")]
    public partial class FrostDkgCreationRoomTests : BtcAttestTestBase
    {
        private readonly bool _priorSynced = Globals.IsChainSynced;
        private readonly string _priorValidator = Globals.ValidatorAddress;
        private readonly List<string> _opened = new();
        private readonly decimal _priorFeeFloor = FrostSessionStorage.DkgPriorityFeePerPlace;
        private readonly Func<TimeSpan, Task> _priorWaitBetweenAttempts = VerifiedXCore.Bitcoin.Services.FrostMPCService.WaitBetweenAttempts;

        public FrostDkgCreationRoomTests() : base(realMainnetRules: false)
        {
            FrostSessionStorage.ForgetDkgStarts();
            FrostSessionStorage.ForgetLeaderBalances();
            // The ranking above the priority fee's floor, as it was before the floor: the floor's own tests set it (PriorityFee).
            FrostSessionStorage.DkgPriorityFeePerPlace = 0M;
            VerifiedXCore.Bitcoin.Services.FrostMPCService.WaitBetweenAttempts = _ => Task.CompletedTask;
        }

        public override void Dispose()
        {
            foreach (var id in _opened) FrostSessionStorage.DKGSessions.TryRemove(id, out _);
            FrostSessionStorage.ForgetDkgStarts();
            FrostSessionStorage.ForgetLeaderBalances();
            FrostSessionStorage.DkgPriorityFeePerPlace = _priorFeeFloor;
            VerifiedXCore.Bitcoin.Services.FrostMPCService.WaitBetweenAttempts = _priorWaitBetweenAttempts;
            Globals.IsChainSynced = _priorSynced;
            Globals.ValidatorAddress = _priorValidator;
            VerifiedXCore.Bitcoin.Services.VBTCValidatorRegistry.InvalidateCache();
            base.Dispose();
        }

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

        private static void Holds(string address, decimal balance)
        {
            var accounts = StateData.GetAccountStateTrei();
            var known = accounts.FindOne(a => a.Key == address);
            if (known == null) accounts.InsertSafe(new AccountStateTrei { Key = address, Balance = balance, Nonce = 0 });
            else { known.Balance = balance; accounts.UpdateSafe(known); }
            FrostSessionStorage.ForgetLeaderBalances();
        }

        /// <summary>A creation under way here, led by <paramref name="leader"/> from <paramref name="source"/>.</summary>
        private DKGSession Place(string leader, string source)
        {
            var now = TimeUtil.GetTime();
            var session = new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = "sc-" + Guid.NewGuid().ToString("N"), LeaderAddress = leader, SourceIp = source,
                ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51, StartTimestamp = now, LastProgressTimestamp = now,
                LeaderSigned = true, Round1SecretPackage = "secret-of-" + leader,
            };
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            _opened.Add(session.SessionId);
            return session;
        }

        /// <summary>A vault creation's start as its owner's node sends it, signed in full, naming every validator.</summary>
        private FrostDKGStartRequest StartBy(V leader)
        {
            var timestamp = TimeUtil.GetTime();
            var sessionId = FrostDkgLeaderAuth.NewSessionId(leader.Address);
            var start = new FrostDKGStartRequest
            {
                SessionId = sessionId, SmartContractUID = "vault-" + Guid.NewGuid().ToString("N"), LeaderAddress = leader.Address, Timestamp = timestamp,
                LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature($"{sessionId}.{leader.Address}.{timestamp}", leader.Key, leader.Pub),
                ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51,
            };
            start.BodySignature = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)), leader.Key, leader.Pub);
            return start;
        }

        private async Task<(HttpStatusCode Status, string Body)> Post(HttpClient client, FrostDKGStartRequest start)
        {
            var response = await client.PostAsync("/frost/dkg/start", new StringContent(JsonConvert.SerializeObject(start), Encoding.UTF8, "application/json"));
            if (response.IsSuccessStatusCode) _opened.Add(start.SessionId);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        private static int UnderWay() =>
            FrostSessionStorage.DKGSessions.Values.Count(s => FrostSessionStorage.DkgIsUnderWay(s, TimeUtil.GetTime()) && string.IsNullOrEmpty(s.RekeyOf));

        [Fact]
        public async Task AFullRoom_GivesAPlaceToALeaderHoldingMore_AndRefusesOneHoldingNoMore()
        {
            var client = await Participant();
            FrostSessionStorage.DKGSessions.Clear();

            // Every place taken by 29 fresh keys, seven places each (four for the last), from as many networks, each key
            // holding a little more than one creation's fee.
            var fillers = new List<DKGSession>();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS; i++)
            {
                var leader = "xFill" + (i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER);
                if (i % FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER == 0) Holds(leader, 0.04M);
                fillers.Add(Place(leader, $"10.0.{i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER}.0/24"));
            }
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, UnderWay());

            // An owner holding one creation's fee holds less for its place than they do for each of theirs: refused, as before.
            var poor = NewKey();
            Holds(poor.Address, FrostSessionStorage.MinDkgLeaderBalance);
            var (status, body) = await Post(client, StartBy(poor));
            Assert.Equal(HttpStatusCode.TooManyRequests, status);
            Assert.Contains("Maximum concurrent DKG sessions", body);
            Assert.All(fillers, f => Assert.False(f.IsAborted));

            // A start signed only over "{sessionId}.{leader}.{timestamp}" (a form a leader's signing start also takes) takes
            // nobody's place, whatever its leader holds: its sender may not hold that leader's key.
            var rich = NewKey();
            Holds(rich.Address, 1_000M);
            var borrowed = StartBy(rich);
            borrowed.BodySignature = null;
            (status, body) = await Post(client, borrowed);
            Assert.Equal(HttpStatusCode.TooManyRequests, status);
            Assert.Contains("Maximum concurrent DKG sessions", body);
            Assert.All(fillers, f => Assert.False(f.IsAborted));
            Assert.All(fillers, f => Assert.NotNull(f.Round1SecretPackage));

            // An owner holding more takes the place of a leader holding least for each place, and the room stays full.
            var owner = NewKey();
            Holds(owner.Address, 1M);
            (status, body) = await Post(client, StartBy(owner));
            Assert.True(status == HttpStatusCode.OK, body);
            var displaced = Assert.Single(fillers, f => f.IsAborted);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER, fillers.Count(f => f.LeaderAddress == displaced.LeaderAddress));
            Assert.Null(displaced.Round1SecretPackage);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, UnderWay());

            // Funds moved off a key after its starts count where they are now: its places go first, to anyone holding a fee.
            Holds("xFill28", 0M);
            (status, body) = await Post(client, StartBy(poor));
            Assert.True(status == HttpStatusCode.OK, body);
            Assert.True(Assert.Single(fillers, f => f.IsAborted && f != displaced).LeaderAddress == "xFill28");

            // The owner's other six places are each taken from the leader holding least then (the owner holding one fee
            // first); its eighth start is refused for its own limit and takes nobody's place.
            for (var i = 0; i < 6; i++) Assert.Equal(HttpStatusCode.OK, (await Post(client, StartBy(owner))).Status);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, UnderWay());
            var given = FrostSessionStorage.DKGSessions.Values.Count(s => s.IsAborted);
            (status, body) = await Post(client, StartBy(owner));
            Assert.Equal(HttpStatusCode.TooManyRequests, status);
            Assert.Contains("for this leader", body);
            Assert.Equal(given, FrostSessionStorage.DKGSessions.Values.Count(s => s.IsAborted));
        }

        /// <summary>
        /// Two starts that chose the same place: the second finds it given up already and takes the one ranked lowest now;
        /// when none ranks below it, it gives its own place back. The room never ends over its places.
        /// </summary>
        [Fact]
        public void TwoStartsThatChoseOnePlace_DoNotLeaveTheRoomOver()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS; i++)
            {
                var leader = "xFill" + (i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER);
                if (i % FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER == 0) Holds(leader, 0.04M);
                Place(leader, $"10.0.{i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER}.0/24");
            }
            var one = NewKey(); var two = NewKey();
            Holds(one.Address, 1M); Holds(two.Address, 1M);
            var chosenByOne = FrostSessionStorage.DkgPlaceToTake(FrostSessionStorage.DKGSessions.Values, now, one.Address)!;
            var chosenByTwo = FrostSessionStorage.DkgPlaceToTake(FrostSessionStorage.DKGSessions.Values, now, two.Address)!;
            Assert.Same(chosenByOne, chosenByTwo);
            var keptOne = Place(one.Address, "10.1.0.0/24");
            var keptTwo = Place(two.Address, "10.2.0.0/24");

            Assert.True(FrostSessionStorage.SettleDkgPlace(chosenByOne, keptOne, now, out var gaveUpForOne));
            Assert.Same(chosenByOne, gaveUpForOne);
            Assert.True(FrostSessionStorage.SettleDkgPlace(chosenByTwo, keptTwo, now, out var gaveUpForTwo));
            Assert.NotNull(gaveUpForTwo);
            Assert.NotSame(chosenByOne, gaveUpForTwo);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, UnderWay());

            // A third that chose a place given up meanwhile, with nobody left ranked below it, gives its own back.
            var poor = NewKey();
            Holds(poor.Address, 0.005M);
            var keptPoor = Place(poor.Address, "10.3.0.0/24");
            Assert.False(FrostSessionStorage.SettleDkgPlace(chosenByOne, keptPoor, now, out var gaveUpForPoor));
            Assert.Null(gaveUpForPoor);
            Assert.True(keptPoor.IsAborted);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(keptPoor.SessionId));
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, UnderWay());
        }

        [Fact]
        public void TheRanking_IsByWhatEachLeaderHoldsForEachPlace_AndNeverItsOwn()
        {
            var now = TimeUtil.GetTime();
            var sessions = new List<DKGSession>();
            DKGSession Open(string leader, int stage = 0, long ago = 0, string? rekeyOf = null)
            {
                var s = new DKGSession { SessionId = Guid.NewGuid().ToString(), LeaderAddress = leader, StartTimestamp = now - ago, LastProgressTimestamp = now - ago, RekeyOf = rekeyOf, Stage = stage };
                sessions.Add(s);
                return s;
            }
            var balances = new Dictionary<string, decimal> { ["xA"] = 3M, ["xB"] = 2M, ["xC"] = 10M, ["xNew"] = 1.5M };
            decimal Of(string a) => balances.TryGetValue(a, out var b) ? b : 0M;

            Open("xA"); Open("xA"); Open("xA");             // 1 each
            var bOld = Open("xB", ago: 30); var bNew = Open("xB", ago: 5); // 1 each
            var bAhead = Open("xB", stage: 1, ago: 60);     // xB: 2/3 each
            Open("xC");                                      // 10
            Open("xR", rekeyOf: "vault1");                   // a re-key: not in this room

            // xNew holds 1.5 for one place: above xB's 2/3; xB's ceremony that has gone fewest steps, the newest, goes.
            Assert.Same(bNew, FrostSessionStorage.DkgPlaceToTake(sessions, now, "xNew", Of));
            // Holding no more than the lowest: nothing.
            balances["xNew"] = 2M / 3M;
            Assert.Null(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xNew", Of));
            // A leader's own places are never taken by its own start, and its places count against it: xB with 2 for 4.
            balances["xB"] = 2M;
            Assert.NotEqual("xB", FrostSessionStorage.DkgPlaceToTake(sessions, now, "xB", a => a == "xB" ? 100M : Of(a))?.LeaderAddress);
            Assert.Null(FrostSessionStorage.DkgPlaceToTake(sessions, now, "xB", Of));   // 2/4 = 0.5, under xA's 1
            Assert.Null(FrostSessionStorage.DkgPlaceToTake(sessions, now, null, Of));
            _ = bOld; _ = bAhead;
        }

        /// <summary>
        /// A leader's signed start that would replace an idle unsigned copy of its session, in a full room whose chosen place
        /// another start took first, is refused: the copy keeps its place as it was, secrets and all.
        /// </summary>
        [Fact]
        public void ASignedReplacementRefusedForRoom_LeavesTheHeldSessionInPlace()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            var fillers = new List<DKGSession>();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS; i++)
            {
                var leader = "xFill" + (i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER);
                if (i % FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER == 0) Holds(leader, 0.04M);
                fillers.Add(Place(leader, $"10.0.{i / FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER}.0/24"));
            }
            var poor = NewKey();
            Holds(poor.Address, 0.005M);
            var idleSince = now - FrostSessionStorage.DKG_UNPROGRESSED_SECONDS - 10;
            var held = new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = "sc-held", LeaderAddress = poor.Address, SourceIp = "10.4.0.0/24",
                ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51, StartTimestamp = idleSince, LastProgressTimestamp = idleSince,
                StartBodyHash = "unsigned", Round1SecretPackage = "held-secret",
            };
            Assert.False(FrostSessionStorage.DkgIsUnderWay(held, now));
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(held.SessionId, held));
            _opened.Add(held.SessionId);

            // The place the start chose is given up by another start, which takes a place of its own: the room is full again.
            var chosen = fillers[0];
            Assert.True(FrostSessionStorage.AbortDkg(chosen));
            Place("xAnotherStart", "10.5.0.0/24");
            Holds("xAnotherStart", 1M);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, UnderWay());

            var kept = new DKGSession
            {
                SessionId = held.SessionId, SmartContractUID = "sc-held", LeaderAddress = poor.Address, SourceIp = "10.4.0.0/24",
                ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51, StartTimestamp = now, LastProgressTimestamp = now,
                LeaderSigned = true, StartBodyHash = "signed", Round1SecretPackage = "kept-secret",
            };
            var replaced = FrostSessionStorage.ReplaceWithSignedStart(kept, "signed", k => FrostSessionStorage.SettleDkgPlace(chosen, k, now, out _));

            Assert.False(replaced);
            Assert.True(kept.IsAborted);
            Assert.Same(held, FrostSessionStorage.DKGSessions[held.SessionId]);
            Assert.False(held.IsAborted);
            Assert.Equal("held-secret", held.Round1SecretPackage);
            Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, UnderWay());
        }

        /// <summary>
        /// With room for it, the signed start takes the held copy's place and the copy is given up; a second signed
        /// replacement of the same id then finds the signed session, which nothing replaces, and leaves it.
        /// </summary>
        [Fact]
        public void ASignedReplacement_WithRoom_TakesThePlace_AndASecondOneLeavesIt()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            DKGSession Session(string hash, bool signed, string secret) => new()
            {
                SessionId = "replace-" + hash, SmartContractUID = "sc-replace", LeaderAddress = "xOwner", SourceIp = "10.6.0.0/24",
                ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51, StartTimestamp = now, LastProgressTimestamp = now,
                LeaderSigned = signed, StartBodyHash = hash, Round1SecretPackage = secret,
            };
            var held = Session("unsigned", false, "held-secret");
            held.SessionId = "replace-one";
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(held.SessionId, held));
            _opened.Add(held.SessionId);
            var first = Session("signed-1", true, "first-secret"); first.SessionId = held.SessionId;
            var second = Session("signed-2", true, "second-secret"); second.SessionId = held.SessionId;

            Assert.True(FrostSessionStorage.ReplaceWithSignedStart(first, "signed-1", k => FrostSessionStorage.SettleDkgPlace(null, k, now, out _)));
            Assert.Same(first, FrostSessionStorage.DKGSessions[held.SessionId]);
            Assert.True(held.IsAborted);

            Assert.Null(FrostSessionStorage.ReplaceWithSignedStart(second, "signed-2", k => FrostSessionStorage.SettleDkgPlace(null, k, now, out _)));
            Assert.Same(first, FrostSessionStorage.DKGSessions[held.SessionId]);
            Assert.False(first.IsAborted);
        }

        /// <summary>
        /// A held copy that is taking a share batch (its gate held) is not replaced: whatever the batch does to it (a report,
        /// a finished key) is never given up with it. Once the batch is through, a copy that has done nothing still is.
        /// </summary>
        [Fact]
        public void ASignedReplacement_LeavesAHeldCopyTakingAShareBatch()
        {
            FrostSessionStorage.DKGSessions.Clear();
            var now = TimeUtil.GetTime();
            var held = new DKGSession
            {
                SessionId = "replace-busy", SmartContractUID = "sc-busy", LeaderAddress = "xOwner", SourceIp = "10.7.0.0/24",
                ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51, StartTimestamp = now, LastProgressTimestamp = now,
                StartBodyHash = "unsigned", Round1SecretPackage = "held-secret",
            };
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(held.SessionId, held));
            _opened.Add(held.SessionId);
            DKGSession Signed() => new()
            {
                SessionId = held.SessionId, SmartContractUID = "sc-busy", LeaderAddress = "xOwner", SourceIp = "10.7.0.0/24",
                ParticipantAddresses = held.ParticipantAddresses, RequiredThreshold = 51, StartTimestamp = now, LastProgressTimestamp = now,
                LeaderSigned = true, StartBodyHash = "signed", Round1SecretPackage = "kept-secret",
            };

            Assert.True(held.Gate.Wait(0)); // a share batch is being taken in it
            try
            {
                Assert.Null(FrostSessionStorage.ReplaceWithSignedStart(Signed(), "signed", k => FrostSessionStorage.SettleDkgPlace(null, k, now, out _)));
                Assert.Same(held, FrostSessionStorage.DKGSessions[held.SessionId]);
                Assert.False(held.IsAborted);
            }
            finally { held.Gate.Release(); }

            // Nor for a start that its coordinator gave up while it was worked on.
            using (FrostSessionStorage.WorkOnDkgStart(held.SessionId, "xOwner", "xCoordinator"))
                Assert.Same(held, FrostSessionStorage.GiveUpDkgStartAskedForFee(held.SessionId, "xOwner", "xCoordinator"));
            Assert.Null(FrostSessionStorage.ReplaceWithSignedStart(Signed(), "signed", k => FrostSessionStorage.SettleDkgPlace(null, k, now, out _)));
            Assert.Same(held, FrostSessionStorage.DKGSessions[held.SessionId]);
            Assert.False(held.IsAborted);
            FrostSessionStorage.ForgetDkgStarts();

            Assert.True(FrostSessionStorage.ReplaceWithSignedStart(Signed(), "signed", k => FrostSessionStorage.SettleDkgPlace(null, k, now, out _)));
            Assert.True(held.IsAborted);
            Assert.Equal(1, held.Gate.CurrentCount);
        }
    }
}
