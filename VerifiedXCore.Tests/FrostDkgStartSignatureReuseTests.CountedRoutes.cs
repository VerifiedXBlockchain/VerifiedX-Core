using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A vault UID made for its owner is led only by that owner; a check remembered as verified is known by its signer,
    /// message and signature, not by their text joined; a held ceremony's Round 2 set and share batch have their
    /// signatures checked within their sender's own counts (FrostSignatureChecks), never the one other networks share; and the start and backup
    /// routes, whose honest callers may have no count of their own, still check an honest caller's signature while the
    /// count every other network shares is used. Driven through the FROST routes on a test server, each request from the
    /// address it names.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private const string Junk = "203.0.113.70";

        /// <summary>The leader's own start, signed in full, for this network.</summary>
        private FrostDKGStartRequest NetworkStart(string uid, V? leader = null)
        {
            leader ??= Leader;
            var start = LeadersStart(uid, leader);
            start.Network = ConsensusMessageFormatter.NetworkName;
            start.BodySignature = SignedBy(leader, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
            return start;
        }

        /// <summary>
        /// The address <paramref name="i"/> bad signatures into a network's count sends from, starting at <paramref name="ip"/>:
        /// one address of a network uses at most FrostSignatureChecks.FailuresPerAddressAMinute of its count, so a network's
        /// whole count is used from that many addresses of it.
        /// </summary>
        private static string Nth(string ip, int i)
        {
            var bytes = IPAddress.Parse(ip).GetAddressBytes();
            bytes[^1] = (byte)(bytes[^1] + i / FrostSignatureChecks.FailuresPerAddressAMinute);
            return new IPAddress(bytes).ToString();
        }

        /// <summary>Sends <paramref name="send"/> from the network of <paramref name="from"/> (<see cref="Junk"/>) until its count is used, then once more.</summary>
        private static async Task FailuresAreCounted_ThenRefusedUnchecked(Func<string, Task<(HttpStatusCode Status, string Body)>> send, string from = Junk)
        {
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
            {
                var (status, body) = await send(Nth(from, i));
                Assert.True(status == HttpStatusCode.Forbidden, $"try {i}: {status} {body}");
            }
            // From an address that has used its part (a new one's first request naming the session's own key is checked once).
            var refused = await send(from);
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.Status);
            Assert.Contains(FrostSignatureChecks.Busy, refused.Body);
        }

        [Fact]
        public async Task AnotherLeadersStartUnderAWalletsUid_IsRefused_AndTheWalletsOwnStartIsTaken()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            var owner = Holder;
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);

            // A funded leader saw the wallet's start and sends its own, signed in full, under its own session id and the wallet's UID.
            var other = NetworkStart(uid);
            var (otherStatus, otherBody) = await SendFrom(server, Junk, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(other));
            Assert.Equal(HttpStatusCode.Forbidden, otherStatus);
            Assert.Contains("made for another owner", otherBody);
            Assert.False(FrostSessionStorage.DKGSessions.ContainsKey(other.SessionId));

            // The wallet's own start, delegated to its coordinator under the session id the raw route gives it, is taken.
            var sessionId = VerifiedXCore.Bitcoin.Controllers.VBTCController.RawCeremonySessionId(owner.Address, Globals.LastBlock.Height + 1);
            var owners = DelegatedStart(uid, owner, FrostCoordinatorKeys.NewFor(uid)!, sessionId: sessionId);
            var (status, body) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(owners));
            Assert.True(status == HttpStatusCode.OK, body);
            _opened.Add(sessionId);

            // A node-led creation, whose leader is the owner its UID was made for, is taken too.
            var nodeLed = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
            var (ledStatus, ledBody) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(nodeLed));
            Assert.True(ledStatus == HttpStatusCode.OK, ledBody);
            _opened.Add(nodeLed.SessionId);
        }

        [Fact]
        public async Task BelowTheHeight_AWebWalletsPreSignedCreationIsTaken_AndAnotherLeadersStartUnderItsUidIsNot()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1_000);
            var owner = Signers[3];
            var uid = FrostDkgAttestation.NewContractUid(owner.Address);

            var other = UnsignedStart(Guid.NewGuid().ToString(), uid, Leader);
            var (otherStatus, otherBody) = await SendFrom(server, Junk, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(other));
            Assert.Equal(HttpStatusCode.Forbidden, otherStatus);
            Assert.Contains("made for another owner", otherBody);

            var owners = UnsignedStart(Guid.NewGuid().ToString(), uid, owner);
            var (status, body) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(owners));
            Assert.True(status == HttpStatusCode.OK, body);
            _opened.Add(owners.SessionId);
        }

        /// <summary>
        /// A session id may hold "|", the separator of a read's message. Remembered by their text joined, a read the caller
        /// signed for its own session, whose id spells another session's id, a participant's address and a time, read as
        /// that participant's read of the other session, with the rest of the text as its signature.
        /// </summary>
        [Fact]
        public async Task AReadSignedForOnesOwnSession_IsNotTakenForAnotherCallersReadOfAnotherSession()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var now = TimeUtil.GetTime();
            var victim = "victim-" + Guid.NewGuid().ToString("N");
            var own = $"{victim}|{Holder.Address}|{now}";
            SigningSession Session(string id, V leader) => new()
            {
                SessionId = id, LeaderAddress = leader.Address, SignerAddresses = Signers.Select(v => v.Address).ToList(), RequiredThreshold = 51, StartMessage = "SIGN-START|x",
            };
            FrostSessionStorage.SigningSessions[victim] = Session(victim, Leader);
            FrostSessionStorage.SigningSessions[own] = Session(own, Unfunded);
            try
            {
                // The caller's read of its own session: signed, and answered.
                var t = now - 1;
                var signature = SignedBy(Unfunded, FrostReadAuth.Message(FrostReadAuth.SignRound1, own, Unfunded.Address, t));
                var ownRead = await SendFrom(server, Junk, "GET", $"/frost/sign/round1/{own}", h =>
                {
                    h[FrostReadAuth.CallerHeader] = Unfunded.Address; h[FrostReadAuth.TimestampHeader] = t.ToString(); h[FrostReadAuth.SignatureHeader] = signature;
                });
                Assert.Equal(HttpStatusCode.OK, ownRead.Status);

                // The same text, cut at other places: a participant's read of the victim's session at the time the id names.
                var carried = await SendFrom(server, Junk, "GET", $"/frost/sign/round1/{victim}", h =>
                {
                    h[FrostReadAuth.CallerHeader] = Holder.Address; h[FrostReadAuth.TimestampHeader] = now.ToString();
                    h[FrostReadAuth.SignatureHeader] = $"{Unfunded.Address}|{t}|{signature}";
                    h["Sec-Fetch-Site"] = "cross-site";
                });
                Assert.Equal(HttpStatusCode.Forbidden, carried.Status);

                // The participant's own read is answered.
                var participants = await SendFrom(server, Junk, "GET", $"/frost/sign/round1/{victim}", h =>
                {
                    var at = TimeUtil.GetTime();
                    h[FrostReadAuth.CallerHeader] = Holder.Address; h[FrostReadAuth.TimestampHeader] = at.ToString();
                    h[FrostReadAuth.SignatureHeader] = SignedBy(Holder, FrostReadAuth.Message(FrostReadAuth.SignRound1, victim, Holder.Address, at));
                });
                Assert.Equal(HttpStatusCode.OK, participants.Status);
            }
            finally
            {
                FrostSessionStorage.SigningSessions.TryRemove(victim, out _);
                FrostSessionStorage.SigningSessions.TryRemove(own, out _);
            }
        }

        /// <summary>
        /// A held ceremony's Round 2 set and share batch are taken from its leader only, signed. A body from anyone else,
        /// signed by another key, is counted with its network alone: past that network's count it is refused unchecked, and
        /// no other network's count is touched. The session here was kept from a copy of the leader's start sent from
        /// another address, so the leader's node is not the address it was started from; with the count every other network
        /// shares used, the leader's own body is still checked.
        /// </summary>
        [Theory]
        [InlineData("round2", "ROUND2")]
        [InlineData("shares", "SHARES")]
        public async Task AHeldSessionsBodyFromANonParticipant_IsCountedByItsNetwork_AndTheLeadersBodyIsStillChecked(string route, string kind)
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            const string copiedFrom = "198.18.0.77";
            var start = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
            var (copyStatus, copyBody) = await SendFrom(server, copiedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            Assert.True(copyStatus == HttpStatusCode.OK, copyBody);
            _opened.Add(start.SessionId);
            var (ownStatus, ownBody) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            Assert.True(ownStatus == HttpStatusCode.OK, ownBody);
            var id = start.SessionId;
            const string body = "{}";
            Action<IHeaderDictionary> ContentBy(V signer) => h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = SignedBy(signer, FrostDkgLeaderAuth.ContentMessage(kind, id, body));

            await FailuresAreCounted_ThenRefusedUnchecked(from => SendFrom(server, from, "POST", $"/frost/dkg/{route}/{id}", ContentBy(Unfunded), body));
            // The leader's own key over another body: its key is the signer's, so each is refused only by the full check of the
            // signature, and is counted the same way.
            var otherBody = FrostDkgLeaderAuth.ContentMessage(kind, id, "{\"other\":1}");
            var leadersOverOther = SignedBy(Leader, otherBody);
            Assert.True(VerifiedXCore.Services.SignatureService.VerifySignature(Leader.Address, otherBody, leadersOverOther));
            await FailuresAreCounted_ThenRefusedUnchecked(from => SendFrom(server, from, "POST", $"/frost/dkg/{route}/{id}",
                h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = leadersOverOther, body), from: "203.0.115.70");
            // Another network has a count of its own.
            Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, "203.0.114.1", "POST", $"/frost/dkg/{route}/{id}", ContentBy(Unfunded), body)).Status);

            // The count every other network shares is used; the leader's node, from an address that did not start the
            // session, has its body checked and taken past its signature.
            await SharedCountUsed(server);
            var fromLeader = await SendFrom(server, StartedFrom, "POST", $"/frost/dkg/{route}/{id}", ContentBy(Leader), body);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, fromLeader.Status);
            Assert.DoesNotContain(FrostSignatureChecks.Busy, fromLeader.Body);
            Assert.DoesNotContain("signed by its leader", fromLeader.Body);
            Assert.DoesNotContain("sent by its leader, signed", fromLeader.Body);
        }

        /// <summary>
        /// A share batch whose content its leader signed, and whose own leader signature (in the body) is another key's: the
        /// session's leader could have this validator check the second for nothing. It is counted with the sender's network alone.
        /// </summary>
        [Fact]
        public async Task AShareBatchWhoseBodySignatureDoesNotVerify_IsCounted_AndPastTheCountRefusedUnchecked()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            FrostSessionStorage.DKGSessions[id].Round2Secret = "made"; // this validator has made its Round 2
            var t = TimeUtil.GetTime();
            var body = JsonConvert.SerializeObject(new { LeaderAddress = Leader.Address, Timestamp = t, LeaderSignature = SignedBy(Unfunded, $"{id}.{Leader.Address}.{t}") });
            Action<IHeaderDictionary> content = h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = SignedBy(Leader, FrostDkgLeaderAuth.ContentMessage("SHARES", id, body));

            await FailuresAreCounted_ThenRefusedUnchecked(from => SendFrom(server, from, "POST", $"/frost/dkg/shares/{id}", content, body));

            // The leader's own key over another time than the batch names: refused only by the full check, counted the same way.
            var otherTime = $"{id}.{Leader.Address}.{t + 1}";
            var leadersOverOther = SignedBy(Leader, otherTime);
            Assert.True(VerifiedXCore.Services.SignatureService.VerifySignature(Leader.Address, otherTime, leadersOverOther));
            var wrongTime = JsonConvert.SerializeObject(new { LeaderAddress = Leader.Address, Timestamp = t, LeaderSignature = leadersOverOther });
            await FailuresAreCounted_ThenRefusedUnchecked(from => SendFrom(server, from, "POST", $"/frost/dkg/shares/{id}",
                h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = SignedBy(Leader, FrostDkgLeaderAuth.ContentMessage("SHARES", id, wrongTime)), wrongTime), from: "203.0.115.70");
        }

        /// <summary>
        /// With the count every other network shares used, the leader's node, from its own address, has its real Round 2 set
        /// taken (this validator makes its Round 2 from every participant's commitment) and then its share batch, whose own
        /// leader signature is checked as well.
        /// </summary>
        [Fact]
        public async Task WithTheSharedCountUsed_TheLeadersRealRound2AndShareBatchAreTaken()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            var session = FrostSessionStorage.DKGSessions[id];
            await SharedCountUsed(server);

            // Every other participant's real commitment, at its place in the ceremony.
            var sorted = session.ParticipantAddresses.OrderBy(a => a, StringComparer.Ordinal).ToList();
            var minSigners = (ushort)FrostDkgAttestation.CeremonyThreshold(sorted.Count, session.RequiredThreshold, session.RekeyOf);
            var set = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < sorted.Count; i++)
            {
                if (sorted[i] == Globals.ValidatorAddress) { set[sorted[i]] = session.Round1Commitments[sorted[i]]; continue; }
                var (commitment, _, error) = FrostNative.DKGRound1Generate((ushort)(i + 1), (ushort)sorted.Count, minSigners);
                Assert.Equal(FrostNative.SUCCESS, error);
                set[sorted[i]] = commitment;
            }
            var round2 = JsonConvert.SerializeObject(set);
            var (round2Status, round2Body) = await SendFrom(server, StartedFrom, "POST", $"/frost/dkg/round2/{id}",
                h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = SignedBy(Leader, FrostDkgLeaderAuth.ContentMessage("ROUND2", id, round2)), round2);
            Assert.True(round2Status == HttpStatusCode.OK, round2Body);
            Assert.False(string.IsNullOrEmpty(session.Round2Secret));

            var myId = FrostStartup.BuildAddressToIdentifierMap(session.ParticipantAddresses)[Globals.ValidatorAddress];
            var dealer = sorted.First(a => a != Globals.ValidatorAddress);
            var t = TimeUtil.GetTime();
            var batch = JsonConvert.SerializeObject(new
            {
                LeaderAddress = Leader.Address, Timestamp = t, LeaderSignature = SignedBy(Leader, $"{id}.{Leader.Address}.{t}"),
                AllGeneratedShares = new Newtonsoft.Json.Linq.JObject { [dealer] = new Newtonsoft.Json.Linq.JObject { [myId] = FrostShareCrypto.Prefix + "AAAA" }.ToString(Formatting.None) },
            });
            var (batchStatus, batchBody) = await SendFrom(server, StartedFrom, "POST", $"/frost/dkg/shares/{id}",
                h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = SignedBy(Leader, FrostDkgLeaderAuth.ContentMessage("SHARES", id, batch)), batch);
            Assert.True(batchStatus == HttpStatusCode.OK, batchBody);
        }

        /// <summary>
        /// On a counted route, a connection the FROST server placed as a funded validator's (FrostConnectionLimits) is counted
        /// by its own address: with its network's count used by another of its addresses, the same address without the place
        /// is refused unchecked, and the placed connection is still checked, up to its own count.
        /// </summary>
        [Fact]
        public async Task OnARound2Set_AConnectionPlacedAsAFundedValidators_IsCountedByItsOwnAddress()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            const string validatorIp = "198.51.100.30";
            var limits = new FrostConnectionLimits(() => new[] { validatorIp });
            limits.ReadValidators();
            using var place = limits.TryAdmit(IPAddress.Parse(validatorIp));
            Assert.NotNull(place!.ValidatorAddress);
            var id = (await StartedCeremony(server)).SessionId;
            const string body = "{}";

            async Task<(HttpStatusCode Status, string Body)> Bad(string from, bool placed)
            {
                var context = await server.SendAsync(c =>
                {
                    c.Request.Method = "POST";
                    c.Request.Path = $"/frost/dkg/round2/{id}";
                    c.Connection.RemoteIpAddress = IPAddress.Parse(from);
                    if (placed) c.Features.Set(place);
                    c.Request.Headers[FrostDkgLeaderAuth.ContentSignatureHeader] = SignedBy(Unfunded, FrostDkgLeaderAuth.ContentMessage("ROUND2", id, body));
                    var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                    c.Request.Body = new System.IO.MemoryStream(bytes);
                    c.Request.ContentLength = bytes.Length;
                    c.Request.ContentType = "application/json";
                });
                using var reader = new System.IO.StreamReader(context.Response.Body);
                return ((HttpStatusCode)context.Response.StatusCode, await reader.ReadToEndAsync());
            }

            // Another address of the validator's network uses that network's count.
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await Bad(Nth("198.51.100.31", i), placed: false)).Status);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Bad("198.51.100.31", placed: false)).Status);

            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await Bad(validatorIp, placed: true)).Status);
            var refused = await Bad(validatorIp, placed: true);
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.Status);
            Assert.Contains(FrostSignatureChecks.Busy, refused.Body);
        }

        private object StoreBody(V owner, V signer)
        {
            var timestamp = TimeUtil.GetTime();
            var blob = FrostKeyBackupService.RandomNonceBlobPrefix + Convert.ToBase64String(new byte[200]);
            var hash = new string('a', 64);
            var groupKey = "02" + new string('b', 64);
            var uid = "vault-" + Guid.NewGuid().ToString("N") + ":1";
            var message = FrostKeyBackupService.BuildStoreSignMessage(owner.Address, uid, timestamp, 1, groupKey, hash, blob);
            return new
            {
                OwnerAddress = owner.Address, SmartContractUID = uid, EncryptedBlob = blob, PlaintextHash = hash, GroupPublicKey = groupKey,
                Version = 1, Timestamp = timestamp, Signature = SignedBy(signer, message),
            };
        }

        private object RecoverBody(V requester, V signer)
        {
            var timestamp = TimeUtil.GetTime();
            var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var peer = FrostHolderIdentity.Current;
            return new
            {
                RequesterAddress = requester.Address, PeerAddress = peer, Timestamp = timestamp, Nonce = nonce,
                Signature = SignedBy(signer, FrostKeyBackupService.BuildRecoverySignMessage(requester.Address, peer, timestamp, nonce)),
            };
        }

        /// <summary>
        /// Uses the count every network without one of its own shares, as failed checks from four networks would: no route
        /// for a session this node holds counts there any more, so it is filled here. Returns the id of a ceremony held here.
        /// </summary>
        private async Task<string> SharedCountUsed(TestServer server)
        {
            var id = (await StartedCeremony(server)).SessionId;
            for (var n = 0; n < FrostSignatureChecks.FailuresAMinuteFromOthers / FrostSignatureChecks.FailuresPerSourceAMinute; n++)
                for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                    Assert.NotNull(FrostSignatureChecks.TryReserve(new FrostSignatureChecks.Source($"net:203.0.{200 + n}.0/24", Shared: true)));
            Assert.Null(FrostSignatureChecks.TryReserve(new FrostSignatureChecks.Source("net:192.0.2.0/24", Shared: true)));
            return id;
        }

        /// <summary>
        /// A session kept from a copy of its leader's start sent from another address: bad reads naming the leader, from
        /// four networks, are each refused past their own network's count, and use no count another network has. The
        /// leader's node, from its own address, then has its Round 1 read checked and answered, so it is not left out.
        /// </summary>
        [Fact]
        public async Task ASessionKeptFromACopy_TheLeadersRound1ReadIsAnswered_AfterBadReadsFromFourNetworks()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var start = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
            Assert.Equal(HttpStatusCode.OK, (await SendFrom(server, "198.18.0.77", "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start))).Status);
            _opened.Add(start.SessionId);
            Assert.Equal(HttpStatusCode.OK, (await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start))).Status);
            var id = start.SessionId;
            var path = $"/frost/dkg/round1/{id}";
            Action<IHeaderDictionary> Read(V signer) => h =>
            {
                var t = TimeUtil.GetTime();
                h[FrostReadAuth.CallerHeader] = Leader.Address; h[FrostReadAuth.TimestampHeader] = t.ToString();
                h[FrostReadAuth.SignatureHeader] = SignedBy(signer, FrostReadAuth.Message(FrostReadAuth.DkgRound1, id, Leader.Address, t));
                h["Sec-Fetch-Site"] = "cross-site";
            };

            var networks = FrostSignatureChecks.FailuresAMinuteFromOthers / FrostSignatureChecks.FailuresPerSourceAMinute;
            for (var n = 0; n < networks; n++)
            {
                for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                    Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, Nth($"203.0.{200 + n}.1", i), "GET", path, Read(Unfunded))).Status);
                Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, $"203.0.{200 + n}.2", "GET", path, Read(Unfunded))).Status);
            }

            var leaders = await SendFrom(server, StartedFrom, "GET", path, Read(Leader));
            Assert.True(leaders.Status == HttpStatusCode.OK, $"{leaders.Status} {leaders.Body}");
        }

        private const string Shared = "192.0.2.1";

        // The start and backup routes count their signatures with their sender's own source (a bonded validator's address,
        // or its network alone), never in the count other networks share: their honest callers may be any node. These
        // controls pin that an honest caller of each is not blocked while that shared count is used; they are not tests of
        // an attack (TheStartAndBackupRoutes_AreCounted_AndHonestCallersPassWhileJunkFloods is).

        [Fact]
        public async Task UncountedRoute_AnOwnersNodesKeyCeremonyStart_IsNotBlockedWhileTheSharedCountIsUsed()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            await SharedCountUsed(server);

            var start = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
            var (status, body) = await SendFrom(server, Shared, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            Assert.True(status == HttpStatusCode.OK, body);
            _opened.Add(start.SessionId);

            // So is a web wallet's start, delegated to its coordinator.
            var uid = FrostDkgAttestation.NewContractUid(Holder.Address);
            var delegated = DelegatedStart(uid, Holder, FrostCoordinatorKeys.NewFor(uid)!,
                sessionId: VerifiedXCore.Bitcoin.Controllers.VBTCController.RawCeremonySessionId(Holder.Address, Globals.LastBlock.Height + 1));
            var (delegatedStatus, delegatedBody) = await SendFrom(server, "192.0.2.2", "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(delegated));
            Assert.True(delegatedStatus == HttpStatusCode.OK, delegatedBody);
            _opened.Add(delegated.SessionId);
        }

        [Fact]
        public async Task UncountedRoute_ASigningStartsLeaderSignature_IsNotBlockedWhileTheSharedCountIsUsed()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            await SharedCountUsed(server);

            var t = TimeUtil.GetTime();
            var id = Guid.NewGuid().ToString();
            var start = new FrostSigningStartRequest
            {
                SessionId = id, SmartContractUID = "vault-" + Guid.NewGuid().ToString("N") + ":1", LeaderAddress = Leader.Address, Timestamp = t,
                LeaderSignature = SignedBy(Leader, $"{id}.{Leader.Address}.{t}"),
                SignerAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51, MessageHash = new string('a', 64),
            };
            var (status, body) = await SendFrom(server, Shared, "POST", "/frost/sign/start", body: JsonConvert.SerializeObject(start));
            // Past the leader's signature: refused later, for the spend this fixture has none of.
            Assert.NotEqual(HttpStatusCode.TooManyRequests, status);
            Assert.DoesNotContain("Invalid leader signature", body);
            Assert.DoesNotContain(FrostSignatureChecks.Busy, body);
        }

        [Fact]
        public async Task UncountedRoute_AnOwnersBackupStore_IsNotBlockedWhileTheSharedCountIsUsed()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            FrostPeerKeyBackup.ForgetStoreRequests();
            await SharedCountUsed(server);

            var (status, body) = await SendFrom(server, Shared, "POST", "/frost/backup/store", body: JsonConvert.SerializeObject(StoreBody(Leader, Leader)));
            Assert.NotEqual(HttpStatusCode.TooManyRequests, status);
            Assert.DoesNotContain("Invalid signature", body);
            Assert.DoesNotContain(FrostSignatureChecks.Busy, body);
        }

        [Fact]
        public async Task UncountedRoute_ARecoveryRequest_IsNotBlockedWhileTheSharedCountIsUsed()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            await SharedCountUsed(server);

            var (status, body) = await SendFrom(server, Shared, "POST", "/frost/backup/recover", body: JsonConvert.SerializeObject(RecoverBody(Leader, Leader)));
            Assert.NotEqual(HttpStatusCode.TooManyRequests, status);
            Assert.DoesNotContain("Invalid signature", body);
            Assert.DoesNotContain(FrostSignatureChecks.Busy, body);
        }

        /// <summary>
        /// A connection the FROST server placed as a funded validator's (FrostConnectionLimits) has a count of its own: its
        /// reads are checked while its network's count is used by another of its addresses, and once its own is used they
        /// are refused unchecked. The same address without that place is counted with its network.
        /// </summary>
        [Fact]
        public async Task AConnectionPlacedAsAFundedValidators_HasItsOwnCount()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            const string validatorIp = "198.51.100.30";
            var limits = new FrostConnectionLimits(() => new[] { validatorIp });
            limits.ReadValidators();
            using var place = limits.TryAdmit(IPAddress.Parse(validatorIp));
            Assert.NotNull(place);
            Assert.NotNull(place!.ValidatorAddress);
            var id = (await StartedCeremony(server)).SessionId;
            var path = $"/frost/dkg/result/{id}";

            async Task<(HttpStatusCode Status, string Body)> BadRead(bool placed, string from = validatorIp)
            {
                var context = await server.SendAsync(c =>
                {
                    var t = TimeUtil.GetTime();
                    c.Request.Method = "GET";
                    c.Request.Path = path;
                    c.Connection.RemoteIpAddress = IPAddress.Parse(from);
                    if (placed) c.Features.Set(place);
                    c.Request.Headers[FrostReadAuth.CallerHeader] = Leader.Address;
                    c.Request.Headers[FrostReadAuth.TimestampHeader] = t.ToString();
                    c.Request.Headers[FrostReadAuth.SignatureHeader] = SignedBy(Unfunded, FrostReadAuth.Message(FrostReadAuth.DkgResult, id, Leader.Address, t));
                    c.Request.Headers["Sec-Fetch-Site"] = "cross-site";
                });
                using var reader = new System.IO.StreamReader(context.Response.Body);
                return ((HttpStatusCode)context.Response.StatusCode, await reader.ReadToEndAsync());
            }

            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await BadRead(placed: false, from: Nth("198.51.100.31", i))).Status);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await BadRead(placed: false, from: "198.51.100.31")).Status);
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await BadRead(placed: true)).Status);
            var refused = await BadRead(placed: true);
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.Status);
            Assert.Contains(FrostSignatureChecks.Busy, refused.Body);
        }

        /// <summary>
        /// A participant's reads, each signed afresh, in numbers past the counts of networks: answered up to the session's
        /// own count of that participant's checks (FrostSignatureChecks.ChecksPerSessionSignerAMinute), which keeps those
        /// that verify, and none of them uses the count of its network or of the others, so a bad read from either is still
        /// checked. Past the session's count the participant is refused unchecked until its minute is over.
        /// </summary>
        [Fact]
        public async Task FreshSignedReadsInVolume_AreAnsweredUpToTheSessionsCount_AndUseNoNetworksCount()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            var path = $"/frost/dkg/result/{id}";
            var now = TimeUtil.GetTime();
            Action<IHeaderDictionary> Read(V signer, long at) => h =>
            {
                h[FrostReadAuth.CallerHeader] = Holder.Address; h[FrostReadAuth.TimestampHeader] = at.ToString();
                h[FrostReadAuth.SignatureHeader] = SignedBy(signer, FrostReadAuth.Message(FrostReadAuth.DkgResult, id, Holder.Address, at));
                h["Sec-Fetch-Site"] = "cross-site";
            };

            // A participant's read carries one signature: one check each.
            var reads = FrostSignatureChecks.ChecksPerSessionSignerAMinute;
            Assert.True(reads > FrostSignatureChecks.FailuresPerSourceAMinute);
            for (var i = 0; i < reads; i++)
            {
                var (status, body) = await SendFrom(server, Junk, "GET", path, Read(Holder, now - i));
                Assert.True(status != HttpStatusCode.Forbidden && status != HttpStatusCode.TooManyRequests, $"read {i}: {status} {body}");
            }
            var past = await SendFrom(server, Junk, "GET", path, Read(Holder, now - reads));
            Assert.Equal(HttpStatusCode.TooManyRequests, past.Status);
            // Any read naming that participant is now refused unchecked, whoever sends it; the networks' counts are untouched,
            // so a bad read naming another participant, from either network, is still checked.
            Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, Junk, "GET", path, Read(Unfunded, now))).Status);
            Action<IHeaderDictionary> NamingLeader(V signer) => h =>
            {
                h[FrostReadAuth.CallerHeader] = Leader.Address; h[FrostReadAuth.TimestampHeader] = now.ToString();
                h[FrostReadAuth.SignatureHeader] = SignedBy(signer, FrostReadAuth.Message(FrostReadAuth.DkgResult, id, Leader.Address, now));
                h["Sec-Fetch-Site"] = "cross-site";
            };
            Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, Junk, "GET", path, NamingLeader(Unfunded))).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, "192.0.2.1", "GET", path, NamingLeader(Unfunded))).Status);
            checks.Now += 60_000;
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await SendFrom(server, Junk, "GET", path, Read(Holder, now - reads - 1))).Status);
        }
    }
}
