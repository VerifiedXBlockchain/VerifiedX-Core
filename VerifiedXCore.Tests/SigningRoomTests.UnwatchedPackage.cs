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
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A leader that holds no key record of a vault asks the vault's holders for its public key package only when it has
    /// their shares to aggregate. For a vault the chain does not watch the holders give no share, so that leader (a
    /// requester's node, say) never asks for the package, and nothing a holder would answer is used or kept in its own
    /// record of the vault. Through FrostMPCService.CoordinateSigningCeremony, against holders that answer as this
    /// validator's own routes do.
    /// </summary>
    public partial class SigningRoomTests
    {
        /// <summary>
        /// Every holder of the vault, answering as this validator's routes answer. Asked for the key's public package, a
        /// holder would give one that is not the key's.
        /// </summary>
        private sealed class HoldersAnsweringAsThisValidator : DelegatingHandler
        {
            public const string NotTheKeysPackage = "a-package-of-another-key";
            public readonly ConcurrentQueue<(string Path, int Status, string Body)> Seen = new();

            public HoldersAnsweringAsThisValidator(HttpMessageHandler routes) : base(routes) { }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.StartsWith("/frost/key/pubkey/", StringComparison.Ordinal))
                {
                    var given = JsonConvert.SerializeObject(new { Success = true, PubkeyPackage = NotTheKeysPackage });
                    Seen.Enqueue((path, 200, given));
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(given, Encoding.UTF8, "application/json") };
                }
                request.RequestUri = new Uri("http://localhost" + request.RequestUri.PathAndQuery);
                var response = await base.SendAsync(request, ct);
                var body = await response.Content.ReadAsStringAsync(ct);
                Seen.Enqueue((path, (int)response.StatusCode, body));
                return new HttpResponseMessage(response.StatusCode) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
        }

        [Fact]
        public async Task ALeaderWithNoKeyRecordOfAnUnwatchedVault_IsGivenNoShare_AndNeverAsksForOrKeepsItsPublicPackage()
        {
            // A vault from before the recording height, with its owner's open withdrawal, frozen. This node holds no share of it.
            var legacy = await CreateVault(H1 - 50, keyHolders: Signers);
            await Start();
            var request = RequestTx(legacy.Uid, LegacyAmountSats / 100_000_000M, Minter);
            await Apply(Tip + 1, request);
            Freeze();
            Serve();
            Assert.Null(FrostValidatorKeyStore.GetKeyPackage(legacy.Uid, Me));
            Assert.Null(FrostMPCService.AttestedPackageHash(legacy.Uid)); // nothing on chain a package given could be checked against
            // The node's own record of the vault, as a requester's node holds it: no public package in it.
            if (VBTCContractV2.GetContract(legacy.Uid) == null)
                VBTCContractV2.SaveContract(new VBTCContractV2 { SmartContractUID = legacy.Uid, OwnerAddress = Minter.Address, DepositAddress = "" });
            Assert.True(string.IsNullOrEmpty(VBTCContractV2.GetContract(legacy.Uid)!.FrostPubkeyPackage));

            // The holders refuse a start for it, as announced by its owner.
            await RefusedAsUnwatched(StartOf(legacy.Uid, legacy.Script, request.Hash, LegacyPayout(legacy.Script), Minter, full: false), legacy.Uid);

            var holders = new HoldersAnsweringAsThisValidator(_server!.CreateHandler());
            var validators = Signers.Select((s, i) => new VBTCValidator { ValidatorAddress = s.Address, IPAddress = $"10.0.1.{i + 1}", IsActive = true }).ToList();
            var priorHttp = FrostMPCService.SigningHttpForTests;
            var priorGrace = FrostMPCService.SigningGrace;
            FrostMPCService.SigningHttpForTests = new HttpClient(holders);
            FrostMPCService.SigningGrace = TimeSpan.FromMilliseconds(300);
            try
            {
                // The owner's node leads its withdrawal the way a requester's node does: the start signed by the owner beforehand.
                var payout = LegacyPayout(legacy.Script);
                var start = StartOf(legacy.Uid, legacy.Script, request.Hash, payout, Minter, full: false);
                var outcome = await FrostMPCService.CoordinateSigningCeremony(start.MessageHash, legacy.Uid, validators, 51,
                    coordinatorAddress: Minter.Address, withdrawalRequestHash: request.Hash,
                    preSignedAuth: new PreSignedLeaderAuth { SessionId = start.SessionId, StartSignature = start.LeaderSignature, StartTimestamp = start.Timestamp },
                    txContext: new FrostSigningTxContext
                    {
                        InputCount = start.InputCount, AllInputSighashes = start.AllInputSighashes!.ToList(), BtcTxId = payout.GetHash().ToString(),
                        TxInputOutpoints = payout.Inputs.Select(i => $"{i.PrevOut.Hash}:{i.PrevOut.N}").ToList(),
                        UnsignedTxHex = start.UnsignedTxHex!, Prevouts = start.Prevouts!,
                    });

                // Every holder refused the start as for a vault the chain does not watch, so there was no share to aggregate.
                Assert.Null(outcome.Result);
                Assert.Equal(FrostCeremonyFailureCode.StartRejectedByValidators, outcome.FailureCode);
                var starts = holders.Seen.Where(x => x.Path == "/frost/sign/start").ToList();
                Assert.Equal(validators.Count, starts.Count);
                Assert.All(starts, x => { Assert.Equal(403, x.Status); Assert.Contains(NotWatched, x.Body); });
                Assert.DoesNotContain(holders.Seen, x => x.Path.StartsWith("/frost/sign/round2/", StringComparison.Ordinal));

                // The leader never came to ask for the key's public package, and its record of the vault holds none.
                Assert.DoesNotContain(holders.Seen, x => x.Path.StartsWith("/frost/key/pubkey/", StringComparison.Ordinal));
                Assert.True(string.IsNullOrEmpty(VBTCContractV2.GetContract(legacy.Uid)!.FrostPubkeyPackage));
                Assert.False(FrostSessionStorage.SigningSessions.ContainsKey(start.SessionId));
            }
            finally
            {
                FrostMPCService.SigningHttpForTests = priorHttp;
                FrostMPCService.SigningGrace = priorGrace;
            }
        }
    }
}
