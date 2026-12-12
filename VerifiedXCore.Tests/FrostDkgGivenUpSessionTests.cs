using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Data;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A key ceremony that was given up holds nothing on a validator from that moment, and a session's size is counted
    /// in full from its start: its participant list and each participant's key, which a session that never went
    /// further holds too. Sessions left without progress are then dropped, oldest first, once the ceremonies of their
    /// network hold its share of memory, and an honest ceremony still fits the room its network is given.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostDkgGivenUpSessionTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string? _priorCustomPath = Globals.CustomPath;
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;
        private readonly List<DKGSession> _sessions = new();

        public FrostDkgGivenUpSessionTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"dkg_given_up_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(_tempRoot);
            Globals.CustomPath = _tempRoot;
            DbContext.Initialize();
            Globals.FrostFFIAvailable = true;
        }

        public void Dispose()
        {
            foreach (var s in _sessions) FrostSessionStorage.DKGSessions.TryRemove(new KeyValuePair<string, DKGSession>(s.SessionId, s));
            Globals.FrostFFIAvailable = _priorLibrary;
            try { DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorCustomPath;
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private static string Address(int i) => "x" + i.ToString("D5") + Guid.NewGuid().ToString("N")[..28];
        private static string PublicKey() => "04" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

        /// <summary>A session as the start route keeps it: the participants, each one's key, this validator's secret and its own commitment.</summary>
        private static DKGSession Started(int participants, long startedSecondsAgo = 0, string source = "10.1.1.0/24", string? leader = null)
        {
            var now = TimeUtil.GetTime();
            var addresses = Enumerable.Range(0, participants).Select(Address).ToList();
            var coefficients = (int)Math.Ceiling(participants * 0.67);
            var session = new DKGSession
            {
                SessionId = Guid.NewGuid().ToString(), SmartContractUID = Guid.NewGuid().ToString("N") + ":" + now, LeaderAddress = leader ?? Address(0),
                ParticipantAddresses = addresses, RequiredThreshold = 67, StartTimestamp = now - startedSecondsAgo, LastProgressTimestamp = now - startedSecondsAgo,
                SourceIp = source, LeaderSigned = true, ContentSigner = Address(1), StartRemoteIp = "10.1.1.7", StartBodyHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                MyParticipantIndex = 1, Round1SecretPackage = new string('5', 64 * coefficients + 200),
                ParticipantKeys = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(addresses.ToDictionary(a => a, _ => PublicKey()), StringComparer.Ordinal),
            };
            session.Round1Commitments.TryAdd(addresses[0], new string('c', 69 * coefficients + 250));
            return session;
        }

        private DKGSession Kept(DKGSession session)
        {
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            _sessions.Add(session);
            return session;
        }

        // ---- a ceremony given up ----

        [Fact]
        public async Task A_ceremony_its_leader_gives_up_is_held_no_longer()
        {
            using var server = new TestServer(new WebHostBuilder().UseStartup<FrostStartup>());
            var client = server.CreateClient();
            var leader = new EllipticCurve.PrivateKey("secp256k1");
            var pub = "04" + Convert.ToHexString(leader.publicKey().toString()).ToLowerInvariant();
            var address = AccountData.GetHumanAddress(pub);
            var session = Kept(Started(162, leader: address));
            var other = Kept(Started(162));
            var now = TimeUtil.GetTime();
            async Task<HttpStatusCode> GiveUp()
            {
                var request = new FrostDKGAbortRequest { SessionId = session.SessionId, LeaderAddress = address, Timestamp = now,
                    LeaderSignature = VerifiedXCore.Services.SignatureService.CreateSignature(FrostDKGAbortRequest.Message(session.SessionId, address, now), leader, pub) };
                return (await client.PostAsync("/frost/dkg/abort", new StringContent(JsonConvert.SerializeObject(request), Encoding.UTF8, "application/json"))).StatusCode;
            }

            Assert.Equal(HttpStatusCode.OK, await GiveUp());

            Assert.True(session.IsAborted);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(session.SessionId)); // nothing of it stays for the hour
            Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(other.SessionId));     // another leader's is untouched
            // Asked again, there is no such session.
            Assert.Equal(HttpStatusCode.NotFound, await GiveUp());
        }

        [Fact]
        public void A_ceremony_given_up_for_another_start_is_held_no_longer_and_a_finished_one_stays()
        {
            var givenUp = Kept(Started(8));
            var finished = Kept(Started(8));
            finished.IsCompleted = true;
            finished.FinalKeyPackage = "the vault's share";

            Assert.True(FrostSessionStorage.AbortDkg(givenUp));
            Assert.False(FrostSessionStorage.AbortDkg(finished));

            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(givenUp.SessionId));
            Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(finished.SessionId));
            Assert.Equal("the vault's share", finished.FinalKeyPackage);
        }

        [Fact]
        public void Giving_up_a_session_that_another_took_the_id_of_leaves_the_other_held()
        {
            var replaced = Started(8);
            var holder = Started(8);
            holder.SessionId = replaced.SessionId;
            Kept(holder);

            Assert.True(FrostSessionStorage.AbortDkg(replaced));

            Assert.True(FrostSessionStorage.DKGSessions.TryGetValue(holder.SessionId, out var held) && ReferenceEquals(held, holder));
        }

        // ---- what a session is counted as holding ----

        [Fact]
        public void A_session_is_counted_for_its_participants_and_their_keys_from_its_start()
        {
            var session = Started(162);
            var kept = session.ParticipantAddresses.Sum(a => 2L * a.Length) + session.ParticipantKeys.Sum(k => 2L * (k.Key.Length + k.Value.Length))
                + 2L * (session.Round1SecretPackage!.Length + session.Round1Commitments.Values.Single().Length);

            Assert.True(FrostSessionStorage.DkgHeldBytes(session) >= kept, $"{FrostSessionStorage.DkgHeldBytes(session)} counted of {kept} kept as text");
        }

        [Fact]
        public void What_sessions_are_counted_for_is_no_less_than_the_memory_they_take()
        {
            const int count = 400;
            var held = new DKGSession[count];
            Started(162); // everything the first one loads is loaded
            var before = GC.GetTotalMemory(forceFullCollection: true);
            for (var i = 0; i < count; i++) held[i] = Started(162);
            var taken = GC.GetTotalMemory(forceFullCollection: true) - before;

            var counted = held.Sum(FrostSessionStorage.DkgHeldBytes);
            GC.KeepAlive(held);

            Assert.True(counted >= taken, $"{count} sessions take {taken} bytes and are counted for {counted}");
            Assert.True(counted <= 2 * taken, $"{count} sessions take {taken} bytes and are counted for {counted}"); // and not for much more
        }

        // ---- sessions left without progress ----

        [Fact]
        public void Starts_left_without_progress_are_dropped_oldest_first_once_their_network_holds_its_share()
        {
            var now = TimeUtil.GetTime();
            // As many as would fill the network's share by their text alone: the participants, their keys, the secret and the commitment.
            var sample = Started(162);
            var text = sample.ParticipantAddresses.Sum(a => 2L * a.Length) + sample.ParticipantKeys.Sum(k => 2L * (k.Key.Length + k.Value.Length))
                + 2L * (sample.Round1SecretPackage!.Length + sample.Round1Commitments.Values.Single().Length);
            var fill = (int)(FrostSessionStorage.MAX_DKG_HELD_BYTES_PER_SOURCE / text) + 1;
            var idle = Enumerable.Range(0, fill).Select(i => Kept(Started(162, startedSecondsAgo: 3000 - i))).ToList();
            var elsewhere = Kept(Started(162, startedSecondsAgo: 3500, source: "10.2.2.0/24"));
            var start = Started(162);

            Assert.Null(FrostSessionStorage.MakeRoomForDkgState(start, 0, now, out var room, starting: true));
            room!.Dispose();

            var left = idle.Where(s => FrostSessionStorage.DKGSessions.ContainsKey(s.SessionId)).ToList();
            var each = FrostSessionStorage.DkgHeldBytes(start);
            Assert.True(left.Sum(FrostSessionStorage.DkgHeldBytes) + each <= FrostSessionStorage.MAX_DKG_HELD_BYTES_PER_SOURCE);
            Assert.True(left.Count < fill);                                                  // some went
            Assert.True(left.Count >= FrostSessionStorage.MAX_DKG_HELD_BYTES_PER_SOURCE / each - 2, left.Count.ToString()); // and no more than the start needs
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(idle[0].SessionId));    // the oldest first
            Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(idle[^1].SessionId));
            Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(elsewhere.SessionId));   // another network's is not this one's to give
        }

        [Fact]
        public void Ceremonies_under_way_are_not_dropped_for_a_start_and_the_start_is_answered_busy()
        {
            var now = TimeUtil.GetTime();
            var each = FrostSessionStorage.DkgHeldBytes(Started(162));
            var fill = (int)(FrostSessionStorage.MAX_DKG_HELD_BYTES_PER_SOURCE / each) + 1;
            var working = Enumerable.Range(0, fill).Select(_ => Kept(Started(162))).ToList();

            Assert.Contains("Busy", FrostSessionStorage.MakeRoomForDkgState(Started(162), 0, now, out var room, starting: true));

            Assert.Null(room);
            Assert.All(working, s => Assert.True(FrostSessionStorage.DKGSessions.ContainsKey(s.SessionId)));
        }

        // ---- an honest ceremony still fits ----

        [Theory]
        [InlineData(3)]
        [InlineData(162)]
        [InlineData(350)]
        public void The_room_a_network_is_given_grew_by_what_an_honest_ceremony_is_now_counted_for(int participants)
        {
            // A finished ceremony, with everything a session keeps for each participant.
            var session = Started(participants);
            var addresses = session.ParticipantAddresses;
            var coefficients = (int)Math.Ceiling(participants * 0.67);
            foreach (var a in addresses)
            {
                session.Round1Commitments[a] = new string('c', 69 * coefficients + 250);
                session.ReceivedSharesJson[a] = new string('s', 400);
                session.SealEphemerals[Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")] = "02" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                session.Round3Verifications[a] = true;
            }
            session.GeneratedSharesJson = new string('g', 400 * participants);
            session.Round2Secret = new string('6', 64 * coefficients + 200);
            session.FinalKeyPackage = new string('k', 240 * participants);
            session.FinalPubkeyPackage = new string('p', 240 * participants);
            session.GroupPublicKey = "02" + new string('a', 64);
            session.TaprootAddress = "bc1p" + new string('q', 58);
            session.DKGProof = new string('a', 1200);
            session.RekeyOf = session.SmartContractUID;
            session.IsCompleted = true;

            // What was counted before: the commitments, the shares, the secrets and the key packages, as text.
            var countedBefore = 2L * (session.Round1Commitments.Values.Sum(v => (long)v.Length) + session.ReceivedSharesJson.Values.Sum(v => (long)v.Length)
                + session.GeneratedSharesJson.Length + session.Round1SecretPackage!.Length + session.Round2Secret.Length
                + session.FinalKeyPackage.Length + session.FinalPubkeyPackage.Length);
            var roomBefore = FrostSessionStorage.HonestCeremonyBytes(participants)
                - FrostSessionStorage.DkgSessionBaseBytes - FrostSessionStorage.HonestSessionTextBytes - participants * FrostSessionStorage.HonestParticipantBytes;

            var more = FrostSessionStorage.DkgHeldBytes(session) - countedBefore;
            var moreRoom = FrostSessionStorage.HonestCeremonyBytes(participants) - roomBefore;

            Assert.True(more <= moreRoom, $"{participants} participants: counted for {more} more, with room for {moreRoom} more");
        }
    }
}
