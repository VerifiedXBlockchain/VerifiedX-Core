using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using VerifiedXCore.Bitcoin.FROST;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using VerifiedXCore.Data;
using VerifiedXCore.Extensions;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// Validators refuse a start that names one the chain does not count for a key ceremony, and the chain refuses a key such a one holds a
    /// share of. The coordinator tells the first from a failure of theirs, and does not hand out the second.
    /// </summary>
    public partial class FrostDkgStartSignatureReuseTests
    {
        private static void Holds(string address, decimal balance)
        {
            var row = StateData.GetAccountStateTrei().FindOne(a => a.Key == address);
            row.Balance = balance;
            StateData.GetAccountStateTrei().UpdateSafe(row);
        }

        /// <summary>This node's own FROST server answers the start, and the coordinator reads why it refused it.</summary>
        [Theory]
        [InlineData("holds too little", true)]
        [InlineData("not registered", true)]
        [InlineData("nobody: another's signature", false)]
        public async Task ARefusalForWhoTakesPart_IsToldFromAnyOther(string who, bool forWhoTakesPart)
        {
            using var server = await ParticipantServer();
            using var gate = Gate(atTheHeight: true);
            var (owner, uid, me) = (Signers[3], FrostDkgAttestation.NewContractUid(Signers[3].Address), Globals.ValidatorAddress);
            var named = who switch { "holds too little" => Signers.Append(Unfunded), "not registered" => Signers.Append(NewKey()), _ => Signers };
            var validators = named.Select((s, i) => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = $"45.33.0.{i + 1}", IsActive = true }).ToList();
            var auth = Attempts(owner, uid, 1)[0];
            if (!forWhoTakesPart) auth.DelegationSignature = SignedBy(Signers[2], "something else");
            var prior = FrostMPCService.SigningHttpForTests;
            try
            {
                FrostMPCService.SigningHttpForTests = new HttpClient(new ToTheServer(server, older: false)) { Timeout = TimeSpan.FromSeconds(10) };
                var attempt = new FrostMPCService.DkgAttempt();
                await FrostMPCService.BroadcastDKGStart(auth.SessionId, uid, owner.Address, validators, 51, auth, attempt.Failed, busy: attempt.Busy, attempt: attempt, onlyTo: validators.Single(v => v.ValidatorAddress == me));
                Assert.Equal(new[] { me }, attempt.Failed.Keys);
                Assert.Equal(new[] { me }, attempt.RefusedStart);
                Assert.Equal(forWhoTakesPart ? new[] { me } : Array.Empty<string>(), attempt.OthersCount);
                Assert.Empty(attempt.Busy);
            }
            finally { FrostMPCService.SigningHttpForTests = prior; }
        }

        /// <summary>Each form in which a validator says that the participants are not of one class, or not of the vault's.</summary>
        [Fact]
        public void ARefusalForTheParticipantsClass_IsOneForWhoTakesPart()
        {
            var prior = Globals.VbtcV2DkgAttestationHeight;
            try
            {
                Globals.VbtcV2DkgAttestationHeight = 1;
                var eligible = new List<VBTCValidator> { new() { ValidatorAddress = "public" }, new() { ValidatorAddress = "s3c", IsS3C = true } };
                foreach (var refusal in new[]
                {
                    FrostDkgAttestation.ParticipantClassRefusal(eligible, new[] { "public", "s3c" }, rekey: false),
                    FrostDkgAttestation.ParticipantClassRefusal(eligible, new[] { "public", "s3c" }, rekey: true),
                    FrostDkgAttestation.ParticipantClassRefusal(eligible, new[] { "public", "s3c" }, rekey: true, s3cVault: true),
                })
                    Assert.True(FrostDkgAttestation.RefusesWhoTakesPart(refusal!), refusal);
            }
            finally { Globals.VbtcV2DkgAttestationHeight = prior; }
        }

        /// <summary>The validators of two attempts one after another: every one named in the first, and those of the second once a start names only them.</summary>
        private sealed class OneAfterAnother : HttpMessageHandler
        {
            private readonly HttpMessageInvoker _first, _second;
            private readonly AWholeCeremony _of;
            private volatile bool _isSecond;
            private readonly Action _beforeTheFirstsKey;
            private int _asked;
            public OneAfterAnother(AWholeCeremony first, AWholeCeremony second, Action beforeTheFirstsKey) =>
                (_first, _second, _of, _beforeTheFirstsKey) = (new HttpMessageInvoker(first), new HttpMessageInvoker(second), second, beforeTheFirstsKey);
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            {
                var step = request.RequestUri!.AbsolutePath.Split('/')[3];
                if (step == "start")
                    _isSecond = Newtonsoft.Json.JsonConvert.DeserializeObject<FrostDKGStartRequest>(await request.Content!.ReadAsStringAsync(cancel))!.ParticipantAddresses.Count == _of.Validators().Count;
                if (step == "result" && !_isSecond && Interlocked.Increment(ref _asked) == 1) _beforeTheFirstsKey();
                return await (_isSecond ? _second : _first).SendAsync(request, cancel);
            }
        }

        /// <summary>
        /// One of the holders stops counting as the ceremony makes its key: the chain takes no contract with that key, so the ceremony runs once
        /// more and gives the key of the others. Before this the creation ended there, with the fee it had paid.
        /// </summary>
        [Fact]
        public async Task AKeyWhoseHolderStoppedCounting_IsNotHandedOut_TheCeremonyRunsAgainWithoutIt()
        {
            using var server = await ParticipantServer();                                   // the validators' registered keys
            using var gate = Gate(atTheHeight: true);
            var inOrder = Signers.OrderBy(s => s.Address, StringComparer.Ordinal).ToList();
            var (owner, leaves, uid) = (Signers[3], inOrder[^1], FrostDkgAttestation.NewContractUid(Signers[3].Address));
            var signed = Attempts(owner, uid, 8);
            var (prior, priorCeremony, priorLibrary, priorNetwork, priorAttested) = (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests, Globals.FrostFFIAvailable, Globals.BTCNetwork, Globals.VbtcV2DkgAttestationHeight);
            try
            {
                var (first, second) = (new AWholeCeremony(inOrder), new AWholeCeremony(inOrder.Take(3)));
                (Globals.FrostFFIAvailable, Globals.BTCNetwork, Globals.VbtcV2DkgAttestationHeight) = (true, FrostDkgAttestation.ConsensusNetwork, 1);
                FrostMPCService.RecentDkgFailures.Clear();
                FrostMPCService.SigningHttpForTests = FrostMPCService.CeremonyHttpForTests = new HttpClient(new OneAfterAnother(first, second, () => Holds(leaves.Address, 100M))) { Timeout = TimeSpan.FromSeconds(10) };
                var run = await FrostMPCService.CoordinateDKGCeremony(uid, owner.Address, first.Validators(), 51, preSignedAuths: signed, participantShortfall: k => k >= 3 ? null : $"Only {k}");
                Assert.True(run.Result != null, $"{run.Error} {string.Join("; ", run.Excluded.Values)}");
                Assert.Equal((2, signed[1].ContractUid), (run.Attempts, run.ContractUID));
                Assert.Equal(inOrder.Take(3).Select(s => s.Address), run.Result!.ParticipantAddresses.OrderBy(a => a, StringComparer.Ordinal));
                Assert.Contains("counts for no key ceremony any more", Assert.Single(run.Excluded).Value);
                Assert.Empty(FrostDkgAttestation.CountedNoMore(run.Result.ParticipantAddresses, false, null));
                Assert.Equal(new[] { leaves.Address }, FrostDkgAttestation.CountedNoMore(inOrder.Select(s => s.Address).ToList(), false, null));
                // Those of the first attempt are told that it is given up, and keep the creation's place for the second.
                Assert.Equal(4, first.Told.Count);
                Assert.All(first.Told, t => Assert.False(t.Request.Finished));
            }
            finally
            {
                (FrostMPCService.SigningHttpForTests, FrostMPCService.CeremonyHttpForTests) = (prior, priorCeremony);
                (Globals.FrostFFIAvailable, Globals.BTCNetwork, Globals.VbtcV2DkgAttestationHeight) = (priorLibrary, priorNetwork, priorAttested);
                FrostMPCService.RecentDkgFailures.Clear();
            }
        }
    }
}
