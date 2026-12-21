using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Controllers;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A node the owner of a web wallet once delegated to keeps the owner's delegations for vault UIDs that never got a key,
    /// and the owner session signatures it was given for them. It can no longer open the owner's later ids first: the
    /// session id of a delegated ceremony carries its coordinator key's tag, so another key cannot open it. Its stale
    /// signatures can still fill the owner's places at a participant, which are counted by owner as on devnet (pinned as the
    /// stated residual). Driven through a participant's real /frost/dkg/start route.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private const string FormerCoordinatorIp = "203.0.113.5";

        /// <summary>
        /// The owner's new ceremony, prepared at an honest node under an id made for that node's coordinator key. A former
        /// coordinator of the owner sees the start, copies the owner's signature over the id, and races a start of its own
        /// under that id, for a UID the owner once delegated to it: refused, as an id belonging to another coordinator. The
        /// owner's real start is then taken. (An id an earlier build made, carrying the owner's tag alone, is still taken from
        /// any key the owner delegated to: the residual until every coordinating node runs this build.)
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AFormerCoordinator_CannotOpenTheOwnersNewIdFirst(bool atTheHeight)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            var formerUid = FrostDkgAttestation.NewContractUid(owner.Address);
            var formerKey = FrostCoordinatorKeys.NewFor(formerUid)!;
            var formerDelegation = SignedBy(owner, FrostDkgLeaderAuth.DelegationMessage(ConsensusMessageFormatter.NetworkName, formerUid, formerKey.Address));

            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var coordinator = FrostCoordinatorKeys.NewFor(uid)!;
            var id = VBTCController.RawCeremonySessionId(owner.Address, Globals.LastBlock.Height + 1, coordinator.Address);
            if (atTheHeight) Assert.Equal(FrostDkgLeaderAuth.CoordinatorTag(coordinator.Address), FrostDkgLeaderAuth.CoordinatorTagOf(id));
            if (!atTheHeight) id = FrostDkgLeaderAuth.NewSessionId(owner.Address, coordinator.Address); // as a coordinator past the height makes it
            Assert.Equal(70, id.Length);
            var real = DelegatedStart(uid, owner, coordinator, sessionId: id);

            FrostDKGStartRequest Forged(FrostDKGStartRequest of)
            {
                var forged = JsonConvert.DeserializeObject<FrostDKGStartRequest>(JsonConvert.SerializeObject(of))!;
                forged.SmartContractUID = formerUid;
                forged.CoordinatorAddress = formerKey.Address;
                forged.DelegationSignature = formerDelegation;
                forged.BodySignature = formerKey.Sign(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(forged)));
                return forged;
            }
            var (forgedStatus, forgedBody) = await SendFrom(server, FormerCoordinatorIp, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(Forged(real)));
            Assert.True(forgedStatus == HttpStatusCode.Forbidden, $"{forgedStatus} {forgedBody}");
            Assert.Contains("another coordinator", forgedBody);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(id));
            await SendStart(server, StartedFrom, real);
            Assert.Equal(coordinator.Address, FrostSessionStorage.DKGSessions[id].ContentSigner);

            // An id with the owner's tag alone (made by an earlier build): still opened by the former coordinator first.
            var oldId = FrostDkgLeaderAuth.NewSessionId(owner.Address);
            var oldUid = FrostDkgAttestation.NewContractUid(owner.Address);
            var oldCoordinator = FrostCoordinatorKeys.NewFor(oldUid)!;
            var oldReal = DelegatedStart(oldUid, owner, oldCoordinator, sessionId: oldId);
            var (oldForged, oldBody) = await SendFrom(server, FormerCoordinatorIp, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(Forged(oldReal)));
            _opened.Add(oldId);
            Assert.True(oldForged == HttpStatusCode.OK, $"{oldForged} {oldBody}");
        }

        /// <summary>
        /// The stated residual, pinned: a delegated ceremony's places are counted by its owner, as on devnet. A former
        /// coordinator of the owner, holding owner signatures it was given two hours ago for ids made for its own key and UIDs
        /// that never got a key, opens as many delegated ceremonies of the owner as a leader may hold at a participant, and
        /// the owner's real start, from an honest node under its own coordinator key, is then refused there for the owner's
        /// places, until those ceremonies lapse.
        /// </summary>
        [Fact]
        public async Task Residual_AFormerCoordinatorsStaleOwnerSignatures_FillTheOwnersPlaces()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            var formerKey = FrostCoordinatorKeys.NewFor(FrostDkgAttestation.NewContractUid(owner.Address))!;
            var signedAt = TimeUtil.GetTime() - 2 * 3600; // at the former coordinator's node, two hours ago
            FrostDKGStartRequest Stale()
            {
                var staleId = FrostDkgLeaderAuth.NewSessionId(owner.Address, formerKey.Address);
                var staleUid = FrostDkgAttestation.NewContractUid(owner.Address);
                var start = new FrostDKGStartRequest
                {
                    SessionId = staleId, SmartContractUID = staleUid, LeaderAddress = owner.Address,
                    Timestamp = TimeUtil.GetTime(), OwnerTimestamp = signedAt,
                    LeaderSignature = SignedBy(owner, $"{staleId}.{owner.Address}.{signedAt}"),
                    ParticipantAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51,
                    Network = ConsensusMessageFormatter.NetworkName, CoordinatorAddress = formerKey.Address,
                    DelegationSignature = SignedBy(owner, FrostDkgLeaderAuth.DelegationMessage(ConsensusMessageFormatter.NetworkName, staleUid, formerKey.Address)),
                };
                start.BodySignature = formerKey.Sign(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                return start;
            }
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER; i++)
                await SendStart(server, FormerCoordinatorIp, Stale());

            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var coordinator = FrostCoordinatorKeys.NewFor(uid)!;
            var (status, body) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start",
                body: JsonConvert.SerializeObject(DelegatedStart(uid, owner, coordinator, sessionId: FrostDkgLeaderAuth.NewSessionId(owner.Address, coordinator.Address))));
            Assert.True(status == HttpStatusCode.TooManyRequests, $"{status} {body}");
            Assert.Contains("Too many open DKG sessions for this leader", body);
        }

        /// <summary>
        /// One owner's delegated ceremonies under several coordinator keys are counted together, by the owner, as on devnet:
        /// seven are taken, each under a key of its own, and an eighth under yet another key is refused for the owner's places.
        /// </summary>
        [Fact]
        public async Task OneOwnersDelegatedCeremonies_UnderManyCoordinatorKeys_AreCountedByTheOwner()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            FrostDKGStartRequest Fresh()
            {
                var uid = FrostDkgAttestation.NewContractUid(owner.Address);
                var coordinator = FrostCoordinatorKeys.NewFor(uid)!;
                return DelegatedStart(uid, owner, coordinator, sessionId: FrostDkgLeaderAuth.NewSessionId(owner.Address, coordinator.Address));
            }
            for (var i = 0; i < FrostSessionStorage.MAX_DKG_SESSIONS_PER_LEADER; i++)
                await SendStart(server, $"203.0.{140 + i}.1", Fresh());
            var (status, body) = await SendFrom(server, "203.0.150.1", "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(Fresh()));
            Assert.True(status == HttpStatusCode.TooManyRequests, $"{status} {body}");
            Assert.Contains("Too many open DKG sessions for this leader", body);
        }

        /// <summary>
        /// A delegated ceremony's 70-character session id (the owner's tag, the coordinator key's tag, a GUID) is within the
        /// length every route that bounds a session id takes: the key ceremony start takes it, and the signing start refuses it
        /// as a key ceremony's id, not for its length.
        /// </summary>
        [Fact]
        public async Task ADelegatedCeremonysSeventyCharacterId_IsWithinEveryRoutesLength()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var owner = Signers[3];
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var coordinator = FrostCoordinatorKeys.NewFor(uid)!;
            var id = FrostDkgLeaderAuth.NewSessionId(owner.Address, coordinator.Address);
            Assert.Equal(70, id.Length);
            Assert.True(id.Length <= FrostSessionStorage.MAX_SESSION_ID_LENGTH);
            await SendStart(server, StartedFrom, DelegatedStart(uid, owner, coordinator, sessionId: id));
            var (signStatus, signBody) = await SendFrom(server, StartedFrom, "POST", "/frost/sign/start",
                body: JsonConvert.SerializeObject(new FrostSigningStartRequest { SessionId = FrostDkgLeaderAuth.NewSessionId(owner.Address, coordinator.Address), LeaderAddress = owner.Address }));
            Assert.DoesNotContain("Invalid SessionId", signBody);
            Assert.Contains("not a signing session", signBody);
        }
    }
}
