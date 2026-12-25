using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A validator whose places are full refuses a creation's start for want of the priority fee. Its coordinator gives that attempt
    /// up, pays once, and comes back with a new start. Nothing was kept of the refused one, so a copy of it, sent on by a participant
    /// once the fee was mined, took the place the fee was paid for, and the new start was asked for a second fee that is never paid.
    /// The refused start is remembered now: its coordinator may ask it again for as long as its own tries last, and gives it up
    /// before it pays.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        /// <summary>Every creation place taken by ceremonies of others that paid nothing.</summary>
        private List<DKGSession> EveryPlaceTaken() =>
            Enumerable.Range(0, FrostSessionStorage.DkgPlaces(rekey: false)).Select(i => UnderWayFrom($"203.0.{i / 8}.5")).ToList();

        private static string AbortOf(FrostDKGStartRequest start, Func<string, string> sign)
        {
            var t = TimeUtil.GetTime();
            return JsonConvert.SerializeObject(new FrostDKGAbortRequest
            {
                SessionId = start.SessionId, LeaderAddress = start.LeaderAddress, Timestamp = t, LeaderSignature = sign(FrostDKGAbortRequest.Message(start.SessionId, start.LeaderAddress, t)),
            });
        }

        private Task<(HttpStatusCode Status, string Body)> Abort(TestServer server, string body) => SendFrom(server, StartedFrom, "POST", "/frost/dkg/abort", body: body);

        private async Task<(HttpStatusCode Status, string Body)> TryStart(TestServer server, string from, FrostDKGStartRequest start)
        {
            var answer = await SendFrom(server, from, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            if (answer.Status == HttpStatusCode.OK) _opened.Add(start.SessionId);
            return answer;
        }

        /// <summary>The next start of the same owner, as its coordinator makes it for a rerun, and what signs an abort of it.</summary>
        private (FrostDKGStartRequest Start, Func<string, string> Sign) NextStart(bool webWallet, V owner)
        {
            if (!webWallet) return (NetworkStart(FrostDkgAttestation.NewContractUid(owner.Address), owner), m => SignedBy(owner, m));
            var (start, coordinator) = WebWalletStart(owner);
            return (start, coordinator.Sign);
        }

        public enum CopyArrives { AfterTheAbort, WhileTheAbortArrives, BeforeTheAbort }

        /// <summary>
        /// The refused start is given up by its coordinator, and the fee is mined. A copy of it sent on by a participant is not taken
        /// after that, nor kept if it came sooner or at the same moment, and the coordinator's next start has the place.
        /// </summary>
        [Theory]
        [InlineData(true, CopyArrives.AfterTheAbort)]
        [InlineData(false, CopyArrives.AfterTheAbort)] // the owner's own node, not a web wallet's coordinator
        [InlineData(true, CopyArrives.WhileTheAbortArrives)]
        [InlineData(true, CopyArrives.BeforeTheAbort)]
        public async Task AStartRefusedForTheFee_AndGivenUp_LeavesThePlaceToTheNextOne(bool webWallet, CopyArrives copyArrives)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            using var steps = new StartSteps();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            EveryPlaceTaken();
            var (refused, sign) = NextStart(webWallet, owner);
            var (refusedStatus, refusedBody) = await TryStart(server, StartedFrom, refused);
            Assert.Equal(HttpStatusCode.TooManyRequests, refusedStatus);
            Assert.Contains(DkgPriorityFee.Marker, refusedBody);

            Task<(HttpStatusCode Status, string Body)>? copy = null;
            if (copyArrives != CopyArrives.AfterTheAbort) room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            if (copyArrives == CopyArrives.BeforeTheAbort) Assert.Equal(HttpStatusCode.OK, (await TryStart(server, ForwardedFrom, refused)).Status);
            if (copyArrives == CopyArrives.WhileTheAbortArrives)
            {
                steps.Hold("before-note", 1);
                copy = TryStart(server, ForwardedFrom, refused);
                await steps.Reached("before-note", 1);
            }
            var (abortStatus, abortBody) = await Abort(server, AbortOf(refused, sign));
            Assert.True(abortStatus == HttpStatusCode.OK, abortBody);
            room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            if (copy != null)
            {
                steps.Release("before-note", 1);
                Assert.Equal(HttpStatusCode.TooManyRequests, (await copy).Status);
            }

            var (copyStatus, copyBody) = await TryStart(server, ForwardedFrom, refused);
            Assert.Equal(HttpStatusCode.TooManyRequests, copyStatus);
            Assert.Contains(FrostSessionStorage.DkgStartUsedReason, copyBody);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(refused.SessionId));

            var (status, body) = await TryStart(server, StartedFrom, NextStart(webWallet, owner).Start);
            Assert.True(status == HttpStatusCode.OK, body);
        }

        /// <summary>
        /// The refused start is still taken when its coordinator asks it again a moment later, the fee now seen here; and used then, as
        /// any start taken. Past the time a coordinator's tries last it is not taken, with free places too.
        /// </summary>
        [Fact]
        public async Task AStartRefusedForTheFee_IsTakenWhenAskedAgain_ForAsLongAsItsCoordinatorAsks()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            EveryPlaceTaken();
            var start = NextStart(true, owner).Start;
            Assert.Equal(HttpStatusCode.TooManyRequests, (await TryStart(server, StartedFrom, start)).Status);
            room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            var (status, body) = await TryStart(server, StartedFrom, start);
            Assert.True(status == HttpStatusCode.OK, body);
            Assert.True(FrostSessionStorage.DkgStartWasSeen(start.SessionId, start.LeaderAddress));

            FrostSessionStorage.DKGSessions.Clear();
            var (stale, _) = NextStart(true, owner);
            FrostSessionStorage.NoteDkgStartAskedForFee(stale.SessionId, TimeUtil.GetTime() - FrostSessionStorage.DKG_FEE_ASKED_SECONDS - 1, stale.LeaderAddress, stale.CoordinatorAddress!);
            var (staleStatus, staleBody) = await TryStart(server, ForwardedFrom, stale);
            Assert.Equal(HttpStatusCode.TooManyRequests, staleStatus);
            Assert.Contains(FrostSessionStorage.DkgStartUsedReason, staleBody);
        }

        /// <summary>Only its own coordinator, or its leader, gives a refused start up; an abort of a start this validator does not know is not found (its leader's own is taken: <see cref="AStartEndedBeforeItWasKnownHere_IsNotTakenLater"/>).</summary>
        [Fact]
        public async Task ARefusedStart_IsGivenUpOnlyByTheKeysThatSignedIt()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            EveryPlaceTaken();
            var (start, itsCoordinator) = NextStart(true, owner);
            Assert.Equal(HttpStatusCode.NotFound, (await Abort(server, AbortOf(start, itsCoordinator))).Status);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await TryStart(server, StartedFrom, start)).Status);

            Assert.Equal(HttpStatusCode.Forbidden, (await Abort(server, AbortOf(start, m => SignedBy(Holder, m)))).Status);
            var named = AbortOf(start, m => SignedBy(owner, m)).Replace(owner.Address, Holder.Address);
            Assert.Equal(HttpStatusCode.NotFound, (await Abort(server, named)).Status);
            Assert.False(FrostSessionStorage.DkgStartWasSeen(start.SessionId, start.LeaderAddress));

            Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, m => SignedBy(owner, m)))).Status);
            Assert.True(FrostSessionStorage.DkgStartWasSeen(start.SessionId, start.LeaderAddress));
        }

        /// <summary>A web wallet's delegated start under a plain id, as wallets that do not tag their ids send it, below the signed-start height.</summary>
        private (FrostDKGStartRequest Start, FrostCoordinatorKey Coordinator) PlainIdStart(V owner)
        {
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var coordinator = FrostCoordinatorKeys.NewFor(uid)!;
            return (DelegatedStart(uid, owner, coordinator), coordinator);
        }

        /// <summary>
        /// A plain id names no leader, so another can start its own ceremony under an owner's. That one's refusal, and its giving up,
        /// neither use the owner's start up, nor end the owner's ceremony, nor stand in for the owner's own refusal.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnothersRefusedStartUnderTheSameId_LeavesTheOwnersAlone(bool ownerPaidAlready)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: false);
            using var checks = new CountedChecks();
            var (owner, other) = (Signers[3], FundedKey());
            using var room = new FewPlaces(owner.Address) { Paid = ownerPaidAlready ? FrostSessionStorage.DkgPriorityFeePerPlace : 0M };
            EveryPlaceTaken();
            var (start, coordinator) = PlainIdStart(owner);
            var others = UnsignedStart(start.SessionId, FrostDkgAttestation.NewContractUid(other.Address), other);
            others.Network = ConsensusMessageFormatter.NetworkName;
            others.BodySignature = SignedBy(other, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(others)));
            Assert.Contains(DkgPriorityFee.Marker, (await TryStart(server, ForwardedFrom, others)).Body);
            async Task TheOtherGivesUp() => Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(others, m => SignedBy(other, m)))).Status);
            await TheOtherGivesUp();

            var (status, body) = await TryStart(server, StartedFrom, start);
            if (ownerPaidAlready)
            {
                Assert.True(status == HttpStatusCode.OK, body);
                await TheOtherGivesUp();
                Assert.False(FrostSessionStorage.DKGSessions[start.SessionId].IsAborted);
                return;
            }
            Assert.Contains(DkgPriorityFee.Marker, body);
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, coordinator.Sign))).Status);
            room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            Assert.Contains(FrostSessionStorage.DkgStartUsedReason, (await TryStart(server, ForwardedFrom, start)).Body);
            (status, body) = await TryStart(server, StartedFrom, PlainIdStart(owner).Start);
            Assert.True(status == HttpStatusCode.OK, body);
        }

        /// <summary>
        /// A place comes free after the refusal, and a copy of the start without its coordinator's signature opens the ceremony there. The
        /// coordinator's abort ends it, and the owner's one fee is enough for its next start.
        /// </summary>
        [Fact]
        public async Task ACopyWithoutTheCoordinatorsSignature_IsGivenUpWithTheRefusedStart()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: false);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            var others = EveryPlaceTaken();
            var (start, coordinator) = PlainIdStart(owner);
            Assert.Contains(DkgPriorityFee.Marker, (await TryStart(server, StartedFrom, start)).Body);
            Assert.True(FrostSessionStorage.AbortDkg(others[0]));
            var copy = JsonConvert.DeserializeObject<FrostDKGStartRequest>(JsonConvert.SerializeObject(start))!;
            copy.CoordinatorAddress = copy.DelegationSignature = copy.BodySignature = null;
            var (copyStatus, copyBody) = await TryStart(server, ForwardedFrom, copy);
            Assert.True(copyStatus == HttpStatusCode.OK, copyBody);

            Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, coordinator.Sign))).Status);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(start.SessionId));
            UnderWayFrom("203.0.200.5");                                            // the place it left is taken by another
            room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            var (status, body) = await TryStart(server, StartedFrom, PlainIdStart(owner).Start);
            Assert.True(status == HttpStatusCode.OK, body);
        }

        /// <summary>
        /// The whole of it: an owner's node runs a creation, one validator (this node's own FROST server) is full and asks for the fee, and
        /// as the fee is mined a participant sends that validator the first start again. The rerun is taken there.
        /// </summary>
        [Fact]
        public async Task ACoordinatorThatPaid_IsTakenAtTheValidatorThatAskedForTheFee_ThoughItsFirstStartWasSentOn()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            AccountData.GetAccounts().InsertSafe(new Account { Address = owner.Address, PublicKey = owner.Pub, PrivateKey = owner.Key.secret.ToString("x") });
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            EveryPlaceTaken();
            var full = Globals.ValidatorAddress;
            var validators = Signers.Select((s, i) => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = $"45.33.{i}.7", FrostPublicKey = s.Pub }).ToList();
            var fullIp = validators.Single(v => v.ValidatorAddress == full).IPAddress;
            var starts = new List<(string Body, HttpStatusCode Status)>();
            var aborts = 0;
            (HttpStatusCode Status, string Body) copy = default;

            var prior = FrostMPCService.SigningHttpForTests;
            FrostMPCService.SigningHttpForTests = new HttpClient(new Handler(async request =>
            {
                HttpResponseMessage Answer(HttpStatusCode status, string text) => new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
                var path = request.RequestUri!.AbsolutePath;
                // Every other validator joins, and gives no commitment: the ceremony is not run further than its second start.
                if (request.RequestUri.Host != fullIp) return path == "/frost/dkg/start" ? Answer(HttpStatusCode.OK, "{\"Success\":true}") : Answer(HttpStatusCode.NotFound, "{}");
                if (path == "/frost/dkg/abort" && ++aborts == 1) return Answer(HttpStatusCode.TooManyRequests, "{}"); // busy a moment: asked again
                var sent = request.Content == null ? null : await request.Content.ReadAsStringAsync();
                var (status, body) = await SendFrom(server, StartedFrom, request.Method.Method, path, body: sent);
                if (path == "/frost/dkg/start") starts.Add((sent!, status));
                return Answer(status, body);
            })) { Timeout = TimeSpan.FromSeconds(30) };
            var paid = 0;
            try
            {
                await FrostMPCService.CoordinateDKGCeremony(FrostDkgAttestation.NewContractUid(owner.Address), owner.Address, validators, 51,
                    participantShortfall: n => n >= validators.Count ? null : $"Only {n} validator(s) are reachable",
                    payPriorityFee: async () =>
                    {
                        paid++;
                        room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace; // mined
                        copy = await SendFrom(server, ForwardedFrom, "POST", "/frost/dkg/start", body: starts[0].Body);
                        return true;
                    });
            }
            finally { FrostMPCService.SigningHttpForTests = prior; }

            Assert.Equal(1, paid);
            Assert.Equal(HttpStatusCode.TooManyRequests, copy.Status);
            Assert.Contains(FrostSessionStorage.DkgStartUsedReason, copy.Body);
            var last = starts.Last();
            Assert.NotEqual(starts[0].Body, last.Body);
            Assert.Equal(HttpStatusCode.OK, last.Status);
        }

        /// <summary>
        /// A validator (this node's own FROST server) refuses the start for a reason no fee answers: the ceremonies one network may have
        /// there or one leader may, the age of the owner's signature, a full room for a start its owner signed alone. The coordinator asks again for two
        /// minutes, or as often as the owner signed, or for as long as it waits for a place of its network's (here no time at all), and pays nothing.
        /// Once the owner's signature is too old for any validator, it asks once more only.
        /// </summary>
        [Theory]
        [InlineData("its network's ceremonies")]
        [InlineData("its leader's ceremonies")]
        [InlineData("an old signature")]
        [InlineData("a full room, signed alone")]
        [InlineData("a key under the ceremony's name")]
        public async Task AStartRefusedForWhatNoFeeAnswers_IsNotPaidFor(string why)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: false);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            AccountData.GetAccounts().InsertSafe(new Account { Address = owner.Address, PublicKey = owner.Pub, PrivateKey = owner.Key.secret.ToString("x") });
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            var (full, uid) = (Globals.ValidatorAddress, FrostDkgAttestation.NewContractUid(owner.Address));
            var hasAKey = why.StartsWith("a key");
            if (why.StartsWith("its network")) for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE; i++) UnderWayFrom(StartedFrom);
            if (why.StartsWith("its leader"))
                for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER; i++) UnderWayFrom("203.0.113.5").LeaderAddress = owner.Address;
            if (why.StartsWith("a full")) EveryPlaceTaken();
            if (hasAKey) FrostValidatorKeyStore.SaveKeyPackage(new FrostValidatorKeyStore { SmartContractUID = uid, ValidatorAddress = full, KeyPackage = "{}", PubkeyPackage = "{}", GroupPublicKey = "aa" });
            var at = TimeUtil.GetTime() - (why.StartsWith("an old") ? FrostSessionStorage.DKG_START_MAX_AGE_SECONDS + 60 : 0);
            var auths = why.StartsWith("an old") || why.StartsWith("a full") ? Enumerable.Range(0, 6).Select(_ => FrostDkgLeaderAuth.NewSessionId(owner.Address)).Select(id =>
                new PreSignedLeaderAuth { SessionId = id, StartTimestamp = at, StartSignature = SignedBy(owner, $"{id}.{owner.Address}.{at}") }).ToList() : null;
            var validators = Signers.Select((s, i) => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = $"45.33.{i}.7", FrostPublicKey = s.Pub }).ToList();
            var fullIp = validators.Single(v => v.ValidatorAddress == full).IPAddress;
            var answers = new List<(HttpStatusCode Status, string Body)>();
            var prior = FrostMPCService.SigningHttpForTests;
            FrostMPCService.SigningHttpForTests = new HttpClient(new Handler(async request =>
            {
                HttpResponseMessage Answer(HttpStatusCode status, string text) => new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
                var path = request.RequestUri!.AbsolutePath;
                if (request.RequestUri.Host != fullIp) return path == "/frost/dkg/start" ? Answer(HttpStatusCode.OK, "{\"Success\":true}") : Answer(HttpStatusCode.NotFound, "{}");
                var (status, body) = await SendFrom(server, StartedFrom, request.Method.Method, path, body: request.Content == null ? null : await request.Content.ReadAsStringAsync());
                if (path == "/frost/dkg/start") answers.Add((status, body));
                return Answer(status, body);
            })) { Timeout = TimeSpan.FromSeconds(30) };
            FrostMPCService.UnshownDkgFailures.Clear();
            using var waits = new Waits();
            var (paid, attempts) = (0, 0);
            try
            {
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, validators, 51, preSignedAuths: auths,
                    participantShortfall: n => n >= validators.Count ? null : $"Only {n} validator(s) are reachable",
                    payPriorityFee: () => { paid++; room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace; return Task.FromResult(true); });
                Assert.Null(run.Result);
                Assert.Contains(full, run.Excluded.Keys);
                attempts = run.Attempts;
            }
            finally
            {
                FrostMPCService.SigningHttpForTests = prior;
                FrostMPCService.UnshownDkgFailures.Clear();
            }
            Assert.Equal(0, paid);
            Assert.All(answers, a => Assert.True(a.Status == (hasAKey ? HttpStatusCode.Conflict : HttpStatusCode.TooManyRequests) && !a.Body.Contains(DkgPriorityFee.Marker), a.Body));
            if (why.StartsWith("its network")) Assert.True(attempts > 2 && waits.Seconds >= FrostMPCService.WaitForPlacesSeconds - 1, $"{attempts} attempts in {waits.Seconds} s");
            else Assert.Equal(hasAKey ? (1, 0) : why.StartsWith("an old") ? (2, 0) : auths != null ? (6, 40) : (8, 120), (attempts, waits.Seconds));
        }

        /// <summary>
        /// Any answer a validator gives to the start, or that it has no room or is busy to the end of the time its tries have, is not
        /// counted towards leaving it out of later ceremonies: others can bring each about. Giving no answer at all is.
        /// </summary>
        [Theory]
        [InlineData("/frost/dkg/start", 409, false)]
        [InlineData("/frost/dkg/start", 403, false)]
        [InlineData("/frost/dkg/start", 500, false)]
        [InlineData("/frost/dkg/start", 429, false)]
        [InlineData("/frost/dkg/start", 503, false)]
        [InlineData("/frost/dkg/round1/", 429, false)]
        [InlineData("/frost/dkg/round1/", 503, false)]
        [InlineData("/frost/dkg/start", 0, true)]
        [InlineData("/frost/dkg/round1/", 0, true)]
        public async Task WhatAValidatorAnswers_IsNotHeldAgainstIt_ButGivingNoAnswerIs(string step, int code, bool counted)
        {
            using var server = await ParticipantServer();                                 // the validators' keys, as the registry has them
            using var gate = Gate(atTheHeight: true);
            var (owner, asked) = (Signers[3], Signers[0].Address);
            AccountData.GetAccounts().InsertSafe(new Account { Address = owner.Address, PublicKey = owner.Pub, PrivateKey = owner.Key.secret.ToString("x") });
            var validators = Signers.Select((s, i) => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = $"45.33.{i}.7", FrostPublicKey = s.Pub }).ToList();
            var prior = FrostMPCService.SigningHttpForTests;
            FrostMPCService.SigningHttpForTests = new HttpClient(new Handler(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (request.RequestUri.Host == "45.33.0.7" && path.StartsWith(step))
                    return code == 0 ? throw new TaskCanceledException() : Task.FromResult(new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent("{\"Success\":false}") });
                var by = validators.Single(v => v.IPAddress == request.RequestUri.Host).ValidatorAddress;                          // the others take part
                var answer = JsonConvert.SerializeObject(new { Success = true, SessionId = path.Split('/').Last(), Commitments = new Dictionary<string, string> { [by] = "{}" } });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) });
            })) { Timeout = TimeSpan.FromSeconds(3) };                                    // asked twice, two seconds apart, and cut off before the third
            FrostMPCService.UnshownDkgFailures.Clear();
            var turns = 0;
            try
            {
                var run = await FrostMPCService.CoordinateDKGCeremony(FrostDkgAttestation.NewContractUid(owner.Address), owner.Address, validators, 51,
                    participantShortfall: n => n >= validators.Count - 1 ? null : $"Only {n} validator(s) are reachable", payPriorityFee: () => Task.FromResult(false),
                    stillWanted: () => ++turns == 1);                                 // one attempt tells
                Assert.Equal((asked, 1), (Assert.Single(run.Excluded.Keys), run.Attempts));
                Assert.Equal(counted, FrostMPCService.UnshownDkgFailures.ContainsKey(asked));
            }
            finally
            {
                FrostMPCService.SigningHttpForTests = prior;
                FrostMPCService.UnshownDkgFailures.Clear();
            }
        }

        /// <summary>
        /// Once the fee is paid, a validator that takes the start and has no room for the ceremony after it is asked once more, and dropped then.
        /// One that refuses the start is asked in every attempt left (FrostDkgSittingOutTests): that takes seconds.
        /// </summary>
        [Fact]
        public async Task OnceTheFeeIsPaid_AValidatorWithoutRoomAfterItTookTheStart_IsAskedOnceMoreOnly()
        {
            using var server = await ParticipantServer();                                 // the validators' keys, as the registry has them
            using var gate = Gate(atTheHeight: true);
            var (owner, uid, paid) = (Signers[3], FrostDkgAttestation.NewContractUid(Signers[3].Address), 0);
            var validators = Signers.Select((s, i) => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = $"45.33.{i}.7", FrostPublicKey = s.Pub }).ToList();
            var prior = FrostMPCService.SigningHttpForTests;
            FrostMPCService.SigningHttpForTests = new HttpClient(new Handler(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                HttpResponseMessage Busy(string says) => new(HttpStatusCode.TooManyRequests) { Content = new StringContent(says) };
                if (path == "/frost/dkg/start" && paid == 0) return Task.FromResult(Busy(DkgPriorityFee.Marker));
                if (request.RequestUri.Host == "45.33.0.7" && path.StartsWith("/frost/dkg/round1/")) return Task.FromResult(Busy("{\"Success\":false}"));
                var by = validators.Single(v => v.IPAddress == request.RequestUri.Host).ValidatorAddress;                          // the others take part
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(new { Success = true, SessionId = path.Split('/').Last(), Commitments = new Dictionary<string, string> { [by] = "{}" } })) };
                response.Headers.Add(KeptDkgPlace.Header, "1");
                return Task.FromResult(response);
            })) { Timeout = TimeSpan.FromSeconds(30) };
            FrostMPCService.RecentDkgFailures.Clear();
            try
            {
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, validators, 51, preSignedAuths: Attempts(owner, uid, 8),
                    participantShortfall: n => n >= validators.Count ? null : $"Only {n} validator(s) are reachable", payPriorityFee: () => Task.FromResult(++paid == 1));
                Assert.Null(run.Result);
                Assert.True((3, 1) == (run.Attempts, paid), $"{run.Attempts} attempts, paid {paid}: {run.Error} {string.Join("; ", run.Excluded.Values)}");
                Assert.Contains("had no room left", Assert.Single(run.Excluded).Value);
            }
            finally
            {
                FrostMPCService.SigningHttpForTests = prior;
                FrostMPCService.RecentDkgFailures.Clear();
            }
        }

        /// <summary>
        /// A participant sends on, to a full validator, starts of an owner's attempts that the validator sat out. It could never take one of
        /// them, and they pushed out the refused starts of the owner's that do name it: then a copy of one had the place its fee was paid for.
        /// </summary>
        [Fact]
        public async Task StartsThatDoNotNameThisValidator_LeaveTheRefusedOnesThatDoKnown()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            EveryPlaceTaken();
            var (first, sign) = NextStart(false, owner);
            Assert.Contains(DkgPriorityFee.Marker, (await TryStart(server, StartedFrom, first)).Body);
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(first, sign))).Status);
            for (var i = 0; i <= FrostSessionStorage.MaxDkgStartsAskedForFeePerLeader; i++)
            {
                var (without, _) = NextStart(false, owner);
                without.ParticipantAddresses = Signers.Select(s => s.Address).Where(a => a != Globals.ValidatorAddress).ToList();
                without.BodySignature = SignedBy(owner, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(without)));
                checks.Now += 60_000;
                Assert.Equal(HttpStatusCode.TooManyRequests, (await TryStart(server, ForwardedFrom, without)).Status);
            }
            Assert.Equal(1, FrostSessionStorage.DkgStartsAskedForFeeCount);
            room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            Assert.Contains(FrostSessionStorage.DkgStartUsedReason, (await TryStart(server, ForwardedFrom, first)).Body);
        }

        /// <summary>
        /// A creation that paid nothing has a validator's last free place, and a leader that paid takes it. The coordinator, answered "no
        /// such session", dropped that validator as one that gave no commitment, and the creation ended with its fee never sent. It asks
        /// the validator again now, is told of the fee, pays it once, and has its place.
        /// </summary>
        [Fact]
        public async Task ACreationWhosePlaceWentToALeaderThatPaid_IsAskedForTheFee_AndTakenOnceItPaid()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, rival) = (Signers[3], FundedKey());
            AccountData.GetAccounts().InsertSafe(new Account { Address = owner.Address, PublicKey = owner.Pub, PrivateKey = owner.Key.secret.ToString("x") });
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            var paidBy = new Dictionary<string, decimal> { [rival.Address] = FrostSessionStorage.DkgPriorityFeePerPlace };
            FrostSessionStorage.TicketFeesForTests = a => paidBy.TryGetValue(a, out var fee) ? fee : 0M;
            var others = EveryPlaceTaken();
            var holdsMore = FundedKey(10_000_000M).Address;
            foreach (var s in others) s.LeaderAddress = holdsMore;                       // the owner's place ranks lowest here
            Assert.True(FrostSessionStorage.AbortDkg(others[0]));                        // one place is free
            var full = Globals.ValidatorAddress;
            var validators = Signers.Select((s, i) => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = $"45.33.{i}.7", FrostPublicKey = s.Pub }).ToList();
            var byHost = validators.ToDictionary(v => v.IPAddress, v => v.ValidatorAddress);
            var starts = new List<(string Body, HttpStatusCode Status, string Answer)>();
            var reads = new List<HttpStatusCode>();

            var prior = FrostMPCService.SigningHttpForTests;
            FrostMPCService.SigningHttpForTests = new HttpClient(new Handler(async request =>
            {
                HttpResponseMessage Answer(HttpStatusCode status, string text) => new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
                var path = request.RequestUri!.AbsolutePath;
                var validator = byHost[request.RequestUri.Host];
                if (validator != full)
                    return Answer(HttpStatusCode.OK, path.StartsWith("/frost/dkg/round1/")
                        ? JsonConvert.SerializeObject(new { Success = true, SessionId = path.Split('/').Last(), Commitments = new Dictionary<string, string> { [validator] = "given" } }) : "{\"Success\":true}");
                var sent = request.Content == null ? null : await request.Content.ReadAsStringAsync();
                if (path.StartsWith("/frost/dkg/round1/") && reads.Count == 0)
                {
                    var (taken, why) = await TryStart(server, ForwardedFrom, NextStart(false, rival).Start);
                    Assert.True(taken == HttpStatusCode.OK, why);
                }
                var (status, body) = await SendFrom(server, StartedFrom, request.Method.Method, path,
                    headers => { foreach (var h in request.Headers) headers[h.Key] = h.Value.ToArray(); }, sent);
                if (path == "/frost/dkg/start") starts.Add((sent!, status, body));
                if (path.StartsWith("/frost/dkg/round1/")) reads.Add(status);
                return Answer(status, body);
            })) { Timeout = TimeSpan.FromSeconds(30) };
            var paid = 0;
            try
            {
                await FrostMPCService.CoordinateDKGCeremony(FrostDkgAttestation.NewContractUid(owner.Address), owner.Address, validators, 51,
                    participantShortfall: n => n >= validators.Count ? null : $"Only {n} validator(s) are reachable",
                    payPriorityFee: () => { paid++; paidBy[owner.Address] = FrostSessionStorage.DkgPriorityFeePerPlace; return Task.FromResult(true); },
                    stillWanted: () => reads.Count < 2);
            }
            finally
            {
                FrostMPCService.SigningHttpForTests = prior;
                FrostMPCService.RecentDkgFailures.Clear();
            }

            Assert.Equal(1, paid);
            Assert.Equal(new[] { HttpStatusCode.NotFound, HttpStatusCode.OK }, reads);           // its place taken, and then its own
            var byStart = starts.GroupBy(s => s.Body).Select(g => g.Last()).ToList();
            Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.TooManyRequests, HttpStatusCode.OK }, byStart.Select(s => s.Status));
            Assert.Contains(DkgPriorityFee.Marker, byStart[1].Answer);
        }

        /// <summary>
        /// A set or batch for a ceremony whose place was taken is told from a refusal at any length: a long one is refused for its length
        /// before the ceremony is looked for, and the validator was dropped as one that failed (from about 40 participants for a set).
        /// </summary>
        [Theory]
        [InlineData("round2", 60_000, HttpStatusCode.NotFound)]
        [InlineData("round2", 70_000, HttpStatusCode.RequestEntityTooLarge)]
        [InlineData("shares", 60_000, HttpStatusCode.NotFound)]
        [InlineData("shares", 90_000, HttpStatusCode.RequestEntityTooLarge)]
        public async Task ABodyForACeremonyWhosePlaceWasTaken_SaysThereWasNoRoom_AtAnyLength(string route, int length, HttpStatusCode answer)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            Assert.True(FrostSessionStorage.EvictDkg(FrostSessionStorage.DKGSessions[id])); // its place taken, as SettleDkgPlace does
            var (status, _) = await SendRound(server, route, id, "{\"x\":\"" + new string('a', length) + "\"}");
            Assert.Equal(answer, status);
            Assert.True(FrostMPCService.HadNoRoom(status, started: true));
            Assert.False(FrostMPCService.HadNoRoom(status, started: false)); // for a start it is a refusal
        }

        public enum FloodOfRefusedStarts { OneStartEach, SixtyStartsEach, FilledBefore_AndAFewAfter, FilledByThoseThatHoldMore_ThenOneThatHoldsLess }

        /// <summary>
        /// Leaders that hold what a ceremony's leader must, and no more, or more than the owner but not for each start, fill the room
        /// the refused starts are kept in, with one start each or with many, after the owner's was refused or before. The owner's went: then a copy of it had the place its fee was
        /// paid for, and its next start was asked for a second fee. They push out their own, whoever sent the owner's start on, and
        /// from whichever network. Where all others hold more, one that holds less than the owner does not have its start kept.
        /// </summary>
        [Theory]
        [InlineData(FloodOfRefusedStarts.OneStartEach, false)]
        [InlineData(FloodOfRefusedStarts.OneStartEach, true)]
        [InlineData(FloodOfRefusedStarts.SixtyStartsEach, false)]
        [InlineData(FloodOfRefusedStarts.SixtyStartsEach, true)]
        [InlineData(FloodOfRefusedStarts.FilledBefore_AndAFewAfter, true)]
        [InlineData(FloodOfRefusedStarts.FilledByThoseThatHoldMore_ThenOneThatHoldsLess, true)]
        public async Task LeadersThatHoldLittle_LeaveTheOwnersRefusedStartsKnown(FloodOfRefusedStarts how, bool sentOnFirst)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            EveryPlaceTaken();
            var now = TimeUtil.GetTime();
            var flood = 0;
            var each = how is FloodOfRefusedStarts.OneStartEach or FloodOfRefusedStarts.FilledByThoseThatHoldMore_ThenOneThatHoldsLess ? 1 : 60;
            var holds = how == FloodOfRefusedStarts.SixtyStartsEach ? 10 * StateData.GetSpecificAccountStateTrei(owner.Address)!.Balance : FrostSessionStorage.MinDkgLeaderBalance;
            void Flood(int more) { for (var i = 0; i < more; i++, flood++) FrostSessionStorage.NoteDkgStartAskedForFee(Guid.NewGuid().ToString(), now, "xFlood" + flood / each, "xFlood", holds); }
            if (how == FloodOfRefusedStarts.FilledBefore_AndAFewAfter) Flood(FrostSessionStorage.MaxDkgStartsAskedForFee);

            var refused = new List<FrostDKGStartRequest>();
            for (var i = 0; i < 3; i++)
            {
                var (start, sign) = NextStart(false, owner);
                refused.Add(start);
                if (sentOnFirst) Assert.Contains(DkgPriorityFee.Marker, (await TryStart(server, ForwardedFrom, start)).Body);
                Assert.Contains(DkgPriorityFee.Marker, (await TryStart(server, StartedFrom, start)).Body);
                Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(start, sign))).Status);
            }
            if (how == FloodOfRefusedStarts.FilledByThoseThatHoldMore_ThenOneThatHoldsLess)
            {
                (var little, holds) = (holds, 10 * StateData.GetSpecificAccountStateTrei(owner.Address)!.Balance);
                Flood(FrostSessionStorage.MaxDkgStartsAskedForFee - FrostSessionStorage.DkgStartsAskedForFeeCount);
                holds = little;
                Flood(1);
            }
            else Flood(how == FloodOfRefusedStarts.FilledBefore_AndAFewAfter ? 250 : FrostSessionStorage.MaxDkgStartsAskedForFee + 1);
            Assert.Equal(FrostSessionStorage.MaxDkgStartsAskedForFee, FrostSessionStorage.DkgStartsAskedForFeeCount);

            room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
            foreach (var start in refused) Assert.Contains(FrostSessionStorage.DkgStartUsedReason, (await TryStart(server, ForwardedFrom, start)).Body);
            var (taken, why) = await TryStart(server, StartedFrom, NextStart(false, owner).Start);
            Assert.True(taken == HttpStatusCode.OK, why);
        }

        /// <summary>
        /// A start refused because its network has as many ceremonies here as it may is remembered as one refused for the fee is: the
        /// coordinator comes back with a new one, and a copy of the first, sent on from elsewhere, had the place its fee was paid for.
        /// </summary>
        [Fact]
        public async Task AStartRefusedForItsNetworksPlaces_IsNotTakenFromAnother_OnceGivenUp()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using var room = new FewPlaces(owner.Address);                                   // paid for one place
            var held = EveryPlaceTaken();
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_SOURCE; i++) held[i].SourceIp = NetworkOf(StartedFrom);
            var (first, sign) = NextStart(false, owner);
            var (status, body) = await TryStart(server, StartedFrom, first);
            Assert.True(status == HttpStatusCode.TooManyRequests && body.Contains("from this network"), body);
            Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(first, sign))).Status);
            Assert.Contains(FrostSessionStorage.DkgStartUsedReason, (await TryStart(server, ForwardedFrom, first)).Body);
            foreach (var s in held) s.SourceIp = "203.0.99.0/24";                             // the network's places come free
            var (next, why) = await TryStart(server, StartedFrom, NextStart(false, owner).Start);
            Assert.True(next == HttpStatusCode.OK, why);
        }

        /// <summary>
        /// A refused start costs its sender no place and no fee, and each was kept for an hour, for as many leaders as asked. One leader's
        /// are kept to its last few and all of them to a limit, and neither its own nor others' use up what another leader needs: the
        /// owner's refused start is still known after the flood, its copy is not taken, and its next start is.
        /// </summary>
        [Fact]
        public async Task RefusedStarts_AreKeptToALimit_AndAFloodOfThemLeavesTheOwnersKnown()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var (owner, asksOften) = (Signers[3], FundedKey());
            using var room = new FewPlaces(owner.Address) { Paid = 0M };
            EveryPlaceTaken();
            var (perLeader, prior) = (FrostSessionStorage.MaxDkgStartsAskedForFeePerLeader, FrostSessionStorage.MaxDkgStartsAskedForFee);
            Assert.True(perLeader >= FrostMPCService.MaxCreationAttempts(512), "a creation's own later starts push out its earlier ones");
            FrostSessionStorage.MaxDkgStartsAskedForFee = 300;
            try
            {
                var (refused, sign) = NextStart(false, owner);
                Assert.Contains(DkgPriorityFee.Marker, (await TryStart(server, StartedFrom, refused)).Body);
                Assert.Equal(1, FrostSessionStorage.DkgStartsAskedForFeeCount);

                var asked = new List<FrostDKGStartRequest>();
                for (var i = 0; i < perLeader + 3; i++)
                {
                    asked.Add(NextStart(false, asksOften).Start);
                    var (status, body) = await TryStart(server, ForwardedFrom, asked[^1]);
                    Assert.True(status == HttpStatusCode.TooManyRequests && body.Contains(DkgPriorityFee.Marker), body); // the same answer each time
                }
                Assert.Equal(1 + perLeader, FrostSessionStorage.DkgStartsAskedForFeeCount);
                Assert.Empty(FrostSessionStorage.SignersOfDkgStartAskedForFee(asked[2].SessionId, asksOften.Address));
                Assert.Single(FrostSessionStorage.SignersOfDkgStartAskedForFee(asked[3].SessionId, asksOften.Address));
                Assert.Equal(0, FrostSessionStorage.SeenDkgStartCount);                                  // none of them a start it made here

                var now = TimeUtil.GetTime();
                for (var i = 0; i < 5_000; i++)
                {
                    FrostSessionStorage.NoteDkgStartAskedForFee(Guid.NewGuid().ToString(), now, "xFlood" + i % 100, "xFlood");
                    // As the node's timer: a log this long is moved, and one longer yet would have starts refused.
                    if (i % 500 == 499) Assert.Null(StoreCheckpoint.Try(DbContext.DB_vBTC, TimeSpan.FromSeconds(60)));
                }
                Assert.Equal(300, FrostSessionStorage.DkgStartsAskedForFeeCount);

                Assert.Equal(HttpStatusCode.OK, (await Abort(server, AbortOf(refused, sign))).Status);
                room.Paid = FrostSessionStorage.DkgPriorityFeePerPlace;
                Assert.Contains(FrostSessionStorage.DkgStartUsedReason, (await TryStart(server, ForwardedFrom, refused)).Body);
                var (taken, why) = await TryStart(server, StartedFrom, NextStart(false, owner).Start);
                Assert.True(taken == HttpStatusCode.OK, why);

                // Past their time they go as the next is refused.
                FrostSessionStorage.NoteDkgStartAskedForFee("later", now + 2 * FrostSessionStorage.DKG_START_MAX_AGE_SECONDS + 5, "xLater", "xLater");
                Assert.Equal(1, FrostSessionStorage.DkgStartsAskedForFeeCount);
            }
            finally
            {
                FrostSessionStorage.MaxDkgStartsAskedForFee = prior;
                FrostSessionStorage.ForgetDkgStarts();
            }
        }
    }
}
