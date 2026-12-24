using System;
using System.Net;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A web wallet's delegated start carries the time its owner signed the session at beside the coordinator's own. The
    /// coordinator's time is aged as any start's; the owner's is aged too, for longer: a start whose owner signed it more than
    /// <see cref="FrostSessionStorage.DKG_DELEGATED_OWNER_SIGNATURE_MAX_AGE_SECONDS"/> ago, or ahead of the clock, is refused,
    /// so the starts kept from one creation cannot be sent at any later time. The last attempt of a slow creation still fits.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private FrostDKGStartRequest DelegatedStartSignedAt(V owner, long ownerTimestamp)
        {
            var uid = FrostDkgAttestation.NewContractUid();
            var coordinator = FrostCoordinatorKeys.NewFor(uid)!;
            var start = UnsignedStart(Guid.NewGuid().ToString(), uid, owner, timestamp: ownerTimestamp);
            start.Timestamp = TimeUtil.GetTime();
            start.OwnerTimestamp = ownerTimestamp;
            start.Network = ConsensusMessageFormatter.NetworkName;
            start.CoordinatorAddress = coordinator.Address;
            start.DelegationSignature = SignedBy(owner, FrostDkgLeaderAuth.DelegationMessage(start.Network, uid, coordinator.Address));
            start.BodySignature = coordinator.Sign(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
            return start;
        }

        [Fact]
        public async Task ADelegatedStart_WhoseOwnerSignedItTooLongAgo_OrAheadOfTheClock_IsRefused()
        {
            var client = await Participant();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            var priorLiveness = Globals.CeremonyLivenessHeight;
            Globals.CeremonyLivenessHeight = Globals.LastBlock.Height + 1;
            try
            {
                var now = TimeUtil.GetTime();
                var tooOld = await Post(client, DelegatedStartSignedAt(Holder, now - FrostSessionStorage.DKG_DELEGATED_OWNER_SIGNATURE_MAX_AGE_SECONDS - 60));
                Assert.Equal(HttpStatusCode.Forbidden, tooOld.Status);
                Assert.Contains("out of date", tooOld.Body);
                var ahead = await Post(client, DelegatedStartSignedAt(Holder, now + FrostSessionStorage.DKG_START_MAX_AGE_SECONDS + 60));
                Assert.Equal(HttpStatusCode.Forbidden, ahead.Status);
                Assert.Contains("out of date", ahead.Body);
            }
            finally { Globals.CeremonyLivenessHeight = priorLiveness; }
        }

        /// <summary>
        /// The owner's time is judged for every value it can hold: the furthest from the clock are out of date like any other,
        /// and the limits themselves are still taken.
        /// </summary>
        [Fact]
        public async Task AnOwnerTimeOfAnyValue_IsJudgedAgainstTheClocksLimits()
        {
            const long now = 1_800_000_000;
            foreach (var farBack in new[] { long.MinValue, now + long.MinValue, now + long.MinValue + 1, now + long.MinValue + 43_200, long.MaxValue, 0L })
                Assert.NotNull(FrostSessionStorage.DelegatedOwnerTimeRefusal(farBack, now));
            Assert.Null(FrostSessionStorage.DelegatedOwnerTimeRefusal(now - FrostSessionStorage.DKG_DELEGATED_OWNER_SIGNATURE_MAX_AGE_SECONDS, now));
            Assert.NotNull(FrostSessionStorage.DelegatedOwnerTimeRefusal(now - FrostSessionStorage.DKG_DELEGATED_OWNER_SIGNATURE_MAX_AGE_SECONDS - 1, now));
            Assert.Null(FrostSessionStorage.DelegatedOwnerTimeRefusal(now + FrostSessionStorage.DKG_START_MAX_AGE_SECONDS, now));
            Assert.NotNull(FrostSessionStorage.DelegatedOwnerTimeRefusal(now + FrostSessionStorage.DKG_START_MAX_AGE_SECONDS + 1, now));

            var client = await Participant();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            var priorLiveness = Globals.CeremonyLivenessHeight;
            Globals.CeremonyLivenessHeight = Globals.LastBlock.Height + 1;
            try
            {
                // This second and the next two, so that one of them is the second the start arrives in.
                for (var ahead = 0; ahead < 3; ahead++)
                {
                    var (status, body) = await Post(client, DelegatedStartSignedAt(Holder, TimeUtil.GetTime() + ahead + long.MinValue));
                    Assert.Equal(HttpStatusCode.Forbidden, status);
                    Assert.Contains("out of date", body);
                }
            }
            finally { Globals.CeremonyLivenessHeight = priorLiveness; }
        }

        /// <summary>
        /// The owner's time is judged before any signature is checked: an out-of-date delegated start whose owner delegation
        /// and coordinator signature are both bad is refused for its age, not for its signatures, and costs no check.
        /// </summary>
        [Fact]
        public async Task AnOutOfDateDelegatedStart_IsRefusedBeforeItsSignaturesAreChecked()
        {
            var client = await Participant();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            var priorLiveness = Globals.CeremonyLivenessHeight;
            Globals.CeremonyLivenessHeight = Globals.LastBlock.Height + 1;
            try
            {
                var now = TimeUtil.GetTime();
                var start = DelegatedStartSignedAt(Holder, now - FrostSessionStorage.DKG_DELEGATED_OWNER_SIGNATURE_MAX_AGE_SECONDS - 60);
                start.DelegationSignature = SignedBy(Leader, "not the delegation");
                start.BodySignature = SignedBy(Leader, "not the start");
                var (status, body) = await Post(client, start);
                Assert.Equal(HttpStatusCode.Forbidden, status);
                Assert.Contains("out of date", body);

                // In date, the same bad signatures are what it is refused for.
                var inDate = DelegatedStartSignedAt(Holder, now);
                inDate.DelegationSignature = SignedBy(Leader, "not the delegation");
                inDate.BodySignature = SignedBy(Leader, "not the start");
                (status, body) = await Post(client, inDate);
                Assert.NotEqual(HttpStatusCode.OK, status);
                Assert.DoesNotContain("out of date", body);
            }
            finally { Globals.CeremonyLivenessHeight = priorLiveness; }
        }

        /// <summary>
        /// The last attempt of a slow honest creation: its owner signed every attempt when the creation was prepared, the
        /// coordinating node waited up to an hour for the signatures, every validator its floor can spare failed late, and the
        /// other attempts ended at their start. The last one's start is taken, as is one the owner signed a moment ago.
        /// </summary>
        [Fact]
        public async Task ADelegatedStart_FromTheLastAttemptOfASlowCreation_IsStillTaken()
        {
            // An hour for the owner's signatures to come, then ten minutes for each validator that fails late and can be spared, and for the
            // last attempt (a stalled attempt takes five or six); the others end at their start, which is asked for half a minute. Were they to
            // end late too, the signatures would be out of date before the last one, and the creation would be prepared anew.
            const int signaturesWaitSeconds = 3600, longestAttemptSeconds = 600, refusedStartSeconds = 30;
            var late = FrostDkgAttestation.MaxParticipants - FrostDkgAttestation.RequiredParticipants(FrostDkgAttestation.MaxParticipants) + 1;
            var slowest = signaturesWaitSeconds + late * longestAttemptSeconds + (FrostMPCService.MaxDelegatedDkgAttempts - late) * refusedStartSeconds;
            Assert.True(slowest <= FrostSessionStorage.DKG_DELEGATED_OWNER_SIGNATURE_MAX_AGE_SECONDS);

            var client = await Participant();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            var priorLiveness = Globals.CeremonyLivenessHeight;
            Globals.CeremonyLivenessHeight = Globals.LastBlock.Height + 1;
            try
            {
                var (status, body) = await Post(client, DelegatedStartSignedAt(Holder, TimeUtil.GetTime() - slowest));
                Assert.True(status == HttpStatusCode.OK, body);
                (status, body) = await Post(client, DelegatedStartSignedAt(Holder, TimeUtil.GetTime()));
                Assert.True(status == HttpStatusCode.OK, body);
            }
            finally { Globals.CeremonyLivenessHeight = priorLiveness; }
        }
    }
}
