using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A signing ceremony for a key the chain holds a row for needs as many holders as the key signs with: not more,
    /// whatever share of the holders asked the ceremony was given, and never fewer. Holders that refuse the start are
    /// named with the slow ones, so the inputs still to sign and the next attempt do not ask them again.
    /// Through FrostMPCService.CoordinateSigningCeremony against holders answering over HTTP.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostSigningRequiredCountTests : BtcAttestTestBase
    {
        private readonly HttpClient _priorHttp = FrostMPCService.SigningHttpForTests;
        private readonly bool _priorFfi = Globals.FrostFFIAvailable;

        public FrostSigningRequiredCountTests() : base(realMainnetRules: false) => Globals.FrostFFIAvailable = true;

        public override void Dispose()
        {
            FrostMPCService.SigningHttpForTests = _priorHttp;
            Globals.FrostFFIAvailable = _priorFfi;
            base.Dispose();
        }

        /// <summary>Key holders answering over HTTP; the ones in <see cref="Refuses"/> answer the start with an error.</summary>
        private sealed class Holders : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new();
            public readonly HashSet<string> Refuses = new();
            public readonly ConcurrentQueue<(string Holder, string Path)> Seen = new();
            private readonly string _commitment = FrostSigningMalformedCommitmentTests.Commitment();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var me = AddressOf[request.RequestUri!.Host];
                var path = request.RequestUri.AbsolutePath;
                Seen.Enqueue((me, path));
                var status = HttpStatusCode.OK;
                var session = path.Split('/').Last();
                object body = new { Success = true };
                if (path.StartsWith("/frost/sign/start") && Refuses.Contains(me))
                {
                    status = HttpStatusCode.Conflict;
                    body = new { Success = false, Message = "no room for another signing session" };
                }
                else if (path.StartsWith("/frost/sign/round1/"))
                    body = new { Success = true, SessionId = session, Nonces = new Dictionary<string, string> { [me] = _commitment } };
                else if (path.StartsWith("/frost/sign/round2/"))
                    body = new { Success = true, ShareGenerated = true, SignatureShare = FrostTestShares.Of(me), SessionId = session };
                else if (path.StartsWith("/frost/sign/share/"))
                    body = new { Success = true, SessionId = session, Shares = new Dictionary<string, string> { [me] = FrostTestShares.Of(me) } };
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") });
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

            public string[] Asked(string pathStart) =>
                Seen.Where(s => s.Path.StartsWith(pathStart)).Select(s => s.Holder).Distinct().OrderBy(a => a, StringComparer.Ordinal).ToArray();
        }

        /// <summary>A vault whose key has six holders and signs with four of them, and its holders over HTTP.</summary>
        private async Task<(string Uid, Holders Handler, List<VBTCValidator> Validators, List<string> Addresses)> SixHolderVault()
        {
            await Start();
            var holders = Signers.Concat(new[] { NewKey(), NewKey() }).ToList();
            var vault = await CreateVault(H1 + 1, keyHolders: holders);
            Assert.Equal(4, BtcVaultKeys.MinSigners(BtcVaultKeys.KeyRow(vault.Uid)!));
            var handler = new Holders();
            var addresses = holders.Select(h => h.Address).ToList();
            var validators = handler.Validators(addresses);
            FrostMPCService.SigningHttpForTests = new HttpClient(handler);
            return (vault.Uid, handler, validators, addresses);
        }

        private static string[] Sorted(IEnumerable<string> addresses) => addresses.OrderBy(a => a, StringComparer.Ordinal).ToArray();

        [Fact]
        public async Task HoldersThatRefuseTheStart_DoNotStopTheOthers_WhileAsManyAsTheKeySignsWithTakeIt()
        {
            var (uid, handler, validators, addresses) = await SixHolderVault();
            var refusers = addresses.Skip(4).ToList();
            handler.Refuses.UnionWith(refusers);

            // 67% of the six asked is five holders; the key signs with four, and four take the start.
            var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), uid, validators, 67);

            Assert.NotEqual(FrostCeremonyFailureCode.StartRejectedByValidators, outcome.FailureCode);
            Assert.NotEqual(FrostCeremonyFailureCode.StartInsufficientResponses, outcome.FailureCode);
            Assert.Equal(Sorted(addresses.Take(4)), handler.Asked("/frost/sign/round2/"));

            // The holders that refused are named with the slow ones, and not asked for the inputs still to sign.
            Assert.Equal(Sorted(refusers), Sorted(outcome.SlowHolders));
            var rest = BitcoinTransactionService.WithoutSlowHolders(validators, outcome.SlowHolders, uid);
            Assert.Equal(Sorted(addresses.Take(4)), Sorted(rest.Select(v => v.ValidatorAddress)));
        }

        [Fact]
        public async Task FewerHoldersTakingTheStartThanTheKeySignsWith_EndTheCeremonyBeforeAnyCommitmentIsAsked()
        {
            var (uid, handler, validators, addresses) = await SixHolderVault();
            handler.Refuses.UnionWith(addresses.Skip(3));

            // 34% of the six asked is three holders, and three take the start; the key signs with four.
            var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), uid, validators, 34);

            Assert.Equal(FrostCeremonyFailureCode.StartRejectedByValidators, outcome.FailureCode);
            Assert.Empty(handler.Asked("/frost/sign/round1/"));
            Assert.Empty(handler.Asked("/frost/sign/round2/"));
        }

        [Fact]
        public async Task FewerHoldersToAskThanTheKeySignsWith_StartNoCeremony_WhateverShareOfThemIsAskedFor()
        {
            var (uid, handler, validators, _) = await SixHolderVault();

            // Three of the six holders can be asked, and the ceremony is given a share of them lowered to 60%: two
            // holders. The key signs with four, so no holder is sent anything.
            var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), uid, validators.Take(3).ToList(), 60);

            Assert.Equal(FrostCeremonyFailureCode.StartInsufficientResponses, outcome.FailureCode);
            Assert.Empty(handler.Seen);
        }

        [Fact]
        public async Task AsManyHoldersToAskAsTheKeySignsWith_Sign_WhateverShareOfThemIsAskedFor()
        {
            var (uid, handler, validators, addresses) = await SixHolderVault();

            var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), uid, validators.Take(4).ToList(), 51);

            Assert.NotEqual(FrostCeremonyFailureCode.StartInsufficientResponses, outcome.FailureCode);
            Assert.Equal(Sorted(addresses.Take(4)), handler.Asked("/frost/sign/round2/"));
        }

        [Fact]
        public async Task AKeyTheChainHoldsNoRowFor_NeedsTheGivenShareOfTheHoldersAsked_AsBefore()
        {
            await Start();
            var handler = new Holders();
            var validators = handler.Validators(new[] { "xA", "xB", "xC", "xD", "xE", "xF" });
            handler.Refuses.UnionWith(new[] { "xE", "xF" });
            FrostMPCService.SigningHttpForTests = new HttpClient(handler);

            var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), "vault:no-row", validators, 67);

            Assert.Equal(FrostCeremonyFailureCode.StartRejectedByValidators, outcome.FailureCode);
            Assert.Empty(handler.Asked("/frost/sign/round2/"));
        }
    }
}
