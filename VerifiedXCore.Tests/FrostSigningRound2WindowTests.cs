using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    /// Round 2 of a signing session lasts one window from the moment the commitment set is sent, and once half of its
    /// signers have given their shares the others get a short grace. A holder that took Round 2 and gave no share was
    /// asked again five times, about 95 seconds in all: a run with less time than that ended with nobody named, so the
    /// holder was picked again in every attempt, and one that gave its share at the last poll slowed every input it
    /// signed without being left out. Whoever has given no share when the round ends is now named, while the run still
    /// has time to say so. Driven through FrostMPCService.CoordinateSigningCeremony against holders answering over HTTP.
    /// </summary>
    [Collection("DbContextSequential")]
    public class FrostSigningRound2WindowTests : IDisposable
    {
        private readonly HttpClient _priorHttp = FrostMPCService.SigningHttpForTests;
        private readonly bool _priorFfi = Globals.FrostFFIAvailable;
        private readonly string? _priorPath = Globals.CustomPath;
        private readonly TimeSpan _priorWindow = FrostMPCService.SigningRound2Window;
        private readonly TimeSpan _priorGrace = FrostMPCService.SigningRound2Grace;
        private readonly string _root;

        public FrostSigningRound2WindowTests()
        {
            _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"round2_window_{Guid.NewGuid():N}") + System.IO.Path.DirectorySeparatorChar;
            System.IO.Directory.CreateDirectory(_root);
            Globals.CustomPath = _root;
            VerifiedXCore.Data.DbContext.Initialize(); // the leader signs its start with its account
            Globals.FrostFFIAvailable = true;
        }

        public void Dispose()
        {
            FrostMPCService.SigningHttpForTests = _priorHttp;
            FrostMPCService.SigningRound2Window = _priorWindow;
            FrostMPCService.SigningRound2Grace = _priorGrace;
            FrostMPCService.RunDeadline.Value = default;
            Globals.FrostFFIAvailable = _priorFfi;
            try { VerifiedXCore.Data.DbContext.CloseDB(); } catch { }
            Globals.CustomPath = _priorPath;
            try { System.IO.Directory.Delete(_root, recursive: true); } catch { }
        }

        /// <summary>
        /// Four holders at 10.0.0.1-4. xS answers the start and Round 1 as the others do; what it does with Round 2 and
        /// with a later request for its share is the test's.
        /// </summary>
        private sealed class Holders : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new() { ["10.0.0.1"] = "xA", ["10.0.0.2"] = "xB", ["10.0.0.3"] = "xC", ["10.0.0.4"] = "xS" };
            private readonly Dictionary<string, string> _own;
            private readonly Stopwatch _sinceRound2 = new();
            /// <summary>xS gives its share once this long has passed since Round 2 was sent; null: never, and it holds its Round 2 request open.</summary>
            public TimeSpan? SlowSharesAfter;
            /// <summary>xS makes its share at once and its answer to Round 2 never arrives: the share is there for whoever asks.</summary>
            public bool AnswerLost;
            public int SharePolls;

            public Holders() => _own = AddressOf.Values.ToDictionary(a => a, _ => FrostSigningMalformedCommitmentTests.Commitment());

            public List<VBTCValidator> Validators() =>
                AddressOf.Select(kv => new VBTCValidator { ValidatorAddress = kv.Value, IPAddress = kv.Key, IsActive = true }).ToList();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var me = AddressOf[request.RequestUri!.Host];
                var path = request.RequestUri.AbsolutePath;
                var session = path.Split('/').Last();
                object body = new { Success = true };
                if (path.StartsWith("/frost/sign/round1/"))
                    body = new { Success = true, SessionId = session, Nonces = new Dictionary<string, string> { [me] = _own[me] } };
                else if (path.StartsWith("/frost/sign/round2/"))
                {
                    lock (_sinceRound2) if (!_sinceRound2.IsRunning) _sinceRound2.Start();
                    if (me != "xS")
                        body = new { Success = true, ShareGenerated = true, SignatureShare = FrostTestShares.Of(me), SessionId = session };
                    else if (SlowSharesAfter == null || AnswerLost)
                        await Task.Delay(Timeout.Infinite, ct); // takes the request and never answers it
                    else
                        body = new { Success = true, ShareGenerated = false, SessionId = session };
                }
                else if (path.StartsWith("/frost/sign/share/"))
                {
                    if (me == "xS") Interlocked.Increment(ref SharePolls);
                    var gives = me != "xS" || (SlowSharesAfter is { } after && _sinceRound2.Elapsed >= after);
                    body = new { Success = true, SessionId = session, Shares = gives ? new Dictionary<string, string> { [me] = FrostTestShares.Of(me) } : new Dictionary<string, string>() };
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };
            }
        }

        private static Holders Network()
        {
            var holders = new Holders();
            FrostMPCService.SigningHttpForTests = new HttpClient(holders);
            return holders;
        }

        [Fact]
        public async Task AHolderThatTakesRound2AndNeverAnswers_IsNamedBeforeTheRunsDeadline()
        {
            FrostMPCService.SigningRound2Window = TimeSpan.FromSeconds(6);
            FrostMPCService.SigningRound2Grace = TimeSpan.FromSeconds(2);
            var holders = Network();
            // A run with the time a payout from one coin has: far less than the old wait for a holder that never answers.
            using var run = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            FrostMPCService.RunDeadline.Value = run.Token;

            var clock = Stopwatch.StartNew();
            var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), "vault:1", holders.Validators(), 51);

            Assert.True(outcome.FailureCode == FrostCeremonyFailureCode.Round2SharesWithheld, outcome.Describe());
            Assert.Equal(new[] { "xS" }, outcome.Withholders);
            Assert.False(run.IsCancellationRequested);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed.TotalSeconds:0.0} s");
        }

        [Fact]
        public async Task AHolderThatGivesItsShareLongAfterTheOthers_IsNamed_AndIsNotWaitedForToTheLastPoll()
        {
            FrostMPCService.SigningRound2Window = TimeSpan.FromSeconds(12);
            FrostMPCService.SigningRound2Grace = TimeSpan.FromSeconds(3);
            var holders = Network();
            holders.SlowSharesAfter = TimeSpan.FromSeconds(9); // its share is ready at the fourth poll, as before

            var clock = Stopwatch.StartNew();
            var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), "vault:1", holders.Validators(), 51);

            Assert.True(outcome.FailureCode == FrostCeremonyFailureCode.Round2SharesWithheld, outcome.Describe());
            Assert.Equal(new[] { "xS" }, outcome.Withholders);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"took {clock.Elapsed.TotalSeconds:0.0} s");
        }

        [Fact]
        public async Task AHolderWhoseAnswerToRound2IsLost_IsAskedForItsShareWithinTheWindow_AndIsNotNamed()
        {
            FrostMPCService.SigningRound2Window = TimeSpan.FromSeconds(12);
            FrostMPCService.SigningRound2Grace = TimeSpan.FromSeconds(8);
            var holders = Network();
            holders.SlowSharesAfter = TimeSpan.Zero; // the share is made at once
            holders.AnswerLost = true;

            var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), "vault:1", holders.Validators(), 51);

            Assert.True(outcome.FailureCode != FrostCeremonyFailureCode.Round2SharesWithheld, outcome.Describe());
            Assert.Empty(outcome.Withholders ?? new List<string>());
            Assert.True(holders.SharePolls >= 1);
        }

        [Fact]
        public async Task AHolderWhoseShareComesWithinTheGrace_IsNotNamed()
        {
            FrostMPCService.SigningRound2Window = TimeSpan.FromSeconds(12);
            FrostMPCService.SigningRound2Grace = TimeSpan.FromSeconds(6);
            var holders = Network();
            holders.SlowSharesAfter = TimeSpan.FromSeconds(1); // not with its Round 2 answer, but at the first poll

            var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), "vault:1", holders.Validators(), 51);

            Assert.True(outcome.FailureCode != FrostCeremonyFailureCode.Round2SharesWithheld, outcome.Describe());
            Assert.Empty(outcome.Withholders ?? new List<string>());
            Assert.True(holders.SharePolls >= 1);
        }
    }
}
