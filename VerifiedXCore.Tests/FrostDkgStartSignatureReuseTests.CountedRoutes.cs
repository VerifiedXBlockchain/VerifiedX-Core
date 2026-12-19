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
    /// message and signature, not by their text joined; and the signature checks of the key ceremony and signing starts,
    /// of a held ceremony's Round 2 set and share batch and of the backup routes are made within
    /// their sender's counts (FrostSignatureChecks), as the reads' are. Driven through the FROST routes on a test server,
    /// each request from the address it names.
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

        /// <summary>Sends <paramref name="send"/> from <see cref="Junk"/> until its network's count is used, then once more.</summary>
        private static async Task FailuresAreCounted_ThenRefusedUnchecked(Func<string, Task<(HttpStatusCode Status, string Body)>> send)
        {
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
            {
                var (status, body) = await send(Junk);
                Assert.True(status == HttpStatusCode.Forbidden, $"try {i}: {status} {body}");
            }
            var refused = await send(Junk);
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

        [Fact]
        public async Task KeyCeremonyStartsWhoseSignaturesDoNotVerify_AreCounted_AndPastTheCountRefusedUnchecked()
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();

            // The whole start signed by another key.
            await FailuresAreCounted_ThenRefusedUnchecked(from =>
            {
                var start = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
                start.BodySignature = SignedBy(Unfunded, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                return SendFrom(server, from, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            });

            // A leader's start from a network with room is checked and taken. One from the counted network is refused
            // unchecked, a delegated one as well.
            var leaders = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
            var (status, body) = await SendFrom(server, StartedFrom, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(leaders));
            Assert.True(status == HttpStatusCode.OK, body);
            _opened.Add(leaders.SessionId);
            var uid = FrostDkgAttestation.NewContractUid(Holder.Address);
            var delegated = DelegatedStart(uid, Holder, FrostCoordinatorKeys.NewFor(uid)!);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, Junk, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(delegated))).Status);

            // A minute on, a session signature that does not verify (the whole start verifying) is counted too.
            checks.Now += 60_000;
            await FailuresAreCounted_ThenRefusedUnchecked(from =>
            {
                var start = NetworkStart(FrostDkgAttestation.NewContractUid(Leader.Address));
                start.LeaderSignature = SignedBy(Unfunded, $"{start.SessionId}.{start.LeaderAddress}.{start.Timestamp}");
                start.BodySignature = SignedBy(Leader, FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                return SendFrom(server, from, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            });

            // And a delegation its owner did not sign.
            checks.Now += 60_000;
            await FailuresAreCounted_ThenRefusedUnchecked(from =>
            {
                var forged = FrostDkgAttestation.NewContractUid(Holder.Address);
                var coordinator = FrostCoordinatorKeys.NewFor(forged)!;
                var start = DelegatedStart(forged, Holder, coordinator);
                start.DelegationSignature = SignedBy(Unfunded, FrostDkgLeaderAuth.DelegationMessage(start.Network, forged, coordinator.Address));
                start.BodySignature = coordinator.Sign(FrostDkgLeaderAuth.StartMessage(FrostDkgLeaderAuth.StartBodyHash(start)));
                return SendFrom(server, from, "POST", "/frost/dkg/start", body: JsonConvert.SerializeObject(start));
            });
        }

        [Fact]
        public async Task SigningStartsWhoseLeaderSignatureDoesNotVerify_AreCounted_AndPastTheCountRefusedUnchecked()
        {
            using var server = await ParticipantServer();
            using var checks = new CountedChecks();
            FrostSigningStartRequest Start()
            {
                var t = TimeUtil.GetTime();
                var id = Guid.NewGuid().ToString();
                return new FrostSigningStartRequest
                {
                    SessionId = id, SmartContractUID = "vault-" + Guid.NewGuid().ToString("N") + ":1", LeaderAddress = Leader.Address, Timestamp = t,
                    LeaderSignature = SignedBy(Unfunded, $"{id}.{Leader.Address}.{t}"),
                    SignerAddresses = Signers.Select(s => s.Address).ToList(), RequiredThreshold = 51, MessageHash = new string('a', 64),
                };
            }
            await FailuresAreCounted_ThenRefusedUnchecked(from => SendFrom(server, from, "POST", "/frost/sign/start", body: JsonConvert.SerializeObject(Start())));

            // A start whose leader signature verifies is checked on past it, from another network.
            var signed = Start();
            signed.LeaderSignature = SignedBy(Leader, $"{signed.SessionId}.{signed.LeaderAddress}.{signed.Timestamp}");
            var (status, body) = await SendFrom(server, "192.0.2.1", "POST", "/frost/sign/start", body: JsonConvert.SerializeObject(signed));
            Assert.NotEqual(HttpStatusCode.TooManyRequests, status);
            Assert.DoesNotContain("Invalid leader signature", body);
        }

        /// <summary>
        /// A held ceremony's Round 2 set and share batch are taken from its leader only, signed: a body from anyone else,
        /// signed by another key, is counted with its network, and the leader's node, at the address it started the session
        /// from, keeps its own count.
        /// </summary>
        [Theory]
        [InlineData("round2", "ROUND2")]
        [InlineData("shares", "SHARES")]
        public async Task AHeldSessionsBodyFromANonParticipant_IsCounted_AndTheLeadersNodeKeepsItsOwnCount(string route, string kind)
        {
            using var server = await ParticipantServer();
            using var gate = new SignedStartsFrom(Globals.LastBlock.Height + 1);
            using var checks = new CountedChecks();
            var id = (await StartedCeremony(server)).SessionId;
            const string body = "{}";
            Action<IHeaderDictionary> ContentBy(V signer) => h => h[FrostDkgLeaderAuth.ContentSignatureHeader] = SignedBy(signer, FrostDkgLeaderAuth.ContentMessage(kind, id, body));

            await FailuresAreCounted_ThenRefusedUnchecked(from => SendFrom(server, from, "POST", $"/frost/dkg/{route}/{id}", ContentBy(Unfunded), body));

            // Every other network is counted together with it: four of them use the count all share.
            for (var n = 1; n < FrostSignatureChecks.FailuresAMinuteFromOthers / FrostSignatureChecks.FailuresPerSourceAMinute; n++)
                for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                    Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, $"203.0.{114 + n}.1", "POST", $"/frost/dkg/{route}/{id}", ContentBy(Unfunded), body)).Status);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await SendFrom(server, "192.0.2.1", "POST", $"/frost/dkg/{route}/{id}", ContentBy(Unfunded), body)).Status);

            // The leader's node is still checked.
            var fromLeader = await SendFrom(server, StartedFrom, "POST", $"/frost/dkg/{route}/{id}", ContentBy(Unfunded), body);
            Assert.Equal(HttpStatusCode.Forbidden, fromLeader.Status);
            Assert.DoesNotContain(FrostSignatureChecks.Busy, fromLeader.Body);
        }

        /// <summary>
        /// A share batch whose content its leader signed, and whose own leader signature (in the body) is another key's: the
        /// session's leader could have this validator check the second for nothing. It is counted with the sender's network.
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

        [Fact]
        public async Task BackupStoresAndRecoveriesWhoseSignaturesDoNotVerify_AreCounted_AndPastTheCountRefusedUnchecked()
        {
            using var server = await ParticipantServer();
            using var checks = new CountedChecks();
            FrostPeerKeyBackup.ForgetStoreRequests();

            await FailuresAreCounted_ThenRefusedUnchecked(from => SendFrom(server, from, "POST", "/frost/backup/store", body: JsonConvert.SerializeObject(StoreBody(Leader, Unfunded))));
            checks.Now += 60_000;
            await FailuresAreCounted_ThenRefusedUnchecked(from => SendFrom(server, from, "POST", "/frost/backup/recover", body: JsonConvert.SerializeObject(RecoverBody(Leader, Unfunded))));

            // The owner's own store, from another network, is checked and gets past its signature.
            var (status, body) = await SendFrom(server, "192.0.2.1", "POST", "/frost/backup/store", body: JsonConvert.SerializeObject(StoreBody(Leader, Leader)));
            Assert.NotEqual(HttpStatusCode.TooManyRequests, status);
            Assert.DoesNotContain("Invalid signature", body);
        }

        /// <summary>
        /// A connection the FROST server placed as a funded validator's (FrostConnectionLimits) has a count of its own: it
        /// is checked while every other network shares a count that is used, and once its own is used it is refused
        /// unchecked. The same address without that place is counted with the others.
        /// </summary>
        [Fact]
        public async Task AConnectionPlacedAsAFundedValidators_HasItsOwnCount()
        {
            using var server = await ParticipantServer();
            using var checks = new CountedChecks();
            FrostPeerKeyBackup.ForgetStoreRequests();
            const string validatorIp = "198.51.100.30";
            var limits = new FrostConnectionLimits(() => new[] { validatorIp });
            limits.ReadValidators();
            using var place = limits.TryAdmit(IPAddress.Parse(validatorIp));
            Assert.NotNull(place);
            Assert.NotNull(place!.ValidatorAddress);

            async Task<(HttpStatusCode Status, string Body)> Store(string from, bool placed)
            {
                var context = await server.SendAsync(c =>
                {
                    c.Request.Method = "POST";
                    c.Request.Path = "/frost/backup/store";
                    c.Connection.RemoteIpAddress = IPAddress.Parse(from);
                    if (placed) c.Features.Set(place);
                    var bytes = System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(StoreBody(Leader, Unfunded)));
                    c.Request.Body = new System.IO.MemoryStream(bytes);
                    c.Request.ContentLength = bytes.Length;
                    c.Request.ContentType = "application/json";
                });
                using var reader = new System.IO.StreamReader(context.Response.Body);
                return ((HttpStatusCode)context.Response.StatusCode, await reader.ReadToEndAsync());
            }

            // Every other network's count is used.
            for (var n = 0; n < FrostSignatureChecks.FailuresAMinuteFromOthers / FrostSignatureChecks.FailuresPerSourceAMinute; n++)
                for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                    Assert.Equal(HttpStatusCode.Forbidden, (await Store($"203.0.{113 + n}.1", placed: false)).Status);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Store("192.0.2.1", placed: false)).Status);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Store(validatorIp, placed: false)).Status);

            // The validator's placed connection is still checked, up to its own count.
            for (var i = 0; i < FrostSignatureChecks.FailuresPerSourceAMinute; i++)
                Assert.Equal(HttpStatusCode.Forbidden, (await Store(validatorIp, placed: true)).Status);
            var refused = await Store(validatorIp, placed: true);
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.Status);
            Assert.Contains(FrostSignatureChecks.Busy, refused.Body);
        }

        /// <summary>
        /// A participant's reads, each signed afresh, in numbers past every count: all answered, and none of them uses the
        /// count of its network or of the others, so a bad read from either is still checked.
        /// </summary>
        [Fact]
        public async Task FreshSignedReadsInVolume_AreAllAnswered_AndUseNoCount()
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

            var reads = FrostSignatureChecks.FailuresAMinuteFromOthers + FrostSignatureChecks.FailuresPerSourceAMinute;
            for (var i = 0; i < reads; i++)
            {
                var (status, body) = await SendFrom(server, Junk, "GET", path, Read(Holder, now - i));
                Assert.True(status != HttpStatusCode.Forbidden && status != HttpStatusCode.TooManyRequests, $"read {i}: {status} {body}");
            }
            Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, Junk, "GET", path, Read(Unfunded, now))).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendFrom(server, "192.0.2.1", "GET", path, Read(Unfunded, now))).Status);
        }
    }
}
