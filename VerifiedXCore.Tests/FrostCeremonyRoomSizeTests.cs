using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// How large the rooms key ceremonies hold are, and what a place in one counts for: as much as a ceremony of the library's own
    /// packages holds at any step, so a ceremony given a place never needs more, and as many places as fit the room.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostCeremonyRoomSizeTests : IDisposable
    {
        private const long MB = 1024 * 1024;
        private static readonly string OneMegabyte = new('c', 512 * 1024); // two bytes a character

        public FrostCeremonyRoomSizeTests()
        {
            FrostSessionStorage.DKGSessions.Clear();
            FrostSessionStorage.ForgetDkgStarts();
        }

        public void Dispose()
        {
            FrostSessionStorage.CeremonyValidatorsForTests = null;
            FrostSessionStorage.DKGSessions.Clear();
            FrostSessionStorage.ForgetDkgStarts();
        }

        private static string Hex(int bytes) => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

        /// <summary>A ceremony at each of its steps, its texts as long as the library's packages and this node's sealed shares are.</summary>
        [Theory]
        [InlineData(3, 2)]
        [InlineData(162, 109)] // a creation's usual share of the signers
        [InlineData(162, 162)] // signed by all of them
        [InlineData(350, 235)]
        public void ACeremonyNeverHoldsMoreThanItsPlaceCountsFor(int participants, int signers)
        {
            var addresses = Enumerable.Range(0, participants).Select(i => "x" + i.ToString("D5") + Hex(14)).ToList();
            var ids = FrostStartup.BuildAddressToIdentifierMap(addresses);
            var (package, secret, error) = FrostNative.DKGRound1Generate(1, (ushort)participants, (ushort)signers);
            Assert.Equal(FrostNative.SUCCESS, error);
            var share = JsonConvert.SerializeObject(new { header = new { version = 0, ciphersuite = "FROST-secp256k1-SHA256-TR-v1" }, signing_share = Hex(32) });
            var sealedShare = FrostShareCrypto.Seal(share, new NBitcoin.Key().PubKey.ToHex(), Guid.NewGuid().ToString(), ids[addresses[0]]);
            var session = new DKGSession
            {
                SessionId = FrostDkgLeaderAuth.NewSessionId(addresses[0]), SmartContractUID = FrostDkgAttestation.NewContractUid(addresses[0]), LeaderAddress = addresses[0], ContentSigner = addresses[1],
                ParticipantAddresses = addresses, SourceIp = "198.51.100.0/24", StartRemoteIp = "198.51.100.20", StartBodyHash = Hex(32), RekeyOf = FrostDkgAttestation.NewContractUid(addresses[0]),
                Round1SecretPackage = secret, ParticipantKeys = new(addresses.ToDictionary(a => a, _ => "04" + Hex(64)), StringComparer.Ordinal),
            };
            session.Round1Commitments[addresses[0]] = package;
            var full = FrostSessionStorage.FullCeremonyBytes(participants, signers);
            void Fits(string step, long more) => Assert.True(FrostSessionStorage.DkgHeldBytes(session) + more <= full, $"{step}: {FrostSessionStorage.DkgHeldBytes(session)} held and {more} taken of {full}");

            // Its Round 2 set is read, and room taken for what is kept of it (FrostStartup's Round 2).
            Fits("round 2", (long)participants * package.Length + 256L * participants + 2L * participants * package.Length + 2048L * participants);
            foreach (var a in addresses)
            {
                session.Round1Commitments[a] = new string(package.AsSpan());
                session.SealEphemerals[ids[a]] = Hex(32);
            }
            session.GeneratedSharesJson = new JObject(ids.Values.Select(i => new JProperty(i, sealedShare))).ToString(Formatting.None);
            session.Round2Secret = secret;
            Fits("shares", Math.Max(FrostRequestBodyLimits.SmallBodyBytes, FrostRequestBodyLimits.ShareBatchBytes(participants)));
            foreach (var a in addresses) session.ReceivedSharesJson[a] = new string(share.AsSpan());
            session.FinalKeyPackage = new string('k', 1_000);
            session.FinalPubkeyPackage = new JObject(ids.Values.Select(i => new JProperty(i, "02" + Hex(32)))).ToString(Formatting.None);
            (session.GroupPublicKey, session.TaprootAddress, session.DKGProof) = ("02" + Hex(32), "bc1p" + Hex(29), new string('p', 1_200));
            Fits("finish", 0);

            // What it keeps once finished: eight networks' eight fit beside a room's places.
            session.IsCompleted = true;
            FrostSessionStorage.KeepOnlyTheResult(session, addresses[0]);
            Assert.Equal(FrostDkgBlame.CommitmentHash(package), FrostSessionStorage.CommitmentHashOf(session, addresses[^1]));
            if (participants <= 162) Assert.True(64 * FrostSessionStorage.DkgHeldBytes(session) <= FrostSessionStorage.DkgKeptBytes, $"{FrostSessionStorage.DkgHeldBytes(session)}");
        }

        /// <summary>
        /// The rooms hold their places in full with the part kept for ceremonies without one, and there are places for three networks'
        /// creations and eight leaders' re-keys however many validators there are, up to the planned most.
        /// </summary>
        [Theory]
        [InlineData(3)]
        [InlineData(162)]
        [InlineData(250)]
        [InlineData(350)]
        public void TheRooms_HoldEveryPlaceInFull(int validators)
        {
            FrostSessionStorage.CeremonyValidatorsForTests = () => validators;
            foreach (var rekey in new[] { false, true })
            {
                var places = FrostSessionStorage.DkgPlaces(rekey);
                Assert.True(places >= (rekey ? FrostSessionStorage.RekeyPlacesAtLeast : FrostSessionStorage.CreationPlacesAtLeast), $"{places}");
                var signers = rekey ? FrostDkgAttestation.RekeyThreshold(validators) : validators;
                Assert.True(places * FrostSessionStorage.FullCeremonyBytes(validators, signers) + FrostSessionStorage.DkgKeptBytes <= FrostSessionStorage.DkgRoomBytes(rekey));
                Assert.InRange(FrostSessionStorage.DkgRoomBytes(rekey), FrostSessionStorage.DkgRoomLeastBytes, validators <= 162 ? FrostSessionStorage.DkgRoomLeastBytes : 768 * MB);
            }
            if (validators == 3) Assert.Equal(FrostSessionStorage.MAX_DKG_SESSIONS, FrostSessionStorage.DkgPlaces(rekey: false));
        }

        private static DKGSession Session(string network, long startedSecondsAgo = 0, bool finished = false, string? rekeyOf = null, string? leader = null, int megabytes = 0)
        {
            var now = TimeUtil.GetTime();
            var s = new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = FrostDkgAttestation.NewContractUid(), LeaderAddress = leader ?? "x" + Hex(16), LeaderSigned = true, SourceIp = network,
                ParticipantAddresses = Enumerable.Range(0, 3).Select(i => "xP" + i).ToList(), RequiredThreshold = 67, StartTimestamp = now - startedSecondsAgo, LastProgressTimestamp = now - startedSecondsAgo,
                IsCompleted = finished, RekeyOf = rekeyOf,
            };
            for (var i = 0; i < megabytes; i++) s.Round1Commitments["xHeld" + i] = OneMegabyte;
            return s;
        }

        private static DKGSession Held(DKGSession s)
        {
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(s.SessionId, s));
            return s;
        }

        /// <summary>Keeps a start as the start route does, having found a place free.</summary>
        private static FrostSessionStorage.DkgKeep Keep(DKGSession start) =>
            FrostSessionStorage.KeepDkgStart(start, s => FrostSessionStorage.SettleDkgPlace(null, s, TimeUtil.GetTime(), out _), TimeUtil.GetTime(), out _);

        /// <summary>
        /// A room filled by ceremonies left without progress and finished ones: a start drops those left first, oldest first, then
        /// finished ones, and only as many as it needs. The other room's are never dropped for it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AStart_DropsWhatHoldsNoPlace_LeftOnesFirst_AndNoneOfTheOtherRoom(bool rekey)
        {
            var (mine, theirs) = rekey ? ("a-vault", (string?)null) : ((string?)null, "a-vault");
            var elsewhere = Enumerable.Range(0, 3).Select(i => Held(Session("10.9.9.0/24", 3_000, finished: i == 0, rekeyOf: theirs, megabytes: 100))).ToList();
            var left = Enumerable.Range(0, 3).Select(i => Held(Session($"10.1.{i}.0/24", 3_000 - i, rekeyOf: mine, megabytes: 40))).ToList();
            var finished = Enumerable.Range(0, 4).Select(i => Held(Session("10.2.2.0/24", 3_500 - i, finished: true, rekeyOf: mine, leader: "xFinished", megabytes: 33))).ToList();
            static bool Kept(DKGSession s) => FrostSessionStorage.DKGSessions.ContainsKey(s.SessionId);

            // 252 MB held and a little more: one start fits, and the ones after it need room.
            Assert.Equal(FrostSessionStorage.DkgKeep.Kept, Keep(Session("10.3.0.0/24", rekeyOf: mine)));
            Assert.All(left.Concat(finished), s => Assert.True(Kept(s)));
            Assert.Equal(FrostSessionStorage.DkgKeep.Kept, Keep(Session("10.3.1.0/24", rekeyOf: mine, megabytes: 10)));
            Assert.Equal(new[] { false, true, true }, left.Select(Kept));
            Assert.All(finished, s => Assert.True(Kept(s)));
            Assert.True(left[0].IsAborted);
            // One that needs more than the others left hold: they go, and then the oldest of the finished ones.
            Assert.Equal(FrostSessionStorage.DkgKeep.Kept, Keep(Session("10.3.2.0/24", rekeyOf: mine, megabytes: 120)));
            Assert.Equal(new[] { false, false, false }, left.Select(Kept));
            Assert.Equal(new[] { false, true, true, true }, finished.Select(Kept));
            Assert.All(elsewhere, s => Assert.True(Kept(s)));
        }

        /// <summary>A start whose judging fails on a read holds nothing afterwards: its session id stays free, and its leader's earlier ceremony for the contract goes on.</summary>
        [Fact]
        public void AStartWhoseJudgingFails_HoldsNothing_AndLeavesItsLeadersEarlierOne()
        {
            var earlier = Held(Session("10.1.0.0/24", leader: "xLeader"));
            var start = Session("10.1.0.0/24", leader: "xLeader");
            start.SmartContractUID = earlier.SmartContractUID;
            Assert.Throws<InvalidOperationException>(() => FrostSessionStorage.KeepDkgStart(start, _ => throw new InvalidOperationException("a read failed"), TimeUtil.GetTime(), out _));
            Assert.Equal(new[] { earlier }, FrostSessionStorage.DKGSessions.Values);
            Assert.False(earlier.IsAborted);
            Assert.False(FrostSessionStorage.DkgStartWasSeen(start.SessionId));
            var again = Session("10.1.0.0/24", leader: "xLeader");
            (again.SessionId, again.SmartContractUID) = (start.SessionId, start.SmartContractUID);
            Assert.Equal(FrostSessionStorage.DkgKeep.Kept, Keep(again));
            Assert.Equal(new[] { again }, FrostSessionStorage.DKGSessions.Values);
        }

        /// <summary>The same for a signed start judged in place of a session a copy opened under its id: the held session goes on as it was, and the start can be sent again.</summary>
        [Fact]
        public void AReplacingStartWhoseJudgingFails_LeavesTheHeldSessionAsItWas()
        {
            var held = Session("203.0.113.0/24", leader: "xOwner");
            (held.LeaderSigned, held.StartBodyHash, held.Round1SecretPackage) = (false, "unsigned", "secret");
            Held(held);
            DKGSession Signed()
            {
                var s = Session("10.1.0.0/24", leader: "xOwner");
                (s.SessionId, s.SmartContractUID, s.LeaderSigned, s.StartBodyHash) = (held.SessionId, held.SmartContractUID, true, "signed");
                return s;
            }
            Assert.Throws<InvalidOperationException>(() => FrostSessionStorage.ReplaceWithSignedStart(Signed(), "signed", _ => throw new InvalidOperationException("a read failed")));
            Assert.Equal(new[] { held }, FrostSessionStorage.DKGSessions.Values);
            Assert.False(held.IsAborted);
            Assert.Equal("secret", held.Round1SecretPackage);
            var again = Signed();
            Assert.True(FrostSessionStorage.ReplaceWithSignedStart(again, "signed", _ => true));
            Assert.Equal(new[] { again }, FrostSessionStorage.DKGSessions.Values);
            Assert.True(held.IsAborted);
        }

        /// <summary>With every place held by ceremonies under way, a start finds none: nothing is dropped for it, and its session id stays free.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void WithEveryPlaceHeld_AStartIsRefused_AndNothingIsDropped(bool rekey)
        {
            FrostSessionStorage.CeremonyValidatorsForTests = () => 162;
            var vault = rekey ? "a-vault" : null;
            var working = Enumerable.Range(0, FrostSessionStorage.DkgPlaces(rekey)).Select(i => Held(Session($"10.1.{i / 8}.0/24", rekeyOf: vault))).ToList();
            var start = Session("10.3.0.0/24", rekeyOf: vault);
            Assert.Equal(FrostSessionStorage.DkgKeep.RoomFull, Keep(start));
            Assert.All(working, s => Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(s.SessionId)));
            Assert.False(FrostSessionStorage.DkgStartWasSeen(start.SessionId));
            Assert.True(FrostSessionStorage.AbortDkg(working[0]));
            var again = Session("10.3.0.0/24", rekeyOf: vault);
            again.SessionId = start.SessionId;
            Assert.Equal(FrostSessionStorage.DkgKeep.Kept, Keep(again));
        }

        /// <summary>
        /// The leader's signed start takes the place of a session an unsigned copy opened under its id. With no place left for it, it is
        /// refused, and the session it would have replaced is held as it was.
        /// </summary>
        [Fact]
        public void ARefusedReplacingStart_LeavesTheHeldSessionAsItWas()
        {
            FrostSessionStorage.CeremonyValidatorsForTests = () => 162;
            var held = Session("203.0.113.0/24", startedSecondsAgo: FrostSessionStorage.DKG_UNPROGRESSED_SECONDS + 10, leader: "xOwner");
            (held.LeaderSigned, held.StartBodyHash, held.Round1SecretPackage) = (false, "unsigned", "secret");
            Held(held);
            var working = Enumerable.Range(0, FrostSessionStorage.DkgPlaces(rekey: false)).Select(i => Held(Session($"10.1.{i / 8}.0/24"))).ToList();
            DKGSession Signed()
            {
                var s = Session("203.0.113.0/24", leader: "xOwner");
                (s.SessionId, s.StartBodyHash) = (held.SessionId, "signed");
                return s;
            }
            bool? Replace(DKGSession s) => FrostSessionStorage.ReplaceWithSignedStart(s, "signed", k => FrostSessionStorage.SettleDkgPlace(null, k, TimeUtil.GetTime(), out _));

            Assert.False(Replace(Signed()));
            Assert.Same(held, FrostSessionStorage.DKGSessions[held.SessionId]);
            Assert.False(held.IsAborted);
            Assert.Equal("secret", held.Round1SecretPackage);

            Assert.True(FrostSessionStorage.AbortDkg(working[0]));
            var taken = Signed();
            Assert.True(Replace(taken));
            Assert.Same(taken, FrostSessionStorage.DKGSessions[held.SessionId]);
            Assert.True(held.IsAborted);
        }

        /// <summary>
        /// The re-key place given up when every one is led in its vault's turn: one of the leader that holds most, and only to a start
        /// whose leader then still holds fewer.
        /// </summary>
        [Fact]
        public void WithEveryReKeyLedInTurn_TheLeaderHoldingMostGivesOneUp_ToOneThatHoldsFewer()
        {
            FrostSessionStorage.RekeyTurnHolderForTests = vault => vault.Split('-')[0]; // each vault is named for the leader holding its turn
            try
            {
                var now = TimeUtil.GetTime();
                DKGSession Led(string leader, int n, long ago) => Session("10.1.1.0/24", ago, rekeyOf: $"{leader}-{n}", leader: leader);
                var (older, newer, one) = (Led("xTwo", 1, 30), Led("xTwo", 2, 5), Led("xOne", 1, 1));
                var all = new[] { one, older, newer };
                Assert.Same(newer, FrostSessionStorage.RekeyPlaceToTake(all, now, "xNone"));
                Assert.Null(FrostSessionStorage.RekeyPlaceToTake(all, now, "xOne"));            // it would hold two as well
                Assert.Null(FrostSessionStorage.RekeyPlaceToTake(new[] { one }, now, "xNone")); // one each
                Assert.Null(FrostSessionStorage.RekeyPlaceToTake(all, now));
                var outOfTurn = Session("10.1.1.0/24", 60, rekeyOf: "xElse-1", leader: "xOut");
                Assert.Same(outOfTurn, FrostSessionStorage.RekeyPlaceToTake(all.Append(outOfTurn), now, "xNone"));
            }
            finally { FrostSessionStorage.RekeyTurnHolderForTests = null; }
        }
    }
}
