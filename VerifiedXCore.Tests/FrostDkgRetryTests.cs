using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VerifiedXCore.Utilities;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Mainnet report: a vBTC vault key ceremony with 162 validators finished on 159 and failed, because the contract
    /// needs an attestation from every participant - so any 3 nodes, by accident or on purpose, could block vault
    /// creation. The coordinator now drops the participants that caused a failed attempt and reruns (each attempt under
    /// its own contract UID), and the culprit is identified correctly: Round 1 commitments are checked by the coordinator,
    /// Round 2 shares by their recipients (Feldman check), and recipients' reports are resolved so a dishonest participant
    /// cannot remove honest ones for free.
    /// </summary>
    [Collection("FrostDkgRetry")]
    public class FrostDkgRetryTests : IDisposable
    {
        private readonly bool _priorLibrary = Globals.FrostFFIAvailable;

        public FrostDkgRetryTests()
        {
            FrostMPCService.RecentDkgFailures.Clear();
            FrostMPCService.UnshownDkgFailures.Clear();
            Globals.FrostFFIAvailable = true;   // the ceremonies here run on a node whose FROST library passed its check
        }

        public void Dispose()
        {
            Globals.FrostFFIAvailable = _priorLibrary;
            FrostMPCService.AttemptRunnerForTests = null;
            FrostMPCService.RecentDkgFailures.Clear();
            FrostMPCService.UnshownDkgFailures.Clear();
        }

        private static string Id(int i) => i.ToString("x").PadLeft(64, '0');

        /// <summary>Each dealer's Round 2 secret from the last RealDkg (what it finishes Round 3 with).</summary>
        private readonly Dictionary<int, string> _round2Secrets = new();

        /// <summary>
        /// Every participant of an honest ceremony finishes with the same public key package, byte for byte, so the hash
        /// each signs into its attestation (FrostDkgAttestation.KeyPackageHash) is the same for all; a participant given
        /// another dealer's commitments finishes with another package (fourth review, round 3).
        /// </summary>
        [Fact]
        public void HonestParticipants_FinishWithTheSamePublicKeyPackage_AndOneGivenOtherCommitmentsDoesNot()
        {
            const int n = 3, min = 2;
            var (commitments, sharesByDealer) = RealDkg(n, min);
            string Finish(int me, string[] seen, Dictionary<int, JObject> shares)
            {
                // Each participant's own Round 2 secret: run Round 2 again for it from the commitments it saw.
                var others = new JObject();
                for (int j = 1; j <= n; j++) if (j != me) others[Id(j)] = JToken.Parse(seen[j]);
                var received = new JObject();
                for (int j = 1; j <= n; j++) if (j != me) received[Id(j)] = shares[j][Id(me)];
                var (gpk, keyPackage, pubkeyPackage, err) = FrostNative.DKGRound3Finalize(_round2Secrets[me], others.ToString(Newtonsoft.Json.Formatting.None), received.ToString(Newtonsoft.Json.Formatting.None));
                Assert.Equal(FrostNative.SUCCESS, err);
                Assert.False(string.IsNullOrEmpty(pubkeyPackage));
                return pubkeyPackage;
            }
            var packages = Enumerable.Range(1, n).Select(i => Finish(i, commitments, sharesByDealer)).ToList();
            Assert.Single(packages.Distinct());
            Assert.Single(packages.Select(FrostDkgAttestation.KeyPackageHash).Distinct());

            // Participant 1 is given another commitment for dealer 2 (and a share that matches it): it does not finish
            // with the package the others finished with.
            var (other2, other2Secret, e1) = FrostNative.DKGRound1Generate(2, n, min);
            Assert.Equal(FrostNative.SUCCESS, e1);
            var for2 = new JObject { [Id(1)] = JToken.Parse(commitments[1]), [Id(3)] = JToken.Parse(commitments[3]) };
            var (other2Shares, _, e2) = FrostNative.DKGRound2GenerateShares(other2Secret, for2.ToString(Newtonsoft.Json.Formatting.None));
            Assert.Equal(FrostNative.SUCCESS, e2);
            var seenBy1 = (string[])commitments.Clone();
            seenBy1[2] = other2;
            var sharesSeenBy1 = new Dictionary<int, JObject>(sharesByDealer) { [2] = JObject.Parse(other2Shares) };
            var seen = new JObject();
            for (int j = 2; j <= n; j++) seen[Id(j)] = JToken.Parse(seenBy1[j]);
            var received = new JObject();
            for (int j = 2; j <= n; j++) received[Id(j)] = sharesSeenBy1[j][Id(1)];
            var (_, _, misled, err) = FrostNative.DKGRound3Finalize(_round2Secrets[1], seen.ToString(Newtonsoft.Json.Formatting.None), received.ToString(Newtonsoft.Json.Formatting.None));
            Assert.True(err != FrostNative.SUCCESS || misled != packages[1], "a participant given other commitments finished with the same package");
        }

        // ── Round 2 share check (recipient side) ─────────────────────────────────────────────────────────────────

        /// <summary>A real n-participant Round 1 and the plaintext Round 2 shares each dealer produces.</summary>
        private (string[] Commitments, Dictionary<int, JObject> SharesByDealer) RealDkg(int n, int min)
        {
            var commitments = new string[n + 1];
            var secrets = new string[n + 1];
            for (ushort i = 1; i <= n; i++)
            {
                var (c, s, e) = FrostNative.DKGRound1Generate(i, (ushort)n, (ushort)min);
                Assert.Equal(FrostNative.SUCCESS, e);
                (commitments[i], secrets[i]) = (c, s);
            }
            var shares = new Dictionary<int, JObject>();
            for (int dealer = 1; dealer <= n; dealer++)
            {
                var others = new JObject();
                for (int j = 1; j <= n; j++) if (j != dealer) others[Id(j)] = JToken.Parse(commitments[j]);
                var (sh, round2Secret, err) = FrostNative.DKGRound2GenerateShares(secrets[dealer], others.ToString(Newtonsoft.Json.Formatting.None));
                Assert.Equal(FrostNative.SUCCESS, err);
                shares[dealer] = JObject.Parse(sh);
                _round2Secrets[dealer] = round2Secret;
            }
            return (commitments, shares);
        }

        [Fact]
        public void HonestShares_MatchTheirDealersCommitment()
        {
            var (commitments, shares) = RealDkg(5, 3);
            for (int dealer = 1; dealer <= 5; dealer++)
                for (int recipient = 1; recipient <= 5; recipient++)
                    if (recipient != dealer)
                        Assert.True(FrostDkgBlame.ShareMatchesCommitment(shares[dealer][Id(recipient)]!.ToString(), commitments[dealer], Id(recipient)));
        }

        [Fact]
        public void ABadShare_IsAttributedToItsDealer()
        {
            var (commitments, shares) = RealDkg(5, 3);
            // The share meant for participant 3, checked as if it were participant 2's: wrong evaluation point.
            Assert.False(FrostDkgBlame.ShareMatchesCommitment(shares[1][Id(3)]!.ToString(), commitments[1], Id(2)));
            // Dealer 1's share checked against dealer 4's commitment.
            Assert.False(FrostDkgBlame.ShareMatchesCommitment(shares[1][Id(2)]!.ToString(), commitments[4], Id(2)));
            // A tampered signing share.
            var tampered = (JObject)shares[1][Id(2)]!.DeepClone();
            var hex = (string)tampered["signing_share"]!;
            tampered["signing_share"] = (hex[0] == '0' ? "1" : "0") + hex.Substring(1);
            Assert.False(FrostDkgBlame.ShareMatchesCommitment(tampered.ToString(), commitments[1], Id(2)));
            // Unreadable input never counts as a match.
            Assert.False(FrostDkgBlame.ShareMatchesCommitment("garbage", commitments[1], Id(2)));
            Assert.False(FrostDkgBlame.ShareMatchesCommitment(shares[1][Id(2)]!.ToString(), "garbage", Id(2)));
        }

        // ── Round 1 commitment check (coordinator side) ──────────────────────────────────────────────────────────

        private static (List<string> Participants, Dictionary<string, string> Packages) Round1(int n, int min)
        {
            var participants = Enumerable.Range(0, n).Select(i => "R" + i.ToString("D3") + new string('v', 30)).ToList();
            var ids = FrostStartup.BuildAddressToIdentifierMap(participants);
            var packages = new Dictionary<string, string>();
            foreach (var a in participants)
            {
                var (c, _, e) = FrostNative.DKGRound1Generate((ushort)Convert.ToInt32(ids[a], 16), (ushort)n, (ushort)min);
                Assert.Equal(FrostNative.SUCCESS, e);
                packages[a] = c;
            }
            return (participants, packages);
        }

        [Fact]
        public void ValidRound1Packages_AreAllAccepted()
        {
            var (participants, packages) = Round1(7, 4);
            Assert.Empty(FrostDkgBlame.InvalidRound1Packages(packages, participants, 4)!);
        }

        [Fact]
        public void ValidRound1Packages_AtMainnetSize_AreAccepted()
        {
            var (participants, packages) = Round1(162, 83);
            Assert.Empty(FrostDkgBlame.InvalidRound1Packages(packages, participants, 83)!);
        }

        [Fact]
        public void InvalidRound1Packages_AreNamed()
        {
            var (participants, packages) = Round1(9, 5);
            var badProof = JObject.Parse(packages[participants[2]]);
            var proof = (string)badProof["proof_of_knowledge"]!;
            badProof["proof_of_knowledge"] = proof.Substring(0, proof.Length - 1) + (proof[^1] == '0' ? "1" : "0");
            packages[participants[2]] = badProof.ToString();                                  // invalid proof of knowledge
            packages[participants[4]] = Round1(9, 3).Packages.Values.First();                  // wrong commitment length (and identifier)
            packages[participants[6]] = "not json";                                             // unreadable
            packages[participants[7]] = packages[participants[8]];                              // another participant's package

            var invalid = FrostDkgBlame.InvalidRound1Packages(packages, participants, 5)!;
            Assert.Equal(new[] { participants[2], participants[4], participants[6], participants[7] }.OrderBy(a => a), invalid.OrderBy(a => a));
        }

        /// <summary>
        /// A participant serves its own Round 1 commitment. One that serves it padded (read the same by the library) is
        /// named by the leader at Round 1: relayed, the padded package is refused at Round 2 by every participant that
        /// takes only the library's form, and those honest participants would be dropped instead of its sender.
        /// </summary>
        [Fact]
        public void ARound1PackageNotInTheLibrarysForm_IsNamed_AndOnlyIt()
        {
            var (participants, packages) = Round1(5, 3);
            packages[participants[1]] = packages[participants[1]].Insert(1, new string(' ', 50_000));

            var invalid = FrostDkgBlame.InvalidRound1Packages(packages, participants, 3)!;

            Assert.Equal(new[] { participants[1] }, invalid.ToArray());
        }

        // ── Resolving recipients' reports ────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Reports were weighed by count, so two colluding validators could name one honest dealer and have only it
        /// dropped, attempt after attempt. A report is now settled by the share: the dealer reveals the one-time key it
        /// sealed the share with, the relayed ciphertext opens, and the share is checked against the dealer's commitment
        /// (fourth review, round 9). Real library, real sealing.
        /// </summary>
        [Fact]
        public void AReportedShare_IsShownGoodOrBad_ByTheKeyItWasSealedWith()
        {
            var (commitments, shares) = RealDkg(4, 3);
            using var recipientKey = new NBitcoin.Key();
            var recipientPub = Convert.ToHexString(recipientKey.PubKey.ToBytes()).ToLowerInvariant();
            const string sid = "session";

            // An honest dealer's share, reported as bad: the revealed key opens it and it matches (the report was false).
            var good = FrostShareCrypto.Seal(shares[1][Id(2)]!.ToString(), recipientPub, sid, Id(2), out var goodKey);
            Assert.True(FrostDkgBlame.DisputedShareIsGood(good, goodKey, recipientPub, sid, Id(2), commitments[1]));

            // A dealer that sealed another recipient's share, or a tampered one: shown bad.
            var wrongPoint = FrostShareCrypto.Seal(shares[1][Id(3)]!.ToString(), recipientPub, sid, Id(2), out var wrongPointKey);
            Assert.False(FrostDkgBlame.DisputedShareIsGood(wrongPoint, wrongPointKey, recipientPub, sid, Id(2), commitments[1]));
            var tampered = (JObject)shares[1][Id(2)]!.DeepClone();
            var hex = (string)tampered["signing_share"]!;
            tampered["signing_share"] = (hex[0] == '0' ? "1" : "0") + hex.Substring(1);
            var bad = FrostShareCrypto.Seal(tampered.ToString(), recipientPub, sid, Id(2), out var badKey);
            Assert.False(FrostDkgBlame.DisputedShareIsGood(bad, badKey, recipientPub, sid, Id(2), commitments[1]));

            // A dealer that gives no key, or a key that is not the share's: shown bad (the dealer is dropped).
            Assert.False(FrostDkgBlame.DisputedShareIsGood(good, null, recipientPub, sid, Id(2), commitments[1]));
            Assert.False(FrostDkgBlame.DisputedShareIsGood(good, wrongPointKey, recipientPub, sid, Id(2), commitments[1]));
            // Sealed for another session or identifier: it does not open as this one.
            Assert.False(FrostDkgBlame.DisputedShareIsGood(good, goodKey, recipientPub, "other", Id(2), commitments[1]));

            // The recipient opens the same ciphertext with its own key, as it always did.
            Assert.True(FrostShareCrypto.TryOpen(good, recipientKey.ToBytes(), sid, Id(2), out var opened));
            Assert.Equal(shares[1][Id(2)]!.ToString(), opened);
        }

        /// <summary>
        /// An S3C vault's deposit address is its group key, and only a few of its own validators attest it: three
        /// self-declared S3C validators could name any Taproot address as their vault's (round 11). Its proof carries each
        /// participant's Round 1 constant term with a BIP340 signature, made with the term's secret, over this vault's UID,
        /// owner and group key; the terms sum to the group key. FROST's own proofs of knowledge, bound only to a
        /// participant's position, could be copied from a pending creation into another (round 12): a possession
        /// signature names its vault. Checked with the library's own secrets and finished key.
        /// </summary>
        [Fact]
        public void APossessionProof_HoldsForItsVaultAndTheLibrarysKey_AndForNoOther()
        {
            var participants = new List<string> { "xA", "xB", "xC" };
            var ids = FrostStartup.BuildAddressToIdentifierMap(participants);
            var packages = new Dictionary<string, string>();
            var secrets = new Dictionary<string, string>();
            foreach (var p in participants)
            {
                var (c, s, e) = FrostNative.DKGRound1Generate((ushort)Convert.ToInt32(ids[p], 16), 3, 2);
                Assert.Equal(FrostNative.SUCCESS, e);
                (packages[p], secrets[p]) = (c, s);
            }
            // The library's finished group key.
            var round2 = new Dictionary<string, JObject>();
            var round2Secrets = new Dictionary<string, string>();
            foreach (var p in participants)
            {
                var others = new JObject();
                foreach (var o in participants.Where(o => o != p)) others[ids[o]] = JToken.Parse(packages[o]);
                var (sh, secret2, err) = FrostNative.DKGRound2GenerateShares(secrets[p], others.ToString(Newtonsoft.Json.Formatting.None));
                Assert.Equal(FrostNative.SUCCESS, err);
                (round2[p], round2Secrets[p]) = (JObject.Parse(sh), secret2);
            }
            var me = participants[0];
            var r1 = new JObject(); var r2 = new JObject();
            foreach (var o in participants.Where(o => o != me)) { r1[ids[o]] = JToken.Parse(packages[o]); r2[ids[o]] = round2[o][ids[me]]; }
            var (groupKey, _, _, finishErr) = FrostNative.DKGRound3Finalize(round2Secrets[me], r1.ToString(Newtonsoft.Json.Formatting.None), r2.ToString(Newtonsoft.Json.Formatting.None));
            Assert.Equal(FrostNative.SUCCESS, finishErr);

            // Each participant signs for its own vault, from its own Round 1 secret.
            const string uid = "vault-uid", owner = "xOwner";
            var proof = new FrostDkgAttestation.Proof
            {
                Round1Proofs = participants.ToDictionary(p => p, p => FrostDkgAttestation.SignPossession(secrets[p], uid, owner, groupKey)!),
            };
            Assert.All(participants, p => Assert.Equal((string)JObject.Parse(packages[p])["commitment"]![0]!, proof.Round1Proofs[p].ConstantTerm));
            var canonical = FrostDkgAttestation.Canonical(participants);
            Assert.Null(FrostDkgAttestation.KeyPossessionRefusal(proof, canonical, groupKey, uid, owner));
            // Copied into another vault (another UID or owner): refused.
            Assert.NotNull(FrostDkgAttestation.KeyPossessionRefusal(proof, canonical, groupKey, "another-uid", owner));
            Assert.NotNull(FrostDkgAttestation.KeyPossessionRefusal(proof, canonical, groupKey, uid, "xSomeoneElse"));
            // Someone else's key: refused.
            var stranger = Convert.ToHexString(new NBitcoin.Key().PubKey.TaprootInternalKey.ToBytes()).ToLowerInvariant();
            Assert.NotNull(FrostDkgAttestation.KeyPossessionRefusal(proof, canonical, stranger, uid, owner));
            // A term moved to sum to the stranger's key carries no signature that holds: refused.
            var forged = new FrostDkgAttestation.Proof { Round1Proofs = new Dictionary<string, FrostDkgAttestation.Round1Proof>(proof.Round1Proofs) };
            forged.Round1Proofs[me] = new FrostDkgAttestation.Round1Proof { ConstantTerm = "02" + stranger, PossessionSignature = forged.Round1Proofs[me].PossessionSignature };
            Assert.NotNull(FrostDkgAttestation.KeyPossessionRefusal(forged, canonical, stranger, uid, owner));
            Assert.NotNull(FrostDkgAttestation.KeyPossessionRefusal(new FrostDkgAttestation.Proof(), canonical, groupKey, uid, owner));
        }

        /// <summary>
        /// A recipient refused a padded or extended share package and the coordinator, opening the same share, ruled it
        /// good: the honest recipient was dropped (round 12). Both now take the share in one form, rebuilt from its signing
        /// share alone; the library's own packages are already in that form.
        /// </summary>
        [Fact]
        public void AShare_IsTakenInOneForm_OnBothSidesOfADispute()
        {
            var (commitments, shares) = RealDkg(3, 2);
            var real = shares[1][Id(2)]!.ToString(Newtonsoft.Json.Formatting.None);
            Assert.True(JToken.DeepEquals(JObject.Parse(real), JObject.Parse(FrostDkgBlame.CanonicalShare(real)!)));
            var padded = (JObject)shares[1][Id(2)]!.DeepClone();
            padded["padding"] = new string('x', 1_000);
            Assert.Equal(FrostDkgBlame.CanonicalShare(real), FrostDkgBlame.CanonicalShare(padded.ToString()));
            Assert.Null(FrostDkgBlame.CanonicalShare("{\"signing_share\":\"zz\"}"));
            using var recipientKey = new NBitcoin.Key();
            var recipientPub = Convert.ToHexString(recipientKey.PubKey.ToBytes()).ToLowerInvariant();
            var sealedPadded = FrostShareCrypto.Seal(padded.ToString(), recipientPub, "s", Id(2), out var key);
            Assert.True(FrostDkgBlame.DisputedShareIsGood(sealedPadded, key, recipientPub, "s", Id(2), commitments[1]));
            // Wider than a package can be: neither side takes it, so the coordinator rules with the recipient.
            var wide = (JObject)shares[1][Id(2)]!.DeepClone();
            wide["padding"] = new JArray(Enumerable.Repeat(0, FrostSessionStorage.MAX_PARTICIPANTS + 17));
            Assert.Null(FrostDkgBlame.CanonicalShare(wide.ToString()));
            var sealedWide = FrostShareCrypto.Seal(wide.ToString(), recipientPub, "s", Id(2), out var wideKey);
            Assert.False(FrostDkgBlame.DisputedShareIsGood(sealedWide, wideKey, recipientPub, "s", Id(2), commitments[1]));
        }

        /// <summary>
        /// The dealer reveals a share's key only against its recipient's signed report about that share: the share is
        /// the reporting recipient's own, which it holds already. Nobody else (a coordinator collecting shares) gets one.
        /// </summary>
        [Fact]
        public async Task TheRevealRoute_AnswersOnlyTheRecipientsSignedReport()
        {
            var dealer = new EllipticCurve.PrivateKey("secp256k1");
            var dealerPub = "04" + Convert.ToHexString(dealer.publicKey().toString()).ToLowerInvariant();
            var dealerAddress = VerifiedXCore.Data.AccountData.GetHumanAddress(dealerPub);
            var recipient = new EllipticCurve.PrivateKey("secp256k1");
            var recipientPub = "04" + Convert.ToHexString(recipient.publicKey().toString()).ToLowerInvariant();
            var recipientAddress = VerifiedXCore.Data.AccountData.GetHumanAddress(recipientPub);
            var other = new EllipticCurve.PrivateKey("secp256k1");
            var otherPub = "04" + Convert.ToHexString(other.publicKey().toString()).ToLowerInvariant();
            var otherAddress = VerifiedXCore.Data.AccountData.GetHumanAddress(otherPub);
            var participants = new List<string> { dealerAddress, recipientAddress, otherAddress };
            var ids = FrostStartup.BuildAddressToIdentifierMap(participants);
            var session = new DKGSession { SessionId = Guid.NewGuid().ToString(), SmartContractUID = "sc", LeaderAddress = otherAddress, ParticipantAddresses = participants,
                StartTimestamp = TimeUtil.GetTime(), LastProgressTimestamp = TimeUtil.GetTime(), StartBodyHash = "start-hash" };
            session.Round1Commitments[dealerAddress] = "{\"commitment\":[\"dealer\"]}";
            session.Round1Commitments[recipientAddress] = "{\"commitment\":[\"recipient\"]}";
            session.Round1Commitments[otherAddress] = "{\"commitment\":[\"other\"]}";
            string Report(string accuser, string accused, string? start = null, string? accuserCommitment = null) =>
                FrostDkgBlame.AccusationMessage(session.SessionId, start ?? session.StartBodyHash, accuser, accused,
                    accuserCommitment ?? session.Round1Commitments[accuser], session.Round1Commitments[accused]);
            session.SealEphemerals[ids[recipientAddress]] = "ab".PadLeft(64, '0');
            session.SealEphemerals[ids[otherAddress]] = "cd".PadLeft(64, '0');
            Assert.True(FrostSessionStorage.DKGSessions.TryAdd(session.SessionId, session));
            var priorValidator = Globals.ValidatorAddress;
            Globals.ValidatorAddress = dealerAddress;
            try
            {
                using var server = new Microsoft.AspNetCore.TestHost.TestServer(new Microsoft.AspNetCore.Hosting.WebHostBuilder().UseStartup<FrostStartup>());
                var client = server.CreateClient();
                async Task<(System.Net.HttpStatusCode Code, string Body)> Reveal(string accuser, string signature)
                {
                    var response = await client.PostAsync($"/frost/dkg/reveal/{session.SessionId}",
                        new System.Net.Http.StringContent(JsonConvert.SerializeObject(new { Accuser = accuser, Signature = signature }), System.Text.Encoding.UTF8, "application/json"));
                    return (response.StatusCode, await response.Content.ReadAsStringAsync());
                }
                string Sign(EllipticCurve.PrivateKey key, string pub, string message) => VerifiedXCore.Services.SignatureService.CreateSignature(message, key, pub);

                // The recipient's own signed report: its share's key.
                var (code, body) = await Reveal(recipientAddress, Sign(recipient, recipientPub, Report(recipientAddress, dealerAddress)));
                Assert.Equal(System.Net.HttpStatusCode.OK, code);
                Assert.Equal("ab".PadLeft(64, '0'), (string)JObject.Parse(body)["EphemeralKey"]!);
                // Somebody else's signature on that recipient's behalf, or a report about another dealer: nothing.
                (code, _) = await Reveal(recipientAddress, Sign(other, otherPub, Report(recipientAddress, dealerAddress)));
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, code);
                (code, _) = await Reveal(recipientAddress, Sign(recipient, recipientPub, Report(recipientAddress, otherAddress)));
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, code);
                // A report made in another session under this id (another start) holds for none other (round 11).
                (code, _) = await Reveal(recipientAddress, Sign(recipient, recipientPub, Report(recipientAddress, dealerAddress, start: "another-start")));
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, code);
                // ... nor for another session of the same id and start (a replaced or restarted one): its Round 1 differs (round 11).
                (code, _) = await Reveal(recipientAddress, Sign(recipient, recipientPub, Report(recipientAddress, dealerAddress, accuserCommitment: "{\"commitment\":[\"earlier\"]}")));
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, code);
                // Not a participant, or the dealer itself: nothing.
                (code, _) = await Reveal("xStranger", "sig");
                Assert.Equal(System.Net.HttpStatusCode.NotFound, code);
                (code, _) = await Reveal(dealerAddress, Sign(dealer, dealerPub, Report(dealerAddress, dealerAddress)));
                Assert.Equal(System.Net.HttpStatusCode.NotFound, code);
            }
            finally
            {
                Globals.ValidatorAddress = priorValidator;
                FrostSessionStorage.DKGSessions.TryRemove(session.SessionId, out _);
            }
        }

        // ── The coordinator's attempt loop ───────────────────────────────────────────────────────────────────────

        private static List<VBTCValidator> Validators(int n) =>
            Enumerable.Range(0, n).Select(i => new VBTCValidator { ValidatorAddress = "R" + i.ToString("D3") + new string('w', 30), IPAddress = "10.0.0." + (i + 1) }).ToList();

        private static FrostDKGResult ResultFor(string uid, List<VBTCValidator> participants) => new()
        {
            SmartContractUID = uid, GroupPublicKey = "02" + new string('a', 64), TaprootAddress = "bc1ptest",
            ParticipantAddresses = participants.Select(v => v.ValidatorAddress).ToList(),
        };

        [Fact]
        public async Task FailingParticipants_AreDropped_AndTheCeremonyRerunsUnderANewContractUid()
        {
            var validators = Validators(162);
            var saboteurs = validators.Take(3).Select(v => v.ValidatorAddress).ToHashSet();
            var seen = new List<(string Uid, int Count)>();
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                seen.Add((uid, participants.Count));
                var attempt = new FrostMPCService.DkgAttempt();
                foreach (var p in participants.Where(p => saboteurs.Contains(p.ValidatorAddress)))
                    attempt.Failed[p.ValidatorAddress] = "did not finish the key ceremony";
                if (attempt.Failed.Count == 0) attempt.Result = ResultFor(uid, participants);
                else attempt.Error = "3 validators did not finish";
                return Task.FromResult(attempt);
            };

            var ceremonyId = FrostDkgAttestation.NewContractUid();
            var run = await FrostMPCService.CoordinateDKGCeremony(ceremonyId, "ROwner", validators, 51);

            Assert.NotNull(run.Result);
            Assert.Equal(2, run.Attempts);
            Assert.Equal(new[] { 162, 159 }, seen.Select(s => s.Count));
            Assert.Equal(ceremonyId, seen[0].Uid);                                  // an untroubled ceremony keeps its id
            Assert.NotEqual(ceremonyId, run.ContractUID);                           // a rerun is attested under its own UID
            Assert.Matches(LedgerIntegrityRules.CreationUidFormat, run.ContractUID!); // NEW-10 contract UID format
            Assert.True(FrostDkgAttestation.UidBoundTo(run.ContractUID, "ROwner"));  // made for the vault's owner
            Assert.Equal(saboteurs.OrderBy(a => a), run.Excluded.Keys.OrderBy(a => a));
            Assert.DoesNotContain(run.Result!.ParticipantAddresses, saboteurs.Contains);
        }

        /// <summary>A web wallet's rerun runs under the UID the owner's delegation for it names (TM-K1), not a new one.</summary>
        [Fact]
        public async Task AWebWalletsRerun_RunsUnderTheUidItsOwnerDelegated()
        {
            var validators = Validators(162);
            var saboteurs = validators.Take(3).Select(v => v.ValidatorAddress).ToHashSet();
            var seen = new List<string>();
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                seen.Add(uid);
                var attempt = new FrostMPCService.DkgAttempt();
                foreach (var p in participants.Where(p => saboteurs.Contains(p.ValidatorAddress)))
                    attempt.Failed[p.ValidatorAddress] = "did not finish the key ceremony";
                if (attempt.Failed.Count == 0) attempt.Result = ResultFor(uid, participants);
                else attempt.Error = "3 validators did not finish";
                return Task.FromResult(attempt);
            };
            var ceremonyId = FrostDkgAttestation.NewContractUid();
            var delegated = FrostDkgAttestation.NewContractUid();
            var auths = new List<VerifiedXCore.Bitcoin.FROST.Models.PreSignedLeaderAuth>
            {
                new() { SessionId = Guid.NewGuid().ToString(), StartSignature = "s1" },
                new() { SessionId = Guid.NewGuid().ToString(), StartSignature = "s2", ContractUid = delegated },
            };
            var run = await FrostMPCService.CoordinateDKGCeremony(ceremonyId, "ROwner", validators, 51, preSignedAuths: auths);
            Assert.Equal(new[] { ceremonyId, delegated }, seen);
            Assert.Equal(delegated, run.ContractUID);
        }

        /// <summary>
        /// A validator that refuses a start for a reason it did not cause, or whose answer is lost, did nothing a third party
        /// can see: "no room" (429), its memory budget taken by others (503), another leader's ceremony for the UID (409),
        /// another participant not eligible on its tip (403), a reset. It sits out this ceremony and is not remembered, so
        /// the next ceremony asks it again (it was left out of this coordinator's ceremonies for six hours). A fault its own
        /// output shows is remembered.
        /// </summary>
        [Fact]
        public async Task ARefusalOrALostAnswer_SitsOutThisCeremony_OnlyAProvenFaultIsRemembered()
        {
            var validators = Validators(20);
            var refusals = new[] { "refused the DKG start (HTTP 429)", "refused the DKG start (HTTP 503)", "refused the DKG start (HTTP 409)",
                "refused the DKG start (HTTP 403)", "did not answer the DKG start", "did not answer Round 2" };
            var refusing = validators.Take(refusals.Length).Select(v => v.ValidatorAddress).ToList();
            var cheat = validators[refusals.Length].ValidatorAddress;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt();
                if (participants.Any(p => p.ValidatorAddress == cheat))
                {
                    for (var i = 0; i < refusals.Length; i++) attempt.Failed[refusing[i]] = refusals[i];
                    attempt.Busy.Add(refusing[0]);
                    attempt.Failed[cheat] = "invalid Round 1 commitment (its form or its proof of knowledge)";
                    attempt.Proven.Add(cheat);
                    attempt.Error = "failed";
                }
                else attempt.Result = ResultFor(uid, participants);
                return Task.FromResult(attempt);
            };

            var run = await FrostMPCService.CoordinateDKGCeremony("c", "ROwner", validators, 51);
            Assert.NotNull(run.Result);
            Assert.All(refusing, a => Assert.DoesNotContain(a, run.Result!.ParticipantAddresses)); // sat this one out
            Assert.All(refusing, a => Assert.False(FrostMPCService.RecentDkgFailures.ContainsKey(a)));
            Assert.True(FrostMPCService.RecentDkgFailures.ContainsKey(cheat));
        }

        /// <summary>
        /// Six validators that each refuse a start only once those before them in their own order are dropped spent every
        /// attempt there was (six), while 156 of 162 accepted every start, and no public vault could be created or re-keyed.
        /// The participation floor ends a ceremony now, not a count of attempts: the seventh attempt makes the key.
        /// </summary>
        [Fact]
        public async Task SixValidatorsRefusingInTurn_DoNotStopTheCeremony()
        {
            var validators = Validators(162);
            var inTurn = validators.Take(6).Select(v => v.ValidatorAddress).ToList();
            var attempts = 0;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                attempts++;
                var attempt = new FrostMPCService.DkgAttempt();
                var listed = participants.Select(p => p.ValidatorAddress).ToHashSet();
                var refuser = inTurn.FirstOrDefault(listed.Contains);  // the first of them still listed refuses, alone
                if (refuser != null)
                {
                    attempt.Failed[refuser] = "refused the DKG start (HTTP 429)";
                    attempt.Busy.Add(refuser);
                    attempt.Error = "1 of the validators did not join the key ceremony.";
                }
                else attempt.Result = ResultFor(uid, participants);
                return Task.FromResult(attempt);
            };

            var run = await FrostMPCService.CoordinateDKGCeremony("c", "ROwner", validators, 51,
                participantShortfall: n => n >= 146 ? null : $"Only {n} validator(s) are reachable");   // 90% of 162
            Assert.NotNull(run.Result);
            Assert.Equal(7, attempts);
            Assert.Equal(156, run.Result!.ParticipantAddresses.Count);
        }

        /// <summary>
        /// A report the dealer gave no key for is not settled: the dealer sits out the attempt, unremembered, and the reporter
        /// stays (a dealer sending bad shares to many honest recipients and withholding every key would otherwise take them
        /// all out with it). A settled report proves the side the share shows.
        /// </summary>
        [Fact]
        public void AnUnsettledShareReport_DropsOnlyTheDealer_AndProvesNothing_ASettledOneProvesTheSideTheShareShows()
        {
            var failed = new Dictionary<string, string>(StringComparer.Ordinal);
            var proven = new HashSet<string>(StringComparer.Ordinal);
            FrostMPCService.ApplyDisputeVerdicts(new[]
            {
                ("RAccuser1", "RDealer1", false, false), // the reveal never came: not settled
                ("RAccuser1b", "RDealer1", false, false), // the same dealer withholding from another honest recipient
                ("RAccuser2", "RDealer2", true, true),   // the share opened and matched: the report was false
                ("RAccuser3", "RDealer3", false, true),  // the share did not open: the dealer's fault
            }, failed, proven);
            Assert.Contains("RDealer1", failed.Keys);
            Assert.DoesNotContain("RAccuser1", failed.Keys);
            Assert.DoesNotContain("RAccuser1b", failed.Keys);
            Assert.DoesNotContain("RDealer1", proven);
            Assert.Equal(new[] { "RAccuser2", "RDealer3" }, proven.OrderBy(a => a, StringComparer.Ordinal));
            Assert.DoesNotContain("RDealer2", failed.Keys);
            Assert.DoesNotContain("RAccuser3", failed.Keys);
        }

        /// <summary>
        /// A web wallet's ceremony delegated to a coordinator key on this node signs up to MaxDelegatedDkgAttempts beforehand
        /// (its failed attempts are given up by that key): seven validators refusing in turn do not stop it. One signed by its
        /// owner alone keeps MaxPreSignedDkgAttempts, as its attempts hold their places.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AWebWalletsDelegatedCeremony_OutlastsValidatorsRefusingInTurn(bool delegated)
        {
            var validators = Validators(162);
            var inTurn = validators.Take(7).Select(v => v.ValidatorAddress).ToList();
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt();
                var listed = participants.Select(p => p.ValidatorAddress).ToHashSet();
                var refuser = inTurn.FirstOrDefault(listed.Contains);
                if (refuser != null) { attempt.Failed[refuser] = "refused the DKG start (HTTP 429)"; attempt.Busy.Add(refuser); attempt.Error = "refused"; }
                else attempt.Result = ResultFor(uid, participants);
                return Task.FromResult(attempt);
            };
            var coordinator = delegated ? VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString()) : null;
            var auths = Enumerable.Range(0, FrostMPCService.PreSignedAttemptsFor(delegated))
                .Select(i => new PreSignedLeaderAuth { SessionId = Guid.NewGuid().ToString(), StartSignature = "s" + i, StartTimestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), Coordinator = coordinator }).ToList();
            var run = await FrostMPCService.CoordinateDKGCeremony("c", "ROwner", validators, 51, preSignedAuths: auths,
                participantShortfall: n => n >= 146 ? null : $"Only {n} validator(s) are reachable");
            if (delegated) Assert.NotNull(run.Result);
            else Assert.Null(run.Result);
            Assert.Equal(delegated ? 8 : FrostMPCService.MaxPreSignedDkgAttempts, run.Attempts);
        }

        /// <summary>
        /// At the largest P, participants that do not take their Round 2 set as a manifest each cost the leader a whole set and
        /// a commitment in every other manifest: only as many as the upload budget holds take part; the rest are left out of
        /// the attempt. None is left out when every participant takes a manifest, or none does (earlier builds).
        /// </summary>
        [Fact]
        public void ParticipantsNotTakingTheManifest_BeyondTheUploadBudget_AreLeftOut()
        {
            // Commitments as sent: JSON text, its quotes escaped in the payload.
            var commitments = Enumerable.Range(0, 512).ToDictionary(i => $"x{i:D4}", _ => Newtonsoft.Json.JsonConvert.SerializeObject(new { header = new { version = 0 }, commitment = Enumerable.Repeat("0a1b2c3d", 3_000) }), StringComparer.Ordinal);
            var all = commitments.Keys.ToHashSet(StringComparer.Ordinal);
            var fivePullNot = all.Skip(5).ToHashSet(StringComparer.Ordinal);
            var over = FrostMPCService.OverRound2UploadBudget(commitments, fivePullNot);
            Assert.Equal(4, over.Count);                                          // one of the five fits the budget
            Assert.All(over, a => Assert.DoesNotContain(a, fivePullNot));
            Assert.Empty(FrostMPCService.OverRound2UploadBudget(commitments, all));
            Assert.Empty(FrostMPCService.OverRound2UploadBudget(commitments, new HashSet<string>(StringComparer.Ordinal)));
            // A small ceremony holds many more.
            var small = commitments.Take(30).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            Assert.Empty(FrostMPCService.OverRound2UploadBudget(small, small.Keys.Skip(10).ToHashSet(StringComparer.Ordinal)));
        }

        /// <summary>
        /// The upload budget leaves out participants that do not take the manifest only as far as the participation floor can
        /// spare them, in the budget's order; the rest are sent the whole set. While many validators run builds without the
        /// manifest (60 of 162, about 23 of them within the budget), a creation held to 90% leaves out the 16 its floor
        /// spares and goes on, where leaving out all that are over the budget breached the floor on every attempt.
        /// </summary>
        [Fact]
        public void ParticipantsOverTheUploadBudget_AreLeftOut_OnlyAsFarAsTheParticipationFloorSparesThem()
        {
            var commitments = Enumerable.Range(0, 512).ToDictionary(i => $"x{i:D4}", _ => Newtonsoft.Json.JsonConvert.SerializeObject(new { header = new { version = 0 }, commitment = Enumerable.Repeat("0a1b2c3d", 3_000) }), StringComparer.Ordinal);
            var fivePullNot = commitments.Keys.Skip(5).ToHashSet(StringComparer.Ordinal);
            var over = FrostMPCService.OverRound2UploadBudget(commitments, fivePullNot);
            Assert.Equal(4, over.Count);
            Func<int, string?> FloorOf(int least) => n => n >= least ? null : $"Only {n} validator(s) are reachable";
            Assert.Equal(over, FrostMPCService.LeftOutForTheUploadBudget(commitments, fivePullNot, FloorOf(502)));   // the floor spares ten
            Assert.Equal(over.Take(2), FrostMPCService.LeftOutForTheUploadBudget(commitments, fivePullNot, FloorOf(510)));
            Assert.Empty(FrostMPCService.LeftOutForTheUploadBudget(commitments, fivePullNot, FloorOf(512)));      // at the floor: none
            Assert.Equal(3, FrostMPCService.SpareForTheFloor(FrostDkgAttestation.MinParticipants + 3, null)); // no floor of its own: the minimum

            var mixed = Enumerable.Range(0, 162).ToDictionary(i => $"y{i:D3}", _ => Newtonsoft.Json.JsonConvert.SerializeObject(new { header = new { version = 0 }, commitment = Enumerable.Repeat("0a1b2c3d", 1_000) }), StringComparer.Ordinal);
            var pulling = mixed.Keys.Skip(60).ToHashSet(StringComparer.Ordinal);                          // 60 on older builds
            var creationFloor = FloorOf((int)Math.Ceiling(162 * 0.9));
            Assert.True(FrostMPCService.OverRound2UploadBudget(mixed, pulling).Count > 16);
            var leftOut = FrostMPCService.LeftOutForTheUploadBudget(mixed, pulling, creationFloor);
            Assert.Equal(16, leftOut.Count);
            Assert.Null(creationFloor(162 - leftOut.Count));
            // An attempt leaves them out, but none once the ceremony has brought them back to meet the floor.
            Assert.Equal(leftOut, FrostMPCService.LeftOutThisAttempt(mixed, pulling, creationFloor, sendWholeSet: false));
            Assert.Empty(FrostMPCService.LeftOutThisAttempt(mixed, pulling, creationFloor, sendWholeSet: true));
        }

        /// <summary>
        /// Participants an attempt left out for the Round 2 upload budget took the floor's whole spare. Kept out, one ordinary
        /// failure in the next attempt ended the ceremony, which the whole-set push would have finished. They failed nothing,
        /// so they come back, sent the whole set, before a shortfall is declared. Nobody else is left out again for the budget.
        /// </summary>
        [Fact]
        public async Task ThoseLeftOutForTheUploadBudget_ComeBackBeforeTheCeremonyFallsShort()
        {
            var validators = Validators(20);
            var overBudget = validators.Take(5).Select(v => v.ValidatorAddress).ToList();           // the floor of 15 spares five
            var failing = validators[10].ValidatorAddress;
            var ran = new List<List<string>>();
            var wholeSets = new List<bool>();
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var listed = participants.Select(p => p.ValidatorAddress).ToList();
                ran.Add(listed);
                wholeSets.Add(wholeSet);
                var attempt = new FrostMPCService.DkgAttempt();
                if (ran.Count == 1) foreach (var a in overBudget) attempt.Failed[a] = FrostMPCService.UploadBudgetLeftOutFailure;
                else if (ran.Count == 2) attempt.Failed[failing] = "did not finish the key ceremony";
                else attempt.Result = ResultFor(uid, participants);
                if (attempt.Result == null) attempt.Error = "failed";
                return Task.FromResult(attempt);
            };
            try
            {
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", validators, 51,
                    participantShortfall: n => n >= 15 ? null : $"Only {n} validator(s) are reachable");
                Assert.NotNull(run.Result);
                Assert.Equal(15, ran[1].Count);                                                         // the five sat out the second
                Assert.Equal(19, ran[2].Count);                                                         // and came back for the third
                Assert.Equal(new[] { false, false, true }, wholeSets);                                  // with nobody left out for the budget again
                Assert.All(overBudget, a => Assert.Contains(a, run.Result!.ParticipantAddresses));
                Assert.DoesNotContain(failing, run.Result!.ParticipantAddresses);
                Assert.False(run.Excluded.ContainsKey(overBudget[0]));
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>
        /// With those left out for the upload budget sitting out, one validator saying its places are full put the ceremony one
        /// short of the floor, and the owner's priority fee was paid for it. Those left out count as there: they come back at no
        /// fee, and the one asking is left out as any refusal.
        /// </summary>
        [Fact]
        public async Task OneValidatorAskingForTheFee_IsNotPaidFor_WhileThoseLeftOutForTheBudgetCanComeBack()
        {
            var validators = Validators(20);
            var overBudget = validators.Take(5).Select(v => v.ValidatorAddress).ToList();
            var asker = validators[10].ValidatorAddress;
            var sent = 0;
            var attempts = 0;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt();
                attempts++;
                if (attempts == 1) foreach (var a in overBudget) attempt.Failed[a] = FrostMPCService.UploadBudgetLeftOutFailure;
                else if (attempts == 2) { attempt.Failed[asker] = FrostMPCService.PriorityFeeNeededFailure; attempt.Busy.Add(asker); }
                else attempt.Result = ResultFor(uid, participants);
                if (attempt.Result == null) attempt.Error = "failed";
                return Task.FromResult(attempt);
            };
            try
            {
                var run = await FrostMPCService.CoordinateDKGCeremony("c", "xOwner", validators, 51,
                    participantShortfall: n => n >= 15 ? null : $"Only {n} validator(s) are reachable",
                    payPriorityFee: () => { sent++; return Task.FromResult(true); });
                Assert.Equal(0, sent);
                Assert.NotNull(run.Result);
                Assert.DoesNotContain(asker, run.Result!.ParticipantAddresses);
                Assert.Equal(19, run.Result!.ParticipantAddresses.Count);
            }
            finally { FrostMPCService.AttemptRunnerForTests = null; }
        }

        /// <summary>
        /// At the most participants a ceremony takes, fewer validators than the participation floor leaves room for (40 of 512,
        /// under a tenth) refusing one attempt each in turn do not use up a delegated ceremony's attempts: it outlasts them and
        /// makes the key, as a node's own ceremony does.
        /// </summary>
        [Fact]
        public async Task AWebWalletsDelegatedCeremony_OutlastsRefusersInTurn_AtTheLargestP()
        {
            var validators = Validators(512);
            var inTurn = validators.Take(40).Select(v => v.ValidatorAddress).ToList();
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                var attempt = new FrostMPCService.DkgAttempt();
                var listed = participants.Select(p => p.ValidatorAddress).ToHashSet();
                var refuser = inTurn.FirstOrDefault(listed.Contains);
                if (refuser != null) { attempt.Failed[refuser] = "refused the DKG start (HTTP 429)"; attempt.Busy.Add(refuser); attempt.Error = "refused"; }
                else attempt.Result = ResultFor(uid, participants);
                return Task.FromResult(attempt);
            };
            var coordinator = VerifiedXCore.Bitcoin.FROST.FrostCoordinatorKeys.NewFor(Guid.NewGuid().ToString());
            var auths = Enumerable.Range(0, FrostMPCService.PreSignedAttemptsFor(delegated: true))
                .Select(i => new PreSignedLeaderAuth { SessionId = Guid.NewGuid().ToString(), StartSignature = "s" + i, StartTimestamp = VerifiedXCore.Utilities.TimeUtil.GetTime(), Coordinator = coordinator }).ToList();
            var run = await FrostMPCService.CoordinateDKGCeremony("c", "ROwner", validators, 51, preSignedAuths: auths,
                participantShortfall: n => n >= 461 ? null : $"Only {n} validator(s) are reachable");
            Assert.NotNull(run.Result);
            Assert.Equal(41, run.Attempts);
        }

        [Fact]
        public async Task Reruns_StopAtTheParticipationFloor()
        {
            var validators = Validators(20);
            var attempts = 0;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                attempts++;
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                attempt.Failed[participants[0].ValidatorAddress] = "did not finish the key ceremony";
                attempt.Failed[participants[1].ValidatorAddress] = "did not finish the key ceremony";
                return Task.FromResult(attempt);
            };

            // A floor of 18: after one attempt drops 2 validators, a second would still run; after it, 16 are left.
            var run = await FrostMPCService.CoordinateDKGCeremony("c", "ROwner", validators, 51,
                participantShortfall: n => n >= 18 ? null : $"Only {n} validator(s) are reachable");

            Assert.Null(run.Result);
            Assert.Equal(2, attempts);
            Assert.Equal(4, run.Excluded.Count);
            Assert.Contains("Only 16 validator(s)", run.Error);
            Assert.Contains("4 validator(s) were dropped", run.Error);
        }

        [Fact]
        public async Task AFailureThatNamesNobody_IsNotRetried()
        {
            var attempts = 0;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                attempts++;
                return Task.FromResult(new FrostMPCService.DkgAttempt { Error = "No validator returned a usable key ceremony result." });
            };
            var run = await FrostMPCService.CoordinateDKGCeremony("c", "ROwner", Validators(10), 51);
            Assert.Null(run.Result);
            Assert.Equal(1, attempts);
            Assert.Equal("No validator returned a usable key ceremony result.", run.Error);
        }

        [Fact]
        public async Task AttemptsAreCapped()
        {
            var attempts = 0;
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                attempts++;
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                attempt.Failed[participants[0].ValidatorAddress] = "did not finish the key ceremony";
                return Task.FromResult(attempt);
            };
            // More than any ceremony takes, and no floor of its own: the attempts end it.
            var most = FrostMPCService.MostAttemptsWithoutAFee(FrostDkgAttestation.MaxParticipants);
            var run = await FrostMPCService.CoordinateDKGCeremony("c", "ROwner", Validators(most + 20), 51);
            Assert.Null(run.Result);
            Assert.Equal((most, most), (attempts, run.Excluded.Count));
        }

        [Fact]
        public async Task PreSignedSessions_OneAttemptEach_InOrder()
        {
            var sessions = new List<string>();
            FrostMPCService.AttemptRunnerForTests = (uid, session, participants, auth, wholeSet) =>
            {
                sessions.Add(session);
                var attempt = new FrostMPCService.DkgAttempt { Error = "failed" };
                attempt.Failed[participants[0].ValidatorAddress] = "did not finish the key ceremony";
                return Task.FromResult(attempt);
            };
            PreSignedLeaderAuth Auth(string s) => new() { SessionId = s, StartSignature = "sig", StartTimestamp = 1 };

            // An older web wallet signs one session: one attempt.
            await FrostMPCService.CoordinateDKGCeremony("c", "ROwner", Validators(10), 51, preSignedAuths: new[] { Auth("s1") });
            Assert.Equal(new[] { "s1" }, sessions);

            sessions.Clear();
            await FrostMPCService.CoordinateDKGCeremony("c", "ROwner", Validators(10), 51, preSignedAuths: new[] { Auth("s1"), Auth("s2"), Auth("s3") });
            Assert.Equal(new[] { "s1", "s2", "s3" }, sessions);
        }

        /// <summary>Fails any attempt that includes one of these participants (like the mainnet validators that never finish).</summary>
        private static Func<string, string, List<VBTCValidator>, PreSignedLeaderAuth?, bool, Task<FrostMPCService.DkgAttempt>> FailWhenPresent(
            HashSet<string> bad, List<int> participantCounts) => (uid, session, participants, auth, wholeSet) =>
        {
            participantCounts.Add(participants.Count);
            var attempt = new FrostMPCService.DkgAttempt();
            foreach (var p in participants.Where(p => bad.Contains(p.ValidatorAddress)))
            {
                attempt.Failed[p.ValidatorAddress] = "did not return a valid attestation";
                attempt.Proven.Add(p.ValidatorAddress); // one it signed that does not hold
            }
            if (attempt.Failed.Count == 0) attempt.Result = ResultFor(uid, participants);
            else attempt.Error = "failed";
            return Task.FromResult(attempt);
        };

        [Fact]
        public async Task ALaterCeremony_LeavesOutRecentFailures_FromTheStart()
        {
            var validators = Validators(162);
            var bad = validators.Skip(10).Take(3).Select(v => v.ValidatorAddress).ToHashSet();
            var counts = new List<int>();
            FrostMPCService.AttemptRunnerForTests = FailWhenPresent(bad, counts);

            Assert.NotNull((await FrostMPCService.CoordinateDKGCeremony("c1", "ROwner", validators, 51)).Result);
            Assert.Equal(new[] { 162, 159 }, counts);

            counts.Clear();
            var second = await FrostMPCService.CoordinateDKGCeremony("c2", "ROwner", validators, 51);
            Assert.NotNull(second.Result);
            Assert.Equal(new[] { 159 }, counts);                        // no attempt spent rediscovering them
            Assert.Equal("c2", second.ContractUID);
            Assert.All(bad, a => Assert.StartsWith("failed a recent key ceremony", second.Excluded[a]));
        }

        [Fact]
        public async Task RecentFailures_AreKept_WhenLeavingThemOutWouldBreachTheFloor_AndASuccessClearsThem()
        {
            var validators = Validators(20);
            var flaky = validators[0].ValidatorAddress;
            FrostMPCService.RecentDkgFailures[flaky] = (VerifiedXCore.Utilities.TimeUtil.GetTime() + 3600, "did not finish the key ceremony");
            var counts = new List<int>();
            FrostMPCService.AttemptRunnerForTests = FailWhenPresent(new HashSet<string>(), counts);

            var run = await FrostMPCService.CoordinateDKGCeremony("c", "ROwner", validators, 51,
                participantShortfall: n => n >= 20 ? null : $"Only {n} validator(s) are reachable");

            Assert.NotNull(run.Result);
            Assert.Equal(new[] { 20 }, counts);
            Assert.Empty(run.Excluded);
            Assert.False(FrostMPCService.RecentDkgFailures.ContainsKey(flaky));   // it finished this time
        }

        [Fact]
        [Trait("Category", "CodeRules")]
        public void ValidatorShareHandler_ReportsBadSenders_AndDoesNotFinalizeOnThem()
        {
            // No live FROST host in the test suite: pin the endpoint wiring (the checks themselves are tested above).
            var repo = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(ThisFile()))!;
            var src = System.IO.File.ReadAllText(System.IO.Path.Combine(repo, "VerifiedXCore", "Bitcoin", "FROST", "FrostStartup.cs"));
            Assert.Contains("FrostDkgBlame.ShareMatchesCommitment(shareForMe, senderCommitment, myFrostIdentifier!)", src);
            Assert.Contains("accusations.Count == 0 && receivedCount >= totalOtherParticipants", src);
            Assert.Contains("Accusations = accusations", src);
        }

        private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
    }
}
