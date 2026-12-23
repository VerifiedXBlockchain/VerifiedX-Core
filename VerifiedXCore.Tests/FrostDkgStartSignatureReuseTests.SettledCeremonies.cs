using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A ceremony that holds every share is not given up for a newcomer, since it finishes at once, and one whose body is being
    /// read holds its place, since it holds the body's memory. Two kinds were kept so without ever finishing: one that had reported
    /// a share, and one that had finished on a small batch while a large body was still being sent for it. Every place held in either
    /// way was out of reach of an owner that had paid the priority fee. Driven through the FROST routes.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        /// <summary>512 validators: the fewest creation places there are, so a room is filled with few ceremonies.</summary>
        private sealed class FewPlaces : IDisposable
        {
            public decimal Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            public FewPlaces(string payer)
            {
                FrostSessionStorage.DKGSessions.Clear();
                FrostSessionStorage.ForgetLeaderBalances();
                FrostSessionStorage.CeremonyValidatorsForTests = () => 512;
                FrostSessionStorage.TicketFeesForTests = a => a == payer ? Paid : 0M;
            }
            public void Dispose()
            {
                FrostSessionStorage.CeremonyValidatorsForTests = null;
                FrostSessionStorage.TicketFeesForTests = null;
                FrostSessionStorage.ForgetLeaderBalances();
            }
        }

        /// <summary>A key with an account holding what a creation's leader must.</summary>
        private static V FundedKey(decimal balance = 2_000M)
        {
            var key = NewKey();
            StateData.GetAccountStateTrei().InsertSafe(new AccountStateTrei { Key = key.Address, Balance = balance, Nonce = 0 });
            return key;
        }

        /// <summary>Four more validators: a ceremony of all eight may have a share batch over the small-body limit.</summary>
        private void EightValidators()
        {
            for (var i = 0; i < 4; i++)
            {
                var v = FundedKey(5_000M);
                Signers.Add(v);
                BlockchainData.GetBlocks().InsertSafe(new Block
                {
                    Height = 20 + i, Hash = $"h{20 + i}-{Guid.NewGuid():N}",
                    Transactions = new List<Transaction>
                    {
                        new Transaction
                        {
                            TransactionType = TransactionType.VBTC_V2_VALIDATOR_REGISTER, FromAddress = v.Address, ToAddress = v.Address, Hash = "r" + (20 + i),
                            Data = JsonConvert.SerializeObject(new { ValidatorAddress = v.Address, IPAddress = "10.0.0.1", FrostPublicKey = v.Pub, IsS3C = false }),
                        },
                    },
                });
            }
        }

        /// <summary>
        /// The backup of a finished ceremony's key goes out in the background, reading this node's stores first: the test waits for it to
        /// reach a peer, so that no store is closed under it.
        /// </summary>
        private sealed class BackupSent : IDisposable
        {
            private readonly HttpClient _prior = FrostKeyBackupService.BackupHttpForTests;
            private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public BackupSent() => FrostKeyBackupService.BackupHttpForTests = new HttpClient(new Handler(_ =>
            {
                _reached.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
            }));
            public Task Reached => _reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
            public void Dispose() => FrostKeyBackupService.BackupHttpForTests = _prior;
        }

        private Task<(HttpStatusCode Status, string Body)> RoundOf(TestServer server, V leader, string route, string id, string body) =>
            SendFrom(server, StartedFrom, "POST", $"/frost/dkg/{route}/{id}",
                h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = SignedBy(leader, FrostDkgLeaderAuth.ContentMessage(route == "shares" ? "SHARES" : "ROUND2", id, body)), body);

        /// <summary>
        /// A ceremony <paramref name="leader"/> started here, its Round 2 made, and the share batches left to send: one that brings every
        /// share, or two that bring every share and one that cannot be opened, which this validator reports.
        /// </summary>
        private async Task<(DKGSession Session, List<string> Batches)> AfterRound2(TestServer server, V leader, string from, bool reports)
        {
            var start = NetworkStart(FrostDkgAttestation.NewContractUid(leader.Address), leader);
            await SendStart(server, from, start);
            var session = FrostSessionStorage.DKGSessions[start.SessionId];
            var (_, round2, dealt) = Dealt(session);
            var (status, body) = await RoundOf(server, leader, "round2", start.SessionId, round2);
            Assert.True(status == HttpStatusCode.OK, body);

            var mine = FrostStartup.BuildAddressToIdentifierMap(session.ParticipantAddresses)[Globals.ValidatorAddress];
            var shares = ((JObject)JObject.Parse(dealt)["AllGeneratedShares"]!).Properties()
                .ToDictionary(p => p.Name, p => new JObject { [mine] = JObject.Parse((string)p.Value!)[mine] }.ToString(Formatting.None));
            string Batch(Dictionary<string, string> of)
            {
                var t = TimeUtil.GetTime();
                return JsonConvert.SerializeObject(new
                {
                    LeaderAddress = leader.Address, Timestamp = t, LeaderSignature = SignedBy(leader, $"{start.SessionId}.{leader.Address}.{t}"),
                    Recipient = Globals.ValidatorAddress, AllGeneratedShares = of,
                });
            }
            if (!reports) return (session, new List<string> { Batch(shares) });
            var (first, last) = (shares.Keys.First(), shares.Keys.Last());
            return (session, new List<string>
            {
                Batch(shares.Where(s => s.Key != last).ToDictionary(s => s.Key, s => s.Value)),
                Batch(new Dictionary<string, string> { [first] = "{}", [last] = shares[last] }),
            });
        }

        private async Task<(HttpStatusCode Status, string Body)> StartOf(TestServer server, V owner)
        {
            var start = NetworkStart(FrostDkgAttestation.NewContractUid(owner.Address), owner);
            var answer = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            if (answer.Status == HttpStatusCode.OK) _opened.Add(start.SessionId);
            return answer;
        }

        /// <summary>Ceremonies that reported a share hold every place, each with a share of every dealer: an owner that paid takes one of them, one that has not is asked to.</summary>
        [Fact]
        public async Task CeremoniesThatReportedAShare_AreGivenUpForAnOwnerThatPaid()
        {
            using var server = await ParticipantServer();
            HoldsItsKey();
            using var network = new BitcoinNetworkSet();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, other) = (FundedKey(), FundedKey());
            using var room = new FewPlaces(owner.Address);
            var sessions = new List<DKGSession>();
            V leader = null!;
            for (var i = 0; i < FrostSessionStorage.DkgPlaces(rekey: false); i++)
            {
                if (i % FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER == 0) leader = FundedKey();
                var (session, batches) = await AfterRound2(server, leader, $"203.0.{i / 8}.5", reports: true);
                foreach (var batch in batches)
                {
                    var (sent, answer) = await RoundOf(server, leader, "shares", session.SessionId, batch);
                    Assert.True(sent == HttpStatusCode.OK, answer);
                }
                Assert.True(session.Reported);
                Assert.Equal(session.ParticipantAddresses.Count - 1, session.ReceivedSharesJson.Count);
                sessions.Add(session);
            }

            var (unpaidStatus, unpaidBody) = await StartOf(server, other);
            Assert.Equal(HttpStatusCode.TooManyRequests, unpaidStatus);
            Assert.Contains(DkgPriorityFee.Marker, unpaidBody);
            Assert.DoesNotContain(sessions, s => s.IsAborted);

            var (status, body) = await StartOf(server, owner);
            Assert.True(status == HttpStatusCode.OK, body);
            Assert.Single(sessions, s => s.IsAborted);
        }

        /// <summary>
        /// Every place is a ceremony with a large signed body still being sent. The small batch that would finish it is answered that a
        /// body is being read, so none is finished and kept by the body, and an owner that paid takes a place.
        /// </summary>
        [Fact]
        public async Task CeremoniesWithABodyStillBeingSent_AreGivenUpForAnOwnerThatPaid()
        {
            EightValidators();
            using var server = await ParticipantServer();
            HoldsItsKey();
            using var network = new BitcoinNetworkSet();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = FundedKey();
            using var room = new FewPlaces(owner.Address);
            var sessions = new List<DKGSession>();
            V leader = null!;
            try
            {
                for (var i = 0; i < FrostSessionStorage.DkgPlaces(rekey: false); i++)
                {
                    if (i % FrostCeremonyPostAuth.SignedBodiesPerLeaderAtOnce == 0) leader = FundedKey();
                    var from = $"203.0.{i / 8}.5";
                    var (session, batches) = await AfterRound2(server, leader, from, reports: false);
                    var path = $"/frost/dkg/shares/{session.SessionId}";
                    Assert.Null(await Post(server, OneValidator(), from, path, FrostRequestBodyLimits.MaxBytesFor(path), PostHeaders(FrostCeremonyPostAuth.SharesStep, session.SessionId, leader)));
                    await RoundOf(server, leader, "shares", session.SessionId, batches.Single());
                    sessions.Add(session);
                }

                var (status, body) = await StartOf(server, owner);
                Assert.True(status == HttpStatusCode.OK, body);
                Assert.Single(sessions, s => s.IsAborted);
            }
            finally { ServePosts(); }
        }

        /// <summary>
        /// A ceremony settles, finished or with a share reported, only with no other body being read for it: until then its small batch
        /// is answered "ask again" and changes nothing. Asked again once the body has ended, it settles, holds no memory taken for a
        /// body, and a large body signed for it is refused unread.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACeremonySettles_OnlyWithNoOtherBodyBeingReadForIt(bool reports)
        {
            EightValidators();
            using var server = await ParticipantServer();
            HoldsItsKey();
            using var network = new BitcoinNetworkSet();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            using var backup = new BackupSent();
            var (session, batches) = await AfterRound2(server, Leader, StartedFrom, reports);
            foreach (var batch in batches.SkipLast(1)) Assert.Equal(HttpStatusCode.OK, (await RoundOf(server, Leader, "shares", session.SessionId, batch)).Status);
            var held = session.ReceivedSharesJson.Count;
            var path = $"/frost/dkg/shares/{session.SessionId}";
            Task<int?> LargeBody(Action<bool>? read = null, bool hold = true) =>
                Post(server, OneValidator(), StartedFrom, path, FrostRequestBodyLimits.MaxBytesFor(path), PostHeaders(FrostCeremonyPostAuth.SharesStep, session.SessionId, Leader), read, hold);
            try
            {
                Assert.Null(await LargeBody());
                var (busy, busyBody) = await RoundOf(server, Leader, "shares", session.SessionId, batches.Last());
                Assert.True(busy == HttpStatusCode.ServiceUnavailable, busyBody); // which a coordinator asks again
                Assert.False(session.IsCompleted || session.Reported);
                Assert.Equal(held, session.ReceivedSharesJson.Count);
            }
            finally { ServePosts(); }

            var (status, body) = await RoundOf(server, Leader, "shares", session.SessionId, batches.Last());
            Assert.True(status == HttpStatusCode.OK, body);
            Assert.Equal((!reports, reports), (session.IsCompleted, session.Reported));
            if (!reports) await backup.Reached;
            Assert.Equal(0, FrostSessionStorage.DkgReservedCount);

            var wasRead = false;
            Assert.Equal(StatusCodes.Status409Conflict, await LargeBody(r => wasRead = r, hold: false));
            Assert.False(wasRead);
        }

        /// <summary>A ceremony that settles while the headers of a large body for it are checked has that body refused unread.</summary>
        [Fact]
        public async Task ACeremonyThatReportsWhileABodysHeadersAreChecked_HasTheBodyRefusedUnread()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var session = HeldCeremony(160);
            FrostSignatureChecks.NowMs = () => { session.Reported = true; return checks.Now; }; // read as the signature is counted
            var path = $"/frost/dkg/shares/{session.SessionId}";
            var wasRead = false;
            Assert.False(session.Reported);
            Assert.Equal(StatusCodes.Status409Conflict, await Post(server, OneValidator(), StartedFrom, path, FrostRequestBodyLimits.MaxBytesFor(path),
                PostHeaders(FrostCeremonyPostAuth.SharesStep, session.SessionId, Leader), r => wasRead = r, hold: false));
            Assert.False(wasRead);
        }

        /// <summary>
        /// Finished ceremonies hold no place, whatever is still being served for them: with a room's places all finished so, a creation
        /// and the re-key of the leader holding its vault's turn each find one.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void FinishedCeremoniesStillBeingAnswered_HoldNoPlace(bool rekey)
        {
            using var few = new FewPlaces("xNobody");
            var served = new List<IDisposable>();
            var now = TimeUtil.GetTime();
            try
            {
                for (var i = 0; i < FrostSessionStorage.DkgPlaces(rekey); i++)
                {
                    var s = UnderWayFrom($"203.0.{i / 8}.5");
                    if (rekey) (s.RekeyOf, s.LeaderAddress) = ("a-vault", "xOutOfTurn" + i / 2);
                    Assert.Null(FrostSessionStorage.MakeRoomForDkgState(s, 100_000, now, out var room));
                    served.Add(room!);
                }
                string? Refusal() => FrostSessionStorage.DkgStartRefusal(FrostSessionStorage.DKGSessions.Values, now, "new", now, "xNewcomer", null, rekey ? "a-vault" : null, true);
                Assert.Equal(rekey ? FrostSessionStorage.RekeyRoomFullReason : FrostSessionStorage.DkgRoomFullReason, Refusal());

                foreach (var s in FrostSessionStorage.DKGSessions.Values) s.IsCompleted = true;
                Assert.Null(Refusal());
                var kept = UnderWayFrom("203.0.99.5");
                if (rekey) kept.RekeyOf = "a-vault";
                Assert.True(FrostSessionStorage.SettleDkgPlace(null, kept, now, out var gaveUp));
                Assert.Null(gaveUp);
            }
            finally { served.ForEach(r => r.Dispose()); }
        }
    }
}
