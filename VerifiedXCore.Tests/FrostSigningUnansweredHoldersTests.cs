using System;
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
    /// A signing coordinator names the holders it cannot use so a new session leaves them out. A holder that answered
    /// Round 1 with an error, a reply that does not read, or no entry of its own was named in no list: neither with those
    /// that did not answer nor with those whose answer was not a commitment. And when Round 2 brought no share at all,
    /// the failure named nobody. Driven through FrostMPCService.CoordinateSigningCeremony against holders over HTTP.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostSigningUnansweredHoldersTests
    {
        /// <summary>Holders at 10.0.0.1-4; how each answers Round 1 and Round 2 is set per test.</summary>
        private sealed class Holders : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new() { ["10.0.0.1"] = "xA", ["10.0.0.2"] = "xB", ["10.0.0.3"] = "xC", ["10.0.0.4"] = "xD" };
            public Func<string, string, HttpResponseMessage?> Round1 = (_, _) => null;
            public bool GiveShares = true;

            private static HttpResponseMessage Json(object body) =>
                new(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var me = AddressOf[request.RequestUri!.Host];
                var path = request.RequestUri.AbsolutePath;
                var session = path.Split('/').Last();
                if (path.StartsWith("/frost/sign/round1/"))
                    return Task.FromResult(Round1(me, session) ?? Json(new { Success = true, SessionId = session, Nonces = new Dictionary<string, string> { [me] = FrostSigningMalformedCommitmentTests.Commitment() } }));
                if (path.StartsWith("/frost/sign/round2/"))
                    return Task.FromResult(GiveShares
                        ? Json(new { Success = true, ShareGenerated = true, SignatureShare = "share-" + me, SessionId = session })
                        : Json(new { Success = false }));
                if (path.StartsWith("/frost/sign/share/"))
                    return Task.FromResult(GiveShares
                        ? Json(new { Success = true, SessionId = session, Shares = new Dictionary<string, string> { [me] = "share-" + me } })
                        : Json(new { Success = true, SessionId = session, Shares = new Dictionary<string, string>() }));
                return Task.FromResult(Json(new { Success = true }));
            }
        }

        private static async Task<FrostCeremonyOutcome> Run(Holders handler)
        {
            var validators = handler.AddressOf.Select(kv => new VBTCValidator { ValidatorAddress = kv.Value, IPAddress = kv.Key, IsActive = true }).ToList();
            var priorHttp = FrostMPCService.SigningHttpForTests;
            var priorFfi = Globals.FrostFFIAvailable;
            var priorPath = Globals.CustomPath;
            var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"unanswered_{Guid.NewGuid():N}") + System.IO.Path.DirectorySeparatorChar;
            System.IO.Directory.CreateDirectory(root);
            Globals.CustomPath = root;
            VerifiedXCore.Data.DbContext.Initialize();                                    // the leader signs its start with its account
            FrostMPCService.SigningHttpForTests = new HttpClient(handler);
            Globals.FrostFFIAvailable = true;
            try { return await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), "vault:1", validators, 51); }
            finally
            {
                FrostMPCService.SigningHttpForTests = priorHttp;
                Globals.FrostFFIAvailable = priorFfi;
                try { VerifiedXCore.Data.DbContext.CloseDB(); } catch { }
                Globals.CustomPath = priorPath;
                try { System.IO.Directory.Delete(root, recursive: true); } catch { }
            }
        }

        /// <summary>xB answers Round 1 with an error status, xC with a reply that does not read, xD with only another holder's entry.</summary>
        [Fact]
        public async Task HoldersThatAnsweredRoundOneWithNoCommitmentOfTheirOwn_AreNamedAsNotAnswering()
        {
            var handler = new Holders
            {
                Round1 = (me, session) => me switch
                {
                    "xB" => new HttpResponseMessage(HttpStatusCode.InternalServerError),
                    "xC" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json", Encoding.UTF8, "application/json") },
                    "xD" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(new { Success = true, SessionId = session, Nonces = new Dictionary<string, string> { ["xA"] = FrostSigningMalformedCommitmentTests.Commitment() } }), Encoding.UTF8, "application/json") },
                    _ => null,
                },
            };
            var outcome = await Run(handler);
            Assert.Equal(FrostCeremonyFailureCode.Round1InsufficientNonces, outcome.FailureCode);
            foreach (var holder in new[] { "xB", "xC", "xD" })
                Assert.Contains(holder, outcome.SlowHolders);
            Assert.DoesNotContain("xA", outcome.SlowHolders);
            Assert.Empty(outcome.UnreadableCommitmentHolders);                            // none sent something else as its own
        }

        /// <summary>Every holder commits and none gives a share: each is named as withholding it.</summary>
        [Fact]
        public async Task WhenRoundTwoBringsNoShareAtAll_EveryHolderInTheSetIsNamed()
        {
            var outcome = await Run(new Holders { GiveShares = false });
            Assert.Equal(FrostCeremonyFailureCode.Round2SharesWithheld, outcome.FailureCode);
            Assert.Equal(new[] { "xA", "xB", "xC", "xD" }, outcome.Withholders!.OrderBy(w => w, StringComparer.Ordinal));
        }
    }
}
