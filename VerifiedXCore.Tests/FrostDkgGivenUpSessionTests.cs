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
    /// further holds too.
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
    }
}
