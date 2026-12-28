using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// TM-K1: from CeremonyStartSignedHeight every key ceremony's start names its network and is signed in full, by its
    /// leader or by the single-use coordinator key a web wallet's owner delegated to; its Round 2 set and share batches are
    /// taken only with that signer's signature. Driven through the participant's start and Round 2 routes and the raw
    /// creation route.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private sealed class SignedStartsFrom : IDisposable
        {
            private readonly long _prior = Globals.CeremonyStartSignedHeight;
            public SignedStartsFrom(long height) { Globals.CeremonyStartSignedHeight = height; }
            public void Dispose() => Globals.CeremonyStartSignedHeight = _prior;
        }

        /// <summary>A web wallet's creation from the height: the owner's delegation and the coordinator's signature over the whole start.</summary>
        private FrostDKGStartRequest DelegatedStart(string uid, V owner, FrostCoordinatorKey coordinator, string? delegatedUid = null, string? sessionId = null)
        {
            var start = UnsignedStart(sessionId ?? Guid.NewGuid().ToString(), uid, owner);
            start.Network = ConsensusMessageFormatter.NetworkName;
            start.CoordinatorAddress = coordinator.Address;
            start.DelegationSignature = SignedBy(owner, FrostDkgLeaderAuth.DelegationMessage(start.Network, delegatedUid ?? uid, coordinator.Address));
            start.BodySignature = coordinator.Sign(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
            return start;
        }

        [Fact]
        public async Task FromTheHeight_AStartNamesItsNetwork_AndIsSignedInFull()
        {
            var client = await Participant();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            var uid = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid();

            var (unsignedStatus, unsignedBody) = await Post(client, UnsignedStart(Guid.NewGuid().ToString(), uid, Leader));   // a web wallet's old start
            Assert.Equal(HttpStatusCode.Forbidden, unsignedStatus);
            Assert.Contains("names its network", unsignedBody);

            var noNetwork = LeadersStart(VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid());
            Assert.Contains("names its network", (await Post(client, noNetwork)).Body);

            var otherNetwork = LeadersStart(VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid());
            otherNetwork.Network = "testnet-elsewhere";
            otherNetwork.BodySignature = SignedBy(Leader, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(otherNetwork)));
            Assert.Contains("names its network", (await Post(client, otherNetwork)).Body);

            var signed = LeadersStart(VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid());
            signed.Network = ConsensusMessageFormatter.NetworkName;
            signed.BodySignature = SignedBy(Leader, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(signed)));
            var (status, body) = await Post(client, signed);
            Assert.True(status == HttpStatusCode.OK, body);
            Assert.Equal(Leader.Address, FrostSessionStorage.DKGSessions[signed.SessionId].ContentSigner);

            // The start's hash covers its network: the same signature on a copy naming another network does not verify.
            Assert.NotEqual(FrostDkgLeaderAuth.StartBodyHash(signed), FrostDkgLeaderAuth.StartBodyHash(otherNetwork));
        }

        [Fact]
        public async Task AWebWalletsStart_IsSignedByTheCoordinatorItsOwnerDelegatedTo_AndItsRoundMessagesToo()
        {
            var client = await Participant();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            var owner = Holder;
            var uid = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid();
            var coordinator = FrostCoordinatorKeys.NewFor(uid);

            Assert.Contains("delegation", (await Post(client, DelegatedStart(uid, owner, coordinator, delegatedUid: "another-vault"))).Body);
            var forged = DelegatedStart(uid, owner, coordinator);
            forged.DelegationSignature = SignedBy(Leader, FrostDkgLeaderAuth.DelegationMessage(forged.Network, uid, coordinator.Address)); // not the owner
            Assert.Contains("delegation", (await Post(client, forged)).Body);

            var start = DelegatedStart(uid, owner, coordinator);
            var (status, body) = await Post(client, start);
            Assert.True(status == HttpStatusCode.OK, body);
            var session = FrostSessionStorage.DKGSessions[start.SessionId];
            Assert.True(session.LeaderSigned);
            Assert.Equal(coordinator.Address, session.ContentSigner);

            // Round 2: taken only with the coordinator's signature, not with none and not with the owner's.
            async Task<(HttpStatusCode, string)> Round2(string? signature)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"/frost/dkg/round2/{start.SessionId}") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                if (signature != null) request.Headers.TryAddWithoutValidation(FrostDkgLeaderAuth.ContentSignatureHeader, signature);
                var response = await client.SendAsync(request);
                return (response.StatusCode, await response.Content.ReadAsStringAsync());
            }
            Assert.Equal(HttpStatusCode.Forbidden, (await Round2(null)).Item1);
            Assert.Equal(HttpStatusCode.Forbidden, (await Round2(SignedBy(owner, FrostDkgLeaderAuth.ContentMessage("ROUND2", start.SessionId, "{}")))).Item1);
            Assert.NotEqual(HttpStatusCode.Forbidden, (await Round2(coordinator.Sign(FrostDkgLeaderAuth.ContentMessage("ROUND2", start.SessionId, "{}")))).Item1);
        }

        /// <summary>
        /// From the liveness height a web wallet's delegated attempt is timed by its coordinator (and signed with the whole
        /// start), the owner's signed time carried beside it: an attempt is aged on its own time, so attempts stalled one after
        /// another no longer use up what the owner signed for. A start aged on its own time is still refused, as is one whose
        /// owner's time was changed (the owner's signature and the coordinator's both cover it).
        /// </summary>
        [Fact]
        public async Task FromTheLivenessHeight_ADelegatedAttempt_IsAgedOnItsCoordinatorsTime()
        {
            var client = await Participant();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            var priorLiveness = Globals.CeremonyLivenessHeight;
            Globals.CeremonyLivenessHeight = Globals.LastBlock.Height + 1;
            try
            {
                var owner = Holder;
                var ownerTime = TimeUtil.GetTime() - 2_000;
                FrostDKGStartRequest Start(long? ownerTimestamp, long timestamp, long? claimedOwnerTimestamp = null)
                {
                    var uid = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid();
                    var coordinator = FrostCoordinatorKeys.NewFor(uid);
                    var start = UnsignedStart(Guid.NewGuid().ToString(), uid, owner, timestamp: ownerTimestamp ?? timestamp);
                    start.Timestamp = timestamp;
                    start.OwnerTimestamp = claimedOwnerTimestamp ?? ownerTimestamp;
                    start.Network = ConsensusMessageFormatter.NetworkName;
                    start.CoordinatorAddress = coordinator.Address;
                    start.DelegationSignature = SignedBy(owner, FrostDkgLeaderAuth.DelegationMessage(start.Network, uid, coordinator.Address));
                    start.BodySignature = coordinator.Sign(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                    return start;
                }

                var (status, body) = await Post(client, Start(ownerTime, TimeUtil.GetTime()));
                Assert.True(status == HttpStatusCode.OK, body);
                Assert.NotEqual(HttpStatusCode.OK, (await Post(client, Start(ownerTime, ownerTime))).Status);      // aged on its own time
                Assert.NotEqual(HttpStatusCode.OK, (await Post(client, Start(null, ownerTime))).Status);           // the old form: the owner's time
                Assert.NotEqual(HttpStatusCode.OK, (await Post(client, Start(ownerTime, TimeUtil.GetTime(), ownerTime + 1))).Status); // the owner's time changed
            }
            finally { Globals.CeremonyLivenessHeight = priorLiveness; }
        }

        /// <summary>
        /// The session ids the raw creation route gives a web wallet are its owner's from the height: another leader's signed
        /// start under one, reaching a participant first, is refused there and does not keep the id, and the owner's start
        /// is then taken. An untagged id, as the route gave before, was taken by whichever signed start came first.
        /// </summary>
        [Fact]
        public async Task AWebWalletsSessionId_IsItsOwners_FromTheHeight_SoAnotherLeaderCannotOpenItFirst()
        {
            var client = await Participant();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            var owner = Holder;

            var sessionId = VerifiedXCore.Bitcoin.Controllers.VBTCController.RawCeremonySessionId(owner.Address, Globals.LastBlock.Height + 1);
            Assert.True(FrostDkgLeaderAuth.IsTagged(sessionId));
            Assert.StartsWith(FrostDkgLeaderAuth.LeaderTag(owner.Address) + ":", sessionId);
            Assert.False(FrostDkgLeaderAuth.IsTagged(VerifiedXCore.Bitcoin.Controllers.VBTCController.RawCeremonySessionId(owner.Address, Globals.LastBlock.Height)));

            V other = Leader;
            FrostDKGStartRequest StartUnder(string id) // another funded leader's own start, signed in full, under the wallet's id
            {
                var t = TimeUtil.GetTime();
                var start = new FrostDKGStartRequest
                {
                    SessionId = id, SmartContractUID = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid(), LeaderAddress = other.Address, Timestamp = t,
                    LeaderSignature = SignedBy(other, $"{id}.{other.Address}.{t}"), Network = ConsensusMessageFormatter.NetworkName,
                    ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51,
                };
                start.BodySignature = SignedBy(other, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                return start;
            }
            FrostDKGStartRequest Owners(string id)
            {
                var uid = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid();
                return DelegatedStart(uid, owner, FrostCoordinatorKeys.NewFor(uid)!, sessionId: id);
            }

            var (firstStatus, firstBody) = await Post(client, StartUnder(sessionId));
            Assert.Equal(HttpStatusCode.Forbidden, firstStatus);
            Assert.Contains("belongs to another leader", firstBody);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(sessionId));
            var (status, body) = await Post(client, Owners(sessionId));
            Assert.True(status == HttpStatusCode.OK, body);

            // An untagged id opened first by another leader's signed start is refused to the owner: why the route tags them.
            var untagged = Guid.NewGuid().ToString();
            Assert.True((await Post(client, StartUnder(untagged))).Status == HttpStatusCode.OK);
            Assert.NotEqual(HttpStatusCode.OK, (await Post(client, Owners(untagged))).Status);
        }

        /// <summary>
        /// Below the height a web wallet's start signed by its owner alone is taken as before; one delegated to a coordinator
        /// is taken too, signed in full (its round messages then come from the coordinator only), and only with the owner's
        /// delegation naming that coordinator, for that vault and network.
        /// </summary>
        [Fact]
        public async Task BelowTheHeight_AStartByItsOwnerAlone_IsTakenAsBefore_AndADelegatedOneSignedInFull()
        {
            var client = await Participant();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1_000);
            var uid = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid();
            var (status, body) = await Post(client, UnsignedStart(Guid.NewGuid().ToString(), uid, Leader));   // a web wallet's creation, as today
            Assert.True(status == HttpStatusCode.OK, body);

            var delegatedUid = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid();
            var coordinator = FrostCoordinatorKeys.NewFor(delegatedUid)!;
            var forged = DelegatedStart(delegatedUid, Holder, coordinator);
            forged.DelegationSignature = SignedBy(Leader, FrostDkgLeaderAuth.DelegationMessage(forged.Network, delegatedUid, coordinator.Address)); // not the owner
            forged.BodySignature = coordinator.Sign(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(forged)));
            Assert.Contains("delegation", (await Post(client, forged)).Body);
            var noNetwork = DelegatedStart(delegatedUid, Holder, coordinator);
            noNetwork.Network = null;
            noNetwork.BodySignature = coordinator.Sign(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(noNetwork)));
            Assert.Contains("names its network", (await Post(client, noNetwork)).Body);
            var unsignedBody = DelegatedStart(delegatedUid, Holder, coordinator);
            unsignedBody.BodySignature = null;
            Assert.Contains("signed in full", (await Post(client, unsignedBody)).Body);

            var delegated = DelegatedStart(delegatedUid, Holder, coordinator);
            (status, body) = await Post(client, delegated);
            Assert.True(status == HttpStatusCode.OK, body);
            var session = FrostSessionStorage.DKGSessions[delegated.SessionId];
            Assert.True(session.LeaderSigned);
            Assert.Equal(coordinator.Address, session.ContentSigner);
        }

        /// <summary>
        /// A validator says on /health that it takes a delegated start below the height; the coordinator delegates a web
        /// wallet's ceremony there only when every participant says so, and runs it signed by the owner alone otherwise.
        /// </summary>
        [Fact]
        public async Task BelowTheHeight_ACeremonyIsDelegatedOnlyWhenEveryParticipantSaysItTakesIt()
        {
            var client = await Participant();
            var health = await (await client.GetAsync("/health")).Content.ReadAsStringAsync();
            Assert.True(VerifiedXCore.Bitcoin.Services.FrostMPCService.TakesDelegatedStarts(health), health);
            Assert.False(VerifiedXCore.Bitcoin.Services.FrostMPCService.TakesDelegatedStarts("{\"Success\":true,\"Message\":\"FROST Validator Online\"}"));

            var key = FrostCoordinatorKeys.NewFor(VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid())!;
            PreSignedLeaderAuth[] Auths() => new[] { new PreSignedLeaderAuth { Coordinator = key, DelegationSignature = "sig" }, new PreSignedLeaderAuth { Coordinator = key, DelegationSignature = "sig2" } };
            var participants = new[] { "xA", "xB", "xC" }.Select(a => new VerifiedXCore.Bitcoin.Models.VBTCValidator { ValidatorAddress = a }).ToList();
            var all = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(new[] { "xA", "xB", "xC" }.ToDictionary(a => a, _ => true));
            var notC = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(new[] { "xA", "xB" }.ToDictionary(a => a, _ => true));

            var auths = Auths();
            VerifiedXCore.Bitcoin.Services.FrostMPCService.DelegateOnlyWhereTaken(auths, participants, all, startsSigned: false);
            Assert.All(auths, a => Assert.Same(key, a.Coordinator));                     // every participant takes it: delegated
            auths = Auths();
            VerifiedXCore.Bitcoin.Services.FrostMPCService.DelegateOnlyWhereTaken(auths, participants, notC, startsSigned: false);
            Assert.All(auths, a => { Assert.Null(a.Coordinator); Assert.Null(a.DelegationSignature); }); // one does not: the owner's alone
            auths = Auths();
            VerifiedXCore.Bitcoin.Services.FrostMPCService.DelegateOnlyWhereTaken(auths, participants, notC, startsSigned: true);
            Assert.All(auths, a => Assert.Same(key, a.Coordinator));                     // from the height: unchanged
        }

        private static async Task WaitForRawCeremonyToEnd(string id)
        {
            // Execute returns as soon as it queues the work. Keep the fixture open for its last store reads.
            for (var i = 0; i < 200; i++)
            {
                var status = JObject.Parse(VBTCController.GetCeremonyStatusStatic(id));
                Assert.True(status["Success"]!.Value<bool>(), status.ToString());
                if (status["Status"]!.Value<string>() is "Completed" or "Failed" or "TimedOut"
                    && status["CompletedTimestamp"]?.Value<long?>() != null) return;
                await Task.Delay(50);
            }
            Assert.True(false, $"The raw ceremony {id} did not end before teardown.");
        }

        /// <summary>
        /// The raw creation route below the height: Prepare offers the delegation; Execute runs without one as before, takes
        /// one naming the key Prepare made, and refuses one that does not.
        /// </summary>
        [Fact]
        public async Task TheRawCreationRoute_BelowTheHeight_OffersTheDelegation_AndTakesItWhenGiven()
        {
            await Start();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1_000);
            var owner = Holder;
            async Task<JObject> Execute(string ceremonyId, string? delegation)
            {
                var sessionId = Guid.NewGuid().ToString();
                var t = TimeUtil.GetTime();
                var payload = new ExecuteMPCCeremonyRawPayload
                {
                    OwnerAddress = owner.Address, CeremonyId = ceremonyId, SessionId = sessionId,
                    StartTimestamp = t, StartSignature = SignedBy(owner, $"{sessionId}.{owner.Address}.{t}"),
                    ShareDistributionTimestamp = t + 1, ShareDistributionSignature = SignedBy(owner, $"{sessionId}.{owner.Address}.{t + 1}"),
                    DelegationSignature = delegation,
                };
                return JObject.Parse(await new VBTCController().ExecuteMPCCeremonyRaw(payload));
            }

            // Below the height a preparation offers the delegation only while half the store is free.
            var priorMax = FrostCoordinatorKeys.MaxPending;
            try
            {
                FrostCoordinatorKeys.MaxPending = 2 * (FrostCoordinatorKeys.PendingCount + 2);           // two short of half full
                Assert.NotNull(FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString(), FrostCoordinatorKeys.OptionalKeepFree));
                Assert.NotNull(FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString(), FrostCoordinatorKeys.OptionalKeepFree));
                Assert.Null(FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString(), FrostCoordinatorKeys.OptionalKeepFree)); // half left
                Assert.NotNull(FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString()));                                       // kept for the height
            }
            finally { FrostCoordinatorKeys.MaxPending = priorMax; }

            var plain = await Execute(VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid(), null);
            Assert.True(plain["Success"]!.Value<bool>(), plain.ToString());                // by its owner alone, as before

            var uid = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid();
            var coordinator = FrostCoordinatorKeys.NewFor(uid)!;
            var wrong = await Execute(uid, SignedBy(owner, FrostDkgLeaderAuth.DelegationMessage(ConsensusMessageFormatter.NetworkName, uid, "xSomeOtherKey")));
            Assert.Contains("Invalid delegation signature", wrong["Message"]!.Value<string>());
            var right = await Execute(uid, SignedBy(owner, FrostDkgLeaderAuth.DelegationMessage(ConsensusMessageFormatter.NetworkName, uid, coordinator.Address)));
            Assert.True(right["Success"]!.Value<bool>(), right.ToString());
            Assert.Null(FrostCoordinatorKeys.Peek(uid));                                   // its key taken by the ceremony
            await WaitForRawCeremonyToEnd(uid);
        }

        /// <summary>The raw creation route: from the height Execute takes the owner's delegation to the key made at Prepare, and only that.</summary>
        [Fact]
        public async Task TheRawCreationRoute_NeedsTheOwnersDelegation_FromTheHeight()
        {
            await Start();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            var owner = Holder;
            async Task<JObject> Execute(string ceremonyId, string? delegation)
            {
                var sessionId = Guid.NewGuid().ToString();
                var t = TimeUtil.GetTime();
                var payload = new ExecuteMPCCeremonyRawPayload
                {
                    OwnerAddress = owner.Address, CeremonyId = ceremonyId, SessionId = sessionId,
                    StartTimestamp = t, StartSignature = SignedBy(owner, $"{sessionId}.{owner.Address}.{t}"),
                    ShareDistributionTimestamp = t + 1, ShareDistributionSignature = SignedBy(owner, $"{sessionId}.{owner.Address}.{t + 1}"),
                    DelegationSignature = delegation,
                };
                return JObject.Parse(await new VBTCController().ExecuteMPCCeremonyRaw(payload));
            }

            async Task<JObject> ExecuteWithRetry(string ceremonyId, string delegation, string? retryUid, string? retryDelegation)
            {
                var sessionId = Guid.NewGuid().ToString();
                var retryId = Guid.NewGuid().ToString();
                var t = TimeUtil.GetTime();
                var payload = new ExecuteMPCCeremonyRawPayload
                {
                    OwnerAddress = owner.Address, CeremonyId = ceremonyId, SessionId = sessionId,
                    StartTimestamp = t, StartSignature = SignedBy(owner, $"{sessionId}.{owner.Address}.{t}"),
                    ShareDistributionTimestamp = t + 1, ShareDistributionSignature = SignedBy(owner, $"{sessionId}.{owner.Address}.{t + 1}"),
                    DelegationSignature = delegation,
                    RetrySessions = new() { new RawCeremonySession
                    {
                        SessionId = retryId, StartTimestamp = t + 2, StartSignature = SignedBy(owner, $"{retryId}.{owner.Address}.{t + 2}"),
                        ShareDistributionTimestamp = t + 3, ShareDistributionSignature = SignedBy(owner, $"{retryId}.{owner.Address}.{t + 3}"),
                        ContractUid = retryUid, DelegationSignature = retryDelegation,
                    } },
                };
                return JObject.Parse(await new VBTCController().ExecuteMPCCeremonyRaw(payload));
            }
            // A rerun runs under its own UID: the owner delegates that one too, or the request is refused (and the key kept).
            var retried = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid();
            var retriedKey = FrostCoordinatorKeys.NewFor(retried);
            var retriedDelegation = SignedBy(owner, FrostDkgLeaderAuth.DelegationMessage(ConsensusMessageFormatter.NetworkName, retried, retriedKey.Address));
            var rerunUid = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid();
            Assert.Contains("retry session", (await ExecuteWithRetry(retried, retriedDelegation, rerunUid, retriedDelegation))["Message"]!.Value<string>());
            var withRerun = await ExecuteWithRetry(retried, retriedDelegation, rerunUid,
                SignedBy(owner, FrostDkgLeaderAuth.DelegationMessage(ConsensusMessageFormatter.NetworkName, rerunUid, retriedKey.Address)));
            Assert.True(withRerun["Success"]!.Value<bool>(), withRerun.ToString());

            var noKey = await Execute(VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid(), "anything");
            Assert.Contains("No coordinator key", noKey["Message"]!.Value<string>());

            var uid = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid();
            var coordinator = FrostCoordinatorKeys.NewFor(uid);
            Assert.Contains("DelegationSignature is required", (await Execute(uid, null))["Message"]!.Value<string>());
            var wrong = await Execute(uid, SignedBy(owner, FrostDkgLeaderAuth.DelegationMessage(ConsensusMessageFormatter.NetworkName, uid, "xSomeOtherKey")));
            Assert.Contains("Invalid delegation signature", wrong["Message"]!.Value<string>());

            // A refused request leaves the key waiting: the right delegation is then taken, once.
            var right = SignedBy(owner, FrostDkgLeaderAuth.DelegationMessage(ConsensusMessageFormatter.NetworkName, uid, coordinator.Address));
            var ok = await Execute(uid, right);
            Assert.True(ok["Success"]!.Value<bool>(), ok.ToString());
            Assert.Contains("No coordinator key", (await Execute(uid, right))["Message"]!.Value<string>());

            // Pending keys are bounded, and a full store refuses new ones rather than dropping a waiting one: a burst of
            // preparations cannot break the Execute of a user who has signed. Prepare is refused before it probes anyone.
            var priorMax = FrostCoordinatorKeys.MaxPending;
            try
            {
                var waiting = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid();
                var waitingKey = FrostCoordinatorKeys.NewFor(waiting)!;
                FrostCoordinatorKeys.MaxPending = FrostCoordinatorKeys.PendingCount + 3;
                for (var i = 0; i < 10; i++) FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString());
                Assert.Equal(FrostCoordinatorKeys.MaxPending, FrostCoordinatorKeys.PendingCount);
                Assert.Null(FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString()));
                Assert.Same(waitingKey, FrostCoordinatorKeys.Peek(waiting));                       // the waiting key is still there
                var prepared = JObject.Parse(await new VerifiedXCore.Bitcoin.Controllers.VBTCController().PrepareMPCCeremonyRaw(
                    new PrepareMPCCeremonyRawPayload { OwnerAddress = Leader.Address }));
                Assert.Equal(VerifiedXCore.Bitcoin.Controllers.VBTCController.CoordinatorKeysFull, prepared["Message"]!.Value<string>());
                var executed = await Execute(waiting, SignedBy(owner, FrostDkgLeaderAuth.DelegationMessage(ConsensusMessageFormatter.NetworkName, waiting, waitingKey.Address)));
                Assert.True(executed["Success"]!.Value<bool>(), executed.ToString());     // its user still executes
                await WaitForRawCeremonyToEnd(waiting);
            }
            finally { FrostCoordinatorKeys.MaxPending = priorMax; }
        }
    }
}
