using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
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
    /// The memory key ceremonies hold on a validator. A ceremony given a place has the memory for all of it from its start: what
    /// other ceremonies hold, finished, unfinished or being sent, does not refuse its next step. Creations and re-keys have a room
    /// each, and a finished ceremony keeps its result only. Driven through the FROST routes on a test server; what other
    /// ceremonies hold is put into their sessions, one text held many times over.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private static readonly string OneMegabyte = new('c', 512 * 1024); // two bytes a character

        private static string NetworkOf(string ip) => RemoteIp.Group(IPAddress.Parse(ip));

        /// <summary>A ceremony of another leader, started from <paramref name="from"/>'s network, holding <paramref name="megabytes"/> MB.</summary>
        private DKGSession Holding(string from, int megabytes, bool finished = false)
        {
            var session = UnderWayFrom(from);
            for (var i = 0; i < megabytes; i++) session.Round1Commitments[$"xHeld{i}"] = OneMegabyte;
            session.IsCompleted = finished;
            return session;
        }

        /// <summary>The Bitcoin network a node has from start-up: a finished ceremony's address is made with it.</summary>
        private sealed class BitcoinNetworkSet : IDisposable
        {
            private readonly NBitcoin.Network _prior = Globals.BTCNetwork;
            public BitcoinNetworkSet() { Globals.BTCNetwork = FrostDkgAttestation.ConsensusNetwork; }
            public void Dispose() => Globals.BTCNetwork = _prior;
        }

        /// <summary>This validator's key is in its wallet, as a validator's is: shares sealed to it are opened with it.</summary>
        private void HoldsItsKey()
        {
            var me = Signers[1];
            AccountData.GetAccounts().InsertSafe(new Account { Address = me.Address, PublicKey = me.Pub, PrivateKey = me.Key.secret.ToString("x"), IsValidating = true });
        }

        /// <summary>
        /// The Round 2 set and the share batch the leader sends for a ceremony held here, every other participant's part made with
        /// the library.
        /// </summary>
        private (Dictionary<string, string> Commitments, string Round2, string Batch) Dealt(DKGSession session)
        {
            var me = Globals.ValidatorAddress;
            var ids = FrostStartup.BuildAddressToIdentifierMap(session.ParticipantAddresses);
            var signers = (ushort)FrostDkgAttestation.CeremonyThreshold(ids.Count, session.RequiredThreshold, session.RekeyOf);
            var (commitments, secrets) = (new Dictionary<string, string> { [me] = session.Round1Commitments[me] }, new Dictionary<string, string>());
            foreach (var a in ids.Keys.Where(a => a != me))
            {
                var (commitment, secret, error) = FrostNative.DKGRound1Generate((ushort)Convert.ToInt32(ids[a], 16), (ushort)ids.Count, signers);
                Assert.Equal(FrostNative.SUCCESS, error);
                (commitments[a], secrets[a]) = (commitment, secret);
            }
            var all = new JObject();
            foreach (var dealer in secrets.Keys)
            {
                var others = new JObject();
                foreach (var a in ids.Keys.Where(a => a != dealer)) others[ids[a]] = JToken.Parse(commitments[a]);
                var (shares, _, error) = FrostNative.DKGRound2GenerateShares(secrets[dealer], others.ToString(Formatting.None));
                Assert.Equal(FrostNative.SUCCESS, error);
                all[dealer] = FrostShareCrypto.SealAll(shares, session.SessionId, ids.ToDictionary(i => i.Value, i => i.Key), a => Signers.Single(s => s.Address == a).Pub, out var notSealed);
                Assert.Null(notSealed);
            }
            var t = TimeUtil.GetTime();
            return (commitments, JsonConvert.SerializeObject(commitments), JsonConvert.SerializeObject(new
            {
                LeaderAddress = Leader.Address, Timestamp = t, LeaderSignature = SignedBy(Leader, $"{session.SessionId}.{Leader.Address}.{t}"), AllGeneratedShares = all,
            }));
        }

        private Task<(HttpStatusCode Status, string Body)> SendRound(TestServer server, string route, string id, string body) =>
            SendFrom(server, StartedFrom, "POST", $"/frost/dkg/{route}/{id}",
                h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = SignedBy(Leader, FrostDkgLeaderAuth.ContentMessage(route == "shares" ? "SHARES" : "ROUND2", id, body)), body);

        /// <summary>
        /// A ceremony run to its end keeps its result: the commitments, shares and secrets of its rounds go, and its result, its key
        /// and what a participant's report asks for are answered as before. A round posted to it again is answered that it is settled.
        /// </summary>
        [Fact]
        public async Task AFinishedCeremony_KeepsItsResult_AndNothingOfItsRounds()
        {
            using var server = await ParticipantServer();
            HoldsItsKey();
            using var network = new BitcoinNetworkSet();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            var session = FrostSessionStorage.DKGSessions[id];
            var (commitments, round2, batch) = Dealt(session);
            var (round2Status, round2Body) = await SendRound(server, "round2", id, round2);
            Assert.True(round2Status == HttpStatusCode.OK, round2Body);
            var (batchStatus, batchBody) = await SendRound(server, "shares", id, batch);
            Assert.True(batchStatus == HttpStatusCode.OK, batchBody);

            Assert.True(session.IsCompleted, batchBody);
            Assert.Equal(new[] { Globals.ValidatorAddress }, session.Round1Commitments.Keys);
            Assert.Empty(session.ReceivedSharesJson);
            Assert.Null(session.GeneratedSharesJson);
            Assert.Null(session.Round2Secret);
            Assert.Null(session.FinalKeyPackage);
            Assert.False(string.IsNullOrEmpty(FrostValidatorKeyStore.GetKeyPackage(session.SmartContractUID, Globals.ValidatorAddress)?.KeyPackage)); // the store has it

            var (resultStatus, resultBody) = await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{id}", FreshResultReadBy(Leader.Address, m => SignedBy(Leader, m), id, TimeUtil.GetTime()));
            Assert.True(resultStatus == HttpStatusCode.OK, resultBody);
            var result = JObject.Parse(resultBody);
            Assert.Equal(session.GroupPublicKey, (string?)result["GroupPublicKey"]);
            Assert.True(result["Attestation"]?.HasValues == true, resultBody);
            Assert.True(result["Possession"]?.Type is not (null or JTokenType.Null), resultBody);

            // Another participant's report of the share it had from this validator, made as SignedReport makes it.
            var accuser = Signers.First(s => s.Address != Globals.ValidatorAddress && s.Address != Leader.Address);
            var report = SignedBy(accuser, FrostDkgBlame.AccusationMessage(id, session.StartBodyHash, accuser.Address, Globals.ValidatorAddress, commitments[accuser.Address], commitments[Globals.ValidatorAddress]));
            var (revealStatus, revealBody) = await SendFrom(server, StartedFrom, "POST", $"/frost/dkg/reveal/{id}", body: JsonConvert.SerializeObject(new { Accuser = accuser.Address, Signature = report }));
            Assert.True(revealStatus == HttpStatusCode.OK, revealBody);
            Assert.False(string.IsNullOrEmpty((string?)JObject.Parse(revealBody)["EphemeralKey"]));

            foreach (var (route, body) in new[] { ("round2", round2), ("shares", batch) })
            {
                var (status, answer) = await SendRound(server, route, id, body);
                Assert.Equal(HttpStatusCode.Conflict, status);
                Assert.Contains("settled", answer);
            }
        }

        /// <summary>
        /// A ceremony whose key this validator cannot keep, another ceremony's being held for its contract, has every share and does
        /// not finish: it gives up its place like any other, where one that is finishing does not.
        /// </summary>
        [Fact]
        public async Task ACeremonyThatCouldNotFinish_GivesItsPlaceUpLikeAnyOther()
        {
            using var server = await ParticipantServer();
            HoldsItsKey();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            var session = FrostSessionStorage.DKGSessions[id];
            var (_, round2, batch) = Dealt(session);
            Assert.Equal(HttpStatusCode.OK, (await SendRound(server, "round2", id, round2)).Status);
            Assert.True(FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore
            {
                SmartContractUID = session.SmartContractUID, ValidatorAddress = Globals.ValidatorAddress, KeyPackage = "another ceremony's", PubkeyPackage = "{}", GroupPublicKey = "02" + new string('a', 64),
            }));
            Assert.Equal(HttpStatusCode.OK, (await SendRound(server, "shares", id, batch)).Status);

            Assert.False(session.IsCompleted);
            Assert.Equal(FrostSessionStorage.DkgStage.SharesIn, session.Stage);
            Assert.Same(session, FrostSessionStorage.DkgPlaceToTake(new[] { session }, TimeUtil.GetTime(), "xNewcomer", _ => 0M, a => a == "xNewcomer" ? FrostSessionStorage.DkgPriorityFeePerPlace : 0M));
            Assert.True(FrostSessionStorage.EvictDkg(session));
        }

        /// <summary>
        /// Eight networks have finished eight creations each, all held until their leaders have collected them and together as large as
        /// the room. Another creation is started and its Round 2 made: the finished ones make room, the oldest of the network that
        /// keeps most first, and no more than are needed. A network's only one, older than all of them, stays to be collected.
        /// </summary>
        [Fact]
        public async Task CreationsFinishedByOthers_MakeRoomForAnother()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var networks = Enumerable.Range(0, 8).Select(n => $"203.0.{n}.5").ToList();
            var finished = networks.SelectMany(n => Enumerable.Range(0, 8).Select(i => { var s = Holding(n, 4, finished: true); s.StartTimestamp -= 100 - i; return s; })).ToList();
            var only = Holding("203.0.99.5", 4, finished: true);
            only.StartTimestamp -= 500;

            var id = (await StartedCeremony(server)).SessionId;
            var (status, body) = await SendRound(server, "round2", id, Dealt(FrostSessionStorage.DKGSessions[id]).Round2);

            Assert.True(status == HttpStatusCode.OK, body);
            var kept = finished.Where(s => FrostSessionStorage.DKGSessions.ContainsKey(s.SessionId)).ToList();
            Assert.InRange(kept.Count, 60, 63);
            Assert.Same(only, FrostSessionStorage.DKGSessions.GetValueOrDefault(only.SessionId));
            var perNetwork = networks.Select(n => kept.Count(s => s.SourceIp == NetworkOf(n))).ToList();
            Assert.True(perNetwork.Max() - perNetwork.Min() <= 1, string.Join(",", perNetwork));
            Assert.All(finished.Except(kept), s => Assert.Equal(finished.Where(o => o.SourceIp == s.SourceIp).Min(o => o.StartTimestamp), s.StartTimestamp));
        }

        /// <summary>
        /// Ten networks hold as much as the creations' room with ceremonies they started and left, or with bodies they are sending slowly.
        /// The Round 2 set of a ceremony under way here, a creation or a re-key, is read all the same: it had the memory from its start.
        /// </summary>
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task WhateverOtherCeremoniesHold_ACeremonysRound2IsRead(bool rekey, bool beingSent)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var session = HeldCeremony(160);
            if (rekey) session.RekeyOf = "a-vault";
            var rooms = new List<IDisposable>();
            foreach (var n in Enumerable.Range(0, 10))
                for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE; i++)
                {
                    var other = Holding($"203.0.{n}.5", beingSent ? 0 : 4);
                    if (!beingSent) continue;
                    if (FrostSessionStorage.MakeRoomForDkgState(other, 3_300_000, TimeUtil.GetTime(), out var room) == null) rooms.Add(room!);
                }
            var path = $"/frost/dkg/round2/{session.SessionId}";
            try
            {
                Assert.Null(await Post(server, OneValidator(), StartedFrom, path, FrostRequestBodyLimits.MaxBytesFor(path), PostHeaders(FrostCeremonyPostAuth.Round2Step, session.SessionId, Leader)));
            }
            finally { ServePosts(); rooms.ForEach(r => r.Dispose()); }
            for (var i = 0; i < 500 && FrostSessionStorage.DkgReservedCount != 0; i++) await Task.Delay(10); // given back as the route ends, just after its answer
            Assert.Equal(0, FrostSessionStorage.DkgReservedCount);
        }

        /// <summary>
        /// A participant sent the coordinator's start on, and its copy opened the ceremony here: it is counted with that participant's
        /// network, whose other ceremonies hold much. The coordinator's Round 2 set is read, and the ceremony is counted with the
        /// coordinator's network from then on.
        /// </summary>
        [Fact]
        public async Task ACopiedStartFromACrowdedNetwork_LeavesTheCoordinatorsRound2Read_AndCountsWithItsOwnNetwork()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (start, coordinator) = WebWalletStart();
            await SendStart(server, ForwardedFrom, start);
            var session = FrostSessionStorage.DKGSessions[start.SessionId];
            Assert.Equal(NetworkOf(ForwardedFrom), session.SourceIp);
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE - 1; i++) Holding(ForwardedFrom, 12);
            Widen(session);

            var path = $"/frost/dkg/round2/{session.SessionId}";
            try
            {
                Assert.Null(await Post(server, OneValidator(), StartedFrom, path, FrostRequestBodyLimits.MaxBytesFor(path), CoordinatorPostHeaders(FrostCeremonyPostAuth.Round2Step, session.SessionId, coordinator)));
            }
            finally { ServePosts(); }
            Assert.Equal(NetworkOf(StartedFrom), session.SourceIp);
        }

        /// <summary>A ceremony is counted with its key holder's network only within that network's places: with none left, it stays counted as it was.</summary>
        [Fact]
        public async Task ACeremonyCountsWithItsCoordinatorsNetwork_OnlyWhereThatHasAPlaceLeft()
        {
            using var server = await ParticipantServer();
            var session = HeldCeremony(4);
            var others = Enumerable.Range(0, FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE).Select(_ => UnderWayFrom(ForwardedFrom)).ToList();
            FrostSessionStorage.CountWithNetwork(session, NetworkOf(ForwardedFrom), TimeUtil.GetTime());
            Assert.Equal(StartedFrom, session.SourceIp);
            others[0].IsCompleted = true;
            FrostSessionStorage.CountWithNetwork(session, NetworkOf(ForwardedFrom), TimeUtil.GetTime());
            Assert.Equal(NetworkOf(ForwardedFrom), session.SourceIp);
        }

        /// <summary>
        /// A ceremony that went no step further for two minutes lost its place. It can read a Round 2 set
        /// if there is room. Only the step that keeps the set takes a place again.
        /// </summary>
        [Fact]
        public async Task ACeremonyThatLostItsPlace_GoesOnOnlyWhereOneIsFree()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            FrostSessionStorage.CeremonyValidatorsForTests = () => 162;
            var session = HeldCeremony(160);
            session.StartTimestamp = session.LastProgressTimestamp = TimeUtil.GetTime() - FrostSessionStorage.DKG_UNPROGRESSED_SECONDS - 10;
            var others = Enumerable.Range(0, FrostSessionStorage.DkgPlaces(rekey: false)).Select(i => UnderWayFrom($"203.0.{i / 8}.5")).ToList();
            var path = $"/frost/dkg/round2/{session.SessionId}";
            Task<int?> Round2() => Post(server, OneValidator(), StartedFrom, path, FrostRequestBodyLimits.MaxBytesFor(path), PostHeaders(FrostCeremonyPostAuth.Round2Step, session.SessionId, Leader));
            try
            {
                Assert.Equal(StatusCodes.Status503ServiceUnavailable, await Round2());
                Assert.True(FrostSessionStorage.AbortDkg(others[0]));
                Assert.Null(await Round2());
                var now = TimeUtil.GetTime();
                Assert.False(FrostSessionStorage.DkgIsUnderWay(session, now));
                Assert.True(FrostSessionStorage.DkgReservedCount > 0);
                Assert.Null(FrostSessionStorage.MakeRoomForDkgState(session, 0, now, out var step));
                using (step) Assert.True(FrostSessionStorage.DkgIsUnderWay(session, now));
                Assert.False(FrostSessionStorage.DkgIsUnderWay(session, now));
                Assert.True(FrostSessionStorage.DkgReservedCount > 0);
            }
            finally { ServePosts(); FrostSessionStorage.CeremonyValidatorsForTests = null; }
        }
    }
}
