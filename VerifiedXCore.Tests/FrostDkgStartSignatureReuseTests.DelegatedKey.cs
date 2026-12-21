using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A web wallet's ceremony runs under the single-use coordinator key its owner delegated to: once its start is taken,
    /// what this validator reads for it, and what it counts, goes by that key, never by the endpoints the start came from or
    /// the network a request arrives from. Copies and relays of the start or of the coordinator's posts take nothing from
    /// the coordinator; neighbours on its /24 or /64 cannot use up its checks; bonded validators are counted by their own
    /// address. From the signed-start height a large body without the key's headers is refused unread; one block below it
    /// such a body is read as before, in the room callers share, and takes nothing of the ceremony's. Driven through the
    /// FROST server's body limits and routes on a test server, at the height and one block below it.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        /// <summary>The headers the coordinator's node signs for a large post (FrostCeremonyPostAuth.Add, as CoordinateShareDistribution calls it).</summary>
        private static Dictionary<string, string> CoordinatorPostHeaders(string step, string sessionId, FrostCoordinatorKey coordinator, string? receiver = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "http://x/");
            FrostCeremonyPostAuth.Add(request, step, sessionId, receiver ?? Globals.ValidatorAddress, FrostRequestBodyLimits.SmallBodyBytes + 1, coordinator.Sign);
            return request.Headers.ToDictionary(h => h.Key, h => h.Value.Single());
        }

        /// <summary>A ceremony as large as 160 participants make it: its Round 2 set and share batch are then over the small-body limit.</summary>
        private static void Widen(DKGSession session, int participants = 160) =>
            session.ParticipantAddresses = session.ParticipantAddresses
                .Concat(Enumerable.Range(0, participants - session.ParticipantAddresses.Count).Select(i => $"xWide{i:D4}{Guid.NewGuid():N}")).ToList();

        /// <summary>The gate where a test runs: the next block at the signed-start height, or one block below it.</summary>
        private static SignedStartsFrom Gate(bool atTheHeight) => new(Globals.LastBlock.Height + (atTheHeight ? 1 : 2));

        /// <summary>A web wallet's delegated start, as the coordinating node sends it: the owner's session id, delegation and the coordinator's signature over the whole start.</summary>
        private (FrostDKGStartRequest Start, FrostCoordinatorKey Coordinator) WebWalletStart(V? by = null)
        {
            var owner = by ?? Signers[3];
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);
            var coordinator = FrostCoordinatorKeys.NewFor(uid)!;
            return (DelegatedStart(uid, owner, coordinator, sessionId: FrostDkgLeaderAuth.NewSessionId(owner.Address)), coordinator);
        }

        private async Task SendStart(TestServer server, string from, FrostDKGStartRequest start)
        {
            var (status, body) = await SendFrom(server, from, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            Assert.True(status == HttpStatusCode.OK, $"{from}: {body}");
            _opened.Add(start.SessionId);
        }

        /// <summary>A read of a ceremony's result signed afresh by <paramref name="address"/> (its two signatures over a time of its own).</summary>
        private static Action<IHeaderDictionary> FreshResultReadBy(string address, Func<string, string> sign, string session, long at) => h =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "http://x/");
            FrostReadAuth.Sign(request, FrostReadAuth.DkgResult, session, address, sign, Globals.ValidatorAddress);
            foreach (var header in request.Headers) h[header.Key] = header.Value.Single();
            h[FrostReadAuth.TimestampHeader] = at.ToString();
            h[FrostReadAuth.SignatureHeader] = sign(FrostReadAuth.Message(FrostReadAuth.DkgResult, session, address, at));
            h[FrostReadAuth.ReceiverSignatureHeader] = sign(FrostReadAuth.ReceiverMessage(FrostReadAuth.DkgResult, session, address, at, Globals.ValidatorAddress, h[FrostReadAuth.NonceHeader].ToString()));
        };

        /// <summary>
        /// A copy of a web wallet's start arrives first, at the same moment as the coordinator's, or 70 copies from as many
        /// addresses arrive before it (more than any list of endpoints held). In each case the copiers' large bodies signed
        /// with their own keys are refused unread, and without headers refused unread from the height (below it read in the
        /// room callers share, as before); the coordinator's own signed body is read.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACopiedOrRelayedStart_DoesNotTakeTheCoordinatorsPlace_FirstAtOnceOrManyTimesOver(bool atTheHeight)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight);
            using var checks = new CountedChecks();
            var limits = OneValidator();
            var wasRead = false;
            void Read(bool r) => wasRead = r;

            foreach (var copiers in new[] { 1, -1, 70 })
            {
                var (start, coordinator) = WebWalletStart();
                var from = Enumerable.Range(0, Math.Abs(copiers)).Select(i => $"203.0.{i}.9").ToList();
                if (copiers > 0)
                {
                    foreach (var copier in from) await SendStart(server, copier, start);
                    await SendStart(server, StartedFrom, start);
                }
                else await Task.WhenAll(SendStart(server, from[0], start), SendStart(server, StartedFrom, start));
                var session = FrostSessionStorage.DKGSessions[start.SessionId];
                Assert.True(session.LeaderSigned);
                Assert.Equal(coordinator.Address, session.ContentSigner);
                Widen(session);
                var path = $"/frost/dkg/round2/{start.SessionId}";
                var body = FrostRequestBodyLimits.MaxBytesFor(path);
                Assert.True(body > FrostRequestBodyLimits.SmallBodyBytes);

                foreach (var copier in from.Take(5).Append(from[^1]))
                {
                    var unsigned = await Post(server, limits, copier, path, body, null, Read, hold: false);
                    if (atTheHeight) Assert.Equal(StatusCodes.Status403Forbidden, unsigned);
                    Assert.True(wasRead == !atTheHeight, $"{copiers}: {copier}'s body without headers");
                    Assert.Equal(0, limits.Bodies.Counted());
                    Assert.Equal(StatusCodes.Status403Forbidden, await Post(server, limits, copier, path, body, PostHeaders(FrostCeremonyPostAuth.Round2Step, start.SessionId, Unfunded), Read, hold: false));
                    Assert.False(wasRead, $"{copiers}: {copier}'s body signed with its own key");
                }
                await Post(server, limits, StartedFrom, path, body, CoordinatorPostHeaders(FrostCeremonyPostAuth.Round2Step, start.SessionId, coordinator), Read, hold: false);
                Assert.True(wasRead, $"{copiers}: the coordinator's signed body");
            }
        }

        /// <summary>
        /// A participant that relayed a web wallet's start sends junk bodies over the small-body limit, without headers and
        /// signed with its own key, more of them than the ceremony takes: the signed ones are refused unread, those without
        /// headers too from the height (below it read in the room callers share), and none counts against the ceremony's
        /// allowance, so the coordinator's signed bodies are all taken, up to what the ceremony needs.
        /// </summary>
        [Theory]
        [InlineData(true, "round2", FrostCeremonyPostAuth.Round2Step, FrostCeremonyPostAuth.Round2BodiesPerSession)]
        [InlineData(false, "round2", FrostCeremonyPostAuth.Round2Step, FrostCeremonyPostAuth.Round2BodiesPerSession)]
        [InlineData(true, "shares", FrostCeremonyPostAuth.SharesStep, FrostCeremonyPostAuth.ShareBatchesPerSession)]
        [InlineData(false, "shares", FrostCeremonyPostAuth.SharesStep, FrostCeremonyPostAuth.ShareBatchesPerSession)]
        public async Task ARelayedEndpoint_CannotSpendTheCeremonysAllowance_WithLargeJunkBodies(bool atTheHeight, string route, string step, int need)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight);
            using var checks = new CountedChecks();
            const string relayer = "198.18.9.9";
            var limits = OneValidator();
            var (start, coordinator) = WebWalletStart();
            await SendStart(server, relayer, start);
            await SendStart(server, StartedFrom, start);
            var session = FrostSessionStorage.DKGSessions[start.SessionId];
            Widen(session);
            var path = $"/frost/dkg/{route}/{start.SessionId}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            Assert.True(body > FrostRequestBodyLimits.SmallBodyBytes);
            var wasRead = false;
            void Read(bool r) => wasRead = r;

            for (var i = 0; i < need + 2; i++)
            {
                var unsigned = await Post(server, limits, relayer, path, body, null, Read, hold: false);
                if (atTheHeight) Assert.Equal(StatusCodes.Status403Forbidden, unsigned);
                Assert.True(wasRead == !atTheHeight, $"junk {i}");
                Assert.Equal(StatusCodes.Status403Forbidden, await Post(server, limits, relayer, path, body, PostHeaders(step, start.SessionId, Unfunded), Read, hold: false));
                Assert.False(wasRead, $"signed junk {i}");
            }
            for (var i = 0; i < need; i++)
            {
                await Post(server, limits, StartedFrom, path, body, CoordinatorPostHeaders(step, start.SessionId, coordinator), Read, hold: false);
                Assert.True(wasRead, $"the coordinator's body {i}");
            }
            Assert.Equal(StatusCodes.Status429TooManyRequests, await Post(server, limits, StartedFrom, path, body, CoordinatorPostHeaders(step, start.SessionId, coordinator), Read, hold: false));
            Assert.False(wasRead);
        }

        /// <summary>
        /// A participant relays the coordinator's own Round 2 set (signed by the coordinator for every validator alike) to
        /// this validator ahead of the coordinator: this validator makes its Round 2 from it, which is the coordinator's
        /// message, and nothing is bound to the relayer. The relayer's share batch is refused, short or large, and the
        /// coordinator's is checked and taken past its signature; the coordinator's large post headers, made for another
        /// validator, are refused unread here, and a large batch without headers is refused (unread from the height).
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RelayingTheCoordinatorsRound2AheadOfIt_BindsNothingToTheRelayer_AndTheRelayersShareBatchIsRefused(bool atTheHeight)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight);
            using var checks = new CountedChecks();
            const string relayer = "198.18.9.10";
            var (start, coordinator) = WebWalletStart();
            await SendStart(server, StartedFrom, start);
            var id = start.SessionId;
            var session = FrostSessionStorage.DKGSessions[id];
            var sorted = session.ParticipantAddresses.OrderBy(a => a, StringComparer.Ordinal).ToList();
            var minSigners = (ushort)FrostDkgAttestation.CeremonyThreshold(sorted.Count, session.RequiredThreshold, session.RekeyOf);
            var set = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < sorted.Count; i++)
            {
                if (sorted[i] == Globals.ValidatorAddress) { set[sorted[i]] = session.Round1Commitments[sorted[i]]; continue; }
                var (commitment, _, error) = FrostNative.DKGRound1Generate((ushort)(i + 1), (ushort)sorted.Count, minSigners);
                Assert.Equal(FrostNative.SUCCESS, error);
                set[sorted[i]] = commitment;
            }
            var round2 = JsonConvert.SerializeObject(set);
            var round2Signature = coordinator.Sign(FrostDkgLeaderAuth.ContentMessage("ROUND2", id, round2));

            var (relayStatus, relayBody) = await SendFrom(server, relayer, "POST", $"/frost/dkg/round2/{id}", h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = round2Signature, round2);
            Assert.True(relayStatus == HttpStatusCode.OK, relayBody);
            Assert.False(string.IsNullOrEmpty(session.Round2Secret));
            // The coordinator's own post of the same set after it: answered with what was made.
            var (ownStatus, ownBody) = await SendFrom(server, StartedFrom, "POST", $"/frost/dkg/round2/{id}", h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = round2Signature, round2);
            Assert.True(ownStatus == HttpStatusCode.OK, ownBody);

            // The relayer's own share batch, unsigned or signed by its own key: refused. The coordinator's: past its signature.
            var owner = Signers[3];
            var t = TimeUtil.GetTime();
            var batch = JsonConvert.SerializeObject(new { LeaderAddress = owner.Address, Timestamp = t, LeaderSignature = SignedBy(owner, $"{id}.{owner.Address}.{t}"), Recipient = Signers[2].Address });
            Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, relayer, "POST", $"/frost/dkg/shares/{id}", body: batch)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, relayer, "POST", $"/frost/dkg/shares/{id}",
                h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = SignedBy(Unfunded, FrostDkgLeaderAuth.ContentMessage("SHARES", id, batch)), batch)).Status);
            var (coordinatorStatus, coordinatorBody) = await SendFrom(server, StartedFrom, "POST", $"/frost/dkg/shares/{id}",
                h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = coordinator.Sign(FrostDkgLeaderAuth.ContentMessage("SHARES", id, batch)), batch);
            Assert.True(coordinatorStatus != HttpStatusCode.Forbidden, $"{coordinatorStatus} {coordinatorBody}");

            // Large: the relayer's batch without headers, or carrying the coordinator's headers made for another validator, unread.
            Widen(session);
            var limits = OneValidator();
            var path = $"/frost/dkg/shares/{id}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            Assert.True(body > FrostRequestBodyLimits.SmallBodyBytes);
            var wasRead = false;
            var unsigned = await Post(server, limits, relayer, path, body, null, r => wasRead = r, hold: false);
            // From the height refused unread; below it read as before and refused by the route.
            Assert.True(atTheHeight ? unsigned == StatusCodes.Status403Forbidden : unsigned is StatusCodes.Status400BadRequest or StatusCodes.Status403Forbidden, $"{unsigned}");
            Assert.True(wasRead == !atTheHeight);
            Assert.Equal(StatusCodes.Status403Forbidden, await Post(server, limits, relayer, path, body,
                CoordinatorPostHeaders(FrostCeremonyPostAuth.SharesStep, id, coordinator, receiver: Signers[2].Address), r => wasRead = r, hold: false));
            Assert.False(wasRead);
        }

        /// <summary>
        /// Neighbours of a web wallet's coordinating node, on its /24 (IPv4) or its /64 (IPv6), run ceremonies of their own:
        /// sixteen delegated ones, each read every 2 s for half a minute, all answered under their own keys, and sixteen led
        /// by leaders without a bond, all answered under their places. The coordinator's reads of its own ceremony are all
        /// answered meanwhile: signed checks are counted by the signer and its ceremony, never by the network it shares.
        /// </summary>
        [Theory]
        [InlineData("198.51.100.20", "198.51.100.21")]
        [InlineData("2001:db8:5:5::20", "2001:db8:5:5::21")]
        public async Task NeighboursRunningTheirOwnCeremonies_DoNotUseUpACoordinatorsChecks(string coordinatorIp, string neighbourIp)
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            Assert.Equal(RemoteIp.Group(IPAddress.Parse(coordinatorIp)), RemoteIp.Group(IPAddress.Parse(neighbourIp)));
            (DKGSession Session, FrostCoordinatorKey Key) Delegated(string startedFrom)
            {
                var session = HeldCeremony(4, NewKey());
                var key = FrostCoordinatorKeys.NewFor(session.SmartContractUID)!;
                session.ContentSigner = key.Address;
                session.StartRemoteIp = startedFrom;
                session.SourceIp = startedFrom;
                return (session, key);
            }
            var own = Delegated(coordinatorIp);
            var delegatedNeighbours = Enumerable.Range(0, 16).Select(_ => Delegated(neighbourIp)).ToList();
            var cheapLeaders = Enumerable.Range(0, 16).Select(_ => NewKey()).ToList();
            var cheapNeighbours = cheapLeaders.Select(l => { var s = HeldCeremony(4, l); s.StartRemoteIp = neighbourIp; return s; }).ToList();
            var now = TimeUtil.GetTime();
            var cheapAnswered = 0;
            for (var poll = 0; poll < 15; poll++)
            {
                foreach (var (session, key) in delegatedNeighbours)
                {
                    var (status, body) = await SendFrom(server, neighbourIp, "GET", $"/frost/dkg/result/{session.SessionId}", FreshResultReadBy(key.Address, key.Sign, session.SessionId, now - poll));
                    Assert.True(status == HttpStatusCode.Accepted, $"neighbour's delegated ceremony, poll {poll}: {status} {body}");
                }
                for (var c = 0; c < cheapNeighbours.Count; c++)
                {
                    var (status, _) = await SendFrom(server, neighbourIp, "GET", $"/frost/dkg/result/{cheapNeighbours[c].SessionId}", FreshResultRead(cheapLeaders[c], cheapNeighbours[c].SessionId, now - poll));
                    if (status == HttpStatusCode.Accepted) cheapAnswered++;
                    else Assert.Equal(HttpStatusCode.TooManyRequests, status);
                }
            }
            Assert.Equal(cheapNeighbours.Count * 15, cheapAnswered);
            for (var poll = 0; poll < 15; poll++)
            {
                var (status, body) = await SendFrom(server, coordinatorIp, "GET", $"/frost/dkg/result/{own.Session.SessionId}", FreshResultReadBy(own.Key.Address, own.Key.Sign, own.Session.SessionId, now - poll));
                Assert.True(status == HttpStatusCode.Accepted, $"the coordinator's read {poll}: {status} {body}");
            }
        }

        /// <summary>
        /// Two bonded validators behind one network address, each pulling as a participant up to its own count, have a count
        /// each: the second's own reads, as the leader of a ceremony, are still answered after both have pulled. (Many
        /// leaders without a bond behind one bonded validator still share one count:
        /// ManyLeadersBehindOneBondedValidator_ShareItsCount_AndAnotherValidatorIsStillRead.)
        /// </summary>
        [Fact]
        public async Task TwoBondedValidatorsOnOneAddress_HaveACountEach()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            const string sharedIp = "198.51.100.71";
            var limits = new FrostConnectionLimits(() => new[] { sharedIp });
            limits.ReadValidators();
            using var place = limits.TryAdmit(IPAddress.Parse(sharedIp));
            Assert.Equal(sharedIp, place!.ValidatorAddress);
            V first = Holder, second = Signers[3];
            Assert.True(FrostConnectionLimits.HoldsLockedBond(first.Address));
            Assert.True(FrostConnectionLimits.HoldsLockedBond(second.Address));
            var perSession = FrostSignatureChecks.ChecksPerSessionSignerAMinute;
            var sessions = Enumerable.Range(0, FrostSignatureChecks.ChecksPerParticipantAMinute / perSession + 1).Select(_ =>
            {
                var session = HeldCeremony(4, NewKey(), alsoParticipating: first.Address);
                session.ParticipantAddresses[1] = second.Address;
                return session;
            }).ToList();
            var now = TimeUtil.GetTime();
            async Task<int> PullAll(V validator)
            {
                var answered = 0;
                foreach (var session in sessions)
                    for (var i = 0; i < perSession; i++)
                    {
                        var at = now - i;
                        var (status, body) = await SendPlaced(server, place, sharedIp, "GET", $"/frost/dkg/round1/{session.SessionId}", h =>
                        {
                            h[FrostReadAuth.CallerHeader] = validator.Address;
                            h[FrostReadAuth.TimestampHeader] = at.ToString();
                            h[FrostReadAuth.SignatureHeader] = SignedBy(validator, FrostReadAuth.Message(FrostReadAuth.DkgRound1, session.SessionId, validator.Address, at));
                        });
                        Assert.True(status != HttpStatusCode.Forbidden, $"{status} {body}");
                        if (status != HttpStatusCode.TooManyRequests) answered++;
                    }
                return answered;
            }
            Assert.Equal(FrostSignatureChecks.ChecksPerParticipantAMinute, await PullAll(first));
            Assert.Equal(FrostSignatureChecks.ChecksPerParticipantAMinute, await PullAll(second));
            Assert.True(2 * FrostSignatureChecks.ChecksPerParticipantAMinute >= FrostSignatureChecks.ChecksPerValidatorAMinute);

            var led = HeldCeremony(4, second);
            var (ledStatus, ledBody) = await SendPlaced(server, place, sharedIp, "GET", $"/frost/dkg/result/{led.SessionId}", FreshResultRead(second, led.SessionId, now));
            Assert.True(ledStatus == HttpStatusCode.Accepted, $"{ledStatus} {ledBody}");
        }

        /// <summary>
        /// A web wallet's start its owner signed alone, with no delegated coordinator: refused at the signed-start height. One
        /// block below it, it is taken as before; its large bodies name no key to sign them, so they are read as any other
        /// caller's, in the room callers share, from any address and two at once: no body takes a place of the ceremony's
        /// that a slow one could hold.
        /// </summary>
        [Fact]
        public async Task AnOwnerSignedStartWithoutDelegation_IsRefusedAtTheHeight_AndBelowItItsBodiesAreReadAsBefore()
        {
            using var server = await ParticipantServer();
            using var checks = new CountedChecks();
            var owner = Signers[3];
            using (Gate(atTheHeight: true))
            {
                var refused = UnsignedStart(FrostDkgLeaderAuth.NewSessionId(owner.Address), FrostDkgAttestation.NewContractUid(owner.Address), owner);
                var (status, body) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(refused));
                Assert.True(status == HttpStatusCode.Forbidden, body);
                Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(refused.SessionId));
            }
            using var below = Gate(atTheHeight: false);
            var start = UnsignedStart(Guid.NewGuid().ToString(), FrostDkgAttestation.NewContractUid(owner.Address), owner);
            await SendStart(server, StartedFrom, start);
            var session = FrostSessionStorage.DKGSessions[start.SessionId];
            Assert.False(session.LeaderSigned);
            Widen(session);
            var limits = OneValidator();
            var path = $"/frost/dkg/round2/{start.SessionId}";
            var body2 = FrostRequestBodyLimits.MaxBytesFor(path);
            Assert.True(body2 > FrostRequestBodyLimits.SmallBodyBytes);
            try
            {
                Assert.Null(await Post(server, limits, "203.0.0.1", path, body2, null));
                Assert.True(limits.Bodies.CountedInSharedRooms() > 0);
                Assert.Null(await Post(server, limits, "203.0.1.1", path, body2, null));
            }
            finally { ServePosts(); }
        }

        /// <summary>
        /// A junk body without headers, sent slowly to a web wallet's ceremony from the endpoint its start came from, holds
        /// nothing of the ceremony's: from the height it is refused before any of it is read, and below it it is read in the
        /// room callers share. The coordinator's signed Round 2 body is read meanwhile, and another junk body while it is
        /// read is treated the same way.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ASlowJunkBodyWithoutHeaders_CannotHoldTheCoordinatorsRound2(bool atTheHeight)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight);
            using var checks = new CountedChecks();
            var limits = OneValidator();
            var (start, coordinator) = WebWalletStart();
            await SendStart(server, StartedFrom, start);
            Widen(FrostSessionStorage.DKGSessions[start.SessionId]);
            var path = $"/frost/dkg/round2/{start.SessionId}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            var wasRead = false;
            void Read(bool r) => wasRead = r;
            try
            {
                var junk = await Post(server, limits, StartedFrom, path, body, null, Read);
                if (atTheHeight) { Assert.Equal(StatusCodes.Status403Forbidden, junk); Assert.False(wasRead); }
                else { Assert.Null(junk); Assert.True(limits.Bodies.CountedInSharedRooms() > 0); }
                Assert.Null(await Post(server, limits, StartedFrom, path, body, CoordinatorPostHeaders(FrostCeremonyPostAuth.Round2Step, start.SessionId, coordinator)));
                var again = await Post(server, limits, "198.18.9.11", path, body, null, Read);
                if (atTheHeight) { Assert.Equal(StatusCodes.Status403Forbidden, again); Assert.False(wasRead); }
                else Assert.Null(again);
            }
            finally { ServePosts(); }
        }

        /// <summary>Post headers for this validator with a fresh time and nonce whose signature is not the ceremony key's: a full check that fails.</summary>
        private Dictionary<string, string> JunkSignedPostHeaders(string step, string sessionId)
        {
            var timestamp = TimeUtil.GetTime();
            var nonce = Guid.NewGuid().ToString("N");
            return new Dictionary<string, string>
            {
                [FrostCeremonyPostAuth.ForHeader] = Globals.ValidatorAddress,
                [FrostCeremonyPostAuth.TimestampHeader] = timestamp.ToString(),
                [FrostCeremonyPostAuth.NonceHeader] = nonce,
                [FrostCeremonyPostAuth.SignatureHeader] = SignedBy(Unfunded, FrostCeremonyPostAuth.Message(step, sessionId, Globals.ValidatorAddress, timestamp, nonce)),
            };
        }

        /// <summary>
        /// A copy of a web wallet's start arrives first, so the ceremony is held as started from the copier. A neighbour on
        /// the coordinator's /24 then sends large posts with headers for this validator whose signatures do not verify, until
        /// its network's count of failed checks is used and its own posts are refused unchecked. The coordinator, whose own
        /// start came here after the copy, still has its signed post read and its reads and its abort checked and answered:
        /// its failed checks are counted by its own address. The same holds for the coordinator at another address than its
        /// start's, once a signed post of its key from there has verified here.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ANeighboursBadSignatures_DoNotFillTheCoordinatorsCountOfFailedChecks_AfterACopiedStart(bool atTheHeight)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight);
            using var checks = new CountedChecks();
            const string copier = "203.0.113.80", neighbour = "198.51.100.21", elsewhere = "198.51.100.60";
            Assert.Equal(RemoteIp.Group(IPAddress.Parse(StartedFrom)), RemoteIp.Group(IPAddress.Parse(neighbour)));
            var limits = OneValidator();
            var (start, coordinator) = WebWalletStart();
            await SendStart(server, copier, start);
            await SendStart(server, StartedFrom, start);
            var session = FrostSessionStorage.DKGSessions[start.SessionId];
            Assert.Equal(copier, session.StartRemoteIp);
            Widen(session);
            var path = $"/frost/dkg/round2/{start.SessionId}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            var wasRead = false;
            void Read(bool r) => wasRead = r;

            async Task Flood()
            {
                // From ten of its addresses, the whole of its network's count.
                for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                    Assert.Equal(StatusCodes.Status403Forbidden, await Post(server, limits, Nth(neighbour, i), path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, start.SessionId), Read, hold: false));
                Assert.Equal(StatusCodes.Status429TooManyRequests, await Post(server, limits, neighbour, path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, start.SessionId), Read, hold: false));
                Assert.False(wasRead);
            }
            async Task CoordinatorIsServedFrom(string from, long at)
            {
                await Post(server, limits, from, path, body, CoordinatorPostHeaders(FrostCeremonyPostAuth.Round2Step, start.SessionId, coordinator), Read, hold: false);
                Assert.True(wasRead, $"the coordinator's signed post from {from}");
                var (status, answer) = await SendFrom(server, from, "GET", $"/frost/dkg/result/{start.SessionId}", FreshResultReadBy(coordinator.Address, coordinator.Sign, start.SessionId, at));
                Assert.True(status == HttpStatusCode.Accepted, $"the coordinator's read from {from}: {status} {answer}");
            }

            await Flood();
            await CoordinatorIsServedFrom(StartedFrom, TimeUtil.GetTime());

            // The coordinator at another address than its start's: a signed post of its from there verifies first; then the flood.
            checks.Now += 60_000;
            await Post(server, limits, elsewhere, path, body, CoordinatorPostHeaders(FrostCeremonyPostAuth.Round2Step, start.SessionId, coordinator), Read, hold: false);
            Assert.True(wasRead);
            await Flood();
            await CoordinatorIsServedFrom(elsewhere, TimeUtil.GetTime() - 2);

            // Its abort, signed by its key, is checked and taken.
            var t = TimeUtil.GetTime();
            var abort = new FrostDKGAbortRequest
            {
                SessionId = start.SessionId, LeaderAddress = start.LeaderAddress, Timestamp = t,
                LeaderSignature = coordinator.Sign(FrostDKGAbortRequest.Message(start.SessionId, start.LeaderAddress, t)),
            };
            var (abortStatus, abortBody) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/abort", body: JsonConvert.SerializeObject(abort));
            Assert.True(abortStatus == HttpStatusCode.OK, abortBody);
            Assert.True(session.IsAborted);
        }

        /// <summary>
        /// Nine copies of a web wallet's start, from nine addresses on one /64, arrive before the coordinator's own start, so
        /// every place kept for an address that delivered the start is taken before the coordinator's arrives. A neighbour on
        /// the coordinator's /24 then sends large posts with headers for this validator every 100 ms whose signatures do not
        /// verify, from one address or from ten. From one address only its own part of its network's count is checked, so
        /// the network keeps room and the coordinator's posts are checked as any other's; from ten the network's count is
        /// used, and the coordinator's first post from an address not kept yet is checked through it once. Either way the
        /// coordinator's first signed post is read, and its address earns a count of its own; the neighbour's checked posts
        /// are its addresses' parts each minute (3, or the network's 30).
        /// </summary>
        [Theory]
        [InlineData(true, 1)]
        [InlineData(false, 1)]
        [InlineData(true, 10)]
        [InlineData(false, 10)]
        public async Task ACoordinatorWhoseStartCameAfterNineCopies_IsReadOnItsFirstPost_WhileANeighbourSendsBadSignatures(bool atTheHeight, int neighbourAddresses)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight);
            using var checks = new CountedChecks();
            const string neighbour = "198.51.100.21";
            Assert.Equal(RemoteIp.Group(IPAddress.Parse(StartedFrom)), RemoteIp.Group(IPAddress.Parse(neighbour)));
            var copiers = Enumerable.Range(1, FrostSignatureChecks.KeyEndpointsPerCeremony + 1).Select(i => $"2001:db8:9:9::{i:x}").ToList();
            var limits = OneValidator();
            var (start, coordinator) = WebWalletStart();
            foreach (var copier in copiers) await SendStart(server, copier, start);
            await SendStart(server, StartedFrom, start);
            var id = start.SessionId;
            var session = FrostSessionStorage.DKGSessions[id];
            Assert.Equal(copiers[0], session.StartRemoteIp);
            Assert.False(FrostSignatureChecks.IsKeyEndpointForTests(session, StartedFrom));
            Widen(session);
            var path = $"/frost/dkg/round2/{id}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            var wasRead = false;
            void Read(bool r) => wasRead = r;

            var origin = checks.Now;
            var neighbourChecked = new List<long>();
            async Task NeighbourFor(long fromMs, long untilMs)
            {
                for (var at = fromMs; at < untilMs; at += 100)
                {
                    checks.Now = origin + at;
                    for (var a = 0; a < neighbourAddresses; a++)
                    {
                        var status = await Post(server, limits, Nth(neighbour, 3 * a), path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, id), Read, hold: false);
                        Assert.False(wasRead);
                        if (status == StatusCodes.Status403Forbidden) neighbourChecked.Add(at);
                        else Assert.Equal(StatusCodes.Status429TooManyRequests, status);
                    }
                }
            }
            await NeighbourFor(0, 1_000);
            Assert.Equal(Math.Min(3 * neighbourAddresses, FrostSignatureChecks.FailuresPerSourceAMinute), neighbourChecked.Count);

            // The coordinator's first post: read; its address now has a count of its own.
            checks.Now = origin + 1_005;
            var first = await Post(server, limits, StartedFrom, path, body, CoordinatorPostHeaders(FrostCeremonyPostAuth.Round2Step, id, coordinator), Read, hold: false);
            Assert.True(wasRead, $"the coordinator's first post: {first}");
            Assert.True(FrostSignatureChecks.IsKeyEndpointForTests(session, StartedFrom));

            // The neighbour keeps on for two minutes: the coordinator's signed reads every 2 s are all answered.
            await NeighbourFor(1_100, 120_000);
            for (var at = 2_000L; at < 120_000; at += 2_030)
            {
                checks.Now = origin + at;
                var (status, answer) = await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{id}", FreshResultReadBy(coordinator.Address, coordinator.Sign, id, TimeUtil.GetTime() - at / 1_000 % 250));
                Assert.True(status != HttpStatusCode.TooManyRequests, $"the coordinator's read at {at} ms: {status} {answer}");
            }
            var perMinute = neighbourChecked.GroupBy(t => t / 60_000).Select(g => g.Count()).ToList();
            Assert.All(perMinute, n => Assert.Equal(Math.Min(3 * neighbourAddresses, FrostSignatureChecks.FailuresPerSourceAMinute), n));
        }

        /// <summary>
        /// Two checks of one signer for one session, taken at the same time from two bonded validators' connections: the first verifies, the
        /// second, taken after it, does not. The one that did not gives back its own network's count, and the one that
        /// verified stays counted in its own. (Driven through FrostSignatureChecks itself: a route makes its check in one
        /// call, so two cannot be made to finish in this order through it.)
        /// </summary>
        [Fact]
        public async Task ChecksOfOneSignerFromTwoNetworks_EachGiveBackTheirOwnCount()
        {
            await Start();
            using var checks = new CountedChecks();
            var leader = NewKey();
            var session = HeldCeremony(4, leader);
            var fromA = FrostSignatureChecks.TakeForSession(session, leader.Address, "via:198.18.1.1");
            var fromB = FrostSignatureChecks.TakeForSession(session, leader.Address, "via:198.18.2.1");
            Assert.NotNull(fromA);
            Assert.NotNull(fromB);
            FrostSignatureChecks.NoteVerifiedForSession(session, leader.Address, "message", "signature");   // A verified: stays counted
            FrostSignatureChecks.GiveBack(fromB);                                                          // B did not verify
            FrostSignatureChecks.GiveBack(fromB);                                                          // given back once only
            Assert.Equal(1, FrostSignatureChecks.AcrossUsedForTests("network via:198.18.1.1"));
            Assert.Equal(0, FrostSignatureChecks.AcrossUsedForTests("network via:198.18.2.1"));
            Assert.Equal(1, FrostSignatureChecks.AcrossUsedForTests("leader:" + leader.Address));
        }

        /// <summary>
        /// A check taken at the end of a minute whose signature fails in the next gives back nothing from the new minute: the
        /// leader's count and the network's count over sessions each keep what the new minute took.
        /// </summary>
        [Fact]
        public async Task ACheckTakenAtAMinutesEnd_FailingInTheNext_GivesBackNothingFromTheNewMinute()
        {
            await Start();
            using var checks = new CountedChecks();
            var leader = NewKey();
            var session = HeldCeremony(4, leader);
            var late = FrostSignatureChecks.TakeForSession(session, leader.Address, "via:198.18.3.1");
            Assert.NotNull(late);
            checks.Now += 60_001; // the next minute
            var next = FrostSignatureChecks.TakeForSession(session, leader.Address, "via:198.18.3.1");
            Assert.NotNull(next);
            FrostSignatureChecks.NoteVerifiedForSession(session, leader.Address, "message", "signature");
            Assert.Equal(1, FrostSignatureChecks.AcrossUsedForTests("leader:" + leader.Address));
            Assert.Equal(1, FrostSignatureChecks.AcrossUsedForTests("network via:198.18.3.1"));
            FrostSignatureChecks.GiveBack(late); // the late one's signature did not verify
            Assert.Equal(1, FrostSignatureChecks.AcrossUsedForTests("leader:" + leader.Address));
            Assert.Equal(1, FrostSignatureChecks.AcrossUsedForTests("network via:198.18.3.1"));
        }

        /// <summary>
        /// Names counted over sessions are bounded: past the bound a new name is refused for the minute while the names
        /// already counted keep their counts, and once their minute ends room is made again.
        /// </summary>
        [Fact]
        public async Task NamesCountedOverSessions_AreBounded()
        {
            await Start();
            using var checks = new CountedChecks();
            var prior = FrostSignatureChecks.MaxAcrossSessions;
            FrostSignatureChecks.MaxAcrossSessions = 100;
            try
            {
                // Each leader's check counts two names: the leader's own and the connection's.
                for (var i = 0; FrostSignatureChecks.AcrossNamesForTests() < FrostSignatureChecks.MaxAcrossSessions; i++)
                {
                    var each = NewKey();
                    Assert.NotNull(FrostSignatureChecks.TakeForSession(HeldCeremony(4, each), each.Address, $"via:198.19.{i}.1"));
                }
                var leader = NewKey();
                var session = HeldCeremony(4, leader);
                Assert.Null(FrostSignatureChecks.TakeForSession(session, leader.Address, "via:198.18.250.1"));
                Assert.Equal(FrostSignatureChecks.MaxAcrossSessions, FrostSignatureChecks.AcrossNamesForTests());
                checks.Now += 60_001;
                Assert.NotNull(FrostSignatureChecks.TakeForSession(session, leader.Address, "via:198.18.250.1"));
                Assert.Equal(2, FrostSignatureChecks.AcrossNamesForTests());
            }
            finally { FrostSignatureChecks.MaxAcrossSessions = prior; }
        }

        /// <summary>
        /// Names whose minute has ended are dropped once the counts over sessions pass 4,096, from the first time, well
        /// before the bound of 65,536: the next new name finds only itself and what the new minute counted.
        /// </summary>
        [Fact]
        public async Task NamesWhoseMinuteEnded_AreDropped_OnceTheTablePasses4096()
        {
            await Start();
            using var checks = new CountedChecks();
            FrostSignatureChecks.CountAcrossNamesForTests(4_096);
            checks.Now += 60_001;
            var leader = NewKey();
            Assert.NotNull(FrostSignatureChecks.TakeForSession(HeldCeremony(4, leader), leader.Address, "via:198.18.251.1"));
            Assert.Equal(2, FrostSignatureChecks.AcrossNamesForTests());
        }

        /// <summary>
        /// An honest node at its busiest stays far below the bound on names counted over sessions: every one of the 200 key
        /// ceremonies a node holds at once, each led by a leader of its own and run by 64 validators, with a check from the
        /// leader and from each validator on its own connection, counts a few hundred names.
        /// </summary>
        [Fact]
        public async Task AnHonestNodeAtItsBusiest_CountsFarFewerNamesThanTheBound()
        {
            await Start();
            using var checks = new CountedChecks();
            var validators = Enumerable.Range(0, 64).Select(i => (Address: $"xValidator{i:D4}{Guid.NewGuid():N}", Via: $"via:198.18.{200 + i / 250}.{i % 250 + 1}")).ToList();
            for (var c = 0; c < FrostSessionStorage.MAX_DKG_SESSIONS; c++)
            {
                var leader = NewKey();
                var session = HeldCeremony(4, leader);
                session.ParticipantAddresses = validators.Select(v => v.Address).ToList();
                Assert.NotNull(FrostSignatureChecks.TakeForSession(session, leader.Address, $"via:198.19.{c / 250}.{c % 250 + 1}"));
                foreach (var (address, via) in validators) FrostSignatureChecks.TakeForSession(session, address, via);
            }
            var names = FrostSignatureChecks.AcrossNamesForTests();
            Assert.True(names <= 2 * FrostSessionStorage.MAX_DKG_SESSIONS + 2 * validators.Count, $"{names} names");
            Assert.True(names * 100 < FrostSignatureChecks.MaxAcrossSessions, $"{names} names");
        }

        /// <summary>
        /// The tiebreak sequence (nine copies of a web wallet's start, then the coordinator's), with a neighbour on the
        /// coordinator's /24 using its network's whole count from ten addresses, and the copiers, from their /64, sending
        /// bad signatures for the coordinator's key, four from each address, and eight more a minute. None of theirs is
        /// checked through a used count (a copier is counted by its own part of its network's count, or by a count of its
        /// own where it was kept for delivering the start), so the ceremony's checks let through are left to the
        /// coordinator: its first post is read.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task JunkCoordinatorPostsFromTheCopiers_DoNotUseTheChecksLetThroughForTheCoordinator(bool atTheHeight)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight);
            using var checks = new CountedChecks();
            const string neighbour = "198.51.100.21";
            var copiers = Enumerable.Range(1, FrostSignatureChecks.KeyEndpointsPerCeremony + 1).Select(i => $"2001:db8:9:9::{i:x}").ToList();
            var limits = OneValidator();
            var (start, coordinator) = WebWalletStart();
            foreach (var copier in copiers) await SendStart(server, copier, start);
            await SendStart(server, StartedFrom, start);
            var id = start.SessionId;
            var session = FrostSessionStorage.DKGSessions[id];
            Widen(session);
            var path = $"/frost/dkg/round2/{id}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            var wasRead = false;
            void Read(bool r) => wasRead = r;

            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                await Post(server, limits, Nth(neighbour, i), path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, id), Read, hold: false);
            Assert.Equal(FrostSignatureChecks.FailuresPerSourceAMinute, FrostSignatureChecks.FailedForTests("net:" + RemoteIp.Group(IPAddress.Parse(neighbour))));
            // Each copier address: bad signatures until it is refused, then eight more a minute from the copiers together.
            foreach (var copier in copiers)
                for (var i = 0; i <= FrostSignatureChecks.FailuresPerAddressAMinute; i++)
                    await Post(server, limits, copier, path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, id), Read, hold: false);
            // (A copier kept for the start alone has a count of its own, and spends that, not the ceremony's checks let through.)
            for (var i = 0; i < FrostSignatureChecks.ChecksThroughPerSessionAMinute; i++)
            {
                await Post(server, limits, copiers[i % copiers.Count], path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, id), Read, hold: false);
                Assert.False(wasRead);
            }

            await Post(server, limits, StartedFrom, path, body, CoordinatorPostHeaders(FrostCeremonyPostAuth.Round2Step, id, coordinator), Read, hold: false);
            Assert.True(wasRead, "the coordinator's first post");
        }

        /// <summary>
        /// A neighbour on a web wallet coordinator's /24 sends bad key ceremony starts before any start of the coordinator's
        /// arrives, from nine addresses, each until it is refused. The coordinator's own delegated start is then checked and
        /// taken (200): one address uses only its part of its network's count. Once a tenth address has used the rest, the
        /// same start again (the coordinator's retry) is still taken: it costs no check.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ANeighboursBadStarts_BeforeAnyStart_DoNotRefuseTheCoordinatorsOwnStart(bool atTheHeight)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight);
            using var checks = new CountedChecks();
            const string neighbour = "198.51.100.21";
            FrostDKGStartRequest Junk()
            {
                var (junk, key) = WebWalletStart();
                junk.BodySignature = SignedBy(Unfunded, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(junk)));
                return junk;
            }
            var refused = 0;
            for (var a = 0; a < 9; a++)
                for (var i = 0; i <= FrostSignatureChecks.FailuresPerAddressAMinute; i++)
                {
                    var (status, _) = await SendFrom(server, Nth(neighbour, 3 * a), "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(Junk()));
                    if (status == HttpStatusCode.TooManyRequests) refused++;
                    else Assert.Equal(HttpStatusCode.Forbidden, status);
                }
            Assert.Equal(9, refused);
            var (start, _) = WebWalletStart();
            await SendStart(server, StartedFrom, start);
            // A tenth address uses the rest of the network's count: the same start again is taken, for it costs no check.
            for (var i = 0; i < FrostSignatureChecks.FailuresPerAddressAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, Nth(neighbour, 27), "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(Junk()))).Status);
            Assert.Equal(FrostSignatureChecks.FailuresPerSourceAMinute, FrostSignatureChecks.FailedForTests("net:" + RemoteIp.Group(IPAddress.Parse(neighbour))));
            await SendStart(server, StartedFrom, start);
        }

        /// <summary>
        /// Ten addresses in one /24, each sending bad signatures until refused: the network's checks stay at its count, 30 a
        /// minute, three from each address. An eleventh address gets one post naming the ceremony's key checked through the
        /// used count, and no more. This is the case the coordinator's checks let through answer for its posts and reads;
        /// its start has no such check.
        /// </summary>
        [Fact]
        public async Task TenAddressesInOneNetwork_HaveItsCountBetweenThem()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            const string neighbour = "198.51.100.21";
            var limits = OneValidator();
            var (start, _) = WebWalletStart();
            await SendStart(server, StartedFrom, start);
            var id = start.SessionId;
            Widen(FrostSessionStorage.DKGSessions[id]);
            var path = $"/frost/dkg/round2/{id}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            var checkedPosts = 0;
            for (var a = 0; a < 10; a++)
                for (var i = 0; i < 5; i++)
                    if (await Post(server, limits, Nth(neighbour, 3 * a), path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, id), hold: false) == StatusCodes.Status403Forbidden)
                        checkedPosts++;
            Assert.Equal(FrostSignatureChecks.FailuresPerSourceAMinute, checkedPosts);
            // An eleventh address: as a post naming the ceremony's key from an address not kept, one is checked through the
            // used count (one of the ceremony's eight this minute), and its next is refused unchecked.
            Assert.Equal(StatusCodes.Status403Forbidden, await Post(server, limits, Nth(neighbour, 30), path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, id), hold: false));
            Assert.Equal(StatusCodes.Status429TooManyRequests, await Post(server, limits, Nth(neighbour, 30), path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, id), hold: false));
        }

        /// <summary>
        /// A copier replays, from its own address, the coordinator's signed result read and its signed Round 2 post headers.
        /// The read is answered as the copy of a read already found signed, and the post is refused by its nonce: neither is
        /// checked, and the copier's address earns no count of its own.
        /// </summary>
        [Fact]
        public async Task ReplayedCoordinatorHeaders_FromACopiersAddress_EarnNoPlace()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            const string copier = "203.0.113.81";
            var limits = OneValidator();
            var (start, coordinator) = WebWalletStart();
            await SendStart(server, copier, start);
            await SendStart(server, StartedFrom, start);
            var id = start.SessionId;
            var session = FrostSessionStorage.DKGSessions[id];
            Widen(session);
            var read = new HeaderDictionary();
            FreshResultReadBy(coordinator.Address, coordinator.Sign, id, TimeUtil.GetTime())(read);
            void Copy(IHeaderDictionary h) { foreach (var kv in read) h[kv.Key] = kv.Value; }
            Assert.Equal(HttpStatusCode.Accepted, (await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{id}", Copy)).Status);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await SendFrom(server, copier, "GET", $"/frost/dkg/result/{id}", Copy)).Status);
            var path = $"/frost/dkg/round2/{id}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            var headers = CoordinatorPostHeaders(FrostCeremonyPostAuth.Round2Step, id, coordinator);
            var wasRead = false;
            await Post(server, limits, StartedFrom, path, body, headers, r => wasRead = r, hold: false);
            Assert.True(wasRead);
            Assert.Equal(StatusCodes.Status409Conflict, await Post(server, limits, copier, path, body, headers, r => wasRead = r, hold: false));
            Assert.False(wasRead);
            Assert.True(FrostSignatureChecks.IsKeyEndpointForTests(session, StartedFrom));
            // The copier's own start delivery kept it for the start alone; the replays made it nothing more: a signature
            // made for this validator from another address takes its place.
            var spare = Enumerable.Range(0, FrostSignatureChecks.KeyEndpointsPerCeremony).Select(i => $"192.0.2.{100 + i}").ToList();
            foreach (var other in spare)
            {
                var (status, _) = await SendFrom(server, other, "GET", $"/frost/dkg/result/{id}", FreshResultReadBy(coordinator.Address, coordinator.Sign, id, TimeUtil.GetTime() - 1 - spare.IndexOf(other)));
                Assert.Equal(HttpStatusCode.Accepted, status);
            }
            Assert.False(FrostSignatureChecks.IsKeyEndpointForTests(session, copier));
        }

        /// <summary>
        /// Two leaders without a bond, at one address, each reading their ceremonies at their whole count (240 a minute each:
        /// together all a network's count before). A third leader without a bond, at another address of that /24, still has
        /// its read checked and answered: checks that verify are counted by the signer and its ceremony, not by network.
        /// </summary>
        [Fact]
        public async Task TwoCheapLeadersOnOneAddress_DoNotRefuseAThirdOnTheirNetwork()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var now = TimeUtil.GetTime();
            var answered = 0;
            foreach (var leader in new[] { NewKey(), NewKey() })
            {
                var sessions = Enumerable.Range(0, 3).Select(_ => HeldCeremony(4, leader)).ToList();
                var t = 0;
                foreach (var session in sessions)
                    for (var i = 0; i < FrostSignatureChecks.ChecksPerSessionSignerAMinute / 2; i++)
                    {
                        var (status, _) = await SendFrom(server, "203.0.113.5", "GET", $"/frost/dkg/result/{session.SessionId}", FreshResultRead(leader, session.SessionId, now - t++));
                        if (status == HttpStatusCode.Accepted) answered++;
                    }
            }
            Assert.Equal(FrostSignatureChecks.ChecksPerLeaderAMinute, answered);
            var third = NewKey();
            var own = HeldCeremony(4, third);
            var (thirdStatus, thirdBody) = await SendFrom(server, "203.0.113.6", "GET", $"/frost/dkg/result/{own.SessionId}", FreshResultRead(third, own.SessionId, now));
            Assert.True(thirdStatus == HttpStatusCode.Accepted, $"{thirdStatus} {thirdBody}");
        }

        /// <summary>
        /// The table of sources of failed checks held full (10,000) by bad signatures from many /64s, each inside its minute:
        /// as before, a bad read of a held session from a new network is refused unchecked, and a start from a new network is
        /// still checked, uncounted (refused for its signature), and the table stays at its size.
        /// </summary>
        [Fact]
        public async Task ATableOfSourcesHeldFull_RefusesANewSourcesReadUnchecked_AndChecksAStartUncounted()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            for (var n = 0; FrostSignatureChecks.SourcesForTests() < FrostSignatureChecks.MaxSources; n++)
            {
                var address = $"2001:db8:{n / 65536 % 65536:x}:{n % 65536:x}::1";
                var group = RemoteIp.Group(IPAddress.Parse(address));
                Assert.NotNull(FrostSignatureChecks.TryReserve(new FrostSignatureChecks.Source("net:" + group, Shared: false, "net:" + group, address)));
            }
            var t = TimeUtil.GetTime();
            var (status, body) = await SendFrom(server, "198.18.200.1", "GET", $"/frost/dkg/result/{id}", h =>
            {
                h[FrostReadAuth.CallerHeader] = Leader.Address; h[FrostReadAuth.TimestampHeader] = t.ToString();
                h[FrostReadAuth.SignatureHeader] = SignedBy(Unfunded, FrostReadAuth.Message(FrostReadAuth.DkgResult, id, Leader.Address, t));
                h["Sec-Fetch-Site"] = "cross-site";
            });
            Assert.True(status == HttpStatusCode.TooManyRequests, $"{status} {body}");
            var junk = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
            junk.BodySignature = SignedBy(Unfunded, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(junk)));
            var (startStatus, startBody) = await SendFrom(server, "198.18.201.1", "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(junk));
            Assert.True(startStatus == HttpStatusCode.Forbidden, $"{startStatus} {startBody}");
            Assert.Equal(FrostSignatureChecks.MaxSources, FrostSignatureChecks.SourcesForTests());
        }

        /// <summary>
        /// Checks that verify, from many fresh addresses, leave no address behind: an address is kept with its network's count
        /// only while it has a failed check counted. So nothing they do weakens the per-address part of another network's count,
        /// and a network holds no more addresses than checks it counts. Driven through the start route (300 starts signed by
        /// their own leaders, from 300 addresses of one /64) and a held session's reads.
        /// </summary>
        [Fact]
        public async Task VerifyingChecksFromManyFreshAddresses_LeaveNothingBehind_AndAnotherNetworksAddressPartsStillHold()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            for (var a = 1; a <= 300; a++)
            {
                var leader = NewKey();
                var start = NetworkStart(FrostDkgAttestation.NewContractUid(leader.Address), leader);
                await SendFrom(server, $"2001:db8:77:77::{a:x}", "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            }
            var fresh = "net:" + RemoteIp.Group(IPAddress.Parse("2001:db8:77:77::1"));
            Assert.Equal(0, FrostSignatureChecks.AddressPartsForTests(fresh));
            Assert.Equal(0, FrostSignatureChecks.FailedForTests(fresh));
            // Another network: one of its addresses has three bad reads checked, then is refused unchecked.
            var t = TimeUtil.GetTime();
            Action<IHeaderDictionary> Junk(long at) => h =>
            {
                h[FrostReadAuth.CallerHeader] = Leader.Address; h[FrostReadAuth.TimestampHeader] = at.ToString();
                h[FrostReadAuth.SignatureHeader] = SignedBy(Unfunded, FrostReadAuth.Message(FrostReadAuth.DkgResult, id, Leader.Address, at));
                h["Sec-Fetch-Site"] = "cross-site";
            };
            for (var i = 0; i < FrostSignatureChecks.FailuresPerAddressAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, "203.0.113.90", "GET", $"/frost/dkg/result/{id}", Junk(t - i))).Status);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, "203.0.113.90", "GET", $"/frost/dkg/result/{id}", Junk(t - 10))).Status);
            Assert.Equal(1, FrostSignatureChecks.AddressPartsForTests("net:" + RemoteIp.Group(IPAddress.Parse("203.0.113.90"))));
        }

        /// <summary>
        /// A neighbour on a web wallet coordinator's /24 sends bad starts from ten, or twenty, addresses, each until it is
        /// refused, so its network's count is used. The coordinator's first, never-seen delegated start, from an address of
        /// that /24 with no failed check, is still checked and taken (200).
        /// </summary>
        [Theory]
        [InlineData(10, true)]
        [InlineData(20, true)]
        [InlineData(10, false)]
        [InlineData(20, false)]
        public async Task NeighboursFillingTheCoordinatorsNetwork_DoNotRefuseItsFirstDelegatedStart(int neighbourAddresses, bool atTheHeight)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight);
            using var checks = new CountedChecks();
            const string neighbour = "198.51.100.21";
            FrostDKGStartRequest Junk()
            {
                var (junk, _) = WebWalletStart();
                junk.BodySignature = SignedBy(Unfunded, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(junk)));
                return junk;
            }
            for (var a = 0; a < neighbourAddresses; a++)
                for (var i = 0; i <= FrostSignatureChecks.FailuresPerAddressAMinute; i++)
                    await SendFrom(server, Nth(neighbour, 3 * a), "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(Junk()));
            Assert.True(FrostSignatureChecks.FailedForTests("net:" + RemoteIp.Group(IPAddress.Parse(neighbour))) >= FrostSignatureChecks.FailuresPerSourceAMinute);
            var (start, _) = WebWalletStart();
            await SendStart(server, StartedFrom, start);
        }

        /// <summary>
        /// What bad starts with fresh session ids can make this node check, a minute, once their network's count is used: an
        /// address at most its part (3), and past the network's count only one more check for each address with no failed
        /// check yet, at most FrostSignatureChecks.FirstChecksPerNetworkAMinute (256) for the network. Forty addresses of one
        /// /24 have 30 + 30 checked; three hundred of one /64 have 30 + 256. A start that verifies is counted nowhere, as before.
        /// </summary>
        [Theory]
        [InlineData("198.51.100.1", 40, 30 + 30)]
        [InlineData("2001:db8:66:66::1", 300, 30 + 256)]
        public async Task BadStartsWithFreshSessionIds_AreCheckedWithinTheAddressAndNetworkBounds(string first, int addresses, int expected)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            string At(int a)
            {
                var bytes = IPAddress.Parse(first).GetAddressBytes();
                var n = bytes[^1] + a;
                bytes[^1] = (byte)(n % 256);
                bytes[^2] = (byte)(bytes[^2] + n / 256);
                return new IPAddress(bytes).ToString();
            }
            var checkedStarts = 0;
            var perAddress = new int[addresses];
            // Each address in turn sends until it is refused.
            for (var a = 0; a < addresses; a++)
                for (var round = 0; round < 5; round++)
                {
                    var junk = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));   // a fresh session id each time
                    junk.BodySignature = SignedBy(Unfunded, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(junk)));
                    var (status, _) = await SendFrom(server, At(a), "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(junk));
                    if (status == HttpStatusCode.Forbidden) { checkedStarts++; perAddress[a]++; }
                    else Assert.Equal(HttpStatusCode.TooManyRequests, status);
                }
            Assert.All(perAddress, n => Assert.InRange(n, 0, FrostSignatureChecks.FailuresPerAddressAMinute));
            Assert.Equal(expected, checkedStarts);
        }

        /// <summary>
        /// A web wallet's ceremony whose step here has waited longer than a place's two minutes (a slow validator's Round 2,
        /// a dispute), started within the leader's window: its coordinator's reads are still checked and answered.
        /// </summary>
        [Fact]
        public async Task ADelegatedCeremonyWithASlowStep_HasItsCoordinatorStillChecked()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var session = HeldCeremony(4, NewKey());
            var key = FrostCoordinatorKeys.NewFor(session.SmartContractUID)!;
            session.ContentSigner = key.Address;
            var now = TimeUtil.GetTime();
            session.StartTimestamp = now - 200;
            session.LastProgressTimestamp = now - 200;
            var (status, body) = await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{session.SessionId}", FreshResultReadBy(key.Address, key.Sign, session.SessionId, now));
            Assert.True(status == HttpStatusCode.Accepted, $"{status} {body}");
        }

        /// <summary>
        /// The coordinator's start finds its start recorded by a copy that does not open the ceremony within the wait: it is
        /// answered 503 (its node asks again), and asked again once the copy has opened it, it is answered as already open.
        /// </summary>
        [Fact]
        public async Task ACoordinatorsStart_WhoseCopyIsSlowToOpenTheCeremony_IsAnswered503_ThenAcceptedWhenAskedAgain()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            using var steps = new StartSteps();
            var (start, _) = WebWalletStart();
            steps.Hold("before-note", 1);
            steps.Hold("noted", 1);
            var own = SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            await steps.Reached("before-note", 1);
            var copy = SendFrom(server, "203.0.113.87", "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            await steps.Reached("noted", 1);
            steps.Release("before-note", 1);
            var (status, body) = await own;
            Assert.True(status == HttpStatusCode.ServiceUnavailable, $"{status} {body}");
            steps.Release("noted", 1);
            var (copyStatus, copyBody) = await copy;
            Assert.True(copyStatus == HttpStatusCode.OK, copyBody);
            _opened.Add(start.SessionId);
            var (again, againBody) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            Assert.True(again == HttpStatusCode.OK, $"{again} {againBody}");
            Assert.Contains("already started", againBody);
        }

        /// <summary>Posts <paramref name="body"/> from <paramref name="ip"/> on a connection placed by <paramref name="limits"/>, through the FROST server's body limits.</summary>
        private static async Task<(int Status, string Body)> PostPlaced(TestServer server, FrostConnectionLimits limits, string ip, string path, string body, IDictionary<string, string> headers)
        {
            using var place = limits.TryAdmit(IPAddress.Parse(ip));
            var bytes = System.Text.Encoding.UTF8.GetBytes(body);
            var context = await server.SendAsync(c =>
            {
                c.Features.Set(place!);
                c.Request.Method = "POST";
                c.Request.Path = path;
                c.Connection.RemoteIpAddress = IPAddress.Parse(ip);
                c.Request.ContentLength = bytes.Length;
                c.Request.ContentType = "application/json";
                c.Request.Body = new System.IO.MemoryStream(bytes);
                foreach (var h in headers) c.Request.Headers[h.Key] = h.Value;
            });
            using var reader = new System.IO.StreamReader(context.Response.Body);
            return (context.Response.StatusCode, await reader.ReadToEndAsync());
        }

        /// <summary>
        /// A web wallet's share batch over 64 KiB, through the body limits with a connection place: its coordinator's post
        /// headers, from an address not kept while the coordinator's network's count is used, are checked through that count,
        /// the body is read, and the owner's signature it carries is counted as the coordinator's and checked: the batch is
        /// taken past its signatures, not refused unchecked.
        /// </summary>
        [Fact]
        public async Task ALargeDelegatedShareBatch_ThroughTheBodyLimits_IsCheckedThroughAUsedCount()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            const string neighbour = "198.51.100.21";
            var limits = OneValidator();
            var (start, coordinator) = WebWalletStart();
            await SendStart(server, "203.0.113.88", start);
            var id = start.SessionId;
            var session = FrostSessionStorage.DKGSessions[id];
            session.Round2Secret = "made";
            Widen(session);
            var junkPath = $"/frost/dkg/round2/{id}";
            var junkBody = FrostRequestBodyLimits.MaxBytesFor(junkPath);
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                await Post(server, limits, Nth(neighbour, i), junkPath, junkBody, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, id), hold: false);
            var owner = Signers[3];
            var t = TimeUtil.GetTime();
            var batch = JsonConvert.SerializeObject(new
            {
                LeaderAddress = owner.Address, Timestamp = t, LeaderSignature = SignedBy(owner, $"{id}.{owner.Address}.{t}"), Recipient = Globals.ValidatorAddress,
                AllGeneratedShares = new Dictionary<string, string> { [Signers[0].Address] = new string('a', 70 * 1024) },
            });
            Assert.True(batch.Length > FrostRequestBodyLimits.SmallBodyBytes);
            var headers = CoordinatorPostHeaders(FrostCeremonyPostAuth.SharesStep, id, coordinator);
            headers[FrostDkgLeaderAuth.ContentSignatureHeader] = coordinator.Sign(FrostDkgLeaderAuth.ContentMessage("SHARES", id, batch));
            var (status, answer) = await PostPlaced(server, limits, "198.51.100.73", $"/frost/dkg/shares/{id}", batch, headers);
            Assert.True(status != StatusCodes.Status429TooManyRequests && status != StatusCodes.Status403Forbidden && status != StatusCodes.Status503ServiceUnavailable, $"{status} {answer}");
        }

        /// <summary>
        /// A web wallet's coordinator whose first request from an address is a signed result read, while a neighbour keeps
        /// its /24's count of failed checks used from ten addresses: both of the read's signatures are checked through the
        /// used count, the read is answered, and the address earns a place of its own, so its next reads are answered too.
        /// </summary>
        [Fact]
        public async Task ACoordinatorsFirstReadFromANewAddress_IsAnswered_AndEarnsItsPlace_WhileItsNetworksCountIsUsed()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            const string neighbour = "198.51.100.21", fresh = "198.51.100.70";
            var limits = OneValidator();
            var (start, coordinator) = WebWalletStart();
            await SendStart(server, "203.0.113.82", start);
            var id = start.SessionId;
            var session = FrostSessionStorage.DKGSessions[id];
            Widen(session);
            var path = $"/frost/dkg/round2/{id}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                await Post(server, limits, Nth(neighbour, i), path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, id), hold: false);
            Assert.Equal(FrostSignatureChecks.FailuresPerSourceAMinute, FrostSignatureChecks.FailedForTests("net:" + RemoteIp.Group(IPAddress.Parse(neighbour))));
            for (var i = 0; i < 3; i++)
            {
                var (status, answer) = await SendFrom(server, fresh, "GET", $"/frost/dkg/result/{id}", FreshResultReadBy(coordinator.Address, coordinator.Sign, id, TimeUtil.GetTime() - i));
                Assert.True(status == HttpStatusCode.Accepted, $"read {i}: {status} {answer}");
                Assert.True(FrostSignatureChecks.IsKeyEndpointForTests(session, fresh));
            }
        }

        /// <summary>
        /// A node leading a creation with its own key (no bond, no delegation) uses all of its session's count while the
        /// ceremony is under way. Once the ceremony has finished, its result reads have a count of their own and are answered.
        /// </summary>
        [Fact]
        public async Task ALeaderWithoutABond_HasItsResultReadAnswered_AfterUsingItsCountWhileTheCeremonyRan()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var leader = NewKey();
            var session = HeldCeremony(4, leader);
            var now = TimeUtil.GetTime();
            for (var i = 0; i < FrostSignatureChecks.ChecksPerSessionSignerAMinute / 2; i++)
                Assert.Equal(HttpStatusCode.Accepted, (await SendFrom(server, "203.0.113.5", "GET", $"/frost/dkg/result/{session.SessionId}", FreshResultRead(leader, session.SessionId, now - i))).Status);
            // Its whole count for the minute is used.
            Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, "203.0.113.5", "GET", $"/frost/dkg/result/{session.SessionId}", FreshResultRead(leader, session.SessionId, now - 99))).Status);
            session.IsCompleted = true;
            var (status, answer) = await SendFrom(server, "203.0.113.5", "GET", $"/frost/dkg/result/{session.SessionId}", FreshResultRead(leader, session.SessionId, now - 100));
            Assert.True(status != HttpStatusCode.TooManyRequests, $"{status} {answer}");
        }

        /// <summary>Holds the starts of one ceremony at chosen steps (FrostStartup.StartStepForTests), the n-th arrival at a step until released.</summary>
        private sealed class StartSteps : IDisposable
        {
            private readonly Dictionary<string, int> _arrivals = new();
            private readonly Dictionary<(string Step, int Arrival), TaskCompletionSource> _held = new();
            private readonly Dictionary<(string Step, int Arrival), TaskCompletionSource> _reached = new();
            public StartSteps() => FrostStartup.StartStepForTests = Step;
            public void Hold(string step, int arrival) { _held[(step, arrival)] = new(TaskCreationOptions.RunContinuationsAsynchronously); Reached(step, arrival); }
            public Task Reached(string step, int arrival)
            {
                lock (_reached)
                {
                    if (!_reached.TryGetValue((step, arrival), out var r)) _reached[(step, arrival)] = r = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    return r.Task;
                }
            }
            public void Release(string step, int arrival) => _held[(step, arrival)].TrySetResult();
            public Action<string, int>? OnReach;
            private async Task Step(string step, string sessionId)
            {
                int n;
                lock (_arrivals) { _arrivals[step] = n = (_arrivals.TryGetValue(step, out var a) ? a : 0) + 1; }
                _ = Reached(step, n);
                lock (_reached) _reached[(step, n)].TrySetResult();
                OnReach?.Invoke(step, n);
                if (_held.TryGetValue((step, n), out var gate)) await gate.Task;
            }
            public void Dispose() => FrostStartup.StartStepForTests = null;
        }

        /// <summary>
        /// The coordinator's start and a copy of it, at the same moment, in the order that lost the coordinator's: its start
        /// has passed the look for an open ceremony when the copy opens it. The coordinator's start is answered as the
        /// ceremony already open (200), not refused as a start used before.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACopyOpeningTheCeremony_AfterTheCoordinatorsStartLookedForIt_LeavesTheCoordinatorsStartAccepted(bool atTheHeight)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight);
            using var checks = new CountedChecks();
            using var steps = new StartSteps();
            var (start, _) = WebWalletStart();
            steps.Hold("past-open-check", 1);
            var own = SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            await steps.Reached("past-open-check", 1);
            await SendStart(server, "203.0.113.83", start);   // the copy: opened
            steps.Release("past-open-check", 1);
            var (status, body) = await own;
            Assert.True(status == HttpStatusCode.OK, $"{status} {body}");
            Assert.Contains("already started", body);
        }

        /// <summary>
        /// The other order: the coordinator's start has passed every check when a copy of it records the start and is about
        /// to open the ceremony. The coordinator's start finds the start recorded, waits for the copy to open it, and is
        /// answered as the ceremony already open (200), not 409 "Session already exists", which its node does not ask again.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACopyRecordingTheStart_BeforeTheCoordinatorsStartDoes_LeavesTheCoordinatorsStartAccepted(bool atTheHeight)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight);
            using var checks = new CountedChecks();
            using var steps = new StartSteps();
            var (start, _) = WebWalletStart();
            steps.Hold("before-note", 1);   // the coordinator's, past every check
            steps.Hold("noted", 1);         // the copy's, recorded and not yet open
            var own = SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            await steps.Reached("before-note", 1);
            var copy = SendFrom(server, "203.0.113.84", "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            await steps.Reached("noted", 1);
            steps.OnReach = (step, _) => { if (step == "waiting-for-open") steps.Release("noted", 1); };
            steps.Release("before-note", 1);
            var (status, body) = await own;
            steps.Release("noted", 1);   // (if the coordinator's start was answered without waiting for the copy)
            var (copyStatus, copyBody) = await copy;
            _opened.Add(start.SessionId);
            Assert.True(copyStatus == HttpStatusCode.OK, $"copy: {copyStatus} {copyBody}");
            Assert.True(status == HttpStatusCode.OK, $"{status} {body}");
            Assert.Contains("already started", body);
        }

        /// <summary>
        /// A web wallet's ceremony is bound to its place as a leader without a bond is: its coordinator's reads are checked
        /// while it is under way, and refused once its place has lapsed (it is still held, for an hour).
        /// </summary>
        [Fact]
        public async Task ADelegatedCeremonysCoordinator_HasNoChecksOnceItsPlaceLapsed()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            var session = HeldCeremony(4, NewKey());
            var key = FrostCoordinatorKeys.NewFor(session.SmartContractUID)!;
            session.ContentSigner = key.Address;
            var now = TimeUtil.GetTime();
            Assert.Equal(HttpStatusCode.Accepted, (await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{session.SessionId}", FreshResultReadBy(key.Address, key.Sign, session.SessionId, now))).Status);
            session.StartTimestamp = now - 1_000;
            session.LastProgressTimestamp = now - 1_000;
            Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{session.SessionId}", FreshResultReadBy(key.Address, key.Sign, session.SessionId, now - 1))).Status);
        }

        /// <summary>
        /// A check let through a used count, taken in one minute and found to verify after the next minute began, gives back
        /// nothing of the new minute's: a check let through then, which failed, stays counted. (Driven through
        /// FrostSignatureChecks itself: a route makes its check in one call, so a minute cannot pass inside one.)
        /// </summary>
        [Fact]
        public async Task ACheckLetThroughThatVerifiesInTheNextMinute_GivesBackNothingOfThatMinutes()
        {
            await Start();
            using var checks = new CountedChecks();
            var session = HeldCeremony(4, NewKey());
            var key = session.LeaderAddress;
            var group = "net:198.51.100.0/24";
            void FillNetwork()
            {
                for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                    Assert.NotNull(FrostSignatureChecks.TryReserve(new FrostSignatureChecks.Source(group, Shared: false, group, Nth("198.51.100.21", i))));
            }
            FillNetwork();
            var origin = checks.Now;
            // A check let through at the start of a minute (it fails), and one fifty seconds into it (it is still being made).
            Assert.NotNull(FrostSignatureChecks.TryReserveFor(new FrostSignatureChecks.Source(group, Shared: false, group, "198.51.100.69"), session, key));
            checks.Now = origin + 50_000;
            var late = FrostSignatureChecks.TryReserveFor(new FrostSignatureChecks.Source(group, Shared: false, group, "198.51.100.70"), session, key);
            Assert.NotNull(late);
            // The next minute: the network's count used again, and a check let through in it that fails.
            checks.Now = origin + 61_000;
            FillNetwork();
            Assert.NotNull(FrostSignatureChecks.TryReserveFor(new FrostSignatureChecks.Source(group, Shared: false, group, "198.51.100.71"), session, key));
            Assert.Equal(1, FrostSignatureChecks.ChecksThroughUsedForTests(session));
            // The check from the last minute verifies now: it gives back nothing of this minute's.
            FrostSignatureChecks.Release(late!.Value);
            Assert.Equal(1, FrostSignatureChecks.ChecksThroughUsedForTests(session));
        }

        /// <summary>
        /// A coordinator's Round 1 read, signed for the validator it asks (FrostMPCService does so), from an address not kept
        /// while its network's count is used: checked and answered, and the address is kept as the coordinator's. The same
        /// read without that second signature (a coordinator on an earlier build) is still answered, and earns nothing.
        /// </summary>
        [Fact]
        public async Task ACoordinatorsRound1ReadSignedForThisValidator_EarnsItsAddressAPlace_AndOneWithoutItIsStillAnswered()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            const string neighbour = "198.51.100.21";
            var limits = OneValidator();
            var (start, coordinator) = WebWalletStart();
            await SendStart(server, "203.0.113.85", start);
            var id = start.SessionId;
            var session = FrostSessionStorage.DKGSessions[id];
            Widen(session);
            var path = $"/frost/dkg/round2/{id}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                await Post(server, limits, Nth(neighbour, i), path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, id), hold: false);
            Action<IHeaderDictionary> Round1Read(string? receiver) => h =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, "http://x/");
                FrostReadAuth.Sign(request, FrostReadAuth.DkgRound1, id, coordinator.Address, coordinator.Sign, receiver);
                foreach (var header in request.Headers) h[header.Key] = header.Value.Single();
            };
            var (old, oldBody) = await SendFrom(server, "198.51.100.71", "GET", $"/frost/dkg/round1/{id}", Round1Read(null));
            Assert.True(old == HttpStatusCode.OK, $"{old} {oldBody}");
            Assert.False(FrostSignatureChecks.IsKeyEndpointForTests(session, "198.51.100.71"));
            var (signed, signedBody) = await SendFrom(server, "198.51.100.70", "GET", $"/frost/dkg/round1/{id}", Round1Read(Globals.ValidatorAddress));
            Assert.True(signed == HttpStatusCode.OK, $"{signed} {signedBody}");
            Assert.True(FrostSignatureChecks.IsKeyEndpointForTests(session, "198.51.100.70"));
        }

        /// <summary>
        /// A web wallet's share batch carries its owner's signature, sent by the coordinator. Sent from an address not kept
        /// while the coordinator's network's count is used, it is counted as the coordinator's, so it is checked through that
        /// count and taken past its signatures rather than refused unchecked.
        /// </summary>
        [Fact]
        public async Task ADelegatedShareBatch_IsCountedAsTheCoordinators_AndCheckedThroughAUsedCount()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            const string neighbour = "198.51.100.21";
            var limits = OneValidator();
            var (start, coordinator) = WebWalletStart();
            await SendStart(server, "203.0.113.86", start);
            var id = start.SessionId;
            var session = FrostSessionStorage.DKGSessions[id];
            session.Round2Secret = "made";
            var junkPath = $"/frost/dkg/round2/{id}";
            Widen(session);
            var junkBody = FrostRequestBodyLimits.MaxBytesFor(junkPath);
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                await Post(server, limits, Nth(neighbour, i), junkPath, junkBody, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, id), hold: false);
            var owner = Signers[3];
            var t = TimeUtil.GetTime();
            var batch = JsonConvert.SerializeObject(new { LeaderAddress = owner.Address, Timestamp = t, LeaderSignature = SignedBy(owner, $"{id}.{owner.Address}.{t}"), Recipient = Globals.ValidatorAddress });
            var (status, answer) = await SendFrom(server, "198.51.100.72", "POST", $"/frost/dkg/shares/{id}",
                h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = coordinator.Sign(FrostDkgLeaderAuth.ContentMessage("SHARES", id, batch)), batch);
            Assert.True(status != HttpStatusCode.TooManyRequests && status != HttpStatusCode.Forbidden, $"{status} {answer}");
        }

        /// <summary>
        /// A control for what remains: with the coordinator's /24 count used from ten addresses, eight more fresh addresses
        /// of it, each sending one bad post naming the ceremony's key, use the ceremony's eight checks let through for the
        /// minute. Then the coordinator's first post from a new address of that /24 is refused unchecked (429) until the
        /// minute ends, while its post from the address it was kept at earlier is still read.
        /// </summary>
        [Fact]
        public async Task EightFreshAddressesAMinute_UseTheChecksLetThrough_AndACoordinatorAtANewAddressWaitsForTheMinute()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            const string neighbour = "198.51.100.21";
            var limits = OneValidator();
            var (start, coordinator) = WebWalletStart();
            await SendStart(server, StartedFrom, start);
            var id = start.SessionId;
            Widen(FrostSessionStorage.DKGSessions[id]);
            var path = $"/frost/dkg/round2/{id}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            var wasRead = false;
            void Read(bool r) => wasRead = r;
            await Post(server, limits, StartedFrom, path, body, CoordinatorPostHeaders(FrostCeremonyPostAuth.Round2Step, id, coordinator), Read, hold: false);
            Assert.True(wasRead);   // kept at its start's address
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                await Post(server, limits, Nth(neighbour, i), path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, id), hold: false);
            for (var a = 0; a < FrostSignatureChecks.ChecksThroughPerSessionAMinute; a++)
                Assert.Equal(StatusCodes.Status403Forbidden, await Post(server, limits, $"198.51.100.{100 + a}", path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, id), hold: false));
            Assert.Equal(StatusCodes.Status429TooManyRequests, await Post(server, limits, "198.51.100.150", path, body, CoordinatorPostHeaders(FrostCeremonyPostAuth.Round2Step, id, coordinator), Read, hold: false));
            Assert.False(wasRead);
            await Post(server, limits, StartedFrom, path, body, CoordinatorPostHeaders(FrostCeremonyPostAuth.Round2Step, id, coordinator), Read, hold: false);
            Assert.True(wasRead);
            checks.Now += 60_000;
            await Post(server, limits, "198.51.100.150", path, body, CoordinatorPostHeaders(FrostCeremonyPostAuth.Round2Step, id, coordinator), Read, hold: false);
            Assert.True(wasRead);
        }
    }
}
