using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.Attestation;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Utilities;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A signing ceremony's leader waited for every holder in every phase. A holder that answered a health check but
    /// took every other request and never answered it held each phase for the HTTP client's whole timeout, and was then
    /// asked again for a share it could not give (only the holders in the Round 1 set can). The leader now goes on once
    /// as many holders as the key signs with have answered and the rest have had a short grace, sends Round 2 only to
    /// the holders that committed, and names the ones it went on without so they are left out of the inputs still to
    /// sign. Through FrostMPCService.CoordinateSigningCeremony against holders answering over HTTP, and the helper it uses.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostSigningSlowHolderTests : BtcAttestTestBase
    {
        private readonly HttpClient _priorHttp = FrostMPCService.SigningHttpForTests;
        private readonly TimeSpan _priorGrace = FrostMPCService.SigningGrace;
        private readonly TimeSpan _priorDeadline = FrostMPCService.SigningPeerDeadline;
        private readonly bool _priorFfi = Globals.FrostFFIAvailable;

        public FrostSigningSlowHolderTests() : base(realMainnetRules: false) => Globals.FrostFFIAvailable = true;

        public override void Dispose()
        {
            FrostMPCService.SigningHttpForTests = _priorHttp;
            FrostMPCService.SigningGrace = _priorGrace;
            FrostMPCService.SigningPeerDeadline = _priorDeadline;
            Globals.FrostFFIAvailable = _priorFfi;
            base.Dispose();
        }

        /// <summary>Key holders answering over HTTP. One may take every request and never answer; one may have no commitment to give.</summary>
        private sealed class Holders : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new();
            public string? Stalls;
            public string? HasNoCommitment;
            /// <summary>A holder that takes a request for the key's public package and never answers it.</summary>
            public string? StallsOnThePackage;
            /// <summary>What the holders that answer give as the key's public package (none by default).</summary>
            public string? Package;
            /// <summary>By holder: what that one gives instead.</summary>
            public readonly Dictionary<string, string> PackageFrom = new();
            public readonly ConcurrentQueue<(string Holder, string Path)> Seen = new();
            private readonly string _commitment = FrostSigningMalformedCommitmentTests.Commitment();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var me = AddressOf[request.RequestUri!.Host];
                var path = request.RequestUri.AbsolutePath;
                Seen.Enqueue((me, path));
                if (me == Stalls && !path.StartsWith("/frost/sign/abort")) await Task.Delay(Timeout.Infinite, ct);
                if (me == StallsOnThePackage && path.StartsWith("/frost/key/pubkey/")) await Task.Delay(Timeout.Infinite, ct);
                var session = path.Split('/').Last();
                object body = new { Success = true };
                if (path.StartsWith("/frost/key/pubkey/") && (PackageFrom.TryGetValue(me, out var package) || (package = Package) != null))
                    body = new { Success = true, PubkeyPackage = package };
                if (path.StartsWith("/frost/sign/round1/"))
                    body = me == HasNoCommitment ? new { Success = false } : new { Success = true, SessionId = session, Nonces = new Dictionary<string, string> { [me] = _commitment } };
                else if (path.StartsWith("/frost/sign/round2/"))
                    body = new { Success = true, ShareGenerated = true, SignatureShare = FrostTestShares.Of(me), SessionId = session };
                else if (path.StartsWith("/frost/sign/share/"))
                    body = new { Success = true, SessionId = session, Shares = new Dictionary<string, string> { [me] = FrostTestShares.Of(me) } };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };
            }

            public List<VBTCValidator> Validators(IEnumerable<string> addresses)
            {
                var list = new List<VBTCValidator>();
                foreach (var address in addresses)
                {
                    var ip = $"10.0.0.{AddressOf.Count + 1}";
                    AddressOf[ip] = address;
                    list.Add(new VBTCValidator { ValidatorAddress = address, IPAddress = ip, IsActive = true });
                }
                return list;
            }

            public bool Asked(string holder, string pathStart) => Seen.Any(s => s.Holder == holder && s.Path.StartsWith(pathStart));
        }

        [Fact]
        public async Task AHolderThatTakesEveryRequestAndNeverAnswers_CostsTheCeremonyAShortGrace_AndIsNotAskedForAShare()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            var key = BtcVaultKeys.KeyRow(vault.Uid)!;
            Assert.InRange(BtcVaultKeys.MinSigners(key), 2, Signers.Count - 1);              // the key signs without one of its holders

            var handler = new Holders();
            var validators = handler.Validators(Signers.Select(s => s.Address));
            var slow = Signers[^1].Address;
            handler.Stalls = slow;
            FrostMPCService.SigningHttpForTests = new HttpClient(handler);
            FrostMPCService.SigningGrace = TimeSpan.FromMilliseconds(300);

            var watch = Stopwatch.StartNew();
            var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), vault.Uid, validators, 51);
            watch.Stop();

            // It went on at the grace: one phase alone used to wait the whole thirty seconds for the holder.
            Assert.True(watch.Elapsed < FrostMPCService.SigningPeerDeadline / 2, $"the ceremony took {watch.Elapsed.TotalSeconds:0.0} s");
            Assert.Equal(new[] { slow }, outcome.SlowHolders);

            // The three that took the start were asked for their commitment and sent Round 2; the slow one for neither.
            foreach (var holder in Signers.Take(3).Select(s => s.Address))
            {
                Assert.True(handler.Asked(holder, "/frost/sign/round1/"), holder);
                Assert.True(handler.Asked(holder, "/frost/sign/round2/"), holder);
            }
            Assert.False(handler.Asked(slow, "/frost/sign/round1/"));
            Assert.False(handler.Asked(slow, "/frost/sign/round2/"));
            Assert.False(handler.Asked(slow, "/frost/sign/share/"));

            // And it is told the session is over for it, so the session it may yet open does not keep a place.
            for (var waited = 0; waited < 50 && !handler.Asked(slow, "/frost/sign/abort"); waited++) await Task.Delay(100);
            Assert.True(handler.Asked(slow, "/frost/sign/abort"));

            // Asked for the inputs still to sign: without it, while the rest are as many as the key signs with.
            var rest = BitcoinTransactionService.WithoutSlowHolders(validators, outcome.SlowHolders, vault.Uid);
            Assert.Equal(Signers.Take(3).Select(s => s.Address), rest.Select(v => v.ValidatorAddress));
            var tooFew = BitcoinTransactionService.WithoutSlowHolders(validators, Signers.Skip(1).Select(s => s.Address).ToList(), vault.Uid);
            Assert.Same(validators, tooFew);                                                 // never fewer than the key signs with
            Assert.Same(validators, BitcoinTransactionService.WithoutSlowHolders(validators, outcome.SlowHolders, "a-key-with-no-row"));
        }

        /// <summary>A vault whose key's proof names the public key package its holders attested, as a ceremony's proof does.</summary>
        private async Task<string> CreateVaultThatNamesItsPackage(string package)
        {
            var uid = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.NewContractUid();
            var proof = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.Proof
            {
                ContractUID = uid, Threshold = 3, Participants = Signers.Select(s => s.Address).ToList(),
                PublicKeyPackageHash = VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.KeyPackageHash(package),
            })));
            var body = VbtcTestContracts.VaultContractData(uid, Minter.Address, NewTaprootAddress(), snapshot: Signers.Select(s => s.Address), dkgProof: proof);
            var tx = new VerifiedXCore.Models.Transaction
            {
                Timestamp = TimeUtil.GetTime(), FromAddress = Minter.Address, ToAddress = Minter.Address, Amount = 0M, Fee = 0M, Nonce = 0,
                TransactionType = VerifiedXCore.Models.TransactionType.VBTC_V2_CONTRACT_CREATE,
                Data = JsonConvert.SerializeObject(new[] { new { Function = "Mint()", ContractUID = uid, Data = body, MD5List = "NA" } }),
            };
            tx.Build();
            await Apply(H1 + 1, tx);
            Assert.Equal(VerifiedXCore.Bitcoin.FROST.FrostDkgAttestation.KeyPackageHash(package), FrostMPCService.AttestedPackageHash(uid));
            return uid;
        }

        /// <summary>
        /// A leader without the key's public package asks the holders for it. They were asked one after another, so a
        /// holder that took the request and never answered held the run for the client's whole limit before the next
        /// was asked. They are asked together, and the first to give the package the key's holders attested ends the wait.
        /// A package that is not that one is not an answer, whoever gives it and however fast.
        /// </summary>
        [Fact]
        public async Task TheKeysPackage_IsTakenFromTheFirstHolderThatGivesTheAttestedOne_NotFromASilentOrAWrongOne()
        {
            await Start();
            const string package = "the-package-the-holders-attested";
            var vault = await CreateVaultThatNamesItsPackage(package);
            var handler = new Holders { StallsOnThePackage = Signers[0].Address, Package = package };
            handler.PackageFrom[Signers[1].Address] = "a-package-of-another-key";             // earlier in the list than the honest ones
            var validators = handler.Validators(Signers.Select(s => s.Address));
            FrostMPCService.SigningHttpForTests = new HttpClient(handler);
            FrostMPCService.SigningGrace = TimeSpan.FromMilliseconds(300);

            var watch = Stopwatch.StartNew();
            var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), vault, validators, 51);
            watch.Stop();

            Assert.True(handler.Asked(Signers[0].Address, "/frost/key/pubkey/"));              // the silent one was asked ...
            Assert.True(handler.Asked(Signers[2].Address, "/frost/key/pubkey/"));              // ... beside the others, not before them
            Assert.NotEqual(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);  // the attested package was taken
            Assert.True(watch.Elapsed < FrostMPCService.SharePollDeadline / 2, $"the ceremony took {watch.Elapsed.TotalSeconds:0.0} s");

            // With nobody giving the attested one, the wrong one is still not taken: there is no package.
            var priorPoll = FrostMPCService.SharePollDeadline;
            FrostMPCService.SharePollDeadline = TimeSpan.FromSeconds(1);
            try
            {
                handler.Package = null;
                handler.StallsOnThePackage = null;
                var without = await FrostMPCService.CoordinateSigningCeremony(new string('b', 64), vault, validators, 51);
                Assert.Equal(FrostCeremonyFailureCode.PubkeyPackageNotFound, without.FailureCode);
            }
            finally { FrostMPCService.SharePollDeadline = priorPoll; }
        }

        /// <summary>
        /// An older key's proof names no package, so one given cannot be checked. Every holder is then waited for, to the
        /// poll's deadline, and the first in the list is taken as before; it is used for the run and not kept.
        /// </summary>
        [Fact]
        public async Task ForAKeyWhoseProofNamesNoPackage_EveryHolderIsWaitedFor_WithinTheDeadline()
        {
            await Start();
            var vault = await CreateVault(H1 + 1, keyHolders: Signers);
            Assert.Null(FrostMPCService.AttestedPackageHash(vault.Uid));
            var handler = new Holders { StallsOnThePackage = Signers[0].Address, Package = "a-package-that-cannot-be-checked" };
            var validators = handler.Validators(Signers.Select(s => s.Address));
            FrostMPCService.SigningHttpForTests = new HttpClient(handler);
            FrostMPCService.SigningGrace = TimeSpan.FromMilliseconds(300);
            var priorPoll = FrostMPCService.SharePollDeadline;
            FrostMPCService.SharePollDeadline = TimeSpan.FromSeconds(1);
            try
            {
                var watch = Stopwatch.StartNew();
                var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), vault.Uid, validators, 51);
                watch.Stop();

                Assert.NotEqual(FrostCeremonyFailureCode.PubkeyPackageNotFound, outcome.FailureCode);
                Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(900), "the silent holder was not waited for");
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"the ceremony took {watch.Elapsed.TotalSeconds:0.0} s");
            }
            finally { FrostMPCService.SharePollDeadline = priorPoll; }
        }

        /// <summary>Only a holder in the Round 1 set can give a share: one with no commitment is not sent Round 2, not asked for a share, and named.</summary>
        [Fact]
        public async Task AHolderWithNoCommitment_IsNotSentRound2_NorAskedForAShare()
        {
            await Start();
            var handler = new Holders();
            var validators = handler.Validators(new[] { "xA", "xB", "xNone" });
            handler.HasNoCommitment = "xNone";
            FrostMPCService.SigningHttpForTests = new HttpClient(handler);

            // A key the chain holds no row for: every holder asked is waited for, as before.
            var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), "vault:no-row", validators, 51);

            // It answered with no commitment of its own: named with those that did not answer, so the next attempt leaves
            // it out (unnamed, it was asked again every attempt).
            Assert.Equal(new[] { "xNone" }, outcome.SlowHolders);
            Assert.True(handler.Asked("xNone", "/frost/sign/round1/"));
            Assert.False(handler.Asked("xNone", "/frost/sign/round2/"));
            Assert.False(handler.Asked("xNone", "/frost/sign/share/"));
            Assert.True(handler.Asked("xA", "/frost/sign/round2/"));
            Assert.True(handler.Asked("xB", "/frost/sign/round2/"));

            // It took the start and gets no Round 2: it is told the session is over before Round 2 goes out, so the
            // session it opened keeps none of the leader's places there.
            var seen = handler.Seen.ToList();
            var told = seen.FindIndex(x => x.Holder == "xNone" && x.Path.StartsWith("/frost/sign/abort"));
            var round2 = seen.FindIndex(x => x.Path.StartsWith("/frost/sign/round2/"));
            Assert.True(told >= 0 && told < round2, $"abort at {told}, Round 2 at {round2}");
        }

        [Fact]
        public async Task AskingPeers_GoesOnAtEnoughAndAGrace_HoldsEachToADeadline_AndCancelsTheRest()
        {
            var cancelled = new ConcurrentBag<int>();
            async Task<string> Ask(int peer, CancellationToken ct)
            {
                if (peer >= 3)
                {
                    try { await Task.Delay(Timeout.Infinite, ct); }
                    catch (OperationCanceledException) { cancelled.Add(peer); throw; }
                }
                if (peer == 2) throw new HttpRequestException("refused");
                return "answer-" + peer;
            }

            // Two answers are enough: the two that never answer get the grace, and their calls are cancelled.
            var watch = Stopwatch.StartNew();
            var answers = await PeerAsk.AskAsync(new[] { 0, 1, 2, 3, 4 }, Ask, a => true, enough: 2, perPeer: TimeSpan.FromSeconds(30), grace: TimeSpan.FromMilliseconds(200));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
            Assert.Equal(new[] { 0, 1 }, answers.Keys.OrderBy(k => k));
            for (var waited = 0; waited < 50 && cancelled.Count < 2; waited++) await Task.Delay(50);
            Assert.Equal(new[] { 3, 4 }, cancelled.OrderBy(p => p));

            // With more wanted than can answer, the deadline ends the wait, and what came is returned.
            watch.Restart();
            answers = await PeerAsk.AskAsync(new[] { 0, 1, 3 }, Ask, a => true, enough: 3, perPeer: TimeSpan.FromMilliseconds(400), grace: TimeSpan.FromSeconds(30));
            Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(10));
            Assert.Equal(new[] { 0, 1 }, answers.Keys.OrderBy(k => k));

            // The grace runs inside the deadline: enough coming just before it does not add the grace on top.
            async Task<string> Late(int peer, CancellationToken ct)
            {
                await Task.Delay(peer == 0 ? 300 : Timeout.Infinite, ct);
                return "late";
            }
            watch.Restart();
            answers = await PeerAsk.AskAsync(new[] { 0, 1 }, Late, a => true, enough: 1, perPeer: TimeSpan.FromMilliseconds(600), grace: TimeSpan.FromSeconds(30));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"waited {watch.Elapsed.TotalSeconds:0.0} s");
            Assert.Equal(new[] { 0 }, answers.Keys);

            // An answer that does not count does not end the wait early.
            watch.Restart();
            answers = await PeerAsk.AskAsync(new[] { 0, 1, 3 }, Ask, a => a == "answer-0", enough: 2, perPeer: TimeSpan.FromMilliseconds(400), grace: TimeSpan.FromMilliseconds(1));
            Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(300));
            Assert.Equal(2, answers.Count);

            // The caller's own deadline ends it at once.
            using var run = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                PeerAsk.AskAsync(new[] { 3, 4 }, Ask, a => true, enough: 2, perPeer: TimeSpan.FromSeconds(30), grace: TimeSpan.FromSeconds(30), run.Token));
        }
    }
}
