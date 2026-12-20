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
        private (FrostDKGStartRequest Start, FrostCoordinatorKey Coordinator) WebWalletStart()
        {
            var owner = Signers[3];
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
        /// by leaders without a bond, capped by the neighbours' network. The coordinator's reads of its own ceremony are all
        /// answered meanwhile: its checks are counted by its key, not by the network it shares.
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
            Assert.Equal(FrostSignatureChecks.ChecksPerNetworkAMinute / 2, cheapAnswered);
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
            const string copier = "203.0.113.80", neighbour = "198.51.100.21", elsewhere = "198.51.100.22";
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
                for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                    Assert.Equal(StatusCodes.Status403Forbidden, await Post(server, limits, neighbour, path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, start.SessionId), Read, hold: false));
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
        /// the coordinator's /24 then sends a large post with headers for this validator every 100 ms whose signature does
        /// not verify: each one checked uses its network's count of failed checks, and the rest are refused unchecked. For ten
        /// minutes the coordinator asks as its node does (FrostMPCService.SendRetryingBusy: again 2 s after a "too many"
        /// answer; a 30 ms round trip taken here), three tries of its signed Round 2 post, then three of its signed result
        /// read, over and over. Records what happens: every one of its tries is refused unchecked, so none of its signatures
        /// is ever checked here and its address never earns a count of its own; the neighbour's checked posts stay at its
        /// network's count each minute. Once the neighbour stops, the coordinator's next post, a minute on, is read.
        /// </summary>
        [Fact]
        public async Task ACoordinatorWhoseStartCameAfterNineCopies_IsRefusedUncheckedForTenMinutes_WhileANeighbourKeepsItsNetworksCountUsed()
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            using var checks = new CountedChecks();
            const string neighbour = "198.51.100.21";
            Assert.Equal(RemoteIp.Group(IPAddress.Parse(StartedFrom)), RemoteIp.Group(IPAddress.Parse(neighbour)));
            var copiers = Enumerable.Range(1, FrostSignatureChecks.KeyEndpointsPerCeremony + 1).Select(i => $"2001:db8:9:9::{i:x}").ToList();
            Assert.Single(copiers.Select(c => RemoteIp.Group(IPAddress.Parse(c))).Distinct());
            var limits = OneValidator();
            var (start, coordinator) = WebWalletStart();
            foreach (var copier in copiers) await SendStart(server, copier, start);
            await SendStart(server, StartedFrom, start);
            var id = start.SessionId;
            var session = FrostSessionStorage.DKGSessions[id];
            Assert.True(session.LeaderSigned);
            Assert.Equal(coordinator.Address, session.ContentSigner);
            Assert.Equal(copiers[0], session.StartRemoteIp);
            Widen(session);
            var path = $"/frost/dkg/round2/{id}";
            var body = FrostRequestBodyLimits.MaxBytesFor(path);
            Assert.True(body > FrostRequestBodyLimits.SmallBodyBytes);
            var wasRead = false;
            void Read(bool r) => wasRead = r;

            const long neighbourEveryMs = 100, retryMs = 2_000, roundTripMs = 30, ceremonyMs = 10 * 60_000;
            var origin = checks.Now;
            var neighbourChecked = new List<long>();
            var tries = new List<(long AtMs, string What, int Status, bool Answered)>();
            long nextNeighbour = 0, nextCoordinator = 1_005;
            while (nextCoordinator < ceremonyMs)
            {
                if (nextNeighbour <= nextCoordinator)
                {
                    checks.Now = origin + nextNeighbour;
                    // One post; while it is checked (and fails), another at once, until one is refused unchecked.
                    while (true)
                    {
                        var status = await Post(server, limits, neighbour, path, body, JunkSignedPostHeaders(FrostCeremonyPostAuth.Round2Step, id), Read, hold: false);
                        Assert.False(wasRead);
                        if (status == StatusCodes.Status429TooManyRequests) break;
                        Assert.Equal(StatusCodes.Status403Forbidden, status);
                        neighbourChecked.Add(nextNeighbour);
                    }
                    nextNeighbour += neighbourEveryMs;
                    continue;
                }
                checks.Now = origin + nextCoordinator;
                if (tries.Count / 3 % 2 == 0)
                {
                    var status = await Post(server, limits, StartedFrom, path, body, CoordinatorPostHeaders(FrostCeremonyPostAuth.Round2Step, id, coordinator), Read, hold: false);
                    tries.Add((nextCoordinator, "post", status ?? 0, wasRead));
                }
                else
                {
                    var (status, _) = await SendFrom(server, StartedFrom, "GET", $"/frost/dkg/result/{id}", FreshResultReadBy(coordinator.Address, coordinator.Sign, id, TimeUtil.GetTime()));
                    tries.Add((nextCoordinator, "read", (int)status, status != HttpStatusCode.TooManyRequests));
                }
                nextCoordinator += retryMs + roundTripMs;
            }

            var answered = tries.Where(t => t.Answered).ToList();
            var summary = $"{tries.Count} tries ({tries.Count(t => t.What == "post")} posts, {tries.Count(t => t.What == "read")} reads); statuses "
                + string.Join(", ", tries.GroupBy(t => $"{t.What} {t.Status}").Select(g => $"{g.Key} x{g.Count()}"))
                + (answered.Count > 0 ? $"; first answered at {answered[0].AtMs} ms ({answered[0].What} {answered[0].Status})" : "; none answered");
            Assert.True(tries.Count > 250, summary);
            Assert.True(answered.Count == 0, summary);
            Assert.All(tries, t => Assert.Equal(StatusCodes.Status429TooManyRequests, t.Status));
            // The neighbour's checked posts: its network's count, in each of the ten minutes.
            var perMinute = neighbourChecked.GroupBy(t => t / 60_000).Select(g => g.Count()).ToList();
            Assert.Equal(10, perMinute.Count);
            Assert.All(perMinute, n => Assert.Equal(FrostSignatureChecks.FailuresPerSourceAMinute, n));

            // The neighbour stops: a minute on, the coordinator's post is checked and read.
            checks.Now = origin + ceremonyMs + 60_000;
            await Post(server, limits, StartedFrom, path, body, CoordinatorPostHeaders(FrostCeremonyPostAuth.Round2Step, id, coordinator), Read, hold: false);
            Assert.True(wasRead, summary);
        }

        /// <summary>
        /// Two checks of one signer for one session, taken at the same time from two networks: the first verifies, the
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
            var fromA = FrostSignatureChecks.TakeForSession(session, leader.Address, "net:198.18.1.0/24");
            var fromB = FrostSignatureChecks.TakeForSession(session, leader.Address, "net:198.18.2.0/24");
            Assert.NotNull(fromA);
            Assert.NotNull(fromB);
            FrostSignatureChecks.NoteVerifiedForSession(session, leader.Address, "message", "signature");   // A verified: stays counted
            FrostSignatureChecks.GiveBack(fromB);                                                          // B did not verify
            FrostSignatureChecks.GiveBack(fromB);                                                          // given back once only
            Assert.Equal(1, FrostSignatureChecks.AcrossUsedForTests("network net:198.18.1.0/24"));
            Assert.Equal(0, FrostSignatureChecks.AcrossUsedForTests("network net:198.18.2.0/24"));
            Assert.Equal(1, FrostSignatureChecks.AcrossUsedForTests("leader:" + leader.Address));
        }
    }
}
