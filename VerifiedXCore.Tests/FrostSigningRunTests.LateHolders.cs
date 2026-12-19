using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using Newtonsoft.Json;
using VerifiedXCore.Bitcoin.FROST.Models;
using VerifiedXCore.Bitcoin.Models;
using VerifiedXCore.Bitcoin.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// A holder that answers every phase late but in time was never named. A run now counts each holder's late inputs and
    /// leaves out one late on two of them, never below the key's threshold, and names it so the next run does too.
    /// </summary>
    public partial class FrostSigningRunTests
    {
        private static (Transaction Tx, List<Coin> Coins) Inputs(int n)
        {
            var coins = Enumerable.Range(0, n).Select(_ => new Coin(new OutPoint(new uint256(RandomUtils.GetBytes(32)), 0), new TxOut(Money.Satoshis(50_000), VaultScript))).ToList();
            var tx = Network.Main.CreateTransaction();
            foreach (var c in coins) tx.Inputs.Add(new TxIn(c.Outpoint));
            tx.Outputs.Add(Money.Satoshis(40_000 * n), new Key().PubKey.Hash.ScriptPubKey);
            return (tx, coins);
        }

        private static FrostCeremonyOutcome SignedLate(string sighash, int input, params string[] late)
        {
            var outcome = Signed(sighash, input);
            outcome.LateHolders = late.ToList();
            return outcome;
        }

        [Fact]
        public async Task AHolderLateOnTwoInputs_IsLeftOutOfTheRest_AndNamedForTheNextRun()
        {
            var (tx, coins) = Inputs(4);
            var asked = new List<string[]>();
            BitcoinTransactionService.CeremonyForTests = (sighash, holders, input) =>
            {
                asked.Add(holders.Select(v => v.ValidatorAddress).ToArray());
                var late = holders.Any(v => v.ValidatorAddress == "xL") ? new[] { "xL" } : Array.Empty<string>();
                return Task.FromResult(input == 3
                    ? FrostCeremonyOutcome.Fail(FrostCeremonyFailureCode.Round1InsufficientNonces, "s", "too few", inputIndex: input)
                    : SignedLate(sighash, input, late));
            };

            var result = await BitcoinTransactionService.SignTransactionWithFROST(tx, coins, KeyUid, Holders("xA", "xL", "xC", "xD"), 51);

            Assert.False(result.Success);
            Assert.Contains("xL", asked[0]);
            Assert.Contains("xL", asked[1]);                  // late once: still asked
            Assert.DoesNotContain("xL", asked[2]);            // late twice: left out of the inputs still to sign
            Assert.Equal(new[] { "xL" }, result.Ceremony!.LateHolders); // and named, for the next run
        }

        [Fact]
        public async Task AtExactlyTheKeysThreshold_ALateHolderIsStillAsked()
        {
            var (tx, coins) = Inputs(3);
            var asked = new List<string[]>();
            BitcoinTransactionService.CeremonyForTests = (sighash, holders, input) =>
            {
                asked.Add(holders.Select(v => v.ValidatorAddress).ToArray());
                return Task.FromResult(SignedLate(sighash, input, "xL"));
            };

            var result = await BitcoinTransactionService.SignTransactionWithFROST(tx, coins, KeyUid, Holders("xA", "xL"), 51); // the key signs with two

            Assert.True(result.Success, result.ErrorMessage);
            Assert.All(asked, a => Assert.Contains("xL", a));
        }

        [Fact]
        public async Task ARunCutOffAtItsDeadline_NamesTheHoldersItFoundLate()
        {
            var (tx, coins) = Inputs(4);
            using var deadline = new CancellationTokenSource();
            FrostMPCService.RunDeadline.Value = deadline.Token;
            try
            {
                BitcoinTransactionService.CeremonyForTests = (sighash, holders, input) =>
                {
                    if (input == 1) deadline.Cancel(); // the slice ends during the second input
                    return Task.FromResult(SignedLate(sighash, input, "xL"));
                };

                var result = await BitcoinTransactionService.SignTransactionWithFROST(tx, coins, KeyUid, Holders("xA", "xL", "xC", "xD"), 51);

                Assert.False(result.Success);
                Assert.Contains("deadline", result.ErrorMessage);
                Assert.Equal(new[] { "xL" }, result.Ceremony!.LateHolders);
            }
            finally { FrostMPCService.RunDeadline.Value = default; }
        }

        /// <summary>Round 2's own wait names a share that came more than the grace after half the set had given theirs.</summary>
        [Fact]
        public async Task ARound2ShareGivenLongAfterHalfTheSet_IsNamedLate()
        {
            var priorGrace = FrostMPCService.SigningGrace;
            FrostMPCService.SigningGrace = TimeSpan.FromMilliseconds(200);
            try
            {
                var handler = new SlowShare(slowHost: null);
                FrostMPCService.SigningHttpForTests = new HttpClient(handler);
                Globals.FrostFFIAvailable = true;

                var outcome = await FrostMPCService.CoordinateSigningCeremony(new string('a', 64), KeyUid, Holders("xA", "xB", "xC", "xD"), 51);

                var picked = handler.Round2Holders.ToList();
                Assert.Equal(2, picked.Count);
                Assert.Contains(handler.Slow!, picked);
                Assert.Contains(handler.Slow!, outcome.LateHolders);
                Assert.DoesNotContain(picked.Single(p => p != handler.Slow), outcome.LateHolders);
            }
            finally { FrostMPCService.SigningGrace = priorGrace; }
        }

        /// <summary>Four committing holders; the second to receive Round 2 gives its share 900 ms after the first.</summary>
        private sealed class SlowShare : HttpMessageHandler
        {
            public readonly Dictionary<string, string> AddressOf = new() { ["10.0.0.1"] = "xA", ["10.0.0.2"] = "xB", ["10.0.0.3"] = "xC", ["10.0.0.4"] = "xD" };
            public readonly ConcurrentQueue<string> Round2Holders = new();
            public string? Slow;
            private readonly Dictionary<string, string> _own;
            private int _round2;
            public SlowShare(string? slowHost) => _own = AddressOf.Values.ToDictionary(a => a, _ => FrostSigningMalformedCommitmentTests.Commitment());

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
                    Round2Holders.Enqueue(me);
                    if (Interlocked.Increment(ref _round2) == 2) { Slow = me; await Task.Delay(900, ct); }
                    body = new { Success = true, ShareGenerated = true, SignatureShare = FrostTestShares.Of(me), SessionId = session };
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json") };
            }
        }
    }
}
